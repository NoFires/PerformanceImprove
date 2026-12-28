using System;
using System.Collections.Generic;
using System.Reflection;
using System.Linq.Expressions;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Kingmaker;
using Kingmaker.Armies.TacticalCombat;
using Kingmaker.Blueprints;
using Kingmaker.Controllers;
using Kingmaker.Controllers.Optimization;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.UnitLogic.Abilities.Blueprints;
using Kingmaker.UnitLogic.Abilities.Components.AreaEffects;
using Kingmaker.UnitLogic.Abilities.Components.Base;
using Kingmaker.Utility;
using Kingmaker.View.MapObjects;
using Kingmaker.View.MapObjects.SriptZones;
using UnityEngine;
using Area = Kingmaker.EntitySystem.Entities.AreaEffectEntityData;
using Unit = Kingmaker.EntitySystem.Entities.UnitEntityData;
using UnityModManagerNet;

namespace PerformanceImprove
{
    internal static class AuraSchedule
    {
        internal static bool Due(int last, int now, bool wasInCombat, bool combat) =>
            last < 0 || now < last || wasInCombat != combat || now - last >= (combat ? 6 : 20);

        internal static bool Eligible(bool alliesOnly, bool playerCaster, bool tactical) =>
            alliesOnly && playerCaster && !tactical;
    }

    internal static class FriendlyAuraScansPatch
    {
        private static AccessTools.FieldRef<Area, bool> attached;
        private static AccessTools.FieldRef<Area, TargetWrapper> target;
        private static Func<BlueprintAbilityAreaEffect, bool> ally;
        internal sealed class State
        {
            private int last = -1;
            private bool combat;
            private int teleport;

            internal bool Scan(int now, bool inCombat, BlueprintComponent[] components)
            {
                if (teleport == teleportRevision && !AuraSchedule.Due(last, now, combat, inCombat)
                    && !NeedsMovement(components)) return false;
                last = now;
                combat = inCombat;
                teleport = teleportRevision;
                return true;
            }

            internal bool PrepareRound(int now)
            {
                if (last == now && teleport == teleportRevision) return false;
                last = -1;
                return true;
            }
            internal readonly List<Unit> Candidates = new List<Unit>();
            internal readonly HashSet<Unit> Seen = new HashSet<Unit>();
        }
        private static ConditionalWeakTable<Area, State> states = new ConditionalWeakTable<Area, State>();
        private const string Owner = "PerformanceImprove.FriendlyAuraScans";
        private static Harmony harmony;
        private static int teleportRevision;
        private static volatile bool failed;
        internal static string Conflict { get; private set; }
        private static MethodInfo Method(Type type, string name, params Type[] args) =>
            AccessTools.DeclaredMethod(type, name, args) ?? throw new MissingMethodException(type.FullName, name);
        private static HarmonyMethod Hook(string name) => new HarmonyMethod(typeof(FriendlyAuraScansPatch), name);

        internal static bool Toggle(bool value) => value ? Install() : Unload();

        internal static bool Install()
        {
            if (UnityModManager.FindMod("WrathTweaks")?.Enabled == true)
                throw new InvalidOperationException("Overlapping patches in WrathTweaks.");
            failed = false;
            Conflict = null;
            harmony = new Harmony(Owner);
            try
            {
                attached = AccessTools.FieldRefAccess<Area, bool>("m_OnUnit");
                target = AccessTools.FieldRefAccess<Area, TargetWrapper>("m_Target");
                var bp = Expression.Parameter(typeof(BlueprintAbilityAreaEffect));
                var field = Expression.Field(bp, "m_TargetType");
                var allies = Expression.Constant(Enum.Parse(field.Type, "Ally"));
                ally = Expression.Lambda<Func<BlueprintAbilityAreaEffect, bool>>(
                    Expression.Equal(field, allies), bp).Compile();

                harmony.Patch(Method(typeof(AreaEffectsController), "HandlePartyTeleport", typeof(Kingmaker.View.AreaEnterPoint)),
                    prefix: Hook(nameof(BeforeTeleport)));
                harmony.Patch(Method(typeof(Area), "HandleTimeChanged", typeof(float)), prefix: Hook(nameof(BeforeRound)));
                harmony.Patch(Method(typeof(Area), "UpdateUnits"), prefix: Hook(nameof(Due)),
                    transpiler: Hook(nameof(ExpandSearch)));
                harmony.Patch(Method(typeof(Area), "ShouldUnitBeInside", typeof(Unit)),
                    transpiler: Hook(nameof(ExtendShape)));
                if (!failed) return true;
                // A foreign wrapper was already present. Reject this feature only.
                Unload();
                return false;
            }
            catch
            {
                Unload();
                throw;
            }
        }

        internal static bool Unload()
        {
            harmony?.UnpatchAll(Owner);
            harmony = null;
            failed = false;
            Conflict = null;
            states = new ConditionalWeakTable<Area, State>();
            return true;
        }

        private static void Disable(Exception error)
        {
            if (failed) return;
            failed = true;
            Debug.LogException(error);
        }

