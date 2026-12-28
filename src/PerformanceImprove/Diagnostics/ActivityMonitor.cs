using System;
using System.Collections.Generic;

namespace PerformanceImprove.Diagnostics
{
    internal sealed class ActivityMonitor
    {
        internal struct Stall
        {
            internal double Time, Duration, PeakMs;
            internal FrameBucket Bucket;
            internal int Gc, UiUpdates;
            internal long Views, Levels;
            internal long Allocated;
            internal string Controller;
            internal double ControllerMs;
            internal string Slowest, Stage;
        }

        internal struct Memory
        {
            internal string Area;
            internal bool Previous;
            internal long Private, Unity, Mono;
            internal long? PrivateDelta, UnityDelta, MonoDelta;
        }

        internal readonly List<Stall> Recent = new List<Stall>(12);
        internal readonly List<Memory> Visits = new List<Memory>(12);
        private double peak;
        private string slowest;
        private long views, levels;
        private double settledAt = double.NaN;
        private bool observedArea;
        private readonly WeakReference currentArea = new WeakReference(null);
        internal int UiUpdates;

        internal ActivityMonitor(long restored = 0, long materialized = 0)
        {
            views = restored;
            levels = materialized;
        }

        internal void RecordCall(string name, double ms)
        {
            if (ms <= peak) return;
            peak = ms;
            slowest = name;
        }

        internal bool Frame(double time, double ms, FrameBucket bucket, int gc, long restored, long materialized, string stage = null,
            long allocated = -1, ControllerTimings controllers = null)
        {
            bool stalled = ms >= 100 && !double.IsInfinity(ms);
            if (stalled)
            {
                if (Recent.Count == Recent.Capacity) Recent.RemoveAt(Recent.Count - 1);
                Recent.Insert(0, new Stall { Time = time, Duration = ms, Bucket = bucket, Gc = gc,
                    Allocated = allocated, Controller = controllers?.Peak?.Name, ControllerMs = controllers?.PeakMs ?? 0,
                    Views = Math.Max(0, restored - views), Levels = Math.Max(0, materialized - levels),
                    Slowest = slowest, PeakMs = peak, Stage = stage, UiUpdates = UiUpdates });
            }
            views = restored;
            levels = materialized;
            slowest = null;
            UiUpdates = 0;
            peak = 0;
            return stalled;
        }

        internal bool ReadyForVisit(double now, FrameBucket bucket, object area)
        {
            if (bucket != FrameBucket.Ingame || area == null)
            {
                settledAt = double.NaN;
                return false;
            }
            if (!ReferenceEquals(currentArea.Target, area))
            {
                currentArea.Target = area;
                settledAt = double.NaN;
                observedArea = false;
            }
            if (observedArea) return false;
            if (double.IsNaN(settledAt)) settledAt = now + 5;
            if (now < settledAt) return false;
            observedArea = true;
            return true;
        }

        internal bool Visit(string area, long privateMb, long unityMb, long monoMb)
        {
            if (string.IsNullOrEmpty(area) || area == "none" || area == "unavailable" ||
                (privateMb <= 0 && monoMb <= 0 && unityMb <= 0)) return false;
            var sample = new Memory { Area = area, Private = privateMb, Unity = unityMb, Mono = monoMb };
            foreach (var earlier in Visits)
            {
                if (earlier.Area != area) continue;
                sample.Previous = true;
                if (privateMb > 0 && earlier.Private > 0) sample.PrivateDelta ??= privateMb - earlier.Private;
                if (unityMb > 0 && earlier.Unity > 0) sample.UnityDelta ??= unityMb - earlier.Unity;
                if (monoMb > 0 && earlier.Mono > 0) sample.MonoDelta ??= monoMb - earlier.Mono;
                if (sample.PrivateDelta.HasValue && sample.UnityDelta.HasValue && sample.MonoDelta.HasValue) break;
            }
            if (Visits.Count == Visits.Capacity) Visits.RemoveAt(Visits.Count - 1);
            Visits.Insert(0, sample);
            return true;
        }
    }
}
