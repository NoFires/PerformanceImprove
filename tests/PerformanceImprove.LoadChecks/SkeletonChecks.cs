using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using HarmonyLib;
using Kingmaker.Visual.CharacterSystem;
using PerformanceImprove.Runtime;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;

internal static class SkeletonChecks
{
    private static void Foreign() { }
    private static bool observedOriginal;

    private static IEnumerable<CodeInstruction> Inspect(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        var keep = AccessTools.Method(typeof(SkeletonBuffer), nameof(SkeletonBuffer.Keep));
        observedOriginal = !code.Any(c => c.Calls(keep));
        return code;
    }

    internal static void Run(Action<bool, string> check)
    {
        var service = typeof(SkeletonUpdateService);
        var tick = AccessTools.DeclaredMethod(service, "DoLateUpdate");
        var original = PatchProcessor.GetOriginalInstructions(tick).ToList();
        var generator = new DynamicMethod("CheckSkeleton", typeof(void), Type.EmptyTypes).GetILGenerator();
        var complete = AccessTools.DeclaredMethod(typeof(JobHandle), nameof(JobHandle.CompleteAll), new[] { typeof(NativeArray<JobHandle>) });
        var edited = original.Select(c => new CodeInstruction(c)).ToList();
        check(SkeletonBuffer.RewriteVerified(edited, generator), "skeleton job array matches the supported game IL");
        check(edited.Count(c => c.Calls(complete)) == 1 &&
            edited.Count(c => c.Calls(AccessTools.Method(typeof(SkeletonBuffer), nameof(SkeletonBuffer.Keep)))) == 1 &&
            edited.Count(c => c.Calls(AccessTools.Method(typeof(SkeletonBuffer), nameof(SkeletonBuffer.Active)))) == 1 &&
            edited.Count(c => c.Calls(AccessTools.Method(typeof(SkeletonBuffer), nameof(SkeletonBuffer.Reset)))) == 1,
            "skeleton pass keeps the original synchronous CompleteAll with one borrowed view");
        var storage = AccessTools.Field(service, "m_JobHandles");
        check(edited.Count(c => c.StoresField(storage)) == 1 &&
            edited.Count(c => c.Calls(AccessTools.DeclaredMethod(typeof(NativeArray<JobHandle>), "Dispose", Type.EmptyTypes))) == 1,
            "only the game assigns or disposes the owning array");
        var changed = original.Select(c => new CodeInstruction(c)).ToList();
        changed.RemoveAll(c => c.Calls(complete));
        check(!SkeletonBuffer.RewriteVerified(changed, generator), "missing completion rejects skeleton patch");
        changed = original.Select(c => new CodeInstruction(c)).ToList();
        changed.Add(new CodeInstruction(OpCodes.Call, complete));
        check(!SkeletonBuffer.RewriteVerified(changed, generator), "ambiguous completion rejects skeleton patch");
        changed = original.Select(c => new CodeInstruction(c)).ToList();
        changed[changed.FindIndex(c => c.Calls(AccessTools.PropertyGetter(typeof(NativeArray<JobHandle>), "Length"))) + 4].opcode = OpCodes.Bne_Un;
        check(!SkeletonBuffer.RewriteVerified(changed, generator), "different resize condition rejects skeleton patch");
        changed = original.Select(c => new CodeInstruction(c)).ToList();
        changed[changed.FindIndex(c => c.StoresField(storage)) - 2].opcode = OpCodes.Ldc_I4_0;
        check(!SkeletonBuffer.RewriteVerified(changed, generator), "changed native array initialization rejects reuse");

        var foreign = new Harmony("PerformanceImprove.LoadChecks.SkeletonForeign");
        bool previous = SkeletonBuffer.Enabled;
        try
        {
            SkeletonBuffer.Enabled = true;
            check(SkeletonBuffer.Install(null) && SkeletonBuffer.Install(null), "skeleton optimization installs once");
            CheckBuffers(check);
            observedOriginal = false;
            foreign.Patch(tick, transpiler: new HarmonyMethod(typeof(SkeletonChecks), nameof(Inspect)) { priority = Priority.Last });
            check(observedOriginal, "later Harmony owner receives the unmodified skeleton pass");
            foreign.UnpatchAll(foreign.Id);
            check(SkeletonBuffer.Unload() && !SkeletonBuffer.Enabled, "skeleton optimization detaches and disables");
            foreign.Patch(tick, prefix: new HarmonyMethod(typeof(SkeletonChecks), nameof(Foreign)));
            SkeletonBuffer.Enabled = true;
            check(!SkeletonBuffer.Install(null) && Harmony.GetPatchInfo(tick).Owners.SequenceEqual(new[] { foreign.Id }),
                "foreign owner retains exclusive control of skeleton update");
            foreign.UnpatchAll(foreign.Id);
            foreign.Patch(AccessTools.DeclaredMethod(service, nameof(SkeletonUpdateService.Dispose)),
                prefix: new HarmonyMethod(typeof(SkeletonChecks), nameof(Foreign)));
            check(!SkeletonBuffer.Install(null), "foreign skeleton disposal policy blocks storage reuse");
        }
        finally
        {
            SkeletonBuffer.Unload();
            foreign.UnpatchAll(foreign.Id);
            SkeletonBuffer.Enabled = previous;
        }
    }

