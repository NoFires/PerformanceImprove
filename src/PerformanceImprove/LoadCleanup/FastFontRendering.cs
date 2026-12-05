using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Kingmaker.Blueprints.Classes;
using TMPro;
using UnityEngine;
using UnityModManagerNet;

namespace PerformanceImprove.LoadCleanup
{
    /// <summary>
    /// Eliminates severe main-thread UI stalls when rendering CJK/modded dynamic fonts:
    /// 1. Skips Unity 2020.3 TextMeshPro's O(N^2) runtime <c>UpdateGlyphAdjustmentRecords()</c>
    ///    full-table kerning rescans once a font accumulates more than 256 glyphs.
    /// 2. Redirects single-argument <c>TMP_FontAsset.CreateFontAsset(Font)</c> calls (such as FontMod)
    ///    from default 90px/1024x1024 (~81 CJK glyphs/atlas) to 36px/2048x2048 (~2,100+ CJK glyphs/atlas)
    ///    to keep nearly all common CJK characters on the first atlas.
    /// 3. Pre-batches multiple unseen dynamic glyphs inside <c>TMP_Text.ParseInputText</c> into a single
    ///    <c>TMP_FontAsset.TryAddCharacters(uint[], ...)</c> call instead of per-character font loads
    ///    and full-atlas texture uploads, and prewarms class/archetype glyphs when CharGen builds its list.
    /// 4. Caches FontMod <c>FontMapper.GetFontMapped</c> lookups by instance ID and deduplicates
    ///    unchanged <c>encounteredFonts.json</c> writes on scene load/unload.
    /// </summary>
    internal static class FastFontRendering
    {
        internal const string Owner = "PerformanceImprove.LoadCleanup.FastFontRendering";
        internal const int MaxKerningGlyphCount = 256;
        internal const int DynamicSamplingPointSize = 36;
        internal const int DynamicAtlasPadding = 4;
        internal const int DynamicAtlasSize = 2048;
        internal const int MaxPrewarmBatchSize = 1800;
        internal const int MinBatchGlyphThreshold = 2;

        private const string CommonUiPunctuation = "，。、：；！？（）【】《》“”‘’—…·+-×÷%「」『』";

        private sealed class MapperCache
        {
            internal readonly Dictionary<int, TMP_FontAsset> IdToMapped = new Dictionary<int, TMP_FontAsset>();
            internal int LastSavedCount = -1;
        }

        private static readonly object PatchLock = new object();
        private static readonly object ActiveFontsLock = new object();
        private static readonly ConditionalWeakTable<object, MapperCache> MapperCaches =
            new ConditionalWeakTable<object, MapperCache>();
        private static readonly List<WeakReference<TMP_FontAsset>> ActiveDynamicFonts =
            new List<WeakReference<TMP_FontAsset>>();
        private static readonly HashSet<int> ActiveDynamicFontIds = new HashSet<int>();

        [ThreadStatic] private static bool batchingGlyphs;
        [ThreadStatic] private static List<uint> scratchBatch;
        [ThreadStatic] private static HashSet<uint> scratchSeen;

        private static Harmony harmony;
        private static UnityModManager.ModEntry entry;
        private static bool installed;

        private static MethodInfo createFontAsset8Method;
        private static object sdfaaRenderMode;
        private static FieldInfo glyphIndexListField;
        private static FieldInfo newlyAddedGlyphsField;
        private static FieldInfo tmpTextField;
        private static FieldInfo tmpFontAssetField;
        private static FieldInfo tmpIsRichTextField;
        private static FieldInfo tmpFontStyleField;
        private static FieldInfo tmpInputSourceField;
        private static FieldInfo missingUnicodesField;
        private static FieldInfo classPhaseClassesField;
        private static FieldInfo classItemDisplayNameField;
        private static FieldInfo classItemClassField;
        private static PropertyInfo encounteredFontNamesProp;
        private static PropertyInfo fontModInstanceProp;
        private static PropertyInfo fontModDefaultMappingProp;
        private static PropertyInfo fontModDataModelAssetProp;
        private static bool fontModScanAttempted;

        internal static bool Enabled = true;
        internal static bool RuntimeOn = true;
        internal static long SkippedKerningRescans;
        internal static long OptimizedFontAssets;
        internal static long FontMapCacheHits;
        internal static long SkippedFontDiskSaves;
        internal static long BatchedGlyphCalls;
        internal static long BatchedGlyphCount;
        internal static long PrewarmedGlyphCount;
        internal static bool FontModPatched;
        internal static bool TextBatchPatched;
        internal static bool CharGenPrewarmPatched;
        internal static long Faults;
        internal static Exception LastError;
        internal static bool HasPatch => installed && harmony != null;

