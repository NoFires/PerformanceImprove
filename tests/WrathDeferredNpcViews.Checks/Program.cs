using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using HarmonyLib;
using Kingmaker.Blueprints;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.UnitLogic;
using WrathDeferredNpcViews;
using WrathLifecycleFix;

internal static class Program
{
    private const string Managed = @"D:\SteamLibrary\steamapps\common\Pathfinder Second Adventure\Wrath_Data\Managed";
    private static int count;
    private static void Check(bool condition, string message)
    { if (!condition) throw new Exception(message); count++; Console.WriteLine("PASS " + message); }
    private static int Main()
    {
        AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
        {
            string path = System.IO.Path.Combine(Managed, new AssemblyName(e.Name).Name + ".dll");
            return System.IO.File.Exists(path) ? Assembly.LoadFrom(path) : null;
        };
        try { RunPolicy(); RunWeakSet(); RunDiagnostics(); RunRewrite(); RunWarmup(); RunActualIl(); Console.WriteLine($"{count} checks passed"); return 0; }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
    private static void RunPolicy()
    {
        var peaceful = new BlueprintFaction { Peaceful = true, AssetGuid = BlueprintGuid.NewGuid() };
        var civilian = new BlueprintUnit { AssetGuid = BlueprintGuid.NewGuid(), Faction = peaceful };
        var factionRef = AccessTools.Field(typeof(BlueprintUnit), "m_Faction").GetValue(civilian);
        AccessTools.Property(typeof(BlueprintReferenceBase), "Cached").SetValue(factionRef, peaceful);
        Check(civilian.Faction.Peaceful && Policy.AllowedBlueprint(civilian, null, false),
            "unlisted peaceful civilians are eligible in narrow mode");
        Check(!Policy.IsCivilianFaction(null, peaceful) && !Policy.IsCivilianFaction(new BlueprintUnit(), null),
            "missing blueprint or faction cannot establish noncombatant status");
        Check(!Policy.AllowedBlueprint(null, peaceful, true) && !Policy.AllowedBlueprint(new BlueprintUnit(), peaceful, true),
            "unknown and empty blueprint IDs are rejected even in broad mode");
        var guard = new BlueprintFaction { NeverJoinCombat = true };
        Check(!Policy.AllowedBlueprint(civilian, guard, false) && Policy.AllowedBlueprint(civilian, guard, true),
            "attackable NeverJoinCombat units remain eligible only for broader guarded checks");
        foreach (var faction in new[]
        {
            new BlueprintFaction { Neutral = true },
            new BlueprintFaction { Peaceful = true, Neutral = true },
            new BlueprintFaction { Peaceful = true, IsDirectlyControllable = true },
            new BlueprintFaction { Peaceful = true, AlwaysEnemy = true },
            new BlueprintFaction { Peaceful = true, EnemyForEveryone = true }
        })
            Check(!Policy.IsCivilianFaction(civilian, faction), "conflicting or combat-capable factions are not civilians");
        civilian.AssetGuid = BlueprintGuid.Parse("6a4b1324c7eb87a49a9c781021734e72");
        peaceful.Peaceful = false;
        Check(!Policy.AllowedBlueprint(civilian, null, false) &&
            Policy.AllowedBlueprint(civilian, new BlueprintFaction { Peaceful = true }, false),
            "a former commoner ID has no privilege and saved faction overrides take precedence");
        peaceful.Peaceful = true;
        var attacks = new BlueprintFactionReference[] { null };
        AccessTools.Field(typeof(BlueprintFaction), "m_AttackFactions").SetValue(peaceful, attacks);
        Check(!Policy.IsCivilianFaction(civilian, null), "unresolved faction attack targets fail closed");
        AccessTools.Field(typeof(BlueprintFaction), "m_AttackFactions").SetValue(peaceful, null);
        civilian.FactionOverrides = new FactionOverrides();
        AccessTools.Field(typeof(FactionOverrides), "m_AttackFactionsToAdd").SetValue(civilian.FactionOverrides, attacks);
        Check(!Policy.IsCivilianFaction(civilian, peaceful), "unit attack overrides survive saved faction changes");
        AccessTools.Field(typeof(FactionOverrides), "m_AttackFactionsToAdd").SetValue(civilian.FactionOverrides, null);
        AccessTools.Field(typeof(FactionOverrides), "m_AttackFactionsToRemove").SetValue(civilian.FactionOverrides, attacks);
        Check(Policy.IsCivilianFaction(civilian, null), "removing attack targets does not add combat potential");
        Check(Policy.KnownChapter(3) && Policy.KnownChapter(4) && Policy.KnownChapter(5) && Policy.KnownChapter(6) && !Policy.KnownChapter(2),
            "chapter four not blanket-disabled; unknown/siege chapters excluded");
        Check(!Policy.NeedsFull(true, true, true, false, 46 * 46, 45), "distant safe commoner stays deferred");
        Check(Policy.NeedsFull(true, true, true, false, 45 * 45, 45), "radius boundary prewarms");
        Check(Policy.NeedsFull(true, true, true, true, 100000, 45), "camera overrides party distance");
        Check(Policy.NeedsFull(true, false, true, false, 100000, 45), "missing party fails open to full view");
        Check(Policy.NeedsFull(true, true, false, false, 100000, 45), "missing camera fails open to full view");
        Check(Policy.NeedsFull(false, true, true, false, 100000, 45), "changed safety restores full view");
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10000; i++) Policy.AllowedBlueprint(civilian, null, (i & 1) == 0);
        Check(GC.GetAllocatedBytesForCurrentThread() == before, "broad and narrow NPC filtering avoid GUID strings and attack sets");
        Check(Policy.NeedsFull(true, true, true, false, double.NaN, 45), "invalid NaN position cannot leave a model deferred");
        Check(Policy.NeedsFull(true, true, true, false, double.PositiveInfinity, 45), "invalid infinite position restores full view");

        Check(Policy.AllowedArea(Policy.AreaId, false, 3, false), "legacy AllowedArea accepts Drezen in chapter 3");
        Check(!Policy.AllowedArea(Policy.AreaId, false, 2, false), "legacy AllowedArea rejects Drezen in chapter 2");
        Check(!Policy.AllowedArea("11111111111111111111111111111111", false, 4, false), "legacy AllowedArea rejects other areas");
        Check(Policy.AllowedArea("11111111111111111111111111111111", false, 1, true), "generalized AllowedArea accepts regular areas in chapter 1");
        Check(!Policy.AllowedArea("11111111111111111111111111111111", true, 4, true), "generalized AllowedArea excludes HideParty global map");
        Check(!Policy.AllowedArea(Policy.StoryReturnAreaId, false, 5, true), "generalized AllowedArea excludes story return siege map");
        Check(!Policy.AllowedArea("", false, 4, true) && !Policy.AllowedArea(null, false, 4, true), "AllowedArea rejects empty area guid");

        Check(Policy.IsNonHostileFaction(true, false, false, false, false, false, false), "peaceful non-attacking faction accepted");
        Check(!Policy.IsNonHostileFaction(false, false, false, false, false, false, false), "missing faction rejected");
        Check(!Policy.IsNonHostileFaction(true, true, false, false, false, false, false), "directly controllable faction rejected");
        Check(!Policy.IsNonHostileFaction(true, false, true, false, false, false, false), "player faction rejected");
        Check(!Policy.IsNonHostileFaction(true, false, false, true, false, false, false), "AlwaysEnemy faction rejected");
        Check(!Policy.IsNonHostileFaction(true, false, false, false, true, false, false), "EnemyForEveryone faction rejected");
        Check(!Policy.IsNonHostileFaction(true, false, false, false, false, true, false), "faction attacking player rejected");
        Check(!Policy.IsNonHostileFaction(true, false, false, false, false, false, true), "unit attacking player rejected");

        Check(Policy.EligiblePlaceholderView(true, true, false, true, false, true, false, false, false, false, true, false, true),
            "generalized placeholder view eligible when visible, live, optHide, non-hostile");
        Check(!Policy.EligiblePlaceholderView(false, true, true, true, false, true, false, false, false, false, true, false, true),
            "placeholder view disabled when DeferPlaceholders=false");
        Check(!Policy.EligiblePlaceholderView(true, true, false, false, false, true, false, false, false, false, true, false, true),
            "hidden placeholder view not deferred by view layer");
        Check(!Policy.EligiblePlaceholderView(true, true, false, true, true, true, false, false, false, false, true, false, true),
            "dead placeholder view rejected");
        Check(!Policy.EligiblePlaceholderView(true, true, false, true, false, true, true, false, false, false, true, false, true),
            "vendor placeholder view rejected");
        Check(!Policy.EligiblePlaceholderView(true, true, false, true, false, true, false, true, false, false, true, false, true),
            "doll placeholder view rejected");
        Check(!Policy.EligiblePlaceholderView(true, true, false, true, false, true, false, false, true, false, true, false, true),
            "ragdoll placeholder view rejected");
        Check(!Policy.EligiblePlaceholderView(true, true, false, true, false, true, false, false, false, true, true, false, true),
            "dismemberment placeholder view rejected");
        Check(!Policy.EligiblePlaceholderView(true, true, false, true, false, true, false, false, false, false, true, true, true),
            "companion placeholder view rejected");
        Check(!Policy.EligiblePlaceholderView(true, true, false, true, false, true, false, false, false, false, true, false, false),
            "hostile placeholder view rejected");
        Check(!Policy.EligiblePlaceholderView(true, true, false, true, false, false, false, false, false, false, true, false, true),
            "non-optHide combat/dungeon unit rejected in generalized mode");
        Check(Policy.EligiblePlaceholderView(true, false, true, true, false, false, false, false, false, false, true, false, true),
            "Drezen-only placeholder mode accepts Drezen non-optHide safe NPC");

        Check(!Policy.ShouldCutsceneTripBarrier(true, true, false, false, true), "ambient background cutscene does not trip global barrier");
        Check(!Policy.ShouldCutsceneTripBarrier(true, true, false, false, false), "non-locking non-exclusive cutscene does not trip global barrier");
        Check(Policy.ShouldCutsceneTripBarrier(true, true, true, false, false), "LockControls cutscene trips barrier");
        Check(Policy.ShouldCutsceneTripBarrier(true, true, false, true, false), "Exclusive cutscene trips barrier");
        Check(Policy.ShouldCutsceneTripBarrier(false, true, false, false, false) &&
            Policy.ShouldCutsceneTripBarrier(true, false, false, false, false), "null cutscene player or blueprint fails closed to barrier");

        Check(Policy.ShouldCutsceneRequireActor(false, true, true, false, false, true) &&
            Policy.ShouldCutsceneRequireActor(false, true, true, false, false, false),
            "ShouldCutsceneRequireActor preserves legacy eager actor restore when DeferPlaceholders=false");
        Check(!Policy.ShouldCutsceneRequireActor(true, true, true, false, false, true) &&
            !Policy.ShouldCutsceneRequireActor(true, true, true, false, false, false),
            "ShouldCutsceneRequireActor skips non-locking non-exclusive cutscenes when DeferPlaceholders=true");
        Check(Policy.ShouldCutsceneRequireActor(true, true, true, true, false, false) &&
            Policy.ShouldCutsceneRequireActor(true, true, true, false, true, false) &&
            Policy.ShouldCutsceneRequireActor(true, false, true, false, false, false) &&
            Policy.ShouldCutsceneRequireActor(true, true, false, false, false, false),
            "ShouldCutsceneRequireActor restores actors for locking, exclusive, or malformed cutscenes");

        Check(Policy.ShouldEvaluatorForceRestore(false, true, false, false) &&
            Policy.ShouldEvaluatorForceRestore(false, true, true, false) &&
            Policy.ShouldEvaluatorForceRestore(false, false, false, false),
            "ShouldEvaluatorForceRestore preserves legacy restore when DeferPlaceholders=false");
        Check(!Policy.ShouldEvaluatorForceRestore(true, true, false, false) &&
            !Policy.ShouldEvaluatorForceRestore(true, true, true, true),
            "ShouldEvaluatorForceRestore skips evaluator restore during loading when DeferPlaceholders=true");
        Check(!Policy.ShouldEvaluatorForceRestore(true, false, true, false),
            "ShouldEvaluatorForceRestore skips non-blocking ambient cutscene ticks after loading");
        Check(Policy.ShouldEvaluatorForceRestore(true, false, true, true) &&
            Policy.ShouldEvaluatorForceRestore(true, false, false, false),
            "ShouldEvaluatorForceRestore keeps blocking cutscenes and post-load scripts eager");

        Check(!Policy.EligiblePlaceholderView(true, true, false, true, false, true, false, false, false, false, true, false, true, hasRoaming: true) &&
            Policy.EligiblePlaceholderView(true, true, false, true, false, true, false, false, false, false, true, false, true, hasRoaming: false),
            "roaming placeholder view excluded from deferral");

        Check(!Policy.ShouldDeferNonUrgentWarm(0.016f, 0, 0), "healthy frame with idle atlas queues allows offscreen prewarm");
        Check(Policy.ShouldDeferNonUrgentWarm(0.030f, 0, 0), "slow frame defers offscreen prewarm");
        Check(Policy.ShouldDeferNonUrgentWarm(0.016f, 1, 0), "pending CharacterAtlasService queue defers offscreen prewarm");
        Check(Policy.ShouldDeferNonUrgentWarm(0.016f, 0, 1), "pending DxtCompressorService queue defers offscreen prewarm");
        Check(!Policy.ShouldDeferNonUrgentWarm(float.NaN, 0, 0) && !Policy.ShouldDeferNonUrgentWarm(float.PositiveInfinity, 0, 0),
            "NaN/Infinity frame delta with idle queues does not defer");
        Check(Policy.ShouldDeferNonUrgentWarm(float.NaN, 1, 0), "NaN frame delta with pending atlas still defers");

        Check(Policy.NextIngameScanDelay(Policy.WarmKind.Urgent, false, 0.016f) == 0.0, "urgent warm reschedules immediately");
        Check(Math.Abs(Policy.NextIngameScanDelay(Policy.WarmKind.Viewport, false, 0.016f) - 0.035) < 1e-9, "viewport warm uses 35ms cooldown");
        Check(Math.Abs(Policy.NextIngameScanDelay(Policy.WarmKind.OffscreenPrewarm, false, 0.016f) - 0.08) < 1e-9, "offscreen prewarm uses 80ms cooldown");
        Check(Math.Abs(Policy.NextIngameScanDelay(Policy.WarmKind.None, true, 0.030f) - 0.12) < 1e-9, "slow-frame backpressure uses 120ms backoff");
        Check(Math.Abs(Policy.NextIngameScanDelay(Policy.WarmKind.None, true, 0.016f) - 0.05) < 1e-9, "atlas-queue backpressure uses 50ms backoff");
        Check(Math.Abs(Policy.NextIngameScanDelay(Policy.WarmKind.None, false, 0.016f) - 0.1) < 1e-9, "idle scan uses 100ms interval");

        Check(Policy.MemoryPressure(8 * 1024, 7L << 30) && !Policy.MemoryPressure(0, 7L << 30) &&
            !Policy.MemoryPressure(16 * 1024, 7L << 30), "only high measured heap pressure reduces warmup budgets");
        double normal = Policy.BudgetDelay(true, 0.016f, false);
        Check(normal > 0 && Policy.BudgetDelay(true, 0.04f, false) > normal &&
            Policy.BudgetDelay(true, 0.016f, true) > normal && Policy.BudgetDelay(false, 0.04f, true) == normal,
            "adaptive warmup backs off on slow frames and memory pressure and can be disabled");
        var defaults = new WrathDeferredNpcViews.Settings();
        Check(defaults.DeferPlaceholders && defaults.AllPeacefulAreas && !defaults.ProfileOnly,
            "NPC deferral optimizations default to true while ProfileOnly defaults to false");
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference AddUnrooted(WeakWorkSet<object> set)
    { var value = new object(); set.Add(value); return new WeakReference(value); }
    private static void RunWeakSet()
    {
        var set = new WeakWorkSet<object>(2);
        var first = new object(); var second = new object(); var third = new object();
        Check(set.Add(first) && !set.Add(first), "duplicate capture rejected");
        Check(set.Add(second) && !set.Add(third), "bounded queue rejects capacity overflow");
        set.Failed(first, 0, false);
        Check(!set.Ready(first, 1, false) && set.Ready(second, 1, false) && set.Ready(first, 1, true),
            "failed view backs off independently while its first urgent request can take priority");
        set.Failed(first, 1, true);
        Check(!set.Ready(first, 4.999, true) && set.Ready(first, 5, false),
            "repeated urgent requests honor per-unit exponential retry deadlines");
        for (int i = 0; i < 100; i++) set.Failed(first, 5, true);
        Check(set.Ready(first, 13, false), "retry deadline remains bounded after many failures");
        set.Complete(first);
        Check(!set.Contains(first) && set.Seen(first) && !set.Add(first), "completed owner never deferred twice");
        Check(set.Add(third) && set.Snapshot().Count == 2, "completed slot reusable");
        var weakSet = new WeakWorkSet<object>(2);
        WeakReference reference = AddUnrooted(weakSet);
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        Check(!reference.IsAlive && weakSet.Snapshot().Count == 0, "pending work and completion records do not root units");
        var crowd = new WeakWorkSet<object>(256);
        var units = Enumerable.Range(0, 256).Select(_ => new object()).ToList();
        foreach (var unit in units) crowd.Add(unit);
        for (int i = 0; i < units.Count; i += 3) crowd.Complete(units[i]);
        var pending = crowd.Snapshot();
        Check(pending.SequenceEqual(units.Where((_, i) => i % 3 != 0)), "compaction retains stable scan priority");
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int scan = 0; scan < 1000; scan++) crowd.Snapshot(pending);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Check(allocated == 0, "1000 warmed-up NPC queue scans allocate zero bytes, measured " + allocated);
        var flush = AccessTools.MethodDelegate<Func<string, bool>>(AccessTools.Method(typeof(WrathDeferredNpcViews.Main), "Flush"));
        flush("script_barrier");
        before = GC.GetAllocatedBytesForCurrentThread();
        for (int tick = 0; tick < 1000; tick++) flush("script_barrier");
        allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Check(allocated == 0, "1000 empty combat barriers allocate zero bytes, measured " + allocated);
        Check(crowd.PendingCount == 170 && crowd.MayHavePending && pending.Count == 170, "reused buffer and count reflect live entries only");
        foreach (var unit in pending) crowd.Complete(unit);
        Check(crowd.Snapshot(pending).Count == 0 && !crowd.MayHavePending, "drained scan releases strong references and stops polling");
        GC.KeepAlive(units);
        GC.KeepAlive(first); GC.KeepAlive(second); GC.KeepAlive(third);
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference RecordDiagnostic()
    {
        T Empty<T>() => (T)FormatterServices.GetUninitializedObject(typeof(T));
        var unit = Empty<UnitEntityData>();
        unit.Descriptor = Empty<UnitDescriptor>();
        var progression = Empty<UnitProgressionData>();
        var level = AccessTools.Field(typeof(UnitProgressionData), "m_CharacterLevel");
        AccessTools.Field(typeof(UnitDescriptor), "Progression").SetValue(unit.Descriptor, progression);
        AccessTools.Property(typeof(UnitDescriptor), "OriginalBlueprint").SetValue(unit.Descriptor, new BlueprintUnit { name = "Civilian" });
        NpcDiagnostics.Record(unit, "view_deferred", "spawn");
        var row = NpcDiagnostics.Recent().Single();
        Check(level.GetValue(progression) == null && row.Blueprint == "Civilian" && row.Level == -1,
            "observing a partially constructed NPC leaves the native lazy level cache untouched");
        level.SetValue(progression, 2);
        for (int i = 0; i < 20; i++) NpcDiagnostics.Record(unit, "view_restored", i.ToString());
        return new WeakReference(unit);
    }
    private static void RunDiagnostics()
    {
        Check(!NpcDiagnostics.Enabled, "NPC history starts disabled");
        NpcDiagnostics.Enabled = true;
        var weak = RecordDiagnostic();
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        var rows = NpcDiagnostics.Recent();
        Check(!weak.IsAlive && rows.Length == 16 && rows[0].Reason == "19" && rows[15].Reason == "4" &&
            rows[0].Level == 2 && rows[0].State == "view_restored", "bounded NPC history shows newest first without retaining entities");
        NpcDiagnostics.Enabled = false;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++) NpcDiagnostics.Record(null, "view_restored", "test");
        Check(GC.GetAllocatedBytesForCurrentThread() == before && NpcDiagnostics.Recent().Length == 0 &&
            NpcDiagnostics.Pending().Length == 0, "disabling NPC history clears all rows and records without allocation");
    }
    private sealed class Surrogate
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal string View()
        { string handle = Request("normal", false); if (handle == null) handle = Request("legacy", false); return handle; }
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal string Spawn(string blueprint, int position, int rotation, object state, string uniqueId)
        { string handle = Request("spawn", false); if (handle == null) handle = Request("legacy", false); return handle; }
    }
    private static bool lastHold;
    private static object expectedState;
    private static string Request(string asset, bool hold) { lastHold = hold; return asset; }
    private static string SelectView(string original, Surrogate instance) => instance == null ? "invalid" : "dummy:" + original;
    private static string SelectSpawn(string original, string bp, int position, object state) => bp == "bp" && position == 73 && state == expectedState ? "dummy:" + original : "invalid";
    private sealed class Sequence : IEnumerator, IDisposable
    {
        internal int Disposals;
        internal Exception Failure;
        private int index = -1;
        internal readonly object Token = new object();
        public object Current => index == 0 ? Token : null;
        public bool MoveNext() { if (Failure != null) throw Failure; return ++index < 2; }
        public void Reset() => throw new NotSupportedException();
        public void Dispose() => Disposals++;
    }
    private static void RunWarmup()
    {
        var source = new Sequence(); int calls = 0, completed = 0;
        var wrapped = WarmupSequence.Append(source, () => true, () => ++calls <= 2, () => completed++);
        Check(wrapped.MoveNext() && wrapped.Current == source.Token && calls == 0, "original loading yield forwarded before warmup");
        Check(wrapped.MoveNext() && wrapped.Current == null && calls == 0, "original null yield unchanged");
        int extraFrames = 0; while (wrapped.MoveNext()) extraFrames++;
        Check(extraFrames == 2 && calls == 3 && completed == 1 && source.Disposals == 1, "one warm operation per added frame and original disposed");
        source = new Sequence(); calls = 0;
        wrapped = WarmupSequence.Append(source, () => false, () => { calls++; return true; }, () => { });
        while (wrapped.MoveNext()) { }
        Check(calls == 0 && source.Disposals == 1, "changed area generation cancels warmup");
        source = new Sequence(); wrapped = WarmupSequence.Append(source, () => true, () => true, () => { });
        wrapped.MoveNext(); ((IDisposable)wrapped).Dispose();
        Check(source.Disposals == 1, "cancelled loading iterator disposes original");
        var originalError = new InvalidOperationException("original loading error");
        source = new Sequence { Failure = originalError }; calls = 0;
        wrapped = WarmupSequence.Append(source, () => true, () => { calls++; return true; }, () => { });
        Exception observed = null; try { wrapped.MoveNext(); } catch (Exception ex) { observed = ex; }
        Check(observed == originalError && calls == 0 && source.Disposals == 1, "original loading exception preserved without starting warmup");
    }
    private static IEnumerable<CodeInstruction> ViewRewrite(IEnumerable<CodeInstruction> code)
    {
        var output = ResourceRewriter.Rewrite(code, AccessTools.Method(typeof(Program), nameof(Request)),
            AccessTools.Method(typeof(Program), nameof(SelectView)), false, out bool applied);
        if (!applied) throw new Exception("surrogate view layout rejected"); return output;
    }
    private static IEnumerable<CodeInstruction> SpawnRewrite(IEnumerable<CodeInstruction> code)
    {
        var output = ResourceRewriter.Rewrite(code, AccessTools.Method(typeof(Program), nameof(Request)),
            AccessTools.Method(typeof(Program), nameof(SelectSpawn)), true, out bool applied);
        if (!applied) throw new Exception("surrogate spawn layout rejected"); return output;
    }
    private static void RunRewrite()
    {
        var harmony = new Harmony("WrathDeferredNpcViews.Checks");
        var instance = new Surrogate();
        Check(instance.View() == "normal", "surrogate original view");
        harmony.Patch(AccessTools.Method(typeof(Surrogate), "View"), transpiler: new HarmonyMethod(typeof(Program), nameof(ViewRewrite)));
        Check(instance.View() == "dummy:normal" && !lastHold, "real Harmony preserves Request(string,bool) stack and hold flag");
        harmony.Patch(AccessTools.Method(typeof(Surrogate), "Spawn"), transpiler: new HarmonyMethod(typeof(Program), nameof(SpawnRewrite)));
        expectedState = new object();
        Check(instance.Spawn("bp", 73, 1, expectedState, "id") == "dummy:spawn" && !lastHold, "real Harmony passes exact spawning arguments");
        harmony.UnpatchAll(harmony.Id);
        Check(instance.View() == "normal", "unpatch restores original request selection");
        var request = AccessTools.Method(typeof(Program), nameof(Request));
        var selector = AccessTools.Method(typeof(Program), nameof(SelectView));
        var one = new List<CodeInstruction> { new CodeInstruction(OpCodes.Ldstr, "one"), new CodeInstruction(OpCodes.Ldc_I4_0), new CodeInstruction(OpCodes.Call, request) };
        ResourceRewriter.Rewrite(one, request, selector, false, out bool applied);
        Check(!applied, "unexpected single request rejected");
        var three = one.Concat(one).Concat(one).ToArray();
        ResourceRewriter.Rewrite(three, request, selector, false, out applied);
        Check(!applied, "unexpected three requests rejected");
        var two = one.Concat(one).Select(c => new CodeInstruction(c)).ToArray();
        two[1].opcode = OpCodes.Ldc_I4_1;
        ResourceRewriter.Rewrite(two, request, selector, false, out applied);
        Check(!applied, "changed hold producer rejected");
        two = one.Concat(one).Select(c => new CodeInstruction(c)).ToArray();
        two[1].blocks.Add(new ExceptionBlock(ExceptionBlockType.BeginExceptionBlock));
        ResourceRewriter.Rewrite(two, request, selector, false, out applied);
        Check(!applied && two[1].blocks.Count == 1, "unexpected EH boundary rejected without input mutation");
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RunActualIl()
    {
        var unit = typeof(Kingmaker.EntitySystem.Entities.UnitEntityData);
        Check(GameCompatibility.Matches(unit.Assembly.Location), "exact installed game hash accepted");
        Check(!GameCompatibility.Matches(typeof(Program).Assembly.Location), "different assembly hash rejected");
        var filter = AccessTools.Method(typeof(Policy), nameof(Policy.AllowedBlueprint));
        foreach (string name in new[] { "Safe", "EnterSpawner", "EnterPlaceholder" })
            Check(PatchProcessor.GetOriginalInstructions(AccessTools.Method(typeof(WrathDeferredNpcViews.Main), name))
                .Any(i => i.Calls(filter)), name + " applies the same faction-based NPC scope");
        var hostile = AccessTools.Method(typeof(WrathDeferredNpcViews.Main), "IsBlueprintNonHostile");
        var attackSet = AccessTools.PropertyGetter(typeof(BlueprintUnit), nameof(BlueprintUnit.AttackFactions));
        Check(!PatchProcessor.GetOriginalInstructions(hostile).Any(i => i.Calls(attackSet)),
            "rechecking pending models does not construct the blueprint attack set");
        var request = AccessTools.Method(typeof(Kingmaker.ResourceManagement.BundledResourceHandle<Kingmaker.View.UnitEntityView>), "Request");
        var getter = AccessTools.Method(unit, "CreateView");
        var original = PatchProcessor.GetOriginalInstructions(getter).ToList();
        var rewritten = ResourceRewriter.Rewrite(original, request, AccessTools.Method(typeof(WrathDeferredNpcViews.Main), "ChooseViewAsset"), false, out bool applied);
        Check(applied && rewritten.Count == original.Count + 2, "actual game CreateView IL matched without executing Unity");
        Check(original.Count(c => c.Calls(request)) == rewritten.Count(c => c.Calls(request)), "original resource requests preserved");
        var spawner = AccessTools.Method(typeof(Kingmaker.Controllers.EntityCreationController), "SpawnUnit", new[] {
            typeof(Kingmaker.Blueprints.BlueprintUnit), typeof(UnityEngine.Vector3), typeof(UnityEngine.Quaternion), typeof(Kingmaker.EntitySystem.SceneEntitiesState), typeof(string) });
        original = PatchProcessor.GetOriginalInstructions(spawner).ToList();
        rewritten = ResourceRewriter.Rewrite(original, request, AccessTools.Method(typeof(WrathDeferredNpcViews.Main), "ChooseSpawnAsset"), true, out applied);
        Check(applied && rewritten.Count == original.Count + 4, "actual game SpawnUnit IL matched without executing Unity");
        Check(original.SelectMany(c => c.blocks).Count() == rewritten.SelectMany(c => c.blocks).Count(), "actual game EH metadata preserved");
        Check(AccessTools.Field(unit, "<HasDummyView>k__BackingField")?.FieldType == typeof(bool), "dummy flag exact field available");
        Check(AccessTools.Method(typeof(Kingmaker.Game), "AfterSceneLoaderFinishedArea")?.ReturnType == typeof(System.Collections.IEnumerator), "loading warmup hook exact return type");
        var afterSceneType = WrathDeferredNpcViews.Main.FindAfterSceneIteratorType();
        Check(afterSceneType != null && afterSceneType.Name.StartsWith("<AfterSceneLoaderFinishedArea>", StringComparison.Ordinal) &&
            typeof(IEnumerator).IsAssignableFrom(afterSceneType), "AfterSceneLoaderFinishedArea iterator type discoverable");
        Check(WrathDeferredNpcViews.Main.IsAfterSceneLoaderProcess(afterSceneType) &&
            !WrathDeferredNpcViews.Main.IsAfterSceneLoaderProcess(typeof(string)) &&
            !WrathDeferredNpcViews.Main.IsAfterSceneLoaderProcess(typeof(WarmupSequence)) &&
            !WrathDeferredNpcViews.Main.IsAfterSceneLoaderProcess(null), "IsAfterSceneLoaderProcess matches only the exact iterator type");
        var startLoading = AccessTools.Method(typeof(Kingmaker.EntitySystem.Persistence.LoadingProcess), "StartLoadingProcess",
            new[] { typeof(IEnumerator), typeof(Action), typeof(Kingmaker.EntitySystem.Persistence.LoadingProcessTag), typeof(Func<IDisposable>) });
        Check(startLoading != null && startLoading.GetParameters().Length == 4 &&
            startLoading.GetParameters()[0].Name == "process" && startLoading.GetParameters()[0].ParameterType == typeof(IEnumerator),
            "LoadingProcess.StartLoadingProcess exposes IEnumerator process first");
        var wrapMethod = AccessTools.Method(typeof(WrathDeferredNpcViews.Main), "WrapLoadingProcess");
        Check(wrapMethod != null && wrapMethod.GetParameters().Length == 1 &&
            wrapMethod.GetParameters()[0].Name == "process" && wrapMethod.GetParameters()[0].ParameterType == typeof(IEnumerator).MakeByRefType(),
            "WrapLoadingProcess takes ref IEnumerator process");
        var warmupHarmony = new Harmony("WrathDeferredNpcViews.Checks.WarmupHook");
        try
        {
            warmupHarmony.Patch(startLoading, prefix: new HarmonyMethod(wrapMethod));
            var startPatchInfo = Harmony.GetPatchInfo(startLoading);
            Check(startPatchInfo != null && startPatchInfo.Prefixes.Any(p => p.owner == warmupHarmony.Id), "WrapLoadingProcess attaches cleanly to StartLoadingProcess");
        }
        finally { warmupHarmony.UnpatchAll(warmupHarmony.Id); }
        var clearedInfo = Harmony.GetPatchInfo(startLoading);
        Check(clearedInfo == null || !clearedInfo.Prefixes.Any(p => p.owner == warmupHarmony.Id), "unpatch cleans WrapLoadingProcess hook");
        Check(AccessTools.Method(typeof(Kingmaker.ElementsSystem.Evaluator<Kingmaker.EntitySystem.Entities.UnitEntityData>), "TryGetValue") != null, "TryGetValue escape hook available");
        Check(AccessTools.Method(typeof(Kingmaker.AreaLogic.Cutscenes.CutscenePlayerData), "Start") != null &&
            AccessTools.Method(typeof(Kingmaker.Controllers.Dialog.DialogController), "StartDialog") != null, "cutscene and dialog barrier hooks available");
        Check(AccessTools.Method(unit, "JoinCombat", new[] { typeof(bool) }) != null, "combat escape hook available before unit joins combat");
        var views = typeof(WrathDeferredNpcViews.Main);
        var combat = AccessTools.Method(views, "CombatUpdated");
        Check(!PatchProcessor.GetOriginalInstructions(combat).Any(c => c.Calls(AccessTools.Method(views, "ScriptBarrier"))) &&
            combat.GetParameters().Any(p => p.Name == "__state" && p.ParameterType == typeof(bool)),
            "combat updates protect once on entry without a full synchronous script flush every tick");
        Check(AccessTools.Property(typeof(Kingmaker.Player), "Chapter")?.PropertyType == typeof(int) &&
            AccessTools.Method(typeof(Kingmaker.Player), "SetChapter", new[] { typeof(int) }) != null, "chapter guard and transition hook available");
        Check(AccessTools.Method(typeof(Kingmaker.UnitLogic.Commands.Base.UnitCommand), "Init", new[] { unit }) != null &&
            AccessTools.Method(typeof(Kingmaker.UnitLogic.Commands.Base.UnitCommand), "Start", Type.EmptyTypes) != null,
            "command initialization and execution escape hooks available");
        var tryMethod = AccessTools.Method(typeof(Kingmaker.ElementsSystem.Evaluator<Kingmaker.EntitySystem.Entities.UnitEntityData>), "TryGetValue");
        Check(!PatchProcessor.GetOriginalInstructions(tryMethod).Any(c => c.operand is MethodInfo m && m.Name == "HandleGetValue"),
            "actual TryGetValue bypasses HandleGetValue and needs its own escape hook");

        var phType = typeof(Kingmaker.EntitySystem.Entities.UnitPlaceholderEntityData);
        Check(AccessTools.Method(phType, "BecomeUnit", Type.EmptyTypes) != null, "UnitPlaceholderEntityData.BecomeUnit() exists");
        foreach (string f in new[] { "m_Blueprint", "m_IsInGame", "m_IsFinallyDead", "m_IsOptimizedHide",
            "m_VendorTable", "m_Faction", "m_DollData", "m_Ragdoll", "m_Dismemberment", "m_Roaming" })
            Check(AccessTools.Field(phType, f) != null, "UnitPlaceholderEntityData field exists: " + f);
        Check(AccessTools.Field(phType, "m_Roaming")?.FieldType == typeof(Kingmaker.UnitLogic.Parts.UnitPartRoaming),
            "UnitPlaceholderEntityData.m_Roaming has UnitPartRoaming type");

        Check(AccessTools.Property(typeof(Kingmaker.Visual.CharacterSystem.CharacterAtlasService), "RequestsCount")?.PropertyType == typeof(int),
            "CharacterAtlasService.RequestsCount int property exists");
        var servicesType = AccessTools.TypeByName("Owlcat.Runtime.Core.Utils.Locator.Services");
        var getServiceInstance = servicesType?.GetMethod("GetInstance", Type.EmptyTypes);
        Check(getServiceInstance != null &&
            getServiceInstance.MakeGenericMethod(typeof(Kingmaker.Visual.CharacterSystem.CharacterAtlasService)).ReturnType ==
            typeof(Kingmaker.Visual.CharacterSystem.CharacterAtlasService),
            "Services.GetInstance<CharacterAtlasService>() resolves cleanly");

        var cpType = typeof(Kingmaker.AreaLogic.Cutscenes.CutscenePlayerData);
        Check(AccessTools.Property(cpType, "LockControls")?.PropertyType == typeof(bool), "CutscenePlayerData.LockControls bool property exists");
        Check(AccessTools.Property(cpType, "Exclusive")?.PropertyType == typeof(bool), "CutscenePlayerData.Exclusive bool property exists");
        Check(AccessTools.Field(typeof(Kingmaker.AreaLogic.Cutscenes.Cutscene), "IsBackground")?.FieldType == typeof(bool),
            "Cutscene.IsBackground bool field exists");
        Check(AccessTools.Property(typeof(Kingmaker.Blueprints.Area.BlueprintArea), "HideParty")?.PropertyType == typeof(bool),
            "BlueprintArea.HideParty bool property exists");

        var markUnitMethod = AccessTools.Method(typeof(Kingmaker.AreaLogic.Cutscenes.CutsceneControlledUnit), "MarkUnit",
            new[] { unit, typeof(Kingmaker.AreaLogic.Cutscenes.CutscenePlayerView) });
        var markParams = markUnitMethod?.GetParameters();
        var actorNeededMethod = AccessTools.Method(typeof(WrathDeferredNpcViews.Main), "ActorNeeded",
            new[] { unit, typeof(Kingmaker.AreaLogic.Cutscenes.CutscenePlayerView) });
        var actorParams = actorNeededMethod?.GetParameters();
        Check(markUnitMethod != null && markParams.Length == 2 && markParams[0].Name == "unit" && markParams[1].Name == "player" &&
            actorNeededMethod != null && actorParams.Length == 2 && actorParams[0].Name == "unit" && actorParams[1].Name == "player",
            "CutsceneControlledUnit.MarkUnit and ActorNeeded have matching (unit, player) parameters");

        var getControllingPlayer = AccessTools.Method(typeof(Kingmaker.AreaLogic.Cutscenes.CutsceneControlledUnit),
            "GetControllingPlayer", new[] { unit });
        Check(getControllingPlayer != null && getControllingPlayer.ReturnType == typeof(Kingmaker.AreaLogic.Cutscenes.CutscenePlayerView),
            "CutsceneControlledUnit.GetControllingPlayer(UnitEntityData) returns CutscenePlayerView");

        var npcCtxProp = AccessTools.Property(typeof(Kingmaker.Designers.EventConditionActionSystem.NamedParameters.NamedParametersContext.ContextData), "Current");
        var npcCutsceneProp = AccessTools.Property(typeof(Kingmaker.Designers.EventConditionActionSystem.NamedParameters.NamedParametersContext), "Cutscene");
        Check(npcCtxProp != null && npcCutsceneProp != null &&
            Kingmaker.ElementsSystem.ContextData<Kingmaker.Designers.EventConditionActionSystem.NamedParameters.NamedParametersContext.ContextData>.Current == null,
            "NamedParametersContext.ContextData.Current is null outside cutscene context");
        var npcContext = new Kingmaker.Designers.EventConditionActionSystem.NamedParameters.NamedParametersContext();
        using (npcContext.RequestContextData())
        {
            Check(ReferenceEquals(
                Kingmaker.ElementsSystem.ContextData<Kingmaker.Designers.EventConditionActionSystem.NamedParameters.NamedParametersContext.ContextData>.Current?.Context,
                npcContext),
                "NamedParametersContext.RequestContextData populates ContextData.Current cleanly offline");
        }
        Check(Kingmaker.ElementsSystem.ContextData<Kingmaker.Designers.EventConditionActionSystem.NamedParameters.NamedParametersContext.ContextData>.Current == null,
            "NamedParametersContext.ContextData.Current resets after Dispose");

        var equipOn = AccessTools.Method(typeof(Kingmaker.AreaLogic.Cutscenes.Commands.CommandEquipItemsTemporally), "OnTurnOn", new[] { cpType });
        var equipOff = AccessTools.Method(typeof(Kingmaker.AreaLogic.Cutscenes.Commands.CommandEquipItemsTemporally), "OnTurnOff", new[] { cpType });
        var crossfadeRun = AccessTools.Method(typeof(Kingmaker.AreaLogic.Cutscenes.Commands.CommandCrossfadeToIdle), "OnRun", new[] { cpType, typeof(bool) });
        var equipHook = AccessTools.Method(typeof(WrathDeferredNpcViews.Main), "CutsceneEquipNeeded");
        var crossfadeHook = AccessTools.Method(typeof(WrathDeferredNpcViews.Main), "CutsceneCrossfadeNeeded");
        Check(equipOn != null && equipOff != null && crossfadeRun != null && equipHook != null && crossfadeHook != null,
            "visual cutscene escape methods exist");

        var fixHarmony = new Harmony("WrathDeferredNpcViews.Checks.Fix2Hooks");
        try
        {
            fixHarmony.Patch(markUnitMethod, prefix: new HarmonyMethod(actorNeededMethod));
            fixHarmony.Patch(equipOn, prefix: new HarmonyMethod(equipHook));
            fixHarmony.Patch(equipOff, prefix: new HarmonyMethod(equipHook));
            fixHarmony.Patch(crossfadeRun, prefix: new HarmonyMethod(crossfadeHook));
            Check(Harmony.GetPatchInfo(markUnitMethod)?.Prefixes.Any(p => p.owner == fixHarmony.Id) == true &&
                Harmony.GetPatchInfo(equipOn)?.Prefixes.Any(p => p.owner == fixHarmony.Id) == true &&
                Harmony.GetPatchInfo(equipOff)?.Prefixes.Any(p => p.owner == fixHarmony.Id) == true &&
                Harmony.GetPatchInfo(crossfadeRun)?.Prefixes.Any(p => p.owner == fixHarmony.Id) == true,
                "ActorNeeded and visual cutscene escape hooks attach cleanly via Harmony");
        }
        finally { fixHarmony.UnpatchAll(fixHarmony.Id); }
    }
}
