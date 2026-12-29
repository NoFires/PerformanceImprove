using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Unity.Jobs;
using UnityModManagerNet;
using WrathLifecycleFix;

namespace PerformanceImprove.Runtime
{
    internal static class LightJobs
    {
        private const string Owner = "PerformanceImprove.LightJobs";
        private const string CoreSha256 = "b040598ec99a249779661605123e1a09aeb845c2d7cf623940ab07a775440365";
        private const string VisualSha256 = "391b971a24d837554e8b5c6aa4f0154b4e7cae32264ae55ba7113ef3d0ef06e7";
        private static readonly MethodInfo Flush = AccessTools.DeclaredMethod(typeof(JobHandle), nameof(JobHandle.ScheduleBatchedJobs), Type.EmptyTypes);
        private static Harmony harmony;
        [ThreadStatic] private static bool installing;
        internal static bool Enabled;
        internal static long Hits;

        internal static bool Install(UnityModManager.ModEntry entry)
        {
            if (harmony != null) return true;
            try
            {
                var lights = AccessTools.TypeByName("Owlcat.Runtime.Visual.RenderPipeline.Lighting.ClusteredLights");
                if (lights == null || !GameCompatibility.Matches(typeof(Kingmaker.Game).Assembly.Location) ||
                    GameCompatibility.GetSha256(typeof(JobHandle).Assembly.Location) != CoreSha256 ||
                    GameCompatibility.GetSha256(lights.Assembly.Location) != VisualSha256)
                    throw new InvalidOperationException("unsupported game, Unity core or renderer");
                var start = AccessTools.DeclaredMethod(lights, "StartSetupJobs");
                foreach (var method in new[] { start, AccessTools.DeclaredMethod(lights, "CompleteSetupJobs", Type.EmptyTypes), Flush })
                {
                    if (method == null) throw new InvalidOperationException("missing light setup method");
                    var owners = Harmony.GetPatchInfo(method)?.Owners;
                    if (owners != null && owners.Count != 0)
                        throw new InvalidOperationException(method.Name + " patched by " + string.Join(", ", owners));
                }
                harmony = new Harmony(Owner);
                installing = true;
                harmony.Patch(start, transpiler: new HarmonyMethod(typeof(LightJobs), nameof(Rewrite)));
                return true;
            }
            catch (Exception ex)
            {
                entry?.Logger.Log("Early light jobs skipped: " + ex.Message);
                Unload();
                return false;
            }
            finally { installing = false; }
        }

        internal static bool Unload()
        {
            Enabled = false;
            harmony?.UnpatchAll(Owner);
            harmony = null;
            return true;
        }

        private static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions)
        {
            // Any later Harmony rebuild of StartSetupJobs gets the original scheduling policy.
            if (!installing) return instructions;
            var code = instructions.ToList();
            if (!RewriteVerified(code)) throw new InvalidOperationException("light setup layout changed");
            return code;
        }

        internal static bool RewriteVerified(List<CodeInstruction> code)
        {
            var submit = AccessTools.DeclaredMethod(typeof(LightJobs), nameof(Submit));
            if (code.Count == 0 || code.Last().opcode != OpCodes.Ret || code.Last().blocks.Count != 0 ||
                code.Count(c => c.opcode == OpCodes.Ret) != 1 || code.Any(c => c.Calls(Flush) || c.Calls(submit))) return false;
            var call = new CodeInstruction(OpCodes.Call, submit);
            code.Last().MoveLabelsTo(call);
            code.Insert(code.Count - 1, call);
            return true;
        }

        internal static void Submit()
        {
            if (!Enabled) return;
            JobHandle.ScheduleBatchedJobs();
            Hits++;
        }
    }
}
