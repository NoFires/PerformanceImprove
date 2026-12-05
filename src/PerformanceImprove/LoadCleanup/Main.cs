using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Kingmaker;
using Kingmaker.Blueprints.Area;
using Kingmaker.EntitySystem.Persistence;
using UnityEngine;
using UnityEngine.Profiling;
using UnityModManagerNet;

namespace PerformanceImprove.LoadCleanup
{
    /// <summary>
    /// Game.LoadArea registers UnloadUnusedAssetsCoroutine twice for every transition.
    /// For a normal area transition (no SaveInfo) both are created before the new area is loaded,
    /// so the second repeats a full CleanupLoadedCache + GC.Collect + UnloadUnusedAssets pass with
    /// nothing new in between (2026-10-21 logs: 2.71-2.94 s per call).
    /// For a save load the first pass runs before SaveManager.LoadRoutine and the second after it;
    /// the first one only frees assets the second pass would free anyway, so it can be skipped on
    /// machines with enough memory (default off, gated at 12 GB).
    /// </summary>
    internal static class Main
    {
        private const string Owner = "PerformanceImprove.LoadCleanup";
        internal const int SaveLoadSkipMinimumMemoryMb = 12000;
        internal const int SmartUnloadMinimumMemoryMb = 16000;
        internal const long SmartUnloadMaxReservedMb = 4096;
        internal const long SmartUnloadMaxMonoHeapMb = 3072;
        internal const int SmartUnloadMaxConsecutiveSkips = 3;
        private static readonly Type[] LoadAreaSignature =
        {
            typeof(BlueprintArea), typeof(BlueprintAreaEnterPoint), typeof(AutoSaveMode),
            typeof(bool), typeof(SaveInfo), typeof(Action)
        };

        private static UnityModManager.ModEntry entry;
        private static Harmony harmony;
        private static bool enabled;
        private static volatile bool skipNormalSecond = true;
        private static volatile bool skipSaveLoadFirst;
        private static volatile bool deferAreaAssetUnload;
        private static int consecutiveSmartSkips;
        private static Type cleanupIteratorType;
        internal static long Skipped;
        internal static long SkippedSaveLoad;
        internal static long SkippedSmartArea;
        internal static int ConsecutiveSmartSkips => consecutiveSmartSkips;

