using System;
using System.Collections.Generic;
using System.Reflection;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.UnitLogic;

namespace WrathDeferredNpcViews
{
    internal static class NpcDiagnostics
    {
        private static readonly (string Blueprint, int Level, string State, string Reason)[] recent =
            new (string, int, string, string)[16];
        // The public getter initializes both level caches during construction.
        private static readonly FieldInfo cachedLevel = typeof(UnitProgressionData).GetField("m_CharacterLevel",
            BindingFlags.NonPublic | BindingFlags.Instance);
        private static int head, count;
        private static bool enabled;
        internal static Action<List<(string Blueprint, int Level, string State, string Reason)>> AppendLevels { get; set; }

        internal static bool Enabled
        {
            get => enabled;
            set
            {
                if (enabled && !value)
                {
                    Array.Clear(recent, 0, recent.Length);
                    head = count = 0;
                }
                enabled = value;
            }
        }

        internal static (string Blueprint, int Level, string State, string Reason) Describe(
            UnitEntityData unit, string state, string reason)
        {
            try
            {
                var descriptor = unit?.Descriptor;
                var bp = descriptor?.OriginalBlueprint ?? descriptor?.Blueprint;
                string name = string.IsNullOrEmpty(bp?.name) ? bp?.AssetGuid.ToString() ?? "?" : bp.name;
                int level = descriptor?.Progression != null && cachedLevel?.GetValue(descriptor.Progression) is int value ? value : -1;
                return (name, level, state, reason);
            }
            catch { return ("?", -1, state, reason); }
        }

        internal static void Record(UnitEntityData unit, string state, string reason)
        {
            if (!enabled) return;
            recent[head] = Describe(unit, state, reason);
            head = (head + 1) % recent.Length;
            if (count < recent.Length) count++;
        }

        internal static (string Blueprint, int Level, string State, string Reason)[] Recent()
        {
            var result = new (string, int, string, string)[count];
            for (int i = 0; i < count; i++)
                result[i] = recent[(head + recent.Length - 1 - i) % recent.Length];
            return result;
        }

        internal static (string Blueprint, int Level, string State, string Reason)[] Pending()
        {
            if (!enabled) return Array.Empty<(string, int, string, string)>();
            var result = new List<(string, int, string, string)>();
            Main.AppendPending(result);
            AppendLevels?.Invoke(result);
            return result.ToArray();
        }
    }
}
