using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Serialization;
using Kingmaker.Localization.Shared;
using PerformanceImprove;

internal static class Program
{
    private static int checks;
    private static void Check(bool value, string name) { if (!value) throw new Exception(name); checks++; Console.WriteLine("PASS " + name); }
    private sealed class Fake
    {
        internal readonly string Name;
        internal readonly List<string> Calls;
        internal bool FailInitialize, FailDisable, FailUnload, ThrowInitialize;
        internal Fake(string name, List<string> calls) { Name = name; Calls = calls; }
        internal FeatureSlot Slot() => new FeatureSlot(
            () => { Calls.Add(Name + ":init"); if (ThrowInitialize) throw new InvalidOperationException("failure"); return !FailInitialize; },
            value => { Calls.Add(Name + ":" + value); return value || !FailDisable; },
            () => { Calls.Add(Name + ":unload"); return !FailUnload; },
            dt => Calls.Add(Name + ":tick:" + dt));
    }
    private static int Main()
    {
        try
        {
            var calls = new List<string>(); var lifecycle = new Fake("life", calls); var npc = new Fake("npc", calls);
            var group = new FeatureGroup(lifecycle.Slot(), npc.Slot());
            Check(group.Enable(true, true) && group.Lifecycle.Active && group.Npc.Active, "both features initialize under one host");
            Check(calls.SequenceEqual(new[] { "life:init", "npc:init" }), "each feature initialized once");
            calls.Clear(); Check(group.Enable(true, true) && calls.Count == 0, "repeated enable does not duplicate initialization");
            Check(group.Lifecycle.Set(false) && !group.Lifecycle.Active && group.Npc.Active, "lifecycle switch leaves NPC feature active");
            calls.Clear(); group.Tick(1); Check(calls.SequenceEqual(new[] { "npc:tick:1" }), "only active feature updated");
            group.Lifecycle.Set(true); calls.Clear(); npc.FailDisable = true;
            Check(!group.Disable() && group.Enabled && group.Lifecycle.Active && group.Npc.Active, "NPC restoration refusal keeps master and lifecycle active");
            Check(calls.SequenceEqual(new[] { "npc:False" }), "failed NPC disable does not touch lifecycle tracking");
            npc.FailDisable = false; calls.Clear();
            Check(group.Disable() && !group.Enabled && !group.Lifecycle.Active && !group.Npc.Active, "master disable turns off both features");
            Check(calls.SequenceEqual(new[] { "npc:False", "life:False" }), "NPC models restored before lifecycle cleanup disabled");
            calls.Clear(); group.Tick(1); Check(calls.Count == 0, "disabled master performs no feature updates");
            Check(group.Enable(true, false) && group.Lifecycle.Active && !group.Npc.Active, "master reenable honors individual settings");
            calls.Clear(); npc.FailUnload = true;
            Check(!group.Unload() && group.Lifecycle.Active && calls.SequenceEqual(new[] { "npc:unload" }), "NPC unload refusal preserves remaining host");
            npc.FailUnload = false; calls.Clear();
            Check(group.Unload() && calls.SequenceEqual(new[] { "npc:unload", "life:unload" }), "unload order preserves NPC ownership until restored");
            calls.Clear(); group.Unload(); Check(calls.Count == 0, "repeated unload is idempotent");
            lifecycle = new Fake("life", calls); npc = new Fake("npc", calls) { FailInitialize = true };
            group = new FeatureGroup(lifecycle.Slot(), npc.Slot());
            Check(group.Enable(true, true) && group.Lifecycle.Active && !group.Npc.Active && group.Npc.Error != null, "NPC incompatibility does not disable working lifecycle feature");
            npc.FailInitialize = false;
            Check(group.Npc.Set(true) && group.Npc.Active && group.Npc.Error == null, "failed feature initialization can be retried");
            group.Unload();
            lifecycle = new Fake("life", calls) { ThrowInitialize = true }; npc = new Fake("npc", calls) { FailInitialize = true };
            group = new FeatureGroup(lifecycle.Slot(), npc.Slot());
            Check(!group.Enable(true, true) && !group.Enabled && !group.Lifecycle.Initialized && !group.Npc.Initialized, "both rejected initializations fail the host cleanly");
            Check(group.Enable(false, false) && group.Enabled, "all features off is a valid configuration");

            var configuration = new Configuration { LifecycleCleanup = false, DeferredNpcViews = true };
            configuration.Npc.ProfileOnly = true; configuration.Npc.AllNonPartyNpcs = false; configuration.Npc.PrewarmRadius = 73;
            var serializer = new XmlSerializer(typeof(Configuration)); string xml;
            using (var writer = new StringWriter()) { serializer.Serialize(writer, configuration); xml = writer.ToString(); }
            Configuration restored; using (var reader = new StringReader(xml)) restored = (Configuration)serializer.Deserialize(reader);
            Check(!restored.LifecycleCleanup && restored.DeferredNpcViews && restored.Npc.ProfileOnly && !restored.Npc.AllNonPartyNpcs && restored.Npc.PrewarmRadius == 73,
                "single XML configuration round-trips both independent features and NPC settings");
            var assembly = typeof(PerformanceImprove.Main).Assembly;
            Check(assembly.GetName().Name == "PerformanceImprove" && typeof(WrathLifecycleFix.Main).Assembly == assembly && typeof(WrathDeferredNpcViews.Main).Assembly == assembly,
                "both feature implementations compiled into the single renamed assembly");
            Check(!assembly.GetReferencedAssemblies().Any(a => a.Name == "WrathLifecycleFix" || a.Name == "WrathDeferredNpcViews"), "no standalone feature DLL dependency remains");
            Check(PerformanceImprove.Main.LifecycleOwner != PerformanceImprove.Main.NpcOwner && PerformanceImprove.Main.LifecycleOwner.StartsWith("PerformanceImprove.") &&
                PerformanceImprove.Main.NpcOwner.StartsWith("PerformanceImprove."), "independent Harmony ownership uses the new Mod identity");

            RunLocalizationChecks();
            Console.WriteLine($"{checks} checks passed"); return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }

    private static void RunLocalizationChecks()
    {
        Check(UiLanguage.Normalize(null) == "auto" &&
              UiLanguage.Normalize("") == "auto" &&
              UiLanguage.Normalize("   ") == "auto" &&
              UiLanguage.Normalize("auto") == "auto" &&
              UiLanguage.Normalize("AUTO") == "auto" &&
              UiLanguage.Normalize("fr") == "auto",
            "UiLanguage.Normalize maps empty/auto/unknown to auto");
        Check(UiLanguage.Normalize("zh") == "zh" &&
              UiLanguage.Normalize(" zh-CN ") == "zh" &&
              UiLanguage.Normalize("zhcn") == "zh" &&
              UiLanguage.Normalize("cn") == "zh" &&
              UiLanguage.Normalize("Chinese") == "zh",
            "UiLanguage.Normalize maps Chinese aliases to zh");
        Check(UiLanguage.Normalize("en") == "en" &&
              UiLanguage.Normalize("en-GB") == "en" &&
              UiLanguage.Normalize("en-US") == "en" &&
              UiLanguage.Normalize("ENGLISH") == "en",
            "UiLanguage.Normalize maps English aliases to en");

        Check(L10n.ResolveIsChinese("zh", Locale.enGB, Locale.enGB, "en-US", false),
            "L10n explicit zh overrides English game locale and UI culture");
        Check(!L10n.ResolveIsChinese("en", Locale.zhCN, Locale.zhCN, "zh-CN", true),
            "L10n explicit en overrides Chinese game locale and UI culture");
        Check(L10n.ResolveIsChinese("auto", Locale.zhCN, Locale.enGB, "en-US", false),
            "L10n auto follows Locale.zhCN");
        Check(!L10n.ResolveIsChinese("auto", Locale.enGB, Locale.zhCN, "zh-CN", true),
            "L10n auto follows Locale.enGB");
        Check(L10n.ResolveIsChinese("auto", Locale.Sound, Locale.zhCN, "en-US", false),
            "L10n auto falls back from Locale.Sound to Chinese pack locale");
        Check(!L10n.ResolveIsChinese("auto", Locale.Sound, Locale.enGB, "zh-CN", true),
            "L10n auto falls back from Locale.Sound to English pack locale");
        Check(L10n.ResolveIsChinese("auto", Locale.Sound, Locale.Sound, "zh-CN", false),
            "L10n auto falls back to zh UI culture when both locales are Sound");
        Check(!L10n.ResolveIsChinese("auto", Locale.Sound, Locale.Sound, "en-US", true),
            "L10n auto falls back to non-zh UI culture when both locales are Sound");
        Check(L10n.ResolveIsChinese("auto", null, null, null, true) &&
              !L10n.ResolveIsChinese("auto", null, null, null, false),
            "L10n auto falls back to system language flag when locale and UI culture are unavailable");

        int keyCount = 0;
        foreach (string key in L10n.AllKeys)
        {
            keyCount++;
            var (zh, en) = L10n.GetPair(key);
            if (string.IsNullOrWhiteSpace(zh) || !zh.Any(c => c >= '\u4e00' && c <= '\u9fff'))
                throw new Exception("Chinese translation missing or contains no CJK characters for key: " + key);
            if (string.IsNullOrWhiteSpace(en) || en.Any(c => c >= '\u4e00' && c <= '\u9fff'))
                throw new Exception("English translation missing or contains CJK characters for key: " + key);

            var zhPlaceholders = Regex.Matches(zh, @"\{(\d+)\}").Cast<Match>().Select(m => m.Groups[1].Value).Distinct().OrderBy(x => x).ToArray();
            var enPlaceholders = Regex.Matches(en, @"\{(\d+)\}").Cast<Match>().Select(m => m.Groups[1].Value).Distinct().OrderBy(x => x).ToArray();
            if (!zhPlaceholders.SequenceEqual(enPlaceholders))
                throw new Exception("Format placeholder mismatch between zh and en for key: " + key);
        }
        Check(keyCount >= 40, $"all {keyCount} bilingual L10n keys have valid zh/en text and matching format placeholders");

        var serializer = new XmlSerializer(typeof(Configuration));
        Check(new Configuration().UiLanguage == "auto", "Configuration.UiLanguage defaults to auto");

        foreach (string mode in new[] { "zh", "en" })
        {
            var cfg = new Configuration { UiLanguage = mode };
            string xml;
            using (var writer = new StringWriter()) { serializer.Serialize(writer, cfg); xml = writer.ToString(); }
            Configuration parsed;
            using (var reader = new StringReader(xml)) parsed = (Configuration)serializer.Deserialize(reader);
            Check(parsed.UiLanguage == mode, $"Configuration XML round-trips UiLanguage={mode}");
        }

        const string legacyXml = @"<?xml version=""1.0"" encoding=""utf-8""?>
<Configuration xmlns:xsd=""http://www.w3.org/2001/XMLSchema"" xmlns:xsi=""http://www.w3.org/2001/XMLSchema-instance"">
  <LifecycleCleanup>true</LifecycleCleanup>
</Configuration>";
        using (var reader = new StringReader(legacyXml))
        {
            var legacyParsed = (Configuration)serializer.Deserialize(reader);
            Check(legacyParsed.UiLanguage == "auto", "Configuration XML without UiLanguage deserializes with default auto");
        }
    }
}