        internal static bool ShouldSkipRuntimeKerningRescan(bool enabled, bool runtimeOn, int glyphCount) =>
            enabled && runtimeOn && glyphCount > MaxKerningGlyphCount;

        internal static bool ShouldOptimizeDynamicAtlas(bool enabled, bool runtimeOn, bool hasFont) =>
            enabled && runtimeOn && hasFont;

        internal static bool ShouldSkipRedundantFontSave(bool enabled, bool runtimeOn, int lastSavedCount, int currentCount) =>
            enabled && runtimeOn && lastSavedCount >= 0 && currentCount == lastSavedCount;

        internal static int CollectMissingUnicodes(
            string text,
            bool isRichText,
            FontStyles fontStyle,
            Func<uint, bool> isKnown,
            List<uint> output,
            HashSet<uint> seen,
            int maxCount) =>
            CollectMissingUnicodesCore(text, isRichText, fontStyle, null, null, null, isKnown, output, seen, maxCount);

        internal static int CollectMissingUnicodesFlags(
            string text,
            bool isRichText,
            int fontStyleFlags,
            Func<uint, bool> isKnown,
            List<uint> output,
            HashSet<uint> seen,
            int maxCount) =>
            CollectMissingUnicodesCore(text, isRichText, (FontStyles)fontStyleFlags, null, null, null, isKnown, output, seen, maxCount);

        private static int CollectMissingUnicodesCore(
            string text,
            bool isRichText,
            FontStyles fontStyle,
            Dictionary<uint, TMP_Character> primaryLookup,
            Dictionary<uint, TMP_Character> targetLookup,
            HashSet<uint> knownMissing,
            Func<uint, bool> extraIsKnown,
            List<uint> output,
            HashSet<uint> seen,
            int maxCount)
        {
            if (string.IsNullOrEmpty(text) || output == null || seen == null)
                return 0;
            if (maxCount > 0 && output.Count >= maxCount)
                return 0;

            int startCount = output.Count;
            bool upper = (fontStyle & FontStyles.UpperCase) == FontStyles.UpperCase;
            bool lower = !upper && (fontStyle & FontStyles.LowerCase) == FontStyles.LowerCase;
            bool smallCaps = !upper && !lower && (fontStyle & FontStyles.SmallCaps) == FontStyles.SmallCaps;

            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (isRichText && c == '<')
                {
                    int limit = Math.Min(text.Length, i + 97);
                    int closeIndex = -1;
                    for (int j = i + 1; j < limit; j++)
                    {
                        char nc = text[j];
                        if (nc == '>')
                        {
                            closeIndex = j;
                            break;
                        }
                        if (nc == '<' || nc == '\r' || nc == '\n')
                            break;
                    }
                    if (closeIndex >= 0)
                    {
                        i = closeIndex;
                        continue;
                    }
                }

                uint codePoint;
                if (char.IsHighSurrogate(c))
                {
                    if (i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                    {
                        codePoint = (uint)char.ConvertToUtf32(c, text[i + 1]);
                        i++;
                    }
                    else
                    {
                        continue;
                    }
                }
                else if (char.IsLowSurrogate(c))
                {
                    continue;
                }
                else
                {
                    codePoint = c;
                }

                if (codePoint < 32u || codePoint == 127u)
                    continue;

                if (codePoint <= 0xFFFFu)
                {
                    char bmp = (char)codePoint;
                    if ((upper || smallCaps) && char.IsLower(bmp))
                        codePoint = char.ToUpper(bmp);
                    else if (lower && char.IsUpper(bmp))
                        codePoint = char.ToLower(bmp);
                }

                if (extraIsKnown != null)
                {
                    if (extraIsKnown(codePoint))
                        continue;
                }
                else
                {
                    if (targetLookup != null && targetLookup.ContainsKey(codePoint))
                        continue;
                    if (primaryLookup != null && primaryLookup.ContainsKey(codePoint))
                        continue;
                    if (knownMissing != null && knownMissing.Contains(codePoint))
                        continue;
                }

                if (seen.Add(codePoint))
                {
                    output.Add(codePoint);
                    if (maxCount > 0 && output.Count >= maxCount)
                        break;
                }
            }

            return output.Count - startCount;
        }

