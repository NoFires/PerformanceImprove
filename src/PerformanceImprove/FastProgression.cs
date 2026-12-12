using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Kingmaker.Blueprints.Classes;
using Kingmaker.Blueprints.Classes.Spells;
using Kingmaker.Localization;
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
        internal static long ReusedRows;

        private sealed class Row
        {
            internal ClassData Data;
            internal ClassProgressionVM View;
            internal BlueprintArchetype[] Archetypes;
            internal BlueprintSpellbook Spellbook;
            internal int Level;

            internal bool Matches(ClassData data) => ReferenceEquals(Data, data) && Level == data.Level &&
                !View.IsDisposed && View.Level.Value == Level && Spellbook == data.Spellbook &&
                Archetypes.SequenceEqual(data.Archetypes);
        }

        private sealed class Rows
        {
            internal List<(object Source, int Level, object Detail)> Inputs;
            internal readonly List<Row> Items = new List<Row>();
        }

        private static ConditionalWeakTable<UnitProgressionVM, Rows> panels = new ConditionalWeakTable<UnitProgressionVM, Rows>();
        [ThreadStatic] private static Refresh active;

        private sealed class Refresh
        {
            internal Refresh Previous;
            internal UnitProgressionVM Panel;
            internal Rows Next;
            internal List<Row> Retained;
        }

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
                harmony.Patch(refresh, prefix: new HarmonyMethod(typeof(FastProgression), nameof(BeforeRefresh)),
                    transpiler: new HarmonyMethod(typeof(FastProgression), nameof(Rewrite)),
                    finalizer: new HarmonyMethod(typeof(FastProgression), nameof(Finish)));
                return Toggle(true);
            }
            catch { Unload(); throw; }
        }

        // The base constructor subscribes synchronously before the level rows exist.
        // m_JustGotClass then issues the complete refresh after those rows are ready.
        private static bool BeforeRefresh(UnitProgressionVM __instance, out Refresh __state)
        {
            __state = null;
            bool supported = enabled && __instance.GetType() == typeof(UnitProgressionVM);
            if (supported || active != null)
                active = __state = new Refresh { Previous = active, Panel = supported ? __instance : null };
            if (!supported || __instance.CurrentLevel != null) return true;
            Interlocked.Increment(ref Skipped);
            return false;
        }

        // Leave the game's ordering, first-level difference constructor, shared progressions and feats intact.
        internal static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var forEach = AccessTools.Method(typeof(List<ClassProgressionVM>), "ForEach");
            var ctor = AccessTools.Constructor(typeof(ClassProgressionVM), new[] { typeof(UnitDescriptor), typeof(ClassData) });
            var dispose = code.FindAll(i => i.Calls(forEach));
            var build = code.FindAll(i => i.opcode == OpCodes.Newobj && Equals(i.operand, ctor));
            if (dispose.Count != 1 || build.Count != 2 || code.IndexOf(dispose[0]) >= code.IndexOf(build[0])) return code;
            foreach (var call in dispose.Concat(build))
                code[code.IndexOf(call)] = new CodeInstruction(call)
                {
                    opcode = OpCodes.Call,
                    operand = AccessTools.Method(typeof(FastProgression), call == dispose[0] ? nameof(Prepare) : nameof(CreateRow))
                };
            return code;
        }

        // Retain exact references and values, including selections replaced in place at the same level.
        private static List<(object, int, object)> Inputs(UnitDescriptor unit)
        {
            var data = unit.Progression;
            var features = data.Features.Enumerable;
            var inputs = new List<(object, int, object)>(features.Count * 2 + 16)
            {
                (unit, data.CharacterLevel, data.Race),
                (data, data.MythicLevel, LocalizationManager.CurrentPack)
            };
            // IsShared depends on membership of every class, even at an unchanged total level.
            foreach (var cls in data.Classes)
                inputs.Add((cls, (int)cls.CharacterClass.GetHitDie(unit), cls.CharacterClass));
            foreach (var feature in features)
            {
                inputs.Add((feature, feature.Rank, feature.Param));
                inputs.Add((feature.Source?.Blueprint, feature.SourceLevel, feature.Hidden ? null : feature.Blueprint));
            }
            foreach (var pair in data.GetAllProgressions)
                inputs.Add((pair.Value, pair.Value.Level, pair.Value.LevelEntries));
            foreach (var pair in data.Selections)
            {
                inputs.Add((pair.Key, pair.Value.SelectionsByLevel.Count, pair.Value));
                foreach (var level in pair.Value.SelectionsByLevel)
                    foreach (var feature in level.Value) inputs.Add((pair.Key, level.Key, feature));
            }
            return inputs;
        }

        private static void Prepare(List<ClassProgressionVM> views, Action<ClassProgressionVM> dispose)
        {
            var frame = active;
            var unit = frame?.Panel?.Unit?.Value;
            if (unit == null || !ReferenceEquals(frame.Panel.ClassProgressionVms, views))
            {
                views.ForEach(dispose);
                return;
            }
            try
            {
                frame.Next = new Rows { Inputs = Inputs(unit) };
                if (panels.TryGetValue(frame.Panel, out var last) && last.Inputs.SequenceEqual(frame.Next.Inputs))
                    frame.Retained = last.Items.FindAll(row => views.Contains(row.View));
            }
            catch
            {
                frame.Next = null;
                frame.Retained = null;
            }
            panels.Remove(frame.Panel);
            foreach (var view in views)
                if (frame.Retained?.Exists(row => ReferenceEquals(view, row.View)) != true) dispose(view);
        }

        private static ClassProgressionVM CreateRow(UnitDescriptor unit, ClassData data)
        {
            var frame = active;
            if (frame?.Next == null || !ReferenceEquals(frame.Panel.Unit.Value, unit) || data.CharacterClass.IsMythic)
                return new ClassProgressionVM(unit, data);
            var match = frame.Retained?.Find(row => row.Matches(data));
            if (match != null)
            {
                frame.Retained.Remove(match);
                frame.Next.Items.Add(match);
                Interlocked.Increment(ref ReusedRows);
                return match.View;
            }
            var view = new ClassProgressionVM(unit, data);
            frame.Next.Items.Add(new Row { View = view, Data = data, Level = data.Level,
                Archetypes = data.Archetypes.ToArray(), Spellbook = data.Spellbook });
            return view;
        }

        private static void Finish(Refresh __state, Exception __exception)
        {
            var frame = __state;
            if (frame == null || !ReferenceEquals(active, frame)) return;
            active = frame.Previous;
            if (frame.Retained != null)
                foreach (var row in frame.Retained)
                    if (!frame.Panel.ClassProgressionVms.Contains(row.View)) row.View.Dispose();
            if (enabled && __exception == null && frame.Next != null && !frame.Panel.IsDisposed)
            {
                panels.Remove(frame.Panel);
                panels.Add(frame.Panel, frame.Next);
            }
        }

        private static void Created(UnitProgressionVM __instance, List<IDisposable> ___m_Disposables)
        {
            // OnDispose also fires when only the view detaches. Keep the level source until actual VM disposal.
            if (enabled && __instance.GetType() == typeof(UnitProgressionVM) &&
                __instance.CurrentLevel is ReadOnlyReactiveProperty<int> level &&
                ReferenceEquals(level, __instance.LevelProgressionVM?.CurrentLevel))
                ___m_Disposables.Add(Disposable.Create(() => { panels.Remove(__instance); level.Dispose(); }));
        }

        internal static bool Toggle(bool value)
        {
            enabled = value;
            if (!enabled) panels = new ConditionalWeakTable<UnitProgressionVM, Rows>();
            return true;
        }
        internal static bool Unload()
        {
            Toggle(false);
            harmony?.UnpatchAll(Owner);
            harmony = null;
            return true;
        }
    }
}
