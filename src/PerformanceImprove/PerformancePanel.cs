using System;
using System.Linq;
using PerformanceImprove.Diagnostics;
using UnityEngine;
using Atlas = PerformanceImprove.LoadCleanup.AtlasReuse;
using Levels = PerformanceImprove.LoadCleanup.LazyPlaceholderLevelUp;
using NpcDetails = WrathDeferredNpcViews.NpcDiagnostics;
using NpcViews = WrathDeferredNpcViews.Main;
using Portraits = PerformanceImprove.LoadCleanup.PortraitFastPath;

namespace PerformanceImprove
{
    internal static partial class SettingsUi
    {
        private static bool expandRanking, expandActivity;
        private static bool? presetResult;
        private static float nextNpcSnapshot, nextRanking;
        private static int pendingPage, recentPage;
        private static (string Blueprint, int Level, string State, string Reason)[] pending, recent;
        private static string[] startupRows, runtimeRows;
        private static bool rankingZh;

        private static void DrawProfiles(Configuration config, bool zh)
        {
            GUILayout.BeginVertical(GUI.skin.box);
            GUILayout.BeginHorizontal();
            GUILayout.Label(L10n.Get("preset.title", zh), subHeaderStyle);
            if (GUILayout.Button(L10n.Get("preset.safe", zh))) presetResult = Main.ApplyPreset(Preset.Conservative);
            if (GUILayout.Button(L10n.Get("preset.normal", zh))) presetResult = Main.ApplyPreset(Preset.Balanced);
            if (GUILayout.Button(L10n.Get("preset.fast", zh))) presetResult = Main.ApplyPreset(Preset.Aggressive);
            if (config.BeforePreset != null && GUILayout.Button(L10n.Get("preset.undo", zh)))
                presetResult = Main.ApplyPreset(Preset.Custom);
            GUILayout.EndHorizontal();
            GUILayout.Label(L10n.Get("preset.note", zh), hintStyle);
            if (presetResult.HasValue)
                GUILayout.Label(L10n.Get(presetResult.Value ? "preset.ok" : "preset.error", zh), presetResult.Value ? statusStyle : errorStyle);
            GUILayout.EndVertical();
        }

        private static void DrawRanking(Configuration config, FeatureGroup features, ProbeHost diagnostics, bool zh)
        {
            GUILayout.BeginVertical(GUI.skin.box);
            DrawSectionHeader(ref expandRanking, L10n.Get("rank.title", zh), OnOff(ModRanking.Active, zh));
            if (expandRanking)
            {
                bool next = GUILayout.Toggle(config.ModTimings, L10n.Get("rank.toggle", zh));
                if (next != config.ModTimings)
                {
                    if (!next) diagnostics.FlushRanking();
                    if (!features.Enabled || (next ? ModRanking.Start() : ModRanking.Stop()))
                    {
                        config.ModTimings = next;
                        diagnostics.NextSegment();
                        startupRows = runtimeRows = null;
                    }
                }
                GUILayout.Label(L10n.Get("rank.help", zh), hintStyle);
                if (ModRanking.Error != null) GUILayout.Label(ModRanking.Error, errorStyle);
                if (ModRanking.Active)
                {
                    if (runtimeRows == null || rankingZh != zh || Time.realtimeSinceStartup >= nextRanking)
                    {
                        rankingZh = zh;
                        nextRanking = Time.realtimeSinceStartup + 1;
                        startupRows = ModRanking.Startup.OrderByDescending(p => p.Value).Take(5)
                            .Select(p => $"{p.Key}    {p.Value:F0} ms").ToArray();
                        runtimeRows = ModRanking.Runtime.OrderByDescending(p => p.Value.Total).Take(5)
                            .Select(p => L10n.Format("rank.stats", zh, p.Key, p.Value.Milliseconds, p.Value.Calls,
                                p.Value.Milliseconds / Math.Max(1, p.Value.Calls), p.Value.MaxMs)).ToArray();
                    }
                    GUILayout.Label(L10n.Get("rank.load", zh), subHeaderStyle);
                    foreach (string row in startupRows) GUILayout.Label(row, statusStyle);
                    GUILayout.Label(L10n.Get("rank.run", zh), subHeaderStyle);
                    foreach (string row in runtimeRows) GUILayout.Label(row, statusStyle);
                }
            }
            GUILayout.EndVertical();
        }

        private static string MemoryValue(long mb, long? delta, bool previous) =>
            mb <= 0 ? "—" : previous && delta.HasValue ? $"{mb} ({delta:+0;-0;0})" : mb.ToString();

