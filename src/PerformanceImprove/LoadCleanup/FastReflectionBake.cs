using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;
using UnityModManagerNet;

namespace PerformanceImprove.LoadCleanup
{
    /// <summary>
    /// Accelerates scene ReflectionProbe baking during loading screens by switching loading-time
    /// probes from <see cref="ReflectionProbeTimeSlicingMode.IndividualFaces"/> (~8 VSync frames per
    /// probe) to <see cref="ReflectionProbeTimeSlicingMode.AllFacesAtOnce"/> and temporarily
    /// uncapping <see cref="QualitySettings.vSyncCount"/> while probes are actively baking.
    /// Visual output is unchanged; original VSync is restored on completion, disable, dispose, or
    /// after a 15-second watchdog.
    /// </summary>
    internal static class FastReflectionBake
    {
        internal const string Owner = "PerformanceImprove.LoadCleanup.ReflectionBake";
        private const int WatchdogSeconds = 15;

        private static Harmony harmony;
        private static UnityModManager.ModEntry entry;
        private static bool installed;
        private static bool ctorRewritten;

        private static FieldInfo loadingInstanceField;
        private static FieldInfo reflectionProbesField;
        private static FieldInfo bakingProbesField;

        private static bool vsyncOverridden;
        private static int savedVSync;
        private static object trackedController;
        private static long watchdogDeadlineTicks;

        internal static bool Enabled = false;
        internal static bool RuntimeOn = true;
        internal static long AcceleratedBakes;
        internal static long VSyncUncaps;
        internal static long VSyncRestores;
        internal static Exception LastError;
        internal static bool HasPatch => installed && ctorRewritten;
        internal static bool IsVSyncOverridden => vsyncOverridden;

        internal static ReflectionProbeTimeSlicingMode SelectTimeSlicingMode(bool enabled, bool runtimeOn, bool loading) =>
            (enabled && runtimeOn && loading)
                ? ReflectionProbeTimeSlicingMode.AllFacesAtOnce
                : ReflectionProbeTimeSlicingMode.IndividualFaces;

        internal static ReflectionProbeTimeSlicingMode SelectTimeSlicingModeLive() =>
            SelectTimeSlicingMode(Enabled, RuntimeOn, IsLoadingNow());

        internal static bool ShouldUncapVSync(
            bool enabled,
            bool runtimeOn,
            bool loading,
            bool realtimeProbesEnabled,
            int currentVSyncCount,
            bool alreadyOverridden) =>
            enabled && runtimeOn && loading && realtimeProbesEnabled && currentVSyncCount > 0 && !alreadyOverridden;

        private static bool LoadsOne(CodeInstruction ins)
        {
            if (ins == null) return false;
            if (ins.opcode == OpCodes.Ldc_I4_1) return true;
            if ((ins.opcode == OpCodes.Ldc_I4_S || ins.opcode == OpCodes.Ldc_I4) && ins.operand != null)
            {
                try { return Convert.ToInt32(ins.operand) == 1; }
                catch { return false; }
            }
            return false;
        }

