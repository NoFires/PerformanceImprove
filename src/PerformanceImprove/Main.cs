using System;
using HarmonyLib;
using Kingmaker;
using Kingmaker.Blueprints.Area;
using Kingmaker.EntitySystem.Persistence;
using UnityEngine;
using UnityModManagerNet;
using Lifecycle = WrathLifecycleFix.Main;
using NpcViews = WrathDeferredNpcViews.Main;
using MerchantCleanup = PerformanceImprove.Merchant.Main;
using LoadFeature = PerformanceImprove.LoadCleanup.Main;
using ModRanking = PerformanceImprove.Diagnostics.ModRanking;
using PerformanceImprove.Runtime;

namespace PerformanceImprove
{
    public sealed class Configuration : UnityModManager.ModSettings
    {
        public bool LifecycleCleanup = true;
        public bool DeferredNpcViews = true;
        public bool MerchantSaleCleanup = true;
        public bool Diagnostics = true;
        public bool DiagnosticsLightweight = false;
        public bool MainThreadDiagnostics = false;
        public bool RuntimeOptimizations = true;
        public bool SharedFrameBudget = true;
        public bool ReuseSkeletonJobs = false;
        public bool EarlyLightJobs;
        public bool ModTimings = false;
        public bool AdaptiveNpcWarmup = true;
        public bool NpcDetails = false;
        public bool ReuseCharacterAtlases = false;
        public bool FastCustomNpcPortraits = false;
        public bool MemoryGrowthGuard = true;
        public PerformanceProfile BeforePreset;
        public bool SkipDuplicateLoadCleanup = true;
        public bool SkipFirstCleanupOnSaveLoad = true;
        // Skip the TabletopTweaks -117 JSON migration when the file has no TabletopTweaks type names.
        public bool SkipNoOpSaveUpgrades = true;
        public int DiagnosticsSampleSeconds = 15;
        public bool FastTextureWait = true;
        public bool DirectTextureReadback;
        public int TextureWaitBurst = 4;
        public int DiagnosticsMaxMegabytes = 32;
        public bool FriendlyAuraScans;
        // Skip re-adding spells the preview unit already knows when copying spellbooks.
        public bool SpellbookCopyFast = true;
        // Test hook: F11 reloads the current area as a normal transition (saveInfo null) for A/B.
        public bool DebugReloadAreaKey = false;
        // Old saves: skip inactive-enchantment dispose actions instead of aborting the load.
        public bool LegacySaveEnchantmentTolerance = false;
        // Loading screens: switch ReflectionProbes to AllFacesAtOnce and uncap VSync while baking.
        public bool FastReflectionProbeBake = true;
        // Loading screens: defer AddClassLevels on hidden/dead/non-hostile hub-crowd placeholders until needed.
        public bool LazyPlaceholderLevelUp = true;
        // Startup: defer CustomNpcPortraits.popUnitNames() full blueprint scan until its UMM menu opens.
        public bool DeferCustomNpcPortraitsScan = true;
        // Startup: replace CodexLib.BpCache O(N^2) List.Contains deduplication with O(1) HashSet.
        public bool FastCodexLibBpCache = true;
        // Runtime UI: skip redundant single-unit reselection broadcasts & offscreen overtip layout tweens.
        public bool SmoothSelectionAndOvertips = true;
        // World map transition: drop non-essential dead corpses carrying no special/unique/quest items.
        public bool CleanDeadCorpsesOnWorldMap = true;
        // Loading screens (16+ GB): defer normal area-load UnloadUnusedAssets pass 1 while memory is healthy.
        public bool DeferAreaAssetUnload = true;
        // CharGen & Level-Up: batch redundant UpdatePreview rebuilds and reuse recommendation markers.
        public bool FastCharGenAndLevelUp = true;
        public bool LazyPartyBuffs;
        public bool FastProgressionPanel = false;
        // Runtime/Level-Up fonts: skip O(N^2) runtime kerning rescans on CJK fonts, use 2048@42px atlases, and cache FontMod.
        public bool FastFontRendering = true;
        // Startup (16+ GB for read-only mapping): compiled factories, TypeId cache, bbp view and tag cache.
        public bool FastBlueprintLoading = true;
        // Saving / AutoSave: skip synchronous main-thread GC.Collect inside SaveManager.SaveRoutine.
        public bool SkipSaveGc = true;
        public bool ResponsiveLoading = true;
        // Loading screens: unblock after nearby reflection probes finish, letting distant probes finish after load.
        public bool DeferDistantReflectionProbes = true;
        // Incremental GC managed through boot.config with crash-streak auto-rollback protection.
        public bool IncrementalGc = true;
        public bool IncrementalGcForce = false;
        public int IncrementalGcSliceMs = 3;
        public bool IncrementalGcAutoDisabled = false;
        // UI language: "auto" (follow game), "zh", or "en".
        public string UiLanguage = "auto";
        public WrathDeferredNpcViews.Settings Npc = new WrathDeferredNpcViews.Settings();
        public override void Save(UnityModManager.ModEntry entry) => Save(this, entry);
    }