        private static void DrawActivity(ActivityMonitor activity, bool zh)
        {
            DrawSectionHeader(ref expandActivity, L10n.Get("activity.title", zh));
            if (!expandActivity) return;
            GUILayout.Label(L10n.Get("activity.stalls", zh), hintStyle);
            if (activity.Recent.Count == 0) GUILayout.Label(L10n.Get("activity.empty", zh), statusStyle);
            foreach (var row in activity.Recent)
            {
                string bucket = L10n.Get("frames." + row.Bucket.ToString().ToLowerInvariant(), zh);
                string peak = row.Slowest == null ? "" : $"{row.Slowest} {row.PeakMs:F1} ms";
                GUILayout.Label(L10n.Format("activity.frame", zh, row.Time, bucket, row.Duration, row.Gc, row.Views,
                    row.Levels, row.UiUpdates, row.Stage, peak), statusStyle);
                if (row.Controller != null || row.Allocated >= 0)
                    GUILayout.Label(L10n.Format("frames.detail", zh, row.Controller ?? "—", row.ControllerMs,
                        row.Allocated >= 0 ? $"{row.Allocated / 1024d:F1} KiB" : "—"), hintStyle);
            }
            GUILayout.Label(L10n.Get("activity.memory", zh), hintStyle);
            if (activity.Visits.Count == 0) GUILayout.Label(L10n.Get("activity.empty", zh), statusStyle);
            foreach (var row in activity.Visits)
                GUILayout.Label(L10n.Format("activity.sample", zh, row.Area, MemoryValue(row.Private, row.PrivateDelta, row.Previous),
                    MemoryValue(row.Unity, row.UnityDelta, row.Previous), MemoryValue(row.Mono, row.MonoDelta, row.Previous)), statusStyle);
        }

        private static void DrawAssets(Configuration config, bool zh, Func<bool> sync)
        {
            config.MemoryGrowthGuard = LoadCleanup.Main.MonitorGrowth = GUILayout.Toggle(config.MemoryGrowthGuard,
                L10n.Format("assets.guard", zh, LoadCleanup.Main.GuardedLoads));
            bool atlas = GUILayout.Toggle(config.ReuseCharacterAtlases, L10n.Get("assets.atlas", zh));
            if (atlas != config.ReuseCharacterAtlases)
                ApplyLoadToggle(ref config.ReuseCharacterAtlases, atlas, value => Atlas.Enabled = value, sync);
            if (config.ReuseCharacterAtlases)
                GUILayout.Label(Atlas.Patched && Atlas.Enabled ? L10n.Format("assets.atlasStats", zh, Atlas.Deduplicated, Atlas.Reused,
                    Atlas.Built, Atlas.BuildMs, Atlas.DxtRequests, Atlas.DxtMs, Atlas.Readbacks, Atlas.ReadbackMs)
                    : L10n.Get("assets.inactive", zh), statusStyle);
            bool portraits = GUILayout.Toggle(config.FastCustomNpcPortraits, L10n.Get("assets.portraits", zh));
            if (portraits != config.FastCustomNpcPortraits)
                ApplyLoadToggle(ref config.FastCustomNpcPortraits, portraits, value => Portraits.Enabled = value, sync);
            if (config.FastCustomNpcPortraits)
                GUILayout.Label(Portraits.Patched ? L10n.Format("assets.portraitStats", zh, Portraits.SkippedCopies,
                    Portraits.Deferred, Portraits.Decoded) : L10n.Get("assets.inactive", zh), statusStyle);
        }

        private static void DrawNpcDetails(Configuration config, bool zh)
        {
            config.AdaptiveNpcWarmup = NpcViews.AdaptiveWarmup = GUILayout.Toggle(config.AdaptiveNpcWarmup, L10n.Get("npc.adaptive", zh));
            GUILayout.Label(L10n.Format("npc.summary", zh, NpcViews.PendingViews, Levels.PendingLevels, NpcViews.BudgetedViews,
                Levels.BudgetedLevels, NpcViews.FailedViews, NpcViews.RetrySkips), statusStyle);
            config.NpcDetails = NpcDetails.Enabled = GUILayout.Toggle(config.NpcDetails, L10n.Get("npc.detail", zh));
            if (!config.NpcDetails)
            {
                pending = recent = null;
                pendingPage = recentPage = 0;
                return;
            }
            if (pending == null || Time.realtimeSinceStartup >= nextNpcSnapshot)
            {
                nextNpcSnapshot = Time.realtimeSinceStartup + 1;
                pending = NpcDetails.Pending();
                recent = NpcDetails.Recent();
            }
            DrawNpcPage("npc.list", zh, pending, ref pendingPage);
            DrawNpcPage("npc.events", zh, recent, ref recentPage);
        }

        private static void DrawNpcPage(string title, bool zh,
            (string Blueprint, int Level, string State, string Reason)[] rows, ref int page)
        {
            const int size = 8;
            int last = Math.Max(0, (rows.Length - 1) / size);
            page = Math.Min(last, page);
            GUILayout.BeginHorizontal();
            GUILayout.Label(L10n.Get(title, zh) + " (" + rows.Length + ")", subHeaderStyle);
            if (last > 0)
            {
                if (GUILayout.Button("<", GUILayout.Width(40))) page = Math.Max(0, page - 1);
                GUILayout.Label($"{page + 1} / {last + 1}", GUILayout.ExpandWidth(false));
                if (GUILayout.Button(">", GUILayout.Width(40))) page = Math.Min(last, page + 1);
            }
            GUILayout.EndHorizontal();
            for (int i = page * size; i < Math.Min(rows.Length, (page + 1) * size); i++)
            {
                var row = rows[i];
                string level = row.Level < 0 ? "?" : row.Level.ToString();
                GUILayout.Label($"{row.Blueprint}  Lv.{level}    {L10n.Get("npc." + row.State, zh)} · {row.Reason}", statusStyle);
            }
        }
    }
}