    private static unsafe void CheckBuffers(Action<bool, string> check)
    {
        // Pinned test memory only. No engine allocations, native scheduling, completion or disposal.
        var slots = new JobHandle[10];
        fixed (JobHandle* ptr = slots)
        {
            var owner = NativeArrayUnsafeUtility.ConvertExistingDataToNativeArray<JobHandle>(ptr + 1, 8, Allocator.None);
            for (int i = 0; i < slots.Length; i++) ((byte*)(ptr + i))[0] = 99;
            SkeletonBuffer.Enabled = false;
            check(!SkeletonBuffer.Keep(ref owner, 3, out int n) && n == 0 && ((byte*)(ptr + 1))[0] == 99,
                "disabled skeleton reuse leaves storage untouched");
            SkeletonBuffer.Enabled = true;
            check(!SkeletonBuffer.Keep(ref owner, 0, out n) && !SkeletonBuffer.Keep(ref owner, -1, out n) &&
                !SkeletonBuffer.Keep(ref owner, 9, out n) && n == 0, "zero, invalid and growing requests use native resize");
            check(SkeletonBuffer.Keep(ref owner, 8, out n) && n == 0 && ((byte*)(ptr + 1))[0] == 99,
                "same-size skeleton array follows the original path");
            long hits = SkeletonBuffer.Hits;
            check(SkeletonBuffer.Keep(ref owner, 3, out n) && n == 3 && SkeletonBuffer.Hits == hits + 1 &&
                SkeletonBuffer.LastCapacity == 8 && SkeletonBuffer.LastRequested == 3, "smaller skeleton batches borrow only their active range");
            bool clean = true;
            for (int i = 1; i <= 3; i++) clean &= ((byte*)(ptr + i))[0] == 0;
            check(clean, "active job handles are initialized before use");
            SkeletonBuffer.Enabled = false;
            var view = SkeletonBuffer.Active(owner, n);
            check(view.Length == 3 && owner.Length == 8 && NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(view) == ptr + 1,
                "a mid-batch disable still completes exactly the requested subarray");
            ((byte*)(ptr + 1))[0] = 23;
            SkeletonBuffer.Reset(owner, n);
            for (int i = 1; i <= 8; i++) clean &= ((byte*)(ptr + i))[0] == 0;
            check(clean, "borrowed batch cannot leave stale handles");
            check(((byte*)ptr)[0] == 99 && ((byte*)(ptr + 9))[0] == 99 && owner.IsCreated,
                "borrowed view preserves owner and both guard slots");
            check(SkeletonBuffer.Active(owner, 0).Length == 8 && SkeletonBuffer.Active(owner, 9).Length == 8,
                "missing and invalid borrow count retain original owner for completion");
            var missing = default(NativeArray<JobHandle>);
            check(!SkeletonBuffer.Keep(ref missing, 1, out n) && n == 0 && !SkeletonBuffer.Active(missing, 3).IsCreated,
                "missing native array leaves allocation to the game");
            SkeletonBuffer.Enabled = true;
            long before = GC.GetAllocatedBytesForCurrentThread();
            hits = SkeletonBuffer.Hits;
            for (int i = 0; i < 100000; i++)
            {
                int requested = (i & 7) + 1;
                if (!SkeletonBuffer.Keep(ref owner, requested, out n) ||
                    SkeletonBuffer.Active(owner, n).Length != requested) throw new Exception("wrong completion range");
                SkeletonBuffer.Reset(owner, n);
            }
            check(GC.GetAllocatedBytesForCurrentThread() == before && SkeletonBuffer.Hits - hits == 87500,
                "100k alternating subarray and full skeleton batches allocate no managed memory");
        }
    }
}