    public static class Main
    {
        internal static readonly string Title = "PerformanceImprove " + typeof(Main).Assembly.GetName().Version.ToString(3);
        internal const string LifecycleOwner = "PerformanceImprove.Lifecycle";
        internal const string NpcOwner = "PerformanceImprove.NpcViews";
        private static UnityModManager.ModEntry entry;
        private static Configuration configuration;
        private static FeatureGroup features;
        private static Diagnostics.ProbeHost diagnostics;
        internal static bool RuntimeOptimizations { get; set; }
        internal static bool SkeletonRequested => configuration?.ReuseSkeletonJobs == true;
        private static bool pendingGameplay;
        private static bool pendingSkeleton;
        private static bool pendingLights;

        internal static string LastLog { get; private set; }
        internal static void Log(string message)
        {
            LastLog = message;
            entry?.Logger.Log(message);
        }

        internal static void ApplyRuntimeSettings()
        {
            RuntimeOptimizations = configuration.RuntimeOptimizations;
            pendingGameplay = RuntimeOptimizations;
            pendingSkeleton = configuration.ReuseSkeletonJobs;
            if (!pendingSkeleton) SkeletonBuffer.Enabled = false;
            pendingLights = configuration.EarlyLightJobs;
            if (!pendingLights) LightJobs.Enabled = false;
            NpcViews.RuntimeOptimizations = RuntimeOptimizations;
            BackgroundBudget.Configure(configuration.SharedFrameBudget);
        }

        private static void DisableRuntime()
        {
            pendingGameplay = pendingSkeleton = pendingLights = false;
            LightJobs.Enabled = SkeletonBuffer.Enabled = RuntimeOptimizations = NpcViews.RuntimeOptimizations = false;
            BackgroundBudget.Configure(false);
        }

        internal static bool AnyLoadFeatureEnabled(Configuration config) =>
            config != null && (config.SkipDuplicateLoadCleanup || config.SkipFirstCleanupOnSaveLoad ||
                config.FastTextureWait || config.SkipNoOpSaveUpgrades || config.LegacySaveEnchantmentTolerance ||
                config.FastReflectionProbeBake || config.LazyPlaceholderLevelUp ||
                config.DeferCustomNpcPortraitsScan || config.FastCodexLibBpCache ||
                config.SmoothSelectionAndOvertips || config.CleanDeadCorpsesOnWorldMap ||
                config.DeferAreaAssetUnload || config.FastCharGenAndLevelUp ||
                config.FastFontRendering || config.ReuseCharacterAtlases || config.FastCustomNpcPortraits ||
                config.FastBlueprintLoading || config.SkipSaveGc || config.ResponsiveLoading || config.DeferDistantReflectionProbes);

