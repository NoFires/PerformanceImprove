using System;
using System.Collections;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Kingmaker.Blueprints.Classes;
using Kingmaker.UnitLogic.Class.LevelUp;
using UnityEngine;
using UnityModManagerNet;

namespace PerformanceImprove.LoadCleanup
{
    /// <summary>
    /// Eliminates redundant full <see cref="LevelUpController.UpdatePreview"/> rebuilds (which
    /// dispose and deep-copy the entire preview unit) when switching archetypes or feats in
    /// character creation / level-up, avoids redundant <c>RecommendationMarkerVM</c> allocations
    /// when recommendation state is unchanged, skips duplicate feature-search list rebuilds,
    /// suppresses no-op <c>VirtualList</c> stationary scrollbar-drag ticks and redundant
    /// <see cref="RectTransform"/> writes during list scrolling, and debounces hover tooltip /
    /// <c>InfoSectionVM</c> rebuild storms during mouse-wheel scrolling.
    /// </summary>
    internal static class FastCharGenAndLevelUp
    {
        internal const string Owner = "PerformanceImprove.LoadCleanup.FastCharGenAndLevelUp";
        internal const int MouseWheelHoverCooldownMs = 300;
        internal const float HoverDebounceSeconds = 0.20f;
        internal const float WheelHoverDebounceSeconds = 0.35f;

        private sealed class SearchState
        {
            internal bool HasRendered;
            internal string LastQuery;
        }

        private static Harmony harmony;
        private static UnityModManager.ModEntry entry;
        private static bool installed;

        private static MethodInfo updatePreviewMethod;
        private static FieldInfo recalculatePreviewField;
        private static PropertyInfo stateVmSelectionStateProp;
        private static FieldInfo stateVmControllerField;
        private static FieldInfo classPhaseControllerField;
        private static FieldInfo itemFeatureRecField;
        private static PropertyInfo reactiveRecValueProp;
        private static FieldInfo markerRecField;
        private static PropertyInfo reactiveMarkerValueProp;
        private static FieldInfo itemVmRecValueField;
        private static FieldInfo itemVmCanDropPlanField;
        private static PropertyInfo reactiveBoolValueProp;

        private static Type scrollBarProviderType;
        private static Func<object, bool> readScrollValueUpdated;
        private static Func<object, object> readScrollDragTracker;
        private static Func<object, bool> readDragTrackerIsDragged;
        private static Func<object, object> readScrollProviders;
        private static Func<object, object> readScrollContent;
        private static Func<object, object> readScrollSettings;
        private static Func<object, int> updateViewRectFast;
        private static Func<object, float, Vector2> getVector2FromFloat;
        private static Func<object, object> readWalkerBuffer;
        private static Func<object, object> readWalkerLayoutEngine;
        private static Func<object, object, bool> isInFieldOfViewFast;

        private static MethodInfo getViewModelMethod;
        private static MethodInfo invokeInTimeMethod;
        private static Type classItemViewType;
        private static FieldInfo classItemPointerHoverField;
        private static FieldInfo classItemTooltipDelayField;
        private static MethodInfo classItemVmUpdateTooltipMethod;
        private static MethodInfo featureItemVmTryShowMethod;
        private static MethodInfo spellItemVmTryShowMethod;
        private static MethodInfo raceItemVmTryShowMethod;
        private static FieldInfo infoSectionTooltipField;
        private static PropertyInfo infoSectionInfoVmProp;
        private static PropertyInfo infoSectionTooltipValueProp;
        private static PropertyInfo infoSectionBodyValueProp;
        private static PropertyInfo infoBaseMainTemplateProp;
        private static Type tooltipLevelUpType;
        private static Func<object, object> readTooltipLevelUpInfo;
        private static Func<object, object> readLevelUpInfoUnit;
        private static Func<object, object> readLevelUpInfoState;
        private static Func<object, object> readLevelUpInfoParentSel;
        private static Type classInfoType;
        private static Func<object, object> readClassInfoClass;
        private static Func<object, object> readClassInfoArchetype;
        private static Func<object, int?> readClassInfoLevel;
        private static Func<object, bool> readClassInfoPrereqDone;
        private static Type classBuildInfoType;
        private static Func<object, object> readClassBuildInfoController;
        private static Func<object, bool> readClassBuildInfoShowAuto;

        private static long lastMouseWheelScrollTicks;
        private static IDisposable pendingHoverTimer;
        private static object pendingHoverView;

        private static readonly ConditionalWeakTable<object, SearchState> SearchStates =
            new ConditionalWeakTable<object, SearchState>();

        [ThreadStatic]
        private static LevelUpController batchController;
        [ThreadStatic]
        private static int batchDepth;
        [ThreadStatic]
        private static bool deferredPreview;
        [ThreadStatic]
        private static bool flushingPreview;
        [ThreadStatic]
        private static LevelUpController archetypeController;
        [ThreadStatic]
        private static int archetypeDepth;
        [ThreadStatic]
        private static int suppressInRemoveDepth;

        internal static bool Enabled = false;
        internal static bool RuntimeOn = true;
        internal static long SkippedPreviewRebuilds;
        internal static long ReusedRecommendationVms;
        internal static long SkippedSearchRebuilds;
        internal static long SkippedStationaryScrollbarTicks;
        internal static long SkippedRectTransformWrites;
        internal static long PreventedVisibleViewSteals;
        internal static long DebouncedHoverTooltips;
        internal static long SkippedDuplicateInfoRebuilds;
        internal static bool VirtualListPatched;
        internal static bool HoverTooltipPatched;
        internal static bool InfoSectionDedupPatched;
        internal static long Faults;
        internal static Exception LastError;
        internal static bool HasPatch => installed && harmony != null;

        internal static bool ShouldDeferUpdatePreview(
            bool enabled,
            bool runtimeOn,
            bool flushing,
            bool inFullBatch,
            bool inArchetypeRemove) =>
            enabled && runtimeOn && !flushing && (inFullBatch || inArchetypeRemove);

        internal static bool ShouldReuseRecommendationMarker(
            bool enabled,
            bool runtimeOn,
            bool hasExistingMarker,
            int existingType,
            int desiredType) =>
            enabled && runtimeOn && hasExistingMarker && existingType == desiredType;

        internal static bool ShouldSkipSearchRebuild(
            bool enabled,
            bool runtimeOn,
            bool hasRendered,
            string lastQuery,
            string nextQuery) =>
            enabled && runtimeOn && hasRendered &&
            string.Equals(lastQuery ?? string.Empty, nextQuery ?? string.Empty, StringComparison.Ordinal);

        internal static bool ShouldSkipStationaryScrollUpdate(
            bool enabled,
            bool runtimeOn,
            bool scrollValueUpdated) =>
            enabled && runtimeOn && !scrollValueUpdated;

        internal static bool ShouldSuppressScrollValueSync(
            bool enabled,
            bool runtimeOn,
            bool anyScrollbarDragged) =>
            enabled && runtimeOn && anyScrollbarDragged;

        internal static bool IsMouseWheelScrollActive(
            long nowTicks,
            long lastScrollTicks,
            long frequency,
            int cooldownMs) =>
            lastScrollTicks > 0 &&
            frequency > 0 &&
            nowTicks >= lastScrollTicks &&
            (nowTicks - lastScrollTicks) * 1000L < (long)cooldownMs * frequency;

        internal static bool ShouldDeferImmediateHoverTooltip(
            bool enabled,
            bool runtimeOn,
            bool wheelScrolling) =>
            enabled && runtimeOn && wheelScrolling;

        internal static bool ShouldSkipInfoSectionRebuild(
            bool enabled,
            bool runtimeOn,
            bool sameTemplateRef,
            bool bothNull) =>
            enabled && runtimeOn && (sameTemplateRef || bothNull);

        internal static float SelectHoverDebounceSeconds(bool wheelActive) =>
            wheelActive ? WheelHoverDebounceSeconds : HoverDebounceSeconds;

        internal static bool ShouldSuppressPhasePointerExit(
            bool enabled,
            bool runtimeOn,
            bool wheelActive) =>
            enabled && runtimeOn && wheelActive;

        internal static int FilterVisibleBufferEntries(
            IList buffer,
            object engine,
            Func<object, object, bool> isVisible)
        {
            if (buffer == null || engine == null || isVisible == null || buffer.Count == 0)
                return 0;

            int removed = 0;
            for (int i = buffer.Count - 1; i >= 0; i--)
            {
                object el = buffer[i];
                if (el != null && isVisible(engine, el))
                {
                    buffer.RemoveAt(i);
                    removed++;
                }
            }
            return removed;
        }

        internal static bool AreClassTooltipIdentitiesEqual(
            Type typeA,
            Type typeB,
            object classA,
            object classB,
            object archA,
            object archB,
            int? levelA,
            int? levelB,
            bool prereqA,
            bool prereqB,
            object unitA,
            object unitB,
            object stateA,
            object stateB,
            object parentSelA,
            object parentSelB,
            bool isBuildA,
            bool isBuildB,
            object ctrlA,
            object ctrlB,
            bool showAutoA,
            bool showAutoB) =>
            typeA != null &&
            typeA == typeB &&
            ReferenceEquals(classA, classB) &&
            ReferenceEquals(archA, archB) &&
            Nullable.Equals(levelA, levelB) &&
            prereqA == prereqB &&
            ReferenceEquals(unitA, unitB) &&
            ReferenceEquals(stateA, stateB) &&
            ReferenceEquals(parentSelA, parentSelB) &&
            isBuildA == isBuildB &&
            (!isBuildA || (ReferenceEquals(ctrlA, ctrlB) && showAutoA == showAutoB));

