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

namespace PerformanceImprove
{
    public sealed class Configuration : UnityModManager.ModSettings
    {
        public bool LifecycleCleanup = true;
        public bool DeferredNpcViews = true;
        public bool MerchantSaleCleanup = true;
        public bool Diagnostics = true;
        public bool SkipDuplicateLoadCleanup = true;
        public bool SkipFirstCleanupOnSaveLoad = false;
        // Skip the TabletopTweaks -117 JSON migration when the file has no TabletopTweaks type names.
        public bool SkipNoOpSaveUpgrades = true;
        public int DiagnosticsSampleSeconds = 15;
        public bool FastTextureWait = false;
        public int TextureWaitBurst = 4;
        public int DiagnosticsMaxMegabytes = 32;
        // Experiment: skip re-adding spells the preview unit already knows. Off until A/B proves it.
        public bool SpellbookCopyFast = false;
        // Test hook: F11 reloads the current area as a normal transition (saveInfo null) for A/B.
        public bool DebugReloadAreaKey = false;
        // Old saves: skip inactive-enchantment dispose actions instead of aborting the load.
        public bool LegacySaveEnchantmentTolerance = false;
        // Loading screens: switch ReflectionProbes to AllFacesAtOnce and uncap VSync while baking.
        public bool FastReflectionProbeBake = false;
        // Loading screens: defer AddClassLevels on hidden/dead/non-hostile hub-crowd placeholders until needed.
        public bool LazyPlaceholderLevelUp = false;
        // Startup: defer CustomNpcPortraits.popUnitNames() full blueprint scan until its UMM menu opens.
        public bool DeferCustomNpcPortraitsScan = false;
        // Startup: replace CodexLib.BpCache O(N^2) List.Contains deduplication with O(1) HashSet.
        public bool FastCodexLibBpCache = false;
        // Runtime UI: skip redundant single-unit reselection broadcasts & offscreen overtip layout tweens.
        public bool SmoothSelectionAndOvertips = false;
        // World map transition: drop non-essential dead corpses carrying no special/unique/quest items.
        public bool CleanDeadCorpsesOnWorldMap = false;
        // Loading screens (16+ GB): defer normal area-load UnloadUnusedAssets pass 1 while memory is healthy.
        public bool DeferAreaAssetUnload = false;
        // Incremental GC managed through boot.config; off in defaults until local A/B settles.
        public bool IncrementalGc = false;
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
        internal const string LifecycleOwner = "PerformanceImprove.Lifecycle";
        internal const string NpcOwner = "PerformanceImprove.NpcViews";
        private static UnityModManager.ModEntry entry;
        private static Configuration configuration;
        private static FeatureGroup features;
        private static Diagnostics.ProbeHost diagnostics;