        internal static bool Initialize(UnityModManager.ModEntry modEntry)
        {
            entry = modEntry;
            try
            {
                MethodInfo loadArea = AccessTools.Method(typeof(Game), "LoadArea", LoadAreaSignature);
                if (loadArea == null)
                    throw new MissingMethodException("Kingmaker.Game.LoadArea(BlueprintArea, BlueprintAreaEnterPoint, AutoSaveMode, bool, SaveInfo, Action)");
                MethodInfo unload = AccessTools.Method(typeof(Game), "UnloadUnusedAssetsCoroutine", Type.EmptyTypes);
                if (unload == null || unload.ReturnType != typeof(IEnumerator<object>))
                    throw new MissingMethodException("Kingmaker.Game.UnloadUnusedAssetsCoroutine(): IEnumerator<object>");
                // The factory call is inlined into LoadArea in the shipping build (the prefix below never
                // fires), so the skip is also applied where the loading manager receives each process.
                Type loadingType = AccessTools.TypeByName("Kingmaker.EntitySystem.Persistence.LoadingProcess");
                if (loadingType == null)
                    throw new TypeLoadException("Kingmaker.EntitySystem.Persistence.LoadingProcess");
                MethodInfo start = AccessTools.Method(loadingType, "StartLoadingProcess",
                    new[] { typeof(IEnumerator), typeof(Action), typeof(LoadingProcessTag), typeof(Func<IDisposable>) });
                if (start == null)
                    throw new MissingMethodException(loadingType.FullName + ".StartLoadingProcess(IEnumerator, Action, LoadingProcessTag, Func<IDisposable>)");
                cleanupIteratorType = FindCleanupIteratorType();
                if (cleanupIteratorType == null)
                    throw new MissingMethodException("Kingmaker.Game+<UnloadUnusedAssetsCoroutine>d__*");

                harmony = new Harmony(Owner);
                harmony.Patch(loadArea,
                    prefix: new HarmonyMethod(typeof(Main), nameof(LoadAreaPrefix)) { priority = Priority.First },
                    finalizer: new HarmonyMethod(typeof(Main), nameof(LoadAreaFinalizer)) { priority = Priority.Last });
                harmony.Patch(start,
                    prefix: new HarmonyMethod(typeof(Main), nameof(StartProcessPrefix)) { priority = Priority.First });
                enabled = true;
                TextureBurst.RuntimeOn = true;
                SaveUpgrade.RuntimeOn = true;
                LegacyEnchantmentTolerance.RuntimeOn = true;
                FastReflectionBake.RuntimeOn = true;
                LazyPlaceholderLevelUp.RuntimeOn = true;
                StartupModOptimizer.RuntimeOn = true;
                SelectionOvertipFix.RuntimeOn = true;
                DeadCorpseCleanup.RuntimeOn = true;
                FastCharGenAndLevelUp.RuntimeOn = true;
                FastFontRendering.RuntimeOn = true;
                FastBlueprintLoading.RuntimeOn = true;
                SaveGcSkip.RuntimeOn = true;
                if (!TextureBurst.Initialize(entry, TextureBurst.Enabled, TextureBurst.Burst))
                    entry?.Logger.Log("Texture wait burst could not be installed; cleanup skip keeps working.");
                if (!SaveUpgrade.Initialize(entry, SaveUpgrade.Enabled))
                    entry?.Logger.Log("Save-upgrade fast path could not be installed; other features keep working.");
                if (!LegacyEnchantmentTolerance.Initialize(entry, LegacyEnchantmentTolerance.Enabled))
                    entry?.Logger.Log("Legacy enchantment tolerance could not be installed; other features keep working.");
                if (!FastReflectionBake.Initialize(entry, FastReflectionBake.Enabled))
                    entry?.Logger.Log("Reflection probe acceleration could not be installed; other features keep working.");
                if (!LazyPlaceholderLevelUp.Initialize(entry, LazyPlaceholderLevelUp.Enabled))
                    entry?.Logger.Log("Lazy placeholder level-up could not be installed; other features keep working.");
                if (!StartupModOptimizer.Initialize(entry, StartupModOptimizer.DeferCnpEnabled, StartupModOptimizer.FastCodexEnabled))
                    entry?.Logger.Log("Startup mod optimizer could not be installed; other features keep working.");
                if (!SelectionOvertipFix.Initialize(entry, SelectionOvertipFix.Enabled))
                    entry?.Logger.Log("Selection/overtip fix could not be installed; other features keep working.");
                if (!DeadCorpseCleanup.Initialize(entry, DeadCorpseCleanup.Enabled))
                    entry?.Logger.Log("Dead corpse cleanup could not be installed; other features keep working.");
                if (!FastCharGenAndLevelUp.Initialize(entry, FastCharGenAndLevelUp.Enabled))
                    entry?.Logger.Log("Fast CharGen/Level-Up could not be installed; other features keep working.");
                if (!FastFontRendering.Initialize(entry, FastFontRendering.Enabled))
                    entry?.Logger.Log("Fast font rendering could not be installed; other features keep working.");
                if (!FastBlueprintLoading.Initialize(entry, FastBlueprintLoading.Enabled))
                    entry?.Logger.Log("Fast blueprint loading could not be installed; other features keep working.");
                if (!SaveGcSkip.Initialize(entry, SaveGcSkip.Enabled))
                    entry?.Logger.Log("Save GC skip could not be installed; other features keep working.");
                entry?.Logger.Log("Area-load cleanup skip controller installed (normal duplicate skip=" + skipNormalSecond
                    + ", save-load first pass only on >= " + SaveLoadSkipMinimumMemoryMb + " MB).");
                return true;
            }
            catch (Exception ex)
            {
                enabled = false;
                harmony?.UnpatchAll(Owner);
                harmony = null;
                entry.Logger.LogException(ex);
                return false;
            }
        }

