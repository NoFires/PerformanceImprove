using System;
using System.Collections;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using Kingmaker.EntitySystem.Persistence;
using UnityModManagerNet;

namespace PerformanceImprove.LoadCleanup
{
    /// <summary>
    /// Skips the blocking synchronous <see cref="GC.Collect()"/> call inside
    /// <c>SaveManager.&lt;SaveRoutine&gt;d__*</c> only at the verified yield immediately
    /// before collection. Patching MoveNext directly fails on its Unity internal calls.
    /// </summary>
    internal static class SaveGcSkip
    {
        internal const string Owner = "PerformanceImprove.LoadCleanup.SaveGcSkip";

        private static Harmony harmony;
        private static UnityModManager.ModEntry entry;
        private static bool installed;
        private static Type saveRoutineIteratorType;
        // In 2.7.0x, resuming from state 6 sets state -1 and immediately calls GC.Collect().
        private const int CollectResumeState = 6;
        private static FieldInfo saveState;
        private static bool tickPatched;
        private static bool gcPatched;

        [ThreadStatic]
        private static IEnumerator activeRoutine;

        internal static bool Enabled = false;
        internal static bool RuntimeOn = true;
        internal static long SkippedSaveGcs;
        internal static Exception LastError;
        internal static Type IteratorType => saveRoutineIteratorType;
        internal static bool HasPatch => installed && harmony != null && tickPatched && gcPatched;

        internal static bool ShouldSkipSaveGc(bool enabled, bool runtimeOn, bool inSaveRoutineTick) =>
            enabled && runtimeOn && inSaveRoutineTick;

        internal static bool IsSaveRoutineProcess(Type processType) =>
            processType != null && saveRoutineIteratorType != null && processType == saveRoutineIteratorType;

        internal static bool Initialize(UnityModManager.ModEntry modEntry, bool configuredEnabled)
        {
            entry = modEntry;
            Enabled = configuredEnabled;
            LastError = null;
            if (installed) return true;

            try
            {
                if (!WrathLifecycleFix.GameCompatibility.Matches(typeof(SaveManager).Assembly.Location))
                    throw new InvalidOperationException("Unsupported Assembly-CSharp version for save GC skip.");
                saveRoutineIteratorType = FindSaveRoutineIteratorType()
                    ?? throw new MissingMemberException(typeof(SaveManager).FullName, "<SaveRoutine>d__*");
                saveState = AccessTools.Field(saveRoutineIteratorType, "<>1__state");
                if (saveState?.FieldType != typeof(int))
                    throw new MissingFieldException(saveRoutineIteratorType.FullName, "<>1__state");

                Type loadingType = AccessTools.TypeByName("Kingmaker.EntitySystem.Persistence.LoadingProcess")
                    ?? throw new TypeLoadException("Kingmaker.EntitySystem.Persistence.LoadingProcess");
                if (AccessTools.Field(loadingType, "m_CurrentLoadingProcess")?.FieldType != typeof(IEnumerator))
                    throw new MissingFieldException(loadingType.FullName, "m_CurrentLoadingProcess");
                MethodInfo tick = AccessTools.Method(loadingType, "TickLoading", Type.EmptyTypes)
                    ?? throw new MissingMethodException(loadingType.FullName + ".TickLoading()");
                MethodInfo gcCollect = AccessTools.Method(typeof(GC), nameof(GC.Collect), Type.EmptyTypes)
                    ?? throw new MissingMethodException(typeof(GC).FullName, nameof(GC.Collect));

                tickPatched = false;
                gcPatched = false;
                harmony = new Harmony(Owner);
                harmony.Patch(
                    tick,
                    prefix: new HarmonyMethod(typeof(SaveGcSkip), nameof(TickPrefix)) { priority = Priority.Last },
                    finalizer: new HarmonyMethod(typeof(SaveGcSkip), nameof(TickFinalizer)) { priority = Priority.Last });
                tickPatched = true;

                harmony.Patch(
                    gcCollect,
                    prefix: new HarmonyMethod(typeof(SaveGcSkip), nameof(GcCollectPrefix)) { priority = Priority.First });
                gcPatched = true;

                installed = true;
                entry?.Logger?.Log("Save GC skip installed (enabled=" + Enabled + ", target=" + saveRoutineIteratorType.Name + ").");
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

        private static Type FindSaveRoutineIteratorType()
        {
            foreach (Type nested in typeof(SaveManager).GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (nested.Name.StartsWith("<SaveRoutine>", StringComparison.Ordinal) &&
                    typeof(IEnumerator).IsAssignableFrom(nested))
                {
                    return nested;
                }
            }
            return null;
        }

        private static void TickPrefix(IEnumerator ___m_CurrentLoadingProcess, out IEnumerator __state)
        {
            __state = activeRoutine;
            activeRoutine = null;
            if (!ShouldSkipSaveGc(Enabled, RuntimeOn, IsSaveRoutineProcess(___m_CurrentLoadingProcess?.GetType()))) return;

            try
            {
                if ((int)saveState.GetValue(___m_CurrentLoadingProcess) == CollectResumeState)
                    activeRoutine = ___m_CurrentLoadingProcess;
            }
            catch (Exception ex)
            {
                LastError = ex;
            }
        }

        private static void TickFinalizer(IEnumerator __state)
        {
            activeRoutine = __state;
        }

        private static bool GcCollectPrefix()
        {
            if (activeRoutine == null) return true;
            try
            {
                if ((int)saveState.GetValue(activeRoutine) != -1) return true;
                activeRoutine = null;
                if (!Enabled || !RuntimeOn) return true;
                Main.SafeReadMemoryMb(out long reservedMb, out long monoMb);
                if (!Main.HasMemoryHeadroom(reservedMb, monoMb) ||
                    (Main.MonitorGrowth && BackgroundBudget.UnderPressure(refresh: true))) return true;
                Interlocked.Increment(ref SkippedSaveGcs);
                return false;
            }
            catch (Exception ex)
            {
                LastError = ex;
                return true;
            }
        }

        internal static bool Configure(bool value)
        {
            Enabled = value;
            return true;
        }

        internal static bool Toggle(bool runtimeOn)
        {
            RuntimeOn = runtimeOn;
            return true;
        }

        internal static void Unload()
        {
            installed = false;
            tickPatched = false;
            gcPatched = false;
            activeRoutine = null;
            saveRoutineIteratorType = null;
            saveState = null;
            try { harmony?.UnpatchAll(Owner); } catch { }
            harmony = null;
        }
    }
}
