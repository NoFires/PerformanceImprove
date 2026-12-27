using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.Modding;
using Kingmaker.UnitLogic;
using Kingmaker.UnitLogic.Abilities.Blueprints;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.Rendering;
using UnityModManagerNet;
using WrathPerformanceLab;

namespace PerformanceImprove.Diagnostics
{
    /// <summary>
    /// Session telemetry for shipping to other players: one JSON-lines file per run, written
    /// incrementally so a crash still leaves usable data. Observation only.
    /// </summary>
    internal sealed class ProbeHost
    {
        internal const string HarmonyId = "PerformanceImprove.Diagnostics";
        private static ProbeHost instance;

        private readonly UnityModManager.ModEntry entry;
        private readonly int sampleSeconds;
        private readonly long maxBytes;
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private Dictionary<MethodBase, TimingAggregate> timings = new Dictionary<MethodBase, TimingAggregate>();
        private Dictionary<MethodBase, TimingAggregate> flushing = new Dictionary<MethodBase, TimingAggregate>();
        private readonly object gate = new object();
        private readonly List<string> missing = new List<string>();

        private Harmony harmony;
        private LogSink sink;
        private Process process;
        private double nextSample;
        private bool modSetWritten;
        private volatile bool enabled;
        private volatile bool skipKnownReadd;

        internal readonly struct ProbeSpec
        {
            internal readonly string TypeName;
            internal readonly string[] Methods;
            internal ProbeSpec(string typeName, params string[] methods) { TypeName = typeName; Methods = methods; }
        }

        internal static readonly ProbeSpec[] StandardProbes =
        {
            new ProbeSpec("Kingmaker.UnitLogic.UnitHelper", "CreatePreview", "Copy", "CopyFacts", "CopyItems"),
            new ProbeSpec("Kingmaker.UnitLogic.Class.LevelUp.LevelUpController", ".ctor", "Start", "UpdatePreview", "Commit", "Stop", "ApplyLevelUpActions", "SelectClass", "ApplyClassMechanics", "ApplySpellbook", "ApplySkillPoints", "GetPlan"),
            new ProbeSpec("Kingmaker.UnitLogic.UnitProgressionData", "ReapplyFeaturesOnLevelUp"),
            new ProbeSpec("Kingmaker.Blueprints.Classes.AddClassLevels", "LevelUp", "AddLevel", "PerformSelections", "PrepareSpellbook"),
            new ProbeSpec("Kingmaker.Controllers.EntityCreationController", "SpawnUnit"),
            new ProbeSpec("Kingmaker.EntitySystem.Entities.UnitPlaceholderEntityData", "BecomeUnit", "OnApplyPostLoadFixes"),
            new ProbeSpec("Kingmaker.UI.MVVM._VM.ServiceWindows.CharacterInfo.Sections.Progression.Main.UnitProgressionVM", ".ctor", "RefreshData", "DisposeImplementation"),
            new ProbeSpec("Kingmaker.UI.MVVM._VM.ServiceWindows.CharacterInfo.Sections.Progression.Main.ClassProgressionVM", ".ctor"),
            new ProbeSpec("Kingmaker.UI.MVVM._VM.ServiceWindows.CharacterInfo.Sections.Progression.Main.ProgressionVM", ".ctor"),
            new ProbeSpec("Kingmaker.UI.MVVM._VM.CharGen.CharGenVM", ".ctor", "DisposeImplementation"),
            new ProbeSpec("Kingmaker.UI.MVVM._VM.CharGen.Phases.FeatureSelector.CharGenFeatureSelectorStateVM", "CreateFeaturesList", "UpdateFeatureState"),
            new ProbeSpec("Kingmaker.UI.MVVM._VM.ServiceWindows.CharacterInfo.CharacterInfoVM", ".ctor", "CreateVMs", "DisposeImplementation"),
            new ProbeSpec("Kingmaker.EntitySystem.Persistence.AreaDataStash", "UnstashAreaState", "StashAreaState"),
            new ProbeSpec("Kingmaker.EntitySystem.Persistence.Scenes.SceneLoader", "MatchStateWithScene", "LoadSceneEntities"),
            new ProbeSpec("Kingmaker.EntitySystem.AreaPersistentState", "PostLoad", "TurnOn"),
            new ProbeSpec("Kingmaker.EntitySystem.SceneEntitiesState", "PostLoad", "TurnOn"),
            new ProbeSpec("Kingmaker.ResourceLinks.ResourcesPreload", "PreloadUnitViews", "PreloadMapObjectViews"),
            // Omit TryToUnloadBanks: AkAudioService calls it every frame (1.48M calls / 5.28s overhead in 7h log).
            new ProbeSpec("Kingmaker.Sound.SoundBanksManager", "LoadBanks", "MarkBanksToUnload", "UnloadNotUsed"),
            new ProbeSpec("Kingmaker.Blueprints.ResourcesLibrary", "CleanupLoadedCache", "StartPreloadingMode", "StopPreloadingMode"),
            new ProbeSpec("Kingmaker.BundlesLoading.BundlesLoadService", "RequestBundle")
        };