        internal static bool Toggle(bool value)
        {
            enabled = value;
            TextureBurst.RuntimeOn = value;
            SaveUpgrade.RuntimeOn = value;
            LegacyEnchantmentTolerance.RuntimeOn = value;
            FastReflectionBake.Toggle(value);
            LazyPlaceholderLevelUp.Toggle(value);
            StartupModOptimizer.Toggle(value);
            SelectionOvertipFix.Toggle(value);
            DeadCorpseCleanup.Toggle(value);
            FastCharGenAndLevelUp.Toggle(value);
            FastFontRendering.Toggle(value);
            FastBlueprintLoading.Toggle(value);
            SaveGcSkip.Toggle(value);
            if (!value)
            {
                consecutiveSmartSkips = 0;
                State.End();
            }
            return true;
        }

        internal static bool ConfigureTexture(bool enabled, int burst)
        {
            return TextureBurst.Configure(enabled, burst);
        }

        internal static bool ConfigureSaveUpgrade(bool enabled)
        {
            return SaveUpgrade.Configure(enabled);
        }

        internal static bool ConfigureLegacyTolerance(bool enabled)
        {
            return LegacyEnchantmentTolerance.Configure(enabled);
        }

        internal static bool ConfigureReflectionBake(bool enabled)
        {
            return FastReflectionBake.Configure(enabled);
        }

        internal static bool ConfigureLazyPlaceholderLevelUp(bool enabled)
        {
            return LazyPlaceholderLevelUp.Configure(enabled);
        }

        internal static void ConfigureStartupModOpts(bool deferCnp, bool fastCodex)
        {
            StartupModOptimizer.Configure(deferCnp, fastCodex);
        }

        internal static bool ConfigureSelectionOvertipFix(bool enabled)
        {
            return SelectionOvertipFix.Configure(enabled);
        }

        internal static bool ConfigureDeadCorpseCleanup(bool enabled)
        {
            return DeadCorpseCleanup.Configure(enabled);
        }

        internal static bool ConfigureSmartAssetUnload(bool enabled)
        {
            deferAreaAssetUnload = enabled;
            if (!enabled) consecutiveSmartSkips = 0;
            return enabled && SafeReadSystemMemoryMb() >= SmartUnloadMinimumMemoryMb;
        }

        internal static bool ConfigureFastCharGen(bool enabled)
        {
            return FastCharGenAndLevelUp.Configure(enabled);
        }

        internal static bool ConfigureFastFontRendering(bool enabled)
        {
            return FastFontRendering.Configure(enabled);
        }

        internal static bool ConfigureFastBlueprintLoading(bool enabled)
        {
            return FastBlueprintLoading.Configure(enabled);
        }

        internal static bool ConfigureSkipSaveGc(bool enabled)
        {
            return SaveGcSkip.Configure(enabled);
        }

        internal static bool ConfigureDistantReflectionBake(bool enabled)
        {
            return FastReflectionBake.ConfigureDistantDeferral(enabled);
        }

        internal static void Tick()
        {
            FastReflectionBake.Tick();
        }