        internal static bool AnyLoadFeatureEnabled(Configuration config) =>
            config != null && (config.SkipDuplicateLoadCleanup || config.SkipFirstCleanupOnSaveLoad ||
                config.FastTextureWait || config.SkipNoOpSaveUpgrades || config.LegacySaveEnchantmentTolerance ||
                config.FastReflectionProbeBake || config.LazyPlaceholderLevelUp ||
                config.DeferCustomNpcPortraitsScan || config.FastCodexLibBpCache ||
                config.SmoothSelectionAndOvertips || config.CleanDeadCorpsesOnWorldMap ||
                config.DeferAreaAssetUnload);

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
                GcTuning.Main.Initialize(entry, configuration);
                LoadFeature.ConfigureNormalSkip(configuration.SkipDuplicateLoadCleanup);
                LoadFeature.Configure(configuration.SkipFirstCleanupOnSaveLoad);
                LoadFeature.ConfigureTexture(configuration.FastTextureWait, configuration.TextureWaitBurst);
                LoadFeature.ConfigureSaveUpgrade(configuration.SkipNoOpSaveUpgrades);
                LoadFeature.ConfigureLegacyTolerance(configuration.LegacySaveEnchantmentTolerance);
                LoadFeature.ConfigureReflectionBake(configuration.FastReflectionProbeBake);
                LoadFeature.ConfigureLazyPlaceholderLevelUp(configuration.LazyPlaceholderLevelUp);
                LoadFeature.ConfigureStartupModOpts(configuration.DeferCustomNpcPortraitsScan, configuration.FastCodexLibBpCache);
                LoadFeature.ConfigureSelectionOvertipFix(configuration.SmoothSelectionAndOvertips);
                LoadFeature.ConfigureDeadCorpseCleanup(configuration.CleanDeadCorpsesOnWorldMap);
                LoadFeature.ConfigureSmartAssetUnload(configuration.DeferAreaAssetUnload);
                diagnostics = new Diagnostics.ProbeHost(entry, configuration.DiagnosticsSampleSeconds, configuration.DiagnosticsMaxMegabytes)
                { SkipKnownReadd = configuration.SpellbookCopyFast };
                features = new FeatureGroup(
                    new FeatureSlot(() => Lifecycle.Initialize(entry, LifecycleOwner, "lifecycle-"), value => Lifecycle.Toggle(entry, value),
                        () => Lifecycle.Unload(entry), delta => Lifecycle.Update(entry, delta)),
                    new FeatureSlot(() => NpcViews.Initialize(entry, NpcOwner, configuration.Npc, "npc-"), value => NpcViews.Toggle(entry, value),
                        () => NpcViews.Unload(entry), delta => NpcViews.Update(entry, delta)),
                    new FeatureSlot(() => MerchantCleanup.Initialize(entry), MerchantCleanup.Toggle, MerchantCleanup.Unload, _ => { }),
                    new FeatureSlot(() => diagnostics.Install(), value => diagnostics.SetEnabled(value),
                        () => { diagnostics.Unload(); return true; }, delta => diagnostics.Tick(delta)),
                    new FeatureSlot(() => LoadFeature.Initialize(entry), LoadFeature.Toggle, LoadFeature.Unload, _ => LoadFeature.Tick()));
                if (!features.Enable(configuration.LifecycleCleanup, configuration.DeferredNpcViews, configuration.MerchantSaleCleanup, configuration.Diagnostics, AnyLoadFeatureEnabled(configuration)))
                    throw new InvalidOperationException("No selected performance feature could initialize");
                entry.OnToggle = Toggle;
                entry.OnUnload = _ => { GcTuning.Main.Unload(); return features.Unload(); };
                entry.OnUpdate = (_, delta) =>
                {
                    features.Tick(delta);
                    if (configuration.DebugReloadAreaKey && Input.GetKeyDown(KeyCode.F11))
                        ReloadCurrentArea();
                };
                entry.OnGUI = GUI;
                entry.OnSaveGUI = e => { configuration.Save(e); GcTuning.Main.OnSettingsSaved(configuration); };
                ReportErrors();
                entry.Logger.Log("PerformanceImprove 0.7.0: lifecycle cleanup, deferred NPC views, stackable player sale cleanup, area-load cleanup skip, save-upgrade fast path, incremental GC, fast probe bake, lazy placeholder level-up, startup mod opts, selection/overtip fix, world-map corpse cleanup, smart area unload deferral, bilingual UI, session diagnostics.");
                return true;
            }
            catch (Exception ex)
            {
                GcTuning.Main.Unload();
                features?.Unload();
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

        private static bool Toggle(UnityModManager.ModEntry _, bool value)
        {
            GcTuning.Main.OnToggleMod(value, configuration);
            bool result = value ? features.Enable(configuration.LifecycleCleanup, configuration.DeferredNpcViews, configuration.MerchantSaleCleanup, configuration.Diagnostics, AnyLoadFeatureEnabled(configuration)) : features.Disable();
            ReportErrors(); return result;
        }

        private static bool SyncLoadSlot() => !features.Enabled || features.LoadCleanup.Set(AnyLoadFeatureEnabled(configuration));
        private static void ReportErrors()
        {
            if (features?.Lifecycle.Error != null) entry.Logger.Log("Lifecycle: " + features.Lifecycle.Error);
            if (features?.Npc.Error != null) entry.Logger.Log("NPC views: " + features.Npc.Error);
            if (features?.Merchant.Error != null) entry.Logger.Log("Merchant cleanup: " + features.Merchant.Error);
            if (features?.LoadCleanup.Error != null) entry.Logger.Log("Load cleanup: " + features.LoadCleanup.Error);
            if (features?.Diagnostics.Error != null) entry.Logger.Log("Diagnostics: " + features.Diagnostics.Error);
            if (diagnostics != null && diagnostics.Missing.Count > 0)
                entry.Logger.Log("Diagnostics: " + diagnostics.Missing.Count + " probe(s) unavailable on this game build.");
        }
        private static void GUI(UnityModManager.ModEntry modEntry)
        {
            SettingsUi.Draw(modEntry, configuration, features, diagnostics, SyncLoadSlot);
        }
    }
}