        internal static bool Initialize(UnityModManager.ModEntry modEntry, bool configuredEnabled)
        {
            entry = modEntry;
            Enabled = configuredEnabled;
            LastError = null;
            if (installed) return true;

            try
            {
                MethodInfo createFontAsset1 = AccessTools.DeclaredMethod(typeof(TMP_FontAsset), "CreateFontAsset", new[] { typeof(Font) })
                    ?? throw new MissingMethodException(typeof(TMP_FontAsset).FullName, "CreateFontAsset(Font)");

                createFontAsset8Method = typeof(TMP_FontAsset)
                    .GetMethods(BindingFlags.Public | BindingFlags.Static)
                    .FirstOrDefault(m =>
                    {
                        if (m.Name != "CreateFontAsset") return false;
                        ParameterInfo[] ps = m.GetParameters();
                        return ps.Length == 8 && ps[0].ParameterType == typeof(Font);
                    })
                    ?? throw new MissingMethodException(typeof(TMP_FontAsset).FullName, "CreateFontAsset(8 args)");

                Type renderModeType = createFontAsset8Method.GetParameters()[3].ParameterType;
                sdfaaRenderMode = Enum.Parse(renderModeType, "SDFAA")
                    ?? throw new InvalidOperationException("Failed to resolve GlyphRenderMode.SDFAA");

                MethodInfo registerFeatureUpdate = AccessTools.DeclaredMethod(
                        typeof(TMP_FontAsset),
                        "RegisterFontAssetForFontFeatureUpdate",
                        new[] { typeof(TMP_FontAsset) })
                    ?? throw new MissingMethodException(typeof(TMP_FontAsset).FullName, "RegisterFontAssetForFontFeatureUpdate");

                MethodInfo updateKerning0 = AccessTools.DeclaredMethod(
                        typeof(TMP_FontAsset),
                        "UpdateGlyphAdjustmentRecords",
                        Type.EmptyTypes)
                    ?? throw new MissingMethodException(typeof(TMP_FontAsset).FullName, "UpdateGlyphAdjustmentRecords()");

                glyphIndexListField = AccessTools.Field(typeof(TMP_FontAsset), "m_GlyphIndexList")
                    ?? throw new MissingFieldException(typeof(TMP_FontAsset).FullName, "m_GlyphIndexList");
                newlyAddedGlyphsField = AccessTools.Field(typeof(TMP_FontAsset), "m_GlyphIndexListNewlyAdded")
                    ?? throw new MissingFieldException(typeof(TMP_FontAsset).FullName, "m_GlyphIndexListNewlyAdded");

                harmony = new Harmony(Owner);
                harmony.Patch(
                    createFontAsset1,
                    prefix: new HarmonyMethod(typeof(FastFontRendering), nameof(CreateFontAssetPrefix)) { priority = Priority.First });
                harmony.Patch(
                    registerFeatureUpdate,
                    prefix: new HarmonyMethod(typeof(FastFontRendering), nameof(RegisterFontFeatureUpdatePrefix)) { priority = Priority.First });
                harmony.Patch(
                    updateKerning0,
                    prefix: new HarmonyMethod(typeof(FastFontRendering), nameof(UpdateGlyphAdjustmentRecordsPrefix)) { priority = Priority.First });

                InstallTextBatchPatch();
                InstallCharGenPrewarmPatch();

                fontModScanAttempted = false;
                TryPatchFontMod();
                installed = true;
                entry?.Logger?.Log("Fast font rendering installed (enabled=" + Enabled + ", FontMod=" + FontModPatched + ", batch=" + TextBatchPatched + ", prewarm=" + CharGenPrewarmPatched + ").");
                return true;
            }
            catch (Exception ex)
            {
                LastError = ex;
                entry?.Logger?.LogException(ex);
                Unload();
                return false;
            }
        }

        private static void InstallTextBatchPatch()
        {
            MethodInfo parseInputText = AccessTools.DeclaredMethod(typeof(TMP_Text), "ParseInputText", Type.EmptyTypes);
            tmpTextField = AccessTools.Field(typeof(TMP_Text), "m_text");
            tmpFontAssetField = AccessTools.Field(typeof(TMP_Text), "m_fontAsset");
            tmpIsRichTextField = AccessTools.Field(typeof(TMP_Text), "m_isRichText");
            tmpFontStyleField = AccessTools.Field(typeof(TMP_Text), "m_fontStyle");
            tmpInputSourceField = AccessTools.Field(typeof(TMP_Text), "m_inputSource");
            missingUnicodesField = AccessTools.Field(typeof(TMP_FontAsset), "m_MissingUnicodesFromFontFile");

            if (parseInputText != null && tmpTextField != null && tmpFontAssetField != null && tmpInputSourceField != null)
            {
                harmony.Patch(
                    parseInputText,
                    prefix: new HarmonyMethod(typeof(FastFontRendering), nameof(ParseInputTextPrefix)) { priority = Priority.First });
                TextBatchPatched = true;
            }
        }

