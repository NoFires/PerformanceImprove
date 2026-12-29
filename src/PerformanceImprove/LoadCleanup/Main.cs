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
    // Compare three successive transitions without retaining area or scene references.
    internal struct MemoryGrowth
    {
        private long unity, mono, process, lastUnity, lastMono, lastProcess;

        private static bool Rising(long first, long second, long current, int threshold) =>
            first > 0 && second > first && current > second && current - first >= threshold;

        internal bool Observe(long reserved, long heap, long privateMb = 0)
        {
            if (reserved <= 0 || heap <= 0) { this = default; return false; }
            bool pressure = Rising(lastUnity, unity, reserved, 512) ||
                Rising(lastMono, mono, heap, 384) || Rising(lastProcess, process, privateMb, 896);
            lastUnity = pressure ? 0 : unity;
            lastMono = pressure ? 0 : mono;
            lastProcess = pressure ? 0 : process;
            unity = reserved;
            mono = heap;
            process = privateMb;
            return pressure;
        }
    }

    /// <summary>
    /// Game.LoadArea registers UnloadUnusedAssetsCoroutine twice for every transition.
    /// A normal transition may skip the second pass when no work occurs between the two.
    /// Reads from a save always keep the final cleanup and require headroom to skip the first.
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
        private static bool responsiveLoading;
        private static volatile bool skipNormalSecond = true;
        private static volatile bool skipSaveLoadFirst;
        private static volatile bool deferAreaAssetUnload;
        private static int consecutiveSmartSkips;
        private static Type cleanupIteratorType;
        internal static long Skipped;
        internal static long SkippedSaveLoad;
        internal static long SkippedSmartArea;
        internal static int ConsecutiveSmartSkips => consecutiveSmartSkips;
        private static MemoryGrowth growth;
        private static bool monitorGrowth = true;
        internal static bool MonitorGrowth
        {
            get => monitorGrowth;
            set { if (monitorGrowth != value) growth = default; monitorGrowth = value; }
        }
        internal static long GuardedLoads;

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
                ConfigureResponsiveLoading(responsiveLoading);
                entry?.Logger.Log("Area-load cleanup skip controller installed (normal duplicate skip=" + skipNormalSecond
                    + ", save-load first pass only on >= " + SaveLoadSkipMinimumMemoryMb + " MB).");
                return true;
            }
            catch (Exception ex)
            {
                // Child patches have independent Harmony owners and may already be running.
                try { Toggle(false); }
                finally { Unload(); }
                entry?.Logger?.LogException(ex);
                return false;
            }
        }

        internal static bool Toggle(bool value)
        {
            enabled = value;
            growth = default;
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
            ConfigureResponsiveLoading(responsiveLoading);
            if (!value)
            {
                consecutiveSmartSkips = 0;
                State.Reset();
            }
            return true;
        }

        internal static void ConfigureResponsiveLoading(bool value)
        {
            responsiveLoading = value;
            if (enabled && value) LoadWait.Install(entry);
            else LoadWait.Unload();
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
            var budget = BackgroundBudget.Current;
            if (budget == null) FastFontRendering.Tick();
            else if (FastFontRendering.PendingGlyphs > 0 && budget.Allow())
            {
                long start = System.Diagnostics.Stopwatch.GetTimestamp();
                FastFontRendering.Tick();
                budget.Spent((System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000d / System.Diagnostics.Stopwatch.Frequency);
            }
            LazyPlaceholderLevelUp.Tick();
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
            return ShouldSkipSaveLoadCleanup(skipFirstOnSaveLoad, SafeReadSystemMemoryMb());
        }

        /// <summary>Pure decision used by the prefix and by the offline checks.</summary>
        internal static bool ShouldSkipSaveLoadCleanup(bool configured, int systemMemoryMb)
        {
            return configured && systemMemoryMb >= SaveLoadSkipMinimumMemoryMb;
        }

        internal static bool HasMemoryHeadroom(long unityReservedMb, long monoHeapMb) =>
            unityReservedMb > 0 && unityReservedMb < SmartUnloadMaxReservedMb &&
            monoHeapMb > 0 && monoHeapMb < SmartUnloadMaxMonoHeapMb;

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
            HasMemoryHeadroom(unityReservedMb, monoHeapMb) &&
            consecutiveSkips >= 0 && consecutiveSkips < SmartUnloadMaxConsecutiveSkips;

        internal static bool Unload()
        {
            growth = default;
            enabled = false;
            LoadWait.Unload();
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
            State.Reset();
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

        internal static void SafeReadMemoryMb(out long reservedMb, out long monoMb)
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

        private static long ReadPrivateMemoryMb()
        {
            Diagnostics.ProcessMemory.Read(null, out long privateBytes, out _);
            return privateBytes / (1024L * 1024L);
        }

        private static void LoadAreaPrefix(object[] __args)
        {
            if (!enabled || State.Tracking || __args == null || __args.Length != LoadAreaSignature.Length ||
                !(__args[0] is BlueprintArea targetArea) || !(__args[2] is AutoSaveMode autoSaveMode) ||
                !Enum.IsDefined(typeof(AutoSaveMode), __args[2]) ||
                !(__args[3] is bool forceUnload) || (__args[4] != null && !(__args[4] is SaveInfo)))
            {
                growth = default;
                DeadCorpseCleanup.ClearPending();
                State.BeginPasses(false, false);
                return;
            }

            SaveInfo saveInfo = (SaveInfo)__args[4];
            DeadCorpseCleanup.OnLoadArea(targetArea, saveInfo);

            // WhenAreaIsUnloaded may run an autosave between the two cleanups.
            if (forceUnload || autoSaveMode == AutoSaveMode.WhenAreaIsUnloaded ||
                (MonitorGrowth && BackgroundBudget.UnderPressure(refresh: true)))
            {
                growth = default;
                State.BeginPasses(false, false);
                return;
            }
            bool isNormal = saveInfo == null;
            bool skipSecond = isNormal && skipNormalSecond;
            bool skipFirst = false;

            if (!targetArea.IsGlobalMap && (isNormal ? deferAreaAssetUnload && skipSecond : skipSaveLoadFirst))
            {
                SafeReadMemoryMb(out long reservedMb, out long monoMb);
                if (MonitorGrowth && growth.Observe(reservedMb, monoMb, ReadPrivateMemoryMb()))
                {
                    GuardedLoads++;
                    consecutiveSmartSkips = 0;
                    State.BeginPasses(false, false);
                    return;
                }
                int sysMb = SafeReadSystemMemoryMb();
                skipFirst = isNormal
                    ? ShouldDeferNormalFirstUnload(deferAreaAssetUnload, skipNormalSecond, forceUnload,
                        targetArea.IsGlobalMap, sysMb, reservedMb, monoMb, consecutiveSmartSkips)
                    : ShouldSkipSaveLoadCleanup(skipSaveLoadFirst, sysMb) && HasMemoryHeadroom(reservedMb, monoMb);
            }

            else growth = default;
            State.BeginPasses(skipFirst, skipSecond, isNormal && skipFirst);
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
            if (!IsCleanupProcess(process.GetType()))
            {
                State.ObserveOtherProcess();
                return;
            }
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
        private struct Window
        {
            internal int Depth, Calls, SkippedIndex;
            internal bool SkipPass1, SkipPass2, SmartFirst;
        }

        [ThreadStatic] private static Window current;
        internal static bool Tracking => current.Depth != 0;
        internal static int SkippedIndex => current.SkippedIndex;
        internal static bool SkippedSmartFirst => current.SkippedIndex == 1 && current.SmartFirst;

        internal static void BeginPasses(bool skipFirst, bool skipSecond, bool firstIsSmartArea = false)
        {
            // A nested registration breaks adjacency. Keep all remaining passes in both loads.
            current = new Window { Depth = current.Depth + 1 };
            if (current.Depth != 1) return;
            current.SkipPass1 = skipFirst;
            current.SkipPass2 = skipSecond;
            current.SmartFirst = firstIsSmartArea && skipFirst;
        }

        internal static void Begin(bool isNormal, bool skipFirstOnSave)
        {
            BeginPasses(!isNormal && skipFirstOnSave, isNormal, firstIsSmartArea: false);
        }

        internal static void Begin(bool isNormal)
        {
            Begin(isNormal, false);
        }

        internal static void ObserveOtherProcess()
        {
            if (current.Calls == 1) current.SkipPass2 = false;
        }

        internal static void End() => current = new Window { Depth = Math.Max(0, current.Depth - 1) };
        internal static void Reset() => current = default;

        internal static bool ShouldSkip()
        {
            if (current.Depth != 1) return false;
            current.Calls++;
            if (!(current.Calls == 1 && current.SkipPass1 || current.Calls == 2 && current.SkipPass2)) return false;
            current.SkippedIndex = current.Calls;
            return true;
        }
    }
}

