using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using HarmonyLib;
using Kingmaker;
using Kingmaker.Blueprints;
using Kingmaker.Controllers.Combat;
using Kingmaker.EntitySystem;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.UnitLogic;
using Kingmaker.UnitLogic.Commands;
using Kingmaker.UnitLogic.Commands.Base;
using Kingmaker.Utility;
using Lazy = PerformanceImprove.LoadCleanup.LazyPlaceholderLevelUp;
using Views = WrathDeferredNpcViews.Main;

internal static class CombatChecks
{
    private static readonly List<UnitEntityData> calls = new List<UnitEntityData>();
    private static readonly List<UnitEntityData> models = new List<UnitEntityData>();
    private static bool RecordModel(UnitEntityData unit) { if (unit != null) models.Add(unit); return false; }
    private static void Record(UnitEntityData unit) => calls.Add(unit);
    private static bool SkipGame() => false;
    private static int combatScans;
    private static bool RecordScan() { combatScans++; return false; }
    private static bool EnterCombat(Player __instance)
    {
        AccessTools.Property(typeof(Player), nameof(Player.IsInCombat)).SetValue(__instance, true);
        return false;
    }

    internal static void Run(Action<bool, string> check)
    {
        var harness = new Harmony("checks.combat");
        var count = AccessTools.Field(typeof(Lazy), "activeDeferredCount");
        var work = AccessTools.Field(typeof(Views), "work");
        var savedWork = work.GetValue(null);
        var queue = new WrathDeferredNpcViews.WeakWorkSet<UnitEntityData>(2);
        object saved = count.GetValue(null);
        try
        {
            harness.Patch(AccessTools.Method(typeof(Lazy), "Materialize"),
                prefix: new HarmonyMethod(typeof(CombatChecks), nameof(Record)));
            work.SetValue(null, queue);
            harness.Patch(AccessTools.Method(typeof(Views), "Require"),
                prefix: new HarmonyMethod(typeof(CombatChecks), nameof(RecordModel)));
            // Exercise the real command dispatch, stopping before game state or animation is needed.
            var skip = new HarmonyMethod(typeof(CombatChecks), nameof(SkipGame)) { after = new[] { Lazy.Owner } };
            harness.Patch(AccessTools.DeclaredMethod(typeof(UnitAttackFactions), "Add"), prefix: skip);
            foreach (Type kind in new[] { typeof(UnitAttack), typeof(UnitUseAbility), typeof(UnitAttackOfOpportunity), typeof(UnitCustomFreeAttackBase) })
            {
                var init = AccessTools.DeclaredMethod(kind, "Init");
                harness.Patch(init, prefix: new HarmonyMethod(typeof(Views), "CombatCommandNeeded") { priority = Priority.First });
                harness.Patch(init, prefix: skip);
            }
            count.SetValue(null, 1);
            T Empty<T>() => (T)FormatterServices.GetUninitializedObject(typeof(T));
            harness.Patch(AccessTools.Method(typeof(Lazy), "MaterializeTracked"),
                prefix: new HarmonyMethod(typeof(CombatChecks), nameof(RecordScan)));
            harness.Patch(AccessTools.DeclaredMethod(typeof(Player), nameof(Player.UpdateIsInCombat)),
                prefix: new HarmonyMethod(typeof(CombatChecks), nameof(EnterCombat)) { after = new[] { Lazy.Owner } });
            var player = Empty<Player>();
            combatScans = 0;
            for (int tick = 0; tick < 1000; tick++) player.UpdateIsInCombat();
            check(combatScans == 1, "one combat transition scans deferred units once in 1000 ticks (scans=" + combatScans + ")");
            AccessTools.Property(typeof(Player), nameof(Player.IsInCombat)).SetValue(player, false);
            player.UpdateIsInCombat();
            check(combatScans == 2, "a subsequent encounter still triggers its own combat scan");
            var actor = Empty<UnitEntityData>();
            var target = Empty<UnitEntityData>();
            actor.Proxy = new EntityService.Proxy("actor") { Entity = actor };
            target.Proxy = new EntityService.Proxy("target") { Entity = target };
            var descriptor = Empty<UnitDescriptor>();
            actor.Descriptor = descriptor;
            target.Descriptor = Empty<UnitDescriptor>();
            AccessTools.Property(typeof(UnitDescriptor), "Unit").SetValue(descriptor, actor);
            AccessTools.Property(typeof(UnitDescriptor), "Unit").SetValue(target.Descriptor, target);
            queue.Add(actor);
            queue.Add(target);
            check(!Views.CaptureDistantCivilian()(actor), "unknown camera and party state force synchronous restoration");
            Views.CombatantNeeded(actor);
            check(models.SequenceEqual(new[] { actor }), "direct combat entry requests only the joining unit's model");
            var factions = new UnitAttackFactions(descriptor);
            factions.Add(new BlueprintFaction());
            check(calls.Count == 1 && ReferenceEquals(calls[0], actor), "adding an enemy faction requests owner leveling before combat");

            var wrap = AccessTools.Constructor(typeof(TargetWrapper), new[] { typeof(UnitEntityData) });
            void Run(UnitCommand command, UnitEntityData recipient)
            {
                calls.Clear();
                models.Clear();
                AccessTools.Property(typeof(UnitCommand), "Target").SetValue(command,
                    recipient == null ? null : wrap.Invoke(new object[] { recipient }));
                command.Init(actor);
            }
            foreach (var command in new UnitCommand[] { Empty<UnitAttack>(), Empty<UnitUseAbility>(),
                         Empty<UnitAttackOfOpportunity>(), Empty<UnitCustomFreeAttack>() })
            {
                Run(command, target);
                check(calls.SequenceEqual(new[] { actor, target }),
                    $"pre-combat guards resolve {command.GetType().Name} executor and target once each (calls={calls.Count}, faults={Lazy.Faults})");
                check(models.SequenceEqual(calls), "model guards match leveling guards for " + command.GetType().Name);
            }
            Run(Empty<UnitUseAbility>(), actor);
            check(calls.Count == 1 && ReferenceEquals(calls[0], actor) && models.SequenceEqual(calls),
                "self-cast requests leveling and model restoration once");
            Run(Empty<UnitUseAbility>(), null);
            check(calls.Count == 1 && ReferenceEquals(calls[0], actor) && models.SequenceEqual(calls),
                "point cast only requests caster leveling and model restoration");
            Run(Empty<UnitMoveTo>(), target);
            check(calls.Count == 0, "ordinary movement preserves crowd deferral");
            count.SetValue(null, 0);
            Run(Empty<UnitAttack>(), target);
            factions.Add(new BlueprintFaction());
            check(calls.Count == 0, "combat and hostility guards skip an empty tracking table");
            check(Harmony.GetPatchInfo(AccessTools.DeclaredMethod(typeof(UnitCombatState), "JoinCombat"))
                .Prefixes.Any(p => p.owner == Lazy.Owner), "direct combat entry still has its fallback");
        }
        finally
        {
            calls.Clear();
            models.Clear();
            work.SetValue(null, savedWork);
            count.SetValue(null, saved);
            harness.UnpatchAll(harness.Id);
        }
    }
}
