using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using Newtonsoft.Json;
using Kingmaker;
using Kingmaker.Blueprints;
using Kingmaker.Blueprints.Area;
using Kingmaker.EntitySystem;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.EntitySystem.Persistence;
using Kingmaker.EntitySystem.Persistence.JsonUtility;
using Kingmaker.Items;
using Kingmaker.Items.Slots;
using Kingmaker.UnitLogic;
using Kingmaker.UnitLogic.Parts;
using Kingmaker.View.Spawners.Components;
using PerformanceImprove.Merchant;
using UnityModManagerNet;

namespace PerformanceImprove.LoadCleanup
{
    /// <summary>
    /// Drops finally-dead non-essential corpses that carry only verified ordinary vendor/common items
    /// (verified via <see cref="ItemProtection.SafeForCorpseCleanup"/>) when leaving a playable area for
    /// the global map, reducing serialized area state size and future revisit load times.
    /// </summary>
    internal static class DeadCorpseCleanup
    {
        internal const string Owner = "PerformanceImprove.LoadCleanup.DeadCorpseCleanup";

        private static Harmony harmony;
        private static UnityModManager.ModEntry entry;
        private static bool installed;

        private static string pendingAreaGuid;
        private static AreaPersistentState armedAreaState;
        private static bool countedArmedArea;
        [ThreadStatic]
        private static bool activeScope;

        private static FieldInfo phBlueprint;
        private static FieldInfo phIsFinallyDead;
        private static FieldInfo phFaction;
        private static FieldInfo phVendorTable;
        private static FieldInfo phDollData;
        private static FieldInfo phInventory;
        private static FieldInfo phBody;

        internal static bool Enabled = false;
        internal static bool RuntimeOn = true;
        internal static long RemovedCorpses;
        internal static long KeptSpecialCorpses;
        internal static long CleanedAreas;
        internal static long Faults;
        internal static Exception LastError;
        internal static bool HasPatch => installed && harmony != null;

        internal static bool ShouldArmWorldMapCleanup(
            bool enabled,
            bool runtimeOn,
            bool isNormalTransition,
            bool fromAreaExists,
            bool fromIsGlobalMap,
            bool toAreaExists,
            bool toIsGlobalMap) =>
            enabled && runtimeOn && isNormalTransition &&
            fromAreaExists && !fromIsGlobalMap &&
            toAreaExists && toIsGlobalMap;

        internal static bool ShouldRemoveDeadCorpse(
            bool isFinallyDead,
            bool isImportantOrParty,
            bool suppressedDecomposition,
            bool immortal,
            bool hasCorpseInteraction,
            bool hasVendorOrDoll,
            bool allLootOrdinary) =>
            isFinallyDead && !isImportantOrParty && !suppressedDecomposition &&
            !immortal && !hasCorpseInteraction && !hasVendorOrDoll && allLootOrdinary;

        internal static bool ShouldActivateAreaUnloadScope(
            bool enabled,
            bool runtimeOn,
            string pendingGuid,
            string stateGuid,
            bool currentlyLoadedAreaCleared,
            bool saveInProgress) =>
            enabled && runtimeOn &&
            currentlyLoadedAreaCleared && !saveInProgress &&
            !string.IsNullOrEmpty(pendingGuid) &&
            string.Equals(stateGuid, pendingGuid, StringComparison.OrdinalIgnoreCase);

        internal static bool BelongsToArea(AreaPersistentState area, SceneEntitiesState sceneState)
        {
            if (area == null || sceneState == null) return false;
            if (ReferenceEquals(area.MainState, sceneState)) return true;
            List<SceneEntitiesState> additional = area.GetAdditionalSceneStates();
            if (additional == null) return false;
            for (int i = 0; i < additional.Count; i++)
            {
                if (ReferenceEquals(additional[i], sceneState)) return true;
            }
            return false;
        }