        private static void InstallCharGenPrewarmPatch()
        {
            Type classPhaseVmType = AccessTools.TypeByName("Kingmaker.UI.MVVM._VM.CharGen.Phases.Class.CharGenClassPhaseVM");
            Type classItemVmType = AccessTools.TypeByName("Kingmaker.UI.MVVM._VM.CharGen.Phases.Class.CharGenClassSelectorItemVM");
            if (classPhaseVmType == null || classItemVmType == null) return;

            MethodInfo createClassList = AccessTools.DeclaredMethod(classPhaseVmType, "CreateClassListSelector", Type.EmptyTypes);
            classPhaseClassesField = AccessTools.Field(classPhaseVmType, "m_ClassesVMs");
            classItemDisplayNameField = AccessTools.Field(classItemVmType, "DisplayName");
            classItemClassField = AccessTools.Field(classItemVmType, "Class");

            if (createClassList != null && classPhaseClassesField != null && classItemDisplayNameField != null && classItemClassField != null)
            {
                harmony.Patch(
                    createClassList,
                    postfix: new HarmonyMethod(typeof(FastFontRendering), nameof(CreateClassListSelectorPostfix)) { priority = Priority.Last });
                CharGenPrewarmPatched = true;
            }
        }

        internal static bool Configure(bool value)
        {
            Enabled = value;
            return true;
        }

        internal static bool Toggle(bool runtimeOn)
        {
            RuntimeOn = runtimeOn;
            return true;
        }

        internal static void Unload()
        {
            installed = false;
            FontModPatched = false;
            TextBatchPatched = false;
            CharGenPrewarmPatched = false;
            fontModScanAttempted = false;
            try { harmony?.UnpatchAll(Owner); } catch { }
            harmony = null;
            createFontAsset8Method = null;
            sdfaaRenderMode = null;
            glyphIndexListField = null;
            newlyAddedGlyphsField = null;
            tmpTextField = null;
            tmpFontAssetField = null;
            tmpIsRichTextField = null;
            tmpFontStyleField = null;
            tmpInputSourceField = null;
            missingUnicodesField = null;
            classPhaseClassesField = null;
            classItemDisplayNameField = null;
            classItemClassField = null;
            encounteredFontNamesProp = null;
            fontModInstanceProp = null;
            fontModDefaultMappingProp = null;
            fontModDataModelAssetProp = null;
            batchingGlyphs = false;
            lock (ActiveFontsLock)
            {
                ActiveDynamicFonts.Clear();
                ActiveDynamicFontIds.Clear();
            }
        }

        private static bool ShouldSkipKerning(TMP_FontAsset fontAsset)
        {
            if (fontAsset == null || glyphIndexListField == null) return false;
            try
            {
                if (!(glyphIndexListField.GetValue(fontAsset) is List<uint> glyphs)) return false;
                if (!ShouldSkipRuntimeKerningRescan(Enabled, RuntimeOn, glyphs.Count)) return false;

                if (newlyAddedGlyphsField?.GetValue(fontAsset) is List<uint> newlyAdded && newlyAdded.Count > 0)
                    newlyAdded.Clear();

                Interlocked.Increment(ref SkippedKerningRescans);
                return true;
            }
            catch (Exception ex)
            {
                RecordFault("ShouldSkipKerning", ex);
                return false;
            }
        }

        private static bool RegisterFontFeatureUpdatePrefix(TMP_FontAsset fontAsset) => !ShouldSkipKerning(fontAsset);

        private static bool UpdateGlyphAdjustmentRecordsPrefix(TMP_FontAsset __instance) => !ShouldSkipKerning(__instance);