        public static bool Load(UnityModManager.ModEntry modEntry)
        {
            entry = modEntry;
            try
            {
                foreach (string legacy in new[] { "WrathLifecycleFix", "WrathDeferredNpcViews" })
                    if (UnityModManager.FindMod(legacy)?.Enabled == true || Harmony.HasAnyPatches(legacy))
                        throw new InvalidOperationException("Legacy Mod conflict: " + legacy + ". Remove the old installation and restart the game.");
                configuration = UnityModManager.ModSettings.Load<Configuration>(entry);
                configuration.UiLanguage = UiLanguage.Normalize(configuration.UiLanguage);
                configuration.Npc = configuration.Npc ?? new WrathDeferredNpcViews.Settings();
                ApplyRuntimeSettings();
                GcTuning.Main.Initialize(entry, configuration);
                WrathDeferredNpcViews.NpcDiagnostics.Enabled = configuration.NpcDetails;
                LoadFeature.MonitorGrowth = configuration.MemoryGrowthGuard;
                ConfigureProfile();
                LoadFeature.ConfigureNormalSkip(configuration.SkipDuplicateLoadCleanup);
                LoadFeature.ConfigureSaveUpgrade(configuration.SkipNoOpSaveUpgrades);
                LoadFeature.ConfigureLegacyTolerance(configuration.LegacySaveEnchantmentTolerance);
                LoadFeature.ConfigureReflectionBake(configuration.FastReflectionProbeBake);
                LoadFeature.ConfigureStartupModOpts(configuration.DeferCustomNpcPortraitsScan, configuration.FastCodexLibBpCache);
                LoadFeature.ConfigureSelectionOvertipFix(configuration.SmoothSelectionAndOvertips);
                LoadFeature.ConfigureDeadCorpseCleanup(configuration.CleanDeadCorpsesOnWorldMap);
                LoadFeature.ConfigureFastCharGen(configuration.FastCharGenAndLevelUp);
                LoadFeature.ConfigureFastFontRendering(configuration.FastFontRendering);
                LoadFeature.ConfigureFastBlueprintLoading(configuration.FastBlueprintLoading);
                LoadFeature.ConfigureResponsiveLoading(configuration.ResponsiveLoading);
                LoadFeature.ConfigureDistantReflectionBake(configuration.DeferDistantReflectionProbes);
                diagnostics = new Diagnostics.ProbeHost(entry, configuration.DiagnosticsSampleSeconds, configuration.DiagnosticsMaxMegabytes)
                { Lightweight = configuration.DiagnosticsLightweight, MainThreadDiagnostics = configuration.MainThreadDiagnostics };
                bool SetDiagnostics(bool value)
                {
                    if (value) diagnostics.SkipKnownReadd = features.Spellbook.Active;
                    return diagnostics.SetEnabled(value);
                }
                features = new FeatureGroup(
                    new FeatureSlot(() => Lifecycle.Initialize(entry, LifecycleOwner, "lifecycle-"), value => Lifecycle.Toggle(entry, value),
                        () => Lifecycle.Unload(entry), delta => Lifecycle.Update(entry, delta)),
                    new FeatureSlot(() => NpcViews.Initialize(entry, NpcOwner, configuration.Npc, "npc-"), value => NpcViews.Toggle(entry, value),
                        () => NpcViews.Unload(entry), delta => NpcViews.Update(entry, delta)),
                    merchant: new FeatureSlot(() => MerchantCleanup.Initialize(entry), MerchantCleanup.Toggle, MerchantCleanup.Unload, _ => { }),
                    diagnostics: new FeatureSlot(() => SetDiagnostics(true), SetDiagnostics, diagnostics.Unload, delta => diagnostics.Tick(delta)),
                    loadCleanup: new FeatureSlot(() => LoadFeature.Initialize(entry), LoadFeature.Toggle, LoadFeature.Unload, _ => LoadFeature.Tick()),
                    spellbook: new FeatureSlot(SpellbookCopy.Install, SpellbookCopy.Toggle, SpellbookCopy.Unload, _ => { }),
                    progression: new FeatureSlot(FastProgression.Install, FastProgression.Toggle, FastProgression.Unload, _ => { }));
                if (!EnableFeatures())
                    throw new InvalidOperationException("No selected performance feature could initialize");
                entry.OnToggle = Toggle;
                entry.OnUnload = _ =>
                {
                    if (!features.Unload()) return false;
                    DisableRuntime();
                    if (!ModRanking.Stop() || !GameplayOptimizer.Unload() || !FrustumBuffer.Unload() ||
                        !SkeletonBuffer.Unload() || !LightJobs.Unload())
                        return false;
                    WrathDeferredNpcViews.NpcDiagnostics.Enabled = false;
                    GcTuning.Main.Unload();
                    return true;
                };
                entry.OnUpdate = (_, delta) =>
                {
                    if (!features.Enabled) return;
                    if (pendingGameplay)
                    {
                        // Let every UMM entry finish installing its own Harmony patches first.
                        pendingGameplay = false;
                        try { GameplayOptimizer.Install(entry); }
                        catch (Exception ex) { entry.Logger.LogException(ex); }
                        FrustumBuffer.Install(entry);
                    }
                    if (pendingSkeleton)
                    {
                        pendingSkeleton = false;
                        SkeletonBuffer.Enabled = SkeletonBuffer.Install(entry);
                    }
                    if (pendingLights)
                    {
                        pendingLights = false;
                        LightJobs.Enabled = LightJobs.Install(entry);
                    }
                    BackgroundBudget.Current?.Begin(Time.unscaledDeltaTime * 1000.0, BackgroundBudget.UnderPressure());
                    features.Tick(delta);
                    if (ModRanking.Active) ModRanking.Tick();
                    if (configuration.DebugReloadAreaKey && Input.GetKeyDown(KeyCode.F11))
                        ReloadCurrentArea();
                };
                entry.OnGUI = GUI;
                entry.OnSaveGUI = e => { configuration.Save(e); GcTuning.Main.OnSettingsSaved(configuration); };
                ReportErrors();
                entry.Logger.Log(Title + " loaded. Spellbook=" + features.Spellbook.Active +
                    ", progression panel=" + features.Progression.Active + ", diagnostics=" +
                    (!features.Diagnostics.Active ? "off" : diagnostics.Lightweight ? "lightweight" : "detailed") + ".");
                return true;
            }
            catch (Exception ex)
            {
                DisableRuntime();
                GcTuning.Main.Unload();
                features?.Unload();
                ModRanking.Stop();
                entry.Logger.LogException(ex); return false;
            }
        }
        private static void ReloadCurrentArea()
        {
            try
            {
                Game game = Game.Instance;
                BlueprintArea area = game?.CurrentlyLoadedArea;
                if (area == null) { entry?.Logger.Log("Debug reload: no currently loaded area."); return; }
                System.Reflection.MethodInfo load = AccessTools.Method(typeof(Game), "LoadArea",
                    new[] { typeof(BlueprintArea), typeof(BlueprintAreaEnterPoint), typeof(AutoSaveMode), typeof(bool), typeof(SaveInfo), typeof(Action) });
                if (load == null) { entry?.Logger.Log("Debug reload: LoadArea method not found."); return; }
                entry?.Logger.Log("Debug reload: reloading " + area.AssetGuidThreadSafe + " as a normal transition (no save).");
                load.Invoke(game, new object[] { area, null, AutoSaveMode.None, false, null, null });
            }
            catch (Exception ex)
            {
                entry?.Logger.LogException(ex);
            }
        }

