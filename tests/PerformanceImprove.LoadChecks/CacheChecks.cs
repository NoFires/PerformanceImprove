using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using HarmonyLib;
using Kingmaker.Blueprints;
using Kingmaker.Blueprints.JsonSystem;
using Kingmaker.Blueprints.JsonSystem.BinaryFormat;
using Kingmaker.Localization;
using Kingmaker.Localization.Shared;
using Kingmaker.UI.MVVM._VM.CharGen.Phases.Class;
using PerformanceImprove.LoadCleanup;
using static BlueprintCore.Utils.EncyclopediaTool;

internal static class CacheChecks
{
    private sealed class PrivateReference : BlueprintReferenceBase
    {
        private PrivateReference() { }
    }

    private sealed class BrokenReference : BlueprintReferenceBase
    {
        internal static int Attempts;
        public BrokenReference() { Attempts++; throw new InvalidOperationException(); }
    }

    internal static void Run(Action<bool, string> check)
    {
        try
        {
            check(FastBlueprintLoading.Initialize(null, true), "cache test installs blueprint patches");
            var guid = BlueprintGuid.NewGuid();
            using (var reader = new BinaryReader(new MemoryStream(new byte[16 * 10001])))
            {
                var serializer = (PrimitiveSerializer)Activator.CreateInstance(typeof(PrimitiveSerializer), reader, null);
                serializer.ReadType();
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 10000; i++) serializer.ReadType();
                long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
                check(bytes == 0 && reader.BaseStream.Position == reader.BaseStream.Length,
                    "cache test 10000 empty TypeId reads allocate " + bytes + " bytes");
                bool rejected = false;
                try { serializer.ReadType(); }
                catch (EndOfStreamException) { rejected = true; }
                check(rejected, "cache test truncated type ID is not misread as the null sentinel");
            }
            var create = AccessTools.DeclaredMethod(typeof(ReflectionBasedSerializer), "CreateObject");
            BrokenReference.Attempts = 0;
            bool nativeError = false;
            try { create.Invoke(null, new object[] { typeof(BrokenReference) }); }
            catch (TargetInvocationException ex) { nativeError = ex.InnerException?.InnerException is InvalidOperationException; }
            check(nativeError && BrokenReference.Attempts == 1, "cache test invokes a throwing constructor only once");
            BrokenReference.Attempts = 0;
            using (var reader = new BinaryReader(new MemoryStream(guid.ToByteArray())))
            {
                var serializer = (PrimitiveSerializer)Activator.CreateInstance(typeof(PrimitiveSerializer), reader, null);
                BlueprintReferenceBase reference = null;
                serializer.BlueprintReference(ref reference, typeof(BlueprintUnitReference));
                check(reference is BlueprintUnitReference && reference.Guid == guid &&
                      reader.BaseStream.Position == 16, "cache test reads the correct blueprint GUID");
                reader.BaseStream.Position = 0;
                bool failed = false;
                try { serializer.BlueprintReference(ref reference, typeof(BrokenReference)); }
                catch (TargetInvocationException ex) { failed = ex.InnerException is InvalidOperationException; }
                check(failed && BrokenReference.Attempts == 1 && reader.BaseStream.Position == 16,
                    "cache test preserves the constructor failure without rereading the stream");
                reader.BaseStream.Position = 0;
                bool missing = false;
                try { serializer.BlueprintReference(ref reference, typeof(PrivateReference)); }
                catch (MissingMethodException) { missing = true; }
                check(missing, "cache test keeps Activator semantics for non-public reference constructors");
            }
            using (var writer = new BinaryWriter(new MemoryStream()))
            {
                var serializer = (PrimitiveSerializer)Activator.CreateInstance(typeof(PrimitiveSerializer), writer, null, false);
                BlueprintReferenceBase reference = new BlueprintUnitReference();
                reference.ReadGuidFromGuid(guid);
                serializer.BlueprintReference(ref reference, typeof(BlueprintUnitReference));
                check(new BlueprintGuid(((MemoryStream)writer.BaseStream).ToArray()) == guid,
                    "cache test native blueprint writes are unchanged");
            }
            CheckTagCaches(check);
        }
        finally { FastBlueprintLoading.Unload(); }
        CheckFonts(check);
    }

    private static bool LocalePrefix(ref Locale __result)
    {
        __result = ActiveLocale;
        return false;
    }

    private static bool FailStartup() => throw new InvalidOperationException("cache startup failed");

    private static void CheckTagCaches(Action<bool, string> check)
    {
        var guards = new Harmony("checks.locale");
        var start = AccessTools.Method(typeof(FastBlueprintLoading), "InstallEncyclopediaTagCaches");
        try
        {
            guards.Patch(AccessTools.PropertyGetter(typeof(LocalizationManager), nameof(LocalizationManager.CurrentLocale)),
                prefix: new HarmonyMethod(typeof(CacheChecks), nameof(LocalePrefix)));
            start.Invoke(null, null);
            Calls = 0;
            ActiveLocale = Locale.enGB;
            check(TagEncyclopediaEntries("one") == "oneenGB" && TagEncyclopediaEntries("one") == "oneenGB" && Calls == 1,
                "cache test identical encyclopedia text is only tagged once");
            ActiveLocale = Locale.zhCN;
            check(TagEncyclopediaEntries("one") == "onezhCN" && Calls == 2,
                "cache test language switch invalidates the translated description");
            TagEncyclopediaEntries("switch");
            check(TagEncyclopediaEntries("switch") == "switchenGB",
                "cache test reentrant language switch does not insert old text into the new cache");
            int beforeLimit = Calls;
            var used = AccessTools.Field(typeof(FastBlueprintLoading), "tagCharacters");
            used.SetValue(null, 8 * 1024 * 1024 - 1);
            TagEncyclopediaEntries("over budget");
            TagEncyclopediaEntries("over budget");
            TagEncyclopediaEntries("switch");
            check(Calls == beforeLimit + 2, "tag budget rejects new text and keeps existing cache hits");
            FastBlueprintLoading.ReleaseStartupCaches();
            check((int)used.GetValue(null) == 0, "main menu releases the combined tag budget");
            Calls = 0;
            TagEncyclopediaEntries("one");
            TagEncyclopediaEntries("one");
            check(Calls == 2, "cache test loading finished disables encyclopedia caching");
            start.Invoke(null, null);
            TagEncyclopediaEntries("one");
            TagEncyclopediaEntries("one");
            check(Calls == 3, "cache test repeated startup restores caching without duplicate patches");
            guards.Patch(AccessTools.Method(typeof(BlueprintsCache), nameof(BlueprintsCache.Init)),
                prefix: new HarmonyMethod(typeof(CacheChecks), nameof(FailStartup)) { priority = Priority.Last });
            bool failed = false;
            try { new BlueprintsCache().Init(); }
            catch (InvalidOperationException ex) { failed = ex.Message == "cache startup failed"; }
            TagEncyclopediaEntries("one");
            TagEncyclopediaEntries("one");
            check(failed && Calls == 5, "cache test aborted startup releases tag caches and preserves the exception");
        }
        finally { guards.UnpatchAll(guards.Id); }
    }

    private sealed class Mapper
    {
        public HashSet<string> EncounteredFontNames { get; } = new HashSet<string> { "a" };
        public bool Fail;
        public int Saves;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void Save()
        {
            if (Fail) throw new IOException();
            Saves++;
        }
    }

    private enum InputSource { TextBox, SetText }
    private sealed class TextInput
    {
        public InputSource m_inputSource = InputSource.SetText;
        public string m_text = "text";
        public object m_fontAsset = null;
        public int m_fontStyle = 0;
        public bool m_isRichText = false;
        [MethodImpl(MethodImplOptions.NoInlining)]
        public void Parse() { }
    }

    private static void CheckFonts(Action<bool, string> check)
    {
        var guards = new Harmony("checks.cache");
        try
        {
            check(FastFontRendering.Initialize(null, true), "cache test installs font patches");
            var text = new TextInput();
            var font = typeof(FastFontRendering);
            guards.Patch(AccessTools.DeclaredMethod(typeof(TextInput), "Parse"), prefix: new HarmonyMethod(font, "ParseInputTextPrefix"));
            Action tick = text.Parse;
            tick();
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 10000; i++) tick();
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            check(bytes == 0 && FastFontRendering.Faults == 0,
                "cache test 10000 non-string TMP parse prefixes allocate " + bytes + " bytes");

            var mapper = new Mapper();
            AccessTools.Field(font, "encounteredFontNamesProp").SetValue(null, AccessTools.Property(typeof(Mapper), "EncounteredFontNames"));
            guards.Patch(AccessTools.Method(typeof(Mapper), "Save"),
                prefix: new HarmonyMethod(font, "FontModSaveEncounteredPrefix"),
                postfix: new HarmonyMethod(font, "FontModSaveEncounteredPostfix"));
            mapper.Fail = true;
            try { mapper.Save(); }
            catch (IOException) { }
            mapper.Fail = false;
            mapper.Save();
            mapper.Save();
            check(mapper.Saves == 1, "cache test retries a failed FontMod save and skips an unchanged successful save");
            mapper.EncounteredFontNames.Remove("a");
            mapper.EncounteredFontNames.Add("b");
            mapper.Save();
            check(mapper.Saves == 2, "cache test recognizes a new font set with the same size");
            FastFontRendering.Toggle(false);
            mapper.Save();
            FastFontRendering.Toggle(true);
            mapper.Save();
            check(mapper.Saves == 4, "cache test disabling restores native saves and re-enabling starts with a clean cache");
            Prewarm(check, guards);
        }
        finally
        {
            guards.UnpatchAll(guards.Id);
            FastFontRendering.Unload();
        }
    }

    private static IList fonts;
    private static IDictionary lookup;
    private static readonly List<uint[]> uploads = new List<uint[]>();
    private static bool GetFonts(ref object __result) { __result = fonts; return false; }
    private static bool FontTables(ref object __1, ref HashSet<uint> __2, ref bool __result)
    {
        __1 = lookup;
        __2 = new HashSet<uint> { 0x4e01u };
        __result = lookup != null;
        return false;
    }
    private static bool Upload(uint[] __1, ref int __result)
    {
        uploads.Add(__1);
        __result = __1.Length;
        return false;
    }

    private static void Prewarm(Action<bool, string> check, Harmony guards)
    {
        var font = typeof(FastFontRendering);
        var snapshot = AccessTools.Method(font, "SnapshotCandidateDynamicFonts");
        var type = snapshot.ReturnType.GetGenericArguments()[0];
        var asset = FormatterServices.GetUninitializedObject(type);
        var lookupField = AccessTools.Field(type, "m_CharacterLookupDictionary");
        lookup = (IDictionary)Activator.CreateInstance(lookupField.FieldType);
        fonts = (IList)Activator.CreateInstance(snapshot.ReturnType);
        fonts.Add(asset);
        guards.Patch(snapshot, prefix: new HarmonyMethod(typeof(CacheChecks), nameof(GetFonts)));
        guards.Patch(AccessTools.Method(font, "TryGetFontTables"), prefix: new HarmonyMethod(typeof(CacheChecks), nameof(FontTables)));
        guards.Patch(AccessTools.Method(font, "UploadGlyphs"), prefix: new HarmonyMethod(typeof(CacheChecks), nameof(Upload)));
        var page = (CharGenClassPhaseVM)FormatterServices.GetUninitializedObject(typeof(CharGenClassPhaseVM));
        var item = (CharGenClassSelectorItemVM)FormatterServices.GetUninitializedObject(typeof(CharGenClassSelectorItemVM));
        string title = new string(Enumerable.Range(0x4e00, 128).Select(i => (char)i).ToArray());
        AccessTools.Field(item.GetType(), "DisplayName").SetValue(item, "<b>" + title + title + "</b>");
        AccessTools.Field(page.GetType(), "m_ClassesVMs").SetValue(page, new List<CharGenClassSelectorItemVM> { item });
        void Schedule() => AccessTools.Method(font, "CreateClassListSelectorPostfix").Invoke(null, new object[] { page });
        Schedule();
        Schedule();
        check(uploads.Count == 0 && FastFontRendering.Faults == 0 && FastFontRendering.PendingGlyphs > 0,
            "opening a class list queues glyphs without a synchronous atlas upload");
        FastFontRendering.Tick();
        check(uploads.Count == 1 && uploads[0][0] == 0x4e00 && uploads[0].Length <= 32, "first frame prioritizes visible class names");
        lookup.Add(0x4e60u, null);
        for (int i = 0; i < 80; i++)
        {
            int before = uploads.Count;
            FastFontRendering.Tick();
            if (uploads.Count > before + 1) throw new Exception("multiple font uploads in one frame");
        }
        var glyphs = uploads.SelectMany(group => group).ToList();
        check(FastFontRendering.PendingGlyphs == 0 && uploads.All(group => group.Length <= 24) && glyphs.Distinct().Count() == glyphs.Count &&
            !glyphs.Contains(0x4e01u) && !glyphs.Contains(0x4e60u) && glyphs.Count(ch => ch >= 0x4e00 && ch < 0x4e80) == 126,
            "prewarm deduplicates repeated page builds and skips missing or already rendered glyphs");
        uploads.Clear();
        Schedule();
        FastFontRendering.Configure(false);
        FastFontRendering.Configure(true);
        FastFontRendering.Tick();
        check(uploads.Count == 0, "disabling fonts drops queued prewarm");
        Schedule();
        lookup = null;
        FastFontRendering.Tick();
        lookup = (IDictionary)Activator.CreateInstance(lookupField.FieldType);
        FastFontRendering.Tick();
        check(uploads.Count == 0, "dead dynamic fonts are discarded without retrying");
        Schedule();
        AccessTools.Field(page.GetType(), "m_IsDisposed").SetValue(page, true);
        FastFontRendering.Tick();
        check(uploads.Count == 0 && FastFontRendering.Faults == 0, "closed class panels stop prewarming immediately");
        fonts = null;
        lookup = null;
    }
}

namespace BlueprintCore.Utils
{
    internal static class EncyclopediaTool
    {
        internal static Locale ActiveLocale;
        internal static int Calls;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static string TagEncyclopediaEntries(string text)
        {
            Calls++;
            string result = text + ActiveLocale;
            if (text == "switch" && ActiveLocale == Locale.zhCN)
            {
                ActiveLocale = Locale.enGB;
                TagEncyclopediaEntries("nested");
            }
            return result;
        }
    }
}
