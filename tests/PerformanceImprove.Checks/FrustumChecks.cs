using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using Kingmaker.Controllers.Optimization;
using PerformanceImprove;
using PerformanceImprove.Runtime;
using UnityEngine;

internal static class FrustumChecks
{
    private static bool observedOriginal;
    private static void Foreign() { }

    // Stand in for Unity's native extraction while testing both managed overloads offline.
    private static bool Fill(Plane[] __1)
    {
        for (int i = 0; i < __1.Length; i++) __1[i].distance = i + 1;
        return false;
    }

    private static IEnumerable<CodeInstruction> Inspect(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        observedOriginal = code.Count(i => i.Calls(AccessTools.DeclaredMethod(typeof(GeometryUtility),
            nameof(GeometryUtility.CalculateFrustumPlanes), new[] { typeof(Camera) }))) == 1 &&
            !code.Any(i => i.Calls(AccessTools.Method(typeof(FrustumBuffer), nameof(FrustumBuffer.Return))));
        return code;
    }

    internal static void Run(Action<bool, string> check)
    {
        var tick = AccessTools.DeclaredMethod(typeof(EntitiesInCameraFrustumController), "Tick");
        var source = PatchProcessor.GetOriginalInstructions(tick).ToList();
        var generator = new DynamicMethod("CheckFrustum", typeof(void), Type.EmptyTypes).GetILGenerator();
        var test = AccessTools.DeclaredMethod(typeof(GeometryUtility), nameof(GeometryUtility.TestPlanesAABB));
        var edited = source.Select(i => new CodeInstruction(i)).ToList();
        check(FrustumBuffer.RewriteVerified(edited, generator) &&
            edited.Count(i => i.Calls(test)) == 1 &&
            edited[edited.Count - 2].Calls(AccessTools.Method(typeof(FrustumBuffer), nameof(FrustumBuffer.Return))),
            "frustum pass preserves bounds tests and returns storage after all uses");
        var changed = source.Where(i => !i.Calls(test)).ToList();
        check(!FrustumBuffer.RewriteVerified(changed, generator), "unknown plane consumer rejects reuse");
        changed = source.ToList();
        changed.InsertRange(changed.Count - 1, new[] { new CodeInstruction(OpCodes.Ldloc_2), new CodeInstruction(OpCodes.Pop) });
        check(!FrustumBuffer.RewriteVerified(changed, generator), "extra plane access rejects reuse");
        changed = source.Concat(new[] { new CodeInstruction(OpCodes.Ret) }).ToList();
        check(!FrustumBuffer.RewriteVerified(changed, generator), "unexpected return rejects reuse");

        var foreign = new Harmony("PerformanceImprove.Checks.FrustumForeign");
        bool previous = Main.RuntimeOptimizations;
        try
        {
            check(FrustumBuffer.Install(null) && FrustumBuffer.Install(null), "frustum optimization installs once");
            Main.RuntimeOptimizations = false;
            check(FrustumBuffer.Borrow() == null, "disabled frustum pass keeps the allocating engine overload");
            Main.RuntimeOptimizations = true;
            var outer = FrustumBuffer.Borrow();
            outer[0].distance = 21f;
            var inner = FrustumBuffer.Borrow();
            check(outer.Length == 6 && inner.Length == 6 && outer != inner && outer[0].distance == 21f,
                "nested frustum passes use separate six-plane arrays");
            FrustumBuffer.Return(inner);
            FrustumBuffer.Return(outer);
            Plane[] worker = null;
            var thread = new Thread(() => worker = FrustumBuffer.Borrow());
            thread.Start();
            thread.Join();
            long hits = FrustumBuffer.Hits;
            var next = FrustumBuffer.Borrow();
            check(worker != outer && next == outer && next[0].distance == 0f && FrustumBuffer.Hits == hits + 1,
                "frustum storage is thread-local and cleared before reuse");
            var afterFailure = FrustumBuffer.Borrow();
            check(next != afterFailure, "an interrupted pass cannot lend its outstanding array");
            FrustumBuffer.Return(afterFailure);
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 10000; i++) FrustumBuffer.Return(FrustumBuffer.Borrow());
            check(GC.GetAllocatedBytesForCurrentThread() == before, "warm frustum storage allocates zero managed bytes");

            observedOriginal = false;
            foreign.Patch(tick, transpiler: new HarmonyMethod(typeof(FrustumChecks), nameof(Inspect)) { priority = Priority.Last });
            check(observedOriginal, "later Harmony owner sees the original plane allocation");
            check(FrustumBuffer.Unload() && Harmony.GetPatchInfo(tick).Owners.SequenceEqual(new[] { foreign.Id }),
                "frustum unload leaves foreign patches installed");
            check(!FrustumBuffer.Install(null), "existing foreign frustum patch prevents installation");
            foreign.UnpatchAll(foreign.Id);
            foreign.Patch(AccessTools.DeclaredMethod(typeof(GeometryUtility), nameof(GeometryUtility.CalculateFrustumPlanes),
                new[] { typeof(Camera) }), prefix: new HarmonyMethod(typeof(FrustumChecks), nameof(Foreign)));
            check(!FrustumBuffer.Install(null), "a modified Unity allocation overload prevents reuse");
            foreign.UnpatchAll(foreign.Id);
            foreign.Patch(AccessTools.DeclaredMethod(typeof(GeometryUtility), nameof(GeometryUtility.CalculateFrustumPlanes),
                new[] { typeof(Camera), typeof(Plane[]) }), prefix: new HarmonyMethod(typeof(FrustumChecks), nameof(Fill)));
            check(!FrustumBuffer.Install(null), "a modified Unity fill overload prevents reuse");
            Main.RuntimeOptimizations = false;
            var original = FrustumBuffer.Calculate(null, out var unused);
            check(unused == null && original[5].distance == 6f, "disabled calculation returns only the engine result");
            Main.RuntimeOptimizations = true;
            var result = FrustumBuffer.Calculate(null, out var lease);
            check(result == lease && result != original && result[5].distance == 6f, "optimized calculation fills the borrowed array");
            FrustumBuffer.Return(lease);
        }
        finally
        {
            FrustumBuffer.Unload();
            foreign.UnpatchAll(foreign.Id);
            Main.RuntimeOptimizations = previous;
        }
    }
}
