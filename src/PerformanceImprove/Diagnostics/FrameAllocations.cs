using System;
using Unity.Profiling;

namespace PerformanceImprove.Diagnostics
{
    // A retail player may have no allocation counter, or expose one that always reads zero.
    internal sealed class FrameAllocations : IDisposable
    {
        private ProfilerRecorder recorder;
        private bool running;
        internal bool HasSamples { get; private set; }

        internal void Start()
        {
            try
            {
                recorder = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame");
                running = recorder.Valid && recorder.UnitType == ProfilerMarkerDataUnit.Bytes;
                if (!running) Dispose();
            }
            catch { Dispose(); }
        }

        internal long Read()
        {
            if (!running) return -1;
            try
            {
                if (recorder.Count == 0) return -1;
                long value = recorder.LastValue;
                if (value > 0) HasSamples = true;
                return HasSamples ? value : -1;
            }
            catch { Dispose(); return -1; }
        }

        public void Dispose()
        {
            running = HasSamples = false;
            try { recorder.Dispose(); } catch { }
            recorder = default;
        }
    }
}
