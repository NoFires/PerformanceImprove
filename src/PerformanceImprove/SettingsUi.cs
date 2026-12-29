using System;
using PerformanceImprove.Diagnostics;
using UnityEngine;
using UnityModManagerNet;
using LoadFeature = PerformanceImprove.LoadCleanup.Main;
using MerchantCleanup = PerformanceImprove.Merchant.Main;
using NpcViews = WrathDeferredNpcViews.Main;

namespace PerformanceImprove
{
    internal static partial class SettingsUi
    {
        private static bool expandLoading = true;
        private static bool expandNpc = true;
        private static bool expandRuntime = true;
        private static bool expandAdvanced;
        private static bool expandFrames;

        private static GUISkin cachedSkin;
        private static GUIStyle titleStyle;
        private static GUIStyle sectionHeaderStyle;
        private static GUIStyle subHeaderStyle;
        private static GUIStyle hintStyle;
        private static GUIStyle statusStyle;
        private static GUIStyle errorStyle;
        private static GUIStyle activeButtonStyle;

        internal static void Draw(
            UnityModManager.ModEntry _,
            Configuration config,
            FeatureGroup features,
            Diagnostics.ProbeHost diagnostics,
            Func<bool> syncLoadSlot)
        {
            if (config == null || features == null) return;
            EnsureStyles();

            string currentLang = UiLanguage.Normalize(config.UiLanguage);
            if (!string.Equals(config.UiLanguage, currentLang, StringComparison.Ordinal))
                config.UiLanguage = currentLang;

            bool zh = L10n.CurrentIsChinese(config);

            DrawHeader(config, currentLang, zh);
            DrawProfiles(config, zh);
            DrawRanking(config, features, diagnostics, zh);
            if (diagnostics?.Active == true)
            {
                GUILayout.Space(4f);
                DrawMeasurements(diagnostics, zh);
            }
            GUILayout.Space(4f);
            DrawLoadingSection(config, zh, syncLoadSlot);
            GUILayout.Space(4f);
            DrawNpcSection(config, features, zh, syncLoadSlot);
            GUILayout.Space(4f);
            DrawRuntimeSection(config, features, diagnostics, zh, syncLoadSlot);
            GUILayout.Space(4f);
            DrawAdvancedSection(config, features, diagnostics, zh, syncLoadSlot);
            DrawErrorsSection(features, zh);
        }

        private static void DrawMeasurements(ProbeHost diagnostics, bool zh)
        {
            FrameAggregator frames = diagnostics.Frames;
            GUILayout.BeginVertical(UnityEngine.GUI.skin.box);
            DrawSectionHeader(ref expandFrames, L10n.Format("frames.title", zh, frames.Segment));
            if (expandFrames)
            {
                GUILayout.Label(L10n.Get("frames.help", zh), hintStyle);
                var controllers = diagnostics.Controllers;
                if (controllers != null && controllers.Interval > 0)
                {
                    string cpu = controllers.CpuMs < 0 ? "—" : $"{controllers.CpuMs:F1} ms";
                    GUILayout.Label(L10n.Format("frames.cpu", zh, controllers.Interval, cpu,
                        controllers.TopName ?? "—", controllers.TopMs), statusStyle);
                }
                if (controllers != null && !controllers.Dispatcher)
                    GUILayout.Label(L10n.Get("frames.dispatch_missing", zh), hintStyle);
                var budget = BackgroundBudget.Current;
                if (budget != null)
                    GUILayout.Label(L10n.Format("frames.budget", zh, budget.Batches, budget.TotalMs, budget.Deferred), statusStyle);
                if (Main.RuntimeOptimizations)
                    GUILayout.Label(L10n.Format("frames.queries", zh, Runtime.GameplayOptimizer.ClassQueries,
                        Runtime.GameplayOptimizer.BuffQueries, Runtime.GameplayOptimizer.OffensiveQueries,
                        Runtime.GameplayOptimizer.SurpriseQueries, Runtime.FrustumBuffer.Hits, Runtime.GameplayOptimizer.FactQueries), statusStyle);
                for (int i = 0; i < 3; i++)
                {
                    FrameBucket bucket = (FrameBucket)i;
                    FrameSummary now = frames.Snapshot(bucket);
                    FrameSummary last = frames.Previous(bucket);
                    if (now.Frames == 0 && last.Frames == 0) continue;
                    GUILayout.Label(L10n.Get("frames." + now.BucketName, zh), subHeaderStyle);
                    if (now.Frames > 0) DrawFrameSummary(now, frames.Segment, zh, statusStyle);
                    if (last.Frames > 0) DrawFrameSummary(last, frames.Segment - 1, zh, hintStyle);
                }
                if (GUILayout.Button(L10n.Get("frames.next", zh), GUILayout.ExpandWidth(false)))
                    diagnostics.NextSegment();
                DrawActivity(diagnostics.Activity, zh);
                if (diagnostics.LimitReached)
                    GUILayout.Label(diagnostics.WriteError ?? L10n.Get("sec.adv.diagnostics.limit", zh), errorStyle);
            }
            GUILayout.EndVertical();
        }

