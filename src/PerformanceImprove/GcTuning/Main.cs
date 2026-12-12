using System;
using System.Globalization;
using System.IO;
using System.Reflection;
using HarmonyLib;
using Kingmaker.Localization;
using Kingmaker.Localization.Shared;
using Kingmaker.PubSubSystem;
using UnityEngine;
using UnityEngine.Scripting;
using UnityModManagerNet;

namespace PerformanceImprove.GcTuning
{
    /// <summary>
    /// Coordinates automatic <c>boot.config</c> management, live incremental GC time slicing,
    /// crash-streak rollback, main-menu notifications, and localized UMM controls.
    /// </summary>
    internal static class Main
    {
        internal const string HarmonyId = "PerformanceImprove.GcTuning";

        private static UnityModManager.ModEntry entry;
        private static Configuration activeConfig;
        private static Harmony harmony;
        private static string bootPath;
        private static string guardPath;
        private static GuardState guard = new GuardState();
        private static bool initialized;
        private static bool quittingSubscribed;

        internal static bool RuntimeIsIncremental { get; private set; }
        internal static ulong RuntimeSliceNs { get; private set; }
        internal static BootStateKind BootStateKind { get; private set; } = BootStateKind.None;
        internal static int? BootConfiguredValue { get; private set; }
        internal static string BootStateLabel { get; private set; } = "uninitialized";
        internal static int UncleanStreak => guard?.UncleanStreak ?? 0;
        internal static bool PendingRestart { get; private set; }
        internal static string LastError { get; private set; }

        internal static void Initialize(UnityModManager.ModEntry modEntry, Configuration config)
        {
            entry = modEntry;
            activeConfig = config;
            initialized = true;
            LastError = null;
            RefreshRuntimeGc();

            bootPath = Path.Combine(Application.dataPath, "boot.config");
            guardPath = Path.Combine(modEntry.Path, "GcGuard.json");
            guard = CrashGuard.Load(guardPath);

            RefreshBootState();
            GuardOutcome outcome = CrashGuard.OnLoad(guard, RuntimeIsIncremental, BootStateKind);
            if (outcome == GuardOutcome.Rollback)
            {
                // Mark this recovery process non-incremental in guard state so a subsequent crash
                // during recovery will not re-fire the rollback banner.
                guard.Incremental = false;
                if (config != null)
                {
                    config.IncrementalGc = false;
                    config.IncrementalGcAutoDisabled = true;
                    try { config.Save(modEntry); } catch { }
                }
                TryRemoveOwnedBootEntry();
                RefreshBootState();
                PendingRestart = RuntimeIsIncremental;
                modEntry?.Logger?.Log("Incremental GC auto-disabled after 2 consecutive abnormal exits.");
            }
            else
            {
                Reconcile(config, queueRestartNotice: true);
            }

            try { CrashGuard.Save(guardPath, guard); }
            catch (Exception ex) { LastError = ex.Message; }

            if (!quittingSubscribed)
            {
                Application.quitting += OnQuitting;
                quittingSubscribed = true;
            }

            InstallMenuHook();
        }

        private static void InstallMenuHook()
        {
            try
            {
                MethodInfo menuStart = AccessTools.DeclaredMethod(typeof(Kingmaker.MainMenu), "Start", Type.EmptyTypes);
                if (menuStart == null)
                {
                    LastError = "MainMenu.Start not found";
                    return;
                }
                harmony = harmony ?? new Harmony(HarmonyId);
                harmony.Patch(menuStart, postfix: new HarmonyMethod(typeof(Main), nameof(MainMenuStartPostfix)));
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                entry?.Logger?.Log("GcTuning MainMenu hook skipped: " + ex.Message);
            }
        }

        internal static void Unload()
        {
            if (quittingSubscribed)
            {
                Application.quitting -= OnQuitting;
                quittingSubscribed = false;
            }
            try { harmony?.UnpatchAll(HarmonyId); } catch { }
            harmony = null;
            initialized = false;
        }

        private static void RefreshRuntimeGc()
        {
            try
            {
                RuntimeIsIncremental = GarbageCollector.isIncremental;
                RuntimeSliceNs = GarbageCollector.incrementalTimeSliceNanoseconds;
            }
            catch
            {
                RuntimeIsIncremental = false;
                RuntimeSliceNs = 0;
            }
        }

