using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using HarmonyLib;
using PerformanceImprove.Diagnostics;
using UnityModManagerNet;

internal static class RankingChecks
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Dispatch(UnityModManager.ModEntry mod, float dt) => mod.OnUpdate(mod, dt);

    internal static void Run(Action<bool, string> check)
    {
        var rows = ModRanking.ParseStartup(new StringReader("[One] Loading time 1,25 s.\n[B] Loading time 0.03 s.\n" +
            "[Manager] Loading time 9.99 s.\n[One] Loading time 5.0 s.\n[Bad] Loading time NaN s.\n"), new[] { "One", "B", "Bad" });
        check(rows.Count == 2 && rows["One"] == 1250 && rows["B"] == 30, "UMM load log reads decimal commas and stops duplicate reloads");
        var mod = (UnityModManager.ModEntry)FormatterServices.GetUninitializedObject(typeof(UnityModManager.ModEntry));
        AccessTools.Field(mod.GetType(), "Info").SetValue(mod, new UnityModManager.ModInfo { Id = "Example" });
        var harness = new Harmony("checks.pi.modtiming");
        try
        {
            var method = AccessTools.Method(typeof(RankingChecks), nameof(Dispatch));
            harness.Patch(method, transpiler: new HarmonyMethod(typeof(ModRanking), "Rewrite"));
            int count = 0;
            mod.OnUpdate = (entry, dt) => { if (entry == mod && dt == 1) count++; };
            Dispatch(mod, 1);
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 10000; i++) Dispatch(mod, 1);
            check(GC.GetAllocatedBytesForCurrentThread() == before && count == 10001, "timed UMM dispatch forwards arguments without per-frame allocations");
            var original = new InvalidOperationException();
            mod.OnUpdate = (entry, dt) => throw original;
            Exception caught = null;
            try { Dispatch(mod, 1); } catch (Exception ex) { caught = ex; }
            var row = ModRanking.Runtime.Single();
            check(caught == original && row.Key == "Example" && row.Value.Calls == 10002 &&
                row.Value.Total >= row.Value.Peak, "callback replacements and exceptions keep original behavior");
            foreach (string phase in new[] { "Update", "FixedUpdate", "LateUpdate" })
            {
                var target = AccessTools.DeclaredMethod(typeof(UnityModManager.UI), phase);
                var code = PatchProcessor.GetOriginalInstructions(target);
                check(ModRanking.Rewrite(code).Count(i => i.Calls(AccessTools.Method(typeof(ModRanking), "Invoke"))) == 1,
                    "UMM has exactly one timed callback site in " + phase);
            }
        }
        finally { harness.UnpatchAll(harness.Id); ModRanking.Stop(); }
    }
}
