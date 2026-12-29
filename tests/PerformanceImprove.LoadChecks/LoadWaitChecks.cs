using System;
using System.Collections;
using System.Linq;
using System.Runtime.Serialization;
using System.Threading.Tasks;
using HarmonyLib;
using Kingmaker.EntitySystem.Persistence;
using PerformanceImprove.Diagnostics;
using PerformanceImprove.LoadCleanup;

internal static class LoadWaitChecks
{
    private static void Foreign() { }

    internal static void Run(Action<bool, string> check)
    {
        var routine = AccessTools.DeclaredMethod(typeof(SaveManager), nameof(SaveManager.LoadRoutine));
        var step = AccessTools.EnumeratorMoveNext(routine);
        var iterator = step.DeclaringType;
        var state = AccessTools.Field(iterator, "<>1__state");
        var task = AccessTools.Field(iterator, "<task>5__7");
        var wait = typeof(Task).GetMethod(nameof(Task.Wait), new[] { typeof(int) });
        var code = PatchProcessor.GetOriginalInstructions(step).ToList();
        int call = code.FindIndex(c => c.Calls(wait));
        check(LoadWait.VerifiedWait(code, state, task), "load iterator resumes at the verified Task.Wait(100)");
        code[call - 1].operand = (sbyte)99;
        check(!LoadWait.VerifiedWait(code, state, task), "changed load timeout rejected");
        code[call - 1].operand = (sbyte)100;
        code.Add(new CodeInstruction(code[call]));
        check(!LoadWait.VerifiedWait(code, state, task), "ambiguous load waits rejected");
        code.RemoveAt(code.Count - 1);
        code[call].operand = typeof(Task).GetMethod(nameof(Task.Wait), Type.EmptyTypes);
        check(!LoadWait.VerifiedWait(code, state, task), "different wait overload rejected");
        code[call].operand = wait;
        code[call - 11].opcode = System.Reflection.Emit.OpCodes.Ldc_I4_1;
        check(!LoadWait.VerifiedWait(code, state, task), "different resume state rejected");

        var tick = AccessTools.DeclaredMethod(typeof(LoadingProcess), nameof(LoadingProcess.TickLoading));
        var foreign = new Harmony("PerformanceImprove.LoadChecks.LoadWaitForeign");
        var probes = new Harmony(ProbeHost.HarmonyId);
        var prefix = new HarmonyMethod(typeof(LoadWaitChecks), nameof(Foreign));
        var instance = (IEnumerator)FormatterServices.GetUninitializedObject(iterator);
        var pending = new TaskCompletionSource<bool>();
        try
        {
            check(SaveGcSkip.Initialize(null, SaveGcSkip.Enabled) && TextureBurst.Initialize(null, TextureBurst.Enabled, TextureBurst.Burst),
                "load hooks attach before wait policy");
            check(LoadWait.Install(null) && LoadWait.Install(null) &&
                Harmony.GetPatchInfo(tick).Prefixes.Count(p => p.owner == LoadWait.Owner) == 1,
                "load wait installs once alongside save GC and atlas hooks");
            check(LoadWait.TickPrefix(null) && LoadWait.TickPrefix(Array.Empty<int>().GetEnumerator()),
                "empty and unrelated stages always tick");
            state.SetValue(instance, 2);
            check(LoadWait.TickPrefix(instance), "missing load task keeps the original tick");
            task.SetValue(instance, pending.Task);
            foreach (int other in new[] { -6, -1, 0, 1, 3 })
            {
                state.SetValue(instance, other);
                check(LoadWait.TickPrefix(instance), "load wait ignores state " + other);
            }
            state.SetValue(instance, 2);
            check(!LoadWait.TickPrefix(instance), "pending load yields a frame without calling Wait");
            probes.Patch(tick, prefix: new HarmonyMethod(typeof(ProbeHost), "LoadingPrefix"),
                finalizer: new HarmonyMethod(typeof(ProbeHost), "LoadingFinished"));
            check(!LoadWait.TickPrefix(instance), "diagnostics joining later keep load wait enabled");

            // Only enter the native wait and exception cleanup with a synthetic task. No game or save is created.
            var process = (LoadingProcess)FormatterServices.GetUninitializedObject(typeof(LoadingProcess));
            AccessTools.Field(typeof(LoadingProcess), "m_CurrentLoadingProcess").SetValue(process, instance);
            var current = AccessTools.Field(iterator, "<>2__current");
            var sentinel = new object();
            current.SetValue(instance, sentinel);
            long beforeYield = LoadWait.DeferredFrames;
            process.TickLoading();
            check(LoadWait.DeferredFrames == beforeYield + 1, "only a deferred worker tick advances the counter");
            check(ReferenceEquals(instance.Current, sentinel), "installed loading hook leaves a pending iterator untouched");
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 10000; i++) LoadWait.TickPrefix(instance);
            check(GC.GetAllocatedBytesForCurrentThread() == before, "steady load wait polls allocate no managed memory");
            task.SetValue(instance, Task.CompletedTask);
            check(LoadWait.TickPrefix(instance), "successful load resumes the original iterator");

            foreach (bool cancel in new[] { false, true })
            {
                state.SetValue(instance, 2);
                var source = new TaskCompletionSource<bool>();
                task.SetValue(instance, source.Task);
                var error = new InvalidOperationException("load wait test");
                if (cancel) source.SetCanceled();
                else source.SetException(error);
                bool propagated = false;
                try { process.TickLoading(); }
                catch (AggregateException ex)
                {
                    propagated = cancel ? ex.InnerException is TaskCanceledException : ex.InnerException == error;
                }
                check(propagated, cancel ? "native load wait propagates cancellation" : "native load wait propagates the worker error");
            }

            state.SetValue(instance, 2);
            task.SetValue(instance, pending.Task);
            current.SetValue(instance, sentinel);
            foreign.Patch(tick, prefix: prefix);
            process.TickLoading();
            check(instance.Current == null && LoadWait.TickPrefix(instance), "later unknown owner restores original loading");
            check(LoadWait.Unload() && LoadWait.Unload() && Harmony.GetPatchInfo(tick).Owners.Contains(foreign.Id),
                "load wait detaches without removing other owners");
            check(!LoadWait.Install(null) && !Harmony.GetPatchInfo(tick).Owners.Contains(LoadWait.Owner),
                "preexisting foreign owner blocks load wait");
        }
        finally
        {
            LoadWait.Unload();
            foreign.UnpatchAll(foreign.Id);
            probes.UnpatchAll(probes.Id);
            TextureBurst.Unload();
            SaveGcSkip.Unload();
        }
    }
}
