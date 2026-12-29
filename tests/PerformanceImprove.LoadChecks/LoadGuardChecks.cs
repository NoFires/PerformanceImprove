using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Serialization;
using HarmonyLib;
using Kingmaker.Blueprints.Area;
using Kingmaker.EntitySystem.Persistence;
using Kingmaker.Visual.CharacterSystem;
using PerformanceImprove.LoadCleanup;
using Load = PerformanceImprove.LoadCleanup.Main;

internal static class LoadGuardChecks
{
    private static T Empty<T>() => (T)FormatterServices.GetUninitializedObject(typeof(T));
    private static int atlasCalls;
    private static bool stall;
    private static bool activeDuringTick;
    private static Exception tickError;
    private static long reserved, heap;
    private static bool pressure, refreshed;
    private static bool SystemPressure(bool refresh, ref bool __result)
    {
        refreshed = refresh;
        __result = pressure;
        return false;
    }
    private static bool SystemRam(ref int __result) { __result = 32000; return false; }
    private static bool Memory(out long reservedMb, out long monoMb)
    {
        reservedMb = reserved;
        monoMb = heap;
        return false;
    }
    private static bool SimulateTick()
    {
        activeDuringTick = TextureBurst.Active;
        if (tickError != null) throw tickError;
        return false;
    }
    private static bool SimulateAtlasUpdate(IList ___m_Requests)
    {
        atlasCalls++;
        if (!stall && ___m_Requests.Count > 0) ___m_Requests.RemoveAt(0);
        return false;
    }

    internal static void VerifyAtlas(Action<bool, string> check)
    {
        AssetChecks.Run(check);
        var harmony = new Harmony("checks.texture.burst");
        var service = new CharacterAtlasService();
        var requests = AccessTools.Field(typeof(CharacterAtlasService), "m_Requests");
        var queue = (IList)requests.GetValue(service);
        var item = Activator.CreateInstance(requests.FieldType.GetGenericArguments()[0]);
        try
        {
            var tick = AccessTools.Method(typeof(LoadingProcess), "TickLoading");
            var loading = Empty<LoadingProcess>();
            var current = AccessTools.Field(typeof(LoadingProcess), "m_CurrentLoadingProcess");
            current.SetValue(loading, FormatterServices.GetUninitializedObject(TextureBurst.IteratorType));
            harmony.Patch(tick, prefix: new HarmonyMethod(typeof(LoadGuardChecks), nameof(SimulateTick)) { priority = Priority.Last });
            tick.Invoke(loading, null);
            check(activeDuringTick && !TextureBurst.Active, "texture burst closes on every yield, not just at the end of the stage");
            check(TextureBurst.Compressing, "DXT work may continue between ticks of the same loading stage");
            TextureBurst.Enabled = false;
            check(!TextureBurst.Compressing, "the texture toggle blocks new helper work immediately");
            TextureBurst.Enabled = true;
            TextureBurst.RuntimeOn = false;
            check(!TextureBurst.Compressing, "the mod toggle blocks new helper work immediately");
            TextureBurst.RuntimeOn = true;
            tickError = new InvalidOperationException("test load failure");
            Exception observed = null;
            try { tick.Invoke(loading, null); }
            catch (TargetInvocationException ex) { observed = ex.InnerException; }
            check(ReferenceEquals(observed, tickError) && !TextureBurst.Active, "texture burst resets on failure and preserves the original exception");
            check(!TextureBurst.Compressing, "DXT helper window closes on loading error");
            tickError = null;
            current.SetValue(loading, null);
            tick.Invoke(loading, null);
            check(!activeDuringTick && !TextureBurst.Active, "non-texture tick has no active window");
            harmony.Patch(AccessTools.Method(typeof(CharacterAtlasService), "Update"),
                prefix: new HarmonyMethod(typeof(LoadGuardChecks), nameof(SimulateAtlasUpdate)));
            TextureBurst.Active = true;
            int Pump(bool blocked)
            {
                atlasCalls = 0;
                stall = blocked;
                service.Update();
                return atlasCalls;
            }
            check(Pump(false) == 1, "texture burst avoids calls on an empty queue");
            queue.Add(item);
            queue.Add(item);
            check(Pump(false) == 2 && queue.Count == 0, "texture burst stops as soon as the queue drains");
            for (int i = 0; i < 6; i++) queue.Add(item);
            check(Pump(true) <= 2 && queue.Count == 6, "texture burst backs off on stalled DXT work");
            check(Pump(false) == 4 && queue.Count == 2, "texture burst respects the configured per-tick budget");
            TextureBurst.Active = false;
            check(Pump(false) == 1 && queue.Count == 1, "texture burst does not accelerate outside the active wait tick");
        }
        finally
        {
            TextureBurst.Active = false;
            tickError = null;
            harmony.UnpatchAll(harmony.Id);
        }
    }

