using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading.Tasks;
using HarmonyLib;
using Kingmaker.EntitySystem.Persistence;
using PerformanceImprove.Diagnostics;
using UnityModManagerNet;
using WrathLifecycleFix;

namespace PerformanceImprove.LoadCleanup
{
    internal static class LoadWait
    {
        internal const string Owner = "PerformanceImprove.LoadCleanup.LoadWait";
        private const int Waiting = 2;
        private static Harmony harmony;
        private static MethodInfo tick;
        private static Type iterator;
        private static AccessTools.FieldRef<object, int> readState;
        private static AccessTools.FieldRef<object, Task> readTask;
        private static bool? compatible;
        internal static long DeferredFrames { get; private set; }
        internal static bool Active => harmony != null && compatible != false;

        internal static bool Install(UnityModManager.ModEntry entry)
        {
            if (harmony != null) return true;
            try
            {
                if (!GameCompatibility.Matches(typeof(SaveManager).Assembly.Location))
                    throw new InvalidOperationException("Unsupported game build");
                var routine = AccessTools.DeclaredMethod(typeof(SaveManager), nameof(SaveManager.LoadRoutine));
                var step = AccessTools.EnumeratorMoveNext(routine) ?? throw new MissingMethodException("LoadRoutine.MoveNext");
                iterator = step.DeclaringType;
                var state = AccessTools.Field(iterator, "<>1__state");
                var task = AccessTools.Field(iterator, "<task>5__7");
                tick = AccessTools.DeclaredMethod(typeof(LoadingProcess), nameof(LoadingProcess.TickLoading), Type.EmptyTypes);
                if (Harmony.GetPatchInfo(step)?.Owners.Count > 0 || !KnownOwners())
                    throw new InvalidOperationException("Other loading patches detected");
                if (AccessTools.Field(typeof(LoadingProcess), "m_CurrentLoadingProcess")?.FieldType != typeof(IEnumerator) ||
                    !VerifiedWait(PatchProcessor.GetOriginalInstructions(step).ToList(), state, task))
                    throw new InvalidOperationException("LoadRoutine wait layout changed");
                readState = AccessTools.FieldRefAccess<object, int>(state);
                readTask = AccessTools.FieldRefAccess<object, Task>(task);
                harmony = new Harmony(Owner);
                harmony.Patch(tick,
                    prefix: new HarmonyMethod(typeof(LoadWait), nameof(TickPrefix)) { priority = Priority.Last, after = new[] { SaveGcSkip.Owner } },
                    transpiler: new HarmonyMethod(typeof(LoadWait), nameof(InvalidateOwners)));
                return true;
            }
            catch (Exception ex)
            {
                entry?.Logger?.Log("Load wait skipped: " + ex.Message);
                Unload();
                return false;
            }
        }

        internal static bool Unload()
        {
            harmony?.UnpatchAll(Owner);
            harmony = null;
            return true;
        }

        private static bool KnownOwners() => Harmony.GetPatchInfo(tick)?.Owners.All(id =>
            id == Owner || id == SaveGcSkip.Owner || id == TextureBurst.Owner || id == ProbeHost.HarmonyId) != false;

        // Harmony rebuilds the method when patches change. Recheck owners on the next wait, not every frame.
        private static IEnumerable<CodeInstruction> InvalidateOwners(IEnumerable<CodeInstruction> instructions)
        {
            compatible = null;
            return instructions;
        }

        // The original MoveNext cannot be patched by this Harmony build. Resume it unchanged on
        // every terminal status so its Task.Wait, exception handling and finally blocks still run.
        internal static bool TickPrefix(IEnumerator ___m_CurrentLoadingProcess)
        {
            var process = ___m_CurrentLoadingProcess;
            if (harmony == null || process?.GetType() != iterator || compatible == false) return true;
            try
            {
                if (readState(process) != Waiting || readTask(process)?.IsCompleted != false) return true;
                if (!(compatible ??= KnownOwners())) return true;
                DeferredFrames++;
                return false;
            }
            catch
            {
                compatible = false;
                return true;
            }
        }

        internal static bool VerifiedWait(List<CodeInstruction> code, FieldInfo state, FieldInfo task)
        {
            var wait = typeof(Task).GetMethod(nameof(Task.Wait), new[] { typeof(int) });
            int call = code.FindIndex(c => c.Calls(wait));
            return state?.FieldType == typeof(int) && task?.FieldType == typeof(Task) &&
                call >= 11 && call + 7 < code.Count && code.Count(c => c.Calls(wait)) == 1 &&
                code[call - 11].LoadsConstant(Waiting) && code[call - 10].StoresField(state) &&
                code[call - 2].LoadsField(task) && code[call - 1].LoadsConstant(100) && code[call + 1].opcode == OpCodes.Pop &&
                code[call + 6].LoadsField(task) && code[call + 7].Calls(AccessTools.PropertyGetter(typeof(Task), nameof(Task.IsCompleted)));
        }
    }
}
