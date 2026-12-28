using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using HarmonyLib;
using Kingmaker.Visual.CharacterSystem;
using Unity.Collections;
using Unity.Jobs;
using UnityModManagerNet;
using WrathLifecycleFix;

namespace PerformanceImprove.Runtime
{
    internal static class SkeletonBuffer
    {
        private const string Owner = "PerformanceImprove.SkeletonBuffer";
        private const string CoreSha256 = "b040598ec99a249779661605123e1a09aeb845c2d7cf623940ab07a775440365";
        private static Harmony harmony;
        [ThreadStatic] private static bool installing;
        internal static bool Enabled;
        internal static long Hits;
        internal static int LastCapacity, LastRequested;

        internal static bool Install(UnityModManager.ModEntry entry)
        {
            if (harmony != null) return true;
            try
            {
                var service = typeof(SkeletonUpdateService);
                if (!GameCompatibility.Matches(service.Assembly.Location) ||
                    GameCompatibility.GetSha256(typeof(JobHandle).Assembly.Location) != CoreSha256)
                    throw new InvalidOperationException("unsupported game or Unity core");
                var update = AccessTools.DeclaredMethod(service, nameof(SkeletonUpdateService.DoLateUpdate), Type.EmptyTypes);
                foreach (var method in new[] { update,
                    AccessTools.DeclaredMethod(service, nameof(SkeletonUpdateService.Dispose), Type.EmptyTypes),
                    AccessTools.DeclaredMethod(typeof(Character), nameof(Character.ScheduleBoneUpdateJob), Type.EmptyTypes),
                    AccessTools.DeclaredMethod(typeof(JobHandle), nameof(JobHandle.CompleteAll), new[] { typeof(NativeArray<JobHandle>) }) })
                {
                    var owners = Harmony.GetPatchInfo(method)?.Owners;
                    if (owners != null && owners.Count != 0)
                        throw new InvalidOperationException(method.Name + " patched by " + string.Join(", ", owners));
                }
                harmony = new Harmony(Owner);
                installing = true;
                harmony.Patch(update, transpiler: new HarmonyMethod(typeof(SkeletonBuffer), nameof(Rewrite)));
                return true;
            }
            catch (Exception ex)
            {
                entry?.Logger.Log("Skeleton reuse skipped: " + ex.Message);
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

        private static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        {
            // A subsequent Harmony owner rebuilding the function receives vanilla IL.
            if (!installing) return instructions;
            var code = instructions.ToList();
            if (!RewriteVerified(code, generator)) throw new InvalidOperationException("skeleton layout changed");
            return code;
        }

        internal static bool RewriteVerified(List<CodeInstruction> code, ILGenerator generator)
        {
            var jobs = typeof(NativeArray<JobHandle>);
            var storage = AccessTools.Field(typeof(SkeletonUpdateService), "m_JobHandles");
            var characters = AccessTools.Field(typeof(SkeletonUpdateService), "m_CharactersForUpdate");
            var length = AccessTools.PropertyGetter(jobs, "Length");
            var complete = AccessTools.DeclaredMethod(typeof(JobHandle), "CompleteAll", new[] { jobs });
            int read = code.FindIndex(c => c.Calls(length));
            int store = code.FindIndex(c => c.StoresField(storage));
            int wait = code.FindIndex(c => c.Calls(complete));
            if (read < 6 || store <= read + 5 || wait <= store + 2 ||
                code.Count(c => c.Calls(length)) != 1 || code.Count(c => c.Calls(complete)) != 1 ||
                code.Count(c => c.StoresField(storage)) != 1 ||
                !code[read - 4].Calls(AccessTools.PropertyGetter(jobs, "IsCreated")) ||
                !code[read - 1].LoadsField(storage, byAddress: true) ||
                !code[read + 2].LoadsField(characters) ||
                !code[read + 3].Calls(AccessTools.PropertyGetter(characters.FieldType, "Count")) ||
                code[read + 4].opcode != OpCodes.Beq_S || !(code[read + 4].operand is Label ready) ||
                !code[store - 3].LoadsConstant((int)Allocator.Persistent) ||
                !code[store - 2].LoadsConstant((int)NativeArrayOptions.ClearMemory) ||
                !code[store + 1].labels.Contains(ready) || code[store - 1].opcode != OpCodes.Newobj ||
                !code[wait - 1].LoadsField(storage)) return false;

            // Remember only a length in this invocation. The game owns every allocation and Dispose.
            var borrowed = generator.DeclareLocal(typeof(int));
            code.InsertRange(wait + 1, new[]
            {
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Ldfld, storage),
                new CodeInstruction(OpCodes.Ldloc, borrowed),
                new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(SkeletonBuffer), nameof(Reset)))
            });
            code.InsertRange(wait, new[]
            {
                new CodeInstruction(OpCodes.Ldloc, borrowed),
                new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(SkeletonBuffer), nameof(Active)))
            });
            code[read] = new CodeInstruction(OpCodes.Nop); // leave the array address on the stack
            code[read + 4].opcode = OpCodes.Brtrue;
            code.InsertRange(read + 4, new[]
            {
                new CodeInstruction(OpCodes.Ldloca, borrowed),
                new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(SkeletonBuffer), nameof(Keep)))
            });
            code.InsertRange(0, new[] { new CodeInstruction(OpCodes.Ldc_I4_0), new CodeInstruction(OpCodes.Stloc, borrowed) });
            return true;
        }

        internal static bool Keep(ref NativeArray<JobHandle> jobs, int requested, out int borrowed)
        {
            borrowed = 0;
            if (jobs.Length == requested) return true;
            if (!Enabled || !jobs.IsCreated || requested <= 0 || requested >= jobs.Length) return false;
            // A skeleton can disappear before its job is scheduled. Native resize would zero these slots.
            for (int i = 0; i < requested; i++) jobs[i] = default;
            borrowed = LastRequested = requested;
            LastCapacity = jobs.Length;
            Hits++;
            return true;
        }

        internal static NativeArray<JobHandle> Active(NativeArray<JobHandle> jobs, int borrowed) =>
            borrowed > 0 && jobs.IsCreated && borrowed < jobs.Length ? jobs.GetSubArray(0, borrowed) : jobs;

        internal static void Reset(NativeArray<JobHandle> jobs, int borrowed)
        {
            // A later full-size update, or the original method after disabling, can see every slot.
            if (borrowed <= 0 || !jobs.IsCreated || borrowed >= jobs.Length) return;
            for (int i = 0; i < jobs.Length; i++) jobs[i] = default;
        }
    }
}