        internal static long PumpedTextures => TextureBurst.Pumped;
        internal static long SkippedUpgradeFiles => SaveUpgrade.SkippedFiles;
        internal static long SkippedUpgradeMegabytes => SaveUpgrade.SkippedChars / (1024 * 1024);
        internal static long SuppressedLegacyEnchantments => LegacyEnchantmentTolerance.Suppressed;
        internal static long AcceleratedReflectionBakes => FastReflectionBake.AcceleratedBakes;
        internal static long DeferredPlaceholderUnits => LazyPlaceholderLevelUp.DeferredUnits;
        internal static long DeferredPlaceholderHidden => LazyPlaceholderLevelUp.DeferredHidden;
        internal static long DeferredPlaceholderDead => LazyPlaceholderLevelUp.DeferredDead;
        internal static long DeferredPlaceholderHub => LazyPlaceholderLevelUp.DeferredHub;
        internal static long MaterializedPlaceholderUnits => LazyPlaceholderLevelUp.MaterializedUnits;
        internal static long LazyPlaceholderFaults => LazyPlaceholderLevelUp.Faults;
        internal static bool CnpPatched => StartupModOptimizer.CnpPatched;
        internal static bool CnpDeferred => StartupModOptimizer.CnpDeferred;
        internal static bool CnpMaterialized => StartupModOptimizer.CnpMaterialized;
        internal static long CnpMaterializeMs => StartupModOptimizer.CnpMaterializeMs;
        internal static bool CodexPatched => StartupModOptimizer.CodexPatched;
        internal static long CodexLoadedBlueprints => StartupModOptimizer.CodexLoadedBlueprints;
        internal static long CodexLoadMs => StartupModOptimizer.CodexLoadMs;
        internal static long CodexFastAdds => StartupModOptimizer.CodexFastAdds;
        internal static long SkippedRedundantSelects => SelectionOvertipFix.SkippedRedundantSelects;
        internal static long SkippedInactiveOvertips => SelectionOvertipFix.SkippedInactiveOvertips;
        internal static long KilledTweenBatches => SelectionOvertipFix.KilledTweenBatches;
        internal static long RemovedDeadCorpses => DeadCorpseCleanup.RemovedCorpses;
        internal static long KeptSpecialCorpses => DeadCorpseCleanup.KeptSpecialCorpses;
        internal static long CleanedDeadCorpseAreas => DeadCorpseCleanup.CleanedAreas;
        internal static long DeferredDistantProbes => FastReflectionBake.DeferredDistantProbes;
        internal static long SkippedSaveGcs => SaveGcSkip.SkippedSaveGcs;
        internal static long SkippedPreviewRebuilds => FastCharGenAndLevelUp.SkippedPreviewRebuilds;
        internal static long ReusedRecommendationVms => FastCharGenAndLevelUp.ReusedRecommendationVms;
        internal static long SkippedSearchRebuilds => FastCharGenAndLevelUp.SkippedSearchRebuilds;
        internal static long SkippedStationaryScrollbarTicks => FastCharGenAndLevelUp.SkippedStationaryScrollbarTicks;
        internal static long SkippedRectTransformWrites => FastCharGenAndLevelUp.SkippedRectTransformWrites;
        internal static long PreventedVisibleViewSteals => FastCharGenAndLevelUp.PreventedVisibleViewSteals;
        internal static long DebouncedHoverTooltips => FastCharGenAndLevelUp.DebouncedHoverTooltips;
        internal static long SkippedDuplicateInfoRebuilds => FastCharGenAndLevelUp.SkippedDuplicateInfoRebuilds;
        internal static bool VirtualListPatched => FastCharGenAndLevelUp.VirtualListPatched;
        internal static bool HoverTooltipPatched => FastCharGenAndLevelUp.HoverTooltipPatched;
        internal static bool InfoSectionDedupPatched => FastCharGenAndLevelUp.InfoSectionDedupPatched;
        internal static long SkippedKerningRescans => FastFontRendering.SkippedKerningRescans;
        internal static long OptimizedFontAssets => FastFontRendering.OptimizedFontAssets;
        internal static long FontMapCacheHits => FastFontRendering.FontMapCacheHits;
        internal static long SkippedFontDiskSaves => FastFontRendering.SkippedFontDiskSaves;
        internal static long BatchedGlyphCalls => FastFontRendering.BatchedGlyphCalls;
        internal static long BatchedGlyphCount => FastFontRendering.BatchedGlyphCount;
        internal static long PrewarmedGlyphCount => FastFontRendering.PrewarmedGlyphCount;
        internal static bool FontModPatched => FastFontRendering.FontModPatched;
        internal static long FastBpObjectCreates => FastBlueprintLoading.FastObjectCreates;
        internal static long FastBpRefs => FastBlueprintLoading.FastBlueprintRefs;
        internal static long FastBpTypeLookups => FastBlueprintLoading.FastTypeLookups;
        internal static long InMemoryBpLoads => FastBlueprintLoading.InMemoryPackLoads;
        internal static long BpTagCacheHits => FastBlueprintLoading.TagCacheHits;

        internal static void ConfigureNormalSkip(bool skipNormalDuplicate)
        {
            skipNormalSecond = skipNormalDuplicate;
        }

        internal static bool Configure(bool skipFirstOnSaveLoad)
        {
            skipSaveLoadFirst = skipFirstOnSaveLoad;
            return ShouldSkipSaveLoadCleanup(skipFirstOnSaveLoad, SystemInfo.systemMemorySize);
        }

