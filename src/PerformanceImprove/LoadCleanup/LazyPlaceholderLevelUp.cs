using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Kingmaker;
using Kingmaker.Blueprints;
using Kingmaker.Blueprints.Classes;
using Kingmaker.Controllers.Combat;
using Kingmaker.Controllers.Dialog;
using Kingmaker.DialogSystem.Blueprints;
using Kingmaker.ElementsSystem;
using Kingmaker.EntitySystem;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.EntitySystem.Persistence.JsonUtility;
using Kingmaker.EntitySystem.Persistence.Versioning;
using Kingmaker.Inspect;
using Kingmaker.Localization;
using Kingmaker.RuleSystem;
using Kingmaker.RuleSystem.Rules.Damage;
using Kingmaker.UI.MVVM._VM.Tooltip.Templates;
using Kingmaker.UnitLogic;
using Kingmaker.UnitLogic.Parts;
using Kingmaker.View.MapObjects;
using UnityModManagerNet;

namespace PerformanceImprove.LoadCleanup
{
    /// <summary>
    /// Defers expensive <see cref="AddClassLevels"/> execution when restoring inactive, dead, or
    /// non-hostile hub-crowd units from <see cref="UnitPlaceholderEntityData"/> across all areas.
    /// Materializes full class levels on demand if a deferred unit becomes active in-game, enters
    /// combat, switches factions, resurrects, speaks, is inspected, takes/deals damage, upgrades,
    /// or is serialized as a full <see cref="UnitEntityData"/>.
    /// </summary>
    internal static class LazyPlaceholderLevelUp
    {
        internal const string Owner = "PerformanceImprove.LoadCleanup.LazyPlaceholderLevelUp";

        internal enum DeferReason
        {
            None = 0,
            Hidden = 1,
            FinallyDead = 2,
            HubCrowd = 3
        }

        private sealed class PlaceholderScope
        {
            internal PlaceholderScope Parent;
            internal BlueprintUnit Blueprint;
            internal bool IsInGame;
            internal bool IsFinallyDead;
            internal bool IsOptimizedHide;
            internal bool HasDoll;
            internal bool HasVendorTable;
            internal bool IsNonHostileFaction;
        }

        private sealed class DeferredState
        {
            internal readonly List<EntityFactComponent> Components = new List<EntityFactComponent>();
            internal DeferReason Reason;
            internal int AddedTempHp;
            internal bool Materialized;
        }

        [ThreadStatic]
        private static PlaceholderScope scope;

        [ThreadStatic]
        private static int materializingDepth;

        private static Harmony harmony;
        private static UnityModManager.ModEntry entry;
        private static bool installed;

        private static FieldInfo phBlueprint;
        private static FieldInfo phIsInGame;
        private static FieldInfo phIsFinallyDead;
        private static FieldInfo phIsOptimizedHide;
        private static FieldInfo phVendorTable;
        private static FieldInfo phFaction;
        private static FieldInfo phDollData;

        private static PropertyInfo currentComponentContextProp;
        private static FieldInfo contextRuntimeField;

        private static ConditionalWeakTable<UnitEntityData, DeferredState> table =
            new ConditionalWeakTable<UnitEntityData, DeferredState>();
        private static readonly List<WeakReference<UnitEntityData>> tracked =
            new List<WeakReference<UnitEntityData>>();
        private static readonly object trackingLock = new object();

        internal static bool Enabled = false;
        internal static bool RuntimeOn = true;
        internal static long DeferredUnits;
        internal static long DeferredComponents;
        internal static long DeferredHidden;
        internal static long DeferredDead;
        internal static long DeferredHub;
        internal static long MaterializedUnits;
        internal static long Faults;
        internal static Exception LastError;
        internal static bool HasPatch => installed && harmony != null;