        internal static readonly ProbeSpec[] ExtraUiProbes =
        {
            new ProbeSpec("TMPro.TMP_FontAsset", "TryAddCharacterInternal", "TryAddCharacters", "UpdateGlyphAdjustmentRecords"),
            new ProbeSpec("TMPro.TextMeshProUGUI", "SetArraySizes", "LoadFontAsset", "Rebuild"),
            new ProbeSpec("Owlcat.Runtime.UI.VirtualListSystem.VirtualListElementsWalker", "UpdateElements"),
            new ProbeSpec("Owlcat.Runtime.UI.VirtualListSystem.VirtualListScroll", "TickMoveContent", "GoUp", "GoDown"),
            new ProbeSpec("Owlcat.Runtime.UI.VirtualListSystem.VirtualListElement", "AttachView", "DetachView", "RebuildUnitLayout"),
            new ProbeSpec("Kingmaker.UI.Common.ScrollRectExtended", "SetNormalizedPosition", "OnScroll", "OnDrag"),
            new ProbeSpec("Kingmaker.UI.MVVM._PCView.CharGen.Phases.Class.CharGenClassSelectorItemPCView", "BindViewImplementation", "RefreshView"),
            new ProbeSpec("Kingmaker.UI.MVVM._PCView.CharGen.Phases.Class.CharGenClassPhaseDetailedPCView", "OnPointerExit"),
            new ProbeSpec("Kingmaker.UI.MVVM._PCView.ServiceWindows.CharacterInfo.Sections.Progression.Main.UnitProgressionView", "RefreshView"),
            new ProbeSpec("Kingmaker.UI.MVVM._PCView.InfoWindow.InfoSectionView", "TooltipDataChanged")
        };

        private sealed class ProbeBakeSession
        {
            internal string Scene;
            internal string Area;
            internal int TotalProbes;
            internal int RealtimeProbes;
            internal string Resolutions;
            internal string TimeSlicing;
            internal bool RealtimeEnabled;
            internal int Vsync;
            internal int TargetFps;
            internal long StartTicks;
            internal int Frames;
            internal double SumFrameMs;
            internal double MaxFrameMs;
        }

        internal FrameAggregator Frames { get; private set; } = new FrameAggregator();
        internal ActivityMonitor Activity { get; private set; } = new ActivityMonitor();
        private string currentStage;
        private int mainThread;
        private MethodBase peakMethod;
        private double peakMs;
        private double nextRanking;
        internal bool Lightweight { get; set; }
        internal bool MainThreadDiagnostics { get; set; }
        internal ControllerTimings Controllers { get; private set; }
        private FrameAllocations allocations;
        private bool startControllers;
        private readonly Dictionary<int, ProbeBakeSession> activeProbeBakes = new Dictionary<int, ProbeBakeSession>();
        private int lastGc0 = -1;

        private FieldInfo loadingInstanceField, loadingCurrent, loadingTimer;
        private FieldInfo lightReflectionProbesField, lightBakingProbesField;
        private Type loadingProcessType, lightControllerType;

        internal string LogPath => sink?.Path;
        internal string LastError { get; private set; }
        internal bool Active => enabled;
        internal bool SkipKnownReadd
        {
            get => skipKnownReadd;
            set
            {
                if (skipKnownReadd == value) return;
                skipKnownReadd = value;
                NextSegment();
            }
        }
        internal long Records => sink?.Records ?? 0;
        internal bool LimitReached => sink?.LimitReached ?? false;
        internal string WriteError => sink?.Failure?.Message;
        internal IReadOnlyList<string> Missing => missing;

        internal ProbeHost(UnityModManager.ModEntry modEntry, int sampleSeconds, int maxMegabytes)
        {
            entry = modEntry ?? throw new ArgumentNullException(nameof(modEntry));
            this.sampleSeconds = Math.Max(2, sampleSeconds);
            maxBytes = Math.Max(1, maxMegabytes) * 1024L * 1024L;
        }

        internal bool Install()
        {
            if (enabled) return true;
            try
            {
                if (harmony != null || Harmony.HasAnyPatches(HarmonyId))
                {
                    LastError ??= "Diagnostics hooks are still installed. Retry stopping diagnostics first.";
                    return false;
                }
                string directory = Path.Combine(entry.Path, "Logs");
                Directory.CreateDirectory(directory);
                string name = "perf-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 6);
                sink = new LogSink(Path.Combine(directory, name + ".jsonl"), maxBytes);
                clock.Restart();
                LastError = null;
                harmony = new Harmony(HarmonyId);
                process = Process.GetCurrentProcess();
                Frames = new FrameAggregator();
                Activity = new ActivityMonitor(WrathDeferredNpcViews.Main.RestoredViews, LoadCleanup.LazyPlaceholderLevelUp.MaterializedUnits);
                mainThread = Environment.CurrentManagedThreadId;
                peakMethod = null;
                peakMs = 0;
                currentStage = null;
                loadingProcessType = AccessTools.TypeByName("Kingmaker.EntitySystem.Persistence.LoadingProcess");
                loadingInstanceField = loadingProcessType == null ? null : AccessTools.Field(loadingProcessType, "s_Instance");
                lastGc0 = GC.CollectionCount(0);
                allocations = new FrameAllocations();
                allocations.Start();
                startControllers = MainThreadDiagnostics && !Lightweight;
                instance = this;
                WriteSession();
                InstallProbes();
                if (sink.Bytes == 0 && sink.Failure != null) throw new IOException("Diagnostics log unavailable", sink.Failure);
                enabled = true;
                nextSample = 0;
                modSetWritten = false;
                nextRanking = 5;
                Application.quitting += FlushBeforeQuit;
                return true;
            }
            catch (Exception ex)
            {
                LastError = ex.ToString();
                Shutdown();
                entry.Logger?.Log("Diagnostics: " + LastError);
                return false;
            }
        }

        internal bool SetEnabled(bool value) => value ? Install() : Stop();

        internal bool Stop()
        {
            if (!enabled && sink == null && harmony == null) return true;
            enabled = false;
            try { FlushBeforeQuit(); }
            finally { Shutdown(); }
            return harmony == null;
        }

