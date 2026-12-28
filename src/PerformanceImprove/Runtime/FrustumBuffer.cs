using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using Kingmaker.Controllers.Optimization;
using UnityEngine;
using UnityModManagerNet;
using WrathLifecycleFix;

namespace PerformanceImprove.Runtime
{
    internal static class FrustumBuffer
    {
        private const string Owner = "PerformanceImprove.FrustumBuffer";
        private const string CoreSha256 = "b040598ec99a249779661605123e1a09aeb845c2d7cf623940ab07a775440365";
        private static Harmony harmony;
        [ThreadStatic] private static bool installing;
        [ThreadStatic] private static Plane[] spare;
        internal static long Hits;

        private static MethodInfo Planes(params Type[] signature) =>
            AccessTools.DeclaredMethod(typeof(GeometryUtility), nameof(GeometryUtility.CalculateFrustumPlanes), signature);

        internal static bool Install(UnityModManager.ModEntry entry)
        {
            if (harmony != null) return true;
            try
            {
                var controller = typeof(EntitiesInCameraFrustumController);
                if (!GameCompatibility.Matches(controller.Assembly.Location) ||
                    GameCompatibility.GetSha256(typeof(GeometryUtility).Assembly.Location) != CoreSha256)
                    throw new InvalidOperationException("unsupported game or Unity core");
                var tick = AccessTools.DeclaredMethod(controller, nameof(EntitiesInCameraFrustumController.Tick), Type.EmptyTypes);
                foreach (var method in new[] { tick, Planes(typeof(Camera)), Planes(typeof(Camera), typeof(Plane[])),
                    Planes(typeof(Matrix4x4), typeof(Plane[])),
                    AccessTools.DeclaredMethod(typeof(GeometryUtility), "Internal_ExtractPlanes"),
                    AccessTools.DeclaredMethod(typeof(GeometryUtility), nameof(GeometryUtility.TestPlanesAABB)) })
                {
                    if (method == null) throw new InvalidOperationException("missing frustum method");
                    var owners = Harmony.GetPatchInfo(method)?.Owners;
                    if (owners != null && owners.Count != 0)
                        throw new InvalidOperationException(method.Name + " patched by " + string.Join(", ", owners));
                }
                harmony = new Harmony(Owner);
                installing = true;
                harmony.Patch(tick, transpiler: new HarmonyMethod(typeof(FrustumBuffer), nameof(Rewrite)));
                return true;
            }
            catch (Exception ex)
            {
                entry?.Logger.Log("Frustum reuse skipped: " + ex.Message);
                Unload();
                return false;
            }
            finally { installing = false; }
        }

        internal static bool Unload()
        {
            harmony?.UnpatchAll(Owner);
            harmony = null;
            spare = null;
            return true;
        }

        private static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        {
            // Later Harmony owners see the original allocation and all original branches.
            if (!installing) return instructions;
            var code = instructions.ToList();
            if (!RewriteVerified(code, generator)) throw new InvalidOperationException("frustum layout changed");
            return code;
        }

        internal static bool RewriteVerified(List<CodeInstruction> code, ILGenerator generator)
        {
            var allocate = Planes(typeof(Camera));
            var test = AccessTools.DeclaredMethod(typeof(GeometryUtility), nameof(GeometryUtility.TestPlanesAABB));
            int call = code.FindIndex(i => i.Calls(allocate));
            int use = code.FindIndex(i => i.Calls(test));
            if (call < 0 || use < call + 5 || code[call + 1].opcode != OpCodes.Stloc_2 ||
                code[use - 3].opcode != OpCodes.Ldloc_2 || code.Count(i => i.Calls(allocate)) != 1 ||
                code.Count(i => i.opcode == OpCodes.Ldloc_2) != 1 || code.Count(i => i.opcode == OpCodes.Stloc_2) != 1 ||
                code.Count(i => i.Calls(test)) != 1 || code.Count(i => i.opcode == OpCodes.Ret) != 1 ||
                code.Last().opcode != OpCodes.Ret || code.Last().labels.Count != 0 || code[call].labels.Count != 0)
                return false;

            var borrowed = generator.DeclareLocal(typeof(Plane[]));
            code.InsertRange(code.Count - 1, new[]
            {
                new CodeInstruction(OpCodes.Ldloc, borrowed),
                new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(FrustumBuffer), nameof(Return)))
            });
            code[call].operand = AccessTools.Method(typeof(FrustumBuffer), nameof(Calculate));
            code.Insert(call, new CodeInstruction(OpCodes.Ldloca, borrowed));
            return true;
        }

        internal static Plane[] Calculate(Camera camera, out Plane[] borrowed)
        {
            borrowed = Borrow();
            if (borrowed == null) return GeometryUtility.CalculateFrustumPlanes(camera);
            GeometryUtility.CalculateFrustumPlanes(camera, borrowed);
            return borrowed;
        }

        internal static Plane[] Borrow()
        {
            if (!Main.RuntimeOptimizations) return null;
            // Hold no reference during the pass. Reentry and failed passes cannot share active planes.
            var planes = spare;
            if (planes == null) return new Plane[6];
            spare = null;
            Array.Clear(planes, 0, planes.Length);
            Interlocked.Increment(ref Hits);
            return planes;
        }

        internal static void Return(Plane[] planes)
        {
            if (planes != null) spare = planes;
        }
    }
}
