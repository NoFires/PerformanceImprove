using System;
using System.IO;
using System.Linq;
using System.Text;
using PerformanceImprove.GcTuning;

internal static class GuardChecks
{
    internal static void Run(Action<bool, string> check)
    {
        var state = new GuardState { Running = true, ReachedMenu = true, Incremental = true, UncleanStreak = 1 };
        check(CrashGuard.OnLoad(state, true) == GuardOutcome.Rollback, "two incremental crashes request one rollback");
        state.Incremental = false;
        state.PendingNotice = null;
        check(CrashGuard.OnLoad(state, false) == GuardOutcome.Normal && state.UncleanStreak == 0 && state.PendingNotice == null,
            "an interrupted recovery cannot trigger a second rollback");
        var gap = new GuardState { Running = true, ReachedMenu = true, Incremental = false, UncleanStreak = 1 };
        check(CrashGuard.OnLoad(gap, true) == GuardOutcome.Normal && gap.UncleanStreak == 0,
            "a non-incremental game session breaks the crash streak");
        CrashGuard.OnMenuReached(gap);
        check(CrashGuard.OnLoad(gap, true) == GuardOutcome.UncleanRecorded && gap.UncleanStreak == 1,
            "a subsequent crash is the first in its own streak");
        foreach (var kind in new[] { BootStateKind.None, BootStateKind.External, BootStateKind.Multiple })
        {
            var foreign = new GuardState { Running = true, ReachedMenu = true, Incremental = true, UncleanStreak = 1 };
            check(CrashGuard.OnLoad(foreign, true, kind) == GuardOutcome.Normal && !foreign.Incremental &&
                foreign.UncleanStreak == 0 && foreign.PendingNotice == null,
                "an unmanaged GC session cannot roll back user settings for " + kind);
        }

        var external = Encoding.UTF8.GetBytes("hdr=0\rgc-max-time-slice=7\r");
        check(BootConfig.Inspect(external, null, false).Kind == BootStateKind.External,
            "a CR-separated external slice is not mistaken for a missing key");
        var original = Encoding.UTF8.GetBytes("hdr=0\r");
        var added = BootConfig.Add(original, 3, out var record);
        check(Encoding.UTF8.GetString(added) == "gc-max-time-slice=3\rhdr=0\r", "CR files keep their separator");
        var edited = BootConfig.EncodeUtf8("gc-max-time-slice=3\r\nhdr=1\r\n", true);
        var updated = BootConfig.UpdateValue(edited, record, 6, out var changed);
        check(changed.HasUtf8Bom && changed.NewLine == "\r\n" &&
            BootConfig.Remove(updated, changed).SequenceEqual(BootConfig.EncodeUtf8("hdr=1\r\n", true)),
            "a user-added BOM and line endings survive slice changes and removal");

        string dir = Path.Combine(Path.GetTempPath(), "PerformanceImprove.GuardChecks." + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string path = Path.Combine(dir, "boot.config");
            File.WriteAllBytes(path, original);
            string meta = BootConfig.OwnershipPath(path);
            File.WriteAllText(meta, "{\"Line\":\"gc-max-time-slice=3\"}");
            check(BootConfig.LoadOwnership(path) == null, "a partial ownership sidecar cannot claim an external key");
            File.Delete(meta);
            Directory.CreateDirectory(meta);
            bool refused = false;
            try { BootConfig.WriteOwned(path, original, added, record); }
            catch (IOException) { refused = true; }
            catch (UnauthorizedAccessException) { refused = true; }
            check(refused && File.ReadAllBytes(path).SequenceEqual(original),
                "an unwritable ownership sidecar leaves boot.config unchanged");
            Directory.Delete(meta);
            BootConfig.WriteOwned(path, original, added, record);
            check(BootConfig.Inspect(File.ReadAllBytes(path), BootConfig.LoadOwnership(path), false).Kind == BootStateKind.Ours,
                "the GC key and its valid sidecar are written together");
            var replacement = BootConfig.UpdateValue(added, record, 5, out var nextRecord);
            refused = false;
            using (File.Open(meta, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                try { BootConfig.WriteOwned(path, added, replacement, nextRecord); }
                catch (IOException) { refused = true; }
                catch (UnauthorizedAccessException) { refused = true; }
            }
            check(refused && File.ReadAllBytes(path).SequenceEqual(added) && BootConfig.LoadOwnership(path)?.SliceMs == 3,
                "a locked sidecar rolls a slice update back to the previously owned value");
            File.WriteAllBytes(path + BootConfig.ForeignBackupSuffix, original);
            refused = false;
            try { BootConfig.WriteAtomic(path, added, original); }
            catch (IOException) { refused = true; }
            check(refused && File.ReadAllBytes(path).SequenceEqual(added),
                "a foreign backup appearing after inspection blocks the write");
            check(!Directory.EnumerateFiles(dir, "*.tmp").Any(), "failed GC writes leave no temporary files");
        }
        finally { Directory.Delete(dir, true); }
    }
}
