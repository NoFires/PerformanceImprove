using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Kingmaker;
using Kingmaker.AreaLogic.Cutscenes;
using Kingmaker.AreaLogic.Cutscenes.Commands;
using Kingmaker.Blueprints;
using Kingmaker.Blueprints.Area;
using Kingmaker.Blueprints.Root;
using Kingmaker.Controllers;
using Kingmaker.Controllers.Dialog;
using Kingmaker.Designers.EventConditionActionSystem.Evaluators;
using Kingmaker.Designers.EventConditionActionSystem.NamedParameters;
using Kingmaker.ElementsSystem;
using Kingmaker.EntitySystem;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.EntitySystem.Persistence;
using Kingmaker.EntitySystem.Persistence.Scenes;
using Kingmaker.GameModes;
using Kingmaker.Localization;
using Kingmaker.Localization.Shared;
using Kingmaker.QA;
using Kingmaker.ResourceManagement;
using Kingmaker.UnitLogic.Parts;
using Kingmaker.UnitLogic.Commands;
using Kingmaker.UnitLogic.Commands.Base;
using Kingmaker.Utility;
using Kingmaker.View;
using Kingmaker.View.Spawners;
using Kingmaker.Visual.CharacterSystem;
using Owlcat.Runtime.Core.Utils.Locator;
using UnityEngine;
using UnityModManagerNet;
using WrathLifecycleFix;
using WrathPerformanceLab;

namespace WrathDeferredNpcViews
{
    public sealed class Settings : UnityModManager.ModSettings
    {
        public bool ProfileOnly;
        public bool AllNonPartyNpcs = true;
        public float PrewarmRadius = 45;
        public bool DeferPlaceholders = true;
        public bool AllPeacefulAreas = true;
        public override void Save(UnityModManager.ModEntry entry) => Save(this, entry);
    }

    public static class Main
    {
        private const string Id = "WrathDeferredNpcViews";
        private static string patchOwner = Id;
        private static UnityModManager.ModEntry entry;
        private static Harmony harmony;
        private static Settings settings;
        private const int Capacity = 4096;
        private static WeakWorkSet<UnitEntityData> work = new WeakWorkSet<UnitEntityData>(Capacity);
        private static readonly List<UnitEntityData> scanBuffer = new List<UnitEntityData>();
        private static readonly List<WeakWorkSet<UnitEntityData>.State> scanStates = new List<WeakWorkSet<UnitEntityData>.State>();
        private static readonly List<Vector3> anchors = new List<Vector3>();
        private static readonly BlueprintGuid drezen = BlueprintGuid.Parse(Policy.AreaId);
        private static readonly FieldInfo dummyFlag = AccessTools.Field(typeof(UnitEntityData), "<HasDummyView>k__BackingField");
        private static readonly FieldInfo sleepExtra = AccessTools.Field(typeof(SpawnerOptimizedUnit), "m_SleepWhenFarAway");
        private static readonly FieldInfo interactions = AccessTools.Field(typeof(UnitPartInteractions), "m_Interactions");
        private static readonly FieldInfo phBlueprint = AccessTools.Field(typeof(UnitPlaceholderEntityData), "m_Blueprint");
        private static readonly FieldInfo phIsInGame = AccessTools.Field(typeof(UnitPlaceholderEntityData), "m_IsInGame");
        private static readonly FieldInfo phIsFinallyDead = AccessTools.Field(typeof(UnitPlaceholderEntityData), "m_IsFinallyDead");
        private static readonly FieldInfo phIsOptimizedHide = AccessTools.Field(typeof(UnitPlaceholderEntityData), "m_IsOptimizedHide");
        private static readonly FieldInfo phVendorTable = AccessTools.Field(typeof(UnitPlaceholderEntityData), "m_VendorTable");
        private static readonly FieldInfo phFaction = AccessTools.Field(typeof(UnitPlaceholderEntityData), "m_Faction");
        private static readonly FieldInfo phDollData = AccessTools.Field(typeof(UnitPlaceholderEntityData), "m_DollData");
        private static readonly FieldInfo phRagdoll = AccessTools.Field(typeof(UnitPlaceholderEntityData), "m_Ragdoll");
        private static readonly FieldInfo phDismemberment = AccessTools.Field(typeof(UnitPlaceholderEntityData), "m_Dismemberment");
        private static readonly FieldInfo phRoaming = AccessTools.Field(typeof(UnitPlaceholderEntityData), "m_Roaming");
        private static readonly FieldInfo animationUnit = AccessTools.Field(typeof(CommandUnitPlayCutsceneAnimation), "m_Unit");
        private static MethodInfo dxtGetInstance;
        private static PropertyInfo dxtRequestsProp;
        private static Func<int> dxtCount;
        private static bool enabled, session, restoringSave, barrier, createPatched, spawnPatched;
        private static Type afterSceneIteratorType;
        private static readonly Type sceneIteratorType = FindIteratorType(typeof(SceneLoader), "<LoadAreaCoroutine>");
        private sealed class QueuedArea
        {
            internal BlueprintArea Area;
            internal bool FromSave;
        }
        private static ConditionalWeakTable<IEnumerator, QueuedArea> queuedAreas = new ConditionalWeakTable<IEnumerator, QueuedArea>();
        private static int bypass, generation;
        private static double nextScan, nextLog, nextRetry, nextMemorySample, nextBackground;
        private static bool memoryPressure;
        private static long deferred, warmed, failed, capacitySkips, createCalls, createTicks, spawnCalls, spawnTicks;
        private static BoundedCsv csv;
        private static readonly Stopwatch clock = Stopwatch.StartNew();
        internal static bool AdaptiveWarmup { get; set; } = true;
        internal static bool RuntimeOptimizations { get; set; }
        internal static Func<bool> BackgroundAvailable { get; set; }
        internal static Action<double> BackgroundSpent { get; set; }
        internal static int PendingViews => work.PendingCount;
        internal static long RestoredViews => warmed;
        internal static long FailedViews => failed;
        internal static long RetrySkips { get; private set; }
        internal static long BudgetedViews { get; private set; }
        internal static bool PrepareScopeChange() => Flush("preset");

        internal static void AppendPending(List<(string Blueprint, int Level, string State, string Reason)> result)
        {
            double now = clock.Elapsed.TotalSeconds;
            foreach (var unit in work.Snapshot())
                result.Add(NpcDiagnostics.Describe(unit, "view_deferred",
                    !work.Ready(unit, now, false) ? "retry" : barrier ? "budget" : "proximity"));
        }

        private sealed class SpawnScope
        {
            internal BlueprintUnit Blueprint;
            internal bool Eligible, Chosen;
            internal SpawnScope Parent;
            internal UnitEntityData Created;
        }
        [ThreadStatic] private static SpawnScope spawn;

        public static bool Load(UnityModManager.ModEntry modEntry)
        {
            if (!Initialize(modEntry, Id)) return false;
            entry.OnToggle = Toggle;
            entry.OnUnload = Unload;
            entry.OnUpdate = Update;
            entry.OnGUI = GUI;
            entry.OnSaveGUI = e => settings.Save(e);
            return true;
        }

