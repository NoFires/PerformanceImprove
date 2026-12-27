using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Kingmaker;
using Kingmaker.AreaLogic.Cutscenes;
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
using Kingmaker.EntitySystem.Persistence;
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
using Kingmaker.UnitLogic.Commands;
using Kingmaker.UnitLogic.Commands.Base;
using Kingmaker.UnitLogic.FactLogic;
using Kingmaker.UnitLogic.Parts;
using Kingmaker.View.MapObjects;
using UnityModManagerNet;
using NpcDiagnostics = WrathDeferredNpcViews.NpcDiagnostics;
using NpcViews = WrathDeferredNpcViews.Main;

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
            internal string UnitId;
            internal BlueprintUnit Blueprint;
            internal bool IsInGame;
            internal bool IsFinallyDead;
            internal bool IsOptimizedHide;
            internal bool HasDoll;
            internal bool HasVendorTable;
            internal bool IsNonHostileFaction;
            internal bool IsCivilian;
            internal string Protection;
        }

        private sealed class DeferredState
        {
            internal readonly List<EntityFactComponent> Components = new List<EntityFactComponent>();
            internal DeferReason Reason;
            internal ModifiableValue.Modifier TempHpModifier;
            internal bool Materialized;
            internal bool Queued;
        }

        [ThreadStatic]
        private static PlaceholderScope scope;

        [ThreadStatic]
        private static int materializingDepth;

        [ThreadStatic]
        private static EntityFactComponent restoring;

        private static Harmony harmony;
        private static UnityModManager.ModEntry entry;
        private static bool installed;

        private static FieldInfo phBlueprint;
        private static FieldInfo phId;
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
        private static Func<EntityDataBase, bool> isImportant;
        private static Func<UnitEntityData, bool> canOptimize;

        private static ConditionalWeakTable<UnitEntityData, DeferredState> table =
            new ConditionalWeakTable<UnitEntityData, DeferredState>();
        private static readonly Lazy<HashSet<BlueprintGuid>> approved = new Lazy<HashSet<BlueprintGuid>>(ReadCrowdCatalog);
        private static readonly BlueprintGuid humanoid = BlueprintGuid.Parse("6ab4526f94d2e3e439af0599a29b6675");
        private static readonly BlueprintGuid basicFeat = BlueprintGuid.Parse("247a4068296e8be42890143f451b4b45");
        private static readonly BlueprintGuid toughness = BlueprintGuid.Parse("d09b20029e9abfe4480b356c92095623");
        private static readonly BlueprintGuid deceitful = BlueprintGuid.Parse("231a37321e26551489503e4e1d99e681");
        private static readonly BlueprintGuid npcImmortality = BlueprintGuid.Parse("281a1f606d92728409ee5cbf5599855d");
        private static readonly FieldInfo characterClass = AccessTools.Field(typeof(AddClassLevels), "m_CharacterClass");
        private static readonly FieldInfo selection = AccessTools.Field(typeof(SelectionEntry), "m_Selection");
        private static readonly FieldInfo features = AccessTools.Field(typeof(SelectionEntry), "m_Features");
        private static readonly List<WeakReference<UnitEntityData>> tracked =
            new List<WeakReference<UnitEntityData>>();
        private static readonly object trackingLock = new object();
        private static readonly Queue<WeakReference<UnitEntityData>> budget = new Queue<WeakReference<UnitEntityData>>();
        private static double nextBudget;
        private static int activeDeferredCount;
        internal static int PendingLevels => Volatile.Read(ref activeDeferredCount);
        internal static long BudgetedLevels { get; private set; }
        internal static bool LivingSuspended { get; private set; }

        internal static bool Enabled = false;
        internal static bool RuntimeOn = true;
        internal static long DeferredUnits;
        internal static long DeferredComponents;
        internal static long DeferredHidden;
        internal static long DeferredDead;
        internal static long DeferredHub;
        internal static long MaterializedUnits;
        internal static long ProtectedLiving;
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

        private static HashSet<BlueprintGuid> ReadCrowdCatalog()
        {
            var result = new HashSet<BlueprintGuid>();
            using (var stream = typeof(LazyPlaceholderLevelUp).Assembly.GetManifestResourceStream("PerformanceImprove.LoadCleanup.ApprovedCrowd.txt"))
            using (var reader = new StreamReader(stream ?? throw new InvalidDataException("Missing crowd catalog")))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                    result.Add(new BlueprintGuid(Guid.ParseExact(line, "N")));
            }
            return result;
        }

        internal static bool ApprovedLiving(BlueprintUnit bp, AddClassLevels levels, bool civilian = false)
        {
            // Check the live layout as well as the shipped identity. Mods can edit a blueprint in place.
            if (bp == null || levels == null || bp.IsFake || bp.IsCheater || levels.DoNotApplyAutomatically ||
                levels.Levels != 2 || bp.AssetGuid == BlueprintGuid.Empty || (!civilian && !approved.Value.Contains(bp.AssetGuid)) ||
                !(characterClass.GetValue(levels) is BlueprintReferenceBase cls) || cls.Guid != humanoid ||
                levels.Archetypes.Length != 0 || levels.SelectSpells.Length != 0 || levels.MemorizeSpells.Length != 0 ||
                levels.Selections?.Length != 1 ||
                bp.AdditionalTemplates.Length != 0 || bp.ComponentsArray == null)
                return false;

            if (bp.AddFacts.Length != 0 && (bp.AddFacts.Length != 1 || !(bp.AddFacts[0] is BlueprintBuff initial) ||
                initial.AssetGuid != npcImmortality || HasUnsafeDeferredFacts(bp))) return false;

            var plan = levels.Selections[0];
            if (plan == null || plan.IsParametrizedFeature || plan.IsFeatureSelectMythicSpellbook ||
                !(selection.GetValue(plan) is BlueprintReferenceBase choice) || choice.Guid != basicFeat ||
                !(features.GetValue(plan) is BlueprintFeatureReference[] feats) || feats.Length != 1 ||
                feats[0] == null || (feats[0].Guid != toughness && feats[0].Guid != deceitful))
                return false;

            bool found = false;
            foreach (BlueprintComponent part in bp.ComponentsArray)
            {
                Type type = part?.GetType();
                if (type == typeof(AddClassLevels) && ReferenceEquals(part, levels) && !found) found = true;
                else if (type != typeof(Kingmaker.Blueprints.Classes.Experience.Experience) &&
                         type != typeof(ForbidOwnAreaEffects) && type != typeof(AddImmortality)) return false;
            }
            return found;
        }

        internal static bool HasUnsafeDeferredFacts(BlueprintUnit bp)
        {
            if (bp == null) return false;
            if (bp.AdditionalTemplates.Length > 0) return true;

            HashSet<BlueprintUnitFact> visited = null;
            if (HasUnsafeComponents(bp.ComponentsArray, ref visited, 0))
                return true;

            ReferenceArrayProxy<BlueprintUnitFact, BlueprintUnitFactReference> addFacts = bp.AddFacts;
            for (int i = 0; i < addFacts.Length; i++)
            {
                if (IsUnsafeFact(addFacts[i], ref visited, 0))
                    return true;
            }

            return false;
        }

        private static bool IsUnsafeFact(BlueprintUnitFact fact, ref HashSet<BlueprintUnitFact> visited, int depth)
        {
            if (fact == null || depth > MaxFactScanDepth) return true;
            if (visited == null) visited = new HashSet<BlueprintUnitFact>();
            if (!visited.Add(fact)) return false;

            if (fact is BlueprintBuff buff && !IsBenignDeferredBuff(buff))
                return true;

            return HasUnsafeComponents(fact.ComponentsArray, ref visited, depth);
        }

        private static bool HasUnsafeComponents(BlueprintComponent[] comps, ref HashSet<BlueprintUnitFact> visited, int depth)
        {
            if (comps == null) return false;
            for (int i = 0; i < comps.Length; i++)
            {
                BlueprintComponent comp = comps[i];
                if (comp == null || IsUnsafeDeferredComponent(comp)) return true;
                if (comp is AddFacts nestedAddFacts)
                {
                    ReferenceArrayProxy<BlueprintUnitFact, BlueprintUnitFactReference> nestedFacts = nestedAddFacts.Facts;
                    for (int k = 0; k < nestedFacts.Length; k++)
                    {
                        if (IsUnsafeFact(nestedFacts[k], ref visited, depth + 1))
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
            if (hasUnsafeDeferredFacts) return DeferReason.None;
            if (isFinallyDead) return DeferReason.FinallyDead;
            if (playerInCombat || !isNonHostileFaction) return DeferReason.None;
            if (!isInGame) return DeferReason.Hidden;
            return isOptimizedHide ? DeferReason.HubCrowd : DeferReason.None;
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
                if (!WrathLifecycleFix.GameCompatibility.Matches(typeof(UnitPlaceholderEntityData).Assembly.Location) ||
                    characterClass == null || selection == null || features == null || approved.Value.Count == 0)
                    throw new InvalidDataException("Unsupported placeholder layout or missing crowd profiles");
                MethodInfo becomeUnit = AccessTools.DeclaredMethod(typeof(UnitPlaceholderEntityData), "BecomeUnit", Type.EmptyTypes)
                    ?? throw new MissingMethodException(typeof(UnitPlaceholderEntityData).FullName, "BecomeUnit");

                phBlueprint = AccessTools.Field(typeof(UnitPlaceholderEntityData), "m_Blueprint")
                    ?? throw new MissingFieldException(typeof(UnitPlaceholderEntityData).FullName, "m_Blueprint");
                phId = AccessTools.Field(typeof(UnitPlaceholderEntityData), "m_Id")
                    ?? throw new MissingFieldException(typeof(UnitPlaceholderEntityData).FullName, "m_Id");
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
                MethodInfo getLevels = AccessTools.DeclaredMethod(typeof(AddClassLevels), "GetLevels", Type.EmptyTypes)
                    ?? throw new MissingMethodException(typeof(AddClassLevels).FullName, "GetLevels");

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
                MethodInfo attackFaction = AccessTools.DeclaredMethod(typeof(UnitAttackFactions), "Add", new[] { typeof(BlueprintFaction) })
                    ?? throw new MissingMethodException(typeof(UnitAttackFactions).FullName, "Add");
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
                Type converter = typeof(SceneEntitiesStateConverter);
                isImportant = AccessTools.MethodDelegate<Func<EntityDataBase, bool>>(AccessTools.DeclaredMethod(converter, "IsImportantEntity"));
                canOptimize = AccessTools.MethodDelegate<Func<UnitEntityData, bool>>(AccessTools.DeclaredMethod(converter, "CanBeOptimizedUnit"));
                MethodInfo preSave = AccessTools.DeclaredMethod(typeof(SceneEntitiesState), nameof(SceneEntitiesState.PreSave), Type.EmptyTypes)
                    ?? throw new MissingMethodException(typeof(SceneEntitiesState).FullName, "PreSave");
                MethodInfo disposeState = AccessTools.DeclaredMethod(typeof(Game), "DisposeState", Type.EmptyTypes)
                    ?? throw new MissingMethodException(typeof(Game).FullName, "DisposeState");

                harmony = new Harmony(Owner);

                harmony.Patch(becomeUnit,
                    prefix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(BecomeUnitPrefix)) { priority = Priority.First },
                    finalizer: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(BecomeUnitFinalizer)) { priority = Priority.Last });
                harmony.Patch(onActivate,
                    prefix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(OnActivatePrefix)) { priority = Priority.First });
                harmony.Patch(getLevels, prefix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(GetLevelsPrefix)));

                harmony.Patch(onIsInGameChanged,
                    prefix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(OnIsInGameChangedPrefix)) { priority = Priority.First });
                harmony.Patch(deathOnLevelStacksOnActivate,
                    prefix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(DeathOnLevelStacksOnActivatePrefix)) { priority = Priority.First });
                harmony.Patch(forceTickOnUnit,
                    prefix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(ForceTickOnUnitPrefix)) { priority = Priority.First });
                harmony.Patch(rulebookAssignSource,
                    prefix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(RulebookAssignSourcePrefix)) { priority = Priority.First });
                harmony.Patch(isUnitLevelLessThan, transpiler: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(GuardLevelQuery)));
                harmony.Patch(unitCharacterLevel, transpiler: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(GuardLevelQuery)));
                harmony.Patch(joinCombat, prefix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(JoinCombatPrefix)));
                harmony.Patch(attackFaction, prefix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(AttackFactionPrefix)) { priority = Priority.First });
                // The base Init only assigns Executor and can be inlined by the runtime.
                foreach (Type command in new[] { typeof(UnitAttack), typeof(UnitUseAbility), typeof(UnitAttackOfOpportunity), typeof(UnitCustomFreeAttackBase) })
                {
                    MethodInfo init = AccessTools.DeclaredMethod(command, "Init", new[] { typeof(UnitEntityData) })
                        ?? throw new MissingMethodException(command.FullName, "Init");
                    harmony.Patch(init, prefix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(CombatCommandPrefix)) { priority = Priority.First });
                }
                harmony.Patch(updateIsInCombat,
                    prefix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(PlayerCombatPrefix)),
                    postfix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(PlayerCombatPostfix)));
                harmony.Patch(switchFactions, prefix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(SwitchFactionsPrefix)));
                harmony.Patch(resurrect3, prefix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(ResurrectPrefix)));
                harmony.Patch(resurrectFull, prefix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(ResurrectPrefix)));
                harmony.Patch(startDialog, prefix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(StartDialogPrefix)));
                harmony.Patch(AccessTools.DeclaredMethod(typeof(CutsceneControlledUnit), "MarkUnit", new[] { typeof(UnitEntityData), typeof(CutscenePlayerView) }),
                    prefix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(ActorPrefix)));
                harmony.Patch(inspectCtor, prefix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(InspectUnitPrefix)));
                harmony.Patch(forceReveal, prefix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(InspectUnitPrefix)));
                harmony.Patch(tryKnowledge, prefix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(InspectUnitPrefix)));
                harmony.Patch(applyUpgraders, prefix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(ApplyUpgradersPrefix)));
                harmony.Patch(preSave, prefix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(PreSavePrefix)));
                harmony.Patch(disposeState, prefix: new HarmonyMethod(typeof(LazyPlaceholderLevelUp), nameof(DisposeStatePrefix)));

                LivingSuspended = false;
                NpcDiagnostics.AppendLevels = AppendPending;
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
            NpcDiagnostics.AppendLevels = null;
            installed = false;
            try { harmony?.UnpatchAll(Owner); } catch { }
            harmony = null;
            phBlueprint = null;
            phId = null;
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
            isImportant = null;
            canOptimize = null;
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
                next.UnitId = phId.GetValue(__instance) as string;
                if (bp == null || string.IsNullOrEmpty(next.UnitId)) return;
                next.IsInGame = (bool)phIsInGame.GetValue(__instance);
                next.IsFinallyDead = (bool)phIsFinallyDead.GetValue(__instance);
                next.IsOptimizedHide = (bool)phIsOptimizedHide.GetValue(__instance);
                next.HasVendorTable = phVendorTable.GetValue(__instance) != null;
                next.HasDoll = phDollData.GetValue(__instance) != null;
                next.IsNonHostileFaction = WrathDeferredNpcViews.Main.IsBlueprintNonHostile(bp, facOverride);
                next.IsCivilian = WrathDeferredNpcViews.Policy.IsCivilianFaction(bp, facOverride);
                next.Blueprint = bp;
            }
            catch (Exception ex)
            {
                RecordFault("BecomeUnitPrefix", ex);
                scope.Blueprint = null;
            }
        }

        private static void BecomeUnitFinalizer(PlaceholderScope __state, UnitEntityData __result)
        {
            if (__state != null) scope = __state.Parent;
            if (__state?.Protection != null && __result != null)
                NpcDiagnostics.Record(__result, "level_protected", __state.Protection);
        }

        internal static bool MatchesPlaceholder(string id, BlueprintUnit blueprint, string unitId, BlueprintUnit original) =>
            blueprint != null && ReferenceEquals(blueprint, original) && !string.IsNullOrEmpty(id) &&
            string.Equals(id, unitId, StringComparison.Ordinal);

        private static bool OnActivatePrefix(AddClassLevels __instance)
        {
            PlaceholderScope currentScope = scope;
            if (!Enabled || !RuntimeOn || materializingDepth > 0 || currentScope == null ||
                currentScope.Blueprint == null || __instance == null || __instance.DoNotApplyAutomatically)
                return true;

            try
            {
                EntityFactComponent runtime = GetCurrentRuntime();
                if (runtime == null || runtime.IsDisposed) return true;
                UnitEntityData unit = runtime.Owner as UnitEntityData;
                UnitDescriptor owner = unit?.Descriptor;
                if (unit == null || owner?.Stats?.HitPoints == null || owner.State == null || !(runtime.Fact is MainUnitFact) ||
                    !ReferenceEquals(runtime.SourceBlueprintComponent, __instance) ||
                    !MatchesPlaceholder(currentScope.UnitId, currentScope.Blueprint, unit.UniqueId, owner.OriginalBlueprint))
                    return true;

                // SetupUnit restores the saved death flag only after the main fact has activated.
                // Dangerous initial facts therefore matter even for a saved corpse.
                bool unsafeFacts = currentScope.IsFinallyDead
                    ? HasUnsafeDeferredFacts(currentScope.Blueprint)
                    : LivingSuspended || !currentScope.IsNonHostileFaction ||
                      !ApprovedLiving(currentScope.Blueprint, __instance, currentScope.IsCivilian) ||
                      unit.Get<UnitPartNegativeLevels>() != null;
                if (unsafeFacts && !currentScope.IsFinallyDead) Interlocked.Increment(ref ProtectedLiving);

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
                    currentScope.IsOptimizedHide || currentScope.IsCivilian,
                    currentScope.IsNonHostileFaction,
                    playerInCombat,
                    unsafeFacts);

                if (reason == DeferReason.None)
                {
                    if (NpcDiagnostics.Enabled)
                        currentScope.Protection = playerInCombat ? "player_combat" :
                            !currentScope.IsNonHostileFaction ? "faction" :
                            LivingSuspended ? "suspended" : unsafeFacts ? "unsafe_plan" : "native";
                    return true;
                }

                bool addedUnit = false;
                bool addedComponent = false;
                lock (trackingLock)
                {
                    if (!table.TryGetValue(unit, out DeferredState state))
                    {
                        state = new DeferredState { Reason = reason };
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
                    if (addedUnit)
                    {
                        table.Add(unit, state);
                        tracked.Add(new WeakReference<UnitEntityData>(unit));
                        Interlocked.Increment(ref activeDeferredCount);
                    }
                }

                if (addedUnit)
                {
                    if (NpcDiagnostics.Enabled) NpcDiagnostics.Record(unit, "level_deferred", reason.ToString());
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

        // A summon event in the current rule context can override GetLevels for an unrelated NPC.
        private static bool GetLevelsPrefix(AddClassLevels __instance, ref int __result)
        {
            if (restoring == null || !ReferenceEquals(restoring.SourceBlueprintComponent, __instance) ||
                !ReferenceEquals(GetCurrentRuntime(), restoring)) return true;
            __result = __instance.Levels;
            return false;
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

        // Evaluators can select a different target on each call. Reuse the game's own selection.
        private static IEnumerable<CodeInstruction> GuardLevelQuery(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            bool condition = original.DeclaringType == typeof(IsUnitLevelLessThan);
            var getter = AccessTools.Method(typeof(Evaluator<UnitEntityData>), condition ? "GetValue" : "TryGetValue");
            var code = instructions.ToList();
            if (code.Count(i => i.Calls(getter)) != 1)
                throw new InvalidOperationException("Unexpected unit lookup in " + original.Name);
            return Transpilers.MethodReplacer(code, getter, AccessTools.Method(typeof(LazyPlaceholderLevelUp),
                condition ? nameof(GetLevelTarget) : nameof(TryGetLevelTarget)));
        }

        private static UnitEntityData GetLevelTarget(Evaluator<UnitEntityData> evaluator)
        {
            UnitEntityData unit = evaluator.GetValue();
            try { if (Volatile.Read(ref activeDeferredCount) > 0) Materialize(unit, "level_condition"); }
            catch (Exception ex) { RecordFault("level_condition", ex); }
            return unit;
        }

        private static bool TryGetLevelTarget(Evaluator<UnitEntityData> evaluator, out UnitEntityData unit)
        {
            if (!evaluator.TryGetValue(out unit)) return false;
            try { if (Volatile.Read(ref activeDeferredCount) > 0) Materialize(unit, "level_evaluator"); }
            catch (Exception ex) { RecordFault("level_evaluator", ex); }
            return true;
        }

        private static void JoinCombatPrefix(UnitCombatState __instance)
        {
            try { Materialize(__instance?.Unit, "join_combat"); }
            catch (Exception ex) { RecordFault("join_combat", ex); }
        }

        private static void AttackFactionPrefix(UnitDescriptor ___m_Owner)
        {
            if (Volatile.Read(ref activeDeferredCount) <= 0) return;
            try { Materialize(___m_Owner?.Unit, "attack_faction"); }
            catch (Exception ex) { RecordFault("attack_faction", ex); }
        }

        private static void CombatCommandPrefix(UnitCommand __instance, UnitEntityData executor)
        {
            if (Volatile.Read(ref activeDeferredCount) <= 0) return;
            try
            {
                UnitEntityData target = __instance.TargetUnit;
                if (executor != null) Materialize(executor, "combat_command");
                if (target != null && !ReferenceEquals(target, executor)) Materialize(target, "combat_command");
            }
            catch (Exception ex) { RecordFault("combat_command", ex); }
        }

        private static void PlayerCombatPrefix(Player __instance, out bool __state) =>
            __state = __instance.IsInCombat;

        private static void PlayerCombatPostfix(Player __instance, bool __state)
        {
            try
            {
                if (!__state && __instance.IsInCombat && Volatile.Read(ref activeDeferredCount) > 0)
                    MaterializeTracked("player_combat", unit => unit.IsInGame, NpcViews.CaptureDistantCivilian());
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

        private static void ActorPrefix(UnitEntityData unit, CutscenePlayerView player)
        {
            if (PendingLevels == 0 || !HasDeferred(unit)) return;
            try
            {
                var data = player?.PlayerData;
                if (data?.Cutscene != null && !data.LockControls && !data.Exclusive) return;
            }
            catch (Exception ex) { RecordFault("cutscene_actor", ex); }
            Materialize(unit, "cutscene_actor");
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

        // SaveManager may serialize on a worker thread. Finish any full units on the
        // main thread before PreSave visits their facts, using the game's own predicates.
        private static void PreSavePrefix(SceneEntitiesState __instance)
        {
            if (Volatile.Read(ref activeDeferredCount) <= 0) return;
            try
            {
                MaterializeTracked("pre_save", unit =>
                {
                    if (!ReferenceEquals(unit.HoldingState, __instance)) return false;
                    try { return isImportant(unit) || !canOptimize(unit); }
                    catch (Exception ex) { RecordFault("save_eligibility", ex); return true; }
                });
            }
            catch (Exception ex) { RecordFault("pre_save", ex); }
        }

        private static void DisposeStatePrefix()
        {
            ResetTracking();
        }

        internal static void Materialize(UnitEntityData unit, string reason)
        {
            if (unit == null || Volatile.Read(ref activeDeferredCount) <= 0) return;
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

            try
            {
                materializingDepth++;
                try
                {
                    bool wasDead = unit.State.IsFinallyDead;
                    int prevDamage = unit.Damage;
                    foreach (EntityFactComponent runtime in state.Components)
                    {
                        if (runtime != null && !runtime.IsDisposed && runtime.Fact != null &&
                            !runtime.Fact.IsDisposed && ReferenceEquals(runtime.Owner, unit))
                        {
                            var previous = restoring;
                            restoring = runtime;
                            try { runtime.Activate(); }
                            finally { restoring = previous; }
                        }
                    }

                    if (state.TempHpModifier != null)
                    {
                        state.TempHpModifier.Remove();
                        state.TempHpModifier = null;
                    }

                    // ComponentRuntime catches activation errors internally. A living approved
                    // commoner must have gained at least one level before this is counted as success.
                    if (state.Reason != DeferReason.FinallyDead && unit.Progression.CharacterLevel <= 0)
                        throw new InvalidOperationException("Deferred commoner did not gain a class level");

                    bool hasSpellbooks = false;
                    foreach (Spellbook sb in unit.Descriptor.Spellbooks)
                    {
                        hasSpellbooks = true;
                        sb.UpdateAllSlotsSize(allowShrink: true);
                    }
                    // Replenish rebuilds the AI after rest events. Keep the earlier pass when
                    // equipment or spell changes can be observed, or no rest will follow.
                    if (wasDead || state.Reason == DeferReason.FinallyDead || hasSpellbooks || unit.Inventory?.Items.Count > 0)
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
                NpcDiagnostics.Record(unit, "level_restored", reason);
            }
            catch (Exception ex)
            {
                if (state.Reason != DeferReason.FinallyDead) LivingSuspended = true;
                NpcDiagnostics.Record(unit, "level_failed", reason);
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

        private static void MaterializeTracked(string reason, Predicate<UnitEntityData> include, Predicate<UnitEntityData> distant = null)
        {
            List<UnitEntityData> toMaterialize = null;
            lock (trackingLock)
            {
                int active = 0, keep = 0;
                for (int i = 0; i < tracked.Count; i++)
                {
                    if (!tracked[i].TryGetTarget(out UnitEntityData u) || u == null || !table.TryGetValue(u, out var state))
                        continue;
                    if (u.IsDisposed || u.Destroyed)
                    {
                        table.Remove(u);
                        continue;
                    }
                    active++;
                    if (include == null || include(u))
                    {
                        if (distant == null || state.Reason != DeferReason.HubCrowd || !distant(u))
                        {
                            (toMaterialize ?? (toMaterialize = new List<UnitEntityData>())).Add(u);
                            continue;
                        }
                        if (!state.Queued)
                        {
                            state.Queued = true;
                            budget.Enqueue(tracked[i]);
                        }
                    }
                    tracked[keep++] = tracked[i];
                }
                tracked.RemoveRange(keep, tracked.Count - keep);
                Volatile.Write(ref activeDeferredCount, active);
            }
            if (toMaterialize == null) return;
            for (int i = toMaterialize.Count - 1; i >= 0; i--)
                Materialize(toMaterialize[i], reason);
        }

        internal static void Tick()
        {
            if (budget.Count == 0 || !Enabled || !RuntimeOn || materializingDepth != 0) return;
            double now = (double)System.Diagnostics.Stopwatch.GetTimestamp() / System.Diagnostics.Stopwatch.Frequency;
            if (now < nextBudget || LoadingProcess.Instance?.IsLoadingInProcess == true) return;
            var frame = BackgroundBudget.Current;
            if (frame != null && !frame.Allow()) return;
            nextBudget = now + NpcViews.BackgroundDelay(UnityEngine.Time.unscaledDeltaTime);
            DrainBudget();
            frame?.Spent((System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency - now) * 1000);
        }

        private static void DrainBudget()
        {
            while (budget.Count > 0)
            {
                if (!budget.Dequeue().TryGetTarget(out var unit) || unit == null ||
                    !table.TryGetValue(unit, out var state)) continue;
                state.Queued = false;
                if (!unit.IsInGame && !unit.IsDisposed && !unit.Destroyed && !unit.DestroyMark) continue;
                long before = MaterializedUnits;
                Materialize(unit, "combat_budget");
                if (MaterializedUnits != before) BudgetedLevels++;
                return;
            }
        }

        private static void AppendPending(List<(string Blueprint, int Level, string State, string Reason)> result)
        {
            lock (trackingLock)
                foreach (var weak in tracked)
                    if (weak.TryGetTarget(out var unit) && table.TryGetValue(unit, out var state))
                        result.Add(NpcDiagnostics.Describe(unit, "level_deferred", state.Queued ? "budget" : state.Reason.ToString()));
        }

        internal static void FlushAll(string reason)
        {
            MaterializeTracked(reason, null);
            budget.Clear();
        }

        private static void ResetTracking()
        {
            lock (trackingLock)
            {
                table = new ConditionalWeakTable<UnitEntityData, DeferredState>();
                tracked.Clear();
                budget.Clear();
                nextBudget = 0;
                Interlocked.Exchange(ref activeDeferredCount, 0);
            }
        }
    }
}
