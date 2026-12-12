using System;
using System.IO;
using System.Text;
using Kingmaker.Localization.Shared;
using Newtonsoft.Json;

namespace PerformanceImprove.GcTuning
{
    internal enum GuardOutcome
    {
        Normal,
        UncleanRecorded,
        Rollback
    }

    internal sealed class GuardState
    {
        public bool Running;
        public bool ReachedMenu;
        public bool Incremental;
        public int UncleanStreak;
        public string AutoDisabledUtc;
        public string PendingNotice;
    }

    /// <summary>
    /// Tracks consecutive unclean exits during incremental-GC sessions after reaching the main menu,
    /// rolling back <c>boot.config</c> after two crashes in a row and formatting localized in-game notices.
    /// </summary>
    internal static class CrashGuard
    {
        internal const int MinMemoryMb = 12000;

        internal static bool ShouldEnable(bool configured, bool force, bool autoDisabled, int systemMemoryMb) =>
            configured && !autoDisabled && (force || systemMemoryMb >= MinMemoryMb);

        internal static GuardOutcome OnLoad(GuardState state, bool currentProcessIsIncremental, BootStateKind ownership = BootStateKind.Ours)
        {
            if (state == null) throw new ArgumentNullException(nameof(state));
            bool managed = ownership == BootStateKind.Ours;
            bool previousUnclean = managed && state.Running && state.ReachedMenu && state.Incremental;
            // A rollback consumes the pair. A launcher exit before the menu may only carry a single strike.
            if (!managed || !state.Running || (state.ReachedMenu && !state.Incremental) || state.UncleanStreak != 1)
                state.UncleanStreak = 0;
            if (previousUnclean)
                state.UncleanStreak++;

            state.Running = true;
            state.ReachedMenu = false;
            state.Incremental = managed && currentProcessIsIncremental;

            if (state.UncleanStreak >= 2)
            {
                state.AutoDisabledUtc = DateTime.UtcNow.ToString("O");
                state.PendingNotice = "auto_disabled";
                return GuardOutcome.Rollback;
            }

            return previousUnclean ? GuardOutcome.UncleanRecorded : GuardOutcome.Normal;
        }

        internal static void OnMenuReached(GuardState state)
        {
            if (state != null) state.ReachedMenu = true;
        }

        internal static void OnCleanQuit(GuardState state)
        {
            if (state == null) return;
            state.Running = false;
            state.UncleanStreak = 0;
        }

        internal static bool IsChinese(Locale locale, string uiCultureName)
        {
            if (locale == Locale.zhCN) return true;
            if (locale == Locale.Sound)
                return !string.IsNullOrEmpty(uiCultureName) &&
                    uiCultureName.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
            return false;
        }

        internal static string NoticeText(string noticeKey, bool chinese)
        {
            switch (noticeKey)
            {
                case "enabled_restart":
                    return chinese
                        ? "已开启增量垃圾回收以减少跑图卡顿，重启游戏后生效。"
                        : "Incremental GC has been enabled to reduce stutter. Restart the game for it to take effect.";
                case "auto_disabled":
                    return chinese
                        ? "检测到连续两次异常退出，已自动关闭增量垃圾回收。"
                        : "Two abnormal exits were detected in a row. Incremental GC was turned off automatically.";
                case "write_failed":
                    return chinese
                        ? "无法写入 boot.config，增量垃圾回收未启用。请检查游戏目录写入权限。"
                        : "Could not write boot.config, so Incremental GC was not enabled. Check write permissions for the game folder.";
                default:
                    return null;
            }
        }

        internal static GuardState Load(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                return new GuardState();
            try
            {
                string json = File.ReadAllText(path, Encoding.UTF8);
                return JsonConvert.DeserializeObject<GuardState>(json) ?? new GuardState();
            }
            catch
            {
                return new GuardState();
            }
        }

        internal static void Save(string path, GuardState state)
        {
            if (string.IsNullOrEmpty(path) || state == null) return;
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                string json = JsonConvert.SerializeObject(state, Formatting.Indented);
                File.WriteAllText(tempPath, json, new UTF8Encoding(false));
                if (File.Exists(path))
                    File.Replace(tempPath, path, null);
                else
                    File.Move(tempPath, path);
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    try { File.Delete(tempPath); } catch { }
                }
            }
        }
    }
}