        private static bool CreateFontAssetPrefix(Font font, ref TMP_FontAsset __result)
        {
            if (!FontModPatched && !fontModScanAttempted)
                TryPatchFontMod();

            if (!ShouldOptimizeDynamicAtlas(Enabled, RuntimeOn, font != null) ||
                createFontAsset8Method == null ||
                sdfaaRenderMode == null)
            {
                return true;
            }

            try
            {
                object created = createFontAsset8Method.Invoke(null, new object[]
                {
                    font,
                    DynamicSamplingPointSize,
                    DynamicAtlasPadding,
                    sdfaaRenderMode,
                    DynamicAtlasSize,
                    DynamicAtlasSize,
                    AtlasPopulationMode.Dynamic,
                    true
                });

                if (created is TMP_FontAsset asset && asset != null)
                {
                    __result = asset;
                    Interlocked.Increment(ref OptimizedFontAssets);
                    return false;
                }
            }
            catch (Exception ex)
            {
                RecordFault("CreateFontAsset", ex);
            }

            return true;
        }

        private static bool IsDynamicFontWithSource(TMP_FontAsset asset) =>
            asset != null && asset.atlasPopulationMode == AtlasPopulationMode.Dynamic && asset.sourceFontFile != null;

        private static TMP_FontAsset ResolveDynamicFontAsset(TMP_FontAsset primary)
        {
            if (primary == null) return null;
            if (IsDynamicFontWithSource(primary)) return primary;

            List<TMP_FontAsset> fallbacks = primary.fallbackFontAssetTable;
            if (fallbacks != null)
            {
                for (int i = 0; i < fallbacks.Count; i++)
                {
                    TMP_FontAsset fb = fallbacks[i];
                    if (IsDynamicFontWithSource(fb)) return fb;
                }
            }

            try
            {
                List<TMP_FontAsset> globalFallbacks = TMP_Settings.fallbackFontAssets;
                if (globalFallbacks != null)
                {
                    for (int i = 0; i < globalFallbacks.Count; i++)
                    {
                        TMP_FontAsset fb = globalFallbacks[i];
                        if (IsDynamicFontWithSource(fb)) return fb;
                    }
                }
            }
            catch
            {
            }

            return null;
        }

        private static void TrackActiveDynamicFont(TMP_FontAsset fontAsset)
        {
            if (!IsDynamicFontWithSource(fontAsset)) return;
            int id = fontAsset.GetInstanceID();
            lock (ActiveFontsLock)
            {
                if (!ActiveDynamicFontIds.Add(id)) return;
                for (int i = ActiveDynamicFonts.Count - 1; i >= 0; i--)
                {
                    if (!ActiveDynamicFonts[i].TryGetTarget(out TMP_FontAsset existing) || existing == null)
                        ActiveDynamicFonts.RemoveAt(i);
                }
                if (ActiveDynamicFonts.Count < 16)
                    ActiveDynamicFonts.Add(new WeakReference<TMP_FontAsset>(fontAsset));
            }
        }

        private static void EnsureScratchBuffers(out List<uint> batch, out HashSet<uint> seen)
        {
            batch = scratchBatch ?? (scratchBatch = new List<uint>(128));
            seen = scratchSeen ?? (scratchSeen = new HashSet<uint>());
            batch.Clear();
            seen.Clear();
        }

        private static void ParseInputTextPrefix(object __instance)
        {
            if (!Enabled || !RuntimeOn || batchingGlyphs || __instance == null ||
                tmpTextField == null || tmpFontAssetField == null || tmpInputSourceField == null)
            {
                return;
            }

            try
            {
                int inputSource = Convert.ToInt32(tmpInputSourceField.GetValue(__instance));
                // TextInputBox (0) and TextString (3) populate from m_text in ParseInputText.
                if (inputSource != 0 && inputSource != 3) return;

                string text = tmpTextField.GetValue(__instance) as string;
                if (string.IsNullOrEmpty(text) || text.Length < MinBatchGlyphThreshold) return;

                TMP_FontAsset primary = tmpFontAssetField.GetValue(__instance) as TMP_FontAsset;
                TMP_FontAsset target = ResolveDynamicFontAsset(primary);
                if (target == null) return;

                TrackActiveDynamicFont(target);

                Dictionary<uint, TMP_Character> targetLookup = target.characterLookupTable;
                if (targetLookup == null) return;

                Dictionary<uint, TMP_Character> primaryLookup = ReferenceEquals(primary, target) ? null : primary.characterLookupTable;
                HashSet<uint> missingSet = missingUnicodesField?.GetValue(target) as HashSet<uint>;
                bool isRichText = tmpIsRichTextField != null && (bool)tmpIsRichTextField.GetValue(__instance);
                FontStyles style = tmpFontStyleField != null ? (FontStyles)tmpFontStyleField.GetValue(__instance) : FontStyles.Normal;

                EnsureScratchBuffers(out List<uint> batch, out HashSet<uint> seen);
                int collected = CollectMissingUnicodesCore(
                    text,
                    isRichText,
                    style,
                    primaryLookup,
                    targetLookup,
                    missingSet,
                    null,
                    batch,
                    seen,
                    0);
                if (collected < MinBatchGlyphThreshold)
                {
                    batch.Clear();
                    seen.Clear();
                    return;
                }

                batchingGlyphs = true;
                try
                {
                    target.TryAddCharacters(batch.ToArray(), out uint[] missingOut, includeFontFeatures: false);
                    int missingCount = missingOut?.Length ?? 0;
                    int added = Math.Max(0, batch.Count - missingCount);
                    Interlocked.Increment(ref BatchedGlyphCalls);
                    if (added > 0)
                        Interlocked.Add(ref BatchedGlyphCount, added);
                }
                finally
                {
                    batchingGlyphs = false;
                    batch.Clear();
                    seen.Clear();
                }
            }
            catch (Exception ex)
            {
                RecordFault("ParseInputText", ex);
            }
        }

