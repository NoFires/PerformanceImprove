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
using Kingmaker.UnitLogic.Abilities.Components.AreaEffects;
using Kingmaker.View.MapObjects;
using Kingmaker.View.MapObjects.SriptZones;
using Aura = PerformanceImprove.FriendlyAuraScansPatch;
using Area = Kingmaker.EntitySystem.Entities.AreaEffectEntityData;
using Unit = Kingmaker.EntitySystem.Entities.UnitEntityData;

internal static class AuraChecks
{
    private sealed class CustomLogic : AbilityAreaEffectRunAction { }
    private static T Blank<T>() => (T)FormatterServices.GetUninitializedObject(typeof(T));

    internal static void Run(Action<bool, string> check)
    {
        var action = Blank<AbilityAreaEffectRunAction>();
        action.UnitMove = new ActionList();
        BlueprintComponent[] components = { Blank<AbilityAreaEffectBuff>(), action };
        var ordinary = new Aura.State();
        check(ordinary.Scan(0, true, components) && !ordinary.Scan(1, true, components),
            "empty movement actions retain scan throttling");

        action.UnitMove.Actions = new GameAction[] { Blank<Kingmaker.Designers.EventConditionActionSystem.Actions.Conditional>() };
        foreach (bool combat in new[] { true, false })
        {
            var moving = new Aura.State();
            int feet = 0, triggers = 0;
            // Already inside on frame 0. Walk a foot on each of frames 1..5, then stand still.
            for (int frame = 0; frame <= 20; frame++)
            {
                if (!moving.Scan(frame, combat, components)) continue;
                if (frame >= 1 && frame <= 5) feet++;
                if (feet == 5) { triggers++; feet = 0; }
            }
            check(triggers == 1 && feet == 0, "movement threshold reached once, combat=" + combat);
        }
        check(ordinary.Scan(2, true, components), "adding movement actions at runtime bypasses throttling");
        action.UnitMove.Actions = Array.Empty<GameAction>();
        check(!ordinary.Scan(3, true, components), "removing movement actions restores throttling");
        check(ordinary.Scan(4, true, new BlueprintComponent[] { Blank<CustomLogic>() }), "unknown area logic keeps native cadence");

        var first = new Aura.State();
        var second = new Aura.State();
        first.Scan(0, true, components);
        second.Scan(0, true, components);
        Aura.BeforeTeleport();
        check(first.Scan(2, true, components) && second.Scan(2, true, components) && !first.Scan(2, true, components),
            "teleport forces the next native scan on every aura");
        Aura.BeforeTeleport();
        check(first.Scan(2, true, components), "another teleport within the frame forces a new scan");
        check(!Aura.RoundDue(1f, .5f) && Aura.RoundDue(.5f, .5f) && Aura.RoundDue(6f, 6f) && Aura.RoundDue(0f, 0f),
            "round boundary matches real-time, turn and first-tick countdowns");
        check(!first.Scan(3, true, components) && first.PrepareRound(3) && first.Scan(3, true, components)
            && !first.PrepareRound(3), "refresh before a round even inside the throttle interval, without rescanning a fresh list");

        CheckRewrite(check, "UpdateUnits", AccessTools.Method(typeof(EntityBoundsHelper), "FindUnitsInShape",
            new[] { typeof(IScriptZoneShape) }), nameof(Search), Aura.ExpandSearch, "Candidates");
        CheckRewrite(check, "ShouldUnitBeInside", AccessTools.Method(typeof(AreaEffectView), "Contains",
            new[] { typeof(Unit) }), nameof(Contains), Aura.ExtendShape, "Extended");
    }

    private static List<Unit> Search(IScriptZoneShape shape) => EntityBoundsHelper.FindUnitsInShape(shape);
    private static bool Contains(AreaEffectView view, Unit unit) => view.Contains(unit);

    private static void CheckRewrite(Action<bool, string> check, string method, MethodInfo call, string wrapper,
        Func<IEnumerable<CodeInstruction>, IEnumerable<CodeInstruction>> rewrite, string helper)
    {
        var native = PatchProcessor.GetOriginalInstructions(AccessTools.DeclaredMethod(typeof(Area), method)).ToList();
        var replacement = AccessTools.Method(typeof(AuraChecks), wrapper);
        var hook = AccessTools.Method(typeof(Aura), helper);
        try
        {
            check(rewrite(native).Count(i => i.Calls(hook)) == 1, method + " matches retail IL once");
            // A later-loaded transpiler with higher priority wraps the call before our next rewrite.
            var changed = native.Select(i => new CodeInstruction(i)).ToList();
            var anchor = changed.Single(i => i.Calls(call));
            anchor.opcode = OpCodes.Call;
            anchor.operand = replacement;
            var result = rewrite(changed).ToList();
            check(result.SequenceEqual(changed) && result.Count(i => i.Calls(replacement)) == 1 &&
                Aura.Conflict != null && rewrite(native).SequenceEqual(native), method + " preserves earlier wrapper and disables rewrites");
            Aura.Unload();
            var duplicate = native.Concat(new[] { new CodeInstruction(OpCodes.Call, call) }).ToList();
            check(rewrite(duplicate).SequenceEqual(duplicate) && Aura.Conflict != null,
                method + " rejects ambiguous IL without a partial insertion");
        }
        finally { Aura.Unload(); }
    }
}