        internal static DeferReason ClassifyPlaceholderDefer(
            bool enabled,
            bool runtimeOn,
            bool materializing,
            bool inBecomeUnitScope,
            bool doNotApplyAutomatically,
            bool isPlayerFaction,
            bool isDirectlyControllable,
            bool isMainCharacter,
            bool isCompanion,
            bool isEssentialForGame,
            bool useClassEquipment,
            bool hasDoll,
            bool hasVendorTable,
            bool isInGame,
            bool isFinallyDead,
            bool isOptimizedHide,
            bool isNonHostileFaction,
            bool playerInCombat)
        {
            if (!enabled || !runtimeOn || materializing || !inBecomeUnitScope || doNotApplyAutomatically)
                return DeferReason.None;
            if (isPlayerFaction || isDirectlyControllable || isMainCharacter || isCompanion ||
                isEssentialForGame || useClassEquipment || hasDoll || hasVendorTable)
                return DeferReason.None;
            if (!isInGame) return DeferReason.Hidden;
            if (isFinallyDead) return DeferReason.FinallyDead;
            if (isOptimizedHide && isNonHostileFaction && !playerInCombat) return DeferReason.HubCrowd;
            return DeferReason.None;
        }

        internal static int ComputeTempHpToAdd(bool isFinallyDead, int currentModifiedHp) =>
            (!isFinallyDead && currentModifiedHp <= 0) ? (10 - currentModifiedHp) : 0;

        internal static bool HasDeferred(UnitEntityData unit) =>
            unit != null && table.TryGetValue(unit, out DeferredState state) && !state.Materialized;

