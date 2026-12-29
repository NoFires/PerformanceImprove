using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using PerformanceImprove.Runtime;
using Unity.Jobs;

internal static class LightJobChecks
{
    private static readonly MethodInfo Flush = AccessTools.DeclaredMethod(typeof(JobHandle), nameof(JobHandle.ScheduleBatchedJobs));
    private static readonly MethodInfo Submit = AccessTools.DeclaredMethod(typeof(LightJobs), nameof(LightJobs.Submit));
    private static int submissions;
    private static bool observedOriginal;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Setup(bool fail)
    {
        if (fail) throw new InvalidOperationException("setup failed");
    }

    private static void Count() => submissions++;

    // Exercise the same IL on a managed stand-in. Unity's native scheduler cannot run offline.
    private static IEnumerable<CodeInstruction> Simulate(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
    {
        var code = instructions.ToList();
        if (!LightJobs.RewriteVerified(code)) throw new InvalidOperationException("Unexpected setup IL");
        var body = PatchProcessor.GetOriginalInstructions(Submit, generator).ToList();
        body.Single(c => c.Calls(Flush)).operand = AccessTools.Method(typeof(LightJobChecks), nameof(Count));
        code[code.Count - 2].MoveLabelsTo(body[0]);
        code.RemoveRange(code.Count - 2, 2);
        code.AddRange(body);
        return code;
    }

    private static IEnumerable<CodeInstruction> Inspect(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        observedOriginal = !code.Any(c => c.Calls(Flush) || c.Calls(Submit));
        return code;
    }

    internal static void Run(Action<bool, string> check)
    {
        var type = Assembly.Load("Owlcat.Runtime.Visual").GetType("Owlcat.Runtime.Visual.RenderPipeline.Lighting.ClusteredLights", true);
        var start = AccessTools.DeclaredMethod(type, "StartSetupJobs");
        check(AccessTools.TypeByName(type.FullName) == type && AccessTools.DeclaredMethod(type, "CompleteSetupJobs") != null,
            "loaded renderer exposes both lighting stages");
        var code = PatchProcessor.GetOriginalInstructions(start).ToList();
        int size = code.Count;
        check(LightJobs.RewriteVerified(code) && code.Count == size + 1 && code[size - 1].Calls(Submit) &&
            code.Last().opcode == OpCodes.Ret, "light jobs submit once immediately before the original return");
        check(!LightJobs.RewriteVerified(code), "light jobs reject duplicate submission");
        code = PatchProcessor.GetOriginalInstructions(start).ToList();
        code.Insert(0, new CodeInstruction(OpCodes.Ret));
        check(!LightJobs.RewriteVerified(code), "light jobs reject an unexpected early exit");

        var foreign = new Harmony("PerformanceImprove.LoadChecks.LightJobsForeign");
        var setup = AccessTools.Method(typeof(LightJobChecks), nameof(Setup));
        var owner = new Harmony("PerformanceImprove.LoadChecks.LightJobs");
        try
        {
            owner.Patch(setup, transpiler: new HarmonyMethod(typeof(LightJobChecks), nameof(Simulate)));
            submissions = 0;
            long before = LightJobs.Hits;
            LightJobs.Enabled = false;
            Setup(false);
            check(submissions == 0 && LightJobs.Hits == before, "disabled light jobs leave the scheduler alone");
            LightJobs.Enabled = true;
            Setup(false);
            bool failed = false;
            try { Setup(true); } catch (InvalidOperationException ex) { failed = ex.Message == "setup failed"; }
            check(failed && submissions == 1 && LightJobs.Hits == before + 1, "only successful setup submits jobs and exceptions propagate");
            owner.UnpatchAll(owner.Id);
            // Outside the initial installation the production transpiler must be a no-op.
            owner.Patch(setup, transpiler: new HarmonyMethod(typeof(LightJobs), "Rewrite"));
            observedOriginal = false;
            foreign.Patch(setup, transpiler: new HarmonyMethod(typeof(LightJobChecks), nameof(Inspect)) { priority = Priority.Last });
            check(observedOriginal, "later renderer patch sees no early light submission");
            check(LightJobs.Unload() && !LightJobs.Enabled && LightJobs.Unload(), "unload disables early submission and is idempotent");
        }
        finally
        {
            LightJobs.Unload();
            owner.UnpatchAll(owner.Id);
            foreign.UnpatchAll(foreign.Id);
        }
    }
}