        private static bool Living(Unit unit) => unit != null && unit.IsInGame && !unit.DestroyMark && unit.Descriptor?.State != null && !unit.Descriptor.State.IsDead;
        private static bool Managed(Area area)
        {
            if (failed || area == null || !attached(area) || area.IsEnded || area.Blueprint == null) return false;
            var caster = area.Context?.MaybeCaster;
            return AuraSchedule.Eligible(ally(area.Blueprint), caster?.IsPlayerFaction == true, TacticalCombatHelper.IsActive)
                && Living(caster) && Living(target(area)?.Unit) && !(area.View == null);
        }
        // UpdateUnit counts only this tick's movement. Unknown logic may override OnUnitMove too.
        private static bool NeedsMovement(BlueprintComponent[] components)
        {
            foreach (var component in components)
            {
                if (!(component is AbilityAreaEffectLogic logic)) continue;
                if (logic.GetType() == typeof(AbilityAreaEffectBuff)) continue;
                if (logic.GetType() != typeof(AbilityAreaEffectRunAction) ||
                    ((AbilityAreaEffectRunAction)logic).UnitMove?.HasActions == true) return true;
            }
            return false;
        }

        // The controller ticks each area itself. Invalidate even for two teleports in one frame.
        internal static void BeforeTeleport() { unchecked { teleportRevision++; } }

        internal static bool RoundDue(float remaining, float elapsed) => remaining - elapsed <= 0f;

        // Real-time Tick and turn-based TickRound both enter here before HandleRound.
        private static void BeforeRound(Area __instance, float deltaTime, float ___m_TimeToNextRound)
        {
            try
            {
                if (!RoundDue(___m_TimeToNextRound, deltaTime) || !Managed(__instance)) return;
                if (!states.GetOrCreateValue(__instance).PrepareRound(Time.frameCount)) return;
            }
            catch (Exception e) { Disable(e); return; }
            __instance.UpdateViewAndUnits();
        }

        private static bool Due(Area __instance)
        {
            try
            {
                if (!Managed(__instance)) return true;
                var s = states.GetOrCreateValue(__instance);
                bool combat = Game.Instance.Player.IsInCombat;
                return s.Scan(Time.frameCount, combat, __instance.Blueprint.ComponentsArray);
            }
            catch (Exception e) { Disable(e); }
            return true;
        }

        // Keep the native candidate list untouched. Only copy it when a previous
        // occupant near the edge is missing from the spatial search.
        private static List<Unit> Candidates(List<Unit> native, Area area)
        {
            try
            {
                if (native == null || !Managed(area)) return native;
                var state = states.GetOrCreateValue(area);
                var list = state.Candidates;
                var seen = state.Seen;
                list.Clear();
                seen.Clear();
                foreach (var candidate in native) seen.Add(candidate);
                foreach (var unit in area.InGameUnitsInside)
                {
                    if (!seen.Add(unit) || !Living(unit) || !Within(area, unit)) continue;
                    if (list.Count == 0) list.AddRange(native);
                    list.Add(unit);
                }
                return list.Count == 0 ? native : list;
            }
            catch (Exception e) { Disable(e); return native; }
        }

        // Use the game's entry radius. Only an existing occupant gets a 5 ft exit margin.
        private static bool Within(Area area, Unit unit) =>
            area.View.Shape.Contains(unit.Position, unit.Corpulence + 5f * 0.3048f);

        private static bool Extended(bool original, Area area, Unit unit)
        {
            if (original) return true;
            try
            {
                if (!Managed(area) || !Living(unit)) return false;
                foreach (var current in area.InGameUnitsInside)
                    if (current == unit) return Within(area, unit);
            }
            catch (Exception e) { Disable(e); }
            return false;
        }

        internal static IEnumerable<CodeInstruction> ExpandSearch(IEnumerable<CodeInstruction> instructions) =>
            InsertAfter(instructions, Method(typeof(EntityBoundsHelper), "FindUnitsInShape", typeof(IScriptZoneShape)),
                nameof(Candidates), false);

        internal static IEnumerable<CodeInstruction> ExtendShape(IEnumerable<CodeInstruction> instructions) =>
            InsertAfter(instructions, Method(typeof(AreaEffectView), "Contains", typeof(Unit)), nameof(Extended), true);

        // Later Harmony owners can rebuild either method outside Install(). If either anchor is
        // missing or ambiguous, keep the incoming IL and make both hooks and the prefix inert.
        private static IEnumerable<CodeInstruction> InsertAfter(IEnumerable<CodeInstruction> instructions,
            MethodInfo targetCall, string helper, bool includeUnit)
        {
            if (failed) return instructions;
            var code = new List<CodeInstruction>(instructions);
            int at = -1, hits = 0;
            for (int i = 0; i < code.Count; i++)
                if (code[i].Calls(targetCall)) { at = i; hits++; }
            if (hits != 1)
            {
                failed = true;
                Conflict = $"FriendlyAuraScans disabled: {targetCall.DeclaringType.Name}.{targetCall.Name} matched {hits} times.";
                return code;
            }
            code.Insert(++at, new CodeInstruction(OpCodes.Ldarg_0));
            if (includeUnit) code.Insert(++at, new CodeInstruction(OpCodes.Ldarg_1));
            code.Insert(++at, CodeInstruction.Call(typeof(FriendlyAuraScansPatch), helper));
            return code;
        }
    }
}