        internal static bool Initialize(UnityModManager.ModEntry modEntry, string owner, Settings providedSettings = null, string logPrefix = "")
        {
            entry = modEntry;
            patchOwner = owner;
            try
            {
                if (!GameCompatibility.Matches(typeof(UnitEntityData).Assembly.Location))
                    throw new InvalidOperationException("Unsupported Assembly-CSharp hash");
                if (dummyFlag?.FieldType != typeof(bool) || sleepExtra?.FieldType != typeof(bool) || interactions == null ||
                    phBlueprint == null || phIsInGame == null || phIsFinallyDead == null || phIsOptimizedHide == null ||
                    phVendorTable == null || phFaction == null || phDollData == null || phRagdoll == null || phDismemberment == null ||
                    phRoaming == null)
                    throw new InvalidOperationException("Unsupported dummy/spawner/interaction/placeholder fields");
                try
                {
                    Type dxtType = AccessTools.TypeByName("Owlcat.Runtime.Visual.Dxt.DxtCompressorService");
                    dxtGetInstance = dxtType == null ? null : typeof(Services).GetMethod("GetInstance", Type.EmptyTypes)?.MakeGenericMethod(dxtType);
                    dxtRequestsProp = dxtType == null ? null : AccessTools.Property(dxtType, "RequestsCount");
                }
                catch { dxtGetInstance = null; dxtRequestsProp = null; }
                dxtCount = BindRequestCount(dxtGetInstance, dxtRequestsProp);
                settings = providedSettings ?? UnityModManager.ModSettings.Load<Settings>(entry);
                if (float.IsNaN(settings.PrewarmRadius) || float.IsInfinity(settings.PrewarmRadius)) settings.PrewarmRadius = 45;
                settings.PrewarmRadius = Mathf.Clamp(settings.PrewarmRadius, 25, 100);
                string folder = Path.Combine(entry.Path, "Logs");
                Directory.CreateDirectory(folder);
                csv = new BoundedCsv(Path.Combine(folder, logPrefix + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".csv"),
                    2 * 1024 * 1024, "elapsed_s", "event", "pending", "deferred_total", "warmed_total", "failures", "capacity_skips",
                    "create_calls", "create_total_ms", "spawn_calls", "spawn_total_ms", "profile_only", "barrier");
                harmony = new Harmony(patchOwner);
                Install();
                enabled = true;
                Log("enabled_next_drezen_load");
                return true;
            }
            catch (Exception ex)
            {
                harmony?.UnpatchAll(patchOwner); csv?.Dispose(); enabled = false;
                entry.Logger.LogException(ex); return false;
            }
        }

        private static void Patch(MethodBase method, string prefix = null, string postfix = null, string finalizer = null, string transpiler = null)
        {
            if (method == null) throw new MissingMethodException("Required compatibility hook missing");
            HarmonyMethod H(string name) => name == null ? null : new HarmonyMethod(typeof(Main), name) { priority = Priority.Last };
            harmony.Patch(method, H(prefix), H(postfix), H(transpiler), H(finalizer));
        }

        private static void Install()
        {
            createPatched = spawnPatched = false;
            afterSceneIteratorType = FindAfterSceneIteratorType() ??
                throw new MissingMethodException("Kingmaker.Game+<AfterSceneLoaderFinishedArea>d__*");
            Patch(AccessTools.Method(typeof(UnitEntityData), "CreateView"), prefix: nameof(TimeStart), finalizer: nameof(CreateEnd), transpiler: nameof(CreateRewrite));
            Patch(AccessTools.Method(typeof(EntityCreationController), "SpawnUnit", new[] { typeof(BlueprintUnit), typeof(Vector3), typeof(Quaternion), typeof(SceneEntitiesState), typeof(string) }),
                prefix: nameof(TimeStart), finalizer: nameof(SpawnEnd), transpiler: nameof(SpawnRewrite));
            if (!createPatched || !spawnPatched) throw new InvalidOperationException("Resource request IL did not match; no deferral installed");
            Patch(AccessTools.Method(typeof(SceneLoader), "LoadAreaCoroutine"), postfix: nameof(BeginArea));
            Patch(AccessTools.Method(typeof(UnitSpawner), "SpawnUnit"), prefix: nameof(EnterSpawner), finalizer: nameof(ExitSpawner));
            Patch(AccessTools.Method(typeof(UnitPlaceholderEntityData), "BecomeUnit", Type.EmptyTypes), prefix: nameof(EnterPlaceholder), finalizer: nameof(ExitPlaceholder));
            Patch(AccessTools.Constructor(typeof(UnitEntityData), new[] { typeof(UnitEntityView) }), postfix: nameof(Constructed));
            Patch(AccessTools.Method(typeof(UnitEntityData), "UpdateHasDummyView"), prefix: nameof(KeepDeferred));
            Patch(AccessTools.Method(typeof(UnitEvaluator), "HandleGetValue"), prefix: nameof(Evaluated));
            Patch(AccessTools.Method(typeof(Evaluator<UnitEntityData>), "TryGetValue"), postfix: nameof(TryEvaluated));
            Patch(AccessTools.Method(typeof(CutsceneControlledUnit), "MarkUnit"), prefix: nameof(ActorNeeded));
            Patch(AccessTools.Method(typeof(CommandEquipItemsTemporally), "OnTurnOn", new[] { typeof(CutscenePlayerData) }), prefix: nameof(CutsceneEquipNeeded));
            Patch(AccessTools.Method(typeof(CommandEquipItemsTemporally), "OnTurnOff", new[] { typeof(CutscenePlayerData) }), prefix: nameof(CutsceneEquipNeeded));
            Patch(AccessTools.Method(typeof(CommandCrossfadeToIdle), "OnRun", new[] { typeof(CutscenePlayerData), typeof(bool) }), prefix: nameof(CutsceneCrossfadeNeeded));
            Patch(AccessTools.Method(typeof(CutscenePlayerData), "Start"), postfix: nameof(CutsceneStarted));
            Patch(AccessTools.Method(typeof(DialogController), "StartDialog"), prefix: nameof(ScriptBarrier));
            Patch(AccessTools.Method(typeof(Game), "StartMode"), prefix: nameof(ModeStarting));
            Patch(AccessTools.Method(typeof(UnitEntityData), "JoinCombat"), prefix: nameof(CombatantNeeded));
            Patch(AccessTools.Method(typeof(Player), "UpdateIsInCombat"), prefix: nameof(CombatUpdating), postfix: nameof(CombatUpdated));
            foreach (Type command in new[] { typeof(UnitAttack), typeof(UnitUseAbility), typeof(UnitAttackOfOpportunity), typeof(UnitCustomFreeAttackBase) })
                Patch(AccessTools.DeclaredMethod(command, "Init", new[] { typeof(UnitEntityData) }), prefix: nameof(CombatCommandNeeded));
            Patch(AccessTools.Method(typeof(Player), "SetChapter"), prefix: nameof(ChapterChanging));
            Patch(AccessTools.Method(typeof(UnitCommand), "Init"), prefix: nameof(CommandNeeded));
            Patch(AccessTools.Method(typeof(UnitCommand), "Start"), prefix: nameof(CommandStarting));
            Patch(AccessTools.Method(typeof(LoadingProcess), "StartLoadingProcessInternal",
                new[] { typeof(IEnumerator), typeof(Action), typeof(LoadingProcessTag), typeof(Func<IDisposable>) }), prefix: nameof(WrapLoadingProcess));
            Patch(AccessTools.Method(typeof(Game), "DisposeState"), prefix: nameof(ResetSession));
        }