        internal static bool Initialize(UnityModManager.ModEntry modEntry, bool configuredEnabled)
        {
            entry = modEntry;
            Enabled = configuredEnabled;
            LastError = null;
            if (installed) return true;

            try
            {
                updatePreviewMethod = AccessTools.DeclaredMethod(typeof(LevelUpController), "UpdatePreview", Type.EmptyTypes)
                    ?? throw new MissingMethodException(typeof(LevelUpController).FullName, "UpdatePreview");
                recalculatePreviewField = AccessTools.Field(typeof(LevelUpController), "m_RecalculatePreview")
                    ?? throw new MissingFieldException(typeof(LevelUpController).FullName, "m_RecalculatePreview");

                Type stateVmType = AccessTools.TypeByName("Kingmaker.UI.MVVM._VM.CharGen.Phases.FeatureSelector.CharGenFeatureSelectorStateVM")
                    ?? throw new TypeLoadException("CharGenFeatureSelectorStateVM");
                Type itemVmType = AccessTools.TypeByName("Kingmaker.UI.MVVM._VM.CharGen.Phases.FeatureSelector.CharGenFeatureSelectorItemVM")
                    ?? throw new TypeLoadException("CharGenFeatureSelectorItemVM");
                Type classPhaseVmType = AccessTools.TypeByName("Kingmaker.UI.MVVM._VM.CharGen.Phases.Class.CharGenClassPhaseVM")
                    ?? throw new TypeLoadException("CharGenClassPhaseVM");
                Type selectorViewType = AccessTools.TypeByName("Kingmaker.UI.MVVM._PCView.CharGen.Phases.FeatureSelector.CharGenFeatureSelectorPCView")
                    ?? throw new TypeLoadException("CharGenFeatureSelectorPCView");
                Type recMarkerVmType = AccessTools.TypeByName("Kingmaker.UI.MVVM._VM.Other.RecommendationMarkerVM")
                    ?? throw new TypeLoadException("RecommendationMarkerVM");

                MethodInfo setFeature = AccessTools.DeclaredMethod(stateVmType, "SetFeature", new[] { itemVmType })
                    ?? throw new MissingMethodException(stateVmType.FullName, "SetFeature");
                stateVmSelectionStateProp = AccessTools.Property(stateVmType, "SelectionState")
                    ?? throw new MissingMemberException(stateVmType.FullName, "SelectionState");
                stateVmControllerField = AccessTools.Field(stateVmType, "m_LevelUpController")
                    ?? throw new MissingFieldException(stateVmType.FullName, "m_LevelUpController");

                MethodInfo onArchetypeChanged = AccessTools.DeclaredMethod(
                    classPhaseVmType,
                    "OnSelectorArchetypeChanged",
                    new[] { typeof(BlueprintArchetype) })
                    ?? throw new MissingMethodException(classPhaseVmType.FullName, "OnSelectorArchetypeChanged");
                classPhaseControllerField = AccessTools.Field(classPhaseVmType, "m_LevelUpController")
                    ?? throw new MissingFieldException(classPhaseVmType.FullName, "m_LevelUpController");

                MethodInfo removeArchetype0 = AccessTools.DeclaredMethod(typeof(LevelUpController), "RemoveArchetype", Type.EmptyTypes)
                    ?? throw new MissingMethodException(typeof(LevelUpController).FullName, "RemoveArchetype()");
                MethodInfo removeArchetype1 = AccessTools.DeclaredMethod(typeof(LevelUpController), "RemoveArchetype", new[] { typeof(BlueprintArchetype) })
                    ?? throw new MissingMethodException(typeof(LevelUpController).FullName, "RemoveArchetype(BlueprintArchetype)");
                MethodInfo removeClass = AccessTools.DeclaredMethod(typeof(LevelUpController), "RemoveClass", Type.EmptyTypes)
                    ?? throw new MissingMethodException(typeof(LevelUpController).FullName, "RemoveClass()");

                MethodInfo updateRec0 = AccessTools.DeclaredMethod(itemVmType, "UpdateRecommendation", Type.EmptyTypes)
                    ?? throw new MissingMethodException(itemVmType.FullName, "UpdateRecommendation()");
                itemFeatureRecField = AccessTools.Field(itemVmType, "FeatureRecommendation")
                    ?? throw new MissingFieldException(itemVmType.FullName, "FeatureRecommendation");
                reactiveRecValueProp = AccessTools.Property(itemFeatureRecField.FieldType, "Value")
                    ?? throw new MissingMemberException(itemFeatureRecField.FieldType.FullName, "Value");
                markerRecField = AccessTools.Field(recMarkerVmType, "Recommendation")
                    ?? throw new MissingFieldException(recMarkerVmType.FullName, "Recommendation");
                reactiveMarkerValueProp = AccessTools.Property(markerRecField.FieldType, "Value")
                    ?? throw new MissingMemberException(markerRecField.FieldType.FullName, "Value");
                itemVmRecValueField = AccessTools.Field(itemVmType, "m_FeatureRecommendationValue")
                    ?? throw new MissingFieldException(itemVmType.FullName, "m_FeatureRecommendationValue");
                itemVmCanDropPlanField = AccessTools.Field(itemVmType, "m_CanDropLevelupPlan")
                    ?? throw new MissingFieldException(itemVmType.FullName, "m_CanDropLevelupPlan");
                reactiveBoolValueProp = AccessTools.Property(itemVmCanDropPlanField.FieldType, "Value")
                    ?? throw new MissingMemberException(itemVmCanDropPlanField.FieldType.FullName, "Value");

                MethodInfo onSearchChanged = AccessTools.DeclaredMethod(selectorViewType, "OnSearchRequestChanged", new[] { typeof(string) })
                    ?? throw new MissingMethodException(selectorViewType.FullName, "OnSearchRequestChanged");
                MethodInfo bindSearch = AccessTools.DeclaredMethod(selectorViewType, "BindViewImplementation", Type.EmptyTypes)
                    ?? throw new MissingMethodException(selectorViewType.FullName, "BindViewImplementation");

                harmony = new Harmony(Owner);
                harmony.Patch(
                    updatePreviewMethod,
                    prefix: new HarmonyMethod(typeof(FastCharGenAndLevelUp), nameof(UpdatePreviewPrefix)) { priority = Priority.First });
                harmony.Patch(
                    setFeature,
                    prefix: new HarmonyMethod(typeof(FastCharGenAndLevelUp), nameof(SetFeaturePrefix)) { priority = Priority.First },
                    finalizer: new HarmonyMethod(typeof(FastCharGenAndLevelUp), nameof(SetFeatureFinalizer)) { priority = Priority.Last });
                harmony.Patch(
                    onArchetypeChanged,
                    prefix: new HarmonyMethod(typeof(FastCharGenAndLevelUp), nameof(ArchetypeChangedPrefix)) { priority = Priority.First },
                    finalizer: new HarmonyMethod(typeof(FastCharGenAndLevelUp), nameof(ArchetypeChangedFinalizer)) { priority = Priority.Last });
                harmony.Patch(
                    removeArchetype0,
                    prefix: new HarmonyMethod(typeof(FastCharGenAndLevelUp), nameof(RemoveStepPrefix)) { priority = Priority.First },
                    finalizer: new HarmonyMethod(typeof(FastCharGenAndLevelUp), nameof(RemoveStepFinalizer)) { priority = Priority.Last });
                harmony.Patch(
                    removeArchetype1,
                    prefix: new HarmonyMethod(typeof(FastCharGenAndLevelUp), nameof(RemoveStepPrefix)) { priority = Priority.First },
                    finalizer: new HarmonyMethod(typeof(FastCharGenAndLevelUp), nameof(RemoveStepFinalizer)) { priority = Priority.Last });
                harmony.Patch(
                    removeClass,
                    prefix: new HarmonyMethod(typeof(FastCharGenAndLevelUp), nameof(RemoveStepPrefix)) { priority = Priority.First },
                    finalizer: new HarmonyMethod(typeof(FastCharGenAndLevelUp), nameof(RemoveStepFinalizer)) { priority = Priority.Last });
                harmony.Patch(
                    updateRec0,
                    prefix: new HarmonyMethod(typeof(FastCharGenAndLevelUp), nameof(UpdateRecommendationPrefix)) { priority = Priority.First });
                harmony.Patch(
                    onSearchChanged,
                    prefix: new HarmonyMethod(typeof(FastCharGenAndLevelUp), nameof(OnSearchChangedPrefix)) { priority = Priority.First });
                harmony.Patch(
                    bindSearch,
                    prefix: new HarmonyMethod(typeof(FastCharGenAndLevelUp), nameof(BindSearchPrefix)) { priority = Priority.First });

                TryInstallVirtualListPatches();
                TryInstallHoverAndInfoPatches();

                installed = true;
                entry?.Logger?.Log(
                    "Fast CharGen/Level-Up installed (enabled=" + Enabled +
                    ", VirtualList=" + VirtualListPatched +
                    ", HoverDebounce=" + HoverTooltipPatched +
                    ", InfoDedup=" + InfoSectionDedupPatched + ").");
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
            if (!value) CancelPendingHoverTimer(false);
            return true;
        }

        internal static bool Toggle(bool runtimeOn)
        {
            RuntimeOn = runtimeOn;
            if (!runtimeOn) CancelPendingHoverTimer(false);
            return true;
        }

        internal static void Unload()
        {
            installed = false;
            VirtualListPatched = false;
            HoverTooltipPatched = false;
            InfoSectionDedupPatched = false;
            CancelPendingHoverTimer(false);
            Volatile.Write(ref lastMouseWheelScrollTicks, 0L);
            try { harmony?.UnpatchAll(Owner); } catch { }
            harmony = null;
            updatePreviewMethod = null;
            recalculatePreviewField = null;
            stateVmSelectionStateProp = null;
            stateVmControllerField = null;
            classPhaseControllerField = null;
            itemFeatureRecField = null;
            reactiveRecValueProp = null;
            markerRecField = null;
            reactiveMarkerValueProp = null;
            itemVmRecValueField = null;
            itemVmCanDropPlanField = null;
            reactiveBoolValueProp = null;
            scrollBarProviderType = null;
            readScrollValueUpdated = null;
            readScrollDragTracker = null;
            readDragTrackerIsDragged = null;
            readScrollProviders = null;
            readScrollContent = null;
            readScrollSettings = null;
            updateViewRectFast = null;
            getVector2FromFloat = null;
            readWalkerBuffer = null;
            readWalkerLayoutEngine = null;
            isInFieldOfViewFast = null;
            getViewModelMethod = null;
            invokeInTimeMethod = null;
            classItemViewType = null;
            classItemPointerHoverField = null;
            classItemTooltipDelayField = null;
            classItemVmUpdateTooltipMethod = null;
            featureItemVmTryShowMethod = null;
            spellItemVmTryShowMethod = null;
            raceItemVmTryShowMethod = null;
            infoSectionTooltipField = null;
            infoSectionInfoVmProp = null;
            infoSectionTooltipValueProp = null;
            infoSectionBodyValueProp = null;
            infoBaseMainTemplateProp = null;
            tooltipLevelUpType = null;
            readTooltipLevelUpInfo = null;
            readLevelUpInfoUnit = null;
            readLevelUpInfoState = null;
            readLevelUpInfoParentSel = null;
            classInfoType = null;
            readClassInfoClass = null;
            readClassInfoArchetype = null;
            readClassInfoLevel = null;
            readClassInfoPrereqDone = null;
            classBuildInfoType = null;
            readClassBuildInfoController = null;
            readClassBuildInfoShowAuto = null;
            ResetThreadState();
        }

        private static void ResetThreadState()
        {
            batchController = null;
            batchDepth = 0;
            deferredPreview = false;
            flushingPreview = false;
            archetypeController = null;
            archetypeDepth = 0;
            suppressInRemoveDepth = 0;
        }

        private static bool UpdatePreviewPrefix(LevelUpController __instance)
        {
            if (__instance == null) return true;
            bool inFullBatch = batchDepth > 0 && ReferenceEquals(__instance, batchController);
            bool inArchetypeRemove = suppressInRemoveDepth > 0 && ReferenceEquals(__instance, archetypeController);
            if (!ShouldDeferUpdatePreview(Enabled, RuntimeOn, flushingPreview, inFullBatch, inArchetypeRemove))
                return true;

            try
            {
                if (recalculatePreviewField != null && (bool)recalculatePreviewField.GetValue(__instance))
                {
                    deferredPreview = true;
                    Interlocked.Increment(ref SkippedPreviewRebuilds);
                    return false;
                }
            }
            catch (Exception ex)
            {
                RecordFault("UpdatePreviewPrefix", ex);
            }
            return true;
        }

        private static void SetFeaturePrefix(object __instance, object __0, out bool __state)
        {
            __state = false;
            if (!Enabled || !RuntimeOn || __instance == null || __0 == null) return;
            try
            {
                FeatureSelectionState sel = stateVmSelectionStateProp?.GetValue(__instance, null) as FeatureSelectionState;
                if (sel == null || !sel.Selected) return;
                LevelUpController ctrl = stateVmControllerField?.GetValue(__instance) as LevelUpController;
                if (ctrl == null || ctrl.AutoCommit) return;

                if (batchDepth == 0)
                {
                    batchController = ctrl;
                    deferredPreview = false;
                }
                if (ReferenceEquals(batchController, ctrl))
                {
                    batchDepth++;
                    __state = true;
                }
            }
            catch (Exception ex)
            {
                RecordFault("SetFeaturePrefix", ex);
            }
        }

        private static void SetFeatureFinalizer(bool __state)
        {
            if (!__state) return;
            LevelUpController toFlush = null;
            bool needFlush = false;
            batchDepth--;
            if (batchDepth <= 0)
            {
                batchDepth = 0;
                toFlush = batchController;
                needFlush = deferredPreview;
                batchController = null;
                deferredPreview = false;
            }
            if (needFlush && toFlush != null)
            {
                FlushPreview(toFlush);
            }
        }

        private static void ArchetypeChangedPrefix(object __instance, out bool __state)
        {
            __state = false;
            if (!Enabled || !RuntimeOn || __instance == null) return;
            try
            {
                LevelUpController ctrl = classPhaseControllerField?.GetValue(__instance) as LevelUpController;
                if (ctrl == null || ctrl.AutoCommit) return;
                if (archetypeDepth == 0)
                {
                    archetypeController = ctrl;
                    deferredPreview = false;
                }
                if (ReferenceEquals(archetypeController, ctrl))
                {
                    archetypeDepth++;
                    __state = true;
                }
            }
            catch (Exception ex)
            {
                RecordFault("ArchetypeChangedPrefix", ex);
            }
        }

        private static void ArchetypeChangedFinalizer(bool __state)
        {
            if (!__state) return;
            LevelUpController toFlush = null;
            bool needFlush = false;
            archetypeDepth--;
            if (archetypeDepth <= 0)
            {
                archetypeDepth = 0;
                toFlush = archetypeController;
                needFlush = deferredPreview;
                archetypeController = null;
                deferredPreview = false;
            }
            if (needFlush && toFlush != null)
            {
                FlushPreview(toFlush);
            }
        }

        private static void RemoveStepPrefix(LevelUpController __instance, out bool __state)
        {
            __state = false;
            if (!Enabled || !RuntimeOn || archetypeDepth <= 0 || !ReferenceEquals(__instance, archetypeController))
                return;
            suppressInRemoveDepth++;
            __state = true;
        }

        private static void RemoveStepFinalizer(bool __state)
        {
            if (!__state) return;
            suppressInRemoveDepth--;
            if (suppressInRemoveDepth < 0) suppressInRemoveDepth = 0;
        }

        private static void FlushPreview(LevelUpController ctrl)
        {
            if (ctrl == null || updatePreviewMethod == null) return;
            try
            {
                if (recalculatePreviewField != null && !(bool)recalculatePreviewField.GetValue(ctrl))
                    return;
                flushingPreview = true;
                updatePreviewMethod.Invoke(ctrl, null);
            }
            catch (Exception ex)
            {
                RecordFault("FlushPreview", ex);
            }
            finally
            {
                flushingPreview = false;
            }
        }

        private static bool UpdateRecommendationPrefix(object __instance)
        {
            if (!Enabled || !RuntimeOn || __instance == null) return true;
            try
            {
                object reactiveProp = itemFeatureRecField?.GetValue(__instance);
                object marker = reactiveProp == null ? null : reactiveRecValueProp?.GetValue(reactiveProp, null);
                object markerReactive = marker == null ? null : markerRecField?.GetValue(marker);
                object existingObj = markerReactive == null ? null : reactiveMarkerValueProp?.GetValue(markerReactive, null);
                if (existingObj == null) return true;

                int existingType = Convert.ToInt32(existingObj);
                int recValue = Convert.ToInt32(itemVmRecValueField.GetValue(__instance));
                object canDropProp = itemVmCanDropPlanField?.GetValue(__instance);
                bool canDrop = canDropProp != null && (bool)reactiveBoolValueProp.GetValue(canDropProp, null);
                int desiredType = canDrop ? 0 : recValue;

                if (ShouldReuseRecommendationMarker(Enabled, RuntimeOn, true, existingType, desiredType))
                {
                    Interlocked.Increment(ref ReusedRecommendationVms);
                    return false;
                }
            }
            catch (Exception ex)
            {
                RecordFault("UpdateRecommendation", ex);
            }
            return true;
        }

        private static void BindSearchPrefix(object __instance)
        {
            if (__instance == null) return;
            try
            {
                SearchState state = SearchStates.GetOrCreateValue(__instance);
                state.HasRendered = false;
                state.LastQuery = null;
            }
            catch { }
        }

        private static bool OnSearchChangedPrefix(object __instance, string request)
        {
            if (!Enabled || !RuntimeOn || __instance == null) return true;
            try
            {
                SearchState state = SearchStates.GetOrCreateValue(__instance);
                if (ShouldSkipSearchRebuild(Enabled, RuntimeOn, state.HasRendered, state.LastQuery, request))
                {
                    Interlocked.Increment(ref SkippedSearchRebuilds);
                    return false;
                }
                state.HasRendered = true;
                state.LastQuery = request ?? string.Empty;
            }
            catch (Exception ex)
            {
                RecordFault("OnSearchChanged", ex);
            }
            return true;
        }

        private static Type ResolveType(string fullName, string assemblyName) =>
            AccessTools.TypeByName(fullName) ?? Type.GetType(fullName + ", " + assemblyName, throwOnError: false);

        private static Func<object, T> FieldReader<T>(Type type, string name)
        {
            var field = AccessTools.Field(type, name);
            if (field == null || field.IsStatic || !typeof(T).IsAssignableFrom(field.FieldType)) return null;
            AccessTools.FieldRef<object, T> read = null;
            try { read = AccessTools.FieldRefAccess<object, T>(field); }
            catch (Exception ex) { RecordFault("FieldReader " + name, ex); }
            return instance => PerformanceImprove.Main.RuntimeOptimizations && read != null
                ? read(instance) : (T)field.GetValue(instance);
        }

        private static void TryInstallVirtualListPatches()
        {
            try
            {
                scrollBarProviderType = ResolveType("Owlcat.Runtime.UI.VirtualListSystem.ScrollBarScrollProvider", "Owlcat.Runtime.UI");
                Type dragTrackerType = ResolveType("Owlcat.Runtime.UI.VirtualListSystem.DragTracker", "Owlcat.Runtime.UI");
                Type virtualListScrollType = ResolveType("Owlcat.Runtime.UI.VirtualListSystem.VirtualListScroll", "Owlcat.Runtime.UI");
                Type virtualListElementType = ResolveType("Owlcat.Runtime.UI.VirtualListSystem.VirtualListElement", "Owlcat.Runtime.UI");
                Type virtualListWalkerType = ResolveType("Owlcat.Runtime.UI.VirtualListSystem.VirtualListElementsWalker", "Owlcat.Runtime.UI");
                Type layoutEngineIface = ResolveType("Owlcat.Runtime.UI.VirtualListSystem.IVirtualListLayoutEngine", "Owlcat.Runtime.UI");
                Type layoutSettingsIface = ResolveType("Owlcat.Runtime.UI.VirtualListSystem.IVirtualListLayoutSettings", "Owlcat.Runtime.UI");
                Type layoutExtensionsType = ResolveType("Owlcat.Runtime.UI.VirtualListSystem.VirtualListLayoutSettingsExtensions", "Owlcat.Runtime.UI");

                if (scrollBarProviderType == null || dragTrackerType == null ||
                    virtualListScrollType == null || virtualListElementType == null ||
                    virtualListWalkerType == null || layoutEngineIface == null ||
                    layoutSettingsIface == null || layoutExtensionsType == null)
                {
                    return;
                }

                MethodInfo scrollUpdated = AccessTools.DeclaredMethod(scrollBarProviderType, "ScrollUpdated", Type.EmptyTypes);
                readScrollValueUpdated = FieldReader<bool>(scrollBarProviderType, "m_ScrollValueUpdated");
                readScrollDragTracker = FieldReader<object>(scrollBarProviderType, "m_ScrollbarDragTracker");
                readDragTrackerIsDragged = FieldReader<bool>(dragTrackerType, "m_IsDragged");

                MethodInfo updateScrollValue = AccessTools.DeclaredMethod(virtualListScrollType, "UpdateScrollValue", Type.EmptyTypes);
                readScrollProviders = FieldReader<object>(virtualListScrollType, "m_ScrollProviders");
                MethodInfo setContentPosition = AccessTools.DeclaredMethod(virtualListScrollType, "SetContentPosition", new[] { typeof(float) });
                readScrollContent = FieldReader<object>(virtualListScrollType, "m_Content");
                readScrollSettings = FieldReader<object>(virtualListScrollType, "m_Settings");

                MethodInfo updateViewRect = AccessTools.DeclaredMethod(virtualListElementType, "UpdateViewRectTransform", Type.EmptyTypes);
                MethodInfo getVector2Method = AccessTools.DeclaredMethod(
                    layoutExtensionsType,
                    "GetVector2FromFloat",
                    new[] { layoutSettingsIface, typeof(float) });
                MethodInfo updateUsually = AccessTools.DeclaredMethod(virtualListWalkerType, "UpdateUsually", Type.EmptyTypes);
                readWalkerBuffer = FieldReader<object>(virtualListWalkerType, "m_Buffer");
                readWalkerLayoutEngine = FieldReader<object>(virtualListWalkerType, "m_LayoutEngine");
                MethodInfo isInFieldOfViewMethod = AccessTools.DeclaredMethod(
                    layoutEngineIface,
                    "IsInFieldOfView",
                    new[] { virtualListElementType });

                if (scrollUpdated == null || readScrollValueUpdated == null ||
                    readScrollDragTracker == null || readDragTrackerIsDragged == null ||
                    updateScrollValue == null || readScrollProviders == null ||
                    setContentPosition == null || readScrollContent == null || readScrollSettings == null ||
                    updateViewRect == null || getVector2Method == null ||
                    updateUsually == null || readWalkerBuffer == null ||
                    readWalkerLayoutEngine == null || isInFieldOfViewMethod == null)
                {
                    return;
                }

                updateViewRectFast = BuildUpdateViewRectTransformFast(virtualListElementType);
                getVector2FromFloat = BuildGetVector2FromFloat(layoutSettingsIface, getVector2Method);
                isInFieldOfViewFast = BuildIsInFieldOfViewFast(layoutEngineIface, virtualListElementType, isInFieldOfViewMethod);
                if (updateViewRectFast == null || getVector2FromFloat == null || isInFieldOfViewFast == null) return;

                harmony.Patch(
                    scrollUpdated,
                    prefix: new HarmonyMethod(typeof(FastCharGenAndLevelUp), nameof(ScrollUpdatedPrefix)) { priority = Priority.First });
                harmony.Patch(
                    updateScrollValue,
                    prefix: new HarmonyMethod(typeof(FastCharGenAndLevelUp), nameof(UpdateScrollValuePrefix)) { priority = Priority.First });
                harmony.Patch(
                    updateViewRect,
                    prefix: new HarmonyMethod(typeof(FastCharGenAndLevelUp), nameof(UpdateViewRectTransformPrefix)) { priority = Priority.First });
                harmony.Patch(
                    setContentPosition,
                    prefix: new HarmonyMethod(typeof(FastCharGenAndLevelUp), nameof(SetContentPositionPrefix)) { priority = Priority.First });
                harmony.Patch(
                    updateUsually,
                    prefix: new HarmonyMethod(typeof(FastCharGenAndLevelUp), nameof(UpdateUsuallyPrefix)) { priority = Priority.First });

                VirtualListPatched = true;
            }
            catch (Exception ex)
            {
                RecordFault("TryInstallVirtualListPatches", ex);
            }
        }

        private static Func<object, object, bool> BuildIsInFieldOfViewFast(
            Type layoutEngineIface,
            Type elementType,
            MethodInfo isInFieldOfViewMethod)
        {
            var dm = new DynamicMethod(
                "PI_IsInFieldOfView",
                typeof(bool),
                new[] { typeof(object), typeof(object) },
                typeof(FastCharGenAndLevelUp).Module,
                skipVisibility: true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, layoutEngineIface);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Castclass, elementType);
            il.Emit(OpCodes.Callvirt, isInFieldOfViewMethod);
            il.Emit(OpCodes.Ret);
            return (Func<object, object, bool>)dm.CreateDelegate(typeof(Func<object, object, bool>));
        }

