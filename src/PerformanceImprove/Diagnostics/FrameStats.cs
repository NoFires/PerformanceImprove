using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace PerformanceImprove.Diagnostics
{
    internal enum FrameBucket
    {
        Ingame = 0,
        Loading = 1,
        Menu = 2
    }

    internal readonly struct FrameSummary
    {
        internal readonly string BucketName;
        internal readonly int Frames;
        internal readonly double Seconds;
        internal readonly double AvgMs;
        internal readonly double P50Ms;
        internal readonly double P95Ms;
        internal readonly double P99Ms;
        internal readonly string Histogram;
        internal readonly double WorstMs;
        internal readonly int Over50;
        internal readonly int Over100;
        internal readonly int Over250;
        internal readonly double MsInOver50;
        internal readonly int LongWithGc;
        internal readonly int Gc0Delta;
        internal readonly int AllocSamples;
        internal readonly long AllocBytes, PeakAllocBytes;

        internal FrameSummary(string bucketName, FrameBucketStats stats, string histogram = null)
        {
            BucketName = bucketName;
            Frames = stats.Frames;
            Seconds = stats.TotalMs / 1000.0;
            AvgMs = Frames > 0 ? stats.TotalMs / Frames : 0.0;
            P50Ms = stats.PercentileMs(0.5);
            P95Ms = stats.PercentileMs(0.95);
            P99Ms = stats.PercentileMs(0.99);
            Histogram = histogram;
            WorstMs = stats.WorstMs;
            Over50 = stats.Over50;
            Over100 = stats.Over100;
            Over250 = stats.Over250;
            MsInOver50 = stats.MsInOver50;
            LongWithGc = stats.LongWithGc;
            Gc0Delta = stats.Gc0Delta;
            AllocSamples = stats.AllocSamples;
            AllocBytes = stats.AllocBytes;
            PeakAllocBytes = stats.PeakAllocBytes;
        }
    }

    /// <summary>
    /// Fixed-memory per-bucket frame-time accumulator using 1 ms histogram bins up to 1000 ms
    /// so P99 and tail counts are exact enough for A/B without retaining per-frame samples.
    /// </summary>
    internal sealed class FrameBucketStats
    {
        internal const int MaxBinMs = 1000;
        private readonly int[] bins = new int[MaxBinMs + 1];

        internal int Frames { get; private set; }
        internal double TotalMs { get; private set; }
        internal double WorstMs { get; private set; }
        internal int Over50 { get; private set; }
        internal int Over100 { get; private set; }
        internal int Over250 { get; private set; }
        internal double MsInOver50 { get; private set; }
        internal int LongWithGc { get; private set; }
        internal int Gc0Delta { get; private set; }
        internal int AllocSamples { get; private set; }
        internal long AllocBytes { get; private set; }
        internal long PeakAllocBytes { get; private set; }

        internal void Add(double frameMs, int gcDelta, long allocated = -1)
        {
            if (double.IsNaN(frameMs) || double.IsInfinity(frameMs) || frameMs <= 0.0) return;

            Frames++;
            TotalMs += frameMs;
            if (frameMs > WorstMs) WorstMs = frameMs;

            if (frameMs >= 50.0)
            {
                Over50++;
                MsInOver50 += frameMs;
                if (gcDelta > 0) LongWithGc++;
            }
            if (frameMs >= 100.0) Over100++;
            if (frameMs >= 250.0) Over250++;
            if (gcDelta > 0) Gc0Delta += gcDelta;
            if (allocated >= 0)
            {
                AllocSamples++;
                AllocBytes += allocated;
                if (allocated > PeakAllocBytes) PeakAllocBytes = allocated;
            }

            int bin = frameMs >= MaxBinMs ? MaxBinMs : (int)Math.Floor(frameMs);
            if (bin < 0) bin = 0;
            else if (bin > MaxBinMs) bin = MaxBinMs;
            bins[bin]++;
        }

        internal double PercentileMs(double fraction)
        {
            if (Frames == 0) return 0.0;
            if (fraction <= 0.0) fraction = 0.0;
            else if (fraction >= 1.0) return WorstMs;

            int targetRank = Math.Max(1, Math.Min(Frames, (int)Math.Ceiling(Frames * fraction)));
            int cumulative = 0;
            for (int i = 0; i < bins.Length; i++)
            {
                cumulative += bins[i];
                if (cumulative >= targetRank)
                    return i < MaxBinMs ? Math.Min(WorstMs, i + 0.5) : WorstMs;
            }
            return WorstMs;
        }

        internal FrameSummary SnapshotAndReset(string bucketName)
        {
            // Only serialize occupied bins on a log flush, never on the per-frame or UI path.
            var histogram = new StringBuilder();
            for (int i = 0; i < bins.Length; i++)
            {
                if (bins[i] == 0) continue;
                if (histogram.Length > 0) histogram.Append(',');
                histogram.Append(i.ToString(CultureInfo.InvariantCulture)).Append(':')
                    .Append(bins[i].ToString(CultureInfo.InvariantCulture));
            }
            var summary = new FrameSummary(bucketName, this, histogram.ToString());

            Frames = 0;
            TotalMs = 0.0;
            WorstMs = 0.0;
            Over50 = 0;
            Over100 = 0;
            Over250 = 0;
            MsInOver50 = 0.0;
            LongWithGc = 0;
            Gc0Delta = 0;
            AllocSamples = 0;
            AllocBytes = PeakAllocBytes = 0;
            Array.Clear(bins, 0, bins.Length);
            return summary;
        }
    }

    internal sealed class FrameAggregator
    {
        internal const double DefaultWindowSeconds = 60.0;
        private static readonly string[] BucketNames = { "ingame", "loading", "menu" };
        private static readonly List<FrameSummary> EmptyList = new List<FrameSummary>(0);

        private readonly double windowSeconds;
        private readonly FrameBucketStats[] buckets =
        {
            new FrameBucketStats(),
            new FrameBucketStats(),
            new FrameBucketStats()
        };
        private readonly FrameBucketStats[] totals = { new FrameBucketStats(), new FrameBucketStats(), new FrameBucketStats() };
        private readonly FrameSummary[] previous = new FrameSummary[BucketNames.Length];
        internal int Segment { get; private set; } = 1;
        private bool windowStarted;
        private double windowStart;

        internal FrameAggregator(double windowSeconds = DefaultWindowSeconds)
        {
            this.windowSeconds = Math.Max(1.0, windowSeconds);
        }

        internal FrameSummary Snapshot(FrameBucket bucket) =>
            new FrameSummary(BucketNames[(int)bucket], totals[(int)bucket]);

        internal FrameSummary Previous(FrameBucket bucket) => previous[(int)bucket];

        // Called after flushing any partial log window so no row spans two measurements.
        internal void NextSegment()
        {
            for (int i = 0; i < totals.Length; i++)
            {
                previous[i] = Snapshot((FrameBucket)i);
                totals[i] = new FrameBucketStats();
            }
            Segment++;
        }

        internal void Add(double nowSeconds, double frameMs, int gcDelta, FrameBucket bucket, long allocated = -1)
        {
            if (double.IsNaN(frameMs) || double.IsInfinity(frameMs) || frameMs <= 0.0) return;
            if (!windowStarted)
            {
                windowStarted = true;
                windowStart = nowSeconds;
            }
            buckets[(int)bucket].Add(frameMs, gcDelta, allocated);
            totals[(int)bucket].Add(frameMs, gcDelta, allocated);
        }

        internal List<FrameSummary> FlushIfDue(double nowSeconds, bool force)
        {
            if (!force && (!windowStarted || nowSeconds - windowStart < windowSeconds))
                return EmptyList;

            List<FrameSummary> results = null;
            for (int i = 0; i < buckets.Length; i++)
            {
                if (buckets[i].Frames <= 0) continue;
                if (results == null) results = new List<FrameSummary>(buckets.Length);
                results.Add(buckets[i].SnapshotAndReset(BucketNames[i]));
            }
            windowStarted = false;
            windowStart = nowSeconds;
            return results ?? EmptyList;
        }
    }
}
