using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using HarmonyLib;
using Kingmaker.EntitySystem.Persistence;
using Kingmaker.Modding;
using Kingmaker.UI.MVVM._VM.ServiceWindows.CharacterInfo.Sections.Progression.Main;
using Kingmaker.UnitLogic;
using PerformanceImprove;
using PerformanceImprove.Diagnostics;
using UnityModManagerNet;

internal static class ProbeChecks
{
    // Unity internal calls and static initializers cannot run under the desktop CLR.
    private static readonly string[] UnityOnly =
    {
        "Kingmaker.Controllers.EntityCreationController.SpawnUnit/6:SecurityException",
        "Kingmaker.EntitySystem.Persistence.AreaDataStash.UnstashAreaState/1:TypeInitializationException",
        "Kingmaker.EntitySystem.Persistence.AreaDataStash.StashAreaState/2:TypeInitializationException",
        "Kingmaker.EntitySystem.Persistence.Scenes.SceneLoader.LoadSceneEntities/2:SecurityException",
        "Kingmaker.BundlesLoading.BundlesLoadService.RequestBundle/1:SecurityException",
        "TMPro.TMP_FontAsset.TryAddCharacterInternal/2:SecurityException",
        "TMPro.TMP_FontAsset.TryAddCharacters/3:SecurityException",
        "TMPro.TextMeshProUGUI.SetArraySizes/1:SecurityException",
        "TMPro.TextMeshProUGUI.LoadFontAsset/0:SecurityException",
        "Kingmaker.UI.MVVM._PCView.CharGen.Phases.Class.CharGenClassSelectorItemPCView.BindViewImplementation/0:SecurityException",
        "Kingmaker.UI.MVVM._PCView.CharGen.Phases.Class.CharGenClassSelectorItemPCView.RefreshView/0:SecurityException",
        "light:SecurityException"
    };

    private static bool HasProbe(MethodBase method) =>
        Harmony.GetPatchInfo(method)?.Owners.Contains(ProbeHost.HarmonyId) == true;

    private static int unpatchAttempts;
    private static void FailFirstUnpatch(string __0)
    {
        if (__0 == ProbeHost.HarmonyId && ++unpatchAttempts == 1)
            throw new InvalidOperationException("probe cleanup test");
    }

    internal static void Run(Action<bool, string> check)
    {
        Assembly.Load("Unity.TextMeshPro");
        Assembly.Load("Owlcat.Runtime.UI");
        VerifyModSet(check);
        Verify(check, lightweight: true, probesFirst: false);
        Verify(check, lightweight: false, probesFirst: false);
        Verify(check, lightweight: false, probesFirst: true);
    }