        private static Func<object, float, Vector2> BuildGetVector2FromFloat(Type settingsIfaceType, MethodInfo getVector2Method)
        {
            var dm = new DynamicMethod(
                "PI_GetVector2FromFloat",
                typeof(Vector2),
                new[] { typeof(object), typeof(float) },
                typeof(FastCharGenAndLevelUp).Module,
                skipVisibility: false);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, settingsIfaceType);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, getVector2Method);
            il.Emit(OpCodes.Ret);
            return (Func<object, float, Vector2>)dm.CreateDelegate(typeof(Func<object, float, Vector2>));
        }

        private static Func<object, int> BuildUpdateViewRectTransformFast(Type elementType)
        {
            PropertyInfo viewProp = elementType.GetProperty("View", BindingFlags.Public | BindingFlags.Instance);
            PropertyInfo aMinProp = elementType.GetProperty("AnchorMin", BindingFlags.Public | BindingFlags.Instance);
            PropertyInfo aMaxProp = elementType.GetProperty("AnchorMax", BindingFlags.Public | BindingFlags.Instance);
            PropertyInfo oMinProp = elementType.GetProperty("OffsetMin", BindingFlags.Public | BindingFlags.Instance);
            PropertyInfo oMaxProp = elementType.GetProperty("OffsetMax", BindingFlags.Public | BindingFlags.Instance);
            PropertyInfo padProp = elementType.GetProperty("Padding", BindingFlags.Public | BindingFlags.Instance);
            if (viewProp == null || aMinProp == null || aMaxProp == null ||
                oMinProp == null || oMaxProp == null || padProp == null)
            {
                return null;
            }

            Type viewType = viewProp.PropertyType;
            PropertyInfo viewRtProp = viewType.GetProperty("RectTransform", BindingFlags.Public | BindingFlags.Instance);
            Type padType = padProp.PropertyType;
            FieldInfo padLeft = padType.GetField("Left", BindingFlags.Public | BindingFlags.Instance);
            FieldInfo padRight = padType.GetField("Right", BindingFlags.Public | BindingFlags.Instance);
            FieldInfo padTop = padType.GetField("Top", BindingFlags.Public | BindingFlags.Instance);
            FieldInfo padBottom = padType.GetField("Bottom", BindingFlags.Public | BindingFlags.Instance);
            if (viewRtProp == null || padLeft == null || padRight == null || padTop == null || padBottom == null)
                return null;

            Type rtType = typeof(RectTransform);
            MethodInfo rtGetAMin = rtType.GetProperty("anchorMin", BindingFlags.Public | BindingFlags.Instance)?.GetGetMethod();
            MethodInfo rtSetAMin = rtType.GetProperty("anchorMin", BindingFlags.Public | BindingFlags.Instance)?.GetSetMethod();
            MethodInfo rtGetAMax = rtType.GetProperty("anchorMax", BindingFlags.Public | BindingFlags.Instance)?.GetGetMethod();
            MethodInfo rtSetAMax = rtType.GetProperty("anchorMax", BindingFlags.Public | BindingFlags.Instance)?.GetSetMethod();
            MethodInfo rtGetOMin = rtType.GetProperty("offsetMin", BindingFlags.Public | BindingFlags.Instance)?.GetGetMethod();
            MethodInfo rtSetOMin = rtType.GetProperty("offsetMin", BindingFlags.Public | BindingFlags.Instance)?.GetSetMethod();
            MethodInfo rtGetOMax = rtType.GetProperty("offsetMax", BindingFlags.Public | BindingFlags.Instance)?.GetGetMethod();
            MethodInfo rtSetOMax = rtType.GetProperty("offsetMax", BindingFlags.Public | BindingFlags.Instance)?.GetSetMethod();

            ConstructorInfo vec2Ctor = typeof(Vector2).GetConstructor(new[] { typeof(float), typeof(float) });
            MethodInfo vecAdd = typeof(Vector2).GetMethod("op_Addition", new[] { typeof(Vector2), typeof(Vector2) });
            MethodInfo vecSub = typeof(Vector2).GetMethod("op_Subtraction", new[] { typeof(Vector2), typeof(Vector2) });
            MethodInfo vecNeq = typeof(Vector2).GetMethod("op_Inequality", new[] { typeof(Vector2), typeof(Vector2) });
            MethodInfo objEq = typeof(UnityEngine.Object).GetMethod("op_Equality", new[] { typeof(UnityEngine.Object), typeof(UnityEngine.Object) });

            if (rtGetAMin == null || rtSetAMin == null || rtGetAMax == null || rtSetAMax == null ||
                rtGetOMin == null || rtSetOMin == null || rtGetOMax == null || rtSetOMax == null ||
                vec2Ctor == null || vecAdd == null || vecSub == null || vecNeq == null || objEq == null)
            {
                return null;
            }

            var dm = new DynamicMethod(
                "PI_UpdateViewRectTransformFast",
                typeof(int),
                new[] { typeof(object) },
                typeof(FastCharGenAndLevelUp).Module,
                skipVisibility: false);
            ILGenerator il = dm.GetILGenerator();

            LocalBuilder elLocal = il.DeclareLocal(elementType);
            LocalBuilder viewLocal = il.DeclareLocal(viewType);
            LocalBuilder rtLocal = il.DeclareLocal(rtType);
            LocalBuilder padLocal = il.DeclareLocal(padType);
            LocalBuilder vecLocal = il.DeclareLocal(typeof(Vector2));
            LocalBuilder changedLocal = il.DeclareLocal(typeof(bool));

            Label hasViewLabel = il.DefineLabel();
            Label hasRtLabel = il.DefineLabel();
            Label skipAMin = il.DefineLabel();
            Label skipAMax = il.DefineLabel();
            Label skipOMin = il.DefineLabel();
            Label skipOMax = il.DefineLabel();
            Label unchangedLabel = il.DefineLabel();

            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, elementType);
            il.Emit(OpCodes.Stloc, elLocal);

            il.Emit(OpCodes.Ldloc, elLocal);
            il.Emit(OpCodes.Callvirt, viewProp.GetGetMethod());
            il.Emit(OpCodes.Stloc, viewLocal);
            il.Emit(OpCodes.Ldloc, viewLocal);
            il.Emit(OpCodes.Brtrue_S, hasViewLabel);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(hasViewLabel);
            il.Emit(OpCodes.Ldloc, viewLocal);
            il.Emit(OpCodes.Callvirt, viewRtProp.GetGetMethod());
            il.Emit(OpCodes.Stloc, rtLocal);
            il.Emit(OpCodes.Ldloc, rtLocal);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Call, objEq);
            il.Emit(OpCodes.Brfalse_S, hasRtLabel);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(hasRtLabel);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stloc, changedLocal);

            il.Emit(OpCodes.Ldloc, elLocal);
            il.Emit(OpCodes.Callvirt, aMinProp.GetGetMethod());
            il.Emit(OpCodes.Stloc, vecLocal);
            il.Emit(OpCodes.Ldloc, rtLocal);
            il.Emit(OpCodes.Callvirt, rtGetAMin);
            il.Emit(OpCodes.Ldloc, vecLocal);
            il.Emit(OpCodes.Call, vecNeq);
            il.Emit(OpCodes.Brfalse_S, skipAMin);
            il.Emit(OpCodes.Ldloc, rtLocal);
            il.Emit(OpCodes.Ldloc, vecLocal);
            il.Emit(OpCodes.Callvirt, rtSetAMin);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Stloc, changedLocal);
            il.MarkLabel(skipAMin);

            il.Emit(OpCodes.Ldloc, elLocal);
            il.Emit(OpCodes.Callvirt, aMaxProp.GetGetMethod());
            il.Emit(OpCodes.Stloc, vecLocal);
            il.Emit(OpCodes.Ldloc, rtLocal);
            il.Emit(OpCodes.Callvirt, rtGetAMax);
            il.Emit(OpCodes.Ldloc, vecLocal);
            il.Emit(OpCodes.Call, vecNeq);
            il.Emit(OpCodes.Brfalse_S, skipAMax);
            il.Emit(OpCodes.Ldloc, rtLocal);
            il.Emit(OpCodes.Ldloc, vecLocal);
            il.Emit(OpCodes.Callvirt, rtSetAMax);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Stloc, changedLocal);
            il.MarkLabel(skipAMax);

            il.Emit(OpCodes.Ldloc, elLocal);
            il.Emit(OpCodes.Callvirt, padProp.GetGetMethod());
            il.Emit(OpCodes.Stloc, padLocal);

            il.Emit(OpCodes.Ldloc, elLocal);
            il.Emit(OpCodes.Callvirt, oMinProp.GetGetMethod());
            il.Emit(OpCodes.Ldloca, padLocal);
            il.Emit(OpCodes.Ldfld, padLeft);
            il.Emit(OpCodes.Ldloca, padLocal);
            il.Emit(OpCodes.Ldfld, padBottom);
            il.Emit(OpCodes.Newobj, vec2Ctor);
            il.Emit(OpCodes.Call, vecAdd);
            il.Emit(OpCodes.Stloc, vecLocal);
            il.Emit(OpCodes.Ldloc, rtLocal);
            il.Emit(OpCodes.Callvirt, rtGetOMin);
            il.Emit(OpCodes.Ldloc, vecLocal);
            il.Emit(OpCodes.Call, vecNeq);
            il.Emit(OpCodes.Brfalse_S, skipOMin);
            il.Emit(OpCodes.Ldloc, rtLocal);
            il.Emit(OpCodes.Ldloc, vecLocal);
            il.Emit(OpCodes.Callvirt, rtSetOMin);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Stloc, changedLocal);
            il.MarkLabel(skipOMin);

            il.Emit(OpCodes.Ldloc, elLocal);
            il.Emit(OpCodes.Callvirt, oMaxProp.GetGetMethod());
            il.Emit(OpCodes.Ldloca, padLocal);
            il.Emit(OpCodes.Ldfld, padRight);
            il.Emit(OpCodes.Ldloca, padLocal);
            il.Emit(OpCodes.Ldfld, padTop);
            il.Emit(OpCodes.Newobj, vec2Ctor);
            il.Emit(OpCodes.Call, vecSub);
            il.Emit(OpCodes.Stloc, vecLocal);
            il.Emit(OpCodes.Ldloc, rtLocal);
            il.Emit(OpCodes.Callvirt, rtGetOMax);
            il.Emit(OpCodes.Ldloc, vecLocal);
            il.Emit(OpCodes.Call, vecNeq);
            il.Emit(OpCodes.Brfalse_S, skipOMax);
            il.Emit(OpCodes.Ldloc, rtLocal);
            il.Emit(OpCodes.Ldloc, vecLocal);
            il.Emit(OpCodes.Callvirt, rtSetOMax);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Stloc, changedLocal);
            il.MarkLabel(skipOMax);

            il.Emit(OpCodes.Ldloc, changedLocal);
            il.Emit(OpCodes.Brfalse_S, unchangedLabel);
            il.Emit(OpCodes.Ldc_I4_2);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(unchangedLabel);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ret);

            return (Func<object, int>)dm.CreateDelegate(typeof(Func<object, int>));
        }

        private static bool IsScrollBarProviderDragged(object provider)
        {
            if (provider == null || readScrollDragTracker == null || readDragTrackerIsDragged == null)
                return false;
            object tracker = readScrollDragTracker(provider);
            if (tracker == null) return false;
            return readDragTrackerIsDragged(tracker);
        }

        private static bool IsAnyScrollBarDragged(object virtualListScroll)
        {
            if (virtualListScroll == null || readScrollProviders == null || scrollBarProviderType == null)
                return false;
            if (!(readScrollProviders(virtualListScroll) is IList providers))
                return false;
            for (int i = 0; i < providers.Count; i++)
            {
                object provider = providers[i];
                if (provider != null && scrollBarProviderType.IsInstanceOfType(provider) && IsScrollBarProviderDragged(provider))
                    return true;
            }
            return false;
        }

        private static bool ScrollUpdatedPrefix(object __instance, ref bool __result)
        {
            if (!Enabled || !RuntimeOn || __instance == null || readScrollValueUpdated == null)
                return true;
            try
            {
                bool updated = readScrollValueUpdated(__instance);
                if (!ShouldSkipStationaryScrollUpdate(Enabled, RuntimeOn, updated))
                    return true;

                if (IsScrollBarProviderDragged(__instance))
                    Interlocked.Increment(ref SkippedStationaryScrollbarTicks);

                __result = false;
                return false;
            }
            catch (Exception ex)
            {
                RecordFault("ScrollUpdated", ex);
                return true;
            }
        }

        private static bool UpdateScrollValuePrefix(object __instance, ref bool __result)
        {
            if (!Enabled || !RuntimeOn || __instance == null || readScrollProviders == null)
                return true;
            try
            {
                bool dragged = IsAnyScrollBarDragged(__instance);
                if (ShouldSuppressScrollValueSync(Enabled, RuntimeOn, dragged))
                {
                    __result = false;
                    return false;
                }
            }
            catch (Exception ex)
            {
                RecordFault("UpdateScrollValue", ex);
            }
            return true;
        }

        private static bool UpdateViewRectTransformPrefix(object __instance)
        {
            if (!Enabled || !RuntimeOn || __instance == null || updateViewRectFast == null)
                return true;
            try
            {
                int res = updateViewRectFast(__instance);
                if (res == 1)
                    Interlocked.Increment(ref SkippedRectTransformWrites);
                return false;
            }
            catch (Exception ex)
            {
                RecordFault("UpdateViewRectTransform", ex);
                return true;
            }
        }

        private static bool SetContentPositionPrefix(object __instance, float position)
        {
            if (!Enabled || !RuntimeOn || __instance == null ||
                readScrollContent == null || readScrollSettings == null || getVector2FromFloat == null)
            {
                return true;
            }
            try
            {
                RectTransform content = readScrollContent(__instance) as RectTransform;
                object settings = readScrollSettings(__instance);
                if (content == null || settings == null) return true;

                Vector2 anchor = new Vector2(0f, 1f);
                Vector2 pos = getVector2FromFloat(settings, position);
                bool changed = false;

                if (content.anchorMin != anchor) { content.anchorMin = anchor; changed = true; }
                if (content.anchorMax != anchor) { content.anchorMax = anchor; changed = true; }
                if (content.offsetMin != pos) { content.offsetMin = pos; changed = true; }
                if (content.offsetMax != pos) { content.offsetMax = pos; changed = true; }

                if (!changed)
                    Interlocked.Increment(ref SkippedRectTransformWrites);

                return false;
            }
            catch (Exception ex)
            {
                RecordFault("SetContentPosition", ex);
                return true;
            }
        }

        private static void UpdateUsuallyPrefix(object __instance)
        {
            if (!Enabled || !RuntimeOn || __instance == null ||
                readWalkerBuffer == null || readWalkerLayoutEngine == null || isInFieldOfViewFast == null)
            {
                return;
            }

            try
            {
                if (!(readWalkerBuffer(__instance) is IList buffer) || buffer.Count == 0)
                    return;
                object engine = readWalkerLayoutEngine(__instance);
                if (engine == null) return;
                int removed = FilterVisibleBufferEntries(buffer, engine, isInFieldOfViewFast);
                if (removed > 0)
                    Interlocked.Add(ref PreventedVisibleViewSteals, removed);
            }
            catch (Exception ex)
            {
                RecordFault("UpdateUsually", ex);
            }
        }

        private static MethodInfo FindSingleParamMethod(Type type, string name)
        {
            if (type == null) return null;
            return type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                .FirstOrDefault(m => m.Name == name && !m.ContainsGenericParameters && m.GetParameters().Length == 1);
        }

        private static PropertyInfo ResolveInterfaceProperty(Type type, string propName)
        {
            if (type == null) return null;
            PropertyInfo prop = AccessTools.Property(type, propName);
            if (prop != null) return prop;
            Type[] interfaces = type.GetInterfaces();
            for (int i = 0; i < interfaces.Length; i++)
            {
                prop = AccessTools.Property(interfaces[i], propName);
                if (prop != null) return prop;
            }
            return null;
        }

        private static void TryInstallHoverAndInfoPatches()
        {
            try
            {
                Type hasVmIface = ResolveType("Owlcat.Runtime.UI.MVVM.IHasViewModel", "Owlcat.Runtime.UI");
                Type delayedInvokerType = ResolveType("Owlcat.Runtime.UniRx.DelayedInvoker", "Owlcat.Runtime.UniRx");
                Type scrollHandlerType = ResolveType("Owlcat.Runtime.UI.VirtualListSystem.ScrollHandler", "Owlcat.Runtime.UI");
                Type virtualListElementType = ResolveType("Owlcat.Runtime.UI.VirtualListSystem.VirtualListElement", "Owlcat.Runtime.UI");
                Type scrollRectExtType = AccessTools.TypeByName("Kingmaker.UI.Common.ScrollRectExtended");

                classItemViewType = AccessTools.TypeByName("Kingmaker.UI.MVVM._PCView.CharGen.Phases.Class.CharGenClassSelectorItemPCView");
                Type classItemVmType = AccessTools.TypeByName("Kingmaker.UI.MVVM._VM.CharGen.Phases.Class.CharGenClassSelectorItemVM");
                Type featureItemViewType = AccessTools.TypeByName("Kingmaker.UI.MVVM._PCView.CharGen.Phases.FeatureSelector.CharGenFeatureSelectorItemPCView");
                Type featureItemVmType = AccessTools.TypeByName("Kingmaker.UI.MVVM._VM.CharGen.Phases.FeatureSelector.CharGenFeatureSelectorItemVM");
                Type spellItemViewType = AccessTools.TypeByName("Kingmaker.UI.MVVM._PCView.CharGen.Phases.Spells.CharGenSpellSelectorItemPCView");
                Type spellItemVmType = AccessTools.TypeByName("Kingmaker.UI.MVVM._VM.CharGen.Phases.Spells.CharGenSpellSelectorItemVM");
                Type raceItemViewType = AccessTools.TypeByName("Kingmaker.UI.MVVM._PCView.CharGen.Phases.Race.CharGenRaceSelectorItemPCView");
                Type raceItemVmType = AccessTools.TypeByName("Kingmaker.UI.MVVM._VM.CharGen.Phases.Race.CharGenRaceSelectorItemVM");
                Type classPhaseDetailedViewType = AccessTools.TypeByName("Kingmaker.UI.MVVM._PCView.CharGen.Phases.Class.CharGenClassPhaseDetailedPCView");
                Type featurePhaseDetailedViewType = AccessTools.TypeByName("Kingmaker.UI.MVVM._PCView.CharGen.Phases.FeatureSelector.CharGenFeatureSelectorPhaseDetailedPCView");
                Type racePhaseDetailedViewType = AccessTools.TypeByName("Kingmaker.UI.MVVM._PCView.CharGen.Phases.Race.CharGenRacePhaseDetailedPCView");

                getViewModelMethod = hasVmIface == null ? null : AccessTools.DeclaredMethod(hasVmIface, "GetViewModel", Type.EmptyTypes);
                invokeInTimeMethod = delayedInvokerType == null
                    ? null
                    : AccessTools.DeclaredMethod(delayedInvokerType, "InvokeInTime", new[] { typeof(Action), typeof(float), typeof(bool) });

                MethodInfo scrollHandlerOnScroll = FindSingleParamMethod(scrollHandlerType, "OnScroll");
                MethodInfo scrollRectOnScroll = FindSingleParamMethod(scrollRectExtType, "OnScroll");
                MethodInfo virtualListDetachView = virtualListElementType == null
                    ? null
                    : AccessTools.DeclaredMethod(virtualListElementType, "DetachView", Type.EmptyTypes);

                MethodInfo classEnter = FindSingleParamMethod(classItemViewType, "OnPointerEnter");
                MethodInfo classExit = FindSingleParamMethod(classItemViewType, "OnPointerExit");
                classItemPointerHoverField = classItemViewType == null ? null : AccessTools.Field(classItemViewType, "m_PointerIsHover");
                classItemTooltipDelayField = classItemViewType == null ? null : AccessTools.Field(classItemViewType, "m_TooltipDelay");
                classItemVmUpdateTooltipMethod = classItemVmType == null ? null : AccessTools.DeclaredMethod(classItemVmType, "UpdateTooltipTemplate", Type.EmptyTypes);

                MethodInfo featureEnter = FindSingleParamMethod(featureItemViewType, "OnPointerEnter");
                featureItemVmTryShowMethod = featureItemVmType == null ? null : AccessTools.DeclaredMethod(featureItemVmType, "TryShowTooltip", Type.EmptyTypes);
                MethodInfo spellEnter = FindSingleParamMethod(spellItemViewType, "OnPointerEnter");
                spellItemVmTryShowMethod = spellItemVmType == null ? null : AccessTools.DeclaredMethod(spellItemVmType, "TryShowTooltip", Type.EmptyTypes);
                MethodInfo raceEnter = FindSingleParamMethod(raceItemViewType, "OnPointerEnter");
                raceItemVmTryShowMethod = raceItemVmType == null ? null : AccessTools.DeclaredMethod(raceItemVmType, "TryShowTooltip", Type.EmptyTypes);

                MethodInfo classPhaseExit = FindSingleParamMethod(classPhaseDetailedViewType, "OnPointerExit");
                MethodInfo featurePhaseExit = FindSingleParamMethod(featurePhaseDetailedViewType, "OnPointerExit");
                MethodInfo racePhaseExit = FindSingleParamMethod(racePhaseDetailedViewType, "OnPointerExit");

                if (getViewModelMethod != null &&
                    invokeInTimeMethod != null &&
                    scrollHandlerOnScroll != null &&
                    scrollRectOnScroll != null &&
                    virtualListDetachView != null &&
                    classEnter != null &&
                    classExit != null &&
                    classItemPointerHoverField != null &&
                    classItemTooltipDelayField != null &&
                    classItemVmUpdateTooltipMethod != null &&
                    featureEnter != null &&
                    featureItemVmTryShowMethod != null &&
                    spellEnter != null &&
                    spellItemVmTryShowMethod != null &&
                    raceEnter != null &&
                    raceItemVmTryShowMethod != null &&
                    classPhaseExit != null &&
                    featurePhaseExit != null &&
                    racePhaseExit != null)
                {
                    var onWheelPrefix = new HarmonyMethod(typeof(FastCharGenAndLevelUp), nameof(OnWheelScrollPrefix)) { priority = Priority.First };
                    harmony.Patch(scrollHandlerOnScroll, prefix: onWheelPrefix);
                    harmony.Patch(scrollRectOnScroll, prefix: onWheelPrefix);
                    harmony.Patch(
                        virtualListDetachView,
                        postfix: new HarmonyMethod(typeof(FastCharGenAndLevelUp), nameof(VirtualListDetachViewPostfix)) { priority = Priority.First });

                    harmony.Patch(
                        classEnter,
                        prefix: new HarmonyMethod(typeof(FastCharGenAndLevelUp), nameof(ClassItemPointerEnterPrefix)) { priority = Priority.First });
                    harmony.Patch(
                        classExit,
                        postfix: new HarmonyMethod(typeof(FastCharGenAndLevelUp), nameof(ClassItemPointerExitPostfix)) { priority = Priority.First });

                    harmony.Patch(
                        featureEnter,
                        prefix: new HarmonyMethod(typeof(FastCharGenAndLevelUp), nameof(FeatureItemPointerEnterPrefix)) { priority = Priority.First });
                    harmony.Patch(
                        spellEnter,
                        prefix: new HarmonyMethod(typeof(FastCharGenAndLevelUp), nameof(SpellItemPointerEnterPrefix)) { priority = Priority.First });
                    harmony.Patch(
                        raceEnter,
                        prefix: new HarmonyMethod(typeof(FastCharGenAndLevelUp), nameof(RaceItemPointerEnterPrefix)) { priority = Priority.First });

                    var phaseExitPrefix = new HarmonyMethod(typeof(FastCharGenAndLevelUp), nameof(PhaseListPointerExitPrefix)) { priority = Priority.First };
                    harmony.Patch(classPhaseExit, prefix: phaseExitPrefix);
                    harmony.Patch(featurePhaseExit, prefix: phaseExitPrefix);
                    harmony.Patch(racePhaseExit, prefix: phaseExitPrefix);

                    HoverTooltipPatched = true;
                }
            }
            catch (Exception ex)
            {
                RecordFault("TryInstallHoverPatches", ex);
            }

            try
            {
                Type infoSectionVmType = AccessTools.TypeByName("Kingmaker.UI.MVVM._VM.InfoWindow.InfoSectionVM");
                Type infoBaseVmType = AccessTools.TypeByName("Kingmaker.UI.MVVM._VM.InfoWindow.InfoBaseVM");
                if (infoSectionVmType != null && infoBaseVmType != null)
                {
                    MethodInfo setTemplate = FindSingleParamMethod(infoSectionVmType, "SetTemplate");
                    infoSectionTooltipField = AccessTools.Field(infoSectionVmType, "m_TooltipTemplate");
                    infoSectionInfoVmProp = AccessTools.Property(infoSectionVmType, "InfoVM");
                    infoSectionTooltipValueProp = ResolveInterfaceProperty(infoSectionTooltipField?.FieldType, "Value");
                    infoSectionBodyValueProp = ResolveInterfaceProperty(infoSectionInfoVmProp?.PropertyType, "Value");
                    infoBaseMainTemplateProp = AccessTools.Property(infoBaseVmType, "MainTemplate");

                    tooltipLevelUpType = AccessTools.TypeByName("Kingmaker.UI.MVVM._VM.Tooltip.Templates.TooltipTemplateLevelUp");
                    Type levelUpInfoType = AccessTools.TypeByName("Kingmaker.UI.MVVM._VM.Tooltip.Templates.LevelUpInformation");
                    classInfoType = AccessTools.TypeByName("Kingmaker.UI.MVVM._VM.Tooltip.Templates.ClassInformation");
                    classBuildInfoType = AccessTools.TypeByName("Kingmaker.UI.MVVM._VM.Tooltip.Templates.ClassBuildInformation");
                    readTooltipLevelUpInfo = tooltipLevelUpType == null ? null : FieldReader<object>(tooltipLevelUpType, "LevelupInfo");
                    readLevelUpInfoUnit = levelUpInfoType == null ? null : FieldReader<object>(levelUpInfoType, "Unit");
                    readLevelUpInfoState = levelUpInfoType == null ? null : FieldReader<object>(levelUpInfoType, "LevelUpState");
                    readLevelUpInfoParentSel = levelUpInfoType == null ? null : FieldReader<object>(levelUpInfoType, "ParentFeatureSelection");
                    readClassInfoClass = classInfoType == null ? null : FieldReader<object>(classInfoType, "Class");
                    readClassInfoArchetype = classInfoType == null ? null : FieldReader<object>(classInfoType, "Archetype");
                    readClassInfoLevel = classInfoType == null ? null : FieldReader<int?>(classInfoType, "ClassLevel");
                    readClassInfoPrereqDone = classInfoType == null ? null : FieldReader<bool>(classInfoType, "PrerequisitesDone");
                    readClassBuildInfoController = classBuildInfoType == null ? null : FieldReader<object>(classBuildInfoType, "LevelUpController");
                    readClassBuildInfoShowAuto = classBuildInfoType == null ? null : FieldReader<bool>(classBuildInfoType, "ShowAutoLevelup");

                    if (setTemplate != null &&
                        infoSectionTooltipField != null &&
                        infoSectionInfoVmProp != null &&
                        infoSectionTooltipValueProp != null &&
                        infoSectionBodyValueProp != null &&
                        infoBaseMainTemplateProp != null)
                    {
                        harmony.Patch(
                            setTemplate,
                            prefix: new HarmonyMethod(typeof(FastCharGenAndLevelUp), nameof(InfoSectionSetTemplatePrefix)) { priority = Priority.First });
                        InfoSectionDedupPatched = true;
                    }
                }
            }
            catch (Exception ex)
            {
                RecordFault("TryInstallInfoSectionDedup", ex);
            }
        }

        private static void CancelPendingHoverTimer(bool countAsDebounced)
        {
            IDisposable timer = pendingHoverTimer;
            pendingHoverTimer = null;
            pendingHoverView = null;
            if (timer != null)
            {
                if (countAsDebounced)
                    Interlocked.Increment(ref DebouncedHoverTooltips);
                try { timer.Dispose(); }
                catch { }
            }
        }

        private static void DisposeFieldTooltipDelay(object view)
        {
            if (view == null || classItemTooltipDelayField == null) return;
            if (classItemTooltipDelayField.GetValue(view) is IDisposable oldDelay)
            {
                classItemTooltipDelayField.SetValue(view, null);
                try { oldDelay.Dispose(); }
                catch { }
            }
        }

        private static void ScheduleDebouncedHover(object view, object capturedVm, MethodInfo showMethod, bool requirePointerHoverFlag, float delaySeconds)
        {
            CancelPendingHoverTimer(countAsDebounced: false);
            if (invokeInTimeMethod == null || view == null || capturedVm == null || showMethod == null || getViewModelMethod == null)
                return;

            Action callback = () =>
            {
                if (ReferenceEquals(pendingHoverView, view))
                {
                    pendingHoverTimer = null;
                    pendingHoverView = null;
                }
                if (!Enabled || !RuntimeOn) return;

                try
                {
                    if (view is MonoBehaviour mb && (mb == null || !mb.isActiveAndEnabled))
                        return;
                    if (requirePointerHoverFlag && classItemPointerHoverField != null && !(bool)classItemPointerHoverField.GetValue(view))
                        return;
                    if (!ReferenceEquals(getViewModelMethod.Invoke(view, null), capturedVm))
                        return;
                    if (IsMouseWheelScrollActive(Stopwatch.GetTimestamp(), Volatile.Read(ref lastMouseWheelScrollTicks), Stopwatch.Frequency, MouseWheelHoverCooldownMs))
                    {
                        Interlocked.Increment(ref DebouncedHoverTooltips);
                        return;
                    }
                    showMethod.Invoke(capturedVm, null);
                }
                catch (Exception ex)
                {
                    RecordFault("DebouncedHoverCallback", ex);
                }
            };

            IDisposable handle = invokeInTimeMethod.Invoke(null, new object[] { callback, delaySeconds, true }) as IDisposable;
            pendingHoverTimer = handle;
            pendingHoverView = view;

            if (requirePointerHoverFlag && classItemTooltipDelayField != null)
            {
                DisposeFieldTooltipDelay(view);
                classItemTooltipDelayField.SetValue(view, handle);
            }
        }

        private static void OnWheelScrollPrefix()
        {
            if (!Enabled || !RuntimeOn) return;
            Volatile.Write(ref lastMouseWheelScrollTicks, Stopwatch.GetTimestamp());
            CancelPendingHoverTimer(countAsDebounced: true);
        }

        private static bool PhaseListPointerExitPrefix()
        {
            bool wheelActive = IsMouseWheelScrollActive(
                Stopwatch.GetTimestamp(),
                Volatile.Read(ref lastMouseWheelScrollTicks),
                Stopwatch.Frequency,
                MouseWheelHoverCooldownMs);

            CancelPendingHoverTimer(countAsDebounced: false);
            if (ShouldSuppressPhasePointerExit(Enabled, RuntimeOn, wheelActive))
            {
                Interlocked.Increment(ref DebouncedHoverTooltips);
                return false;
            }
            return true;
        }

        private static bool ClassItemPointerEnterPrefix(object __instance)
        {
            if (!Enabled || !RuntimeOn || __instance == null ||
                classItemPointerHoverField == null || getViewModelMethod == null ||
                classItemVmUpdateTooltipMethod == null || invokeInTimeMethod == null)
            {
                return true;
            }

            try
            {
                classItemPointerHoverField.SetValue(__instance, true);
                object vm = getViewModelMethod.Invoke(__instance, null);
                if (vm != null)
                {
                    bool wheelActive = IsMouseWheelScrollActive(
                        Stopwatch.GetTimestamp(),
                        Volatile.Read(ref lastMouseWheelScrollTicks),
                        Stopwatch.Frequency,
                        MouseWheelHoverCooldownMs);
                    ScheduleDebouncedHover(
                        __instance,
                        vm,
                        classItemVmUpdateTooltipMethod,
                        requirePointerHoverFlag: true,
                        delaySeconds: SelectHoverDebounceSeconds(wheelActive));
                }
                return false;
            }
            catch (Exception ex)
            {
                RecordFault("ClassItemPointerEnter", ex);
                return true;
            }
        }

        private static void ClassItemPointerExitPostfix(object __instance)
        {
            if (__instance == null) return;
            try
            {
                if (ReferenceEquals(pendingHoverView, __instance))
                    CancelPendingHoverTimer(countAsDebounced: false);
                DisposeFieldTooltipDelay(__instance);
            }
            catch (Exception ex)
            {
                RecordFault("ClassItemPointerExit", ex);
            }
        }

        private static void VirtualListDetachViewPostfix(object __result)
        {
            if (__result == null) return;
            try
            {
                if (ReferenceEquals(pendingHoverView, __result))
                    CancelPendingHoverTimer(countAsDebounced: false);
                if (classItemViewType != null && classItemViewType.IsInstanceOfType(__result))
                {
                    if (classItemPointerHoverField != null)
                        classItemPointerHoverField.SetValue(__result, false);
                    DisposeFieldTooltipDelay(__result);
                }
            }
            catch (Exception ex)
            {
                RecordFault("VirtualListDetachView", ex);
            }
        }

        private static bool HandleImmediateHoverEnter(object view, MethodInfo tryShowMethod)
        {
            bool wheelActive = IsMouseWheelScrollActive(
                Stopwatch.GetTimestamp(),
                Volatile.Read(ref lastMouseWheelScrollTicks),
                Stopwatch.Frequency,
                MouseWheelHoverCooldownMs);

            if (!ShouldDeferImmediateHoverTooltip(Enabled, RuntimeOn, wheelActive))
            {
                CancelPendingHoverTimer(countAsDebounced: false);
                return true;
            }

            if (view == null || getViewModelMethod == null || tryShowMethod == null)
                return true;

            try
            {
                object vm = getViewModelMethod.Invoke(view, null);
                if (vm != null)
                {
                    ScheduleDebouncedHover(view, vm, tryShowMethod, requirePointerHoverFlag: false, delaySeconds: WheelHoverDebounceSeconds);
                    Interlocked.Increment(ref DebouncedHoverTooltips);
                }
                return false;
            }
            catch (Exception ex)
            {
                RecordFault("HandleImmediateHoverEnter", ex);
                return true;
            }
        }

        private static bool FeatureItemPointerEnterPrefix(object __instance) =>
            HandleImmediateHoverEnter(__instance, featureItemVmTryShowMethod);

        private static bool SpellItemPointerEnterPrefix(object __instance) =>
            HandleImmediateHoverEnter(__instance, spellItemVmTryShowMethod);

        private static bool RaceItemPointerEnterPrefix(object __instance) =>
            HandleImmediateHoverEnter(__instance, raceItemVmTryShowMethod);

        private static bool AreSameLevelUpClassTemplate(object existingTemplate, object newTemplate)
        {
            if (existingTemplate == null || newTemplate == null ||
                tooltipLevelUpType == null || classInfoType == null || readTooltipLevelUpInfo == null ||
                readLevelUpInfoUnit == null || readLevelUpInfoState == null || readLevelUpInfoParentSel == null ||
                readClassInfoClass == null || readClassInfoArchetype == null ||
                readClassInfoLevel == null || readClassInfoPrereqDone == null)
            {
                return false;
            }

            Type typeA = existingTemplate.GetType();
            Type typeB = newTemplate.GetType();
            if (typeA != typeB || !tooltipLevelUpType.IsInstanceOfType(existingTemplate))
                return false;

            object infoA = readTooltipLevelUpInfo(existingTemplate);
            object infoB = readTooltipLevelUpInfo(newTemplate);
            if (infoA == null || infoB == null || !classInfoType.IsInstanceOfType(infoA) || !classInfoType.IsInstanceOfType(infoB))
                return false;

            bool isBuildA = classBuildInfoType != null && classBuildInfoType.IsInstanceOfType(infoA);
            bool isBuildB = classBuildInfoType != null && classBuildInfoType.IsInstanceOfType(infoB);
            object ctrlA = isBuildA && readClassBuildInfoController != null ? readClassBuildInfoController(infoA) : null;
            object ctrlB = isBuildB && readClassBuildInfoController != null ? readClassBuildInfoController(infoB) : null;
            bool showAutoA = isBuildA && readClassBuildInfoShowAuto != null && readClassBuildInfoShowAuto(infoA);
            bool showAutoB = isBuildB && readClassBuildInfoShowAuto != null && readClassBuildInfoShowAuto(infoB);

            return AreClassTooltipIdentitiesEqual(
                typeA,
                typeB,
                readClassInfoClass(infoA),
                readClassInfoClass(infoB),
                readClassInfoArchetype(infoA),
                readClassInfoArchetype(infoB),
                readClassInfoLevel(infoA),
                readClassInfoLevel(infoB),
                readClassInfoPrereqDone(infoA),
                readClassInfoPrereqDone(infoB),
                readLevelUpInfoUnit(infoA),
                readLevelUpInfoUnit(infoB),
                readLevelUpInfoState(infoA),
                readLevelUpInfoState(infoB),
                readLevelUpInfoParentSel(infoA),
                readLevelUpInfoParentSel(infoB),
                isBuildA,
                isBuildB,
                ctrlA,
                ctrlB,
                showAutoA,
                showAutoB);
        }

        private static bool InfoSectionSetTemplatePrefix(object __instance, object template)
        {
            if (!Enabled || !RuntimeOn || __instance == null ||
                infoSectionInfoVmProp == null || infoSectionBodyValueProp == null || infoBaseMainTemplateProp == null)
            {
                return true;
            }

            try
            {
                object reactiveInfoVm = infoSectionInfoVmProp.GetValue(__instance, null);
                object currentBody = reactiveInfoVm == null ? null : infoSectionBodyValueProp.GetValue(reactiveInfoVm, null);
                object currentMainTemplate = currentBody == null ? null : infoBaseMainTemplateProp.GetValue(currentBody, null);

                object reactiveTemplate = infoSectionTooltipField?.GetValue(__instance);
                object currentTooltipPropVal = reactiveTemplate == null ? null : infoSectionTooltipValueProp?.GetValue(reactiveTemplate, null);

                bool sameTemplate = template != null && (ReferenceEquals(currentMainTemplate, template) || AreSameLevelUpClassTemplate(currentMainTemplate, template));
                bool bothNull = template == null && currentBody == null && currentTooltipPropVal == null;
                if (ShouldSkipInfoSectionRebuild(Enabled, RuntimeOn, sameTemplate, bothNull))
                {
                    Interlocked.Increment(ref SkippedDuplicateInfoRebuilds);
                    return false;
                }
            }
            catch (Exception ex)
            {
                RecordFault("InfoSectionSetTemplate", ex);
            }

            return true;
        }

        private static void RecordFault(string source, Exception ex)
        {
            Interlocked.Increment(ref Faults);
            LastError = ex;
            try { entry?.Logger?.Log("FastCharGenAndLevelUp (" + source + "): " + ex); } catch { }
        }
    }
}