        private static List<TMP_FontAsset> SnapshotCandidateDynamicFonts()
        {
            var result = new List<TMP_FontAsset>(4);
            var seenIds = new HashSet<int>();

            lock (ActiveFontsLock)
            {
                for (int i = ActiveDynamicFonts.Count - 1; i >= 0; i--)
                {
                    if (ActiveDynamicFonts[i].TryGetTarget(out TMP_FontAsset fa) && IsDynamicFontWithSource(fa))
                    {
                        if (seenIds.Add(fa.GetInstanceID()))
                            result.Add(fa);
                    }
                    else
                    {
                        ActiveDynamicFonts.RemoveAt(i);
                    }
                }
            }

            if (result.Count == 0 && fontModInstanceProp != null && fontModDefaultMappingProp != null && fontModDataModelAssetProp != null)
            {
                try
                {
                    object mapper = fontModInstanceProp.GetValue(null, null);
                    object mapping = mapper == null ? null : fontModDefaultMappingProp.GetValue(mapper, null);
                    if (mapping != null &&
                        fontModDataModelAssetProp.GetValue(mapping, null) is TMP_FontAsset mappedAsset &&
                        IsDynamicFontWithSource(mappedAsset) &&
                        seenIds.Add(mappedAsset.GetInstanceID()))
                    {
                        TrackActiveDynamicFont(mappedAsset);
                        result.Add(mappedAsset);
                    }
                }
                catch
                {
                }
            }

            if (result.Count == 0)
            {
                try
                {
                    TMP_FontAsset dflt = TMP_Settings.defaultFontAsset;
                    if (IsDynamicFontWithSource(dflt) && seenIds.Add(dflt.GetInstanceID()))
                    {
                        TrackActiveDynamicFont(dflt);
                        result.Add(dflt);
                    }
                    List<TMP_FontAsset> fallbacks = TMP_Settings.fallbackFontAssets;
                    if (fallbacks != null)
                    {
                        for (int i = 0; i < fallbacks.Count; i++)
                        {
                            TMP_FontAsset fb = fallbacks[i];
                            if (IsDynamicFontWithSource(fb) && seenIds.Add(fb.GetInstanceID()))
                            {
                                TrackActiveDynamicFont(fb);
                                result.Add(fb);
                            }
                        }
                    }
                }
                catch
                {
                }
            }

            return result;
        }