    internal static void VerifySaveHook(Action<bool, string> check)
    {
        check(!SaveUpgrade.ShouldSkip(@"{""$type"":""Legacy.Feature, Tabletop\u0054weaks""}", true),
            "a partially escaped assembly name still needs the TabletopTweaks migration");
        check(!SaveUpgrade.ShouldSkip(@"{""\u0024type"":""\u0054\u0061\u0062\u006C\u0065\u0074\u006f\u0070\u0054\u0077\u0065\u0061\u006B\u0073""}", true),
            "an entirely escaped TabletopTweaks name with mixed hex case still migrates");
        check(SaveUpgrade.ShouldSkip(@"{""text"":""\u4e2d\u6587\ncaf\u00e9 \u0054able \u0074ext""}", true),
            "ordinary escaped CJK, accented text and unrelated ASCII keep the save fast path");
        check(SaveUpgrade.ShouldSkip(@"{""$type"":""Game.Feature, Assembly-CSharp"",""text"":""ordinary""}", true),
            "ordinary unescaped save data keeps the save fast path");

        var type = typeof(SaveManager).GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic)
            .Single(t => t.Name.StartsWith("<SaveRoutine>") && typeof(IEnumerator).IsAssignableFrom(t));
        var step = AccessTools.DeclaredMethod(type, "MoveNext");
        var gc = AccessTools.Method(typeof(GC), nameof(GC.Collect), Type.EmptyTypes);
        var code = PatchProcessor.GetOriginalInstructions(step).ToList();
        int position = code.FindIndex(i => i.Calls(gc));
        var state = AccessTools.Field(type, "<>1__state");
        check(position >= 8 && code.Count(i => i.Calls(gc)) == 1 &&
            code[position - 8].opcode == OpCodes.Ldarg_0 && code[position - 7].opcode == OpCodes.Ldc_I4_6 &&
            code[position - 6].StoresField(state) && code[position - 5].opcode == OpCodes.Ldc_I4_1 &&
            code[position - 4].opcode == OpCodes.Ret && code[position - 3].opcode == OpCodes.Ldarg_0 &&
            code[position - 2].opcode == OpCodes.Ldc_I4_M1 && code[position - 1].StoresField(state),
            "save GC is the very first call after state 6 resumes and transitions to -1");

