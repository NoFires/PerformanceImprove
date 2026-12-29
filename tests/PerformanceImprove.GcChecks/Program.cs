using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Xml.Serialization;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using HarmonyLib;
using Kingmaker.Localization.Shared;
using PerformanceImprove;
using PerformanceImprove.Diagnostics;
using PerformanceImprove.GcTuning;
using PerformanceImprove.LoadCleanup;
using UnityEngine.Rendering;

internal static class Program
{
    private static int checks;

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception("Check failed: " + name);
        checks++;
        Console.WriteLine("PASS " + name);
    }

    private static bool ExpectThrows<TException>(Action action, string name) where TException : Exception
    {
        try
        {
            action();
            return false;
        }
        catch (TException)
        {
            checks++;
            Console.WriteLine("PASS " + name);
            return true;
        }
    }

    private static int Main()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "PerformanceImprove.GcChecks." + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            RunBootConfigTests(tempRoot);
            RunCrashGuardTests(tempRoot);
            RunLocalizationTests();
            RunFrameStatsTests();
            GuardChecks.Run(Check);
            RunGameMetadataAndHarmonyTests();
            RunFastReflectionBakeTests();
            Console.WriteLine($"{checks} checks passed");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
        finally
        {
            try { Directory.Delete(tempRoot, true); } catch { }
        }
    }

    private static void RunBootConfigTests(string tempRoot)
    {
        // 1. Clamp bounds
        Check(BootConfig.ClampSliceMs(0) == 1 && BootConfig.ClampSliceMs(99) == 8 && BootConfig.ClampSliceMs(4) == 4,
            "slice ms clamps to 1..8");

        // 2. Empty file add -> inspect -> remove byte-for-byte
        OwnershipRecord rec;
        byte[] emptyAdded = BootConfig.Add(Array.Empty<byte>(), 3, out rec);
        Check(Encoding.UTF8.GetString(emptyAdded) == "gc-max-time-slice=3\n", "empty boot.config gets LF entry");
        Check(BootConfig.Inspect(emptyAdded, rec, false).Kind == BootStateKind.Ours, "newly added empty boot.config recognized as Ours");
        byte[] emptyRemoved = BootConfig.Remove(emptyAdded, rec);
        Check(emptyRemoved.Length == 0, "removing from originally empty boot.config restores empty bytes");

        // 3. Standard LF game boot.config round-trip
        byte[] lfOrig = Encoding.UTF8.GetBytes("wait-for-native-debugger=0\nhdr-display-enabled=0\n");
        byte[] lfAdded = BootConfig.Add(lfOrig, 3, out rec);
        Check(Encoding.UTF8.GetString(lfAdded) == "gc-max-time-slice=3\nwait-for-native-debugger=0\nhdr-display-enabled=0\n",
            "LF boot.config preserves line endings on add");
        var lfInspect = BootConfig.Inspect(lfAdded, rec, false);
        Check(lfInspect.Kind == BootStateKind.Ours && lfInspect.ConfiguredValue == 3, "LF inspected as Ours with slice 3");
        byte[] lfUpdated = BootConfig.UpdateValue(lfAdded, rec, 6, out OwnershipRecord rec6);
        Check(rec6.BeforeSha256 == rec.BeforeSha256 && rec6.SliceMs == 6, "UpdateValue preserves BeforeSha256");
        Check(Encoding.UTF8.GetString(lfUpdated) == "gc-max-time-slice=6\nwait-for-native-debugger=0\nhdr-display-enabled=0\n",
            "UpdateValue replaces slice inline");
        byte[] lfRestored = BootConfig.Remove(lfUpdated, rec6);
        Check(lfRestored.SequenceEqual(lfOrig), "Remove restores LF boot.config byte-for-byte");

        // 4. CRLF without trailing newline
        byte[] crlfNoTrail = Encoding.UTF8.GetBytes("wait-for-native-debugger=0\r\nhdr-display-enabled=0");
        byte[] crlfAdded = BootConfig.Add(crlfNoTrail, 3, out OwnershipRecord crlfRec);
        Check(Encoding.UTF8.GetString(crlfAdded) == "gc-max-time-slice=3\r\nwait-for-native-debugger=0\r\nhdr-display-enabled=0",
            "CRLF without trailing newline keeps CRLF");
        Check(BootConfig.Remove(crlfAdded, crlfRec).SequenceEqual(crlfNoTrail),
            "Remove restores CRLF without trailing newline byte-for-byte");

        // 5. UTF-8 BOM preservation
        byte[] bomOrig = new UTF8Encoding(true).GetPreamble().Concat(Encoding.UTF8.GetBytes("hdr-display-enabled=0\n")).ToArray();
        byte[] bomAdded = BootConfig.Add(bomOrig, 2, out OwnershipRecord bomRec);
        Check(bomAdded.Length >= 3 && bomAdded[0] == 0xEF && bomAdded[1] == 0xBB && bomAdded[2] == 0xBF && bomRec.HasUtf8Bom,
            "BOM preserved on Add");
        byte[] bomUpdated = BootConfig.UpdateValue(bomAdded, bomRec, 5, out OwnershipRecord bomRec5);
        Check(bomUpdated[0] == 0xEF && bomUpdated[1] == 0xBB && bomUpdated[2] == 0xBF, "BOM preserved on UpdateValue");
        Check(BootConfig.Remove(bomUpdated, bomRec5).SequenceEqual(bomOrig), "BOM preserved and original restored on Remove");

        // 6. External value and WotRIncrementalGC backup protection
        byte[] external = Encoding.UTF8.GetBytes("gc-max-time-slice=4\nhdr-display-enabled=0\n");
        var extInspect = BootConfig.Inspect(external, rec6, false);
        Check(extInspect.Kind == BootStateKind.External && extInspect.ConfiguredValue == 4,
            "mismatched line is External");
        Check(BootConfig.Inspect(lfOrig, null, true).Kind == BootStateKind.External,
            "foreign .WotRIncrementalGC.original backup forces External even when key missing");
        Check(BootConfig.Inspect(lfAdded, rec, true).Kind == BootStateKind.External,
            "foreign .WotRIncrementalGC.original backup forces External even when line matches record");
        ExpectThrows<InvalidOperationException>(() => BootConfig.Remove(external, rec6), "refuses removing External entry");

        // 7. Multiple duplicate lines
        byte[] dup = Encoding.UTF8.GetBytes("gc-max-time-slice=3\nfoo=1\ngc-max-time-slice=5\n");
        Check(BootConfig.Inspect(dup, rec, false).Kind == BootStateKind.Multiple, "detects multiple gc-max-time-slice lines");
        ExpectThrows<InvalidOperationException>(() => BootConfig.UpdateValue(dup, rec, 4, out _), "refuses mutating Multiple");

        // 8. Remove preserves subsequent user edits and handles bottom-of-file without trailing newline
        byte[] userEdited = Encoding.UTF8.GetBytes("gc-max-time-slice=3\nwait=0\nuser-added=1\n");
        byte[] cleanedUser = BootConfig.Remove(userEdited, new OwnershipRecord { Line = "gc-max-time-slice=3", HasUtf8Bom = false });
        Check(Encoding.UTF8.GetString(cleanedUser) == "wait=0\nuser-added=1\n", "Remove preserves unrelated user edits");
        byte[] bottomNoTrail = Encoding.UTF8.GetBytes("wait=0\ngc-max-time-slice=3");
        byte[] bottomCleaned = BootConfig.Remove(bottomNoTrail, new OwnershipRecord { Line = "gc-max-time-slice=3", HasUtf8Bom = false });
        Check(Encoding.UTF8.GetString(bottomCleaned) == "wait=0", "Remove handles entry at EOF without trailing newline");

        // 9. Reject null bytes (e.g. UTF-16)
        byte[] utf16 = Encoding.Unicode.GetBytes("hdr-display-enabled=0\n");
        ExpectThrows<InvalidDataException>(() => BootConfig.Inspect(utf16, null, false), "rejects UTF-16 null bytes");

        // 10. Ownership JSON + atomic replace + concurrent write detection
        string bootFile = Path.Combine(tempRoot, "boot.config");
        File.WriteAllBytes(bootFile, lfOrig);
        BootConfig.WriteAtomic(bootFile, lfOrig, lfAdded);
        Check(File.ReadAllBytes(bootFile).SequenceEqual(lfAdded), "WriteAtomic writes expected content");
        BootConfig.SaveOwnership(bootFile, rec);
        OwnershipRecord loadedRec = BootConfig.LoadOwnership(bootFile);
        Check(loadedRec != null && loadedRec.Line == rec.Line && loadedRec.BeforeSha256 == rec.BeforeSha256,
            "OwnershipRecord JSON round-trips");
        ExpectThrows<IOException>(() => BootConfig.WriteAtomic(bootFile, lfOrig, lfUpdated),
            "WriteAtomic rejects stale expectedOriginal on concurrent modification");
        BootConfig.DeleteOwnership(bootFile);
        Check(BootConfig.LoadOwnership(bootFile) == null, "DeleteOwnership removes metadata file");
    }

    private static void RunCrashGuardTests(string tempRoot)
    {
        // 1. Clean exit cycle resets streak
        var state = new GuardState();
        Check(CrashGuard.OnLoad(state, true) == GuardOutcome.Normal, "initial load returns Normal");
        CrashGuard.OnMenuReached(state);
        CrashGuard.OnCleanQuit(state);
        Check(!state.Running && state.UncleanStreak == 0, "clean quit clears Running and UncleanStreak");

        // 2. Two consecutive crashes while Incremental & ReachedMenu -> Rollback
        Check(CrashGuard.OnLoad(state, true) == GuardOutcome.Normal, "fresh load after clean quit returns Normal");
        CrashGuard.OnMenuReached(state);
        // Crash 1 -> reload
        Check(CrashGuard.OnLoad(state, true) == GuardOutcome.UncleanRecorded && state.UncleanStreak == 1,
            "first unclean exit increments streak to 1");
        CrashGuard.OnMenuReached(state);
        // Crash 2 -> rollback
        Check(CrashGuard.OnLoad(state, true) == GuardOutcome.Rollback && state.UncleanStreak == 2 &&
              state.PendingNotice == "auto_disabled" && !string.IsNullOrEmpty(state.AutoDisabledUtc),
            "second consecutive unclean exit triggers Rollback and queues auto_disabled notice");

        // 3. Unclean exit when Incremental == false does not increment streak
        var nonInc = new GuardState { Running = true, ReachedMenu = true, Incremental = false, UncleanStreak = 0 };
        Check(CrashGuard.OnLoad(nonInc, false) == GuardOutcome.Normal && nonInc.UncleanStreak == 0,
            "unclean exit when Incremental=false is ignored");

        // 4. Exit before MainMenu (Steam stub exit) preserves existing streak without counting crash
        var beforeMenu = new GuardState { Running = true, ReachedMenu = false, Incremental = true, UncleanStreak = 1 };
        Check(CrashGuard.OnLoad(beforeMenu, true) == GuardOutcome.Normal && beforeMenu.UncleanStreak == 1,
            "unclean exit before MainMenu does not count as crash");

        // 5. Clean quit between two unclean exits resets streak
        var resetState = new GuardState();
        CrashGuard.OnLoad(resetState, true);
        CrashGuard.OnMenuReached(resetState);
        Check(CrashGuard.OnLoad(resetState, true) == GuardOutcome.UncleanRecorded && resetState.UncleanStreak == 1,
            "streak reaches 1 on first crash");
        CrashGuard.OnMenuReached(resetState);
        CrashGuard.OnCleanQuit(resetState);
        Check(CrashGuard.OnLoad(resetState, true) == GuardOutcome.Normal && resetState.UncleanStreak == 0,
            "clean quit resets streak before second crash");

        // 6. Memory gate + force + autoDisabled precedence
        Check(!CrashGuard.ShouldEnable(true, false, false, 11999), "11999 MB blocked without force");
        Check(CrashGuard.ShouldEnable(true, false, false, 12000), "12000 MB allowed without force");
        Check(CrashGuard.ShouldEnable(true, true, false, 8192), "force bypasses 12 GB gate");
        Check(!CrashGuard.ShouldEnable(true, true, true, 32768), "autoDisabled blocks even with 32 GB and force");
        Check(!CrashGuard.ShouldEnable(false, true, false, 32768), "disabled config stays off");

        // 7. Corrupt guard JSON fallback and clean persistence
        string guardPath = Path.Combine(tempRoot, "GcGuard.json");
        File.WriteAllText(guardPath, "{corrupt json");
        GuardState recovered = CrashGuard.Load(guardPath);
        Check(recovered != null && recovered.UncleanStreak == 0 && !recovered.Running,
            "corrupt GcGuard.json falls back cleanly");
        recovered.UncleanStreak = 1;
        recovered.PendingNotice = "enabled_restart";
        CrashGuard.Save(guardPath, recovered);
        GuardState reloaded = CrashGuard.Load(guardPath);
        Check(reloaded.UncleanStreak == 1 && reloaded.PendingNotice == "enabled_restart",
            "GcGuard.json save/load round-trips");
    }

    private static void RunLocalizationTests()
    {
        Check(CrashGuard.IsChinese(Locale.zhCN, "en-US"), "Locale.zhCN selects Chinese");
        Check(!CrashGuard.IsChinese(Locale.enGB, "zh-CN"), "Locale.enGB selects English regardless of OS UI culture");
        Check(!CrashGuard.IsChinese(Locale.ruRU, "zh-CN"), "Locale.ruRU uses English fallback");
        Check(CrashGuard.IsChinese(Locale.Sound, "zh-CN"), "Locale.Sound falls back to zh UI culture");
        Check(!CrashGuard.IsChinese(Locale.Sound, "en-US"), "Locale.Sound falls back to English on non-zh culture");

        foreach (string key in new[] { "enabled_restart", "auto_disabled", "write_failed" })
        {
            string zh = CrashGuard.NoticeText(key, true);
            string en = CrashGuard.NoticeText(key, false);
            Check(!string.IsNullOrEmpty(zh) && zh.Any(c => c >= '\u4e00' && c <= '\u9fff') && !zh.Contains("Incremental GC"),
                "zh NoticeText pure Chinese for " + key);
            Check(!string.IsNullOrEmpty(en) && !en.Any(c => c >= '\u4e00' && c <= '\u9fff'),
                "en NoticeText pure English for " + key);
        }
        Check(CrashGuard.NoticeText("unknown", true) == null, "unknown notice key returns null");
    }

    private static void RunFrameStatsTests()
    {
        // 1. Thresholds and invalid inputs
        var bucket = new FrameBucketStats();
        bucket.Add(double.NaN, 1);
        bucket.Add(double.PositiveInfinity, 1);
        bucket.Add(0.0, 1);
        bucket.Add(-5.0, 1);
        Check(bucket.Frames == 0, "FrameBucketStats ignores NaN/Infinity/non-positive");

        bucket.Add(49.9, 0);
        bucket.Add(50.0, 1);
        bucket.Add(100.0, 0);
        bucket.Add(250.0, 0);
        var sum = bucket.SnapshotAndReset("ingame");
        Check(sum.Frames == 4 && sum.Over50 == 3 && sum.Over100 == 2 && sum.Over250 == 1 &&
              Math.Abs(sum.MsInOver50 - 400.0) < 0.001 && sum.LongWithGc == 1 && sum.Gc0Delta == 1,
            "FrameBucketStats counts thresholds and LongWithGc accurately");
        Check(bucket.Frames == 0 && bucket.WorstMs == 0.0, "SnapshotAndReset clears bucket");
        Check(sum.Histogram == "49:1,50:1,100:1,250:1" && sum.P50Ms == 50.5 && sum.P95Ms == 250,
            "sparse histogram preserves threshold boundaries, median and P95");

        // 2. P99 accuracy and overflow bin
        var p99Stats = new FrameBucketStats();
        for (int i = 0; i < 100; i++) p99Stats.Add(10.0, 0);
        for (int i = 0; i < 2; i++) p99Stats.Add(200.0, 0);
        double p99 = p99Stats.PercentileMs(0.99);
        Check(p99 >= 200.0 && p99 <= 200.5, "P99 captures 2/102 tail spike at 200ms");

        var overflow = new FrameBucketStats();
        for (int i = 0; i < 98; i++) overflow.Add(10.0, 0);
        for (int i = 0; i < 2; i++) overflow.Add(1500.0, 0);
        var ovSum = overflow.SnapshotAndReset("ingame");
        Check(ovSum.WorstMs == 1500.0 && ovSum.P99Ms == 1500.0, "overflow bin >1000ms preserves worst and P99");
        Check(ovSum.Histogram == "10:98,1000:2", "histogram count stays bounded for long stalls");

        // 3. Window aggregator isolates buckets and respects 60s flush
        var agg = new FrameAggregator(60.0);
        agg.Add(1.0, 16.0, 0, FrameBucket.Menu);
        agg.Add(10.0, 20.0, 0, FrameBucket.Loading);
        agg.Add(60.9, 20.0, 1, FrameBucket.Ingame);
        Check(agg.Snapshot(FrameBucket.Ingame).Frames == 1 && agg.Snapshot(FrameBucket.Loading).Histogram == null,
            "live readout does not flush or serialize the frame window");
        Check(agg.FlushIfDue(60.9, false).Count == 0, "does not flush before 60s elapsed");
        var flushed = agg.FlushIfDue(61.0, false);
        Check(flushed.Count == 3 &&
              flushed.Any(f => f.BucketName == "menu" && f.Frames == 1) &&
              flushed.Any(f => f.BucketName == "loading" && f.Frames == 1) &&
              flushed.Any(f => f.BucketName == "ingame" && f.Frames == 1 && f.Gc0Delta == 1),
            "60s flush emits all non-empty buckets separately");
        Check(agg.FlushIfDue(61.5, true).Count == 0, "post-flush force with no new frames emits nothing");
        agg.Add(62.0, 10.0, 0, FrameBucket.Ingame);
        Check(agg.FlushIfDue(62.5, true).Count == 1, "force=true flushes partial window");
        Check(agg.Segment == 1 && agg.Snapshot(FrameBucket.Ingame).Frames == 2 && agg.Snapshot(FrameBucket.Menu).Frames == 1,
            "measurement keeps all frames across periodic log windows, separate from menu frames");
        agg.NextSegment();
        Check(agg.Segment == 2 && agg.Previous(FrameBucket.Ingame).AvgMs == 15 && agg.Snapshot(FrameBucket.Ingame).Frames == 0,
            "starting a new measurement retains only the last segment for comparison");
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10000; i++) agg.Add(63, 16, 0, FrameBucket.Ingame);
        Check(GC.GetAllocatedBytesForCurrentThread() == before, "recording 10000 frames has no managed allocations");
        Check(agg.Snapshot(FrameBucket.Ingame).Frames == 10000 && agg.Previous(FrameBucket.Ingame).Frames == 2,
            "new measurements do not contaminate the previous segment");
    }

    private static void RunGameMetadataAndHarmonyTests()
    {
        string managed = Path.GetDirectoryName(typeof(Kingmaker.Game).Assembly.Location);
        string corePath = Path.Combine(managed, "UnityEngine.CoreModule.dll");
        string gamePath = typeof(Kingmaker.Game).Assembly.Location;

        using (var core = ModuleDefMD.Load(corePath))
        {
            TypeDef gcType = core.Find("UnityEngine.Scripting.GarbageCollector", false);
            Check(gcType != null, "UnityEngine.Scripting.GarbageCollector exists in CoreModule");
            Check(gcType.Methods.Any(m => m.Name.String == "get_isIncremental") &&
                  gcType.Methods.Any(m => m.Name.String == "get_incrementalTimeSliceNanoseconds") &&
                  gcType.Methods.Any(m => m.Name.String == "set_incrementalTimeSliceNanoseconds"),
                "GarbageCollector exposes incremental properties");
        }

        using (var game = ModuleDefMD.Load(gamePath))
        {
            TypeDef mainMenu = game.Find("Kingmaker.MainMenu", false);
            Check(mainMenu?.Methods.Any(m => m.Name.String == "Start" && m.MethodSig?.Params.Count == 0 && !m.IsStatic) == true,
                "Kingmaker.MainMenu.Start() exists");

            TypeDef modal = game.Find("Kingmaker.PubSubSystem.IMessageModalUIHandler", false);
            Check(modal?.Methods.Any(m => m.Name.String == "HandleOpen") == true,
                "IMessageModalUIHandler.HandleOpen exists");

            TypeDef locMgr = game.Find("Kingmaker.Localization.LocalizationManager", false);
            TypeDef locale = game.Find("Kingmaker.Localization.Shared.Locale", false);
            Check(locMgr?.Properties.Any(p => p.Name.String == "CurrentLocale") == true &&
                  locale?.Fields.Any(f => f.Name.String == "zhCN") == true,
                "LocalizationManager.CurrentLocale and Locale.zhCN exist");

            TypeDef lightCtrl = game.Find("Kingmaker.Visual.DayNightCycle.LightController", false);
            Check(lightCtrl != null &&
                  lightCtrl.Methods.Any(m => m.Name.String == "BakeReflectionProbes" && m.MethodSig?.Params.Count == 0) &&
                  lightCtrl.Methods.Any(m => m.Name.String == "Update" && m.MethodSig?.Params.Count == 0) &&
                  lightCtrl.Fields.Any(f => f.Name.String == "m_ReflectionProbes") &&
                  lightCtrl.Fields.Any(f => f.Name.String == "m_BakingProbes"),
                "LightController reflection probe members exist");
        }

        // Configuration XML round-trip for 0.6.0 GC fields
        var cfg = new Configuration
        {
            IncrementalGc = true,
            IncrementalGcForce = true,
            IncrementalGcSliceMs = 5,
            IncrementalGcAutoDisabled = true
        };
        var ser = new XmlSerializer(typeof(Configuration));
        string xml;
        using (var w = new StringWriter()) { ser.Serialize(w, cfg); xml = w.ToString(); }
        using (var r = new StringReader(xml))
        {
            var copy = (Configuration)ser.Deserialize(r);
            Check(copy.IncrementalGc && copy.IncrementalGcForce && copy.IncrementalGcSliceMs == 5 && copy.IncrementalGcAutoDisabled,
                "Configuration XML round-trips 0.6.0 GC settings");
        }

        // Harmony patch/unpatch verification on MainMenu.Start & LightController
        const string owner = "PerformanceImprove.GcChecks.Temp";
        var harmony = new Harmony(owner);
        try
        {
            MethodInfo menuStart = AccessTools.DeclaredMethod(typeof(Kingmaker.MainMenu), "Start", Type.EmptyTypes);
            MethodInfo menuPostfix = typeof(PerformanceImprove.GcTuning.Main).GetMethod("MainMenuStartPostfix", BindingFlags.Static | BindingFlags.NonPublic);
            Check(menuStart != null && menuPostfix != null, "MainMenu.Start and MainMenuStartPostfix resolve");
            harmony.Patch(menuStart, postfix: new HarmonyMethod(menuPostfix));
            Check(Harmony.GetPatchInfo(menuStart)?.Owners.Contains(owner) == true, "Harmony attaches GcTuning MainMenuStartPostfix");

            Type lightType = AccessTools.TypeByName("Kingmaker.Visual.DayNightCycle.LightController");
            MethodInfo bake = AccessTools.DeclaredMethod(lightType, "BakeReflectionProbes", Type.EmptyTypes);
            MethodInfo update = AccessTools.DeclaredMethod(lightType, "Update", Type.EmptyTypes);
            MethodInfo bakePost = typeof(ProbeHost).GetMethod("ProbeBakeStarted", BindingFlags.Static | BindingFlags.NonPublic);
            MethodInfo updPre = typeof(ProbeHost).GetMethod("ProbeBakeUpdatePrefix", BindingFlags.Static | BindingFlags.NonPublic);
            MethodInfo updPost = typeof(ProbeHost).GetMethod("ProbeBakeUpdatePostfix", BindingFlags.Static | BindingFlags.NonPublic);
            Check(bake != null && update != null && bakePost != null && updPre != null && updPost != null,
                "LightController methods and ProbeHost handlers resolve");

            // Desktop .NET CLR (outside Unity Mono) rejects JITting DynamicMethods whose original bodies
            // directly invoke Unity [InternalCall] methods (e.g. ReflectionProbe.get_mode / Application.get_isPlaying).
            // Verify real LightController target shapes + ProbeHost handler signatures, and exercise live
            // Harmony patch/invoke/unpatch round-trips against a managed surrogate.
            var bakePostParams = bakePost.GetParameters();
            var preParams = updPre.GetParameters();
            var postParams = updPost.GetParameters();
            Check(bake.GetParameters().Length == 0 && !bake.IsStatic &&
                  bakePostParams.Length == 1 && bakePostParams[0].ParameterType == typeof(object),
                "ProbeHost LightController.BakeReflectionProbes postfix signature matches");
            Check(update.GetParameters().Length == 0 && !update.IsStatic &&
                  preParams.Length == 2 && preParams[1].IsOut && preParams[1].ParameterType == typeof(int).MakeByRefType() &&
                  postParams.Length == 2 && postParams[1].ParameterType == typeof(int),
                "ProbeHost LightController.Update prefix/postfix signatures match");

            MethodInfo surrogateBake = typeof(SurrogateLightController).GetMethod("BakeReflectionProbes", BindingFlags.Instance | BindingFlags.Public);
            MethodInfo surrogateUpdate = typeof(SurrogateLightController).GetMethod("Update", BindingFlags.Instance | BindingFlags.Public);
            harmony.Patch(surrogateBake, postfix: new HarmonyMethod(bakePost));
            harmony.Patch(surrogateUpdate, prefix: new HarmonyMethod(updPre), postfix: new HarmonyMethod(updPost));
            var dummy = new SurrogateLightController();
            dummy.BakeReflectionProbes();
            dummy.Update();
            Check(dummy.BakeCalls == 1 && dummy.UpdateCalls == 1 &&
                  Harmony.GetPatchInfo(surrogateBake)?.Owners.Contains(owner) == true &&
                  Harmony.GetPatchInfo(surrogateUpdate)?.Owners.Contains(owner) == true,
                "Harmony attaches and invokes LightController diagnostic handlers cleanly");
        }
        finally
        {
            harmony.UnpatchAll(owner);
        }
    }

    private sealed class SurrogateLightController
    {
        public int BakeCalls;
        public int UpdateCalls;
        public void BakeReflectionProbes() => BakeCalls++;
        public void Update() => UpdateCalls++;
    }

    private static bool surrogateBakeSelectorEnabled;
    private static bool lastNegativeRewritten;

    private static void RunFastReflectionBakeTests()
    {
        // 1. Pure SelectTimeSlicingMode truth table
        Check(FastReflectionBake.SelectTimeSlicingMode(true, true, true) == ReflectionProbeTimeSlicingMode.AllFacesAtOnce,
            "SelectTimeSlicingMode picks AllFacesAtOnce when enabled, runtimeOn, and loading");
        Check(FastReflectionBake.SelectTimeSlicingMode(false, true, true) == ReflectionProbeTimeSlicingMode.IndividualFaces &&
              FastReflectionBake.SelectTimeSlicingMode(true, false, true) == ReflectionProbeTimeSlicingMode.IndividualFaces &&
              FastReflectionBake.SelectTimeSlicingMode(true, true, false) == ReflectionProbeTimeSlicingMode.IndividualFaces,
            "SelectTimeSlicingMode falls back to IndividualFaces when any gate is false");

        // 2. Pure ShouldUncapVSync truth table
        Check(FastReflectionBake.ShouldUncapVSync(true, true, true, true, 1, false),
            "ShouldUncapVSync allows uncapping when loading with active VSync and realtime probes");
        Check(!FastReflectionBake.ShouldUncapVSync(false, true, true, true, 1, false) &&
              !FastReflectionBake.ShouldUncapVSync(true, false, true, true, 1, false) &&
              !FastReflectionBake.ShouldUncapVSync(true, true, false, true, 1, false) &&
              !FastReflectionBake.ShouldUncapVSync(true, true, true, false, 1, false) &&
              !FastReflectionBake.ShouldUncapVSync(true, true, true, true, 0, false) &&
              !FastReflectionBake.ShouldUncapVSync(true, true, true, true, 1, true),
            "ShouldUncapVSync rejects disabled, non-loading, no-realtime, zero-vsync, or already-overridden state");

        // 3. dnlib verification of real LightController+BakingProbe..ctor and OnDisabled
        string gamePath = typeof(Kingmaker.Game).Assembly.Location;
        using (var game = ModuleDefMD.Load(gamePath))
        {
            TypeDef lightCtrl = game.Find("Kingmaker.Visual.DayNightCycle.LightController", false);
            Check(lightCtrl?.Methods.Any(m => m.Name.String == "OnDisabled" && m.MethodSig?.Params.Count == 0) == true,
                "LightController.OnDisabled() exists");

            TypeDef bakingProbe = lightCtrl?.NestedTypes.FirstOrDefault(t => t.Name.String == "BakingProbe");
            MethodDef ctor = bakingProbe?.Methods.FirstOrDefault(m =>
                m.IsInstanceConstructor &&
                m.MethodSig?.Params.Count == 1 &&
                m.MethodSig.Params[0].FullName == "UnityEngine.ReflectionProbe");
            Check(ctor != null && ctor.HasBody, "LightController+BakingProbe..ctor(ReflectionProbe) exists");

            var instrs = ctor.Body.Instructions;
            int sliceSetterCalls = 0;
            bool precededByOne = false;
            for (int i = 0; i < instrs.Count; i++)
            {
                if ((instrs[i].OpCode == OpCodes.Call || instrs[i].OpCode == OpCodes.Callvirt) &&
                    instrs[i].Operand is IMethod target &&
                    target.DeclaringType.FullName == "UnityEngine.ReflectionProbe" &&
                    target.Name == "set_timeSlicingMode")
                {
                    sliceSetterCalls++;
                    if (i > 0)
                    {
                        var prev = instrs[i - 1];
                        precededByOne = prev.OpCode == OpCodes.Ldc_I4_1 ||
                            ((prev.OpCode == OpCodes.Ldc_I4_S || prev.OpCode == OpCodes.Ldc_I4) && Convert.ToInt32(prev.Operand) == 1);
                    }
                }
            }
            Check(sliceSetterCalls == 1 && precededByOne,
                "BakingProbe..ctor contains single set_timeSlicingMode preceded by IndividualFaces (1)");
        }

        // 4. Configuration defaults, XML round-trip, and AnyLoadFeatureEnabled independence
        var defaultCfg = new Configuration();
        Check(defaultCfg.FastReflectionProbeBake && defaultCfg.IncrementalGc &&
              !defaultCfg.IncrementalGcForce && !defaultCfg.IncrementalGcAutoDisabled,
            "FastReflectionProbeBake and IncrementalGc default to true while safety overrides stay false");
        var onlyReflectCfg = new Configuration
        {
            SkipDuplicateLoadCleanup = false,
            SkipFirstCleanupOnSaveLoad = false,
            FastTextureWait = false,
            SkipNoOpSaveUpgrades = false,
            LegacySaveEnchantmentTolerance = false,
            FastReflectionProbeBake = true,
            LazyPlaceholderLevelUp = false,
            DeferCustomNpcPortraitsScan = false,
            FastCodexLibBpCache = false,
            SmoothSelectionAndOvertips = false,
            CleanDeadCorpsesOnWorldMap = false,
            DeferAreaAssetUnload = false,
            FastCharGenAndLevelUp = false,
            FastFontRendering = false,
            FastBlueprintLoading = false,
            SkipSaveGc = false,
            ResponsiveLoading = false,
            DeferDistantReflectionProbes = false
        };
        Check(PerformanceImprove.Main.AnyLoadFeatureEnabled(onlyReflectCfg),
            "FastReflectionProbeBake alone activates LoadCleanup feature slot");
        var disabledReflectCfg = new Configuration { FastReflectionProbeBake = false };
        var ser = new XmlSerializer(typeof(Configuration));
        string xml;
        using (var w = new StringWriter()) { ser.Serialize(w, disabledReflectCfg); xml = w.ToString(); }
        using (var r = new StringReader(xml))
        {
            var copy = (Configuration)ser.Deserialize(r);
            Check(!copy.FastReflectionProbeBake, "Configuration XML round-trips disabled FastReflectionProbeBake");
        }

        // 5. Live Harmony transpiler round-trip on surrogate BakingProbe + fail-closed negative cases
        const string owner = "PerformanceImprove.GcChecks.Reflect";
        var harmony = new Harmony(owner);
        try
        {
            ConstructorInfo sCtor = AccessTools.Constructor(typeof(SurrogateBakingProbe), new[] { typeof(SurrogateProbe) });
            MethodInfo transpiler = typeof(Program).GetMethod(nameof(SurrogateBakeTranspiler), BindingFlags.Static | BindingFlags.NonPublic);
            Check(sCtor != null && transpiler != null, "SurrogateBakingProbe ctor and transpiler resolve");

            harmony.Patch(sCtor, transpiler: new HarmonyMethod(transpiler));
            surrogateBakeSelectorEnabled = true;
            var probeOn = new SurrogateProbe();
            _ = new SurrogateBakingProbe(probeOn);
            Check(probeOn.timeSlicingMode == ReflectionProbeTimeSlicingMode.AllFacesAtOnce,
                "RewriteCtorIl switches surrogate timeSlicingMode to AllFacesAtOnce when active");

            surrogateBakeSelectorEnabled = false;
            var probeOff = new SurrogateProbe();
            _ = new SurrogateBakingProbe(probeOff);
            Check(probeOff.timeSlicingMode == ReflectionProbeTimeSlicingMode.IndividualFaces,
                "RewriteCtorIl keeps IndividualFaces when selector returns fallback");

            harmony.UnpatchAll(owner);
            surrogateBakeSelectorEnabled = true;
            var probeUnpatched = new SurrogateProbe();
            _ = new SurrogateBakingProbe(probeUnpatched);
            Check(probeUnpatched.timeSlicingMode == ReflectionProbeTimeSlicingMode.IndividualFaces,
                "unpatching restores original surrogate constructor behavior");

            // Negative fail-closed tests
            MethodInfo negTranspiler = typeof(Program).GetMethod(nameof(NegativeBakeTranspiler), BindingFlags.Static | BindingFlags.NonPublic);
            foreach (string negName in new[] { nameof(NegativeNoSetter), nameof(NegativeWrongMode), nameof(NegativeDuplicateSetter) })
            {
                MethodInfo m = typeof(Program).GetMethod(negName, BindingFlags.Static | BindingFlags.NonPublic);
                lastNegativeRewritten = true;
                harmony.Patch(m, transpiler: new HarmonyMethod(negTranspiler));
                Check(!lastNegativeRewritten, "RewriteCtorIl fails closed for " + negName);
                harmony.UnpatchAll(owner);
            }
        }
        finally
        {
            harmony.UnpatchAll(owner);
        }
    }

    private sealed class SurrogateProbe
    {
        public ReflectionProbeTimeSlicingMode timeSlicingMode { get; set; }
    }

    private sealed class SurrogateBakingProbe
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public SurrogateBakingProbe(SurrogateProbe probe)
        {
            probe.timeSlicingMode = ReflectionProbeTimeSlicingMode.IndividualFaces;
        }
    }

    private static ReflectionProbeTimeSlicingMode SurrogateSelectMode() =>
        FastReflectionBake.SelectTimeSlicingMode(surrogateBakeSelectorEnabled, true, true);

    private static IEnumerable<CodeInstruction> SurrogateBakeTranspiler(IEnumerable<CodeInstruction> instructions)
    {
        MethodInfo setter = AccessTools.PropertySetter(typeof(SurrogateProbe), nameof(SurrogateProbe.timeSlicingMode));
        MethodInfo selector = typeof(Program).GetMethod(nameof(SurrogateSelectMode), BindingFlags.Static | BindingFlags.NonPublic);
        var res = FastReflectionBake.RewriteCtorIl(instructions, setter, selector, out bool rewritten);
        if (!rewritten) throw new InvalidOperationException("Expected surrogate BakingProbe ctor rewrite to succeed");
        return res;
    }

    private static IEnumerable<CodeInstruction> NegativeBakeTranspiler(IEnumerable<CodeInstruction> instructions)
    {
        MethodInfo setter = AccessTools.PropertySetter(typeof(SurrogateProbe), nameof(SurrogateProbe.timeSlicingMode));
        MethodInfo selector = typeof(Program).GetMethod(nameof(SurrogateSelectMode), BindingFlags.Static | BindingFlags.NonPublic);
        return FastReflectionBake.RewriteCtorIl(instructions, setter, selector, out lastNegativeRewritten);
    }

    private static void NegativeNoSetter(SurrogateProbe probe)
    {
        _ = probe.timeSlicingMode;
    }

    private static void NegativeWrongMode(SurrogateProbe probe)
    {
        probe.timeSlicingMode = ReflectionProbeTimeSlicingMode.NoTimeSlicing;
    }

    private static void NegativeDuplicateSetter(SurrogateProbe probe)
    {
        probe.timeSlicingMode = ReflectionProbeTimeSlicingMode.IndividualFaces;
        probe.timeSlicingMode = ReflectionProbeTimeSlicingMode.IndividualFaces;
    }
}