        private static void DrawFrameSummary(FrameSummary s, int segment, bool zh, GUIStyle style)
        {
            GUILayout.Label(L10n.Format("frames.stats", zh, segment, s.Seconds, s.Frames / s.Seconds, s.P50Ms,
                s.P95Ms, s.P99Ms, s.WorstMs, s.Over50, s.LongWithGc), style);
            GUILayout.Label(s.AllocSamples > 0 ? L10n.Format("frames.alloc", zh,
                s.AllocBytes / (1024d * s.AllocSamples), s.PeakAllocBytes / 1024d, s.AllocSamples)
                : L10n.Get("frames.alloc_missing", zh), style);
        }

        private static void EnsureStyles()
        {
            GUISkin skin = UnityEngine.GUI.skin;
            if (skin == cachedSkin && titleStyle != null) return;
            cachedSkin = skin;

            titleStyle = new GUIStyle(skin.label)
            {
                fontStyle = FontStyle.Bold,
                fontSize = Math.Max(13, skin.label.fontSize + 2),
                wordWrap = true
            };

            sectionHeaderStyle = new GUIStyle(skin.button)
            {
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleLeft
            };

            subHeaderStyle = new GUIStyle(skin.label)
            {
                fontStyle = FontStyle.Bold,
                wordWrap = true
            };
            subHeaderStyle.normal.textColor = new Color(0.92f, 0.88f, 0.72f);

            hintStyle = new GUIStyle(skin.label)
            {
                wordWrap = true
            };
            hintStyle.normal.textColor = new Color(0.75f, 0.75f, 0.75f);

            statusStyle = new GUIStyle(skin.label)
            {
                wordWrap = true
            };
            statusStyle.normal.textColor = new Color(0.72f, 0.88f, 0.98f);

            errorStyle = new GUIStyle(skin.label)
            {
                fontStyle = FontStyle.Bold,
                wordWrap = true
            };
            errorStyle.normal.textColor = new Color(1f, 0.45f, 0.45f);

            activeButtonStyle = new GUIStyle(skin.button)
            {
                fontStyle = FontStyle.Bold
            };
        }

        private static void DrawHeader(Configuration config, string currentLang, bool zh)
        {
            GUILayout.BeginVertical(UnityEngine.GUI.skin.box);
            GUILayout.BeginHorizontal();
            GUILayout.Label(L10n.Get("header.title", zh), titleStyle);
            GUILayout.FlexibleSpace();
            GUILayout.Label(L10n.Get("lang.label", zh), GUILayout.ExpandWidth(false));
            DrawLanguageButton(config, UiLanguage.Auto, L10n.Get("lang.auto", zh), currentLang);
            DrawLanguageButton(config, UiLanguage.Zh, "简体中文", currentLang);
            DrawLanguageButton(config, UiLanguage.En, "English", currentLang);
            GUILayout.EndHorizontal();
            GUILayout.Label(L10n.Get("header.subtitle", zh), hintStyle);
            GUILayout.EndVertical();
        }

        private static void DrawLanguageButton(Configuration config, string mode, string label, string currentMode)
        {
            bool selected = string.Equals(currentMode, mode, StringComparison.Ordinal);
            string text = selected ? "[" + label + "]" : label;
            GUIStyle style = selected ? activeButtonStyle : UnityEngine.GUI.skin.button;
            if (GUILayout.Button(text, style, GUILayout.ExpandWidth(false)))
                config.UiLanguage = mode;
        }

