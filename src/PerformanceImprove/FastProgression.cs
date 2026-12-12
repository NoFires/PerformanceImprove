using System;
using System.Threading;
using HarmonyLib;
using Kingmaker.UI.MVVM._VM.ServiceWindows.CharacterInfo.Sections.Progression.Main;
using Kingmaker.UnitLogic;
using UniRx;

namespace PerformanceImprove
{
    internal static class FastProgression
    {
        internal const string Owner = "PerformanceImprove.FastProgression";
        private static Harmony harmony;
        private static bool enabled;
        internal static long Skipped;

        internal static bool Install()
        {
            if (harmony != null) return Toggle(true);
            Type type = typeof(UnitProgressionVM);
            if (!WrathLifecycleFix.GameCompatibility.Matches(type.Assembly.Location)) return false;
            var ctor = AccessTools.Constructor(type, new[] { typeof(IReadOnlyReactiveProperty<UnitDescriptor>) });
            var refresh = AccessTools.DeclaredMethod(type, "RefreshData", Type.EmptyTypes);
            if (ctor == null || refresh == null) return false;
            harmony = new Harmony(Owner);
            try
            {
                harmony.Patch(ctor, postfix: new HarmonyMethod(typeof(FastProgression), nameof(Created)) { priority = Priority.First });
                harmony.Patch(refresh, prefix: new HarmonyMethod(typeof(FastProgression), nameof(BeforeRefresh)));
                return Toggle(true);
            }
            catch { Unload(); throw; }
        }

        // The base constructor subscribes synchronously before the level rows exist.
        // m_JustGotClass then issues the complete refresh after those rows are ready.
        private static bool BeforeRefresh(UnitProgressionVM __instance)
        {
            if (!enabled || __instance.CurrentLevel != null || __instance.GetType() != typeof(UnitProgressionVM)) return true;
            Interlocked.Increment(ref Skipped);
            return false;
        }

        private static void Created(UnitProgressionVM __instance)
        {
            if (enabled && __instance.GetType() == typeof(UnitProgressionVM) &&
                __instance.CurrentLevel is ReadOnlyReactiveProperty<int> level &&
                ReferenceEquals(level, __instance.LevelProgressionVM?.CurrentLevel))
                __instance.OnDispose += level.Dispose;
        }

        internal static bool Toggle(bool value) { enabled = value; return true; }
        internal static bool Unload()
        {
            enabled = false;
            harmony?.UnpatchAll(Owner);
            harmony = null;
            return true;
        }
    }
}
