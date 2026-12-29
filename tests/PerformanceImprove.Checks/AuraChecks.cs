using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Serialization;
using HarmonyLib;
using Kingmaker.Blueprints;
using Kingmaker.Controllers.Optimization;
using Kingmaker.ElementsSystem;
using Kingmaker.UnitLogic.Abilities.Blueprints;
using Kingmaker.UnitLogic.Abilities.Components.AreaEffects;
using Kingmaker.View.MapObjects;
using Kingmaker.View.MapObjects.SriptZones;
using Aura = PerformanceImprove.FriendlyAuraScansPatch;
using Area = Kingmaker.EntitySystem.Entities.AreaEffectEntityData;
using Unit = Kingmaker.EntitySystem.Entities.UnitEntityData;

internal static class AuraChecks
{
    private sealed class CustomLogic : AbilityAreaEffectRunAction { }
    private sealed class CustomBuff : AbilityAreaEffectBuff { }
    private static T Blank<T>() => (T)FormatterServices.GetUninitializedObject(typeof(T));

    internal static void Run(Action<bool, string> check)
    {
        var bp = Blank<BlueprintAbilityAreaEffect>();
        bp.Shape = AreaEffectShape.Cylinder;
        bp.ComponentsArray = Array.Empty<BlueprintComponent>();
        check(!Aura.IsSimpleBuff(bp), "empty area keeps native scans");
        var buff = Blank<AbilityAreaEffectBuff>();
        bp.ComponentsArray = new BlueprintComponent[] { buff, Blank<AbilityAreaEffectBuff>() };
        var ordinary = new Aura.State();
        check(Aura.IsSimpleBuff(bp) && ordinary.Scan(0, true) && !ordinary.Scan(1, true),
            "ordinary buff cylinders retain scan throttling");
        bp.Shape = AreaEffectShape.Wall;
        check(!Aura.IsSimpleBuff(bp), "walls keep native exits");
        bp.Shape = AreaEffectShape.Cylinder;
        bp.SpellResistance = true;
        check(!Aura.IsSimpleBuff(bp), "spell resistance checks keep native cadence");
        bp.SpellResistance = false;
        var action = Blank<AbilityAreaEffectRunAction>();
        bp.ComponentsArray = new BlueprintComponent[] { buff, action };
        action.Round = new ActionList { Actions = new GameAction[] { Blank<Kingmaker.Designers.EventConditionActionSystem.Actions.Conditional>() } };
        check(!Aura.IsSimpleBuff(bp), "a separate turn-end handler must see current round targets");
        action.UnitExit = action.Round;
        action.Round = new ActionList();
        check(!Aura.IsSimpleBuff(bp), "scripted exits must run before a departing ally changes faction");

        action.UnitMove = action.UnitExit;
        action.UnitExit = new ActionList();
        foreach (bool combat in new[] { true, false })
        {
            var moving = new Aura.State();
            int feet = 0, triggers = 0;
            // Already inside on frame 0. Walk a foot on each of frames 1..5, then stand still.
            for (int frame = 0; frame <= 20; frame++)
            {
                if (Aura.IsSimpleBuff(bp) && !moving.Scan(frame, combat)) continue;
                if (frame >= 1 && frame <= 5) feet++;
                if (feet == 5) { triggers++; feet = 0; }
            }
            check(triggers == 1 && feet == 0, "movement threshold reached once, combat=" + combat);
        }
        bp.ComponentsArray = new BlueprintComponent[] { Blank<CustomLogic>() };
        check(!Aura.IsSimpleBuff(bp), "unknown area logic keeps native cadence");
        bp.ComponentsArray = new BlueprintComponent[] { Blank<CustomBuff>() };
        check(!Aura.IsSimpleBuff(bp), "modded buff subclasses keep native exits");
        bp.ComponentsArray = new BlueprintComponent[] { buff };
        check(Aura.IsSimpleBuff(bp), "removing scripted components restores eligibility");

        var first = new Aura.State();
        var second = new Aura.State();
        first.Scan(0, true);
        second.Scan(0, true);
        Aura.BeforeTeleport();
        check(first.Scan(2, true) && second.Scan(2, true) && !first.Scan(2, true),
            "teleport forces the next native scan on every aura");
        Aura.BeforeTeleport();
        check(first.Scan(2, true), "another teleport within the frame forces a new scan");
        check(!Aura.RoundDue(1f, .5f) && Aura.RoundDue(.5f, .5f) && Aura.RoundDue(6f, 6f) && Aura.RoundDue(0f, 0f),
            "round boundary matches real-time, turn and first-tick countdowns");
        check(!first.Scan(3, true) && first.PrepareRound(3) && first.Scan(3, true)
            && !first.PrepareRound(3), "refresh before a round even inside the throttle interval, without rescanning a fresh list");

        CheckReentry(check);
        CheckShapes(check);
        CheckRewrite(check);
        CheckInstallConflict(check);
    }