        internal static Type FindAfterSceneIteratorType() => FindIteratorType(typeof(Game), "<AfterSceneLoaderFinishedArea>");
        private static Type FindIteratorType(Type owner, string prefix)
        {
            foreach (Type nested in owner.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (nested.Name.StartsWith(prefix, StringComparison.Ordinal) &&
                    typeof(IEnumerator).IsAssignableFrom(nested))
                    return nested;
            }
            return null;
        }

        internal static bool IsAfterSceneLoaderProcess(Type type)
            => type != null && (afterSceneIteratorType ?? FindAfterSceneIteratorType()) == type;

        internal static MethodInfo Request => AccessTools.Method(typeof(BundledResourceHandle<UnitEntityView>), "Request");
        public static IEnumerable<CodeInstruction> CreateRewrite(IEnumerable<CodeInstruction> input)
        {
            var output = ResourceRewriter.Rewrite(input, Request, AccessTools.Method(typeof(Main), nameof(ChooseViewAsset)), false, out createPatched);
            if (!createPatched) { barrier = true; entry?.Logger.Log("CreateView shape mismatch: original IL preserved"); }
            return output;
        }
        public static IEnumerable<CodeInstruction> SpawnRewrite(IEnumerable<CodeInstruction> input)
        {
            var output = ResourceRewriter.Rewrite(input, Request, AccessTools.Method(typeof(Main), nameof(ChooseSpawnAsset)), true, out spawnPatched);
            if (!spawnPatched) { barrier = true; entry?.Logger.Log("SpawnUnit shape mismatch: original IL preserved"); }
            return output;
        }
        public static void TimeStart(out long __state) => __state = Stopwatch.GetTimestamp();
        public static void CreateEnd(long __state) { createCalls++; createTicks += Stopwatch.GetTimestamp() - __state; }
        public static void SpawnEnd(long __state) { spawnCalls++; spawnTicks += Stopwatch.GetTimestamp() - __state; }

        private static bool Loading => LoadingProcess.Instance != null && LoadingProcess.Instance.IsLoadingInProcess;
        private static bool AreaChapterOk(int chapter) => settings.AllPeacefulAreas || Policy.KnownChapter(chapter);
        private static bool CanDefer => enabled && session && !barrier && !settings.ProfileOnly && bypass == 0 && Loading &&
            Game.Instance?.Player != null && AreaChapterOk(Game.Instance.Player.Chapter) && !Game.Instance.Player.IsInCombat &&
            BuildModeUtility.Data?.DisableUnitOptimization != true;
        internal static bool IsDrezen(BlueprintGuid? area) => RuntimeOptimizations
            ? area == drezen : string.Equals(area?.ToString(), Policy.AreaId, StringComparison.OrdinalIgnoreCase);
        private static string Dummy => BlueprintRoot.Instance.OptimizationDummyUnit.AssetId;

        public static void BeginArea(BlueprintArea area, IEnumerator<object> __result)
        {
            if (!enabled) return;
            if (!RuntimeOptimizations || sceneIteratorType == null) { StartArea(area); return; }
            // SaveManager disposes the old state after registration. Only the exact queued iterator may start a session.
            if (session || work.MayHavePending) ResetSession();
            if (area != null && __result?.GetType() == sceneIteratorType && !queuedAreas.TryGetValue(__result, out _))
                queuedAreas.Add(__result, new QueuedArea { Area = area, FromSave = Game.HasInstance && Game.Instance.IsLoadingSave });
        }
        private static void StartArea(BlueprintArea area, bool fromSave = false)
        {
            ResetSession();
            int starting = generation;
            try
            {
                int chapter = Game.Instance?.Player?.Chapter ?? 0;
                bool allowed = area != null && Policy.AllowedArea(area.AssetGuid.ToString(), area.HideParty, chapter, settings.AllPeacefulAreas);
                if (starting != generation || !enabled) return;
                session = allowed;
                restoringSave = allowed && fromSave;
                barrier = false; nextScan = 0; nextRetry = 0; nextBackground = 0;
                Log(session ? ("begin_session:" + (area.name ?? area.AssetGuid.ToString())) : "begin_other_area");
            }
            catch (Exception ex) { if (starting == generation) Fault("start_area", ex); }
        }
        public static void ResetSession() { session = restoringSave = false; barrier = true; generation++; work = new WeakWorkSet<UnitEntityData>(Capacity); }

        private static bool ContainsFaction(ReferenceArrayProxy<BlueprintFaction, BlueprintFactionReference> factions, BlueprintFaction target)
        {
            for (int i = 0; i < factions.Length; i++)
                if (ReferenceEquals(factions[i], target)) return true;
            return false;
        }

        internal static bool IsBlueprintNonHostile(BlueprintUnit bp, BlueprintFaction factionOverride)
        {
            if (bp == null) return false;
            BlueprintFaction fac = factionOverride ?? bp.Faction;
            BlueprintFaction playerFac = Game.Instance?.BlueprintRoot?.PlayerFaction;
            bool hasFac = fac != null;
            bool attacksPlayer = playerFac != null && hasFac && ContainsFaction(fac.AttackFactions, playerFac);
            var overrides = bp.FactionOverrides;
            bool unitAttacksPlayer = playerFac != null && overrides != null &&
                ContainsFaction(overrides.AttackFactionsToAdd, playerFac) && !ContainsFaction(overrides.AttackFactionsToRemove, playerFac);
            return Policy.IsNonHostileFaction(
                hasFac,
                hasFac && fac.IsDirectlyControllable,
                playerFac != null && ReferenceEquals(fac, playerFac),
                hasFac && fac.AlwaysEnemy,
                hasFac && fac.EnemyForEveryone,
                attacksPlayer,
                unitAttacksPlayer);
        }

