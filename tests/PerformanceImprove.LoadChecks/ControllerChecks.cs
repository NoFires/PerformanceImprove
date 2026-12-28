using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Emit;
using HarmonyLib;
using Kingmaker.Controllers;
using Kingmaker.GameModes;
using PerformanceImprove.Diagnostics;

internal static class ControllerChecks
{
    private static bool sawNative;

    private static IEnumerable<CodeInstruction> OtherMod(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        var tick = AccessTools.DeclaredMethod(typeof(IController), "Tick");
        sawNative = code.Count(i => i.opcode == OpCodes.Callvirt && i.Calls(tick)) == 1;
        return code;
    }

    private sealed class Counter : IController
    {
        internal int Count;
        internal Exception Error;
        public void Activate() { }
        public void Deactivate() { }
        public void Tick()
        {
            Count++;
            if (Error != null) throw Error;
        }
    }

    internal static void Run(Action<bool, string> check)
    {
        var call = AccessTools.DeclaredMethod(typeof(IController), "Tick");
        var original = new CodeInstruction(OpCodes.Callvirt, call);
        var load = new CodeInstruction(OpCodes.Ldelem_Ref);
        var ambiguous = new List<CodeInstruction> { load, original, load, original };
        check(!ControllerTimings.RewriteVerified(ambiguous) && ambiguous.Count(i => i.Calls(call)) == 2,
            "ambiguous dispatch sites remain untouched");
        var single = new List<CodeInstruction> { load, new CodeInstruction(original) };
        check(ControllerTimings.RewriteVerified(single) && single[1].opcode == OpCodes.Call &&
            single[1].Calls(AccessTools.Method(typeof(ControllerTimings), "Invoke")),
            "controller dispatch wraps one interface call");
        var owner = new Harmony("PerformanceImprove.Checks.Controllers");
        var foreign = new Harmony("PerformanceImprove.Checks.ForeignController");
        var afterOurs = new HarmonyMethod(typeof(ControllerChecks), nameof(OtherMod)) { after = new[] { owner.Id } };
        var target = AccessTools.DeclaredMethod(typeof(GameMode), "Tick");
        var timing = new ControllerTimings();
        var fake = new Counter();
        try
        {
            foreign.Patch(target, transpiler: afterOurs);
            check(sawNative && !timing.Install(owner) && Harmony.GetPatchInfo(target).Transpilers.Single().owner == foreign.Id,
                "an existing GameMode transpiler keeps its original dispatch without an extra wrapper");
            string path = Path.Combine(Path.GetTempPath(), "pi-cpu-" + Guid.NewGuid().ToString("N") + ".jsonl");
            try
            {
                using (var sink = new LogSink(path, 4096))
                {
                    timing.Flush(sink, 1, 1);
                    timing.Flush(sink, 2, 1);
                    check(timing.Interval == 1 && sink.Records == 1 &&
                        (Environment.OSVersion.Platform != PlatformID.Win32NT || timing.CpuMs >= 0),
                        "native CPU sampling survives a controller patch conflict");
                    timing.Stop();
                    timing.Flush(sink, 3, 1);
                    check(sink.Records == 1, "stopping the CPU-only sampler prevents further writes");
                }
                string window = File.ReadAllText(path);
                check(window.Contains("\"dispatcher\":false"), "the CPU window marks missing controller coverage");
                check(window.Contains("\"cpu_cycles\":") && (Environment.OSVersion.Platform != PlatformID.Win32NT ||
                    System.Text.RegularExpressions.Regex.IsMatch(window, "\"cpu_cycles\":[1-9][0-9]*[,}]")),
                    "native thread cycles are recorded even without controller dispatch");
            }
            finally { if (File.Exists(path)) File.Delete(path); }
            foreign.UnpatchAll(foreign.Id);
            check(timing.Install(owner) && Harmony.GetPatchInfo(target).Transpilers.Any(p => p.owner == owner.Id),
                "retail GameMode controller dispatcher matches the expected interface");
            ControllerTimings.Invoke(fake);
            var expected = new InvalidOperationException();
            fake.Error = expected;
            Exception actual = null;
            try { ControllerTimings.Invoke(fake); } catch (Exception e) { actual = e; }
            check(fake.Count == 2 && actual == expected, "invoke once and preserve the original controller exception");
            fake.Error = null;
            long allocated = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 100000; i++) ControllerTimings.Invoke(fake);
            check(GC.GetAllocatedBytesForCurrentThread() == allocated && fake.Count == 100002 &&
                timing.Rows[typeof(Counter)].Count == fake.Count && timing.Rows[typeof(Counter)].Exceptions == 1,
                "100k main-thread controller samples allocate zero bytes");
            timing.ResetFrame();
            check(timing.Peak == null && timing.PeakMs == 0 && timing.FrameMs == 0, "frame attribution cannot leak");
            sawNative = false;
            foreign.Patch(target, transpiler: afterOurs);
            check(sawNative, "a late transpiler ordered after diagnostics still sees the original interface dispatch");
            timing.Stop();
            ControllerTimings.Invoke(fake);
            check(fake.Count == 100003 && timing.Rows[typeof(Counter)].Count == 100002,
                "stopped instrumentation remains a transparent pass-through");
            owner.UnpatchAll(owner.Id);
            check(Harmony.GetPatchInfo(target).Transpilers.Single().owner == foreign.Id && !timing.Install(owner),
                "stopping instrumentation preserves a late owner's patch and blocks premature reinstall");
            foreign.UnpatchAll(foreign.Id);
            check(timing.Install(owner) && timing.Rows.Count == 0,
                "a fresh installation after the conflict starts without stale samples");
            ControllerTimings.Invoke(fake);
            check(timing.Rows[typeof(Counter)].Count == 1 && fake.Count == 100004,
                "controller timing resumes once after a clean reinstall");
            var constrained = new CodeInstruction(OpCodes.Constrained, typeof(Counter));
            var mismatch = new List<CodeInstruction> { constrained, new CodeInstruction(original) };
            check(!ControllerTimings.RewriteVerified(mismatch) && mismatch[1].opcode == OpCodes.Callvirt && mismatch[1].Calls(call),
                "an unsupported constrained dispatch cannot be replaced by a static helper");
        }
        finally { timing.Stop(); owner.UnpatchAll(owner.Id); foreign.UnpatchAll(foreign.Id); }
    }
}