        // UMM can exit without unloading mods. Flush the partial window while Unity is still alive.
        internal void FlushBeforeQuit()
        {
            try
            {
                EmitFrames(clock.Elapsed.TotalSeconds, force: true);
                FlushRanking();
                FlushTimings();
                sink?.Flush();
            }
            catch (Exception ex) { LastError = ex.ToString(); }
        }

        internal bool Unload() => Stop();

        private void Shutdown()
        {
            Application.quitting -= FlushBeforeQuit;
            if (ReferenceEquals(instance, this)) instance = null;
            Controllers?.Stop();
            Controllers = null;
            allocations?.Dispose();
            allocations = null;
            // Keep the owner on failure so a later stop can retry without replaying the session.
            try { harmony?.UnpatchAll(HarmonyId); harmony = null; }
            catch (Exception ex) { LastError = ex.ToString(); }
            try { process?.Dispose(); } catch { }
            process = null;
            try { sink?.Dispose(); } catch { }
            sink = null;
            loadingInstanceField = null;
            lightControllerType = null;
            lightReflectionProbesField = null;
            lightBakingProbesField = null;
            lastGc0 = -1;
            activeProbeBakes.Clear();
            lock (gate) timings.Clear();
            flushing.Clear();
        }

        internal void Tick(float delta)
        {
            if (!enabled) return;
            // UMM has finished loading the other mods by the first update.
            if (startControllers)
            {
                startControllers = false;
                Controllers = new ControllerTimings();
                try
                {
                    if (!Controllers.Install(harmony)) missing.Add("GameMode.Tick:unsupported or already rewritten");
                }
                catch (Exception ex) { missing.Add("GameMode.Tick:" + ex.GetType().Name); }
                sink.Write(clock.Elapsed.TotalSeconds, "dispatch", "available", Controllers.Dispatcher,
                    "missing", string.Join("; ", missing));
            }
            double now = clock.Elapsed.TotalSeconds;

            double unscaledMs = Time.unscaledDeltaTime * 1000.0;
            double frameMs = unscaledMs > 0.0 ? unscaledMs : delta * 1000.0;
            int gcNow = GC.CollectionCount(0);
            int gcDelta = lastGc0 < 0 ? 0 : Math.Max(0, gcNow - lastGc0);
            lastGc0 = gcNow;

            bool loading = IsLoadingNow();
            object area = loading ? null : LoadedArea();
            FrameBucket bucket = loading ? FrameBucket.Loading : (area != null ? FrameBucket.Ingame : FrameBucket.Menu);
            long allocated = allocations?.Read() ?? -1;
            Frames.Add(now, frameMs, gcDelta, bucket, allocated);
            if (frameMs >= 100 && peakMethod != null)
                Activity.RecordCall(peakMethod.DeclaringType?.Name + "." + peakMethod.Name, peakMs);
            peakMs = 0;
            peakMethod = null;
            if (Activity.Frame(now, frameMs, bucket, gcDelta, WrathDeferredNpcViews.Main.RestoredViews,
                LoadCleanup.LazyPlaceholderLevelUp.MaterializedUnits, currentStage, allocated, Controllers) && !LimitReached)
            {
                var stall = Activity.Recent[0];
                sink.Write(now, "stall", "segment", Frames.Segment, "bucket", bucket.ToString(), "ms", frameMs,
                    "gc0_delta", gcDelta, "stage", stall.Stage, "views", stall.Views, "levels", stall.Levels,
                    "alloc_bytes", allocated < 0 ? (long?)null : allocated, "controller", stall.Controller,
                    "controller_ms", stall.ControllerMs, "controllers_ms", Controllers?.Dispatcher == true ? (double?)Controllers.FrameMs : null,
                    "ui_updates", stall.UiUpdates, "peak", stall.Slowest, "peak_ms", stall.PeakMs, "area", Area());
            }
            Controllers?.ResetFrame();
            if (LimitReached) Controllers?.Stop();
            if (bucket != FrameBucket.Loading) currentStage = null;
            if (Activity.ReadyForVisit(now, bucket, area)) EmitMemory("visit");
            if (LimitReached) return;
            EmitFrames(now, force: false);

            if (now < nextSample) return;
            nextSample = now + sampleSeconds;
            TryWriteModSet(now);
            if (now >= nextRanking)
            {
                FlushRanking();
                nextRanking = now + 60;
            }
            FlushTimings();
            EmitMemory("periodic");
        }

        internal void FlushRanking() => ModRanking.Emit(sink, clock.Elapsed.TotalSeconds);

        internal void NextSegment()
        {
            if (!enabled) return;
            double now = clock.Elapsed.TotalSeconds;
            EmitFrames(now, force: true);
            FlushTimings();
            Frames.NextSegment();
            Controllers?.ResetFrame();
            sink?.Write(now, "segment", "segment", Frames.Segment, "area", Area(), "skip_known_readd", skipKnownReadd,
                "runtime_optimizations", Main.RuntimeOptimizations, "shared_budget", BackgroundBudget.Current != null,
                "skeleton_requested", Main.SkeletonRequested,
                "mod_timings", ModRanking.Active);
            if (process != null && !LimitReached) EmitMemory("segment");
        }

        private bool IsLoadingNow()
        {
            try
            {
                var lp = loadingInstanceField?.GetValue(null) as Kingmaker.EntitySystem.Persistence.LoadingProcess;
                return lp != null && lp.IsLoadingInProcess;
            }
            catch
            {
                return false;
            }
        }

