using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using Kingmaker;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.UI.DragNDrop;
using Kingmaker.UI.Overtip;
using Kingmaker.UI.Selection;
using Kingmaker.View;
using UnityEngine;
using UnityModManagerNet;

namespace PerformanceImprove.LoadCleanup
{
    /// <summary>
    /// Eliminates redundant SelectionManagerPC single-select EventBus storms when clicking an
    /// already-selected unit portrait to center the camera, prevents hidden NPC overtips from
    /// running layout tweens, and kills overlapping child DOTweens before creating new ones.
    /// </summary>
    internal static class SelectionOvertipFix
    {
        internal const string Owner = "PerformanceImprove.LoadCleanup.SelectionOvertipFix";

        private static Harmony harmony;
        private static UnityModManager.ModEntry entry;
        private static bool installed;

        private static FieldInfo combatPanelField;
        private static FieldInfo combatHpField;
        private static FieldInfo combatCdField;
        private static FieldInfo combatTextField;
        private static FieldInfo barkPanelField;
        private static Func<object, bool, int> killTween;

        internal static bool Enabled = false;
        internal static bool RuntimeOn = true;
        internal static long SkippedRedundantSelects;
        internal static long SkippedInactiveOvertips;
        internal static long KilledTweenBatches;
        internal static long Faults;
        internal static Exception LastError;
        internal static bool HasPatch => installed && harmony != null;

        internal static bool ShouldSkipRedundantSingleSelect(
            bool enabled,
            bool runtimeOn,
            bool single,
            bool hasUnit,
            bool hasEntity,
            bool isDirectlyControllable,
            int selectedCount,
            bool sameSingleUnit) =>
            enabled && runtimeOn && single && hasUnit && hasEntity &&
            isDirectlyControllable && selectedCount == 1 && sameSingleUnit;

        internal static bool ShouldSkipInactiveOvertipTween(
            bool enabled,
            bool runtimeOn,
            bool activeInHierarchy,
            bool isPlayerFaction) =>
            enabled && runtimeOn && !activeInHierarchy && !isPlayerFaction;

        internal static bool Initialize(UnityModManager.ModEntry modEntry, bool configuredEnabled)
        {
            entry = modEntry;
            Enabled = configuredEnabled;
            LastError = null;
            if (installed) return true;

            try
            {
                MethodInfo selectUnit = AccessTools.DeclaredMethod(
                    typeof(SelectionManagerPC),
                    "SelectUnit",
                    new[] { typeof(UnitEntityView), typeof(bool), typeof(bool), typeof(bool) })
                    ?? throw new MissingMethodException(typeof(SelectionManagerPC).FullName, "SelectUnit");

                MethodInfo tweenComponents = AccessTools.DeclaredMethod(
                    typeof(OvertipController),
                    "TweenComponentsToPlace",
                    Type.EmptyTypes)
                    ?? throw new MissingMethodException(typeof(OvertipController).FullName, "TweenComponentsToPlace");

                combatPanelField = AccessTools.Field(typeof(OvertipController), "m_CombatPanel")
                    ?? throw new MissingFieldException(typeof(OvertipController).FullName, "m_CombatPanel");
                combatHpField = AccessTools.Field(typeof(OvertipController), "m_CombatPanelHitPoints")
                    ?? throw new MissingFieldException(typeof(OvertipController).FullName, "m_CombatPanelHitPoints");
                combatCdField = AccessTools.Field(typeof(OvertipController), "m_CombatPanelCooldown")
                    ?? throw new MissingFieldException(typeof(OvertipController).FullName, "m_CombatPanelCooldown");
                combatTextField = AccessTools.Field(typeof(OvertipController), "CombatText")
                    ?? throw new MissingFieldException(typeof(OvertipController).FullName, "CombatText");
                barkPanelField = AccessTools.Field(typeof(OvertipControllerBase), "BarkPanel")
                    ?? throw new MissingFieldException(typeof(OvertipControllerBase).FullName, "BarkPanel");

                TryResolveDotweenKill();

                harmony = new Harmony(Owner);
                harmony.Patch(
                    selectUnit,
                    prefix: new HarmonyMethod(typeof(SelectionOvertipFix), nameof(SelectUnitPrefix)) { priority = Priority.First });
                harmony.Patch(
                    tweenComponents,
                    prefix: new HarmonyMethod(typeof(SelectionOvertipFix), nameof(TweenComponentsPrefix)) { priority = Priority.First });

                installed = true;
                entry?.Logger?.Log("Selection/Overtip responsiveness fix installed (enabled=" + Enabled + ").");
                return true;
            }
            catch (Exception ex)
            {
                LastError = ex;
                entry?.Logger?.LogException(ex);
                Unload();
                return false;
            }
        }

