using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PerformanceImprove.Diagnostics
{
    internal static class ProcessMemory
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessMemoryCountersEx
        {
            internal uint Size, PageFaultCount;
            internal UIntPtr PeakWorkingSetSize, WorkingSetSize;
            internal UIntPtr QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage;
            internal UIntPtr QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage;
            internal UIntPtr PagefileUsage, PeakPagefileUsage, PrivateUsage;
        }

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("psapi.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetProcessMemoryInfo(IntPtr process, ref ProcessMemoryCountersEx counters, uint size);

        internal static void Read(Process process, out long privateBytes, out long workingSet)
        {
            privateBytes = workingSet = 0;
            try { process?.Refresh(); } catch { }
            try { privateBytes = Math.Max(0, process?.PrivateMemorySize64 ?? 0); } catch { }
            try { workingSet = Math.Max(0, process?.WorkingSet64 ?? 0); } catch { }
            if (privateBytes == 0 || workingSet == 0)
                FillMissing(Environment.OSVersion.Platform, ref privateBytes, ref workingSet);
        }

        internal static void FillMissing(PlatformID platform, ref long privateBytes, ref long workingSet)
        {
            if (platform != PlatformID.Win32NT) return;
            try
            {
                // Unity Mono can return zero for both properties. The current process pseudo-handle is borrowed.
                uint size = (uint)Marshal.SizeOf(typeof(ProcessMemoryCountersEx));
                var counters = new ProcessMemoryCountersEx { Size = size };
                if (!GetProcessMemoryInfo(GetCurrentProcess(), ref counters, size)) return;
                if (privateBytes <= 0) privateBytes = checked((long)counters.PrivateUsage.ToUInt64());
                if (workingSet <= 0) workingSet = checked((long)counters.WorkingSetSize.ToUInt64());
            }
            catch { /* Preserve valid managed readings even when the native API is unavailable. */ }
        }
    }
}