        private static void DrawLoadingSection(Configuration config, bool zh, Func<bool> syncLoadSlot)
        {
            GUILayout.BeginVertical(UnityEngine.GUI.skin.box);
            DrawSectionHeader(ref expandLoading, L10n.Get("sec.loading.title", zh));
            if (expandLoading)
            {
                GUILayout.Space(2f);

                bool skipLoad = GUILayout.Toggle(config.SkipDuplicateLoadCleanup, L10n.Get("sec.loading.skip_dup.label", zh));
                if (skipLoad != config.SkipDuplicateLoadCleanup)
                    ApplyLoadToggle(ref config.SkipDuplicateLoadCleanup, skipLoad, LoadFeature.ConfigureNormalSkip, syncLoadSlot);
                GUILayout.Label(L10n.Get("sec.loading.skip_dup.hint", zh), hintStyle);

                bool skipUpgrade = GUILayout.Toggle(config.SkipNoOpSaveUpgrades, L10n.Get("sec.loading.skip_upgrade.label", zh));
                if (skipUpgrade != config.SkipNoOpSaveUpgrades)
                    ApplyLoadToggle(ref config.SkipNoOpSaveUpgrades, skipUpgrade, v => LoadFeature.ConfigureSaveUpgrade(v), syncLoadSlot);
                GUILayout.Label(L10n.Get("sec.loading.skip_upgrade.hint", zh), hintStyle);

                bool reflectionBake = GUILayout.Toggle(config.FastReflectionProbeBake, L10n.Get("sec.loading.reflect_bake.label", zh));
                if (reflectionBake != config.FastReflectionProbeBake)
                    ApplyLoadToggle(ref config.FastReflectionProbeBake, reflectionBake, v => LoadFeature.ConfigureReflectionBake(v), syncLoadSlot);
                GUILayout.Label(L10n.Get("sec.loading.reflect_bake.hint", zh), hintStyle);

                DrawIndented(() =>
                {
                    bool deferDistantProbes = GUILayout.Toggle(config.DeferDistantReflectionProbes, L10n.Get("sec.loading.reflect_defer.label", zh));
                    if (deferDistantProbes != config.DeferDistantReflectionProbes)
                        ApplyLoadToggle(ref config.DeferDistantReflectionProbes, deferDistantProbes, v => LoadFeature.ConfigureDistantReflectionBake(v), syncLoadSlot);
                    GUILayout.Label(L10n.Get("sec.loading.reflect_defer.hint", zh), hintStyle);
                    if (config.DeferDistantReflectionProbes || LoadFeature.DeferredDistantProbes > 0)
                        GUILayout.Label(L10n.Format("sec.loading.reflect_defer.stats", zh, LoadFeature.DeferredDistantProbes), statusStyle);
                });

                bool skipSave = GUILayout.Toggle(config.SkipFirstCleanupOnSaveLoad, L10n.Get("sec.loading.skip_save_first.label", zh));
                if (skipSave != config.SkipFirstCleanupOnSaveLoad)
                    ApplyLoadToggle(ref config.SkipFirstCleanupOnSaveLoad, skipSave, v => LoadFeature.Configure(v), syncLoadSlot);
                GUILayout.Label(L10n.Get("sec.loading.skip_save_first.hint", zh), hintStyle);

                bool smartUnload = GUILayout.Toggle(config.DeferAreaAssetUnload, L10n.Get("sec.loading.smart_unload.label", zh));
                if (smartUnload != config.DeferAreaAssetUnload)
                    ApplyLoadToggle(ref config.DeferAreaAssetUnload, smartUnload, v => LoadFeature.ConfigureSmartAssetUnload(v), syncLoadSlot);
                GUILayout.Label(L10n.Get("sec.loading.smart_unload.hint", zh), hintStyle);
                if (config.DeferAreaAssetUnload || LoadFeature.SkippedSmartArea > 0)
                {
                    DrawIndented(() =>
                    {
                        GUILayout.Label(
                            L10n.Format(
                                "sec.loading.smart_unload.stats",
                                zh,
                                LoadFeature.SkippedSmartArea,
                                LoadFeature.ConsecutiveSmartSkips,
                                LoadCleanup.Main.SmartUnloadMaxConsecutiveSkips),
                            statusStyle);
                    });
                }

                bool responsive = GUILayout.Toggle(config.ResponsiveLoading, L10n.Get("sec.loading.responsive.label", zh));
                if (responsive != config.ResponsiveLoading)
                    ApplyLoadToggle(ref config.ResponsiveLoading, responsive, LoadFeature.ConfigureResponsiveLoading, syncLoadSlot);
                if (config.ResponsiveLoading)
                    GUILayout.Label(L10n.Format("sec.loading.responsive.hint", zh, OnOff(LoadCleanup.LoadWait.Active, zh),
                        LoadCleanup.LoadWait.DeferredFrames), hintStyle);

                bool skipSaveGc = GUILayout.Toggle(config.SkipSaveGc, L10n.Get("sec.loading.save_gc.label", zh));
                if (skipSaveGc != config.SkipSaveGc)
                    ApplyLoadToggle(ref config.SkipSaveGc, skipSaveGc, v => LoadFeature.ConfigureSkipSaveGc(v), syncLoadSlot);
                GUILayout.Label(L10n.Format("sec.loading.save_gc.hint", zh, LoadFeature.SkippedSaveGcs), hintStyle);
                DrawAssets(config, zh, syncLoadSlot);

                GUILayout.Space(2f);
                GUILayout.Label(
                    L10n.Format(
                        "sec.loading.stats",
                        zh,
                        LoadFeature.Skipped,
                        LoadFeature.SkippedSaveLoad,
                        LoadFeature.SkippedUpgradeFiles,
                        LoadFeature.SkippedUpgradeMegabytes,
                        LoadFeature.AcceleratedReflectionBakes),
                    statusStyle);

                GUILayout.Space(6f);
                GUILayout.Label(L10n.Get("sec.loading.sub_startup", zh), subHeaderStyle);

                bool deferCnp = GUILayout.Toggle(config.DeferCustomNpcPortraitsScan, L10n.Get("sec.loading.cnp_defer.label", zh));
                if (deferCnp != config.DeferCustomNpcPortraitsScan)
                {
                    ApplyLoadToggle(
                        ref config.DeferCustomNpcPortraitsScan,
                        deferCnp,
                        v => LoadFeature.ConfigureStartupModOpts(v, config.FastCodexLibBpCache),
                        syncLoadSlot);
                }
                GUILayout.Label(L10n.Get("sec.loading.cnp_defer.hint", zh), hintStyle);

                bool fastCodex = GUILayout.Toggle(config.FastCodexLibBpCache, L10n.Get("sec.loading.codex_fast.label", zh));
                if (fastCodex != config.FastCodexLibBpCache)
                {
                    ApplyLoadToggle(
                        ref config.FastCodexLibBpCache,
                        fastCodex,
                        v => LoadFeature.ConfigureStartupModOpts(config.DeferCustomNpcPortraitsScan, v),
                        syncLoadSlot);
                }
                GUILayout.Label(L10n.Get("sec.loading.codex_fast.hint", zh), hintStyle);

                bool fastBp = GUILayout.Toggle(config.FastBlueprintLoading, L10n.Get("sec.loading.fast_bp.label", zh));
                if (fastBp != config.FastBlueprintLoading)
                    ApplyLoadToggle(ref config.FastBlueprintLoading, fastBp, v => LoadFeature.ConfigureFastBlueprintLoading(v), syncLoadSlot);
                GUILayout.Label(L10n.Get("sec.loading.fast_bp.hint", zh), hintStyle);
                if (config.FastBlueprintLoading || LoadFeature.InMemoryBpLoads > 0 || LoadFeature.FastBpObjectCreates > 0)
                {
                    DrawIndented(() =>
                    {
                        GUILayout.Label(
                            L10n.Format(
                                "sec.loading.fast_bp.stats",
                                zh,
                                LoadFeature.InMemoryBpLoads,
                                LoadFeature.FastBpObjectCreates,
                                LoadFeature.FastBpRefs,
                                LoadFeature.FastBpTypeLookups,
                                LoadFeature.BpTagCacheHits),
                            statusStyle);
                    });
                }

                if (config.DeferCustomNpcPortraitsScan || config.FastCodexLibBpCache || LoadFeature.CnpPatched || LoadFeature.CodexPatched)
                {
                    string cnpStatus = !LoadFeature.CnpPatched
                        ? L10n.Get("sec.loading.cnp_not_found", zh)
                        : (LoadFeature.CnpDeferred && !LoadFeature.CnpMaterialized
                            ? L10n.Get("sec.loading.cnp_deferred", zh)
                            : (LoadFeature.CnpMaterialized
                                ? L10n.Format("sec.loading.cnp_materialized", zh, LoadFeature.CnpMaterializeMs)
                                : L10n.Get("sec.loading.cnp_ready", zh)));

                    string codexStatus = !LoadFeature.CodexPatched
                        ? L10n.Get("sec.loading.codex_not_found", zh)
                        : ((LoadFeature.CodexLoadedBlueprints > 0 || LoadFeature.CodexFastAdds > 0)
                            ? L10n.Format("sec.loading.codex_stats", zh, LoadFeature.CodexLoadedBlueprints, LoadFeature.CodexLoadMs, LoadFeature.CodexFastAdds)
                            : L10n.Get("sec.loading.codex_ready", zh));

                    GUILayout.Label(
                        L10n.Format("sec.loading.startup_stats", zh, cnpStatus, codexStatus),
                        statusStyle);
                }
            }
            GUILayout.EndVertical();
        }