        internal static bool Initialize(UnityModManager.ModEntry modEntry, bool configuredEnabled)
        {
            entry = modEntry;
            Enabled = configuredEnabled;
            LastError = null;
            if (installed) return true;

            try
            {
                MethodInfo becomeUnit = AccessTools.DeclaredMethod(typeof(UnitPlaceholderEntityData), "BecomeUnit", Type.EmptyTypes)
                    ?? throw new MissingMethodException(typeof(UnitPlaceholderEntityData).FullName, "BecomeUnit");

                phBlueprint = AccessTools.Field(typeof(UnitPlaceholderEntityData), "m_Blueprint")
                    ?? throw new MissingFieldException(typeof(UnitPlaceholderEntityData).FullName, "m_Blueprint");
                phIsInGame = AccessTools.Field(typeof(UnitPlaceholderEntityData), "m_IsInGame")
                    ?? throw new MissingFieldException(typeof(UnitPlaceholderEntityData).FullName, "m_IsInGame");
                phIsFinallyDead = AccessTools.Field(typeof(UnitPlaceholderEntityData), "m_IsFinallyDead")
                    ?? throw new MissingFieldException(typeof(UnitPlaceholderEntityData).FullName, "m_IsFinallyDead");
                phIsOptimizedHide = AccessTools.Field(typeof(UnitPlaceholderEntityData), "m_IsOptimizedHide")
                    ?? throw new MissingFieldException(typeof(UnitPlaceholderEntityData).FullName, "m_IsOptimizedHide");
                phVendorTable = AccessTools.Field(typeof(UnitPlaceholderEntityData), "m_VendorTable")
                    ?? throw new MissingFieldException(typeof(UnitPlaceholderEntityData).FullName, "m_VendorTable");
                phFaction = AccessTools.Field(typeof(UnitPlaceholderEntityData), "m_Faction")
                    ?? throw new MissingFieldException(typeof(UnitPlaceholderEntityData).FullName, "m_Faction");
                phDollData = AccessTools.Field(typeof(UnitPlaceholderEntityData), "m_DollData")
                    ?? throw new MissingFieldException(typeof(UnitPlaceholderEntityData).FullName, "m_DollData");

                MethodInfo onActivate = AccessTools.DeclaredMethod(typeof(AddClassLevels), "OnActivate", Type.EmptyTypes)
                    ?? throw new MissingMethodException(typeof(AddClassLevels).FullName, "OnActivate");

                Type delegateType = typeof(EntityFactComponentDelegate<UnitEntityData, AddClassLevelsData>);
                Type ctxType = delegateType.GetNestedType("ComponentEventContext", BindingFlags.NonPublic | BindingFlags.Public)
                    ?? throw new TypeLoadException("EntityFactComponentDelegate.ComponentEventContext");
                if (ctxType.IsGenericTypeDefinition)
                    ctxType = ctxType.MakeGenericType(delegateType.GetGenericArguments());
                if (ctxType.ContainsGenericParameters)
                    throw new InvalidOperationException("Unclosed ComponentEventContext: " + ctxType.FullName);
                contextRuntimeField = ctxType.GetField("m_Runtime", BindingFlags.Instance | BindingFlags.NonPublic)
                    ?? throw new MissingFieldException(ctxType.FullName, "m_Runtime");
                currentComponentContextProp = AccessTools.Property(typeof(ContextData<>).MakeGenericType(ctxType), "Current")
                    ?? throw new MissingMemberException("ContextData<ComponentEventContext>.Current");
                if (contextRuntimeField.DeclaringType == null || contextRuntimeField.DeclaringType.ContainsGenericParameters ||
                    currentComponentContextProp.DeclaringType == null || currentComponentContextProp.DeclaringType.ContainsGenericParameters)
                    throw new InvalidOperationException("Unclosed reflection member for ComponentEventContext");

                MethodInfo onIsInGameChanged = AccessTools.DeclaredMethod(typeof(UnitEntityData), "OnIsInGameChanged", Type.EmptyTypes)
                    ?? throw new MissingMethodException(typeof(UnitEntityData).FullName, "OnIsInGameChanged");
                MethodInfo joinCombat = AccessTools.DeclaredMethod(typeof(UnitCombatState), "JoinCombat", new[] { typeof(bool) })
                    ?? throw new MissingMethodException(typeof(UnitCombatState).FullName, "JoinCombat");
                MethodInfo updateIsInCombat = AccessTools.DeclaredMethod(typeof(Player), "UpdateIsInCombat", Type.EmptyTypes)
                    ?? throw new MissingMethodException(typeof(Player).FullName, "UpdateIsInCombat");
                MethodInfo switchFactions = AccessTools.DeclaredMethod(typeof(UnitDescriptor), "SwitchFactions",
                    new[] { typeof(BlueprintFaction), typeof(bool), typeof(bool) })
                    ?? throw new MissingMethodException(typeof(UnitDescriptor).FullName, "SwitchFactions");
                MethodInfo resurrect3 = AccessTools.DeclaredMethod(typeof(UnitDescriptor), "Resurrect",
                    new[] { typeof(UnitEntityData), typeof(float), typeof(bool) })
                    ?? throw new MissingMethodException(typeof(UnitDescriptor).FullName, "Resurrect");
                MethodInfo resurrectFull = AccessTools.DeclaredMethod(typeof(UnitDescriptor), "ResurrectAndFullRestore",
                    new[] { typeof(UnitEntityData) })
                    ?? throw new MissingMethodException(typeof(UnitDescriptor).FullName, "ResurrectAndFullRestore");
                MethodInfo startDialog = AccessTools.DeclaredMethod(typeof(DialogController), "StartDialog",
                    new[] { typeof(BlueprintDialog), typeof(UnitEntityData), typeof(UnitEntityData), typeof(MapObjectView), typeof(LocalizedString) })
                    ?? throw new MissingMethodException(typeof(DialogController).FullName, "StartDialog");
                ConstructorInfo inspectCtor = AccessTools.Constructor(typeof(TooltipTemplateUnitInspect), new[] { typeof(UnitEntityData) })
                    ?? throw new MissingMethodException(typeof(TooltipTemplateUnitInspect).FullName, ".ctor(UnitEntityData)");
                MethodInfo forceReveal = AccessTools.DeclaredMethod(typeof(InspectUnitsManager), "ForceRevealUnitInfo", new[] { typeof(UnitEntityData) })
                    ?? throw new MissingMethodException(typeof(InspectUnitsManager).FullName, "ForceRevealUnitInfo");
                MethodInfo tryKnowledge = AccessTools.DeclaredMethod(typeof(InspectUnitsManager), "TryMakeKnowledgeCheck", new[] { typeof(UnitEntityData) })
                    ?? throw new MissingMethodException(typeof(InspectUnitsManager).FullName, "TryMakeKnowledgeCheck");
                MethodInfo ruleDamage = AccessTools.DeclaredMethod(typeof(RuleDealDamage), "OnTrigger", new[] { typeof(RulebookEventContext) })
                    ?? throw new MissingMethodException(typeof(RuleDealDamage).FullName, "OnTrigger");
                MethodInfo applyUpgraders = AccessTools.DeclaredMethod(typeof(UnitUpgraderHelper), "ApplyUpgraders",
                    new[] { typeof(UnitEntityData), typeof(BlueprintUnit), typeof(bool), typeof(List<BlueprintUnitUpgrader>).MakeByRefType() })
                    ?? throw new MissingMethodException(typeof(UnitUpgraderHelper).FullName, "ApplyUpgraders");
                MethodInfo tryCreatePlaceholder = AccessTools.DeclaredMethod(typeof(SceneEntitiesStateConverter), "TryCreatePlaceholder",
                    new[] { typeof(EntityDataBase) })
                    ?? throw new MissingMethodException(typeof(SceneEntitiesStateConverter).FullName, "TryCreatePlaceholder");
                MethodInfo disposeState = AccessTools.DeclaredMethod(typeof(Game), "DisposeState", Type.EmptyTypes)
                    ?? throw new MissingMethodException(typeof(Game).FullName, "DisposeState");

                harmony = new Harmony(Owner);

                harmony.Patch(becomeUnit,
                    prefix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(BecomeUnitPrefix)) { priority = Priority.First },
                    finalizer: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(BecomeUnitFinalizer)) { priority = Priority.Last });
                harmony.Patch(onActivate,
                    prefix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(OnActivatePrefix)) { priority = Priority.First });