        private static void TryResolveDotweenKill()
        {
            killTween = null;
            try
            {
                Type dotweenType = AccessTools.TypeByName("DG.Tweening.DOTween");
                MethodInfo killMethod = dotweenType == null
                    ? null
                    : AccessTools.Method(dotweenType, "Kill", new[] { typeof(object), typeof(bool) });
                if (killMethod != null && killMethod.IsStatic && killMethod.ReturnType == typeof(int))
                    killTween = (Func<object, bool, int>)Delegate.CreateDelegate(typeof(Func<object, bool, int>), killMethod);
            }
            catch
            {
                killTween = null;
            }
        }

        internal static bool Configure(bool value)
        {
            Enabled = value;
            return true;
        }

        internal static bool Toggle(bool runtimeOn)
        {
            RuntimeOn = runtimeOn;
            return true;
        }

        internal static void Unload()
        {
            installed = false;
            try { harmony?.UnpatchAll(Owner); } catch { }
            harmony = null;
            combatPanelField = null;
            combatHpField = null;
            combatCdField = null;
            combatTextField = null;
            barkPanelField = null;
            killTween = null;
        }

        private static bool SelectUnitPrefix(SelectionManagerPC __instance, UnitEntityView unit, bool single)
        {
            if (!Enabled || !RuntimeOn || __instance == null || unit == null) return true;
            try
            {
                UnitEntityData entity = unit.EntityData;
                List<UnitEntityData> selected = Game.Instance?.SelectionCharacter?.SelectedUnits;
                int count = selected?.Count ?? 0;
                bool sameSingle = count == 1 && entity != null && ReferenceEquals(selected[0], entity);
                if (!ShouldSkipRedundantSingleSelect(
                        Enabled,
                        RuntimeOn,
                        single,
                        true,
                        entity != null,
                        entity != null && entity.IsDirectlyControllable,
                        count,
                        sameSingle))
                    return true;

                Game.Instance?.ClickEventsController?.ClearPointerMode();
                DragNDropManager.Instance?.CancelDrag();
                Interlocked.Increment(ref SkippedRedundantSelects);
                return false;
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref Faults);
                LastError = ex;
                return true;
            }
        }

        private static bool TweenComponentsPrefix(OvertipController __instance)
        {
            if (!Enabled || !RuntimeOn || __instance == null) return true;
            try
            {
                bool active = __instance.gameObject != null && __instance.gameObject.activeInHierarchy;
                bool isParty = __instance.Unit != null && __instance.Unit.IsPlayerFaction;
                if (ShouldSkipInactiveOvertipTween(Enabled, RuntimeOn, active, isParty))
                {
                    Interlocked.Increment(ref SkippedInactiveOvertips);
                    return false;
                }

                if (killTween != null)
                {
                    KillTargetTransform(combatPanelField?.GetValue(__instance) as Component);
                    KillTargetTransform(combatHpField?.GetValue(__instance) as Component);
                    KillTargetTransform(combatCdField?.GetValue(__instance) as Component);
                    KillTargetTransform(barkPanelField?.GetValue(__instance) as Component);
                    KillTargetTransform(combatTextField?.GetValue(__instance) as Component);
                    Interlocked.Increment(ref KilledTweenBatches);
                }
                return true;
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref Faults);
                LastError = ex;
                return true;
            }
        }

        private static void KillTargetTransform(Component component)
        {
            if (component == null) return;
            Transform tr = component.transform;
            if (tr != null) killTween(tr, false);
        }
    }
}