    private static void VerifyModSet(Action<bool, string> check)
    {
        T Blank<T>() => (T)FormatterServices.GetUninitializedObject(typeof(T));
        var active = AccessTools.Field(typeof(UnityModManager.ModEntry), "mActive");
        UnityModManager.ModEntry Mod(string id, bool running)
        {
            var mod = Blank<UnityModManager.ModEntry>();
            AccessTools.Field(mod.GetType(), "Info").SetValue(mod, new UnityModManager.ModInfo { Id = id, Version = "1" });
            active.SetValue(mod, running);
            mod.Enabled = !running;
            return mod;
        }
        OwlcatModification Owl(string name)
        {
            var mod = Blank<OwlcatModification>();
            AccessTools.Field(mod.GetType(), "Manifest").SetValue(mod,
                new OwlcatModificationManifest { UniqueName = name, Version = "1.1Zws" });
            return mod;
        }

        var manager = Blank<OwlcatModificationsManager>();
        var singleton = AccessTools.Field(manager.GetType(), "s_Instance");
        var applied = AccessTools.Field(manager.GetType(), "<AppliedModifications>k__BackingField");
        var previous = singleton.GetValue(null);
        var entries = UnityModManager.modEntries;
        var original = entries.ToArray();
        var owner = Mod("PI", false);
        var host = new ProbeHost(owner, 2, 1);
        string path = Path.Combine(Path.GetTempPath(), "pi-mods-" + Guid.NewGuid().ToString("N") + ".jsonl");
        var method = AccessTools.Method(typeof(ProbeHost), "TryWriteModSet");
        check(method != null, "diagnostics have a delayed mod inventory");
        void Sample() => method.Invoke(host, new object[] { 3d });
        try
        {
            using var sink = new LogSink(path, 1 << 20);
            using var reader = new StreamReader(File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
            AccessTools.Field(typeof(ProbeHost), "sink").SetValue(host, sink);
            entries.Clear();
            entries.AddRange(new[] { Mod("Z", true), Mod("disabled", false), Mod("A", true) });
            singleton.SetValue(null, null);
            active.SetValue(owner, true);
            Sample();
            check(singleton.GetValue(null) == null && sink.Records == 0, "mod inventory does not create the Owlcat singleton");
            singleton.SetValue(null, manager);
            Sample();
            AccessTools.Field(manager.GetType(), "m_Started").SetValue(manager, true);
            active.SetValue(owner, false);
            Sample();
            check(sink.Records == 0, "inventory waits for manager startup and UMM activation");
            active.SetValue(owner, true);
            string Row(params OwlcatModification[] mods)
            {
                applied.SetValue(manager, mods);
                AccessTools.Field(typeof(ProbeHost), "modSetWritten").SetValue(host, false);
                long count = sink.Records;
                Sample();
                Sample();
                check(sink.Records == count + 1, "one inventory per log");
                return reader.ReadLine();
            }
            var last = Owl("Last");
            check(Row(Owl("First"), last).Contains("\"k\":\"mod_set\",\"umm\":\"Z@1; A@1\",\"owlcat\":\"First@1.1Zws; Last@1.1Zws\",\"complete\":true"),
                "active UMM entries and applied Owlcat mods retain loader order and version text");
            entries.Clear();
            check(Row().Contains("\"umm\":\"\",\"owlcat\":\"\",\"complete\":true"), "a known empty inventory is comparable");
            check(Row(null).Contains("\"owlcat\":null,\"complete\":false"), "an unreadable inventory is not empty");
            int invoked = 0;
            last.IsEnabled = () => { invoked++; return true; };
            var failed = Owl("Broken");
            AccessTools.Property(failed.GetType(), "ApplyException").SetValue(failed, new Exception());
            string partial = Row(failed, last);
            check(!partial.Contains("Broken") && partial.Contains("Last@1.1Zws") &&
                partial.Contains("\"complete\":false") && invoked == 0, "skip failed Apply and never execute third-party state callbacks");
        }
        finally
        {
            singleton.SetValue(null, previous);
            entries.Clear();
            entries.AddRange(original);
            File.Delete(path);
        }
    }

    private static void Verify(Action<bool, string> check, bool lightweight, bool probesFirst)
    {
        string mode = lightweight ? "lightweight" : "detailed";
        string path = Path.Combine(Path.GetTempPath(), "pi-probes-" + Guid.NewGuid().ToString("N") + ".jsonl");
        var entry = (UnityModManager.ModEntry)FormatterServices.GetUninitializedObject(typeof(UnityModManager.ModEntry));
        var host = new ProbeHost(entry, 15, 1) { Lightweight = lightweight };
        var copy = AccessTools.DeclaredMethod(typeof(UnitHelper), "CopySpellbook");
        var refresh = AccessTools.DeclaredMethod(typeof(UnitProgressionVM), "RefreshData");
        var ctor = AccessTools.GetDeclaredConstructors(typeof(UnitProgressionVM)).Single();
        bool Optimized() => Harmony.GetPatchInfo(copy)?.Transpilers.Any(p => p.owner == SpellbookCopy.Owner) == true &&
            Harmony.GetPatchInfo(refresh)?.Prefixes.Any(p => p.owner == FastProgression.Owner) == true &&
            Harmony.GetPatchInfo(ctor)?.Postfixes.Any(p => p.owner == FastProgression.Owner) == true;
        void Optimize() => check(SpellbookCopy.Install() && FastProgression.Install(), "install optimizations " +
            (probesFirst ? "after " : "before ") + mode + " probes");

        try
        {
            if (!probesFirst) Optimize();
            // Skip the Unity session header and install the real Harmony probes on the retail assemblies.
            AccessTools.Field(typeof(ProbeHost), "harmony").SetValue(host, new Harmony(ProbeHost.HarmonyId));
            AccessTools.Field(typeof(ProbeHost), "loadingProcessType").SetValue(host, typeof(LoadingProcess));
            AccessTools.Field(typeof(ProbeHost), "sink").SetValue(host, new LogSink(path, 1 << 20));
            AccessTools.Method(typeof(ProbeHost), "InstallProbes").Invoke(host, null);
            AccessTools.Field(typeof(ProbeHost), "instance").SetValue(null, host);
            AccessTools.Field(typeof(ProbeHost), "enabled").SetValue(host, true);
            string[] unexpected = lightweight ? host.Missing.ToArray() : host.Missing.Except(UnityOnly).ToArray();
            check(unexpected.Length == 0, mode + " diagnostics have no unexpected probe failures" +
                (unexpected.Length == 0 ? "" : " " + string.Join("; ", unexpected)));
            check(host.Records == 1, mode + " diagnostics wrote a single probe report");
            if (probesFirst) Optimize();
            check(HasProbe(AccessTools.DeclaredMethod(typeof(LoadingProcess), "StartLoadingProcessInternal")) &&
                HasProbe(AccessTools.DeclaredMethod(typeof(LoadingProcess), "TickLoading")) && Optimized(),
                mode + " loading probes coexist with spell and progression optimizations");
            var targets = Harmony.GetAllPatchedMethods().Where(HasProbe).ToArray();
            if (lightweight)
                check(targets.Length == 2, "lightweight diagnostics hook only the two loading methods");
            else
                check(targets.Length >= 79 && HasProbe(copy) && HasProbe(refresh) && HasProbe(ctor) &&
                    HasProbe(AccessTools.DeclaredMethod(typeof(Spellbook), "AddKnown")) &&
                    HasProbe(AccessTools.Method("Owlcat.Runtime.UI.VirtualListSystem.VirtualListElementsWalker:UpdateElements")),
                    "detailed diagnostics include copy, progression and virtual list probes");
            host.Frames.Add(0, 30, 0, FrameBucket.Ingame);
            host.SkipKnownReadd = true;
            host.SkipKnownReadd = true;
            check(host.Frames.Segment == 2 && host.Frames.Previous(FrameBucket.Ingame).Frames == 1 &&
                host.Frames.Snapshot(FrameBucket.Ingame).Frames == 0 && host.Records == 3,
                mode + " spellbook changes flush the old window once and start a new segment");
            host.SkipKnownReadd = false;
            check(host.Frames.Segment == 3 && host.Records == 4 && targets.All(HasProbe) &&
                Harmony.GetPatchInfo(copy).Transpilers.Count(p => p.owner == SpellbookCopy.Owner) == 1,
                mode + " changing back preserves the independent optimization and diagnostic hooks");
            if (probesFirst)
            {
                SpellbookCopy.Unload();
                FastProgression.Unload();
                check(targets.All(HasProbe), "unloading optimizations preserves every diagnostic probe");
            }
            host.Frames.Add(0, 75, 1, FrameBucket.Loading);
            if (probesFirst)
            {
                host.FlushBeforeQuit();
                check(host.Active && targets.All(HasProbe) && host.Records == 5 &&
                    host.Frames.FlushIfDue(1, true).Count == 0 && host.Frames.Snapshot(FrameBucket.Loading).Frames == 1,
                    mode + " normal quit writes the final partial window without removing live hooks");
            }
            if (!lightweight && !probesFirst)
            {
                var failure = new Harmony("checks.probe.unpatch");
                unpatchAttempts = 0;
                try
                {
                    failure.Patch(AccessTools.DeclaredMethod(typeof(Harmony), "UnpatchAll", new[] { typeof(string) }),
                        prefix: new HarmonyMethod(typeof(ProbeChecks), nameof(FailFirstUnpatch)));
                    bool stopped = host.Unload();
                    check(unpatchAttempts == 1 && !stopped && !host.Active && host.LogPath == null &&
                        host.LastError?.Contains("probe cleanup test") == true && targets.All(HasProbe),
                        "diagnostic stop reports failed unpatch while retaining hooks for retry");
                    using (var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
                        check(file.Length > 0, "failed diagnostic stop releases the flushed log");
                    string error = host.LastError;
                    var replacement = new ProbeHost(entry, 15, 1);
                    check(!host.SetEnabled(true) && host.LastError == error && unpatchAttempts == 1 &&
                        !replacement.Install() && replacement.LastError?.Contains("still installed") == true &&
                        targets.All(HasProbe) && Optimized(),
                        "pending diagnostic cleanup blocks reinstallation and preserves other owners");
                    check(host.SetEnabled(false) && unpatchAttempts == 2 && !targets.Any(HasProbe) && Optimized(),
                        "retry removes only the diagnostic probes");
                }
                finally { failure.UnpatchAll(failure.Id); }
            }
            check(host.Stop() && !host.Active && host.LogPath == null, mode + " diagnostics close the session on stop");
            host.SkipKnownReadd = true;
            check(host.Frames.Segment == 3, mode + " inactive diagnostics do not create segments");
            var rows = File.ReadAllLines(path);
            check(rows[0].Contains("\"k\":\"probes\",\"count\":" + host.Missing.Count +
                ",\"missing\":" + LogSink.Quote(string.Join("; ", host.Missing))),
                mode + " diagnostics report " + targets.Length + " installed targets and " + host.Missing.Count + " unavailable probes");
            check(rows[1].Contains("\"k\":\"frames\",\"segment\":1,\"bucket\":\"ingame\"") &&
                rows[2].Contains("\"k\":\"segment\",\"segment\":2,") && rows[2].Contains("\"skip_known_readd\":true") &&
                rows[3].Contains("\"k\":\"segment\",\"segment\":3,") && rows[3].Contains("\"skip_known_readd\":false"),
                mode + " each recorded segment identifies the new spellbook state");
            check(rows.Length == 5 && rows[4].Contains("\"k\":\"frames\",\"segment\":3,\"bucket\":\"loading\",\"frames\":1,") &&
                rows[4].Contains("\"bins_ms\":\"75:1\"") && rows[4].Contains("\"long_with_gc\":1,"),
                mode + " diagnostics flush the last frame and histogram on stop");
            check(!Harmony.GetAllPatchedMethods().Any(HasProbe) && (probesFirst || Optimized()),
                mode + " diagnostics unload only their own hooks");
        }
        finally
        {
            host.Unload();
            SpellbookCopy.Unload();
            FastProgression.Unload();
            File.Delete(path);
        }
    }
}