        internal static void ApplyLiveSlice(int sliceMs)
        {
            int clamped = BootConfig.ClampSliceMs(sliceMs);
            if (!RuntimeIsIncremental || BootStateKind != BootStateKind.Ours) return;
            try
            {
                GarbageCollector.incrementalTimeSliceNanoseconds = (ulong)clamped * 1_000_000UL;
                RuntimeSliceNs = GarbageCollector.incrementalTimeSliceNanoseconds;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
            }
        }

        internal static void Reconcile(Configuration config, bool queueRestartNotice)
        {
            if (!initialized || config == null || string.IsNullOrEmpty(bootPath)) return;
            RefreshRuntimeGc();
            LastError = null;

            if (!File.Exists(bootPath))
            {
                BootStateKind = BootStateKind.None;
                BootConfiguredValue = null;
                BootStateLabel = "missing";
                PendingRestart = false;
                LastError = "boot.config missing";
                return;
            }

            try
            {
                byte[] original = File.ReadAllBytes(bootPath);
                OwnershipRecord ownership = BootConfig.LoadOwnership(bootPath);
                bool foreignBackup = File.Exists(bootPath + BootConfig.ForeignBackupSuffix);
                BootInspectResult state = BootConfig.Inspect(original, ownership, foreignBackup);
                UpdateBootStatus(state);

                bool wantEnabled = CrashGuard.ShouldEnable(
                    config.IncrementalGc,
                    config.IncrementalGcForce,
                    config.IncrementalGcAutoDisabled,
                    SystemInfo.systemMemorySize);

                if (wantEnabled)
                {
                    int slice = BootConfig.ClampSliceMs(config.IncrementalGcSliceMs);
                    config.IncrementalGcSliceMs = slice;
                    if (state.Kind == BootStateKind.None)
                    {
                        OwnershipRecord newRecord;
                        byte[] updated = BootConfig.Add(original, slice, out newRecord);
                        BootConfig.WriteOwned(bootPath, original, updated, newRecord);
                        BootStateKind = BootStateKind.Ours;
                        BootConfiguredValue = slice;
                        BootStateLabel = "ours:" + slice.ToString(CultureInfo.InvariantCulture);

                        if (!RuntimeIsIncremental)
                        {
                            PendingRestart = true;
                            if (queueRestartNotice)
                                guard.PendingNotice = "enabled_restart";
                        }
                        else
                        {
                            PendingRestart = false;
                        }
                    }
                    else if (state.Kind == BootStateKind.Ours)
                    {
                        if (state.ConfiguredValue != slice)
                        {
                            OwnershipRecord newRecord;
                            byte[] updated = BootConfig.UpdateValue(original, ownership, slice, out newRecord);
                            BootConfig.WriteOwned(bootPath, original, updated, newRecord);
                            BootConfiguredValue = slice;
                            BootStateLabel = "ours:" + slice.ToString(CultureInfo.InvariantCulture);
                        }
                        PendingRestart = !RuntimeIsIncremental;
                    }
                    else
                    {
                        // External or Multiple: strictly read-only.
                        PendingRestart = false;
                    }
                    ApplyLiveSlice(slice);
                }
                else
                {
                    if (state.Kind == BootStateKind.Ours)
                    {
                        byte[] updated = BootConfig.Remove(original, ownership);
                        BootConfig.WriteAtomic(bootPath, original, updated);
                        BootConfig.DeleteOwnership(bootPath);
                        BootStateKind = BootStateKind.None;
                        BootConfiguredValue = null;
                        BootStateLabel = "none";
                        PendingRestart = RuntimeIsIncremental;
                    }
                    else
                    {
                        PendingRestart = false;
                    }
                }
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                BootStateLabel = "error";
                entry?.Logger?.Log("GcTuning boot.config reconcile error: " + ex.Message);
                if (queueRestartNotice && guard != null &&
                    CrashGuard.ShouldEnable(config.IncrementalGc, config.IncrementalGcForce, config.IncrementalGcAutoDisabled, SystemInfo.systemMemorySize))
                {
                    guard.PendingNotice = "write_failed";
                }
            }
        }

        private static void TryRemoveOwnedBootEntry()
        {
            if (string.IsNullOrEmpty(bootPath) || !File.Exists(bootPath)) return;
            try
            {
                byte[] original = File.ReadAllBytes(bootPath);
                OwnershipRecord ownership = BootConfig.LoadOwnership(bootPath);
                bool foreignBackup = File.Exists(bootPath + BootConfig.ForeignBackupSuffix);
                BootInspectResult state = BootConfig.Inspect(original, ownership, foreignBackup);
                if (state.Kind == BootStateKind.Ours)
                {
                    byte[] updated = BootConfig.Remove(original, ownership);
                    BootConfig.WriteAtomic(bootPath, original, updated);
                    BootConfig.DeleteOwnership(bootPath);
                }
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                entry?.Logger?.Log("GcTuning rollback boot.config failed: " + ex.Message);
            }
        }