        private static void DrawNpcSection(Configuration config, FeatureGroup features, bool zh, Func<bool> syncLoadSlot)
        {
            GUILayout.BeginVertical(UnityEngine.GUI.skin.box);
            DrawSectionHeader(ref expandNpc, L10n.Get("sec.npc.title", zh));
            if (expandNpc)
            {
                GUILayout.Space(2f);

                bool npc = GUILayout.Toggle(config.DeferredNpcViews, L10n.Get("sec.npc.views.label", zh));
                if (npc != config.DeferredNpcViews && (!features.Enabled || features.Npc.Set(npc)))
                    config.DeferredNpcViews = npc;
                GUILayout.Label(L10n.Get("sec.npc.views.hint", zh), hintStyle);

                DrawIndented(() =>
                {
                    if (config.DeferredNpcViews && features.Npc.Initialized)
                        NpcViews.DrawOptionsGui(zh, includeProfileOnly: false, hintStyle, statusStyle);
                    else if (!config.DeferredNpcViews)
                        GUILayout.Label(L10n.Get("sec.npc.views.disabled_hint", zh), hintStyle);
                    else
                        GUILayout.Label(L10n.Get("sec.npc.views.uninit_hint", zh), hintStyle);
                });

                GUILayout.Space(6f);

                bool lazyPlaceholder = GUILayout.Toggle(config.LazyPlaceholderLevelUp, L10n.Get("sec.npc.lazy_levelup.label", zh));
                if (lazyPlaceholder != config.LazyPlaceholderLevelUp)
                    ApplyLoadToggle(ref config.LazyPlaceholderLevelUp, lazyPlaceholder, v => LoadFeature.ConfigureLazyPlaceholderLevelUp(v), syncLoadSlot);
                GUILayout.Label(L10n.Get("sec.npc.lazy_levelup.hint", zh), hintStyle);
                if (config.LazyPlaceholderLevelUp && features.LoadCleanup.Active && !LoadCleanup.LazyPlaceholderLevelUp.HasPatch)
                    GUILayout.Label(L10n.Get("sec.npc.lazy_levelup.unavailable", zh), errorStyle);
                else if (LoadCleanup.LazyPlaceholderLevelUp.LivingSuspended)
                    GUILayout.Label(L10n.Get("sec.npc.lazy_levelup.suspended", zh), errorStyle);
                DrawNpcDetails(config, zh);

                if (config.LazyPlaceholderLevelUp ||
                    LoadFeature.DeferredPlaceholderUnits > 0 ||
                    LoadFeature.MaterializedPlaceholderUnits > 0)
                {
                    DrawIndented(() =>
                    {
                        GUILayout.Label(
                            L10n.Format(
                                "sec.npc.lazy_levelup.stats",
                                zh,
                                LoadFeature.DeferredPlaceholderUnits,
                                LoadFeature.DeferredPlaceholderHidden,
                                LoadFeature.DeferredPlaceholderDead,
                                LoadFeature.DeferredPlaceholderHub,
                                LoadFeature.MaterializedPlaceholderUnits,
                                LoadCleanup.LazyPlaceholderLevelUp.ProtectedLiving,
                                LoadFeature.LazyPlaceholderFaults),
                            statusStyle);
                    });
                }
            }
            GUILayout.EndVertical();
        }