        internal static IEnumerable<CodeInstruction> RewriteCtorIl(
            IEnumerable<CodeInstruction> input,
            MethodInfo setter,
            MethodInfo selector,
            out bool rewritten)
        {
            var list = new List<CodeInstruction>(input);
            rewritten = false;
            if (setter == null || selector == null) return list;

            int matchIndex = -1;
            int count = 0;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].Calls(setter))
                {
                    matchIndex = i;
                    count++;
                }
            }

            if (count != 1 || matchIndex <= 0) return list;

            CodeInstruction load = list[matchIndex - 1];
            if (!LoadsOne(load)) return list;

            load.opcode = OpCodes.Call;
            load.operand = selector;
            rewritten = true;
            return list;
        }

        internal static bool Initialize(UnityModManager.ModEntry modEntry, bool configuredEnabled)
        {
            entry = modEntry;
            Enabled = configuredEnabled;
            LastError = null;
            if (installed) return true;

            try
            {
                Type lightType = AccessTools.TypeByName("Kingmaker.Visual.DayNightCycle.LightController");
                if (lightType == null)
                    throw new TypeLoadException("Kingmaker.Visual.DayNightCycle.LightController");

                Type bakingProbeType = lightType.GetNestedType("BakingProbe", BindingFlags.NonPublic | BindingFlags.Public);
                if (bakingProbeType == null)
                    throw new TypeLoadException("Kingmaker.Visual.DayNightCycle.LightController+BakingProbe");

                ConstructorInfo bakingCtor = AccessTools.Constructor(bakingProbeType, new[] { typeof(ReflectionProbe) });
                if (bakingCtor == null)
                    throw new MissingMethodException(bakingProbeType.FullName, ".ctor(ReflectionProbe)");

                MethodInfo bake = AccessTools.DeclaredMethod(lightType, "BakeReflectionProbes", Type.EmptyTypes);
                MethodInfo update = AccessTools.DeclaredMethod(lightType, "Update", Type.EmptyTypes);
                MethodInfo onDisabled = AccessTools.DeclaredMethod(lightType, "OnDisabled", Type.EmptyTypes);
                reflectionProbesField = AccessTools.Field(lightType, "m_ReflectionProbes");
                bakingProbesField = AccessTools.Field(lightType, "m_BakingProbes");

                if (bake == null || update == null || onDisabled == null ||
                    reflectionProbesField == null || bakingProbesField == null)
                    throw new MissingMemberException("Kingmaker.Visual.DayNightCycle.LightController", "BakeReflectionProbes/Update/OnDisabled/fields");

                Type loadingType = AccessTools.TypeByName("Kingmaker.EntitySystem.Persistence.LoadingProcess");
                loadingInstanceField = loadingType == null ? null : AccessTools.Field(loadingType, "s_Instance");
                if (loadingInstanceField == null)
                    throw new MissingFieldException("Kingmaker.EntitySystem.Persistence.LoadingProcess", "s_Instance");

                MethodInfo disposeState = AccessTools.DeclaredMethod(typeof(Kingmaker.Game), "DisposeState", Type.EmptyTypes);

                ctorRewritten = false;
                harmony = new Harmony(Owner);

                // Patch BakingProbe..ctor BEFORE BakeReflectionProbes so any re-JIT of BakeReflectionProbes
                // sees the detoured constructor rather than inlining the original IndividualFaces constant.
                harmony.Patch(bakingCtor, transpiler: new HarmonyMethod(typeof(FastReflectionBake), nameof(CtorTranspiler)));
                if (!ctorRewritten)
                    throw new InvalidOperationException("LightController+BakingProbe ctor IL did not match expected IndividualFaces pattern.");

                harmony.Patch(bake,
                    prefix: new HarmonyMethod(typeof(FastReflectionBake), nameof(BakePrefix)) { priority = Priority.First },
                    postfix: new HarmonyMethod(typeof(FastReflectionBake), nameof(BakePostfix)) { priority = Priority.First });
                harmony.Patch(update, postfix: new HarmonyMethod(typeof(FastReflectionBake), nameof(UpdatePostfix)));
                harmony.Patch(onDisabled, postfix: new HarmonyMethod(typeof(FastReflectionBake), nameof(OnControllerDisabledPostfix)));
                if (disposeState != null)
                    harmony.Patch(disposeState, prefix: new HarmonyMethod(typeof(FastReflectionBake), nameof(DisposeStatePrefix)));

                installed = true;
                entry?.Logger?.Log("Loading-time ReflectionProbe acceleration installed (enabled=" + Enabled + ").");
                return true;
            }
            catch (Exception ex)
            {
                LastError = ex;
                entry?.Logger?.LogException(ex);
                Unload();
                return false;
            }
        }

        internal static bool Configure(bool value)
        {
            Enabled = value;
            if (!value) RestoreVSync("disabled");
            return true;
        }

        internal static bool Toggle(bool runtimeOn)
        {
            RuntimeOn = runtimeOn;
            if (!runtimeOn) RestoreVSync("toggled_off");
            return true;
        }

        internal static void Unload()
        {
            RestoreVSync("unload");
            installed = false;
            ctorRewritten = false;
            try { harmony?.UnpatchAll(Owner); } catch { }
            harmony = null;
            loadingInstanceField = null;
            reflectionProbesField = null;
            bakingProbesField = null;
        }

        internal static void Tick()
        {
            if (!vsyncOverridden) return;
            try
            {
                if (!Enabled || !RuntimeOn)
                {
                    RestoreVSync("disabled");
                    return;
                }
                if (trackedController == null || (trackedController is UnityEngine.Object unityObj && unityObj == null))
                {
                    RestoreVSync("controller_gone");
                    return;
                }
                ICollection baking = bakingProbesField?.GetValue(trackedController) as ICollection;
                if (baking == null || baking.Count == 0)
                {
                    RestoreVSync("tick_completed");
                    return;
                }
                if (Stopwatch.GetTimestamp() >= watchdogDeadlineTicks)
                {
                    RestoreVSync("watchdog");
                }
            }
            catch
            {
                RestoreVSync("tick_error");
            }
        }

        private static IEnumerable<CodeInstruction> CtorTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            MethodInfo setter = AccessTools.PropertySetter(typeof(ReflectionProbe), nameof(ReflectionProbe.timeSlicingMode));
            MethodInfo selector = AccessTools.Method(typeof(FastReflectionBake), nameof(SelectTimeSlicingModeLive), Type.EmptyTypes);
            IEnumerable<CodeInstruction> result = RewriteCtorIl(instructions, setter, selector, out ctorRewritten);
            if (!ctorRewritten)
                entry?.Logger?.Log("FastReflectionBake: BakingProbe ctor shape mismatch; keeping original IL.");
            return result;
        }

        private static bool IsLoadingNow()
        {
            try
            {
                var lp = loadingInstanceField?.GetValue(null) as Kingmaker.EntitySystem.Persistence.LoadingProcess;
                return lp != null && lp.IsLoadingInProcess;
            }
            catch
            {
                return false;
            }
        }

        private static void BakePrefix(object __instance)
        {
            if (__instance == null) return;
            try
            {
                if (!ShouldUncapVSync(
                        Enabled,
                        RuntimeOn,
                        IsLoadingNow(),
                        QualitySettings.realtimeReflectionProbes,
                        QualitySettings.vSyncCount,
                        vsyncOverridden))
                    return;

                IList probes = reflectionProbesField?.GetValue(__instance) as IList;
                if (probes == null || probes.Count == 0) return;

                savedVSync = QualitySettings.vSyncCount;
                QualitySettings.vSyncCount = 0;
                vsyncOverridden = true;
                trackedController = __instance;
                watchdogDeadlineTicks = Stopwatch.GetTimestamp() + (long)WatchdogSeconds * Stopwatch.Frequency;
                VSyncUncaps++;
            }
            catch (Exception ex)
            {
                LastError = ex;
                RestoreVSync("prefix_error");
            }
        }

        private static void BakePostfix(object __instance)
        {
            if (__instance == null) return;
            try
            {
                ICollection baking = bakingProbesField?.GetValue(__instance) as ICollection;
                int count = baking?.Count ?? 0;
                if (count > 0)
                {
                    if (Enabled && RuntimeOn && IsLoadingNow())
                        AcceleratedBakes++;
                    if (vsyncOverridden && trackedController == null)
                        trackedController = __instance;
                }
                else if (vsyncOverridden && ReferenceEquals(trackedController, __instance))
                {
                    RestoreVSync("empty_bake");
                }
            }
            catch
            {
                if (vsyncOverridden) RestoreVSync("postfix_error");
            }
        }

        private static void UpdatePostfix(object __instance)
        {
            if (!vsyncOverridden || !ReferenceEquals(trackedController, __instance)) return;
            try
            {
                ICollection baking = bakingProbesField?.GetValue(__instance) as ICollection;
                if (baking == null || baking.Count == 0)
                    RestoreVSync("completed");
            }
            catch
            {
                RestoreVSync("update_error");
            }
        }

        private static void OnControllerDisabledPostfix(object __instance)
        {
            if (vsyncOverridden && ReferenceEquals(trackedController, __instance))
                RestoreVSync("controller_disabled");
        }

        private static void DisposeStatePrefix()
        {
            if (vsyncOverridden) RestoreVSync("dispose_state");
        }

        private static void RestoreVSync(string reason)
        {
            if (!vsyncOverridden) return;
            try
            {
                WriteVSyncCount(savedVSync);
            }
            catch (Exception ex)
            {
                LastError = ex;
            }
            finally
            {
                vsyncOverridden = false;
                trackedController = null;
                watchdogDeadlineTicks = 0;
                VSyncRestores++;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteVSyncCount(int value)
        {
            QualitySettings.vSyncCount = value;
        }
    }
}