        private static void RefreshBootState()
        {
            if (string.IsNullOrEmpty(bootPath) || !File.Exists(bootPath))
            {
                BootStateKind = BootStateKind.None;
                BootConfiguredValue = null;
                BootStateLabel = "missing";
                return;
            }
            try
            {
                byte[] original = File.ReadAllBytes(bootPath);
                OwnershipRecord ownership = BootConfig.LoadOwnership(bootPath);
                bool foreignBackup = File.Exists(bootPath + BootConfig.ForeignBackupSuffix);
                UpdateBootStatus(BootConfig.Inspect(original, ownership, foreignBackup));
            }
            catch (Exception ex)
            {
                BootStateKind = BootStateKind.None;
                BootConfiguredValue = null;
                LastError = ex.Message;
                BootStateLabel = "error";
            }
        }

        private static void UpdateBootStatus(BootInspectResult state)
        {
            BootStateKind = state.Kind;
            BootConfiguredValue = state.ConfiguredValue;
            switch (state.Kind)
            {
                case BootStateKind.None:
                    BootStateLabel = "none";
                    break;
                case BootStateKind.Ours:
                    BootStateLabel = "ours:" + (state.ConfiguredValue.HasValue
                        ? state.ConfiguredValue.Value.ToString(CultureInfo.InvariantCulture)
                        : "?");
                    break;
                case BootStateKind.External:
                    BootStateLabel = state.ConfiguredValue.HasValue
                        ? "external:" + state.ConfiguredValue.Value.ToString(CultureInfo.InvariantCulture)
                        : "external";
                    break;
                case BootStateKind.Multiple:
                    BootStateLabel = "multiple";
                    break;
            }
        }

        internal static void OnToggleMod(bool enabled, Configuration config)
        {
            activeConfig = config;
            if (!initialized || config == null) return;
            if (!enabled)
            {
                TryRemoveOwnedBootEntry();
                RefreshBootState();
                PendingRestart = RuntimeIsIncremental && BootStateKind == BootStateKind.None;
            }
            else
            {
                Reconcile(config, queueRestartNotice: false);
            }
        }

        internal static void OnUserToggleChanged(Configuration config)
        {
            activeConfig = config;
            if (!initialized || config == null) return;
            if (config.IncrementalGc && config.IncrementalGcAutoDisabled)
            {
                config.IncrementalGcAutoDisabled = false;
                if (guard != null)
                {
                    guard.UncleanStreak = 0;
                    guard.AutoDisabledUtc = null;
                    try { CrashGuard.Save(guardPath, guard); } catch { }
                }
            }
            Reconcile(config, queueRestartNotice: false);
        }

        internal static void OnSettingsSaved(Configuration config)
        {
            activeConfig = config;
            if (!initialized || config == null) return;
            Reconcile(config, queueRestartNotice: false);
        }

        private static void MainMenuStartPostfix()
        {
            try
            {
                if (guard == null) return;
                CrashGuard.OnMenuReached(guard);
                string notice = guard.PendingNotice;
                guard.PendingNotice = null;
                try { CrashGuard.Save(guardPath, guard); } catch { }

                if (string.IsNullOrEmpty(notice)) return;
                string message = CrashGuard.NoticeText(notice, CurrentIsChinese());
                if (!string.IsNullOrEmpty(message))
                    EventBus.RaiseEvent<IMessageModalUIHandler>(h => h.HandleOpen(message));
            }
            catch (Exception ex)
            {
                entry?.Logger?.Log("GcTuning MainMenu notice failed: " + ex.Message);
            }
        }

        private static void OnQuitting()
        {
            try
            {
                if (guard == null) return;
                CrashGuard.OnCleanQuit(guard);
                CrashGuard.Save(guardPath, guard);
            }
            catch { }
        }

        internal static bool CurrentIsChinese()
        {
            return L10n.CurrentIsChinese(activeConfig);
        }

        internal static void DrawGui(Configuration config)
        {
            DrawGui(config, L10n.CurrentIsChinese(config), null, null);
        }