        private static bool Safe(UnitEntityData unit, bool requireExtra = true)
        {
            if (unit == null || unit.IsDisposed || unit.Destroyed || unit.DestroyMark || unit.HoldingState == null ||
                unit.HoldingState == Game.Instance.Player.CrossSceneState || !unit.IsInGame || unit.IsPlayerFaction ||
                unit.IsDirectlyControllable || unit.IsInCombat || unit.State.IsDead || unit.State.IsFinallyDead ||
                (bool)unit.Sleepless || HasBlockingCutscene(unit) ||
                unit.Get<UnitPartCompanion>() != null || unit.Get<UnitPartPet>() != null || unit.Get<UnitPartPetMaster>() != null ||
                unit.Get<UnitPartDollData>() != null || unit.GetActivePolymorph().Component != null ||
                unit.SavedRagdoll != null || unit.SavedDismemberment != null || unit.Get<UnitPartRoaming>() != null || !unit.Commands.Empty)
                return false;
            if (!Policy.AllowedBlueprint(unit.Blueprint, unit.Faction, settings.AllNonPartyNpcs) ||
                unit.Descriptor.IsEssentialForGame || unit.Get<UnitPartVendor>() != null ||
                !IsBlueprintNonHostile(unit.Blueprint, unit.Faction) || unit.IsPlayersEnemy)
                return false;
            BlueprintFaction playerFac = Game.Instance?.BlueprintRoot?.PlayerFaction;
            if (playerFac != null && unit.AttackFactions.Contains(playerFac)) return false;
            if (!settings.AllNonPartyNpcs && unit.AttackFactions.GetEnumerator().MoveNext()) return false;
            if (settings.AllPeacefulAreas) return unit.Get<UnitPartOptimizeWhenHidden>() != null;
            if (!IsDrezen(Game.Instance?.CurrentlyLoadedArea?.AssetGuid)) return false;
            if (settings.AllNonPartyNpcs) return true;
            if (requireExtra && !unit.IsExtra) return false;
            var part = unit.Get<UnitPartInteractions>();
            return part == null || ((ICollection)interactions.GetValue(part)).Count == 0;
        }

        public static string ChooseViewAsset(string original, UnitEntityData unit)
        {
            try
            {
                if (!CanDefer || original == Dummy || work.Seen(unit) || !Safe(unit)) return original;
                if (!work.Add(unit)) { capacitySkips++; return original; }
                deferred++; NpcDiagnostics.Record(unit, "view_deferred", "create_view");
                return Dummy;
            }
            catch (Exception ex) { Fault("select_view", ex); return original; }
        }

        public static void EnterSpawner(UnitSpawner __instance, out object __state)
        {
            var scope = new SpawnScope { Parent = spawn };
            __state = scope;
            spawn = scope;
            try
            {
                if (!CanDefer) return;
                scope.Blueprint = __instance.Blueprint;
                if (!Policy.AllowedBlueprint(scope.Blueprint, null, settings.AllNonPartyNpcs) ||
                    scope.Blueprint.IsCompanion || !IsBlueprintNonHostile(scope.Blueprint, null)) return;
                var optimization = __instance.GetComponent<SpawnerOptimizedUnit>();
                if (!settings.AllNonPartyNpcs && (optimization == null || !(bool)sleepExtra.GetValue(optimization))) return;
                scope.Eligible = settings.AllPeacefulAreas
                    ? optimization != null && optimization.SimplifyWhenHidden
                    : IsDrezen(Game.Instance?.CurrentlyLoadedArea?.AssetGuid);
            }
            catch (Exception ex) { Fault("spawner_guard", ex); }
        }
        public static void ExitSpawner(object __state) => PopSpawnScope(__state);

        public static void EnterPlaceholder(UnitPlaceholderEntityData __instance, out object __state)
        {
            var scope = new SpawnScope { Parent = spawn };
            __state = scope;
            spawn = scope;
            try
            {
                if (!CanDefer || !settings.DeferPlaceholders || __instance == null) return;
                BlueprintUnit bp = phBlueprint.GetValue(__instance) as BlueprintUnit;
                BlueprintFaction facOverride = phFaction.GetValue(__instance) as BlueprintFaction;
                bool isDrezen = IsDrezen(Game.Instance?.CurrentlyLoadedArea?.AssetGuid);
                scope.Blueprint = bp;
                scope.Eligible = Policy.EligiblePlaceholderView(
                    settings.DeferPlaceholders,
                    settings.AllPeacefulAreas,
                    isDrezen,
                    (bool)phIsInGame.GetValue(__instance),
                    (bool)phIsFinallyDead.GetValue(__instance),
                    (bool)phIsOptimizedHide.GetValue(__instance),
                    phVendorTable.GetValue(__instance) != null,
                    phDollData.GetValue(__instance) != null,
                    phRagdoll.GetValue(__instance) != null,
                    phDismemberment.GetValue(__instance) != null,
                    Policy.AllowedBlueprint(bp, facOverride, settings.AllNonPartyNpcs),
                    bp?.IsCompanion == true,
                    IsBlueprintNonHostile(bp, facOverride),
                    phRoaming.GetValue(__instance) != null);
            }
            catch (Exception ex) { Fault("placeholder_guard", ex); }
        }
        public static void ExitPlaceholder(object __state) => PopSpawnScope(__state);

        private static void PopSpawnScope(object __state)
        {
            var scope = (SpawnScope)__state;
            spawn = scope.Parent;
            // IsExtra is applied by the spawner's later OnSpawn initializer. Keep only provisionally until warmup.
            if (scope.Created != null && !work.Contains(scope.Created)) Warm(scope.Created, "capacity_fallback", true);
        }
        public static string ChooseSpawnAsset(string original, BlueprintUnit blueprint, Vector3 position, SceneEntitiesState state)
        {
            try
            {
                if (!CanDefer || spawn == null || !spawn.Eligible || spawn.Blueprint != blueprint || spawn.Chosen ||
                    original == Dummy || state == Game.Instance.Player.CrossSceneState || UnitSpawningData.Current?.Doll != null ||
                    UnitSpawningData.Current?.SpawnHidden == true) return original;
                // Reserve capacity before creating a dummy whose normal serialized flag will be neutralized.
                if (!work.HasCapacity) { capacitySkips++; return original; }
                spawn.Chosen = true;
                return Dummy;
            }
            catch (Exception ex) { Fault("select_spawn", ex); return original; }
        }
        public static void Constructed(UnitEntityData __instance, UnitEntityView view)
        {
            try
            {
                if (spawn?.Chosen != true || spawn.Created != null || !view.IsOptimizationDummy || __instance.Blueprint != spawn.Blueprint) return;
                spawn.Created = __instance;
                // The original constructor sets this to true for its native dummy. Our temporary choice must not persist.
                dummyFlag.SetValue(__instance, false);
                if (work.Add(__instance))
                {
                    deferred++;
                    NpcDiagnostics.Record(__instance, "view_deferred", "spawn");
                }
                else { capacitySkips++; barrier = true; }
            }
            catch (Exception ex) { Fault("constructor", ex); }
        }

        private static bool IsCutsceneBlocking(CutscenePlayerData data) =>
            Policy.ShouldCutsceneRequireActor(
                settings.DeferPlaceholders,
                data != null,
                data?.Cutscene != null,
                data?.LockControls == true,
                data?.Exclusive == true,
                data?.Cutscene?.IsBackground == true);