                harmony.Patch(onIsInGameChanged, postfix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(OnIsInGameChangedPostfix)));
                harmony.Patch(joinCombat, prefix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(JoinCombatPrefix)));
                harmony.Patch(updateIsInCombat, postfix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(PlayerCombatPostfix)));
                harmony.Patch(switchFactions, prefix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(SwitchFactionsPrefix)));
                harmony.Patch(resurrect3, prefix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(ResurrectPrefix)));
                harmony.Patch(resurrectFull, prefix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(ResurrectPrefix)));
                harmony.Patch(startDialog, prefix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(StartDialogPrefix)));
                harmony.Patch(inspectCtor, prefix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(InspectUnitPrefix)));
                harmony.Patch(forceReveal, prefix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(InspectUnitPrefix)));
                harmony.Patch(tryKnowledge, prefix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(InspectUnitPrefix)));
                harmony.Patch(ruleDamage, prefix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(RuleDealDamagePrefix)));
                harmony.Patch(applyUpgraders, prefix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(ApplyUpgradersPrefix)));
                harmony.Patch(tryCreatePlaceholder, postfix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(TryCreatePlaceholderPostfix)));
                harmony.Patch(disposeState, prefix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(DisposeStatePrefix)));

                installed = true;
                entry?.Logger?.Log("Lazy placeholder level-up installed (enabled=" + Enabled + ").");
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

        internal static bool Configure(bool value)
        {
            Enabled = value;
            if (!value) FlushAll("disabled");
            return true;
        }

        internal static bool Toggle(bool runtimeOn)
        {
            RuntimeOn = runtimeOn;
            if (!runtimeOn) FlushAll("toggled_off");
            return true;
        }

        internal static void Unload()
        {
            FlushAll("unload");
            ResetTracking();
            installed = false;
            try { harmony?.UnpatchAll(Owner); } catch { }
            harmony = null;
            phBlueprint = null;
            phIsInGame = null;
            phIsFinallyDead = null;
            phIsOptimizedHide = null;
            phVendorTable = null;
            phFaction = null;
            phDollData = null;
            currentComponentContextProp = null;
            contextRuntimeField = null;
        }

        private static bool IsNonHostile(BlueprintUnit bp, BlueprintFaction factionOverride)
        {
            if (bp == null) return false;
            BlueprintFaction fac = factionOverride ?? bp.Faction;
            if (fac == null) return false;
            BlueprintFaction playerFac = Game.Instance?.BlueprintRoot?.PlayerFaction;
            if (fac.IsDirectlyControllable || fac.AlwaysEnemy || fac.EnemyForEveryone) return false;
            if (playerFac != null)
            {
                if (ReferenceEquals(fac, playerFac)) return false;
                if (fac.AttackFactions.Contains(playerFac)) return false;
                if (bp.Faction != null && bp.AttackFactions.Contains(playerFac)) return false;
            }
            return true;
        }

        internal static EntityFactComponent GetCurrentRuntime()
        {
            object ctx = currentComponentContextProp?.GetValue(null);
            if (ctx == null) return null;
            return contextRuntimeField?.GetValue(ctx) as EntityFactComponent;
        }

        private static void RecordFault(string source, Exception ex)
        {
            Interlocked.Increment(ref Faults);
            LastError = ex;
            try { entry?.Logger?.Log("LazyPlaceholderLevelUp (" + source + "): " + ex); } catch { }
        }

        private static void BecomeUnitPrefix(UnitPlaceholderEntityData __instance, out PlaceholderScope __state)
        {
            var next = new PlaceholderScope { Parent = scope };
            __state = next;
            scope = next;
            try
            {
                if (!Enabled || !RuntimeOn || __instance == null) return;
                BlueprintUnit bp = phBlueprint.GetValue(__instance) as BlueprintUnit;
                BlueprintFaction facOverride = phFaction.GetValue(__instance) as BlueprintFaction;
                next.Blueprint = bp;
                next.IsInGame = (bool)phIsInGame.GetValue(__instance);
                next.IsFinallyDead = (bool)phIsFinallyDead.GetValue(__instance);
                next.IsOptimizedHide = (bool)phIsOptimizedHide.GetValue(__instance);
                next.HasVendorTable = phVendorTable.GetValue(__instance) != null;
                next.HasDoll = phDollData.GetValue(__instance) != null;
                next.IsNonHostileFaction = IsNonHostile(bp, facOverride);
            }
            catch (Exception ex)
            {
                RecordFault("BecomeUnitPrefix", ex);
                scope.Blueprint = null;
            }
        }

        private static void BecomeUnitFinalizer(PlaceholderScope __state)
        {
            if (__state != null) scope = __state.Parent;
        }

        private static bool OnActivatePrefix(AddClassLevels __instance)
        {
            PlaceholderScope currentScope = scope;
            if (!Enabled || !RuntimeOn || materializingDepth > 0 || currentScope == null ||
                __instance == null || __instance.DoNotApplyAutomatically)
                return true;

            try
            {
                EntityFactComponent runtime = GetCurrentRuntime();
                if (runtime == null || runtime.IsDisposed) return true;
                UnitEntityData unit = runtime.Owner as UnitEntityData;
                UnitDescriptor owner = unit?.Descriptor;
                if (unit == null || owner == null) return true;

                bool playerInCombat = Game.Instance?.Player?.IsInCombat == true;
                DeferReason reason = ClassifyPlaceholderDefer(
                    Enabled,
                    RuntimeOn,
                    materializingDepth > 0,
                    true,
                    __instance.DoNotApplyAutomatically,
                    unit.IsPlayerFaction,
                    unit.IsDirectlyControllable,
                    unit.IsMainCharacter,
                    currentScope.Blueprint?.IsCompanion == true,
                    owner.IsEssentialForGame,
                    owner.UseClassEquipment,
                    currentScope.HasDoll,
                    currentScope.HasVendorTable || unit.Get<UnitPartVendor>() != null,
                    currentScope.IsInGame,
                    currentScope.IsFinallyDead,
                    currentScope.IsOptimizedHide,
                    currentScope.IsNonHostileFaction,
                    playerInCombat);

                if (reason == DeferReason.None) return true;

                bool addedUnit = false;
                bool addedComponent = false;
                lock (trackingLock)
                {
                    if (!table.TryGetValue(unit, out DeferredState state))
                    {
                        state = new DeferredState
                        {
                            Reason = reason
                        };
                        table.Add(unit, state);
                        tracked.Add(new WeakReference<UnitEntityData>(unit));
                        addedUnit = true;
                    }
                    if (state.Materialized) return true;

                    if (state.AddedTempHp == 0)
                    {
                        int delta = ComputeTempHpToAdd(currentScope.IsFinallyDead, (int)owner.Stats.HitPoints);
                        if (delta > 0)
                        {
                            owner.Stats.HitPoints.BaseValue += delta;
                            owner.Stats.HitPoints.UpdateValue();
                            state.AddedTempHp = delta;
                        }
                    }

                    if (!state.Components.Contains(runtime))
                    {
                        state.Components.Add(runtime);
                        addedComponent = true;
                    }
                }

                if (addedUnit)
                {
                    Interlocked.Increment(ref DeferredUnits);
                    switch (reason)
                    {
                        case DeferReason.Hidden: Interlocked.Increment(ref DeferredHidden); break;
                        case DeferReason.FinallyDead: Interlocked.Increment(ref DeferredDead); break;
                        case DeferReason.HubCrowd: Interlocked.Increment(ref DeferredHub); break;
                    }
                }
                if (addedComponent) Interlocked.Increment(ref DeferredComponents);

                return false;
            }
            catch (Exception ex)
            {
                RecordFault("OnActivatePrefix", ex);
                return true;
            }
        }

        private static void OnIsInGameChangedPostfix(UnitEntityData __instance)
        {
            try
            {
                if (scope == null && __instance != null && __instance.IsInGame)
                    Materialize(__instance, "in_game");
            }
            catch (Exception ex) { RecordFault("in_game", ex); }
        }

        private static void JoinCombatPrefix(UnitCombatState __instance)
        {
            try { Materialize(__instance?.Unit, "join_combat"); }
            catch (Exception ex) { RecordFault("join_combat", ex); }
        }

        private static void PlayerCombatPostfix(Player __instance)
        {
            try
            {
                if (__instance != null && __instance.IsInCombat)
                    MaterializeVisibleInCurrentArea("player_combat");
            }
            catch (Exception ex) { RecordFault("player_combat", ex); }
        }

        private static void SwitchFactionsPrefix(UnitDescriptor __instance)
        {
            try
            {
                if (scope == null)
                    Materialize(__instance?.Unit, "switch_faction");
            }
            catch (Exception ex) { RecordFault("switch_faction", ex); }
        }

        private static void ResurrectPrefix(UnitDescriptor __instance)
        {
            try { Materialize(__instance?.Unit, "resurrect"); }
            catch (Exception ex) { RecordFault("resurrect", ex); }
        }

        private static void StartDialogPrefix(UnitEntityData initiator, UnitEntityData unit)
        {
            try
            {
                Materialize(initiator, "dialog");
                Materialize(unit, "dialog");
            }
            catch (Exception ex) { RecordFault("dialog", ex); }
        }

        private static void InspectUnitPrefix(UnitEntityData unit)
        {
            try { Materialize(unit, "inspect"); }
            catch (Exception ex) { RecordFault("inspect", ex); }
        }

        private static void RuleDealDamagePrefix(RuleDealDamage __instance)
        {
            try
            {
                if (__instance == null) return;
                Materialize(__instance.Target, "damage");
                Materialize(__instance.Initiator, "damage");
            }
            catch (Exception ex) { RecordFault("damage", ex); }
        }

        private static void ApplyUpgradersPrefix(
            UnitEntityData unit,
            BlueprintUnit blueprint,
            bool fromPlaceholder,
            ref List<BlueprintUnitUpgrader> appliedUpgraders)
        {
            try
            {
                if (unit == null || blueprint == null || !HasDeferred(unit)) return;
                IEnumerable<BlueprintUnitUpgrader> upgraders =
                    blueprint.GetComponent<UnitUpgraderComponent>()?.EnumerateUpgraders(fromPlaceholder);
                if (upgraders == null) return;
                foreach (BlueprintUnitUpgrader item in upgraders)
                {
                    if (appliedUpgraders == null || !appliedUpgraders.Contains(item))
                    {
                        Materialize(unit, "upgrader");
                        return;
                    }
                }
            }
            catch (Exception ex) { RecordFault("upgrader", ex); }
        }

        private static void TryCreatePlaceholderPostfix(EntityDataBase __result)
        {
            try
            {
                if (__result is UnitEntityData fullUnit)
                    Materialize(fullUnit, "full_serialize");
            }
            catch (Exception ex) { RecordFault("full_serialize", ex); }
        }

        private static void DisposeStatePrefix()
        {
            ResetTracking();
        }

        internal static void Materialize(UnitEntityData unit, string reason)
        {
            if (unit == null) return;
            DeferredState state;
            lock (trackingLock)
            {
                if (!table.TryGetValue(unit, out state)) return;
                table.Remove(unit);
                if (state.Materialized) return;
                state.Materialized = true;
            }

            if (unit.IsDisposed || unit.Destroyed || unit.DestroyMark) return;

            bool wasDead = unit.State.IsFinallyDead;
            int prevDamage = unit.Damage;

            try
            {
                if (state.AddedTempHp > 0)
                {
                    unit.Stats.HitPoints.BaseValue -= state.AddedTempHp;
                    unit.Stats.HitPoints.UpdateValue();
                    state.AddedTempHp = 0;
                }

                materializingDepth++;
                try
                {
                    foreach (EntityFactComponent runtime in state.Components)
                    {
                        if (runtime != null && !runtime.IsDisposed && runtime.Fact != null &&
                            !runtime.Fact.IsDisposed && ReferenceEquals(runtime.Owner, unit))
                        {
                            runtime.Activate();
                        }
                    }

                    foreach (Spellbook sb in unit.Descriptor.Spellbooks)
                        sb.UpdateAllSlotsSize(allowShrink: true);
                    unit.Descriptor.Brain?.RestoreAvailableActions();

                    if (wasDead)
                    {
                        unit.Damage = prevDamage;
                        unit.State.IsFinallyDead = true;
                        unit.State.UpdateLifeState(UnitLifeState.Dead);
                    }
                    else
                    {
                        unit.Descriptor.Replenish();
                    }
                }
                finally
                {
                    materializingDepth--;
                }

                Interlocked.Increment(ref MaterializedUnits);
            }
            catch (Exception ex)
            {
                RecordFault("Materialize:" + reason, ex);
            }
        }

        private static void MaterializeVisibleInCurrentArea(string reason)
        {
            List<UnitEntityData> toMaterialize = null;
            lock (trackingLock)
            {
                for (int i = tracked.Count - 1; i >= 0; i--)
                {
                    if (!tracked[i].TryGetTarget(out UnitEntityData u) || u == null || u.IsDisposed || u.Destroyed)
                    {
                        tracked.RemoveAt(i);
                        continue;
                    }
                    if (!table.TryGetValue(u, out _))
                    {
                        tracked.RemoveAt(i);
                        continue;
                    }
                    if (u.IsInGame)
                        (toMaterialize ?? (toMaterialize = new List<UnitEntityData>())).Add(u);
                }
            }
            if (toMaterialize == null) return;
            foreach (UnitEntityData u in toMaterialize)
                Materialize(u, reason);
        }

        internal static void FlushAll(string reason)
        {
            List<UnitEntityData> toMaterialize = null;
            lock (trackingLock)
            {
                for (int i = tracked.Count - 1; i >= 0; i--)
                {
                    if (tracked[i].TryGetTarget(out UnitEntityData u) && u != null && !u.IsDisposed && !u.Destroyed)
                        (toMaterialize ?? (toMaterialize = new List<UnitEntityData>())).Add(u);
                }
                tracked.Clear();
            }
            if (toMaterialize == null) return;
            foreach (UnitEntityData u in toMaterialize)
                Materialize(u, reason);
        }

        private static void ResetTracking()
        {
            lock (trackingLock)
            {
                table = new ConditionalWeakTable<UnitEntityData, DeferredState>();
                tracked.Clear();
            }
        }
    }
}