        internal static void DrawGui(Configuration config, bool zh, GUIStyle hintStyle, GUIStyle statusStyle)
        {
            if (config == null) return;
            activeConfig = config;
            GUIStyle resolvedHint = hintStyle ?? GUI.skin.label;
            GUIStyle resolvedStatus = statusStyle ?? GUI.skin.label;

            bool toggle = GUILayout.Toggle(
                config.IncrementalGc,
                zh
                    ? "[实验] 增量垃圾回收（自动写入 boot.config，重启生效；需 >= 12 GB 内存）"
                    : "[Experimental] Incremental GC (auto-manages boot.config, restart to apply; requires >= 12 GB RAM)");
            if (toggle != config.IncrementalGc)
            {
                config.IncrementalGc = toggle;
                OnUserToggleChanged(config);
            }

            GUILayout.Label(
                zh
                    ? "将单次 GC 停顿拆分为每帧短时间片，减轻大场景跑图偶发卡顿；连续两次异常退出会自动回滚。"
                    : "Splits GC pauses into small per-frame slices to reduce hitching; auto-rolls back after 2 consecutive abnormal exits.",
                resolvedHint);

            bool showDetails = config.IncrementalGc ||
                RuntimeIsIncremental ||
                BootStateKind != BootStateKind.None ||
                config.IncrementalGcForce ||
                !string.IsNullOrEmpty(LastError);
            if (!showDetails) return;

            GUILayout.BeginHorizontal();
            GUILayout.Space(20f);
            GUILayout.BeginVertical();

            if (SystemInfo.systemMemorySize < CrashGuard.MinMemoryMb || config.IncrementalGcForce)
            {
                bool force = GUILayout.Toggle(
                    config.IncrementalGcForce,
                    zh
                        ? "强制开启增量垃圾回收（忽略 12 GB 内存门槛）"
                        : "Force Incremental GC (bypass 12 GB RAM check)");
                if (force != config.IncrementalGcForce)
                {
                    config.IncrementalGcForce = force;
                    Reconcile(config, queueRestartNotice: false);
                }
            }

            GUILayout.BeginHorizontal();
            GUILayout.Label(
                (zh ? "每帧 GC 时间片：" : "GC time slice per frame: ") + config.IncrementalGcSliceMs + " ms",
                GUILayout.Width(190f));
            float raw = GUILayout.HorizontalSlider(
                config.IncrementalGcSliceMs,
                BootConfig.MinSliceMs,
                BootConfig.MaxSliceMs,
                GUILayout.Width(200f));
            int slider = BootConfig.ClampSliceMs(Mathf.RoundToInt(raw));
            if (slider != config.IncrementalGcSliceMs)
            {
                config.IncrementalGcSliceMs = slider;
                ApplyLiveSlice(slider);
            }
            GUILayout.EndHorizontal();

            double runtimeSliceMs = RuntimeSliceNs / 1_000_000.0;
            string bootDesc = DescribeBootState(zh);
            string restartTag = PendingRestart ? (zh ? " | 待重启生效" : " | Restart required") : string.Empty;
            string statusLine = zh
                ? $"状态：运行中={(RuntimeIsIncremental ? "是" : "否")} ({runtimeSliceMs:0.#} ms) | boot.config={bootDesc}{restartTag} | 异常退出={UncleanStreak}/2"
                : $"Status: runtime={(RuntimeIsIncremental ? "ON" : "OFF")} ({runtimeSliceMs:0.#} ms) | boot.config={bootDesc}{restartTag} | crashStreak={UncleanStreak}/2";
            GUILayout.Label(statusLine, resolvedStatus);
            if (!string.IsNullOrEmpty(LastError))
                GUILayout.Label((zh ? "GC 托管提示：" : "GC tuning note: ") + LastError, resolvedHint);

            GUILayout.EndVertical();
            GUILayout.EndHorizontal();
        }

        private static string DescribeBootState(bool zh)
        {
            string val = BootConfiguredValue.HasValue
                ? BootConfiguredValue.Value.ToString(CultureInfo.InvariantCulture) + " ms"
                : "?";
            switch (BootStateKind)
            {
                case BootStateKind.None:
                    return zh ? "无" : "none";
                case BootStateKind.Ours:
                    return (zh ? "本Mod(" : "ours(") + val + ")";
                case BootStateKind.External:
                    return BootConfiguredValue.HasValue
                        ? (zh ? "外部(" : "external(") + val + ")"
                        : (zh ? "外部配置" : "external");
                case BootStateKind.Multiple:
                    return zh ? "多行重复(只读)" : "multiple(read-only)";
                default:
                    return BootStateLabel;
            }
        }
    }
}