        private static bool HasBlockingCutscene(UnitEntityData unit)
        {
            if (unit?.CutsceneControlledUnit == null) return false;
            if (!settings.DeferPlaceholders) return true;
            CutscenePlayerView player = CutsceneControlledUnit.GetControllingPlayer(unit);
            if (player == null) return false;
            return IsCutsceneBlocking(player.PlayerData);
        }

        private static bool ShouldRestoreOnEvaluate()
        {
            if (!work.MayHavePending) return false;
            CutscenePlayerData active = ContextData<NamedParametersContext.ContextData>.Current?.Context?.Cutscene;
            bool inCutscene = active != null;
            bool cutsceneBlocks = inCutscene && IsCutsceneBlocking(active);
            return Policy.ShouldEvaluatorForceRestore(settings.DeferPlaceholders, Loading, inCutscene, cutsceneBlocks);
        }

        public static bool KeepDeferred(UnitEntityData __instance) => !work.Contains(__instance);
        public static void Evaluated(UnitEntityData value)
        {
            if (ShouldRestoreOnEvaluate()) Require(value, "script_evaluator");
        }
        public static void TryEvaluated(bool __result, UnitEntityData value)
        {
            if (__result && ShouldRestoreOnEvaluate()) Require(value, "try_evaluator");
        }
        public static void ActorNeeded(UnitEntityData unit, CutscenePlayerView player)
        {
            if (!settings.DeferPlaceholders || player == null || IsCutsceneBlocking(player.PlayerData))
                Require(unit, "cutscene_actor");
        }
        public static void CutsceneEquipNeeded(CommandEquipItemsTemporally __instance)
        {
            if (__instance?.Unit != null && __instance.Unit.TryGetValue(out UnitEntityData unit))
                Require(unit, "cutscene_equip");
        }
        public static void CutsceneCrossfadeNeeded(CommandCrossfadeToIdle __instance)
        {
            if (__instance?.Unit != null && __instance.Unit.TryGetValue(out UnitEntityData unit))
                Require(unit, "cutscene_crossfade");
        }
        public static void CommandNeeded(UnitEntityData executor) => Require(executor, "command_init");
        public static void CommandStarting(UnitCommand __instance) => Require(__instance.Executor, "command_start");
        public static void CombatantNeeded(UnitEntityData __instance) => Require(__instance, "join_combat");
        public static void CombatCommandNeeded(UnitCommand __instance, UnitEntityData executor)
        {
            if (!work.MayHavePending) return;
            Require(executor, "combat_command");
            try
            {
                UnitEntityData target = __instance.TargetUnit;
                if (!ReferenceEquals(target, executor)) Require(target, "combat_target");
            }
            catch (Exception ex) { Fault("combat_target", ex); }
        }
        public static void CombatUpdating(Player __instance, out bool __state) => __state = __instance.IsInCombat;
        public static void CombatUpdated(Player __instance, bool __state)
        {
            if (__state || !__instance.IsInCombat || !enabled || !session) return;
            barrier = true;
            if (!work.MayHavePending) return;
            var distant = CaptureDistantCivilian();
            foreach (var unit in work.Snapshot())
                if (!distant(unit)) Require(unit, "player_combat");
        }
        public static void ChapterChanging(int chapter) { if (!AreaChapterOk(chapter)) ScriptBarrier(); }
        public static void CutsceneStarted(CutscenePlayerData __instance)
        {
            if (!enabled || !session) return;
            if (Policy.ShouldCutsceneTripBarrier(
                __instance != null,
                __instance?.Cutscene != null,
                __instance?.LockControls == true,
                __instance?.Exclusive == true,
                __instance?.Cutscene?.IsBackground == true))
                ScriptBarrier();
        }
        public static void ScriptBarrier() { if (enabled && session) { barrier = true; Flush("script_barrier"); } }
        public static void ModeStarting(GameModeType type)
        {
            if (type == GameModeType.Cutscene || type == GameModeType.Dialog) ScriptBarrier();
        }
        private static bool Require(UnitEntityData unit, string reason)
        {
            if (bypass != 0 || unit == null || !work.Contains(unit)) return true;
            if (!work.Ready(unit, clock.Elapsed.TotalSeconds, true)) { RetrySkips++; return false; }
            return Warm(unit, reason, urgent: true);
        }

        private static bool Warm(UnitEntityData unit, string reason, bool force = false, bool urgent = false)
        {
            if (!force && !work.Contains(unit)) return true;
            if (unit.IsDisposed || unit.Destroyed || unit.DestroyMark)
            { work.Complete(unit); return true; }
            // Resource selection runs before the new view is attached. Never lose ownership in a reentrant callback.
            if (unit.View == null) return false;
            if (!unit.View.IsOptimizationDummy) { work.Complete(unit); return true; }
            var old = unit.View;
            UnitEntityView replacement = null;
            bypass++;
            try
            {
                replacement = unit.CreateView();
                if (replacement == null || replacement.IsOptimizationDummy)
                    throw new InvalidOperationException("Full model unavailable; original dummy retained");
                replacement.Blueprint = unit.Blueprint;
                replacement.UniqueId = unit.UniqueId;
                replacement.transform.SetParent(old.transform.parent, true);
                replacement.transform.position = unit.Position;
                replacement.transform.rotation = old.transform.rotation;
                unit.AttachToViewOnLoad(replacement);
                if (unit.View != replacement) throw new InvalidOperationException("Full view attachment failed");
                if (replacement.AnimationManager != null)
                {
                    replacement.AnimationManager.Tick();
                    replacement.AnimationManager.UpdateTime(0.1f);
                }
                if (replacement.Fader != null) replacement.SetVisible(replacement.IsVisible, true);
                UnityEngine.Object.Destroy(old.gameObject);
                work.Complete(unit); warmed++; Log(reason);
                NpcDiagnostics.Record(unit, "view_restored", reason);
                return true;
            }
            catch (Exception ex)
            {
                if (unit.View != old)
                {
                    try { unit.AttachToViewOnLoad(old); } catch (Exception rollback) { entry.Logger.LogException(rollback); }
                }
                if (replacement != null && replacement != old && unit.View != replacement) UnityEngine.Object.Destroy(replacement.gameObject);
                work.Failed(unit, clock.Elapsed.TotalSeconds, urgent);
                NpcDiagnostics.Record(unit, "view_failed", reason);
                Fault("restore", ex); return false;
            }
            finally { bypass--; }
        }
        private static bool Flush(string reason)
        {
            if (!work.MayHavePending) return true;
            bool success = true;
            foreach (var unit in work.Snapshot())
            {
                success &= reason == "script_barrier" ? Require(unit, reason) : Warm(unit, reason);
            }
            return success;
        }

