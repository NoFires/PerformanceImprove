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
            Check(!new Configuration().LazyPartyBuffs, "party overflow is opt-in");
            Check(PartyBuffLayout.Visible(false, 6) == 6 && PartyBuffLayout.Visible(false, 7) == 5,
                "six icons fit and overflow reserves the trigger");
            Check(PartyBuffLayout.Visible(true, 5) == 0 && PartyBuffLayout.Visible(false, 0) == 0,
                "pet and empty bars have no main icons");
            Check(PartyBuffLayout.Required(false, 30, false) == 5 && PartyBuffLayout.Required(false, 30, true) == 30 &&
                PartyBuffLayout.Required(true, 30, false) == 0 && PartyBuffLayout.Required(true, 30, true) == 30,
                "collapse and expand size the party and pet widget pools");
            PartyBuffChecks.Run(Check);
            RuntimeBudgetChecks.Run(Check);
            GameplayChecks.Run(Check);
            FrustumChecks.Run(Check);
            var tuned = new Configuration { SpellbookCopyFast = false, MerchantSaleCleanup = false, IncrementalGc = false,
                Diagnostics = false, TextureWaitBurst = 3, Npc = new WrathDeferredNpcViews.Settings { PrewarmRadius = 92 } };
            PerformanceProfile.Apply(tuned, Preset.Conservative);
            Check(!tuned.SkipSaveGc && !tuned.LazyPlaceholderLevelUp && !tuned.Npc.AllNonPartyNpcs &&
                !tuned.ReuseCharacterAtlases && tuned.Npc.PrewarmRadius >= 45, "conservative preset keeps native save GC and level-up");
            PerformanceProfile.Apply(tuned, Preset.Balanced);
            Check(tuned.SkipSaveGc && tuned.LazyPlaceholderLevelUp && !tuned.FastProgressionPanel &&
                tuned.Npc.PrewarmRadius == 45, "balanced preset keeps experimental optimizations off");
            PerformanceProfile.Apply(tuned, Preset.Aggressive);
            Check(tuned.FastProgressionPanel && tuned.ReuseCharacterAtlases && tuned.FastCustomNpcPortraits &&
                tuned.AdaptiveNpcWarmup && !tuned.SpellbookCopyFast && !tuned.MerchantSaleCleanup &&
                !tuned.IncrementalGc && !tuned.Diagnostics, "presets leave data cleanup, boot settings, spellbooks and diagnostics untouched");
            var profileXml = new XmlSerializer(typeof(Configuration));
            using (var buffer = new StringWriter())
            {
                profileXml.Serialize(buffer, tuned);
                var untuned = (Configuration)profileXml.Deserialize(new StringReader(buffer.ToString()));
                PerformanceProfile.Apply(untuned, Preset.Custom);
                Check(untuned.Npc.PrewarmRadius == 92 && untuned.TextureWaitBurst == 3 &&
                    !untuned.FastCustomNpcPortraits && untuned.BeforePreset == null, "custom preset survives multiple switches and a save/reload");
            }
            var calls = new List<string>(); var lifecycle = new Fake("life", calls); var npc = new Fake("npc", calls);
            var group = new FeatureGroup(lifecycle.Slot(), npc.Slot(), friendlyAuraScans: new Fake("aura", calls).Slot());
            Check(group.Enable(true, true) && group.Lifecycle.Active && group.Npc.Active, "both features initialize under one host");
            Check(calls.SequenceEqual(new[] { "life:init", "npc:init" }), "each feature initialized once");
            calls.Clear(); Check(group.Enable(true, true) && calls.Count == 0, "repeated enable does not duplicate initialization");
            Check(group.Lifecycle.Set(false) && !group.Lifecycle.Active && group.Npc.Active, "lifecycle switch leaves NPC feature active");
            calls.Clear(); group.Tick(1); Check(calls.SequenceEqual(new[] { "npc:tick:1" }), "only active feature updated");
            group.Lifecycle.Set(true); calls.Clear(); npc.FailDisable = true;
            Check(!group.Disable() && group.Enabled && group.Lifecycle.Active && group.Npc.Active, "NPC restoration refusal keeps master and lifecycle active");
            Check(calls.SequenceEqual(new[] { "npc:False" }), "failed NPC disable does not touch lifecycle tracking");
            npc.FailDisable = false; calls.Clear();
            lifecycle.FailDisable = true;
            Check(!group.Disable() && group.Enabled && group.Lifecycle.Active && group.Npc.Active &&
                calls.SequenceEqual(new[] { "npc:False", "life:False", "npc:True" }),
                "later disable refusal restores previously active slots in reverse order");
            lifecycle.FailDisable = false; calls.Clear();
            Check(!group.Disable(() => false) && group.Enabled && group.Lifecycle.Active && group.Npc.Active &&
                calls.SequenceEqual(new[] { "npc:False", "life:False", "life:True", "npc:True" }),
                "dispatcher detach failure keeps the original set of features running");
            calls.Clear();
            Check(group.Disable() && !group.Enabled && !group.Lifecycle.Active && !group.Npc.Active, "master disable turns off both features");
            Check(calls.SequenceEqual(new[] { "npc:False", "life:False" }), "NPC models restored before lifecycle cleanup disabled");
            calls.Clear(); group.Tick(1); Check(calls.Count == 0, "disabled master performs no feature updates");
            Check(group.Enable(true, false) && group.Lifecycle.Active && !group.Npc.Active, "master reenable honors individual settings");
            Check(group.Npc.Set(true) && group.FriendlyAuraScans.Set(true), "NPC and aura active for refusal checks");
            calls.Clear(); npc.FailDisable = true;
            Check(!group.Disable() && group.FriendlyAuraScans.Active && calls.SequenceEqual(new[] { "npc:False" }),
                "NPC disable refusal never detaches aura scans");
            npc.FailDisable = false;
            calls.Clear();
            Check(!group.Disable(() => false) && group.FriendlyAuraScans.Active && group.Npc.Active &&
                calls.SequenceEqual(new[] { "npc:False", "life:False", "aura:False", "aura:True", "life:True", "npc:True" }),
                "dispatcher refusal restores aura scans and the original active slots");
            calls.Clear(); npc.FailUnload = true;
            Check(!group.Unload() && group.Lifecycle.Active && calls.SequenceEqual(new[] { "npc:unload" }), "NPC unload refusal preserves remaining host");
            Check(group.Enabled && group.FriendlyAuraScans.Active && group.FriendlyAuraScans.Initialized,
                "NPC unload refusal leaves aura scans active");
            npc.FailUnload = false; calls.Clear();
            Check(group.Unload() && calls.SequenceEqual(new[] { "npc:unload", "life:unload", "aura:unload" }), "unload order preserves NPC ownership until restored");
            Check(!group.FriendlyAuraScans.Initialized, "successful retry unloads aura scans");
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

            var brokenLog = new Fake("log", calls) { ThrowInitialize = true };
            group = new FeatureGroup(new Fake("life", calls).Slot(), npc.Slot(), diagnostics: brokenLog.Slot());
            Check(group.Enable(true, false, diagnostics: true) && group.Lifecycle.Active &&
                !group.Diagnostics.Active && group.Diagnostics.Error != null,
                "a failed diagnostic sink cannot block performance features");
            group.Unload();
            Check(!group.Enable(false, false, diagnostics: true) && !group.Enabled,
                "diagnostics-only failure reports an inactive host");
            Check(group.Diagnostics.Set(false) && group.Diagnostics.Error == null,
                "unchecking a failed feature dismisses its stale error");
            var spell = new Fake("spell", calls);
            group = new FeatureGroup(lifecycle.Slot(), npc.Slot(), diagnostics: brokenLog.Slot(), spellbook: spell.Slot());
            Check(group.Enable(false, false, spellbook: true) && group.Spellbook.Active && !group.Diagnostics.Initialized,
                "spellbook-only mode installs without opening diagnostics");
            brokenLog.ThrowInitialize = false;
            Check(group.Diagnostics.Set(true) && group.Diagnostics.Set(false) && group.Spellbook.Active,
                "switching diagnostics on and off leaves preview optimization active");
            Check(group.Diagnostics.Set(true) && group.Spellbook.Set(false) && group.Diagnostics.Active,
                "switching spellbook optimization off leaves logging active");
            Check(group.Disable() && group.Enable(false, false, diagnostics: true, spellbook: true) &&
                group.Spellbook.Active && group.Diagnostics.Active && group.Unload() &&
                !group.Spellbook.Initialized && !group.Diagnostics.Initialized,
                "master re-enable and unload manage both independent slots");
            var spellSlot = spell.Slot();
            bool observed = false;
            bool OpenLog() { observed = spellSlot.Active; return true; }
            var logSlot = new FeatureSlot(OpenLog, active => !active || OpenLog(), () => true, _ => { });
            group = new FeatureGroup(lifecycle.Slot(), npc.Slot(), diagnostics: logSlot, spellbook: spellSlot);
            Check(group.Enable(false, false, diagnostics: true, spellbook: true) && observed,
                "session starts after spellbook installation and records its active state");
            observed = false;
            Check(!group.Disable(() => false) && observed && group.Disable(),
                "reopened session sees active spellbook when dispatcher shutdown is refused");
            Check(group.Enable(false, false, diagnostics: true) && !observed && group.Unload(),
                "a later session sees the disabled spellbook state");
            spell.FailInitialize = true;
            Check(group.Enable(false, false, diagnostics: true, spellbook: true) && !observed &&
                spellSlot.Error != null && group.Unload(), "a rejected spellbook install cannot mark a session as optimized");
            group = new FeatureGroup(lifecycle.Slot(), npc.Slot(), progression: new Fake("panel", calls).Slot());
            Check(group.Enable(false, false, progression: true) && group.Progression.Active &&
                group.Disable() && !group.Progression.Active && group.Unload() && !group.Progression.Initialized,
                "only the progression panel can be selected and released independently");

            calls.Clear();
            group = new FeatureGroup(new Fake("life", calls).Slot(), new Fake("npc", calls).Slot(),
                lazyPartyBuffs: new Fake("buffs", calls).Slot());
            Check(group.LazyPartyBuffs.Set(true) && group.Enable(true, true) && group.Disable() &&
                !group.LazyPartyBuffs.Active && group.Unload() && !group.LazyPartyBuffs.Initialized &&
                calls.SequenceEqual(new[] { "buffs:init", "life:init", "npc:init", "npc:False", "life:False",
                    "buffs:False", "npc:unload", "life:unload", "buffs:unload" }),
                "party buffs follow host enable, disable and unload order");

            group = new FeatureGroup(new Fake("life", calls).Slot(), new Fake("npc", calls).Slot(),
                friendlyAuraScans: new Fake("aura", calls).Slot(), lazyPartyBuffs: new Fake("buffs", calls).Slot());
            Check(group.LazyPartyBuffs.Set(true) && group.FriendlyAuraScans.Set(true) && group.Enable(true, true) &&
                !group.Disable(() => false) && group.LazyPartyBuffs.Active && group.FriendlyAuraScans.Active &&
                group.Disable() && group.Unload() && !group.LazyPartyBuffs.Initialized && !group.FriendlyAuraScans.Initialized,
                "both optional patches survive refused shutdown and unload together on retry");

            var configuration = new Configuration { LifecycleCleanup = false, DeferredNpcViews = true,
                LazyPartyBuffs = true, FriendlyAuraScans = true };
            configuration.Npc.ProfileOnly = true; configuration.Npc.AllNonPartyNpcs = false; configuration.Npc.PrewarmRadius = 73;
            var serializer = new XmlSerializer(typeof(Configuration)); string xml;
            using (var writer = new StringWriter()) { serializer.Serialize(writer, configuration); xml = writer.ToString(); }
            Configuration restored; using (var reader = new StringReader(xml)) restored = (Configuration)serializer.Deserialize(reader);
            Check(restored.LazyPartyBuffs && restored.FriendlyAuraScans, "both opt-in settings survive XML round trips");
            Check(!restored.LifecycleCleanup && restored.DeferredNpcViews && restored.Npc.ProfileOnly && !restored.Npc.AllNonPartyNpcs && restored.Npc.PrewarmRadius == 73,
                "single XML configuration round-trips both independent features and NPC settings");
            var assembly = typeof(PerformanceImprove.Main).Assembly;
            Check(assembly.GetName().Name == "PerformanceImprove" && typeof(WrathLifecycleFix.Main).Assembly == assembly && typeof(WrathDeferredNpcViews.Main).Assembly == assembly,
                "both feature implementations compiled into the single renamed assembly");
            Check(!assembly.GetReferencedAssemblies().Any(a => a.Name == "WrathLifecycleFix" || a.Name == "WrathDeferredNpcViews"), "no standalone feature DLL dependency remains");
            Check(PerformanceImprove.Main.LifecycleOwner != PerformanceImprove.Main.NpcOwner && PerformanceImprove.Main.LifecycleOwner.StartsWith("PerformanceImprove.") &&
                PerformanceImprove.Main.NpcOwner.StartsWith("PerformanceImprove."), "independent Harmony ownership uses the new Mod identity");

            Check(AuraSchedule.Eligible(true, true, false) && !AuraSchedule.Eligible(false, true, false) &&
                !AuraSchedule.Eligible(true, false, false) && !AuraSchedule.Eligible(true, true, true),
                "exclude mixed or hostile effects, non-player casters and tactical combat");
            Check(!new Configuration().FriendlyAuraScans, "friendly aura scans are opt-in");
            Check(AuraSchedule.Due(-1, 0, false, false) && AuraSchedule.Due(100, 2, true, true) &&
                AuraSchedule.Due(100, 101, true, false) && AuraSchedule.Due(100, 101, false, true),
                "first scan, frame reset and combat transitions are immediate");
            Check(!AuraSchedule.Due(100, 105, true, true) && AuraSchedule.Due(100, 106, true, true) &&
                !AuraSchedule.Due(100, 119, false, false) && AuraSchedule.Due(100, 120, false, false),
                "combat and exploration scan intervals");
            AuraChecks.Run(Check);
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

            var zhPlaceholders = Regex.Matches(zh, @"\{(\d+)(?::[^}]+)?\}").Cast<Match>().Select(m => m.Groups[1].Value).Distinct().OrderBy(x => x).ToArray();
            var enPlaceholders = Regex.Matches(en, @"\{(\d+)(?::[^}]+)?\}").Cast<Match>().Select(m => m.Groups[1].Value).Distinct().OrderBy(x => x).ToArray();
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
            Check(legacyParsed.SpellbookCopyFast && legacyParsed.Diagnostics, "old settings preserve spellbook and diagnostic defaults");
            Check(!legacyParsed.FastProgressionPanel && !legacyParsed.DiagnosticsLightweight,
                "legacy settings do not opt into experimental refresh or light diagnostics");
            Check(legacyParsed.RuntimeOptimizations && legacyParsed.SharedFrameBudget &&
                !legacyParsed.MainThreadDiagnostics && !legacyParsed.ReuseSkeletonJobs,
                "legacy settings keep profiling and native skeleton reuse opt-in");
        }
        foreach (bool logging in new[] { false, true })
        {
            string xml = $"<Configuration><Diagnostics>{logging.ToString().ToLowerInvariant()}</Diagnostics>" +
                $"<SpellbookCopyFast>{(!logging).ToString().ToLowerInvariant()}</SpellbookCopyFast></Configuration>";
            using (var reader = new StringReader(xml))
            {
                var cfg = (Configuration)serializer.Deserialize(reader);
                Check(cfg.Diagnostics == logging && cfg.SpellbookCopyFast != logging, "legacy diagnostic and spellbook settings remain independent");
            }
        }
        Check(L10n.Format("frames.stats", true, 1, 20.34, 60.0, 16.0, 17.0, 18.0, 108.0, 2, 1).Contains("60.0 FPS") &&
              L10n.Format("frames.stats", false, 2, 1.5, 55.3, 16.1, 17.2, 18.5, 120.0, 1, 1).Contains("18.5 ms"),
            "both live frame readouts format the same numeric counters");
    }
}