        private static void DrawRuntimeSection(Configuration config, FeatureGroup features, Diagnostics.ProbeHost diagnostics,
            bool zh, Func<bool> syncLoadSlot)
        {
            GUILayout.BeginVertical(UnityEngine.GUI.skin.box);
            DrawSectionHeader(ref expandRuntime, L10n.Get("sec.runtime.title", zh));
            if (expandRuntime)
            {
                GUILayout.Space(2f);

                bool optimize = GUILayout.Toggle(config.RuntimeOptimizations, L10n.Get("runtime.optimize", zh));
                bool shared = GUILayout.Toggle(config.SharedFrameBudget, L10n.Get("runtime.budget", zh));
                bool skeleton = GUILayout.Toggle(config.ReuseSkeletonJobs, L10n.Get("runtime.skeleton", zh));
                bool lights = GUILayout.Toggle(config.EarlyLightJobs, L10n.Get("runtime.lights", zh));
                if (optimize != config.RuntimeOptimizations || shared != config.SharedFrameBudget ||
                    skeleton != config.ReuseSkeletonJobs || lights != config.EarlyLightJobs)
                {
                    config.EarlyLightJobs = lights;
                    config.ReuseSkeletonJobs = skeleton;
                    config.RuntimeOptimizations = optimize;
                    config.SharedFrameBudget = shared;
                    if (features.Enabled)
                    {
                        Main.ApplyRuntimeSettings();
                        diagnostics.NextSegment();
                    }
                }
                GUILayout.Label(L10n.Get("runtime.help", zh), hintStyle);
                if (config.EarlyLightJobs)
                    GUILayout.Label(L10n.Format("runtime.lights_stats", zh, OnOff(Runtime.LightJobs.Enabled, zh),
                        Runtime.LightJobs.Hits), hintStyle);
                if (config.ReuseSkeletonJobs)
                    GUILayout.Label(L10n.Format("runtime.skeleton_stats", zh, OnOff(Runtime.SkeletonBuffer.Enabled, zh),
                        Runtime.SkeletonBuffer.Hits, Runtime.SkeletonBuffer.LastRequested, Runtime.SkeletonBuffer.LastCapacity), hintStyle);
                bool lifecycle = GUILayout.Toggle(config.LifecycleCleanup, L10n.Get("sec.runtime.lifecycle.label", zh));
                if (lifecycle != config.LifecycleCleanup && (!features.Enabled || features.Lifecycle.Set(lifecycle)))
                    config.LifecycleCleanup = lifecycle;
                GUILayout.Label(L10n.Get("sec.runtime.lifecycle.hint", zh), hintStyle);

                GUILayout.Space(4f);

                bool smoothSelect = GUILayout.Toggle(config.SmoothSelectionAndOvertips, L10n.Get("sec.runtime.selection_overtip.label", zh));
                if (smoothSelect != config.SmoothSelectionAndOvertips)
                    ApplyLoadToggle(ref config.SmoothSelectionAndOvertips, smoothSelect, v => LoadFeature.ConfigureSelectionOvertipFix(v), syncLoadSlot);
                GUILayout.Label(L10n.Get("sec.runtime.selection_overtip.hint", zh), hintStyle);
                if (config.SmoothSelectionAndOvertips ||
                    LoadFeature.SkippedRedundantSelects > 0 ||
                    LoadFeature.SkippedInactiveOvertips > 0 ||
                    LoadFeature.KilledTweenBatches > 0)
                {
                    DrawIndented(() =>
                    {
                        GUILayout.Label(
                            L10n.Format(
                                "sec.runtime.selection_overtip.stats",
                                zh,
                                LoadFeature.SkippedRedundantSelects,
                                LoadFeature.SkippedInactiveOvertips,
                                LoadFeature.KilledTweenBatches),
                            statusStyle);
                    });
                }

                GUILayout.Space(4f);

                bool fastCharGen = GUILayout.Toggle(config.FastCharGenAndLevelUp, L10n.Get("sec.runtime.fast_chargen.label", zh));
                if (fastCharGen != config.FastCharGenAndLevelUp)
                    ApplyLoadToggle(ref config.FastCharGenAndLevelUp, fastCharGen, v => LoadFeature.ConfigureFastCharGen(v), syncLoadSlot);
                GUILayout.Label(L10n.Get("sec.runtime.fast_chargen.hint", zh), hintStyle);
                if (config.FastCharGenAndLevelUp ||
                    LoadFeature.SkippedPreviewRebuilds > 0 ||
                    LoadFeature.ReusedRecommendationVms > 0 ||
                    LoadFeature.SkippedSearchRebuilds > 0)
                {
                    DrawIndented(() =>
                    {
                        GUILayout.Label(
                            L10n.Format(
                                "sec.runtime.fast_chargen.stats",
                                zh,
                                LoadFeature.SkippedPreviewRebuilds,
                                LoadFeature.ReusedRecommendationVms,
                                LoadFeature.SkippedSearchRebuilds),
                            statusStyle);
                    });
                }

                GUILayout.Space(4f);

                bool lazyPartyBuffs = GUILayout.Toggle(config.LazyPartyBuffs, L10n.Get("sec.runtime.party_buffs.label", zh));
                if (lazyPartyBuffs != config.LazyPartyBuffs && (!features.Enabled || features.LazyPartyBuffs.Set(lazyPartyBuffs)))
                    config.LazyPartyBuffs = lazyPartyBuffs;
                GUILayout.Label(L10n.Get("sec.runtime.party_buffs.hint", zh), hintStyle);
                string partyBuffError = LazyPartyBuffsPatch.RuntimeError ?? features.LazyPartyBuffs.Error;
                if (partyBuffError != null) GUILayout.Label(partyBuffError, errorStyle);
                GUILayout.Space(4f);

                bool progression = GUILayout.Toggle(config.FastProgressionPanel, L10n.Get("sec.runtime.progression.label", zh));
                if (progression != config.FastProgressionPanel && (!features.Enabled || features.Progression.Set(progression)))
                    config.FastProgressionPanel = progression;
                GUILayout.Label(L10n.Format("sec.runtime.progression.hint", zh, FastProgression.Skipped), hintStyle);

                GUILayout.Space(4f);

                bool fastFont = GUILayout.Toggle(config.FastFontRendering, L10n.Get("sec.runtime.fast_font.label", zh));
                if (fastFont != config.FastFontRendering)
                    ApplyLoadToggle(ref config.FastFontRendering, fastFont, v => LoadFeature.ConfigureFastFontRendering(v), syncLoadSlot);
                GUILayout.Label(L10n.Get("sec.runtime.fast_font.hint", zh), hintStyle);
                if (config.FastFontRendering ||
                    LoadFeature.SkippedKerningRescans > 0 ||
                    LoadFeature.OptimizedFontAssets > 0 ||
                    LoadFeature.FontMapCacheHits > 0 ||
                    LoadFeature.SkippedFontDiskSaves > 0)
                {
                    DrawIndented(() =>
                    {
                        GUILayout.Label(
                            L10n.Format(
                                "sec.runtime.fast_font.stats",
                                zh,
                                LoadFeature.SkippedKerningRescans,
                                LoadFeature.OptimizedFontAssets,
                                LoadFeature.FontMapCacheHits,
                                LoadFeature.SkippedFontDiskSaves),
                            statusStyle);
                    });
                }

                GUILayout.Space(4f);
                GUILayout.Label(L10n.Format("runtime.cache", zh, LoadCleanup.FastFontRendering.PendingGlyphs,
                    SpellbookCopy.IndexHits, FastProgression.ReusedRows), statusStyle);
                GcTuning.Main.DrawGui(config, zh, hintStyle, statusStyle);
                GUILayout.Space(4f);

                bool corpseCleanup = GUILayout.Toggle(config.CleanDeadCorpsesOnWorldMap, L10n.Get("sec.runtime.corpse_cleanup.label", zh));
                if (corpseCleanup != config.CleanDeadCorpsesOnWorldMap)
                    ApplyLoadToggle(ref config.CleanDeadCorpsesOnWorldMap, corpseCleanup, v => LoadFeature.ConfigureDeadCorpseCleanup(v), syncLoadSlot);
                GUILayout.Label(L10n.Get("sec.runtime.corpse_cleanup.hint", zh), hintStyle);
                if (config.CleanDeadCorpsesOnWorldMap ||
                    LoadFeature.RemovedDeadCorpses > 0 ||
                    LoadFeature.KeptSpecialCorpses > 0)
                {
                    DrawIndented(() =>
                    {
                        GUILayout.Label(
                            L10n.Format(
                                "sec.runtime.corpse_cleanup.stats",
                                zh,
                                LoadFeature.RemovedDeadCorpses,
                                LoadFeature.CleanedDeadCorpseAreas,
                                LoadFeature.KeptSpecialCorpses),
                            statusStyle);
                    });
                }

                GUILayout.Space(4f);

                bool merchant = GUILayout.Toggle(config.MerchantSaleCleanup, L10n.Get("sec.runtime.merchant.label", zh));
                if (merchant != config.MerchantSaleCleanup && (!features.Enabled || features.Merchant.Set(merchant)))
                    config.MerchantSaleCleanup = merchant;
                GUILayout.Label(L10n.Get("sec.runtime.merchant.hint", zh), hintStyle);
                DrawIndented(() =>
                {
                    string statusText = MerchantCleanup.Halted
                        ? L10n.Get("sec.runtime.merchant.halted", zh)
                        : L10n.Get("sec.runtime.merchant.active", zh);
                    GUILayout.Label(
                        L10n.Format("sec.runtime.merchant.stats", zh, MerchantCleanup.RemovedStacks, MerchantCleanup.RemovedUnits, statusText),
                        statusStyle);
                });
            }
            GUILayout.EndVertical();
        }