        private static bool EnableFeatures()
        {
            if (configuration.LazyPartyBuffs) features.LazyPartyBuffs.Set(true);
            if (configuration.ModTimings && !ModRanking.Start()) entry.Logger.Log("Mod timings: " + ModRanking.Error);
            if (configuration.FriendlyAuraScans) features.FriendlyAuraScans.Set(true);
            return features.Enable(configuration.LifecycleCleanup, configuration.DeferredNpcViews,
                configuration.MerchantSaleCleanup, configuration.Diagnostics, AnyLoadFeatureEnabled(configuration),
                configuration.SpellbookCopyFast, configuration.FastProgressionPanel);
        }

        private static void ConfigureProfile()
        {
            NpcViews.AdaptiveWarmup = configuration.AdaptiveNpcWarmup;
            LoadCleanup.AtlasReuse.Enabled = configuration.ReuseCharacterAtlases;
            LoadCleanup.DxtReadback.Enabled = configuration.DirectTextureReadback;
            LoadCleanup.PortraitFastPath.Enabled = configuration.FastCustomNpcPortraits;
            LoadFeature.Configure(configuration.SkipFirstCleanupOnSaveLoad);
            LoadFeature.ConfigureTexture(configuration.FastTextureWait, configuration.TextureWaitBurst);
            LoadFeature.ConfigureSmartAssetUnload(configuration.DeferAreaAssetUnload);
            LoadFeature.ConfigureSkipSaveGc(configuration.SkipSaveGc);
            LoadFeature.ConfigureLazyPlaceholderLevelUp(configuration.LazyPlaceholderLevelUp);
        }