        // Capture once per combat transition. Unknown visibility or faction requires immediate restoration.
        internal static Predicate<UnitEntityData> CaptureDistantCivilian()
        {
            try
            {
                Camera camera = Game.Instance?.UI?.GetCameraRig()?.Camera;
                if (camera == null) return _ => false;
                var party = new List<Vector3>();
                CollectAnchors(party);
                if (party.Count == 0) return _ => false;
                return unit =>
                {
                    try
                    {
                        if (unit.IsDisposed || unit.Destroyed || unit.DestroyMark || unit.HoldingState == null ||
                            !unit.IsInGame || unit.IsInCombat || unit.CutsceneControlledUnit != null ||
                            unit.IsPlayerFaction || unit.IsDirectlyControllable || unit.IsPlayersEnemy ||
                            unit.State.IsDead || unit.State.IsFinallyDead || !unit.State.IsConscious || !unit.Commands.Empty ||
                            unit.Descriptor.IsEssentialForGame || unit.Get<UnitPartVendor>() != null ||
                            unit.Get<UnitPartCompanion>() != null || unit.Get<UnitPartPet>() != null ||
                            unit.Faction == null || !Policy.IsCivilianFaction(unit.Blueprint, unit.Faction) ||
                            unit.AttackFactions.GetEnumerator().MoveNext()) return false;
                        var group = unit.Group;
                        if (group == null || group.IsInCombat || group.AttackFactions.Count != 0) return false;
                        var position = unit.Position;
                        var point = camera.WorldToViewportPoint(position + Vector3.up);
                        return !Policy.NeedsFull(true, true, true, InCamera(point),
                            DistanceSquared(party, position), settings?.PrewarmRadius ?? 45);
                    }
                    catch { return false; }
                };
            }
            catch { return _ => false; }
        }

        private static void CollectAnchors(List<Vector3> party)
        {
            party.Clear();
            foreach (var u in Game.Instance.State.Units.All)
                if (u.IsDirectlyControllable && u.IsInGame && !u.IsDisposed) party.Add(u.Position);
        }

        private static double DistanceSquared(List<Vector3> party, Vector3 position)
        {
            double distance = double.PositiveInfinity;
            foreach (var anchor in party)
            {
                var delta = anchor - position;
                distance = Math.Min(distance, delta.x * delta.x + delta.z * delta.z);
            }
            return distance;
        }

        private static bool InCamera(Vector3 point) =>
            float.IsNaN(point.x) || float.IsNaN(point.y) || float.IsNaN(point.z) ||
            float.IsInfinity(point.x) || float.IsInfinity(point.y) || float.IsInfinity(point.z) ||
            (point.z > 0 && point.x >= -0.4 && point.x <= 1.4 && point.y >= -0.4 && point.y <= 1.4);

