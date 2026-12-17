using System;
using System.Collections.Generic;
using System.Reflection;
using System.Linq.Expressions;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Kingmaker;
using Kingmaker.Armies.TacticalCombat;
using Kingmaker.Controllers.Optimization;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.UnitLogic.Abilities.Blueprints;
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
        private sealed class State
        {
            internal int Last = -1;
            internal bool Combat;
            internal readonly List<Unit> Candidates = new List<Unit>();
            internal readonly HashSet<Unit> Seen = new HashSet<Unit>();
        }
        private static ConditionalWeakTable<Area, State> states = new ConditionalWeakTable<Area, State>();
        private const string Owner = "PerformanceImprove.FriendlyAuraScans";
        private static Harmony harmony;
        private static bool failed;
        private static MethodInfo Method(Type type, string name, params Type[] args) =>
            AccessTools.DeclaredMethod(type, name, args) ?? throw new MissingMethodException(type.FullName, name);
        private static HarmonyMethod Hook(string name) => new HarmonyMethod(typeof(FriendlyAuraScansPatch), name);

        internal static bool Toggle(bool value) => value ? Install() : Unload();

        internal static bool Install()
        {
            if (UnityModManager.FindMod("WrathTweaks")?.Enabled == true)
                throw new InvalidOperationException("Overlapping patches in WrathTweaks.");
            failed = false;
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

                // Only gate membership scans. The tick pool is shared with hostile effects.
                harmony.Patch(Method(typeof(Area), "UpdateUnits"), prefix: Hook(nameof(Due)),
                    transpiler: Hook(nameof(ExpandSearch)));
                harmony.Patch(Method(typeof(Area), "ShouldUnitBeInside", typeof(Unit)),
                    transpiler: Hook(nameof(ExtendShape)));
                return true;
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
        private static bool Due(Area __instance)
        {
            try
            {
                if (!Managed(__instance)) return true;
                var s = states.GetOrCreateValue(__instance);
                bool combat = Game.Instance.Player.IsInCombat;
                int now = Time.frameCount;
                if (!AuraSchedule.Due(s.Last, now, s.Combat, combat)) return false;
                s.Last = now; s.Combat = combat;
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

        private static IEnumerable<CodeInstruction> ExpandSearch(IEnumerable<CodeInstruction> instructions)
        {
            int hits = 0;
            foreach (var i in instructions)
            {
                yield return i;
                if (i.operand is MethodInfo m && m.DeclaringType == typeof(EntityBoundsHelper) && m.Name == "FindUnitsInShape" && m.ReturnType == typeof(List<Unit>))
                {
                    hits++; yield return new CodeInstruction(OpCodes.Ldarg_0);
                    yield return CodeInstruction.Call(typeof(FriendlyAuraScansPatch), nameof(Candidates));
                }
            }
            if (hits != 1) throw new InvalidOperationException("FindUnitsInShape");
        }
        private static IEnumerable<CodeInstruction> ExtendShape(IEnumerable<CodeInstruction> instructions)
        {
            var contains = Method(typeof(AreaEffectView), "Contains", typeof(Unit)); int hits = 0;
            foreach (var i in instructions)
            {
                yield return i;
                if (i.Calls(contains))
                {
                    hits++; yield return new CodeInstruction(OpCodes.Ldarg_0); yield return new CodeInstruction(OpCodes.Ldarg_1);
                    yield return CodeInstruction.Call(typeof(FriendlyAuraScansPatch), nameof(Extended));
                }
            }
            if (hits != 1) throw new InvalidOperationException("AreaEffectView.Contains");
        }
    }
}