    private static void CheckReentry(Action<bool, string> check)
    {
        var state = new Aura.State();
        var u1 = Blank<Unit>();
        var u2 = Blank<Unit>();
        var u3 = Blank<Unit>();
        var native = new List<Unit> { u1 };
        List<Unit> Select(params Unit[] occupants) =>
            Aura.SelectCandidates(state, native, occupants, true, (keep, unit) => keep);

        // Exercise the game's pool in this standalone harness, including recycling.
        var previous = Owlcat.Runtime.Core.Utils.UnityThreadHolder.UnityThread;
        Owlcat.Runtime.Core.Utils.UnityThreadHolder.UnityThread = System.Threading.Thread.CurrentThread;
        try
        {
            check(ReferenceEquals(Select(u1), native), "a native hit needs no extra list");
            var list = Select(u1, u2, u2);
            check(!ReferenceEquals(list, native), "extra occupants use a separate result");
            using (var outer = list.GetEnumerator())
            {
                check(outer.MoveNext() && ReferenceEquals(outer.Current, u1), "native candidates come first");
                var inner = Select(u1, u3, u3);
                check(!ReferenceEquals(inner, list) && inner.SequenceEqual(new[] { u1, u3 }),
                    "nested scans get distinct lists from the pool");
                check(ReferenceEquals(Select(u1), native), "nested native-only scan leaves the outer list alone");
                check(outer.MoveNext() && ReferenceEquals(outer.Current, u2) && !outer.MoveNext(),
                    "the original enumerator finishes without invalidation or missing occupants");
            }
            var nested = Aura.SelectCandidates(state, native, new[] { u2, u2 }, true, (keep, unit) =>
            {
                check(Select(u3).SequenceEqual(new[] { u1, u3 }), "nested merge uses independent scratch space");
                return keep;
            });
            check(nested.SequenceEqual(new[] { u1, u2 }) && native.SequenceEqual(new[] { u1 }),
                "reentry during filtering preserves deduplication and the native list");
            var scratch = state.Seen;
            try
            {
                Aura.SelectCandidates(state, native, new[] { u2 }, true, (keep, unit) => throw new InvalidOperationException());
            }
            catch (InvalidOperationException) { }
            check(ReferenceEquals(state.Seen, scratch) && scratch.Count == 0, "exceptions release the scratch set");
            Owlcat.Runtime.Core.Utils.TempList.Release();
            var recycled = Select(u2);
            check(ReferenceEquals(recycled, list) && recycled.SequenceEqual(new[] { u1, u2 }),
                "the engine can reuse the cleared first list after release");
        }
        finally
        {
            Owlcat.Runtime.Core.Utils.TempList.Release();
            Owlcat.Runtime.Core.Utils.UnityThreadHolder.UnityThread = previous;
        }
    }

    private static void CheckShapes(Action<bool, string> check)
    {
        var cachedPtr = typeof(UnityEngine.Object).GetField("m_CachedPtr", BindingFlags.Instance | BindingFlags.NonPublic);
        var shape = AccessTools.PropertySetter(typeof(AreaEffectView), "Shape");
        var view = Blank<AreaEffectView>();
        cachedPtr.SetValue(view, new IntPtr(1));
        check(!Aura.HasSupportedShape(null) && !Aura.HasSupportedShape(view), "missing views and AllArea keep native scans");
        foreach (var zone in new UnityEngine.Object[] { Blank<ScriptZoneCylinder>(), Blank<ScriptZoneBox>() })
        {
            shape.Invoke(view, new object[] { zone });
            check(!Aura.HasSupportedShape(view), "destroyed " + zone.GetType().Name + " keeps native scans");
            cachedPtr.SetValue(zone, new IntPtr(1));
            check(Aura.HasSupportedShape(view) == (zone is ScriptZoneCylinder), "only a live cylinder has a radial exit margin");
        }
        cachedPtr.SetValue(view, IntPtr.Zero);
        check(!Aura.HasSupportedShape(view), "destroyed view rejects a surviving shape");
    }

    private static List<Unit> Search(IScriptZoneShape shape) => EntityBoundsHelper.FindUnitsInShape(shape);