        private static bool UnderMemoryPressure()
        {
            if (!AdaptiveWarmup) return false;
            double now = clock.Elapsed.TotalSeconds;
            if (now < nextMemorySample) return memoryPressure;
            nextMemorySample = now + 1;
            try { memoryPressure = ReadPressure(); }
            catch { memoryPressure = false; }
            return memoryPressure;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static bool ReadPressure() => Policy.MemoryPressure(SystemInfo.systemMemorySize,
            UnityEngine.Profiling.Profiler.GetTotalReservedMemoryLong());

        internal static double BackgroundDelay(float frameDt) => Policy.BudgetDelay(AdaptiveWarmup, frameDt, UnderMemoryPressure());

        public static void WrapLoadingProcess(ref IEnumerator process)
        {
            if (!enabled || process == null) return;
            if (process.GetType() == sceneIteratorType && queuedAreas.TryGetValue(process, out var queued))
            {
                queuedAreas.Remove(process);
                StartArea(queued.Area, queued.FromSave);
                return;
            }
            if (!IsAfterSceneLoaderProcess(process.GetType())) return;
            if (!session)
            {
                Log("after_scene_passthrough");
                return;
            }
            Log("after_scene_wrapped");
            process = FinishWithWarmup(process, generation);
        }
        internal static string ActiveSpawner(CutscenePlayerTrackData track)
        {
            if (track?.IsPlaying != true) return null;
            var command = track.Command;
            object actor = command is CommandUnitPlayCutsceneAnimation ? animationUnit?.GetValue(command) :
                (command as CommandSetCombatMode)?.Target;
            return actor is UnitFromSpawner unit && actor.GetType() == typeof(UnitFromSpawner) ? unit.Spawner?.UniqueId : null;
        }

        private static Queue<string> RestoringActors()
        {
            var actors = new Queue<string>();
            try
            {
                // Only inspect active commands. Running an evaluator here could execute another mod's script.
                foreach (var scene in Game.Instance.State.Cutscenes)
                {
                    if (scene.IsFinished || scene.IsQueued || scene.Paused) continue;
                    foreach (var gate in scene.ActivatedGates)
                        foreach (var track in gate.StartedTracks)
                        {
                            var id = ActiveSpawner(track);
                            if (!string.IsNullOrEmpty(id)) actors.Enqueue(id);
                        }
                }
            }
            catch (Exception ex) { entry?.Logger.Log("Actor prewarm skipped: " + ex.Message); }
            return actors;
        }

        private static bool WarmActor(Queue<string> actors)
        {
            while (actors.Count > 0)
            {
                var spawnerId = actors.Dequeue();
                var entities = EntityService.Instance;
                if (entities == null) return false;
                var spawner = entities.GetEntity<UnitSpawnerBase.MyData>(spawnerId);
                var id = spawner?.SpawnedUnit.UniqueId;
                if (string.IsNullOrEmpty(id)) continue;
                var unit = entities.GetEntity<UnitEntityData>(id);
                if (unit != null && work.Ready(unit, clock.Elapsed.TotalSeconds, false) && Warm(unit, "loading_actor")) return true;
            }
            return false;
        }

        private static IEnumerator FinishWithWarmup(IEnumerator original, int startedGeneration)
        {
            Queue<string> actors = null;
            // All party placement and camera setup have finished; warm nearby models under the loading screen.
            return WarmupSequence.Append(original, () => enabled && session && startedGeneration == generation,
                () =>
                {
                    try
                    {
                        long startTicks = Stopwatch.GetTimestamp();
                        double delay = BackgroundDelay(Time.unscaledDeltaTime);
                        long budgetTicks = Stopwatch.Frequency * (delay > Policy.IngameCooldownSeconds ? 5 : 12) / 1000;
                        int count = 0;
                        if (RuntimeOptimizations && restoringSave && settings.DeferPlaceholders && work.MayHavePending)
                            actors ??= RestoringActors();
                        while (count < 16 && startedGeneration == generation && enabled && session)
                        {
                            if (!(RuntimeOptimizations && actors != null && WarmActor(actors)) &&
                                WarmOne(true, false, true, out _) == Policy.WarmKind.None) break;
                            count++;
                            if (Stopwatch.GetTimestamp() - startTicks >= budgetTicks) break;
                        }
                        return count > 0;
                    }
                    catch (Exception ex) { Fault("loading_warmup", ex); return false; }
                }, () => Log("loading_warmup_finished"));
        }

        internal static Func<int> BindRequestCount(MethodInfo getInstance, PropertyInfo requests)
        {
            if (getInstance == null || requests?.PropertyType != typeof(int)) return null;
            try
            {
                return (Func<int>)typeof(Main).GetMethod(nameof(CreateReader), BindingFlags.NonPublic | BindingFlags.Static)
                    .MakeGenericMethod(getInstance.ReturnType).Invoke(null, new object[] { getInstance, requests.GetGetMethod() });
            }
            catch { return null; }
        }

        private static Func<int> CreateReader<T>(MethodInfo getInstance, MethodInfo getter) where T : class
        {
            var resolve = (Func<T>)getInstance.CreateDelegate(typeof(Func<T>));
            var count = (Func<T, int>)getter.CreateDelegate(typeof(Func<T, int>));
            return () =>
            {
                var service = resolve();
                return service == null ? 0 : count(service);
            };
        }

        private static void GetPendingAtlasCounts(out int atlasPending, out int dxtPending)
        {
            atlasPending = 0;
            dxtPending = 0;
            try
            {
                CharacterAtlasService atlas = Services.GetInstance<CharacterAtlasService>();
                atlasPending = atlas?.RequestsCount ?? 0;
                if (RuntimeOptimizations && dxtCount != null) dxtPending = dxtCount();
                else if (dxtGetInstance != null && dxtRequestsProp != null)
                {
                    object dxt = dxtGetInstance.Invoke(null, null);
                    if (dxt != null && dxtRequestsProp.GetValue(dxt) is int count) dxtPending = count;
                }
            }
            catch { }
        }

        internal static bool CanWarm(Policy.WarmKind kind, bool loading) =>
            loading || kind != Policy.WarmKind.OffscreenPrewarm || BackgroundAvailable?.Invoke() != false;

        private static Policy.WarmKind WarmOne(bool allowOffscreen, bool allowDistant, bool loading, out bool skippedOffscreen)
        {
            skippedOffscreen = false;
            if (!work.MayHavePending || scanBuffer.Count != 0) return Policy.WarmKind.None;
            try { return ScanAndWarm(allowOffscreen, allowDistant, loading, out skippedOffscreen); }
            finally { scanBuffer.Clear(); scanStates.Clear(); }
        }

        private static Policy.WarmKind ScanAndWarm(bool allowOffscreen, bool allowDistant, bool loading, out bool skippedOffscreen)
        {
            skippedOffscreen = false;
            var current = work;
            bool optimized = RuntimeOptimizations;
            current.Snapshot(scanBuffer, optimized ? scanStates : null);
            if (scanBuffer.Count == 0) return Policy.WarmKind.None;
            var camera = Game.Instance.UI?.GetCameraRig()?.Camera;
            CollectAnchors(anchors);
            double now = clock.Elapsed.TotalSeconds;
            UnitEntityData chosen = null;
            UnitEntityData distant = null;
            Policy.WarmKind chosenKind = Policy.WarmKind.None;
            double best = double.PositiveInfinity;
            for (int i = 0; i < scanBuffer.Count; i++)
            {
                if (current != work) return Policy.WarmKind.None;
                var unit = scanBuffer[i];
                if (unit.IsDisposed || unit.Destroyed || unit.DestroyMark)
                { work.Complete(unit); continue; }
                if (unit.View == null) continue;
                if (!unit.View.IsOptimizationDummy) { work.Complete(unit); continue; }
                if (!(optimized ? scanStates[i].Ready(now, false) : work.Ready(unit, now, false))) { RetrySkips++; continue; }
                if (anchors.Count == 0 || camera == null || !Safe(unit))
                    return Warm(unit, "state_changed") ? Policy.WarmKind.Urgent : Policy.WarmKind.None;
                var position = unit.Position;
                double distance = DistanceSquared(anchors, position);
                if (double.IsNaN(distance) || double.IsInfinity(distance))
                    return Warm(unit, "invalid_distance") ? Policy.WarmKind.Urgent : Policy.WarmKind.None;
                // Only an urgent restore can outrank the first viewport hit. Always recheck safety and distance above.
                if (optimized && chosenKind == Policy.WarmKind.Viewport) continue;
                var point = camera.WorldToViewportPoint(position + Vector3.up);
                bool inCamera = InCamera(point);
                bool inViewport = point.z > 0 && point.x >= -0.05 && point.x <= 1.05 && point.y >= -0.05 && point.y <= 1.05;
                if (Policy.NeedsFull(true, true, true, inCamera, distance, settings.PrewarmRadius))
                {
                    Policy.WarmKind candidateKind = inViewport ? Policy.WarmKind.Viewport : Policy.WarmKind.OffscreenPrewarm;
                    if (candidateKind == Policy.WarmKind.OffscreenPrewarm && !allowOffscreen)
                    {
                        skippedOffscreen = true;
                        continue;
                    }
                    double priority = inViewport ? -2 : inCamera ? -1 : distance;
                    if (chosen == null || priority < best)
                    {
                        chosen = unit;
                        chosenKind = candidateKind;
                        best = priority;
                    }
                }
                else if (allowDistant && distant == null) distant = unit;
            }
            if (current != work || (chosen == null && distant == null)) return Policy.WarmKind.None;
            bool combatBudget = chosen == null;
            if (combatBudget) chosenKind = Policy.WarmKind.OffscreenPrewarm;
            if (!CanWarm(chosenKind, loading))
            {
                skippedOffscreen = true;
                return Policy.WarmKind.None;
            }
            var report = !loading && chosenKind == Policy.WarmKind.OffscreenPrewarm ? BackgroundSpent : null;
            long start = report != null ? Stopwatch.GetTimestamp() : 0;
            bool success = combatBudget ? Warm(distant, "combat_budget") : Warm(chosen, "proximity");
            report?.Invoke((Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency);
            if (!success) return Policy.WarmKind.None;
            if (combatBudget) BudgetedViews++;
            return chosenKind;
        }

        internal static void Update(UnityModManager.ModEntry _, float dt)
        {
            if (!enabled || !session || bypass != 0) return;
            try
            {
                double now = clock.Elapsed.TotalSeconds;
                if (!AreaChapterOk(Game.Instance.Player.Chapter) || Game.Instance.Player.IsInCombat) barrier = true;
                if (now >= nextLog) { nextLog = now + 15; Log("snapshot"); }
                // Initial loading keeps distant views deferred. Scripts above have synchronous escape paths.
                if (!work.MayHavePending || now < nextScan || now < nextRetry || Loading) return;
                float frameDt = Time.unscaledDeltaTime > 0f ? Time.unscaledDeltaTime : dt;
                int atlasPending = 0, dxtPending = 0;
                if (!RuntimeOptimizations || now >= nextBackground) GetPendingAtlasCounts(out atlasPending, out dxtPending);
                bool backpressure = now < nextBackground || Policy.ShouldDeferNonUrgentWarm(frameDt, atlasPending, dxtPending);
                bool allowDistant = barrier && now >= nextBackground && atlasPending <= 0 && dxtPending <= 0;
                Policy.WarmKind warmedKind = WarmOne(!backpressure, allowDistant, false, out bool skippedOffscreen);
                nextScan = now + Policy.NextIngameScanDelay(warmedKind, skippedOffscreen, frameDt);
                if (warmedKind == Policy.WarmKind.OffscreenPrewarm) nextBackground = now + BackgroundDelay(frameDt);
            }
            catch (Exception ex) { Fault("update", ex); nextRetry = clock.Elapsed.TotalSeconds + 2; }
        }
        internal static bool Toggle(UnityModManager.ModEntry _, bool value)
        {
            if (value) { enabled = true; Log("enabled_next_load"); return true; }
            barrier = true;
            if (!Flush("disable")) return false;
            queuedAreas = new ConditionalWeakTable<IEnumerator, QueuedArea>();
            enabled = false; Log("disabled"); return true;
        }
        internal static bool Unload(UnityModManager.ModEntry e)
        {
            if (!Toggle(e, false)) return false;
            afterSceneIteratorType = null;
            dxtGetInstance = null;
            dxtRequestsProp = null;
            dxtCount = null;
            harmony.UnpatchAll(patchOwner); csv?.Dispose(); return true;
        }
        private static bool DetectChinese()
        {
            try
            {
                Locale current = LocalizationManager.CurrentLocale;
                if (current != Locale.Sound) return current == Locale.zhCN;
            }
            catch { }
            try
            {
                Locale? pack = LocalizationManager.CurrentPack?.Locale;
                if (pack.HasValue && pack.Value != Locale.Sound) return pack.Value == Locale.zhCN;
            }
            catch { }
            try
            {
                string ui = CultureInfo.CurrentUICulture?.Name;
                if (!string.IsNullOrEmpty(ui))
                    return ui.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
            }
            catch { }
            try
            {
                SystemLanguage sys = Application.systemLanguage;
                return sys == SystemLanguage.Chinese || sys == SystemLanguage.ChineseSimplified || sys == SystemLanguage.ChineseTraditional;
            }
            catch { }
            return false;
        }

        internal static void DrawProfileOnlyToggle(bool zh)
        {
            if (settings == null) return;
            bool profile = GUILayout.Toggle(
                settings.ProfileOnly,
                zh
                    ? "仅采集 NPC 统计，不延迟模型（关闭替身占位，用于基准对照）"
                    : "Profile only (do not defer NPC models; benchmark baseline)");
            if (profile != settings.ProfileOnly && (!profile || Flush("profile_only")))
                settings.ProfileOnly = profile;
        }

        internal static void DrawOptionsGui(bool zh, bool includeProfileOnly, GUIStyle hintStyle = null, GUIStyle statusStyle = null)
        {
            if (settings == null) return;
            GUIStyle resolvedHint = hintStyle ?? UnityEngine.GUI.skin.label;
            GUIStyle resolvedStatus = statusStyle ?? UnityEngine.GUI.skin.label;

            bool all = GUILayout.Toggle(
                settings.AllNonPartyNpcs,
                zh
                    ? "覆盖符合安全条件的非队友 NPC（关闭则仅限不会参战的和平平民）"
                    : "Include eligible non-party NPCs (turn off for peaceful noncombatants only)");
            if (all != settings.AllNonPartyNpcs && Flush("scope_changed")) settings.AllNonPartyNpcs = all;

            bool placeholders = GUILayout.Toggle(
                settings.DeferPlaceholders,
                zh
                    ? "[实验] 延迟回城/二次加载时的占位 NPC 模型（BecomeUnit）"
                    : "[Experimental] Defer returning placeholder NPC models (BecomeUnit)");
            if (placeholders != settings.DeferPlaceholders && (placeholders || Flush("placeholder_scope"))) settings.DeferPlaceholders = placeholders;

            bool allAreas = GUILayout.Toggle(
                settings.AllPeacefulAreas,
                zh
                    ? "[实验] 推广至所有常规可玩区域（关闭则仅限眷泽城）"
                    : "[Experimental] Generalize to all playable areas (otherwise Drezen only)");
            if (allAreas != settings.AllPeacefulAreas && (allAreas || Flush("area_scope"))) settings.AllPeacefulAreas = allAreas;

            if (includeProfileOnly) DrawProfileOnlyToggle(zh);

            GUILayout.BeginHorizontal();
            GUILayout.Label(
                zh
                    ? $"提前加载半径：{settings.PrewarmRadius:F0} 米"
                    : $"Prewarm radius: {settings.PrewarmRadius:F0} m",
                GUILayout.Width(190f));
            float rawRadius = GUILayout.HorizontalSlider(settings.PrewarmRadius, 25f, 100f, GUILayout.Width(200f));
            float snapped = Mathf.Round(rawRadius);
            if (Math.Abs(snapped - settings.PrewarmRadius) >= 0.5f)
                settings.PrewarmRadius = snapped;
            GUILayout.EndHorizontal();

            GUILayout.Label(
                zh
                    ? $"模型状态：已延迟 {deferred} | 已恢复 {warmed} | 待加载 {work.PendingCount} | 失败 {failed}"
                    : $"Model status: deferred {deferred} | restored {warmed} | pending {work.PendingCount} | failures {failed}",
                resolvedStatus);
            GUILayout.Label(
                zh
                    ? "说明：队友、宠物与特殊模型始终保持原版加载；修改延迟范围将在下次切图生效。"
                    : "Note: Party members, pets, and special models keep native loading; scope changes apply on next area load.",
                resolvedHint);

            if (GUILayout.Button(
                zh
                    ? "立即恢复全部模型（本次切图前暂停延迟）"
                    : "Restore all models now (pause deferring until next area load)",
                GUILayout.ExpandWidth(false)))
            {
                barrier = true;
                Flush("manual_restore");
            }
        }

        internal static void GUI(UnityModManager.ModEntry _)
        {
            DrawOptionsGui(DetectChinese(), includeProfileOnly: true);
        }
        private static void Fault(string reason, Exception ex)
        {
            barrier = true; failed++;
            if (failed <= 20) entry?.Logger.Log(reason + ": " + ex);
            Log("failure_" + reason);
        }
        private static void Log(string reason)
        {
            try
            {
                csv?.Row(clock.Elapsed.TotalSeconds, reason, work.PendingCount, deferred, warmed, failed, capacitySkips,
                    createCalls, createTicks * 1000.0 / Stopwatch.Frequency, spawnCalls, spawnTicks * 1000.0 / Stopwatch.Frequency,
                    settings?.ProfileOnly ?? true, barrier);
                if (reason == "snapshot" || reason == "loading_warmup_finished" || reason.StartsWith("begin_") ||
                    reason.StartsWith("failure_") || reason == "disabled") csv?.Flush();
            }
            catch { try { csv?.Dispose(); } catch { } csv = null; }
        }
    }
}