        /// <summary>Pure decision used by the prefix and by the offline checks.</summary>
        internal static bool ShouldSkipSaveLoadCleanup(bool configured, int systemMemoryMb)
        {
            return configured && systemMemoryMb >= SaveLoadSkipMinimumMemoryMb;
        }

        internal static bool ShouldDeferNormalFirstUnload(
            bool configured,
            bool skipNormalSecond,
            bool forceUnload,
            bool targetIsGlobalMap,
            int systemMemoryMb,
            long unityReservedMb,
            long monoHeapMb,
            int consecutiveSkips) =>
            configured && skipNormalSecond && !forceUnload && !targetIsGlobalMap &&
            systemMemoryMb >= SmartUnloadMinimumMemoryMb &&
            unityReservedMb >= 0 && unityReservedMb < SmartUnloadMaxReservedMb &&
            monoHeapMb >= 0 && monoHeapMb < SmartUnloadMaxMonoHeapMb &&
            consecutiveSkips < SmartUnloadMaxConsecutiveSkips;

        internal static bool Unload()
        {
            enabled = false;
            TextureBurst.Unload();
            SaveUpgrade.Unload();
            LegacyEnchantmentTolerance.Unload();
            FastReflectionBake.Unload();
            LazyPlaceholderLevelUp.Unload();
            StartupModOptimizer.Unload();
            SelectionOvertipFix.Unload();
            DeadCorpseCleanup.Unload();
            FastCharGenAndLevelUp.Unload();
            FastFontRendering.Unload();
            FastBlueprintLoading.Unload();
            SaveGcSkip.Unload();
            consecutiveSmartSkips = 0;
            State.End();
            harmony?.UnpatchAll(Owner);
            harmony = null;
            return true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int ReadUnitySystemMemoryMb() => SystemInfo.systemMemorySize;

        private static int SafeReadSystemMemoryMb()
        {
            try { return ReadUnitySystemMemoryMb(); }
            catch { return -1; }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadUnityProfilerMemoryMb(out long reservedMb, out long monoMb)
        {
            reservedMb = Profiler.GetTotalReservedMemoryLong() / (1024L * 1024L);
            monoMb = Profiler.GetMonoHeapSizeLong() / (1024L * 1024L);
        }

        private static void SafeReadMemoryMb(out long reservedMb, out long monoMb)
        {
            try
            {
                ReadUnityProfilerMemoryMb(out reservedMb, out monoMb);
            }
            catch
            {
                reservedMb = -1;
                monoMb = -1;
            }
        }

        private static void LoadAreaPrefix(object[] __args)
        {
            if (!enabled)
            {
                DeadCorpseCleanup.ClearPending();
                State.End();
                return;
            }
            // Args: 0=BlueprintArea, 3=bool forceUnload, 4=[CanBeNull] SaveInfo.
            BlueprintArea targetArea = __args != null && __args.Length > 0 ? __args[0] as BlueprintArea : null;
            bool forceUnload = __args != null && __args.Length > 3 && __args[3] is bool f && f;
            SaveInfo saveInfo = __args != null && __args.Length > 4 ? __args[4] as SaveInfo : null;

            DeadCorpseCleanup.OnLoadArea(targetArea, saveInfo);

            bool isNormal = saveInfo == null;
            bool skipSecond = isNormal && skipNormalSecond;
            bool smartFirst = false;
            bool skipFirst = false;

            if (isNormal && deferAreaAssetUnload && skipSecond && !forceUnload && !(targetArea != null && targetArea.IsGlobalMap))
            {
                SafeReadMemoryMb(out long reservedMb, out long monoMb);
                int sysMb = SafeReadSystemMemoryMb();
                smartFirst = ShouldDeferNormalFirstUnload(
                    deferAreaAssetUnload,
                    skipNormalSecond,
                    forceUnload,
                    false,
                    sysMb,
                    reservedMb,
                    monoMb,
                    consecutiveSmartSkips);
                skipFirst = smartFirst;
            }
            else if (!isNormal && skipSaveLoadFirst)
            {
                skipFirst = ShouldSkipSaveLoadCleanup(skipSaveLoadFirst, SafeReadSystemMemoryMb());
            }

            State.BeginPasses(skipFirst, skipSecond, smartFirst);
        }

        // Void finalizer guarantees State resets even if Game.LoadArea throws.
        private static void LoadAreaFinalizer()
        {
            State.End();
        }

        private static Type FindCleanupIteratorType()
        {
            foreach (Type nested in typeof(Game).GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (nested.Name.StartsWith("<UnloadUnusedAssetsCoroutine>", StringComparison.Ordinal) &&
                    typeof(IEnumerator).IsAssignableFrom(nested))
                    return nested;
            }
            return null;
        }

        internal static bool IsCleanupProcess(Type type)
        {
            return type != null && cleanupIteratorType != null && type == cleanupIteratorType;
        }

        // The cleanup coroutine factory is inlined into LoadArea in the shipping build, so the
        // prefix on UnloadUnusedAssetsCoroutine never runs. Take the process back here instead:
        // the loading manager receives exactly one process per registered cleanup.
        private static void StartProcessPrefix(ref IEnumerator process)
        {
            if (!enabled || process == null) return;
            if (!IsCleanupProcess(process.GetType())) return;
            if (!State.ShouldSkip())
            {
                consecutiveSmartSkips = 0;
                return;
            }
            bool smartFirst = State.SkippedSmartFirst;
            bool saveLoad = !smartFirst && State.SkippedIndex == 1;
            if (smartFirst)
            {
                SkippedSmartArea++;
                consecutiveSmartSkips++;
            }
            else if (saveLoad)
            {
                SkippedSaveLoad++;
            }
            else
            {
                Skipped++;
            }
            try
            {
                string kind = smartFirst
                    ? "smart large-RAM pass 1 (streak " + consecutiveSmartSkips + "/" + SmartUnloadMaxConsecutiveSkips + ")"
                    : (saveLoad ? "save-load first pass" : "normal transition second pass");
                entry?.Logger.Log("Skipped UnloadUnusedAssets via StartLoadingProcess (" + kind +
                    ", total " + (Skipped + SkippedSaveLoad + SkippedSmartArea) + ").");
            }
            catch { }
            process = Empty();
        }

        private static IEnumerator<object> Empty()
        {
            yield break;
        }
    }

    /// <summary>
    /// Tracks the synchronous registration window of Game.LoadArea. LoadArea does not yield; it only
    /// enqueues coroutines, so the cleanup calls are observed back-to-back and counted in order.
    /// </summary>
    internal static class State
    {
        private static bool tracking;
        private static int calls;
        private static bool skipPass1;
        private static bool skipPass2;
        private static bool smartFirst;

        internal static int SkippedIndex { get; private set; }
        internal static bool SkippedSmartFirst { get; private set; }

        internal static void BeginPasses(bool skipFirst, bool skipSecond, bool firstIsSmartArea = false)
        {
            tracking = true;
            calls = 0;
            skipPass1 = skipFirst;
            skipPass2 = skipSecond;
            smartFirst = firstIsSmartArea && skipFirst;
            SkippedIndex = 0;
            SkippedSmartFirst = false;
        }

        internal static void Begin(bool isNormal, bool skipFirstOnSave)
        {
            BeginPasses(!isNormal && skipFirstOnSave, isNormal, firstIsSmartArea: false);
        }

        internal static void Begin(bool isNormal)
        {
            Begin(isNormal, false);
        }

        internal static void End()
        {
            tracking = false;
            calls = 0;
            skipPass1 = false;
            skipPass2 = false;
            smartFirst = false;
            SkippedIndex = 0;
            SkippedSmartFirst = false;
        }

        internal static bool ShouldSkip()
        {
            if (!tracking) return false;
            calls++;
            if (calls == 1 && skipPass1)
            {
                SkippedIndex = 1;
                SkippedSmartFirst = smartFirst;
                return true;
            }
            if (calls == 2 && skipPass2)
            {
                SkippedIndex = 2;
                SkippedSmartFirst = false;
                return true;
            }
            return false;
        }
    }
}