        private static void DrawAdvancedSection(
            Configuration config,
            FeatureGroup features,
            Diagnostics.ProbeHost diagnostics,
            bool zh,
            Func<bool> syncLoadSlot)
        {
            string badge = features.Diagnostics.Active
                ? L10n.Get("sec.adv.badge_on", zh)
                : L10n.Get("sec.adv.badge_off", zh);

            GUILayout.BeginVertical(UnityEngine.GUI.skin.box);
            DrawSectionHeader(ref expandAdvanced, L10n.Get("sec.adv.title", zh), badge);
            if (expandAdvanced)
            {
                GUILayout.Space(2f);

                GUILayout.Label(L10n.Get("sec.adv.sub_compat", zh), subHeaderStyle);
                bool legacyTolerance = GUILayout.Toggle(config.LegacySaveEnchantmentTolerance, L10n.Get("sec.adv.legacy_enchant.label", zh));
                if (legacyTolerance != config.LegacySaveEnchantmentTolerance)
                    ApplyLoadToggle(ref config.LegacySaveEnchantmentTolerance, legacyTolerance, v => LoadFeature.ConfigureLegacyTolerance(v), syncLoadSlot);
                GUILayout.Label(L10n.Format("sec.adv.legacy_enchant.hint", zh, LoadFeature.SuppressedLegacyEnchantments), hintStyle);

                GUILayout.Space(4f);

                GUILayout.Label(L10n.Get("sec.adv.sub_experiments", zh), subHeaderStyle);
                bool fastTexture = GUILayout.Toggle(config.FastTextureWait, L10n.Get("sec.adv.fast_texture.label", zh));
                if (fastTexture != config.FastTextureWait)
                    ApplyLoadToggle(ref config.FastTextureWait, fastTexture, v => LoadFeature.ConfigureTexture(v, config.TextureWaitBurst), syncLoadSlot);
                GUILayout.Label(L10n.Format("sec.adv.fast_texture.hint", zh, LoadFeature.PumpedTextures,
                    LoadCleanup.DxtWorker.Assisted), hintStyle);
                config.DirectTextureReadback = GUILayout.Toggle(config.DirectTextureReadback, L10n.Get("sec.adv.direct_readback.label", zh));
                GUILayout.Label(L10n.Format("sec.adv.direct_readback.hint", zh, LoadCleanup.DxtReadback.Completed,
                    LoadCleanup.DxtReadback.Failed), hintStyle);

                bool friendlyAuraScans = GUILayout.Toggle(config.FriendlyAuraScans, L10n.Get("sec.adv.aura_scans.label", zh));
                if (friendlyAuraScans != config.FriendlyAuraScans && (!features.Enabled || features.FriendlyAuraScans.Set(friendlyAuraScans)))
                    config.FriendlyAuraScans = friendlyAuraScans;
                GUILayout.Label(L10n.Get("sec.adv.aura_scans.hint", zh), hintStyle);
                string auraError = features.FriendlyAuraError;
                if (auraError != null) GUILayout.Label(auraError, errorStyle);
                GUILayout.Space(4f);

                bool fastSpell = GUILayout.Toggle(config.SpellbookCopyFast, L10n.Get("sec.adv.spellbook_fast.label", zh));
                if (fastSpell != config.SpellbookCopyFast && (!features.Enabled || features.Spellbook.Set(fastSpell)))
                {
                    config.SpellbookCopyFast = fastSpell;
                    if (diagnostics != null) diagnostics.SkipKnownReadd = features.Spellbook.Active;
                }
                GUILayout.Label(L10n.Format("sec.adv.spellbook_fast.hint", zh, SpellbookCopy.Skipped), hintStyle);

                GUILayout.Space(4f);

                GUILayout.Label(L10n.Get("sec.adv.sub_diag", zh), subHeaderStyle);
                bool diagnosticsOn = GUILayout.Toggle(config.Diagnostics, L10n.Get("sec.adv.diagnostics.label", zh));
                if (diagnosticsOn != config.Diagnostics && (!features.Enabled || features.Diagnostics.Set(diagnosticsOn)))
                    config.Diagnostics = diagnosticsOn;
                bool light = GUILayout.Toggle(config.DiagnosticsLightweight, L10n.Get("sec.adv.light.label", zh));
                if (light != config.DiagnosticsLightweight && (!features.Diagnostics.Active || features.Diagnostics.Set(false)))
                {
                    config.DiagnosticsLightweight = diagnostics.Lightweight = light;
                    if (features.Enabled && config.Diagnostics) features.Diagnostics.Set(true);
                }
                GUILayout.Label(L10n.Get("sec.adv.light.hint", zh), hintStyle);
                bool thread = GUILayout.Toggle(config.MainThreadDiagnostics, L10n.Get("runtime.thread", zh));
                if (thread != config.MainThreadDiagnostics && (!features.Diagnostics.Active || features.Diagnostics.Set(false)))
                {
                    config.MainThreadDiagnostics = diagnostics.MainThreadDiagnostics = thread;
                    if (features.Enabled && config.Diagnostics && !features.Diagnostics.Set(true))
                    {
                        config.MainThreadDiagnostics = diagnostics.MainThreadDiagnostics = !thread;
                        features.Diagnostics.Set(true);
                    }
                }
                GUILayout.Label(L10n.Get("runtime.thread_help", zh), hintStyle);
                if (diagnostics != null && diagnostics.LogPath != null)
                {
                    string limitTag = diagnostics.LimitReached ? (diagnostics.WriteError ?? L10n.Get("sec.adv.diagnostics.limit", zh)) : string.Empty;
                    DrawIndented(() =>
                    {
                        GUILayout.Label(L10n.Format("sec.adv.diagnostics.path", zh, diagnostics.LogPath, limitTag), statusStyle);
                    });
                }

                if (features.Npc.Initialized)
                    NpcViews.DrawProfileOnlyToggle(zh);

                bool debugReload = GUILayout.Toggle(config.DebugReloadAreaKey, L10n.Get("sec.adv.debug_reload.label", zh));
                if (debugReload != config.DebugReloadAreaKey)
                    config.DebugReloadAreaKey = debugReload;

                GUILayout.Space(4f);

                GUILayout.Label(L10n.Get("sec.adv.sub_status", zh), subHeaderStyle);
                GUILayout.Label(
                    L10n.Format(
                        "sec.adv.status_summary",
                        zh,
                        OnOff(features.Lifecycle.Active, zh),
                        OnOff(features.Npc.Active, zh),
                        OnOff(features.LoadCleanup.Active, zh),
                        OnOff(config.SkipDuplicateLoadCleanup && features.LoadCleanup.Active, zh),
                        OnOff(LoadCleanup.SaveUpgrade.Enabled && features.LoadCleanup.Active, zh),
                        OnOff(features.Merchant.Active, zh),
                        OnOff(features.Diagnostics.Active, zh),
                        OnOff(GcTuning.Main.RuntimeIsIncremental, zh)),
                    statusStyle);
            }
            GUILayout.EndVertical();
        }

