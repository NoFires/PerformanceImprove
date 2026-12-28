using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PerformanceImprove
{
    // Only optional main-thread work may yield. Never interrupt a running job.
    internal sealed class BackgroundBudget
    {
        internal static BackgroundBudget Current { get; private set; }
        private double remaining;
        private int slowFrames;
        internal long Deferred { get; private set; }
        internal long Batches { get; private set; }
        internal double TotalMs { get; private set; }
        internal bool Available => remaining > 0;

        internal static void Configure(bool enabled)
        {
            Current = enabled ? new BackgroundBudget() : null;
            WrathDeferredNpcViews.Main.BackgroundAvailable = enabled ? Current.Allow : (Func<bool>)null;
            WrathDeferredNpcViews.Main.BackgroundSpent = enabled ? Current.Spent : (Action<double>)null;
        }

        internal void Begin(double frameMs, bool pressure)
        {
            if (frameMs > 33 || !(frameMs > 0))
            {
                // Retain a grant until work actually arrives. A periodic scan may miss every eighth frame.
                remaining = ++slowFrames >= 8 ? 0.5 : 0;
                return;
            }
            slowFrames = 0;
            remaining = pressure || frameMs > 20 ? 0.5 : 2;
        }

        internal bool Allow()
        {
            if (Available) return true;
            Deferred++;
            return false;
        }

        internal void Spent(double milliseconds)
        {
            if (!(milliseconds >= 0) || double.IsInfinity(milliseconds)) { remaining = 0; return; }
            remaining -= milliseconds;
            slowFrames = 0;
            Batches++;
            TotalMs += milliseconds;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryStatus
        {
            internal uint Length, Load;
            internal ulong Physical, FreePhysical, Commit, FreeCommit, Virtual, FreeVirtual, Extended;
        }

        [DllImport("kernel32.dll")]
        private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

        private static long nextSample;
        private static bool low;
        internal static long? FreePhysicalMb { get; private set; }
        internal static long? FreeCommitMb { get; private set; }
        internal static bool LowMemory(ulong physical, ulong commit) =>
            physical < (1536UL << 20) || commit < (1024UL << 20);

        internal static bool UnderPressure(bool refresh = false)
        {
            long now = Stopwatch.GetTimestamp();
            if (!refresh && now < nextSample) return low;
            nextSample = now + Stopwatch.Frequency;
            try
            {
                var info = new MemoryStatus { Length = (uint)Marshal.SizeOf(typeof(MemoryStatus)) };
                if (Environment.OSVersion.Platform == PlatformID.Win32NT && GlobalMemoryStatusEx(ref info))
                {
                    FreePhysicalMb = (long)(info.FreePhysical >> 20);
                    FreeCommitMb = (long)(info.FreeCommit >> 20);
                    return low = LowMemory(info.FreePhysical, info.FreeCommit);
                }
            }
            catch { } // Keep the existing Unity/Mono guards on unsupported platforms.
            FreePhysicalMb = FreeCommitMb = null;
            return low = false;
        }
    }
}