        internal static bool ApplyPreset(Preset preset)
        {
            var before = PerformanceProfile.Capture(configuration);
            var saved = configuration.BeforePreset;
            try
            {
                PerformanceProfile.Apply(configuration, preset);
                bool scopeChanged = before.AllNpcs != configuration.Npc.AllNonPartyNpcs;
                if ((!features.Npc.Active || !scopeChanged || NpcViews.PrepareScopeChange()) &&
                    (!features.Enabled || features.Progression.Set(configuration.FastProgressionPanel)))
                {
                    ConfigureProfile();
                    if (SyncLoadSlot())
                    {
                        diagnostics.NextSegment();
                        return true;
                    }
                }
            }
            catch (Exception ex) { entry.Logger.LogException(ex); }
            before.Restore(configuration);
            configuration.BeforePreset = saved;
            try { ConfigureProfile(); SyncLoadSlot(); }
            catch (Exception ex) { entry.Logger.LogException(ex); }
            if (features.Enabled) features.Progression.Set(before.Progression);
            return false;
        }

        private static bool Toggle(UnityModManager.ModEntry _, bool value)
        {
            if (value) ApplyRuntimeSettings();
            bool result = value ? EnableFeatures() : features.Disable(ModRanking.Stop);
            if (value && !result) ModRanking.Stop();
            if (!features.Enabled) DisableRuntime();
            if (result) GcTuning.Main.OnToggleMod(value, configuration);
            ReportErrors(); return result;
        }

        private static bool SyncLoadSlot() => !features.Enabled || features.LoadCleanup.Set(AnyLoadFeatureEnabled(configuration));
        private static void ReportErrors()
        {
            if (features?.Lifecycle.Error != null) entry.Logger.Log("Lifecycle: " + features.Lifecycle.Error);
            if (features?.Npc.Error != null) entry.Logger.Log("NPC views: " + features.Npc.Error);
            string auraError = features?.FriendlyAuraError;
            if (auraError != null) entry.Logger.Log("FriendlyAuraScans: " + auraError);
            if (features?.Merchant.Error != null) entry.Logger.Log("Merchant cleanup: " + features.Merchant.Error);
            if (features?.LoadCleanup.Error != null) entry.Logger.Log("Load cleanup: " + features.LoadCleanup.Error);
            if (features?.Diagnostics.Error != null) entry.Logger.Log("Diagnostics: " + (diagnostics?.LastError ?? features.Diagnostics.Error));
            if (features?.Spellbook.Error != null) entry.Logger.Log("Spellbook: " + features.Spellbook.Error);
            string partyBuffError = LazyPartyBuffsPatch.RuntimeError ?? features?.LazyPartyBuffs.Error;
            if (partyBuffError != null) entry.Logger.Log("LazyPartyBuffs: " + partyBuffError);
            if (features?.Progression.Error != null) entry.Logger.Log("Progression panel: " + features.Progression.Error);
            if (diagnostics != null && diagnostics.Missing.Count > 0)
                entry.Logger.Log("Diagnostics: " + diagnostics.Missing.Count + " probe(s) unavailable on this game build.");
        }
        private static void GUI(UnityModManager.ModEntry modEntry)
        {
            SettingsUi.Draw(modEntry, configuration, features, diagnostics, SyncLoadSlot);
        }
    }
}