        private static void CreateClassListSelectorPostfix(object __instance)
        {
            if (!Enabled || !RuntimeOn || batchingGlyphs || __instance == null ||
                classPhaseClassesField == null || classItemDisplayNameField == null || classItemClassField == null)
            {
                return;
            }

            try
            {
                List<TMP_FontAsset> targets = SnapshotCandidateDynamicFonts();
                if (targets.Count == 0) return;

                if (!(classPhaseClassesField.GetValue(__instance) is IList items) || items.Count == 0)
                    return;

                for (int t = 0; t < targets.Count; t++)
                {
                    TMP_FontAsset target = targets[t];
                    Dictionary<uint, TMP_Character> targetLookup = target.characterLookupTable;
                    if (targetLookup == null) continue;
                    HashSet<uint> missingSet = missingUnicodesField?.GetValue(target) as HashSet<uint>;

                    EnsureScratchBuffers(out List<uint> batch, out HashSet<uint> seen);

                    for (uint ch = 32u; ch <= 126u && batch.Count < MaxPrewarmBatchSize; ch++)
                    {
                        if (targetLookup.ContainsKey(ch)) continue;
                        if (missingSet != null && missingSet.Contains(ch)) continue;
                        if (seen.Add(ch)) batch.Add(ch);
                    }

                    CollectMissingUnicodesCore(
                        CommonUiPunctuation,
                        false,
                        FontStyles.Normal,
                        null,
                        targetLookup,
                        missingSet,
                        null,
                        batch,
                        seen,
                        MaxPrewarmBatchSize);

                    for (int i = 0; i < items.Count && batch.Count < MaxPrewarmBatchSize; i++)
                    {
                        object item = items[i];
                        if (item == null) continue;

                        if (classItemDisplayNameField.GetValue(item) is string displayName)
                        {
                            CollectMissingUnicodesCore(
                                displayName,
                                true,
                                FontStyles.Normal,
                                null,
                                targetLookup,
                                missingSet,
                                null,
                                batch,
                                seen,
                                MaxPrewarmBatchSize);
                        }

                        if (batch.Count >= MaxPrewarmBatchSize) break;

                        if (classItemClassField.GetValue(item) is BlueprintCharacterClass cls)
                        {
                            CollectMissingUnicodesCore(
                                cls.Name,
                                true,
                                FontStyles.Normal,
                                null,
                                targetLookup,
                                missingSet,
                                null,
                                batch,
                                seen,
                                MaxPrewarmBatchSize);

                            var archetypes = cls.AvailableArchetypes;
                            for (int a = 0; a < archetypes.Length && batch.Count < MaxPrewarmBatchSize; a++)
                            {
                                BlueprintArchetype arch = archetypes[a];
                                if (arch == null || arch.HiddenInUI) continue;
                                CollectMissingUnicodesCore(
                                    arch.Name,
                                    true,
                                    FontStyles.Normal,
                                    null,
                                    targetLookup,
                                    missingSet,
                                    null,
                                    batch,
                                    seen,
                                    MaxPrewarmBatchSize);
                            }
                        }
                    }

                    if (batch.Count == 0)
                    {
                        seen.Clear();
                        continue;
                    }

                    var sw = Stopwatch.StartNew();
                    batchingGlyphs = true;
                    try
                    {
                        target.TryAddCharacters(batch.ToArray(), out uint[] missingOut, includeFontFeatures: false);
                        sw.Stop();
                        int missingCount = missingOut?.Length ?? 0;
                        int added = Math.Max(0, batch.Count - missingCount);
                        if (added > 0)
                        {
                            Interlocked.Add(ref PrewarmedGlyphCount, added);
                            entry?.Logger?.Log(
                                "FastFontRendering: prewarmed " + added +
                                " class/archetype glyphs for '" + target.name +
                                "' in " + sw.ElapsedMilliseconds + " ms.");
                        }
                    }
                    finally
                    {
                        batchingGlyphs = false;
                        batch.Clear();
                        seen.Clear();
                    }
                }
            }
            catch (Exception ex)
            {
                RecordFault("CreateClassListSelectorPrewarm", ex);
            }
        }

