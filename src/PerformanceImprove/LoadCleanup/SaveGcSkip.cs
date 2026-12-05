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
    /// <c>SaveManager.&lt;SaveRoutine&gt;d__*</c> during manual/auto saves by tracking
    /// <c>LoadingProcess.TickLoading</c> on the main thread, so background save
    /// preparation does not stall the frame.
    /// </summary>
    internal static class SaveGcSkip
    {
        internal const string Owner = "PerformanceImprove.LoadCleanup.SaveGcSkip";

        private static Harmony harmony;
        private static UnityModManager.ModEntry entry;
        private static bool installed;
        private static Type saveRoutineIteratorType;
        private static FieldInfo loadingCurrentField;
        private static bool tickPatched;
        private static bool gcPatched;

        [ThreadStatic]
        private static object activeLoadingProcess;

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
                saveRoutineIteratorType = FindSaveRoutineIteratorType()
                    ?? throw new MissingMemberException(typeof(SaveManager).FullName, "<SaveRoutine>d__*");

                Type loadingType = AccessTools.TypeByName("Kingmaker.EntitySystem.Persistence.LoadingProcess")
                    ?? throw new TypeLoadException("Kingmaker.EntitySystem.Persistence.LoadingProcess");
                loadingCurrentField = AccessTools.Field(loadingType, "m_CurrentLoadingProcess")
                    ?? throw new MissingFieldException(loadingType.FullName, "m_CurrentLoadingProcess");
                MethodInfo tick = AccessTools.Method(loadingType, "TickLoading", Type.EmptyTypes)
                    ?? throw new MissingMethodException(loadingType.FullName + ".TickLoading()");
                MethodInfo gcCollect = AccessTools.Method(typeof(GC), nameof(GC.Collect), Type.EmptyTypes)
                    ?? throw new MissingMethodException(typeof(GC).FullName, nameof(GC.Collect));

                tickPatched = false;
                gcPatched = false;
                harmony = new Harmony(Owner);
                harmony.Patch(
                    tick,
                    prefix: new HarmonyMethod(typeof(SaveGcSkip), nameof(TickPrefix)) { priority = Priority.First },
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

        private static void TickPrefix(object __instance, out object __state)
        {
            __state = activeLoadingProcess;
            if (!Enabled || !RuntimeOn || __instance == null || loadingCurrentField == null) return;

            try
            {
                object current = loadingCurrentField.GetValue(__instance);
                if (current != null && IsSaveRoutineProcess(current.GetType()))
                    activeLoadingProcess = __instance;
            }
            catch (Exception ex)
            {
                LastError = ex;
            }
        }

        private static void TickFinalizer(object __state)
        {
            activeLoadingProcess = __state;
        }

        private static bool IsCurrentProcessSaveRoutine(object lp)
        {
            if (lp == null || loadingCurrentField == null) return false;
            try
            {
                object current = loadingCurrentField.GetValue(lp);
                return current != null && IsSaveRoutineProcess(current.GetType());
            }
            catch (Exception ex)
            {
                LastError = ex;
                return false;
            }
        }

        private static bool GcCollectPrefix()
        {
            object lp = activeLoadingProcess;
            if (lp == null) return true;
            if (!ShouldSkipSaveGc(Enabled, RuntimeOn, IsCurrentProcessSaveRoutine(lp)))
                return true;

            Interlocked.Increment(ref SkippedSaveGcs);
            return false;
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
            activeLoadingProcess = null;
            saveRoutineIteratorType = null;
            loadingCurrentField = null;
            try { harmony?.UnpatchAll(Owner); } catch { }
            harmony = null;
        }
    }
}