        private static void DrawErrorsSection(FeatureGroup features, bool zh)
        {
            if (features.Lifecycle.Error == null &&
                features.Npc.Error == null &&
                features.LoadCleanup.Error == null &&
                features.Merchant.Error == null &&
                features.Diagnostics.Error == null &&
                features.Spellbook.Error == null &&
                features.Progression.Error == null)
                return;

            GUILayout.Space(4f);
            GUILayout.BeginVertical(UnityEngine.GUI.skin.box);
            GUILayout.Label(L10n.Get("err.title", zh), errorStyle);
            if (features.Lifecycle.Error != null) GUILayout.Label(L10n.Get("err.lifecycle", zh) + ": " + features.Lifecycle.Error, errorStyle);
            if (features.Npc.Error != null) GUILayout.Label(L10n.Get("err.npc", zh) + ": " + features.Npc.Error, errorStyle);
            if (features.LoadCleanup.Error != null) GUILayout.Label(L10n.Get("err.load", zh) + ": " + features.LoadCleanup.Error, errorStyle);
            if (features.Merchant.Error != null) GUILayout.Label(L10n.Get("err.merchant", zh) + ": " + features.Merchant.Error, errorStyle);
            if (features.Diagnostics.Error != null) GUILayout.Label(L10n.Get("err.diag", zh) + ": " + features.Diagnostics.Error, errorStyle);
            if (features.Spellbook.Error != null) GUILayout.Label(L10n.Get("sec.adv.spellbook_fast.label", zh) + ": " + features.Spellbook.Error, errorStyle);
            if (features.Progression.Error != null) GUILayout.Label(L10n.Get("sec.runtime.progression.label", zh) + ": " + features.Progression.Error, errorStyle);
            GUILayout.EndVertical();
        }

        private static void DrawSectionHeader(ref bool expanded, string title, string summaryBadge = null)
        {
            string prefix = expanded ? "[-] " : "[+] ";
            string text = string.IsNullOrEmpty(summaryBadge)
                ? prefix + title
                : prefix + title + "  (" + summaryBadge + ")";
            if (GUILayout.Button(text, sectionHeaderStyle))
                expanded = !expanded;
        }

        private static void DrawIndented(Action body)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Space(20f);
            GUILayout.BeginVertical();
            body();
            GUILayout.EndVertical();
            GUILayout.EndHorizontal();
        }

        private static void ApplyLoadToggle(ref bool field, bool next, Action<bool> configure, Func<bool> syncLoadSlot)
        {
            bool previous = field;
            field = next;
            configure(next);
            if (syncLoadSlot != null && !syncLoadSlot())
            {
                field = previous;
                configure(previous);
            }
        }

        private static string OnOff(bool value, bool zh) => L10n.Get(value ? "common.on" : "common.off", zh);
    }
}