        internal static bool Initialize(UnityModManager.ModEntry modEntry, bool configuredEnabled)
        {
            entry = modEntry;
            Enabled = configuredEnabled;
            LastError = null;
            if (installed) return true;

            try
            {
                MethodInfo preSave = AccessTools.DeclaredMethod(
                    typeof(AreaPersistentState),
                    "PreSave",
                    Type.EmptyTypes)
                    ?? throw new MissingMethodException(typeof(AreaPersistentState).FullName, "PreSave");

                MethodInfo disposeArea = AccessTools.DeclaredMethod(
                    typeof(AreaPersistentState),
                    "Dispose",
                    Type.EmptyTypes)
                    ?? throw new MissingMethodException(typeof(AreaPersistentState).FullName, "Dispose");

                MethodInfo writeJson = AccessTools.DeclaredMethod(
                    typeof(SceneEntitiesStateConverter),
                    "WriteJson",
                    new[] { typeof(JsonWriter), typeof(object), typeof(JsonSerializer) })
                    ?? throw new MissingMethodException(typeof(SceneEntitiesStateConverter).FullName, "WriteJson");

                MethodInfo shouldSerialize = AccessTools.DeclaredMethod(
                    typeof(SceneEntitiesStateConverter),
                    "ShouldSerialize",
                    new[] { typeof(EntityDataBase) })
                    ?? throw new MissingMethodException(typeof(SceneEntitiesStateConverter).FullName, "ShouldSerialize");

                MethodInfo disposeState = AccessTools.DeclaredMethod(
                    typeof(Game),
                    "DisposeState",
                    Type.EmptyTypes)
                    ?? throw new MissingMethodException(typeof(Game).FullName, "DisposeState");

                phBlueprint = AccessTools.Field(typeof(UnitPlaceholderEntityData), "m_Blueprint")
                    ?? throw new MissingFieldException(typeof(UnitPlaceholderEntityData).FullName, "m_Blueprint");
                phIsFinallyDead = AccessTools.Field(typeof(UnitPlaceholderEntityData), "m_IsFinallyDead")
                    ?? throw new MissingFieldException(typeof(UnitPlaceholderEntityData).FullName, "m_IsFinallyDead");
                phFaction = AccessTools.Field(typeof(UnitPlaceholderEntityData), "m_Faction")
                    ?? throw new MissingFieldException(typeof(UnitPlaceholderEntityData).FullName, "m_Faction");
                phVendorTable = AccessTools.Field(typeof(UnitPlaceholderEntityData), "m_VendorTable")
                    ?? throw new MissingFieldException(typeof(UnitPlaceholderEntityData).FullName, "m_VendorTable");
                phDollData = AccessTools.Field(typeof(UnitPlaceholderEntityData), "m_DollData")
                    ?? throw new MissingFieldException(typeof(UnitPlaceholderEntityData).FullName, "m_DollData");
                phInventory = AccessTools.Field(typeof(UnitPlaceholderEntityData), "m_Inventory")
                    ?? throw new MissingFieldException(typeof(UnitPlaceholderEntityData).FullName, "m_Inventory");
                phBody = AccessTools.Field(typeof(UnitPlaceholderEntityData), "m_Body")
                    ?? throw new MissingFieldException(typeof(UnitPlaceholderEntityData).FullName, "m_Body");

                harmony = new Harmony(Owner);
                harmony.Patch(
                    preSave,
                    postfix: new HarmonyMethod(typeof(DeadCorpseCleanup), nameof(PreSavePostfix)) { priority = Priority.Last });
                harmony.Patch(
                    disposeArea,
                    prefix: new HarmonyMethod(typeof(DeadCorpseCleanup), nameof(DisposePrefix)) { priority = Priority.First });
                harmony.Patch(
                    writeJson,
                    prefix: new HarmonyMethod(typeof(DeadCorpseCleanup), nameof(WriteJsonPrefix)) { priority = Priority.First },
                    finalizer: new HarmonyMethod(typeof(DeadCorpseCleanup), nameof(WriteJsonFinalizer)) { priority = Priority.Last });
                harmony.Patch(
                    shouldSerialize,
                    postfix: new HarmonyMethod(typeof(DeadCorpseCleanup), nameof(ShouldSerializePostfix)) { priority = Priority.Last });
                harmony.Patch(
                    disposeState,
                    prefix: new HarmonyMethod(typeof(DeadCorpseCleanup), nameof(ClearPending)));

                installed = true;
                entry?.Logger?.Log("World-map dead corpse cleanup installed (enabled=" + Enabled + ").");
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
            if (!value) ClearPending();
            return true;
        }

        internal static bool Toggle(bool runtimeOn)
        {
            RuntimeOn = runtimeOn;
            if (!runtimeOn) ClearPending();
            return true;
        }

        internal static void Unload()
        {
            ClearPending();
            activeScope = false;
            installed = false;
            try { harmony?.UnpatchAll(Owner); } catch { }
            harmony = null;
            phBlueprint = null;
            phIsFinallyDead = null;
            phFaction = null;
            phVendorTable = null;
            phDollData = null;
            phInventory = null;
            phBody = null;
        }

        internal static void ClearPending()
        {
            pendingAreaGuid = null;
            armedAreaState = null;
            countedArmedArea = false;
            activeScope = false;
        }

        internal static void OnLoadArea(BlueprintArea targetArea, SaveInfo saveInfo)
        {
            armedAreaState = null;
            countedArmedArea = false;
            activeScope = false;
            if (!Enabled || !RuntimeOn)
            {
                pendingAreaGuid = null;
                return;
            }
            try
            {
                BlueprintArea prevArea = Game.Instance?.CurrentlyLoadedArea;
                if (ShouldArmWorldMapCleanup(
                        Enabled,
                        RuntimeOn,
                        saveInfo == null,
                        prevArea != null,
                        prevArea != null && prevArea.IsGlobalMap,
                        targetArea != null,
                        targetArea != null && targetArea.IsGlobalMap))
                {
                    pendingAreaGuid = prevArea.AssetGuidThreadSafe;
                }
                else
                {
                    pendingAreaGuid = null;
                }
            }
            catch (Exception ex)
            {
                pendingAreaGuid = null;
                RecordFault("OnLoadArea", ex);
            }
        }

        private static void PreSavePostfix(AreaPersistentState __instance)
        {
            try
            {
                if (!Enabled || !RuntimeOn || string.IsNullOrEmpty(pendingAreaGuid) || __instance?.Blueprint == null)
                    return;

                Game game = Game.Instance;
                bool currentlyLoadedAreaCleared = game == null || game.CurrentlyLoadedArea == null;
                bool saveInProgress = game?.SaveManager != null && game.SaveManager.CurrentState == SaveManager.State.Saving;
                if (ShouldActivateAreaUnloadScope(
                        Enabled,
                        RuntimeOn,
                        pendingAreaGuid,
                        __instance.Blueprint.AssetGuidThreadSafe,
                        currentlyLoadedAreaCleared,
                        saveInProgress))
                {
                    pendingAreaGuid = null;
                    armedAreaState = __instance;
                    countedArmedArea = false;
                }
            }
            catch (Exception ex)
            {
                armedAreaState = null;
                countedArmedArea = false;
                RecordFault("PreSavePostfix", ex);
            }
        }

        private static void DisposePrefix(AreaPersistentState __instance)
        {
            if (__instance != null && ReferenceEquals(__instance, armedAreaState))
            {
                armedAreaState = null;
                countedArmedArea = false;
                activeScope = false;
            }
        }

        private static void WriteJsonPrefix(object value)
        {
            activeScope = false;
            try
            {
                AreaPersistentState targetArea = armedAreaState;
                if (!Enabled || !RuntimeOn || targetArea == null)
                    return;

                if (value is SceneEntitiesState sceneState && BelongsToArea(targetArea, sceneState))
                {
                    activeScope = true;
                    if (!countedArmedArea)
                    {
                        countedArmedArea = true;
                        Interlocked.Increment(ref CleanedAreas);
                    }
                }
            }
            catch (Exception ex)
            {
                activeScope = false;
                RecordFault("WriteJsonPrefix", ex);
            }
        }

        private static void WriteJsonFinalizer()
        {
            activeScope = false;
        }

        private static void ShouldSerializePostfix(EntityDataBase e, ref bool __result)
        {
            if (!activeScope || !__result || e == null || !Enabled || !RuntimeOn) return;
            try
            {
                if (e is UnitEntityData unit)
                {
                    if (EvaluateLiveUnit(unit, out bool specialDead))
                    {
                        __result = false;
                        Interlocked.Increment(ref RemovedCorpses);
                    }
                    else if (specialDead)
                    {
                        Interlocked.Increment(ref KeptSpecialCorpses);
                    }
                }
                else if (e is UnitPlaceholderEntityData ph)
                {
                    if (EvaluatePlaceholder(ph, out bool specialDead))
                    {
                        __result = false;
                        Interlocked.Increment(ref RemovedCorpses);
                    }
                    else if (specialDead)
                    {
                        Interlocked.Increment(ref KeptSpecialCorpses);
                    }
                }
            }
            catch (Exception ex)
            {
                RecordFault("ShouldSerialize", ex);
            }
        }

        private static bool EvaluateLiveUnit(UnitEntityData unit, out bool specialDead)
        {
            specialDead = false;
            bool isFinallyDead = unit.State.IsFinallyDead;
            bool isImportantOrParty =
                unit.IsPlayerFaction ||
                unit.IsDirectlyControllable ||
                unit.IsMainCharacter ||
                unit.Blueprint == null ||
                unit.Blueprint.IsCompanion ||
                unit.Get<UnitPartCompanion>() != null ||
                unit.Get<UnitPartPet>() != null ||
                unit.Get<UnitPartPetMaster>() != null ||
                unit.Descriptor == null ||
                unit.Descriptor.IsEssentialForGame;

            if (!isFinallyDead || isImportantOrParty) return false;

            bool suppressed = unit.Descriptor.State.AdditionalFeatures.SuppressedDecomposition;
            bool immortal = unit.Descriptor.State.Features.Immortality;
            bool corpseInteraction = unit.Get<SpawnerCorpseInteraction.CorpseInteractionUnitPart>() != null;
            bool vendorOrDoll = unit.Get<UnitPartVendor>() != null || unit.Get<UnitPartDollData>() != null;
            bool ordinary = AreLootItemsOrdinary(unit.Inventory, unit.Body);

            bool remove = ShouldRemoveDeadCorpse(
                true,
                false,
                suppressed,
                immortal,
                corpseInteraction,
                vendorOrDoll,
                ordinary);
            if (!remove) specialDead = true;
            return remove;
        }

        private static bool EvaluatePlaceholder(UnitPlaceholderEntityData ph, out bool specialDead)
        {
            specialDead = false;
            bool isFinallyDead = phIsFinallyDead != null && (bool)phIsFinallyDead.GetValue(ph);
            if (!isFinallyDead) return false;

            BlueprintUnit bp = phBlueprint?.GetValue(ph) as BlueprintUnit;
            BlueprintFaction fac = (phFaction?.GetValue(ph) as BlueprintFaction) ?? bp?.Faction;
            BlueprintFaction playerFac = Game.Instance?.BlueprintRoot?.PlayerFaction;
            bool isPartyFaction = fac != null && (fac.IsDirectlyControllable || (playerFac != null && ReferenceEquals(fac, playerFac)));
            bool isImportantOrParty = bp == null || bp.IsCompanion || isPartyFaction;
            if (isImportantOrParty) return false;

            bool vendorOrDoll = phVendorTable?.GetValue(ph) != null || phDollData?.GetValue(ph) != null;
            ItemsCollection inv = phInventory?.GetValue(ph) as ItemsCollection;
            UnitBody body = phBody?.GetValue(ph) as UnitBody;
            bool ordinary = AreLootItemsOrdinary(inv, body);

            bool remove = ShouldRemoveDeadCorpse(
                true,
                false,
                false,
                false,
                false,
                vendorOrDoll,
                ordinary);
            if (!remove) specialDead = true;
            return remove;
        }

        private static bool AreLootItemsOrdinary(ItemsCollection inventory, UnitBody body)
        {
            if (inventory != null)
            {
                foreach (ItemEntity item in inventory)
                {
                    if (item != null && !item.IsDisposed && item.IsLootable && !ItemProtection.SafeForCorpseCleanup(item))
                        return false;
                }
            }
            if (body?.AllSlots != null)
            {
                foreach (ItemSlot slot in body.AllSlots)
                {
                    if (slot != null && slot.HasItem)
                    {
                        ItemEntity item = slot.Item;
                        if (item != null && !item.IsDisposed && item.IsLootable && !ItemProtection.SafeForCorpseCleanup(item))
                            return false;
                    }
                }
            }
            return true;
        }

        private static void RecordFault(string source, Exception ex)
        {
            Interlocked.Increment(ref Faults);
            LastError = ex;
            try { entry?.Logger?.Log("DeadCorpseCleanup (" + source + "): " + ex); } catch { }
        }
    }
}
