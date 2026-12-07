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
using Kingmaker.Blueprints.Facts;
using Kingmaker.Blueprints.Items.Equipment;
using Kingmaker.Controllers.Combat;
using Kingmaker.Controllers.Dialog;
using Kingmaker.Controllers.Units;
using Kingmaker.Designers.EventConditionActionSystem.Conditions;
using Kingmaker.Designers.EventConditionActionSystem.Events;
using Kingmaker.Designers.Mechanics.Buffs;
using Kingmaker.Designers.Mechanics.Facts;
using Kingmaker.DialogSystem.Blueprints;
using Kingmaker.ElementsSystem;
using Kingmaker.EntitySystem;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.EntitySystem.Persistence.JsonUtility;
using Kingmaker.EntitySystem.Persistence.Versioning;
using Kingmaker.EntitySystem.Stats;
using Kingmaker.Enums;
using Kingmaker.Inspect;
using Kingmaker.Items;
using Kingmaker.Items.Slots;
using Kingmaker.Localization;
using Kingmaker.PubSubSystem;
using Kingmaker.RuleSystem;
using Kingmaker.UI.MVVM._VM.Tooltip.Templates;
using Kingmaker.UnitLogic;
using Kingmaker.UnitLogic.Buffs.Blueprints;
using Kingmaker.UnitLogic.Buffs.Components;
using Kingmaker.UnitLogic.FactLogic;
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
            internal bool HasUnsafeDeferredFacts;
        }

        private sealed class DeferredState
        {
            internal readonly List<EntityFactComponent> Components = new List<EntityFactComponent>();
            internal DeferReason Reason;
            internal ModifiableValue.Modifier TempHpModifier;
            internal bool Materialized;
        }

        private sealed class UnsafeFactCacheEntry
        {
            internal readonly bool Unsafe;

            internal UnsafeFactCacheEntry(bool isUnsafe)
            {
                Unsafe = isUnsafe;
            }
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
        private static PropertyInfo emptyDataContextProp;
        private static FieldInfo emptyDataRuntimeField;

        private static ConditionalWeakTable<UnitEntityData, DeferredState> table =
            new ConditionalWeakTable<UnitEntityData, DeferredState>();
        private static ConditionalWeakTable<BlueprintUnit, UnsafeFactCacheEntry> unsafeFactCache =
            new ConditionalWeakTable<BlueprintUnit, UnsafeFactCacheEntry>();
        private static readonly List<WeakReference<UnitEntityData>> tracked =
            new List<WeakReference<UnitEntityData>>();
        private static readonly object trackingLock = new object();
        private static int activeDeferredCount;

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

        private const int MaxFactScanDepth = 4;

        internal static bool IsUnsafeDeferredComponent(BlueprintComponent comp)
        {
            if (comp == null) return false;
            if (comp is DeathOnLevelStacks ||
                comp is BuffSaveOrDieEachRound ||
                comp is EvaluatedUnitHealthTrigger ||
                comp is BuffDamageEachRound ||
                comp is BuffPoisonStatDamageContext ||
                comp is TemporaryHitPointsPerLevel)
            {
                return true;
            }
            if (comp is AddGenericStatBonus genericStat && genericStat.Stat == StatType.HitPoints && genericStat.Value < 0)
                return true;
            if (comp is AddStatBonus statBonus && statBonus.Stat == StatType.HitPoints && statBonus.Value < 0)
                return true;
            return false;
        }

        internal static bool IsBenignDeferredBuff(BlueprintBuff buff)
        {
            if (buff == null) return true;
            BlueprintComponent[] comps = buff.ComponentsArray;
            if (comps != null)
            {
                for (int i = 0; i < comps.Length; i++)
                {
                    if (IsUnsafeDeferredComponent(comps[i])) return false;
                }
                if (comps.Length == 0) return true;
            }
            else
            {
                return true;
            }

            string name = buff.name;
            return string.Equals(name, "NPC_ProtectionXp", StringComparison.Ordinal) ||
                   string.Equals(name, "NPC_Immortality", StringComparison.Ordinal) ||
                   string.Equals(name, "NPC_Immortality_RepurposeBuff", StringComparison.Ordinal) ||
                   string.Equals(name, "AttachAeonEyeBuffIfPlayerIsAeon", StringComparison.Ordinal);
        }

        internal static bool HasUnsafeDeferredFacts(BlueprintUnit bp)
        {
            if (bp == null) return false;
            if (unsafeFactCache.TryGetValue(bp, out UnsafeFactCacheEntry cached))
                return cached.Unsafe;

            bool isUnsafe = ComputeHasUnsafeDeferredFacts(bp);
            try { unsafeFactCache.Add(bp, new UnsafeFactCacheEntry(isUnsafe)); }
            catch (ArgumentException) { }
            return isUnsafe;
        }

        private static bool ComputeHasUnsafeDeferredFacts(BlueprintUnit bp)
        {
            if (bp.AdditionalTemplates.Length > 0) return true;

            var visited = new HashSet<BlueprintUnitFact>();
            if (HasUnsafeComponents(bp.ComponentsArray, visited, 0))
                return true;

            ReferenceArrayProxy<BlueprintUnitFact, BlueprintUnitFactReference> addFacts = bp.AddFacts;
            for (int i = 0; i < addFacts.Length; i++)
            {
                if (IsUnsafeFact(addFacts[i], visited, 0))
                    return true;
            }

            return false;
        }

        private static bool IsUnsafeFact(BlueprintUnitFact fact, HashSet<BlueprintUnitFact> visited, int depth)
        {
            if (fact == null) return false;
            if (depth > MaxFactScanDepth) return true;
            if (!visited.Add(fact)) return false;

            if (fact is BlueprintBuff buff && !IsBenignDeferredBuff(buff))
                return true;

            return HasUnsafeComponents(fact.ComponentsArray, visited, depth);
        }

        private static bool HasUnsafeComponents(BlueprintComponent[] comps, HashSet<BlueprintUnitFact> visited, int depth)
        {
            if (comps == null) return false;
            for (int i = 0; i < comps.Length; i++)
            {
                BlueprintComponent comp = comps[i];
                if (IsUnsafeDeferredComponent(comp)) return true;
                if (comp is AddFacts nestedAddFacts)
                {
                    ReferenceArrayProxy<BlueprintUnitFact, BlueprintUnitFactReference> nestedFacts = nestedAddFacts.Facts;
                    for (int k = 0; k < nestedFacts.Length; k++)
                    {
                        if (IsUnsafeFact(nestedFacts[k], visited, depth + 1))
                            return true;
                    }
                }
            }
            return false;
        }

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
            bool playerInCombat,
            bool hasUnsafeDeferredFacts)
        {
            if (!enabled || !runtimeOn || materializing || !inBecomeUnitScope || doNotApplyAutomatically)
                return DeferReason.None;
            if (isPlayerFaction || isDirectlyControllable || isMainCharacter || isCompanion ||
                isEssentialForGame || useClassEquipment || hasDoll || hasVendorTable)
                return DeferReason.None;
            if (isFinallyDead) return DeferReason.FinallyDead;
            if (hasUnsafeDeferredFacts) return DeferReason.None;
            if (!isInGame) return DeferReason.Hidden;
            if (isOptimizedHide && isNonHostileFaction && !playerInCombat) return DeferReason.HubCrowd;
            return DeferReason.None;
        }

        internal static int ComputeTempHpToAdd(bool isFinallyDead, int baseHp, int currentRawHp) =>
            (!isFinallyDead && (baseHp <= 0 || currentRawHp <= 0) && currentRawHp < 10)
                ? (10 - currentRawHp)
                : 0;

        internal static bool ShouldMaterializeOnLifeCheck(
            bool isFinallyDead,
            int damage,
            int damageNonLethal,
            bool markedForDeath,
            bool forceKill,
            int currentHitPoints,
            bool hasNegativeLevels,
            bool isPetrified) =>
            !isFinallyDead &&
            (damage > 0 || damageNonLethal > 0 || markedForDeath || forceKill ||
             currentHitPoints <= 0 || hasNegativeLevels || isPetrified);

        internal static bool HasDeferred(UnitEntityData unit) =>
            unit != null && table.TryGetValue(unit, out DeferredState state) && !state.Materialized;

        private static void ResolveComponentEventContext(Type delegateType, out PropertyInfo currentProp, out FieldInfo runtimeField)
        {
            Type ctxType = delegateType.GetNestedType("ComponentEventContext", BindingFlags.NonPublic | BindingFlags.Public)
                ?? throw new TypeLoadException(delegateType.Name + ".ComponentEventContext");
            if (ctxType.IsGenericTypeDefinition)
                ctxType = ctxType.MakeGenericType(delegateType.GetGenericArguments());
            if (ctxType.ContainsGenericParameters)
                throw new InvalidOperationException("Unclosed ComponentEventContext: " + ctxType.FullName);
            runtimeField = ctxType.GetField("m_Runtime", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new MissingFieldException(ctxType.FullName, "m_Runtime");
            currentProp = AccessTools.Property(typeof(ContextData<>).MakeGenericType(ctxType), "Current")
                ?? throw new MissingMemberException("ContextData<ComponentEventContext>.Current");
            if (runtimeField.DeclaringType == null || runtimeField.DeclaringType.ContainsGenericParameters ||
                currentProp.DeclaringType == null || currentProp.DeclaringType.ContainsGenericParameters)
                throw new InvalidOperationException("Unclosed reflection member for ComponentEventContext");
        }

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

                ResolveComponentEventContext(typeof(EntityFactComponentDelegate<UnitEntityData, AddClassLevelsData>), out currentComponentContextProp, out contextRuntimeField);
                ResolveComponentEventContext(typeof(EntityFactComponentDelegate<UnitEntityData, EmptyComponentData>), out emptyDataContextProp, out emptyDataRuntimeField);

                MethodInfo onIsInGameChanged = AccessTools.DeclaredMethod(typeof(UnitEntityData), "OnIsInGameChanged", Type.EmptyTypes)
                    ?? throw new MissingMethodException(typeof(UnitEntityData).FullName, "OnIsInGameChanged");
                MethodInfo deathOnLevelStacksOnActivate = AccessTools.DeclaredMethod(typeof(DeathOnLevelStacks), "OnActivate", Type.EmptyTypes)
                    ?? throw new MissingMethodException(typeof(DeathOnLevelStacks).FullName, "OnActivate");
                MethodInfo forceTickOnUnit = AccessTools.DeclaredMethod(typeof(UnitLifeController), "ForceTickOnUnit", new[] { typeof(UnitEntityData) })
                    ?? throw new MissingMethodException(typeof(UnitLifeController).FullName, "ForceTickOnUnit");
                MethodInfo rulebookAssignSource = AccessTools.DeclaredMethod(typeof(Rulebook), "AssignSource", new[] { typeof(RulebookEvent) })
                    ?? throw new MissingMethodException(typeof(Rulebook).FullName, "AssignSource");
                MethodInfo isUnitLevelLessThan = AccessTools.DeclaredMethod(typeof(IsUnitLevelLessThan), "CheckCondition", Type.EmptyTypes)
                    ?? throw new MissingMethodException(typeof(IsUnitLevelLessThan).FullName, "CheckCondition");
                MethodInfo unitCharacterLevel = AccessTools.DeclaredMethod(typeof(UnitCharacterLevel), "GetValueInternal", Type.EmptyTypes)
                    ?? throw new MissingMethodException(typeof(UnitCharacterLevel).FullName, "GetValueInternal");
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

                harmony.Patch(onIsInGameChanged,
                    prefix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(OnIsInGameChangedPrefix)) { priority = Priority.First });
                harmony.Patch(deathOnLevelStacksOnActivate,
                    prefix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(DeathOnLevelStacksOnActivatePrefix)) { priority = Priority.First });
                harmony.Patch(forceTickOnUnit,
                    prefix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(ForceTickOnUnitPrefix)) { priority = Priority.First });
                harmony.Patch(rulebookAssignSource,
                    prefix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(RulebookAssignSourcePrefix)) { priority = Priority.First });
                harmony.Patch(isUnitLevelLessThan, prefix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(IsUnitLevelLessThanPrefix)));
                harmony.Patch(unitCharacterLevel, prefix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(UnitCharacterLevelPrefix)));
                harmony.Patch(joinCombat, prefix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(JoinCombatPrefix)));
                harmony.Patch(updateIsInCombat, postfix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(PlayerCombatPostfix)));
                harmony.Patch(switchFactions, prefix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(SwitchFactionsPrefix)));
                harmony.Patch(resurrect3, prefix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(ResurrectPrefix)));
                harmony.Patch(resurrectFull, prefix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(ResurrectPrefix)));
                harmony.Patch(startDialog, prefix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(StartDialogPrefix)));
                harmony.Patch(inspectCtor, prefix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(InspectUnitPrefix)));
                harmony.Patch(forceReveal, prefix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(InspectUnitPrefix)));
                harmony.Patch(tryKnowledge, prefix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(InspectUnitPrefix)));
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
            emptyDataContextProp = null;
            emptyDataRuntimeField = null;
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

        internal static EntityFactComponent GetCurrentEmptyDataRuntime()
        {
            object ctx = emptyDataContextProp?.GetValue(null);
            if (ctx == null) return null;
            return emptyDataRuntimeField?.GetValue(ctx) as EntityFactComponent;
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
                next.HasUnsafeDeferredFacts = !next.IsFinallyDead && HasUnsafeDeferredFacts(bp);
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
                    playerInCombat,
                    currentScope.HasUnsafeDeferredFacts);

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
                        Interlocked.Increment(ref activeDeferredCount);
                        addedUnit = true;
                    }
                    if (state.Materialized) return true;

                    if (state.TempHpModifier == null)
                    {
                        int delta = ComputeTempHpToAdd(
                            currentScope.IsFinallyDead,
                            owner.Stats.HitPoints.BaseValue,
                            owner.Stats.HitPoints.ModifiedValueRaw);
                        if (delta > 0)
                        {
                            state.TempHpModifier = owner.Stats.HitPoints.AddModifier(delta, ModifierDescriptor.UntypedStackable);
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

        private static void OnIsInGameChangedPrefix(UnitEntityData __instance)
        {
            try
            {
                if (scope == null && __instance != null && __instance.IsInGame)
                    Materialize(__instance, "in_game");
            }
            catch (Exception ex) { RecordFault("in_game", ex); }
        }

        private static void DeathOnLevelStacksOnActivatePrefix()
        {
            try
            {
                if (Volatile.Read(ref activeDeferredCount) <= 0) return;
                EntityFactComponent runtime = GetCurrentEmptyDataRuntime();
                if (runtime?.Owner is UnitEntityData unit)
                    Materialize(unit, "death_on_level_stacks");
            }
            catch (Exception ex) { RecordFault("death_on_level_stacks", ex); }
        }

        private static void ForceTickOnUnitPrefix(UnitEntityData unit)
        {
            try
            {
                if (Volatile.Read(ref activeDeferredCount) <= 0 || unit == null || !HasDeferred(unit))
                    return;
                UnitDescriptor descriptor = unit.Descriptor;
                UnitState state = descriptor?.State;
                if (state == null || descriptor.Stats?.HitPoints == null) return;
                if (ShouldMaterializeOnLifeCheck(
                        state.IsFinallyDead,
                        unit.Damage,
                        unit.DamageNonLethal,
                        state.MarkedForDeath,
                        state.ForceKill,
                        (int)descriptor.Stats.HitPoints,
                        unit.Get<UnitPartNegativeLevels>() != null,
                        state.HasCondition(UnitCondition.Petrified)))
                {
                    Materialize(unit, "life_check");
                }
            }
            catch (Exception ex) { RecordFault("life_check", ex); }
        }

        private static void RulebookAssignSourcePrefix(RulebookEvent evt)
        {
            try
            {
                if (Volatile.Read(ref activeDeferredCount) <= 0 || scope != null || evt == null)
                    return;
                UnitEntityData initiator = evt.Initiator;
                if (initiator != null)
                    Materialize(initiator, "rulebook");
                UnitEntityData target = evt.GetRuleTarget();
                if (target != null && !ReferenceEquals(target, initiator))
                    Materialize(target, "rulebook");
            }
            catch (Exception ex) { RecordFault("rulebook", ex); }
        }

        private static void IsUnitLevelLessThanPrefix(IsUnitLevelLessThan __instance)
        {
            try
            {
                if (Volatile.Read(ref activeDeferredCount) <= 0 || __instance?.Unit == null || !__instance.Unit.CanEvaluate())
                    return;
                if (__instance.Unit.TryGetValue(out UnitEntityData unit))
                    Materialize(unit, "level_condition");
            }
            catch (Exception ex) { RecordFault("level_condition", ex); }
        }

        private static void UnitCharacterLevelPrefix(UnitCharacterLevel __instance)
        {
            try
            {
                if (Volatile.Read(ref activeDeferredCount) <= 0 || __instance?.Unit == null || !__instance.Unit.CanEvaluate())
                    return;
                if (__instance.Unit.TryGetValue(out UnitEntityData unit))
                    Materialize(unit, "level_evaluator");
            }
            catch (Exception ex) { RecordFault("level_evaluator", ex); }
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
                Interlocked.Decrement(ref activeDeferredCount);
                if (state.Materialized) return;
                state.Materialized = true;
            }

            if (unit.IsDisposed || unit.Destroyed || unit.DestroyMark)
            {
                if (state.TempHpModifier != null)
                {
                    try { state.TempHpModifier.Remove(); } catch { }
                    state.TempHpModifier = null;
                }
                return;
            }

            bool wasDead = unit.State.IsFinallyDead;
            int prevDamage = unit.Damage;

            try
            {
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

                    if (state.TempHpModifier != null)
                    {
                        state.TempHpModifier.Remove();
                        state.TempHpModifier = null;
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
                        TryReequipDeferredBlueprintItems(unit);
                        unit.Descriptor.Replenish();
                        EventBus.RaiseEvent(unit, delegate(IUnitInitializedHandler h)
                        {
                            h.HandleUnitInitialized();
                        });
                    }
                }
                finally
                {
                    if (state.TempHpModifier != null)
                    {
                        try { state.TempHpModifier.Remove(); } catch { }
                        state.TempHpModifier = null;
                    }
                    materializingDepth--;
                }

                Interlocked.Increment(ref MaterializedUnits);
            }
            catch (Exception ex)
            {
                RecordFault("Materialize:" + reason, ex);
            }
        }

        private static void TryReequipDeferredBlueprintItems(UnitEntityData unit)
        {
            if (unit == null || unit.LootViewed || unit.Body == null || unit.Inventory == null)
                return;
            BlueprintUnit.UnitBody bpBody = unit.OriginalBlueprint?.Body;
            if (bpBody == null) return;

            UnitBody body = unit.Body;
            TryEquipFromInventory(unit, bpBody.Armor, body.Armor);
            TryEquipFromInventory(unit, bpBody.Shirt, body.Shirt);
            TryEquipFromInventory(unit, bpBody.Belt, body.Belt);
            TryEquipFromInventory(unit, bpBody.Head, body.Head);
            TryEquipFromInventory(unit, bpBody.Glasses, body.Glasses);
            TryEquipFromInventory(unit, bpBody.Feet, body.Feet);
            TryEquipFromInventory(unit, bpBody.Gloves, body.Gloves);
            TryEquipFromInventory(unit, bpBody.Neck, body.Neck);
            TryEquipFromInventory(unit, bpBody.Ring1, body.Ring1);
            TryEquipFromInventory(unit, bpBody.Ring2, body.Ring2);
            TryEquipFromInventory(unit, bpBody.Wrist, body.Wrist);
            TryEquipFromInventory(unit, bpBody.Shoulders, body.Shoulders);

            int quickCount = Math.Min(bpBody.QuickSlots.Length, body.QuickSlots.Length);
            for (int i = 0; i < quickCount; i++)
                TryEquipFromInventory(unit, bpBody.QuickSlots[i], body.QuickSlots[i]);
        }

        private static void TryEquipFromInventory(UnitEntityData unit, BlueprintItemEquipment bpItem, ItemSlot slot)
        {
            if (bpItem == null || slot == null || slot.HasItem) return;
            foreach (ItemEntity item in unit.Inventory.Items)
            {
                if (item != null && item.HoldingSlot == null && ReferenceEquals(item.Blueprint, bpItem))
                {
                    if (slot.CanInsertItem(item))
                        slot.InsertItem(item);
                    return;
                }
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
                unsafeFactCache = new ConditionalWeakTable<BlueprintUnit, UnsafeFactCacheEntry>();
                tracked.Clear();
                Interlocked.Exchange(ref activeDeferredCount, 0);
            }
        }
    }
}
