using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using HarmonyLib;
using PerformanceImprove.LoadCleanup;
using Request = Owlcat.Runtime.Visual.Dxt.DxtCompressorService.Request;

internal static class DxtPatchChecks
{
    private static bool observedOriginal;

    private static IEnumerable<CodeInstruction> Inspect(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        var invoke = AccessTools.DeclaredMethod(typeof(Request.CompressDelegate), "Invoke");
        observedOriginal = code.Count(c => c.Calls(invoke)) == 1;
        return code;
    }

    internal static void Run(Action<bool, string> check)
    {
        var type = typeof(Request).GetNestedType("<>c__DisplayClass34_0", AccessTools.all);
        var worker = AccessTools.DeclaredMethod(type, "<OnReadbackDone>b__0");
        var invoke = AccessTools.DeclaredMethod(typeof(Request.CompressDelegate), "Invoke");
        var code = PatchProcessor.GetOriginalInstructions(worker).ToList();
        int index = code.FindIndex(c => c.Calls(invoke));
        var original = code.Select(c => c.opcode).ToArray();
        check(index >= 0 && DxtWorker.RewriteVerified(code) && original.Length == code.Count &&
            code[index].opcode == OpCodes.Call && code[index].Calls(AccessTools.Method(typeof(DxtWorker), "Compress")) &&
            code.Where((c, i) => i != index && c.opcode != original[i]).Count() == 0,
            "DXT patch replaces only the encode call inside the existing worker");
        check(!DxtWorker.RewriteVerified(code), "DXT patch rejects a missing or replaced call");
        code = PatchProcessor.GetOriginalInstructions(worker).ToList();
        code.Add(new CodeInstruction(code[index]));
        check(!DxtWorker.RewriteVerified(code), "DXT patch rejects multiple encode sites");
        check(!DxtWorker.RewriteVerified(new List<CodeInstruction>()), "DXT patch rejects empty IL");

        if (Environment.ProcessorCount < 8) return;
        var owner = new Harmony("PerformanceImprove.LoadChecks.DxtWorker");
        var foreign = new Harmony("PerformanceImprove.LoadChecks.DxtForeign");
        var inspect = new HarmonyMethod(typeof(DxtPatchChecks), nameof(Inspect)) { priority = Priority.Last };
        try
        {
            foreign.Patch(worker, transpiler: inspect);
            DxtWorker.Install(owner, null);
            check(observedOriginal && !Harmony.GetPatchInfo(worker).Owners.Contains(owner.Id), "DXT skips a patched worker");
            foreign.UnpatchAll(foreign.Id);
            DxtWorker.Install(owner, null);
            check(Harmony.GetPatchInfo(worker).Owners.Contains(owner.Id), "DXT installs on the supported, unpatched worker");
            observedOriginal = false;
            foreign.Patch(worker, transpiler: inspect);
            check(observedOriginal, "later DXT patch sees the original encoder");
            observedOriginal = false;
            owner.UnpatchAll(owner.Id);
            check(observedOriginal && Harmony.GetPatchInfo(worker).Owners.Contains(foreign.Id), "DXT unload preserves the other patch");
        }
        finally
        {
            owner.UnpatchAll(owner.Id);
            foreign.UnpatchAll(foreign.Id);
        }
    }
}
