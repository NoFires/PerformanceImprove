using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using PerformanceImprove.Diagnostics;

internal static class Program
{
    private static int checks;

    private static void Check(bool value, string name)
    {
        if (!value) throw new Exception(name);
        checks++;
        Console.WriteLine("PASS " + name);
    }

    private static string[] ReadLines(string path)
    {
        // The sink keeps the file open for writing; readers must share both directions.
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var reader = new StreamReader(stream))
        {
            var lines = new List<string>();
            string line;
            while ((line = reader.ReadLine()) != null) lines.Add(line);
            return lines.ToArray();
        }
    }

    private static int Main()
    {
        string dir = Path.Combine(Path.GetTempPath(), "pi-diag-" + Guid.NewGuid().ToString("N"));
        try
        {
            var samples = new FrameAggregator();
            samples.Add(0, 16, 0, FrameBucket.Ingame, 0);
            samples.Add(1, 16, 0, FrameBucket.Ingame, -1);
            samples.Add(2, 30, 0, FrameBucket.Ingame, 1000);
            samples.Add(3, 16, 0, FrameBucket.Loading, 123);
            var gameSamples = samples.Snapshot(FrameBucket.Ingame);
            Check(gameSamples.AllocSamples == 2 && gameSamples.AllocBytes == 1000 && gameSamples.PeakAllocBytes == 1000,
                "frame allocation totals include real zero, exclude missing and other buckets");
            var sampleRows = samples.FlushIfDue(4, true);
            Check(sampleRows[0].AllocBytes == 1000 && sampleRows[1].AllocBytes == 123, "allocation buckets flush independently");
            samples.Add(5, 16, 0, FrameBucket.Ingame);
            Check(samples.FlushIfDue(6, true)[0].AllocSamples == 0, "missing allocations never reuse a preceding window");
            samples.NextSegment();
            Check(samples.Previous(FrameBucket.Ingame).AllocSamples == 2 && samples.Snapshot(FrameBucket.Ingame).AllocSamples == 0,
                "allocations reset with frame segments");
            long sampledAt = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 100000; i++) samples.Add(i, 16, 0, FrameBucket.Ingame, 8192);
            Check(GC.GetAllocatedBytesForCurrentThread() == sampledAt, "100k frame allocation samples allocate zero bytes");
            var watch = new ActivityMonitor();
            var firstArea = new object();
            var nextArea = new object();
            Check(!watch.ReadyForVisit(0, FrameBucket.Ingame, firstArea) &&
                watch.ReadyForVisit(5, FrameBucket.Ingame, firstArea) &&
                !watch.ReadyForVisit(6, FrameBucket.Loading, null) &&
                !watch.ReadyForVisit(12, FrameBucket.Ingame, firstArea) &&
                !watch.ReadyForVisit(13, FrameBucket.Ingame, nextArea) &&
                watch.ReadyForVisit(18, FrameBucket.Ingame, nextArea),
                "each loaded area must settle, while a save screen does not create another visit");
            watch.RecordCall("UnitProgressionVM.RefreshData", 17);
            watch.RecordCall("UnitHelper.Copy", 9);
            Check(watch.Frame(1, 125, FrameBucket.Ingame, 1, 2, 3) && watch.Recent[0].Slowest == "UnitProgressionVM.RefreshData" &&
                watch.Recent[0].Views == 2 && watch.Recent[0].Levels == 3, "stall captures frame activity and peak method");
            Check(!watch.Frame(2, 99, FrameBucket.Ingame, 0, 5, 6) && watch.Frame(3, 100, FrameBucket.Menu, 0, 6, 8) &&
                watch.Recent[0].Slowest == null && watch.Recent[0].Views == 1 && watch.Recent[0].Levels == 2,
                "short frames reset peak method and NPC baselines");
            long alloc = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 100000; i++) watch.Frame(i, i % 5 == 0 ? 150 : 16, FrameBucket.Ingame, 0, i, i);
            Check(GC.GetAllocatedBytesForCurrentThread() == alloc && watch.Recent.Count == 12, "bounded 100k frame tracking does not allocate");
            watch.Visit("A", 128, 64, 32);
            watch.Visit("B", 512, 256, 128);
            watch.Visit("A", 160, 80, 42);
            Check(watch.Visits[0].Previous && watch.Visits[0].PrivateDelta == 32 && watch.Visits[0].UnityDelta == 16 &&
                watch.Visits[0].MonoDelta == 10, "memory compares the same area across intervening transitions");
            Check(watch.Visit("A", 0, 85, 40) && watch.Visits[0].UnityDelta == 5 && watch.Visits[0].MonoDelta == -2,
                "missing Mono process counters retain Unity and heap measurements");
            Check(watch.Visit("A", 164, 0, 45) && watch.Visits[0].PrivateDelta == 4 && watch.Visits[0].MonoDelta == 5,
                "recovered process memory compares with the last valid value for that area");
            Check(watch.Visit("A", 170, 90, 0) && watch.Visits[0].UnityDelta == 5 &&
                !watch.Visit("A", 0, 0, 0), "partial visits skip gaps independently and discard wholly missing readings");
            var memoryValue = typeof(PerformanceImprove.SettingsUi).GetMethod("MemoryValue", BindingFlags.Static | BindingFlags.NonPublic);
            string Display(long mb, object delta, bool previous) =>
                (string)memoryValue.Invoke(null, new object[] { mb, delta, previous });
            Check(Display(0, watch.Visits[0].MonoDelta, true) == "\u2014" &&
                Display(90, watch.Visits[0].UnityDelta, true) == "90 (+5)", "memory rows distinguish missing values and real changes");
            watch.Visit("C", 0, 42, 23);
            watch.Visit("C", 301, 42, 23);
            Check(Display(301, watch.Visits[0].PrivateDelta, true) == "301" &&
                Display(42, watch.Visits[0].UnityDelta, true) == "42 (0)", "first process reading never implies growth from zero");
            long privateBytes = 0, resident = 0;
            ProcessMemory.FillMissing(PlatformID.Unix, ref privateBytes, ref resident);
            Check(privateBytes == 0 && resident == 0, "non-Windows missing counters skip native fallback");
            if (Environment.OSVersion.Platform == PlatformID.Win32NT)
            {
                ProcessMemory.Read(null, out privateBytes, out resident);
                Check(privateBytes > 0 && resident > 0, "current test process exposes Windows private usage and working set");
                privateBytes = 12345;
                resident = 0;
                ProcessMemory.FillMissing(PlatformID.Win32NT, ref privateBytes, ref resident);
                Check(privateBytes == 12345 && resident > 0, "native fallback preserves a valid private counter");
                privateBytes = 0;
                resident = 54321;
                ProcessMemory.FillMissing(PlatformID.Win32NT, ref privateBytes, ref resident);
                Check(privateBytes > 0 && resident == 54321, "native fallback preserves a valid working set");
                var closed = System.Diagnostics.Process.GetCurrentProcess();
                closed.Dispose();
                ProcessMemory.Read(closed, out privateBytes, out resident);
                Check(privateBytes > 0 && resident > 0, "unavailable managed process readings safely fall back");
            }
            for(int i = 0; i < 4000; i++) watch.Visit("A", 1024, 512, 256);
            Check(watch.Visits.Count == 12 && !watch.Visit("none", 0, 0, 0), "memory history is bounded and ignores missing readings");
            string header = LogSink.Format(1.23456, "copy", "ms", 12.3456, "ok", true, "none", null, "text", "a\"b\\c\nd");
            Check(header.StartsWith("{\"t\":1.235,\"k\":\"copy\","), "record starts with elapsed time and kind");
            Check(header.Contains("\"ms\":12.346"), "timings render with invariant three-decimal format");
            Check(header.Contains("\"ok\":true"), "booleans are unquoted Json literals");
            Check(header.Contains("\"none\":null"), "null fields render as null");
            Check(header.Contains("\"text\":\"a\\\"b\\\\c\\nd\""), "strings escape quote, backslash and newline");
            Check(LogSink.Quote("\u4e2d\u6587 \u2713").Contains("\u4e2d\u6587 \u2713"), "non-ascii text is preserved verbatim");

            CultureInfo previous = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = new CultureInfo("sv-SE");
                Check(LogSink.Format(0.5, "x", "v", 1.5).Contains("\"v\":1.5"), "formatting ignores comma-decimal cultures");
            }
            finally { CultureInfo.CurrentCulture = previous; }

            string path = Path.Combine(dir, "nested", "perf.jsonl");
            using (var sink = new LogSink(path, 64 * 1024))
            {
                sink.Write(0, "session", "mod", "PerformanceImprove");
                sink.Write(1, "copy", "ms", 5.0, "ok", true);
                Check(sink.Records == 2, "sink counts written records");
                Check(File.Exists(path), "sink creates missing directories");
                sink.Flush();
                string[] lines = ReadLines(path);
                Check(lines.Length == 2, "one record per line");
                Check(lines[0].StartsWith("{") && lines[1].Contains("\"k\":\"copy\""), "lines are standalone Json objects");
            }

            string capped = Path.Combine(dir, "capped.jsonl");
            bool refusedOverwrite = false;
            try { using (new LogSink(path, 4096)) { } }
            catch (IOException) { refusedOverwrite = true; }
            Check(refusedOverwrite && ReadLines(path).Length == 2, "a name collision does not truncate a prior session");
            using (var sink = new LogSink(capped, 2048))
            {
                for (int i = 0; i < 200; i++) sink.Write(i, "timing", "method", new string('x', 40));
                Check(sink.LimitReached && sink.Records > 0 && sink.Records < 200, "cap stops writes without throwing");
                long before = sink.Records;
                sink.Write(999, "timing", "method", "ignored");
                Check(sink.Records == before, "records after the cap are dropped");
                Check(sink.Bytes == new FileInfo(capped).Length && sink.Bytes <= 2048,
                    "byte accounting includes the actual newline written on Windows");
            }

            using (var sink = new LogSink(Path.Combine(dir, "utf8.jsonl"), 1024))
            {
                for (int i = 0; i < 100; i++) sink.Write(i, "x", "msg", "测试");
                Check(sink.Bytes == new FileInfo(sink.Path).Length && sink.Bytes <= 1024,
                    "UTF-8 records never overrun the physical byte limit");
            }

            var disposed = new LogSink(Path.Combine(dir, "disposed.jsonl"), 4096);
            disposed.Dispose();
            disposed.Dispose();
            disposed.Write(0, "late", "x", 1);
            Check(disposed.Records == 0, "disposed sink ignores writes and tolerates repeated dispose");

            CopyScope.Reset();
            Check(!CopyScope.Active, "copy scope starts inactive");
            CopyStats stats = CopyScope.Begin(2, 120, 3, System.Diagnostics.Stopwatch.GetTimestamp());
            Check(stats != null && CopyScope.Active, "begin opens a copy scope");
            CopyScope.NoteAddKnown(false);
            CopyScope.NoteAddKnown(true);
            CopyScope.NoteAddKnown(true);
            CopyScope.AddKnownTime(6.0);
            CopyScope.NoteAddSpecial();
            CopyScope.AddSpecialTime(2.5);
            CopyScope.NoteBaseLevel();
            CopyScope.NoteSkipped();
            Check(stats.AddKnown == 3 && stats.DuplicateAddKnown == 2, "add-known counters separate duplicate re-adds");
            Check(Math.Abs(stats.RedundantShare - (2.0 / 3.0)) < 1e-9, "redundant share is duplicates over total");
            Check(stats.AddSpecial == 1 && Math.Abs(stats.AddSpecialMs - 2.5) < 1e-9, "add-special counters and timing accumulate");
            Check(stats.AddBaseLevel == 1 && stats.SkippedAddKnown == 1, "base-level and skipped counters accumulate");
            Check(Math.Abs(stats.AddKnownMs - 6.0) < 1e-9, "add-known timing accumulates");

            CopyScope.EnterLearn();
            Check(CopyScope.InLearn, "learn depth opens inside AddBaseLevel");
            CopyScope.NoteAddKnown(false);
            CopyScope.AddLearnTime(4.0);
            CopyScope.ExitLearn();
            Check(!CopyScope.InLearn, "learn depth closes after AddBaseLevel");
            Check(stats.LearnAddKnown == 1, "spells added during learning are tagged");
            Check(Math.Abs(stats.LearnMs - 4.0) < 1e-9, "learn wall time is recorded separately");

            Check(CopyScope.Begin(1, 1, 1, System.Diagnostics.Stopwatch.GetTimestamp()) == null, "nested begin is ignored");
            Check(ReferenceEquals(CopyScope.End(), stats) && !CopyScope.Active, "end returns top-level stats and closes scope");
            int afterEnd = stats.AddKnown;
            CopyScope.NoteAddKnown(true);
            Check(stats.AddKnown == afterEnd, "counters outside a scope are dropped");

            var timed = new CopyStats { StartedAt = System.Diagnostics.Stopwatch.GetTimestamp() - (System.Diagnostics.Stopwatch.Frequency / 10) };
            Check(timed.ElapsedMs(System.Diagnostics.Stopwatch.GetTimestamp()) >= 95, "elapsed milliseconds derive from stopwatch ticks");

            var many = new LogSink(Path.Combine(dir, "many.jsonl"), 1024 * 1024);
            for (int i = 0; i < 500; i++) many.Write(i, "timing", "method", "m" + i, "calls", i);
            Check(many.Records == 500 && !many.LimitReached, "normal volume stays under the cap");
            many.Dispose();
            Check(ReadLines(Path.Combine(dir, "many.jsonl")).Length == 500, "every record reaches disk");

            string nonFinite = LogSink.Format(double.NaN, "memory", "a", double.PositiveInfinity, "b", double.NegativeInfinity, "c", float.NaN);
            Check(nonFinite.StartsWith("{\"t\":0,\"k\":\"memory\",") && nonFinite.Contains("\"a\":null") &&
                nonFinite.Contains("\"b\":null") && nonFinite.Contains("\"c\":null"), "NaN and Infinity render as valid JSON numbers/null");

            string reopenPath = Path.Combine(dir, "reopen.jsonl");
            var writerField = typeof(LogSink).GetField("writer", BindingFlags.Instance | BindingFlags.NonPublic);
            Check(writerField != null, "LogSink private writer field available for reopen check");
            using (var sink = new LogSink(reopenPath, 64 * 1024))
            {
                sink.Write(0, "session", "step", 1);
                sink.Write(1, "memory", "step", 2);
                ((StreamWriter)writerField.GetValue(sink)).Dispose();
                sink.Write(2, "loading", "step", 3);
                Check(sink.Records == 3 && !sink.LimitReached, "reopened sink recovers and counts third record");
            }
            string[] reopenedLines = ReadLines(reopenPath);
            Check(reopenedLines.Length == 3 && reopenedLines[0].Contains("\"step\":1") && reopenedLines[2].Contains("\"step\":3"),
                "reopen on write failure appends without truncating prior lines");

            Console.WriteLine("ALL " + checks + " CHECKS PASSED");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("FAILED after " + checks + " checks: " + ex);
            return 1;
        }
        finally
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }
    }
}