        private object LoadedArea()
        {
            try
            {
                if (!Kingmaker.Game.HasInstance || Kingmaker.Game.Instance.CurrentlyLoadedArea == null) return null;
                return Kingmaker.Game.Instance.LoadedAreaState;
            }
            catch
            {
                return null;
            }
        }

        // ---- session + records -----------------------------------------------------------------

        private void TryWriteModSet(double now)
        {
            if (modSetWritten) return;
            string umm = null, owlcat = null;
            bool complete = true;
            string Label(string id, string version)
            {
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(version) ||
                    id.Contains(";") || version.Contains(";")) complete = false;
                return id + "@" + version;
            }
            try
            {
                // Start runs synchronously on the game thread. Instance would initialize the manager early.
                if (!entry.Active) return;
                var type = typeof(OwlcatModificationsManager);
                var manager = AccessTools.Field(type, "s_Instance").GetValue(null);
                if (manager == null || !(bool)AccessTools.Field(type, "m_Started").GetValue(manager)) return;
                // The public getter can be patched to include a mod still being applied.
                var applied = (OwlcatModification[])AccessTools.Field(type, "<AppliedModifications>k__BackingField").GetValue(manager);
                var names = new List<string>();
                foreach (var mod in applied)
                {
                    if (mod?.Manifest == null || mod.LoadException != null || mod.ApplyException != null)
                    {
                        complete = false;
                        continue;
                    }
                    if (mod.IsEnabled != null) complete = false; // Don't invoke optional mod code.
                    names.Add(Label(mod.Manifest.UniqueName, mod.Manifest.Version));
                }
                if (applied.Length == 0 || names.Count != 0) owlcat = string.Join("; ", names);
            }
            catch { complete = false; }
            try
            {
                umm = string.Join("; ", UnityModManager.modEntries.Where(m => m.Active)
                    .Select(m => Label(m.Info.Id, m.Info.Version)));
            }
            catch { complete = false; }
            modSetWritten = true;
            sink.Write(now, "mod_set", "umm", umm, "owlcat", owlcat, "complete", complete);
        }

