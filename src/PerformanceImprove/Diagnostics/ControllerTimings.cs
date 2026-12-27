using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using HarmonyLib;
using Kingmaker.Controllers;
using Kingmaker.GameModes;
using WrathPerformanceLab;

namespace PerformanceImprove.Diagnostics
{
    // Sample the single IController dispatch site, without patching each implementation.
    internal sealed class ControllerTimings
    {
        private static ControllerTimings current;
        [ThreadStatic] private static ControllerTimings installing;
        private volatile bool matched;
        private bool stopped;
        internal bool Dispatcher => matched && current == this;
        private readonly int thread = Environment.CurrentManagedThreadId;
        internal readonly Dictionary<Type, TimingAggregate> Rows = new Dictionary<Type, TimingAggregate>();
        internal Type Peak { get; private set; }
        internal double PeakMs { get; private set; }
        internal double FrameMs { get; private set; }
        internal string TopName { get; private set; }
        internal double TopMs { get; private set; }
        internal double CpuMs { get; private set; } = -1;
        internal double Interval { get; private set; }
        private long cpuStart = -1, cycleStart = -1;
        private double start;

        internal bool Install(Harmony harmony)
        {
            var method = AccessTools.DeclaredMethod(typeof(GameMode), nameof(GameMode.Tick), Type.EmptyTypes);
            if (current != null || installing != null || method == null || method.IsStatic || method.ReturnType != typeof(void) ||
                !WrathLifecycleFix.GameCompatibility.Matches(method.Module.Assembly.Location) ||
                Harmony.GetPatchInfo(method)?.Transpilers.Count > 0) return false;
            matched = false;
            try
            {
                installing = this;
                harmony.Patch(method, transpiler: new HarmonyMethod(typeof(ControllerTimings), nameof(Rewrite)) { priority = Priority.Last });
            }
            finally { installing = null; }
            if (!matched)
            {
                harmony.Unpatch(method, HarmonyPatchType.Transpiler, harmony.Id);
                return false;
            }
            Rows.Clear();
            ResetFrame();
            TopName = null;
            TopMs = start = Interval = 0;
            CpuMs = -1;
            cpuStart = cycleStart = -1;
            stopped = false;
            current = this;
            return true;
        }

        private static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions)
        {
            // A later owner rebuilding GameMode.Tick must see the game's original interface call.
            if (installing == null)
            {
                var session = current;
                if (session != null) session.matched = false;
                return instructions;
            }
            var code = instructions.ToList();
            installing.matched = RewriteVerified(code);
            return code;
        }

        internal static bool RewriteVerified(List<CodeInstruction> code)
        {
            var tick = AccessTools.DeclaredMethod(typeof(IController), nameof(IController.Tick));
            int site = code.FindIndex(i => i.opcode == OpCodes.Callvirt && i.Calls(tick));
            if (site < 1 || code[site - 1].opcode != OpCodes.Ldelem_Ref || code.Count(i => i.Calls(tick)) != 1)
                return false;
            code[site].opcode = OpCodes.Call;
            code[site].operand = AccessTools.DeclaredMethod(typeof(ControllerTimings), nameof(Invoke));
            return true;
        }

        internal static void Invoke(IController controller)
        {
            var session = current;
            if (session == null || session.thread != Environment.CurrentManagedThreadId || controller == null)
            {
                controller.Tick();
                return;
            }
            // An IL inspection can also run transpilers without replacing the live method.
            if (!session.matched) session.matched = true;
            long begin = Stopwatch.GetTimestamp();
            bool failed = true;
            try { controller.Tick(); failed = false; }
            finally
            {
                double ms = (Stopwatch.GetTimestamp() - begin) * 1000d / Stopwatch.Frequency;
                var type = controller.GetType();
                if (!session.Rows.TryGetValue(type, out var row)) session.Rows[type] = row = new TimingAggregate();
                row.Add(ms, failed);
                session.FrameMs += ms;
                if (ms > session.PeakMs) { session.PeakMs = ms; session.Peak = type; }
            }
        }

        internal void ResetFrame()
        {
            Peak = null;
            PeakMs = FrameMs = 0;
        }

        internal void Stop()
        {
            stopped = true;
            if (current == this) current = null;
        }

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentThread();
        [DllImport("kernel32.dll")]
        private static extern bool GetThreadTimes(IntPtr thread, out long created, out long exit, out long kernel, out long user);
        [DllImport("kernel32.dll")]
        private static extern bool QueryThreadCycleTime(IntPtr thread, out ulong cycles);

        private static long CpuTime(out long cycles)
        {
            long cpu = cycles = -1;
            try
            {
                if (Environment.OSVersion.Platform != PlatformID.Win32NT) return -1;
                var handle = GetCurrentThread();
                if (GetThreadTimes(handle, out _, out _, out long kernel, out long user)) cpu = kernel + user;
                if (QueryThreadCycleTime(handle, out ulong value) && value <= long.MaxValue) cycles = (long)value;
            }
            catch { }
            return cpu;
        }

        internal void Flush(LogSink sink, double now, int segment)
        {
            // The OS counter is independent of the optional game dispatch patch.
            if (thread != Environment.CurrentManagedThreadId || stopped) return;
            long cpu = CpuTime(out long cycles);
            long? cycleDelta = cycleStart >= 0 && cycles >= cycleStart ? cycles - cycleStart : (long?)null;
            cycleStart = cycles;
            if (start == 0 && Rows.Count == 0)
            {
                start = now;
                cpuStart = cpu;
                return;
            }
            CpuMs = cpuStart >= 0 && cpu >= cpuStart ? (cpu - cpuStart) / 10000d : -1;
            cpuStart = cpu;
            Interval = now - start;
            start = now;
            TopName = null;
            TopMs = 0;
            foreach (var pair in Rows)
            {
                var row = pair.Value;
                if (row.Count == 0) continue;
                if (row.TotalMs > TopMs) { TopName = pair.Key.Name; TopMs = row.TotalMs; }
                sink.Write(now, "controller", "segment", segment, "type", pair.Key.FullName, "calls", row.Count,
                    "total_ms", row.TotalMs, "max_ms", row.MaxMs, "exceptions", row.Exceptions);
                row.Count = row.Exceptions = 0;
                row.TotalMs = row.MaxMs = 0;
            }
            sink.Write(now, "main_thread", "segment", segment, "seconds", Interval,
                "cpu_ms", CpuMs < 0 ? (double?)null : CpuMs, "cpu_cycles", cycleDelta, "dispatcher", Dispatcher);
        }
    }
}