        private static void TryPatchFontMod()
        {
            if (FontModPatched || harmony == null) return;
            lock (PatchLock)
            {
                if (FontModPatched || harmony == null) return;
                fontModScanAttempted = true;

                try
                {
                    Assembly fontModAsm = null;
                    foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        if (asm == null || asm.IsDynamic) continue;
                        if (string.Equals(asm.GetName().Name, "FontMod", StringComparison.Ordinal))
                        {
                            fontModAsm = asm;
                            break;
                        }
                    }
                    if (fontModAsm == null) return;

                    Type mapperType = fontModAsm.GetType("FontMod.FontSwap.FontMapper", throwOnError: false);
                    if (mapperType == null) return;

                    fontModInstanceProp = AccessTools.Property(mapperType, "Instance");
                    fontModDefaultMappingProp = AccessTools.Property(mapperType, "DefaultFontMapping");
                    if (fontModDefaultMappingProp != null)
                        fontModDataModelAssetProp = AccessTools.Property(fontModDefaultMappingProp.PropertyType, "TMP_FontAsset");

                    MethodInfo getFontMapped = AccessTools.Method(mapperType, "GetFontMapped", new[] { typeof(TMP_FontAsset) });
                    if (getFontMapped != null)
                    {
                        harmony.Patch(
                            getFontMapped,
                            prefix: new HarmonyMethod(typeof(FastFontRendering), nameof(FontModGetMappedPrefix)) { priority = Priority.First },
                            postfix: new HarmonyMethod(typeof(FastFontRendering), nameof(FontModGetMappedPostfix)) { priority = Priority.Last });
                    }

                    var invalidatePostfix = new HarmonyMethod(typeof(FastFontRendering), nameof(FontModInvalidateCachePostfix))
                    {
                        priority = Priority.First
                    };
                    foreach (MethodInfo method in mapperType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                    {
                        if (method.DeclaringType != mapperType) continue;
                        if (method.Name == "SetFontMapping" ||
                            method.Name == "SetIgnored" ||
                            method.Name == "ToggleIgnored" ||
                            method.Name == "LoadFontMappings")
                        {
                            harmony.Patch(method, postfix: invalidatePostfix);
                        }
                    }

                    encounteredFontNamesProp = AccessTools.Property(mapperType, "EncounteredFontNames");
                    MethodInfo loadEncountered = AccessTools.Method(mapperType, "LoadEncounteredFontNames", Type.EmptyTypes);
                    if (loadEncountered != null)
                    {
                        harmony.Patch(
                            loadEncountered,
                            postfix: new HarmonyMethod(typeof(FastFontRendering), nameof(FontModLoadEncounteredPostfix)) { priority = Priority.Last });
                    }

                    MethodInfo saveEncountered = AccessTools.Method(mapperType, "SaveEncounteredFontNames", Type.EmptyTypes);
                    if (saveEncountered != null)
                    {
                        harmony.Patch(
                            saveEncountered,
                            prefix: new HarmonyMethod(typeof(FastFontRendering), nameof(FontModSaveEncounteredPrefix)) { priority = Priority.First });
                    }

                    FontModPatched = true;
                }
                catch (Exception ex)
                {
                    RecordFault("TryPatchFontMod", ex);
                }
            }
        }

        private static bool FontModGetMappedPrefix(object __instance, TMP_FontAsset gameFont, ref TMP_FontAsset __result, out int __state)
        {
            __state = 0;
            if (!Enabled || !RuntimeOn || __instance == null || gameFont == null) return true;

            int id = gameFont.GetInstanceID();
            MapperCache cache = MapperCaches.GetOrCreateValue(__instance);
            TMP_FontAsset cached;
            lock (cache.IdToMapped)
            {
                if (cache.IdToMapped.TryGetValue(id, out cached) && cached != null)
                {
                    __result = cached;
                    Interlocked.Increment(ref FontMapCacheHits);
                    return false;
                }
            }

            __state = id;
            return true;
        }

        private static void FontModGetMappedPostfix(object __instance, TMP_FontAsset __result, int __state)
        {
            if (__state == 0 || __instance == null || __result == null) return;
            TrackActiveDynamicFont(__result);
            MapperCache cache = MapperCaches.GetOrCreateValue(__instance);
            lock (cache.IdToMapped)
            {
                cache.IdToMapped[__state] = __result;
            }
        }

        private static void FontModInvalidateCachePostfix(object __instance)
        {
            if (__instance == null) return;
            if (MapperCaches.TryGetValue(__instance, out MapperCache cache))
            {
                lock (cache.IdToMapped)
                {
                    cache.IdToMapped.Clear();
                }
            }
        }

        private static int ReadEncounteredCount(object mapper)
        {
            if (mapper == null || encounteredFontNamesProp == null) return -1;
            try
            {
                if (encounteredFontNamesProp.GetValue(mapper, null) is ICollection<string> set)
                    return set.Count;
            }
            catch { }
            return -1;
        }

        private static void FontModLoadEncounteredPostfix(object __instance)
        {
            if (__instance == null) return;
            int count = ReadEncounteredCount(__instance);
            if (count >= 0)
            {
                MapperCache cache = MapperCaches.GetOrCreateValue(__instance);
                cache.LastSavedCount = count;
            }
        }

        private static bool FontModSaveEncounteredPrefix(object __instance)
        {
            if (__instance == null || !Enabled || !RuntimeOn) return true;
            int currentCount = ReadEncounteredCount(__instance);
            if (currentCount < 0) return true;

            MapperCache cache = MapperCaches.GetOrCreateValue(__instance);
            if (ShouldSkipRedundantFontSave(Enabled, RuntimeOn, cache.LastSavedCount, currentCount))
            {
                Interlocked.Increment(ref SkippedFontDiskSaves);
                return false;
            }

            cache.LastSavedCount = currentCount;
            return true;
        }

        private static void RecordFault(string source, Exception ex)
        {
            Interlocked.Increment(ref Faults);
            LastError = ex;
            try { entry?.Logger?.Log("FastFontRendering (" + source + "): " + ex); } catch { }
        }
    }
}