    private static IEnumerable<CodeInstruction> WrapSearch(IEnumerable<CodeInstruction> instructions)
    {
        var search = AccessTools.Method(typeof(EntityBoundsHelper), "FindUnitsInShape", new[] { typeof(IScriptZoneShape) });
        var wrapper = AccessTools.Method(typeof(AuraChecks), nameof(Search));
        foreach (var instruction in instructions)
        {
            if (instruction.Calls(search)) instruction.operand = wrapper;
            yield return instruction;
        }
    }

    private static void CheckInstallConflict(Action<bool, string> check)
    {
        const string owner = "PerformanceImprove.FriendlyAuraScans";
        var foreign = new Harmony("AuraChecks.Foreign");
        var update = AccessTools.DeclaredMethod(typeof(Area), "UpdateUnits");
        var group = new PerformanceImprove.FeatureGroup(null, null);
        var scans = group.FriendlyAuraScans;
        try
        {
            foreign.Patch(update, transpiler: new HarmonyMethod(typeof(AuraChecks), nameof(WrapSearch)) { priority = Priority.First });
            check(!scans.Set(true), "a pre-existing search wrapper rejects installation");
            check(Aura.Conflict != null && Aura.Conflict.Contains("FindUnitsInShape"),
                "installation rollback preserves the conflicting call");
            check(PerformanceImprove.Main.LastLog == Aura.Conflict, "the UMM log receives the installation conflict");
            check(group.FriendlyAuraError == Aura.Conflict && scans.Set(false) && group.FriendlyAuraError == null,
                "clearing a rejected selection hides the stale warning");
            var info = Harmony.GetPatchInfo(update);
            check(info.Owners.Contains(foreign.Id) && !info.Owners.Contains(owner) && !Harmony.HasAnyPatches(owner),
                "rollback removes all aura hooks and leaves the foreign wrapper installed");
        }
        finally
        {
            foreign.UnpatchAll(foreign.Id);
            Aura.Unload();
        }
        check(Aura.Conflict == null, "explicit unload clears the conflict");
        try
        {
            check(scans.Set(true) && group.FriendlyAuraError == null, "installation can be retried after the wrapper is removed");
            var info = Harmony.GetPatchInfo(update);
            check(info.Prefixes.Count(p => p.owner == owner) == 1 &&
                info.Transpilers.Count(p => p.owner == owner) == 1 &&
                !info.Finalizers.Any(p => p.owner == owner),
                "UpdateUnits needs only the scheduling prefix and candidate rewrite");
            Aura.Disable(new InvalidOperationException("runtime error"));
            check(group.FriendlyAuraError?.Contains("runtime error") == true && scans.Set(false) &&
                group.FriendlyAuraError == null, "runtime failure is visible until scans are disabled");
        }
        finally { scans.Unload(); }
        check(!Harmony.HasAnyPatches(owner), "normal unload removes the scan and refresh hooks");
    }

    private static void CheckRewrite(Action<bool, string> check)
    {
        var native = PatchProcessor.GetOriginalInstructions(AccessTools.DeclaredMethod(typeof(Area), "UpdateUnits")).ToList();
        var call = AccessTools.Method(typeof(EntityBoundsHelper), "FindUnitsInShape", new[] { typeof(IScriptZoneShape) });
        var replacement = AccessTools.Method(typeof(AuraChecks), nameof(Search));
        var hook = AccessTools.Method(typeof(Aura), "Candidates");
        try
        {
            check(Aura.ExpandSearch(native).Count(i => i.Calls(hook)) == 1, "UpdateUnits matches retail IL once");
            // A later-loaded transpiler with higher priority wraps the call before our next rewrite.
            var changed = WrapSearch(native.Select(i => new CodeInstruction(i))).ToList();
            var result = Aura.ExpandSearch(changed).ToList();
            check(result.SequenceEqual(changed) && result.Count(i => i.Calls(replacement)) == 1 &&
                Aura.Conflict != null && Aura.ExpandSearch(native).SequenceEqual(native), "UpdateUnits preserves earlier wrapper and disables rewrites");
            Aura.Unload();
            var duplicate = native.Concat(new[] { new CodeInstruction(OpCodes.Call, call) }).ToList();
            check(Aura.ExpandSearch(duplicate).SequenceEqual(duplicate) && Aura.Conflict != null &&
                PerformanceImprove.Main.LastLog == Aura.Conflict, "UpdateUnits logs ambiguous IL without a partial insertion");
        }
        finally { Aura.Unload(); }
    }
}