        var harness = new Harmony("checks.save.memory");
        try
        {
            check(SaveGcSkip.Initialize(null, true), "save GC hook can attach");
            harness.Patch(AccessTools.Method(typeof(PerformanceImprove.BackgroundBudget), "UnderPressure"),
                prefix: new HarmonyMethod(typeof(LoadGuardChecks), nameof(SystemPressure)));
            harness.Patch(AccessTools.Method(typeof(Load), "SafeReadMemoryMb"),
                prefix: new HarmonyMethod(typeof(LoadGuardChecks), nameof(Memory)));
            reserved = 2000;
            heap = 1500;
            var iterator = FormatterServices.GetUninitializedObject(type);
            var begin = AccessTools.Method(typeof(SaveGcSkip), "TickPrefix");
            var end = AccessTools.Method(typeof(SaveGcSkip), "TickFinalizer");
            var collect = AccessTools.Method(typeof(SaveGcSkip), "GcCollectPrefix");
            bool Allow() => (bool)collect.Invoke(null, null);
            foreach (int other in new[] { -1, 0, 5, 7, 8 })
            {
                state.SetValue(iterator, other);
                object[] args = { iterator, null };
                begin.Invoke(null, args);
                state.SetValue(iterator, -1);
                check(Allow(), "save GC leaves callbacks in resume state " + other + " alone");
                end.Invoke(null, new[] { args[1] });
            }
            object[] tick = { iterator, null };
            state.SetValue(iterator, 6);
            begin.Invoke(null, tick);
            check(Allow(), "save GC never suppresses other prefixes before MoveNext runs");
            state.SetValue(iterator, -1);
            object[] nested = { null, null };
            begin.Invoke(null, nested);
            check(Allow(), "nested non-save tick cannot borrow the outer GC skip");
            end.Invoke(null, new[] { nested[1] });
            long before = SaveGcSkip.SkippedSaveGcs;
            gc.Invoke(null, null);
            check(Allow() && SaveGcSkip.SkippedSaveGcs == before + 1,
                "save GC skips exactly once when the real save step resumes with headroom");
            end.Invoke(null, new[] { tick[1] });
            state.SetValue(iterator, 6);
            begin.Invoke(null, tick);
            state.SetValue(iterator, -1);
            reserved = 4096;
            check(Allow(), "memory pressure preserves native save collection");
            reserved = 2000;
            check(Allow(), "memory pressure consumes the skip opportunity without suppressing later GC");
            end.Invoke(null, new[] { tick[1] });
            state.SetValue(iterator, 6);
            begin.Invoke(null, tick);
            state.SetValue(iterator, -1);
            pressure = true;
            refreshed = false;
            check(Allow(), "low system headroom keeps save GC despite normal Unity and Mono readings");
            check(refreshed, "save collection rechecks system memory before skipping");
            pressure = false;
            end.Invoke(null, new[] { tick[1] });
            state.SetValue(iterator, 6);
            begin.Invoke(null, tick);
            state.SetValue(iterator, -1);
            SaveGcSkip.Toggle(false);
            check(Allow(), "turning off the host cancels an armed save GC skip");
            SaveGcSkip.Toggle(true);
            end.Invoke(null, new[] { tick[1] });
        }
        finally { pressure = false; SaveGcSkip.Unload(); harness.UnpatchAll(harness.Id); }
    }

    internal static void VerifyCleanup(Action<bool, string> check)
    {
        check(!Load.ShouldDeferNormalFirstUnload(true, true, false, false, 32000, 0, 1000, 0) &&
            !Load.ShouldDeferNormalFirstUnload(true, true, false, false, 32000, 1000, 0, 0),
            "memory pressure guard rejects zero profiler readings");
        State.BeginPasses(false, true);
        check(!State.ShouldSkip(), "outer load keeps initial cleanup");
        State.BeginPasses(true, true, true);
        check(!State.ShouldSkip() && !State.ShouldSkip(), "nested load keeps all cleanups");
        State.End();
        check(!State.ShouldSkip(), "outer load with nested work keeps its formerly redundant cleanup");
        State.End();
        State.Begin(true);
        check(!State.ShouldSkip(), "first pass is kept before an interleaved process");
        State.ObserveOtherProcess();
        check(!State.ShouldSkip(), "other work between cleanups keeps the final pass");
        State.End();
        State.Begin(true);
        bool leaked = System.Threading.Tasks.Task.Run(() => State.ShouldSkip() || State.ShouldSkip()).Result;
        check(!leaked && !State.ShouldSkip() && State.ShouldSkip(), "another thread cannot consume the registration window");
        State.End();
        State.Begin(true);
        State.Begin(true);
        State.Reset();
        check(!State.Tracking && !State.ShouldSkip(), "module reset cancels the entire nested registration chain");
    }

    internal static void VerifyLoadPrefix(Action<bool, string> check)
    {
        var harness = new Harmony("checks.load.memory");
        var begin = AccessTools.Method(typeof(Load), "LoadAreaPrefix");
        var end = AccessTools.Method(typeof(Load), "LoadAreaFinalizer");
        var enqueue = AccessTools.Method(typeof(Load), "StartProcessPrefix");
        var cleanup = typeof(Kingmaker.Game).GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic)
            .Single(t => Load.IsCleanupProcess(t));
        void Register(object[] args) => begin.Invoke(null, new object[] { args });
        bool Skip()
        {
            var process = FormatterServices.GetUninitializedObject(cleanup);
            var args = new[] { process };
            enqueue.Invoke(null, args);
            return !ReferenceEquals(process, args[0]);
        }
        var area = Empty<BlueprintArea>();
        Load.ConfigureNormalSkip(true);
        try
        {
            harness.Patch(AccessTools.Method(typeof(Load), "SafeReadSystemMemoryMb"),
                prefix: new HarmonyMethod(typeof(LoadGuardChecks), nameof(SystemRam)));
            harness.Patch(AccessTools.Method(typeof(PerformanceImprove.BackgroundBudget), "UnderPressure"),
                prefix: new HarmonyMethod(typeof(LoadGuardChecks), nameof(SystemPressure)));
            harness.Patch(AccessTools.Method(typeof(Load), "SafeReadMemoryMb"),
                prefix: new HarmonyMethod(typeof(LoadGuardChecks), nameof(Memory)));
            Register(null);
            check(!State.ShouldSkip() && !State.ShouldSkip(), "missing arguments never skip an unload");
            end.Invoke(null, null);
            Register(new object[] { area, null, (AutoSaveMode)999, false, null, null });
            check(!State.ShouldSkip() && !State.ShouldSkip(), "unknown autosave modes preserve both cleanups");
            end.Invoke(null, null);
            Register(new object[] { area, null, AutoSaveMode.None, false, "bad save", null });
            check(!State.ShouldSkip() && !State.ShouldSkip(), "malformed save is never treated as a normal transition");
            end.Invoke(null, null);
            Register(new object[] { area, null, AutoSaveMode.None, true, null, null });
            check(!State.ShouldSkip() && !State.ShouldSkip(), "forced unload keeps both cleanups");
            end.Invoke(null, null);
            Register(new object[] { area, null, AutoSaveMode.WhenAreaIsUnloaded, false, null, null });
            check(!State.ShouldSkip() && !State.ShouldSkip(), "autosave between cleanups preserves both passes");
            end.Invoke(null, null);
            Register(new object[] { area, null, AutoSaveMode.None, false, null, null });
            check(!State.ShouldSkip() && State.ShouldSkip(), "adjacent normal cleanups remain optimized");
            end.Invoke(null, null);
            Load.ConfigureSmartAssetUnload(true);
            Load.Configure(true);
            reserved = 2000;
            heap = 1500;
            pressure = true;
            refreshed = false;
            Register(new object[] { area, null, AutoSaveMode.None, false, null, null });
            check(!Skip() && !Skip(), "system pressure keeps both area cleanups despite local headroom");
            check(refreshed, "an area transition rechecks system memory before skipping");
            end.Invoke(null, null);
            pressure = false;
            for (int i = 0; i <= Load.SmartUnloadMaxConsecutiveSkips; i++)
            {
                Register(new object[] { area, null, AutoSaveMode.None, false, null, null });
                bool defer = i < Load.SmartUnloadMaxConsecutiveSkips;
                check(Skip() == defer && Skip() && Load.ConsecutiveSmartSkips == (defer ? i + 1 : 0),
                    "queue hook enforces the real-cleanup streak limit on transition " + (i + 1));
                end.Invoke(null, null);
            }
            var save = Empty<SaveInfo>();
            void SaveCheck(long unity, long mono, bool skip, string message)
            {
                reserved = unity;
                heap = mono;
                Register(new object[] { area, null, AutoSaveMode.None, false, save, null });
                check(Skip() == skip && !Skip(), message);
                end.Invoke(null, null);
            }
            SaveCheck(0, 1024, false, "save load keeps cleanup on an unavailable Unity reading");
            SaveCheck(1024, -1, false, "save load keeps cleanup on an unavailable Mono reading");
            SaveCheck(4096, 1500, false, "save load keeps cleanup at the reserved-memory ceiling");
            SaveCheck(2000, 3072, false, "save load keeps cleanup at the heap ceiling");
            SaveCheck(4095, 3071, true, "save load with headroom skips only the first cleanup");
            area.IsGlobalMap = true;
            Register(new object[] { area, null, AutoSaveMode.None, false, null, null });
            check(!State.ShouldSkip() && State.ShouldSkip(), "world map keeps pass one and can skip only a duplicate");
            end.Invoke(null, null);
            SaveCheck(1000, 1000, false, "world-map save keeps both passes despite headroom");
        }
        finally
        {
            end.Invoke(null, null);
            pressure = false;
            Load.ConfigureSmartAssetUnload(false);
            Load.Configure(false);
            harness.UnpatchAll(harness.Id);
        }
    }
}
