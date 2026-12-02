using System;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using Kingmaker.Blueprints.Items.Ecnchantments;
using UnityModManagerNet;

namespace PerformanceImprove.LoadCleanup
{
    /// <summary>
    /// Old saves can contain item enchantments that are removed or replaced by the current build.
    /// During load, ItemEntity.ApplyEnchantments removes such a fact before its context is active;
    /// AddFactContextActions.OnDispose then calls the explicit IFactContextOwner.RunActionInContext,
    /// which throws "You can't RunActionInContext while ItemEnchantment is not active" and aborts the
    /// whole load (2026-10-31: SaveManager.LoadRoutine -> Player.OnTurnOn -> ItemEntity.ApplyEnchantments).
    /// The enchantment is being removed anyway, so skipping its on-dispose actions when the context is
    /// null keeps the load going; normal (active) enchantments never take this branch.
    /// </summary>
    internal static class LegacyEnchantmentTolerance
    {
        internal const string Owner = "PerformanceImprove.LoadCleanup.LegacyEnchantment";

        private static Harmony harmony;
        private static UnityModManager.ModEntry entry;
        private static bool installed;
        private static MethodInfo targetMethod;
        private static FieldInfo currentContext;

        internal static bool Enabled = false;
        internal static bool RuntimeOn = true;
        internal static long Suppressed;
        internal static Exception LastError;

        internal static MethodInfo TargetMethod => targetMethod;
        internal static bool HasPatch
        {
            get
            {
                if (targetMethod == null) return false;
                HarmonyLib.Patches info = Harmony.GetPatchInfo(targetMethod);
                if (info == null) return false;
                foreach (Patch patch in info.Prefixes)
                    if (patch.owner == Owner) return true;
                return false;
            }
        }

        internal static bool ShouldSuppress(bool enabled, bool runtimeOn, object currentContext)
        {
            return enabled && runtimeOn && currentContext == null;
        }

        internal static bool Initialize(UnityModManager.ModEntry modEntry, bool enabled)
        {
            entry = modEntry;
            Enabled = enabled;
            if (installed) return true;
            try
            {
                MethodInfo target = FindRunActionInContext();
                if (target == null)
                    throw new MissingMethodException("ItemEnchantment.IFactContextOwner.RunActionInContext");
                currentContext = AccessTools.Field(typeof(ItemEnchantment), "m_CurrentContext");
                if (currentContext == null)
                    throw new MissingFieldException(typeof(ItemEnchantment).FullName, "m_CurrentContext");
                targetMethod = target;
                harmony = new Harmony(Owner);
                harmony.Patch(target, prefix: new HarmonyMethod(typeof(LegacyEnchantmentTolerance), nameof(Prefix)));
                installed = true;
                entry?.Logger.Log("Legacy enchantment tolerance installed: inactive enchantment dispose actions are skipped instead of aborting a save load (enabled=" + Enabled + ").");
                return true;
            }
            catch (Exception ex)
            {
                LastError = ex;
                entry?.Logger.LogException(ex);
                harmony?.UnpatchAll(Owner);
                harmony = null;
                targetMethod = null;
                installed = false;
                return false;
            }
        }

        private static MethodInfo FindRunActionInContext()
        {
            foreach (MethodInfo method in typeof(ItemEnchantment).GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (method.Name.EndsWith(".RunActionInContext", StringComparison.Ordinal))
                    return method;
            }
            return null;
        }

        internal static bool Configure(bool enabled)
        {
            Enabled = enabled;
            return true;
        }

        internal static void Unload()
        {
            Suppressed = 0;
            harmony?.UnpatchAll(Owner);
            harmony = null;
            targetMethod = null;
            installed = false;
        }

        private static bool Prefix(ItemEnchantment __instance)
        {
            if (!Enabled || !RuntimeOn || __instance == null) return true;
            try
            {
                if (!ShouldSuppress(Enabled, RuntimeOn, currentContext.GetValue(__instance))) return true;
                long hits = Interlocked.Increment(ref Suppressed);
                if (hits == 1 || hits % 50 == 0)
                {
                    try
                    {
                        entry?.Logger.Log("Legacy enchantment tolerance: skipped inactive RunActionInContext ("
                            + (__instance.Blueprint?.name ?? "unknown") + ", total " + hits + ").");
                    }
                    catch { }
                }
                return false;
            }
            catch
            {
                return true;
            }
        }
    }
}