        private void WriteSession()
        {
            string assemblyHash = "unavailable";
            try
            {
                string location = typeof(Kingmaker.Game).Assembly.Location;
                if (!string.IsNullOrEmpty(location) && File.Exists(location))
                    assemblyHash = WrathLifecycleFix.GameCompatibility.GetSha256(location) ?? "unavailable";
            }
            catch { }

            string mods = "unavailable";
            try
            {
                mods = string.Join("; ", UnityModManager.modEntries
                    .Where(m => m != null && m.Info != null)
                    .Select(m => m.Info.Id + "@" + m.Info.Version + (m.Enabled ? "" : "(off)")));
            }
            catch { }

            sink.Write(0, "session",
                "mod", "PerformanceImprove",
                "version", entry.Info?.Version?.ToString() ?? "unknown",
                "started_utc", DateTime.UtcNow.ToString("O"),
                "game_version", Application.version ?? "",
                "unity_version", Application.unityVersion ?? "",
                "os", SystemInfo.operatingSystem ?? "",
                "cpu_count", SystemInfo.processorCount,
                "system_memory_mb", SystemInfo.systemMemorySize,
                "assembly_sha256", assemblyHash,
                "sample_seconds", sampleSeconds,
                "lightweight", Lightweight,
                "main_thread", MainThreadDiagnostics && !Lightweight,
                "runtime_optimizations", Main.RuntimeOptimizations, "shared_budget", BackgroundBudget.Current != null,
                "skeleton_requested", Main.SkeletonRequested,
                "mod_timings", ModRanking.Active,
                "skip_known_readd", skipKnownReadd,
                "gc_incremental", GcTuning.Main.RuntimeIsIncremental,
                "gc_slice_ns", unchecked((long)GcTuning.Main.RuntimeSliceNs),
                "boot_config_state", GcTuning.Main.BootStateLabel,
                "gc_guard_streak", GcTuning.Main.UncleanStreak,
                "mods", mods);
            sink.Flush();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static double ReadMonoHeapMb() => Profiler.GetMonoHeapSizeLong() / (1024.0 * 1024.0);

        private void EmitFrames(double now, bool force)
        {
            if (sink == null) return;
            List<FrameSummary> summaries = Frames.FlushIfDue(now, force);
            if (summaries.Count == 0 || LimitReached) return;
            double monoHeapMb = 0;
            try { monoHeapMb = ReadMonoHeapMb(); } catch { }
            bool gcIncremental = GcTuning.Main.RuntimeIsIncremental;
            long gcSliceNs = unchecked((long)GcTuning.Main.RuntimeSliceNs);
            for (int i = 0; i < summaries.Count; i++)
            {
                FrameSummary s = summaries[i];
                sink.Write(now, "frames",
                    "segment", Frames.Segment,
                    "bucket", s.BucketName,
                    "frames", s.Frames,
                    "seconds", s.Seconds,
                    "avg_ms", s.AvgMs,
                    "p50_ms", s.P50Ms,
                    "p95_ms", s.P95Ms,
                    "p99_ms", s.P99Ms,
                    "bins_ms", s.Histogram,
                    "worst_ms", s.WorstMs,
                    "over50", s.Over50,
                    "over100", s.Over100,
                    "over250", s.Over250,
                    "ms_in_over50", s.MsInOver50,
                    "long_with_gc", s.LongWithGc,
                    "gc0_delta", s.Gc0Delta,
                    "alloc_samples", s.AllocSamples, "alloc_bytes", s.AllocSamples > 0 ? (long?)s.AllocBytes : null,
                    "alloc_peak_bytes", s.AllocSamples > 0 ? (long?)s.PeakAllocBytes : null,
                    "mono_heap_mb", monoHeapMb,
                    "gc_incremental", gcIncremental,
                    "gc_slice_ns", gcSliceNs);
            }
            sink.Flush();
        }

        internal void EmitCopy(CopyStats stats, Exception error)
        {
            if (sink == null || stats == null) return;
            double elapsed = stats.ElapsedMs(Stopwatch.GetTimestamp());
            sink.Write(clock.Elapsed.TotalSeconds, "copy",
                "ms", elapsed,
                "spellbooks", stats.Spellbooks,
                "known_spells", stats.KnownSpells,
                "special_lists", stats.SpecialLists,
                "add_known", stats.AddKnown,
                "add_known_learn", stats.LearnAddKnown,
                "add_known_duplicate", stats.DuplicateAddKnown,
                "add_known_skipped", stats.SkippedAddKnown,
                "add_special", stats.AddSpecial,
                "add_base_level", stats.AddBaseLevel,
                "add_known_ms", stats.AddKnownMs,
                "add_special_ms", stats.AddSpecialMs,
                "learn_ms", stats.LearnMs,
                "redundant_share", stats.RedundantShare,
                "area", Area(),
                "error", error == null ? null : error.GetType().Name);
        }

        private void WriteLoading(string kind, object stage, double milliseconds, Exception error)
        {
            if (sink == null) return;
            currentStage = stage?.GetType().Name;
            sink.Write(clock.Elapsed.TotalSeconds, kind,
                "stage", stage?.GetType().FullName,
                "ms", milliseconds,
                "area", Area(),
                "error", error == null ? null : error.GetType().FullName);
        }

        private void EmitMemory(string reason)
        {
            if (sink == null) return;
            try
            {
                ProcessMemory.Read(process, out long privateBytes, out long workingSet);
                string area = Area();
                long reserved = Profiler.GetTotalReservedMemoryLong();
                long mono = Profiler.GetMonoHeapSizeLong();
                if (reason == "visit") Activity.Visit(area, privateBytes >> 20, reserved >> 20, mono >> 20);
                if (LimitReached) return;
                bool low = BackgroundBudget.UnderPressure();
                sink.Write(clock.Elapsed.TotalSeconds, "memory",
                    "reason", reason, "segment", Frames.Segment,
                    "system_low", BackgroundBudget.FreePhysicalMb.HasValue ? (bool?)low : null,
                    "free_physical_mb", BackgroundBudget.FreePhysicalMb, "free_commit_mb", BackgroundBudget.FreeCommitMb,
                    "frustum_hits", Runtime.FrustumBuffer.Hits,
                    "skeleton_reuse", Runtime.SkeletonBuffer.Enabled, "skeleton_hits", Runtime.SkeletonBuffer.Hits,
                    "budget_batches", BackgroundBudget.Current?.Batches, "budget_skips", BackgroundBudget.Current?.Deferred,
                    "budget_ms", BackgroundBudget.Current?.TotalMs,
                    "class_queries", Runtime.GameplayOptimizer.ClassQueries, "buff_queries", Runtime.GameplayOptimizer.BuffQueries,
                    "fact_queries", Runtime.GameplayOptimizer.FactQueries,
                    "offensive_queries", Runtime.GameplayOptimizer.OffensiveQueries, "surprise_queries", Runtime.GameplayOptimizer.SurpriseQueries,
                    "private_bytes", privateBytes,
                    "working_set_bytes", workingSet,
                    "gc0", GC.CollectionCount(0),
                    "gc1", GC.CollectionCount(1),
                    "gc2", GC.CollectionCount(2),
                    "unity_allocated", Profiler.GetTotalAllocatedMemoryLong(),
                    "unity_reserved", reserved,
                    "mono_used", Profiler.GetMonoUsedSizeLong(),
                    "mono_heap", mono,
                    "area", area);
            }
            catch { }
        }

        private string Area()
        {
            try
            {
                if (!Kingmaker.Game.HasInstance) return "unavailable";
                return Kingmaker.Game.Instance.CurrentlyLoadedArea?.ToString() ?? "none";
            }
            catch { return "unavailable"; }
        }

        private void Record(MethodBase method, double milliseconds, bool failed)
        {
            if (Environment.CurrentManagedThreadId == mainThread)
            {
                if (milliseconds > peakMs) { peakMethod = method; peakMs = milliseconds; }
                if (method.Name == "RefreshData" || method.Name == "UpdatePreview" ||
                    method.Name == "CreateFeaturesList" || method.Name == "TooltipDataChanged")
                    Activity.UiUpdates++;
            }
            lock (gate)
            {
                if (!timings.TryGetValue(method, out TimingAggregate value))
                    timings[method] = value = new TimingAggregate();
                value.Add(milliseconds, failed);
            }
        }

        private void FlushTimings()
        {
            if (sink == null || LimitReached) return;
            Controllers?.Flush(sink, clock.Elapsed.TotalSeconds, Frames.Segment);
            lock (gate)
            {
                if (timings.Count == 0) return;
                var batch = timings;
                timings = flushing;
                flushing = batch;
            }
            double now = clock.Elapsed.TotalSeconds;
            foreach (KeyValuePair<MethodBase, TimingAggregate> item in flushing)
            {
                if (LimitReached) break;
                TimingAggregate value = item.Value;
                sink.Write(now, "timing", "segment", Frames.Segment,
                    "method", Label(item.Key),
                    "calls", value.Count,
                    "total_ms", value.TotalMs,
                    "max_ms", value.MaxMs,
                    "exceptions", value.Exceptions);
            }
            flushing.Clear();
            sink.Flush();
        }

        private static string Label(MethodBase method)
        {
            string type = method.DeclaringType?.FullName ?? "?";
            return type + "." + method.Name + "/" + method.GetParameters().Length;
        }

        // ---- probes ----------------------------------------------------------------------------

        private void InstallProbes()
        {
            missing.Clear();
            InstallLoadingProbes();
            if (!Lightweight) InstallDetailedProbes();
            sink.Write(clock.Elapsed.TotalSeconds, "probes",
                "count", missing.Count,
                "missing", string.Join("; ", missing));
            sink.Flush();
        }

        private void InstallDetailedProbes()
        {
            if (MainThreadDiagnostics)
            {
                Probe("Kingmaker.Runner", "Update");
                Probe("Kingmaker.Game", "Tick");
                Probe("Kingmaker.View.UnitMovementAgent", "FindPath");
                Probe("Kingmaker.AI.AiBrainController", "SelectAction");
            }
            foreach (ProbeSpec spec in StandardProbes)
                Probe(spec.TypeName, spec.Methods);
            foreach (ProbeSpec spec in ExtraUiProbes)
                Probe(spec.TypeName, spec.Methods);

            PatchSpecial(typeof(UnitHelper), "CopySpellbook", "CopySpellbookPrefix", "CopySpellbookFinalizer");
            PatchSpecial(typeof(Spellbook), "AddKnown", "AddKnownPrefix", "AddKnownFinalizer");
            PatchSpecial(typeof(Spellbook), "AddSpecial", "AddSpecialPrefix", "AddSpecialFinalizer");
            PatchSpecial(typeof(Spellbook), "AddBaseLevel", "AddBaseLevelPrefix", "AddBaseLevelFinalizer");
            InstallReflectionProbeDiagnostics();
        }

        private void Probe(string typeName, params string[] names)
        {
            Type type = AccessTools.TypeByName(typeName);
            if (type == null) { missing.Add("type:" + typeName); return; }
            foreach (string name in names)
            {
                IEnumerable<MethodBase> targets = name == ".ctor"
                    ? type.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                    : type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                        .Where(m => m.Name == name && !m.ContainsGenericParameters && m.GetMethodBody() != null);
                bool found = false;
                foreach (MethodBase method in targets)
                {
                    found = true;
                    try
                    {
                        harmony.Patch(method,
                            prefix: new HarmonyMethod(typeof(ProbeHost).GetMethod(nameof(TimingPrefix), BindingFlags.Static | BindingFlags.NonPublic)),
                            finalizer: new HarmonyMethod(typeof(ProbeHost).GetMethod(nameof(TimingFinished), BindingFlags.Static | BindingFlags.NonPublic)));
                    }
                    catch (Exception ex) { missing.Add(Label(method) + ":" + ex.GetType().Name); }
                }
                if (!found) missing.Add("method:" + typeName + "." + name);
            }
        }

        private void PatchSpecial(Type type, string name, string prefix, string finalizer)
        {
            try
            {
                MethodBase target = type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                    .FirstOrDefault(m => m.Name == name && !m.ContainsGenericParameters);
                if (target == null) { missing.Add("method:" + type.FullName + "." + name); return; }
                harmony.Patch(target,
                    prefix: new HarmonyMethod(typeof(ProbeHost).GetMethod(prefix, BindingFlags.Static | BindingFlags.NonPublic)),
                    finalizer: new HarmonyMethod(typeof(ProbeHost).GetMethod(finalizer, BindingFlags.Static | BindingFlags.NonPublic)));
            }
            catch (Exception ex) { missing.Add(type.FullName + "." + name + ":" + ex.GetType().Name); }
        }

        private void InstallLoadingProbes()
        {
            if (loadingProcessType == null) { missing.Add("type:LoadingProcess"); return; }
            try
            {
                loadingCurrent = AccessTools.Field(loadingProcessType, "m_CurrentLoadingProcess");
                loadingTimer = AccessTools.Field(loadingProcessType, "m_OneTaskStopwatch");
                MethodInfo start = AccessTools.DeclaredMethod(loadingProcessType, "StartLoadingProcessInternal");
                MethodInfo tick = AccessTools.DeclaredMethod(loadingProcessType, "TickLoading");
                if (start == null || tick == null || loadingCurrent == null || loadingTimer == null)
                {
                    missing.Add("loading:fields");
                    return;
                }
                harmony.Patch(start, postfix: new HarmonyMethod(typeof(ProbeHost).GetMethod(nameof(LoadingStarted), BindingFlags.Static | BindingFlags.NonPublic)));
                harmony.Patch(tick,
                    prefix: new HarmonyMethod(typeof(ProbeHost).GetMethod(nameof(LoadingPrefix), BindingFlags.Static | BindingFlags.NonPublic)),
                    finalizer: new HarmonyMethod(typeof(ProbeHost).GetMethod(nameof(LoadingFinished), BindingFlags.Static | BindingFlags.NonPublic)));
            }
            catch (Exception ex) { missing.Add("loading:" + ex.GetType().Name); }
        }

        private void InstallReflectionProbeDiagnostics()
        {
            lightControllerType = AccessTools.TypeByName("Kingmaker.Visual.DayNightCycle.LightController");
            if (lightControllerType == null) { missing.Add("type:LightController"); return; }
            try
            {
                lightReflectionProbesField = AccessTools.Field(lightControllerType, "m_ReflectionProbes");
                lightBakingProbesField = AccessTools.Field(lightControllerType, "m_BakingProbes");
                MethodInfo bake = AccessTools.DeclaredMethod(lightControllerType, "BakeReflectionProbes", Type.EmptyTypes);
                MethodInfo update = AccessTools.DeclaredMethod(lightControllerType, "Update", Type.EmptyTypes);
                if (lightReflectionProbesField == null || lightBakingProbesField == null || bake == null || update == null)
                {
                    missing.Add("light:members");
                    return;
                }
                harmony.Patch(bake,
                    postfix: new HarmonyMethod(typeof(ProbeHost).GetMethod(nameof(ProbeBakeStarted), BindingFlags.Static | BindingFlags.NonPublic)));
                harmony.Patch(update,
                    prefix: new HarmonyMethod(typeof(ProbeHost).GetMethod(nameof(ProbeBakeUpdatePrefix), BindingFlags.Static | BindingFlags.NonPublic)),
                    postfix: new HarmonyMethod(typeof(ProbeHost).GetMethod(nameof(ProbeBakeUpdatePostfix), BindingFlags.Static | BindingFlags.NonPublic)));
            }
            catch (Exception ex) { missing.Add("light:" + ex.GetType().Name); }
        }

        // ---- patch bodies (static, invoked by Harmony) -----------------------------------------

        private static void TimingPrefix(ref long __state)
        {
            var host = instance;
            if (host?.enabled == true && !host.LimitReached) __state = Stopwatch.GetTimestamp();
        }

        // A void finalizer observes the exception; it never replaces it or suppresses the throw.
        private static void TimingFinished(MethodBase __originalMethod, long __state, Exception __exception)
        {
            if (__state == 0) return;
            try
            {
                ProbeHost host = instance;
                if (host == null) return;
                double ms = (Stopwatch.GetTimestamp() - __state) * 1000.0 / Stopwatch.Frequency;
                host.Record(__originalMethod, ms, __exception != null);
            }
            catch { }
        }

        private static void CopySpellbookPrefix(UnitEntityData original, out CopyStats __state)
        {
            __state = null;
            ProbeHost host = instance;
            if (host == null || !host.enabled || CopyScope.Active || host.LimitReached) return;
            try
            {
                int spellbooks = 0, known = 0, specialLists = 0;
                foreach (Spellbook book in original.Descriptor.Spellbooks)
                {
                    spellbooks++;
                    specialLists += book.SpecialLists.Count;
                    known += book.GetAllKnownSpells().Count();
                }
                __state = CopyScope.Begin(spellbooks, known, specialLists, Stopwatch.GetTimestamp());
            }
            catch { }
        }

        private static void CopySpellbookFinalizer(CopyStats __state, Exception __exception)
        {
            if (__state == null || !ReferenceEquals(CopyScope.Current, __state)) return;
            CopyScope.End();
            try { instance?.EmitCopy(__state, __exception); }
            catch { }
        }

        private static void AddKnownPrefix(Spellbook __instance, int spellLevel, BlueprintAbility spell, ref long __state)
        {
            ProbeHost host = instance;
            if (host == null || !host.enabled || !CopyScope.Active) return;
            try
            {
                if (__instance == null || spell == null || spellLevel < 0) return;
                __state = Stopwatch.GetTimestamp();
                CopyScope.NoteAddKnown(__instance.IsKnownOnLevel(spell, spellLevel));
            }
            catch { }
        }

        private static void AddKnownFinalizer(long __state)
        {
            if (__state == 0) return;
            try { CopyScope.AddKnownTime((Stopwatch.GetTimestamp() - __state) * 1000.0 / Stopwatch.Frequency); } catch { }
        }

        private static void AddSpecialPrefix(ref long __state)
        {
            if (instance?.enabled != true || !CopyScope.Active) return;
            __state = Stopwatch.GetTimestamp();
            CopyScope.NoteAddSpecial();
        }

        private static void AddSpecialFinalizer(long __state)
        {
            if (__state == 0) return;
            try { CopyScope.AddSpecialTime((Stopwatch.GetTimestamp() - __state) * 1000.0 / Stopwatch.Frequency); } catch { }
        }

        private static void AddBaseLevelPrefix(ref long __state)
        {
            if (instance?.enabled != true || !CopyScope.Active) return;
            __state = Stopwatch.GetTimestamp();
            CopyScope.EnterLearn();
            CopyScope.NoteBaseLevel();
        }

        private static void AddBaseLevelFinalizer(long __state)
        {
            if (__state == 0) return;
            try { CopyScope.AddLearnTime((Stopwatch.GetTimestamp() - __state) * 1000.0 / Stopwatch.Frequency); } catch { }
            CopyScope.ExitLearn();
        }

        private struct LoadingCall
        {
            internal object Stage;
            internal Stopwatch Timer;
        }

        private static void LoadingPrefix(object __instance, ref LoadingCall __state)
        {
            ProbeHost host = instance;
            if (host == null || !host.enabled) return;
            try
            {
                __state.Stage = host.loadingCurrent.GetValue(__instance);
                __state.Timer = host.loadingTimer.GetValue(__instance) as Stopwatch;
            }
            catch { }
        }

        private static void LoadingStarted(object __instance)
        {
            ProbeHost host = instance;
            if (host == null || !host.enabled) return;
            try
            {
                host.EmitMemory("loading_start");
                host.WriteLoading("loading_start", host.loadingCurrent?.GetValue(__instance), 0, null);
            }
            catch { }
        }

        private static void LoadingFinished(object __instance, LoadingCall __state, Exception __exception)
        {
            ProbeHost host = instance;
            if (host == null || !host.enabled || __state.Stage == null) return;
            try
            {
                object current = host.loadingCurrent?.GetValue(__instance);
                if (__exception == null && ReferenceEquals(__state.Stage, current)) return;
                double ms = __state.Timer == null ? 0 : __state.Timer.Elapsed.TotalMilliseconds;
                host.WriteLoading("loading", __state.Stage, ms, __exception);
            }
            catch { }
        }

        private static void ProbeBakeStarted(object __instance)
        {
            ProbeHost host = instance;
            if (host == null || !host.enabled || __instance == null) return;
            try
            {
                IList allProbes = host.lightReflectionProbesField?.GetValue(__instance) as IList;
                ICollection bakingProbes = host.lightBakingProbesField?.GetValue(__instance) as ICollection;
                int totalProbes = allProbes?.Count ?? 0;
                int bakingCount = bakingProbes?.Count ?? 0;
                if (totalProbes == 0 && bakingCount == 0) return;

                int realtimeCount = 0;
                string timeSlicing = "none";
                var resolutionCounts = new Dictionary<int, int>();
                if (allProbes != null)
                {
                    for (int i = 0; i < allProbes.Count; i++)
                    {
                        var probe = allProbes[i] as ReflectionProbe;
                        if (probe == null) continue;
                        int res = probe.resolution;
                        int existing;
                        resolutionCounts.TryGetValue(res, out existing);
                        resolutionCounts[res] = existing + 1;
                        if (probe.mode == ReflectionProbeMode.Realtime)
                        {
                            if (realtimeCount == 0) timeSlicing = probe.timeSlicingMode.ToString();
                            realtimeCount++;
                        }
                    }
                }

                string sceneName = (__instance as Component)?.gameObject.scene.name ?? string.Empty;
                var session = new ProbeBakeSession
                {
                    Scene = sceneName,
                    Area = host.Area(),
                    TotalProbes = totalProbes,
                    RealtimeProbes = realtimeCount,
                    Resolutions = FormatResolutionCounts(resolutionCounts),
                    TimeSlicing = timeSlicing,
                    RealtimeEnabled = QualitySettings.realtimeReflectionProbes,
                    Vsync = QualitySettings.vSyncCount,
                    TargetFps = Application.targetFrameRate,
                    StartTicks = Stopwatch.GetTimestamp()
                };

                if (bakingCount > 0 && __instance is UnityEngine.Object unityObj)
                {
                    host.activeProbeBakes[unityObj.GetInstanceID()] = session;
                }
                else
                {
                    host.EmitProbeBake(session, 0.0);
                }
            }
            catch { }
        }

        private static void ProbeBakeUpdatePrefix(object __instance, out int __state)
        {
            __state = -1;
            ProbeHost host = instance;
            if (host == null || !host.enabled || host.activeProbeBakes.Count == 0 || !(__instance is UnityEngine.Object unityObj))
                return;
            try
            {
                if (!host.activeProbeBakes.ContainsKey(unityObj.GetInstanceID())) return;
                ICollection baking = host.lightBakingProbesField?.GetValue(__instance) as ICollection;
                __state = baking?.Count ?? 0;
            }
            catch { __state = -1; }
        }

        private static void ProbeBakeUpdatePostfix(object __instance, int __state)
        {
            if (__state < 0) return;
            ProbeHost host = instance;
            if (host == null || !host.enabled || !(__instance is UnityEngine.Object unityObj)) return;
            try
            {
                int id = unityObj.GetInstanceID();
                ProbeBakeSession session;
                if (!host.activeProbeBakes.TryGetValue(id, out session)) return;

                double frameMs = Time.unscaledDeltaTime * 1000.0;
                if (frameMs > 0.0 && !double.IsNaN(frameMs) && !double.IsInfinity(frameMs))
                {
                    session.Frames++;
                    session.SumFrameMs += frameMs;
                    if (frameMs > session.MaxFrameMs) session.MaxFrameMs = frameMs;
                }

                ICollection baking = host.lightBakingProbesField?.GetValue(__instance) as ICollection;
                int remaining = baking?.Count ?? 0;
                if (remaining == 0)
                {
                    host.activeProbeBakes.Remove(id);
                    double totalMs = (Stopwatch.GetTimestamp() - session.StartTicks) * 1000.0 / Stopwatch.Frequency;
                    host.EmitProbeBake(session, totalMs);
                }
            }
            catch { }
        }

        private void EmitProbeBake(ProbeBakeSession session, double elapsedMs)
        {
            if (sink == null || session == null) return;
            double avgFrameMs = session.Frames > 0 ? session.SumFrameMs / session.Frames : 0.0;
            sink.Write(clock.Elapsed.TotalSeconds, "probe_bake",
                "scene", session.Scene,
                "area", session.Area,
                "total_probes", session.TotalProbes,
                "realtime_probes", session.RealtimeProbes,
                "resolutions", session.Resolutions,
                "time_slicing", session.TimeSlicing,
                "realtime_enabled", session.RealtimeEnabled,
                "vsync", session.Vsync,
                "target_fps", session.TargetFps,
                "frames", session.Frames,
                "ms", elapsedMs,
                "avg_frame_ms", avgFrameMs,
                "max_frame_ms", session.MaxFrameMs);
            sink.Flush();
        }

        private static string FormatResolutionCounts(Dictionary<int, int> counts)
        {
            if (counts == null || counts.Count == 0) return string.Empty;
            var keys = new int[counts.Count];
            counts.Keys.CopyTo(keys, 0);
            Array.Sort(keys);
            var sb = new StringBuilder();
            for (int i = 0; i < keys.Length; i++)
            {
                if (i > 0) sb.Append(',');
                int r = keys[i];
                sb.Append(r.ToString(CultureInfo.InvariantCulture))
                  .Append('x')
                  .Append(counts[r].ToString(CultureInfo.InvariantCulture));
            }
            return sb.ToString();
        }
    }
}
