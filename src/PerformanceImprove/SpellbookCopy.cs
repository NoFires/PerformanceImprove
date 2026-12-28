using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using Kingmaker.Blueprints.Classes.Spells;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.PubSubSystem;
using Kingmaker.UnitLogic;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.UnitLogic.Abilities.Blueprints;
using PerformanceImprove.Diagnostics;

namespace PerformanceImprove
{
    internal static class SpellbookCopy
    {
        internal const string Owner = "PerformanceImprove.SpellbookCopy";
        private static Harmony harmony;
        private static volatile bool enabled;
        private static bool matched;
        private const int KnownIndexThreshold = 128;
        private const int MaxReusableSpells = 1024;
        private const int SpecialIndexThreshold = 64;
        internal static long Skipped;
        internal static long IndexHits;
        [ThreadStatic] private static ReplayIndex current;
        [ThreadStatic] private static Dictionary<BlueprintAbility, AbilityData> spare;

        internal sealed class ReplayIndex
        {
            internal readonly ReplayIndex Previous;
            internal readonly UnitEntityData Target;
            private List<AbilityData> list;
            private int version;
            private Dictionary<BlueprintAbility, AbilityData> first;
            private bool oversized;
            internal BlueprintAbility NativeSpell;
            internal object NativePredicate;
            internal Dictionary<List<BlueprintAbility>, (int Version, HashSet<BlueprintAbility> Set)> Special;

            internal ReplayIndex(UnitEntityData target) { Previous = current; Target = target; }

            internal bool TryFind(List<AbilityData> known, BlueprintAbility spell, out AbilityData result)
            {
                result = null;
                int stamp = listVersion(known);
                if (!ReferenceEquals(list, known) || version != stamp)
                {
                    // Wait for a repeated query. Learn callbacks may add, replace or reorder entries.
                    list = known;
                    version = stamp;
                    first?.Clear();
                    return false;
                }
                if (first == null)
                {
                    if (Previous == null && Main.RuntimeOptimizations && known.Count <= MaxReusableSpells)
                    {
                        first = spare;
                        spare = null;
                    }
                    first ??= new Dictionary<BlueprintAbility, AbilityData>(known.Count);
                }
                if (first.Count == 0)
                {
                    oversized |= known.Count > MaxReusableSpells;
                    // Reverse assignment keeps the same first match as AddKnown, even for temporary entries.
                    for (int i = known.Count - 1; i >= 0; i--)
                    {
                        var data = known[i];
                        if (data?.Blueprint != null) first[data.Blueprint] = data;
                    }
                }
                return first.TryGetValue(spell, out result);
            }

            internal void Release()
            {
                // Nested learn callbacks own separate indexes. Never pool a list, spell, owner or replay scope.
                if (Previous != null || first == null || oversized || !enabled || !Main.RuntimeOptimizations) return;
                first.Clear();
                spare = first;
                first = null;
            }
        }

        private static readonly AccessTools.FieldRef<List<AbilityData>, int> listVersion = GetListVersion<AbilityData>();
        private static readonly AccessTools.FieldRef<List<BlueprintAbility>, int> specialVersion = GetListVersion<BlueprintAbility>();
        private static AccessTools.FieldRef<List<T>, int> GetListVersion<T>()
        {
            try
            {
                var type = typeof(List<T>);
                FieldInfo field = AccessTools.Field(type, "_version") ?? AccessTools.Field(type, "version");
                return field == null ? null : AccessTools.FieldRefAccess<List<T>, int>(field);
            }
            catch { return null; }
        }

        internal static bool Install()
        {
            if (harmony != null) return Toggle(true);
            if (!WrathLifecycleFix.GameCompatibility.Matches(typeof(UnitHelper).Assembly.Location)) return false;
            var copy = AccessTools.DeclaredMethod(typeof(UnitHelper), "CopySpellbook", new[] { typeof(UnitEntityData), typeof(UnitEntityData) });
            if (copy == null) return false;
            harmony = new Harmony(Owner);
            try
            {
                matched = false;
                harmony.Patch(copy,
                    prefix: new HarmonyMethod(typeof(SpellbookCopy), nameof(BeginCopy)),
                    transpiler: new HarmonyMethod(typeof(SpellbookCopy), nameof(Rewrite)),
                    finalizer: new HarmonyMethod(typeof(SpellbookCopy), nameof(EndCopy)));
                if (matched)
                {
                    var predicate = SpecialPredicate();
                    if (predicate != null && specialVersion != null)
                        harmony.Patch(predicate, transpiler: new HarmonyMethod(typeof(SpellbookCopy), nameof(RewriteSpecial)));
                    return Toggle(true);
                }
                Unload();
                return false;
            }
            catch { Unload(); throw; }
        }

        // AddKnown calls FirstItem with one compiler-generated predicate. Keep the iteration and
        // AddSpecial (including mythic handling) native and only index the filtered list it reads.
        internal static MethodInfo SpecialPredicate()
        {
            var add = AccessTools.DeclaredMethod(typeof(Spellbook), nameof(Spellbook.AddKnown),
                new[] { typeof(int), typeof(BlueprintAbility), typeof(bool) });
            var candidates = PatchProcessor.GetOriginalInstructions(add).Where(i => i.opcode == OpCodes.Ldftn)
                .Select(i => i.operand).OfType<MethodInfo>().Where(m => !m.IsStatic && m.ReturnType == typeof(bool) &&
                    m.DeclaringType?.DeclaringType == typeof(Spellbook) && m.GetParameters().Length == 1 &&
                    m.GetParameters()[0].ParameterType == typeof(BlueprintSpellList)).ToList();
            return candidates.Count == 1 ? candidates[0] : null;
        }

        internal static IEnumerable<CodeInstruction> RewriteSpecial(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var spells = AccessTools.Method(typeof(BlueprintSpellList), nameof(BlueprintSpellList.GetSpells));
            var contains = AccessTools.Method(typeof(List<BlueprintAbility>), nameof(List<BlueprintAbility>.Contains));
            int index = code.FindIndex(i => i.Calls(contains));
            if (index < 3 || !code[index - 3].Calls(spells) || code.Count(i => i.Calls(contains)) != 1 ||
                code[index].labels.Count != 0 || code[index].blocks.Count != 0) return code;
            code[index] = new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(SpellbookCopy), nameof(ContainsSpecial)));
            code.Insert(index, new CodeInstruction(OpCodes.Ldarg_0));
            return code;
        }

        private static bool ContainsSpecial(List<BlueprintAbility> spells, BlueprintAbility spell, object predicate)
        {
            var scope = current;
            if (scope == null || !enabled || scope.NativeSpell == null || scope.NativeSpell != spell ||
                (scope.NativePredicate != null && !ReferenceEquals(scope.NativePredicate, predicate)))
                return spells.Contains(spell);
            scope.NativePredicate = predicate;
            if (spells.Count < SpecialIndexThreshold) return spells.Contains(spell);
            var lists = scope.Special ??= new Dictionary<List<BlueprintAbility>, (int, HashSet<BlueprintAbility>)>();
            int stamp = specialVersion(spells);
            if (!lists.TryGetValue(spells, out var cache) || stamp != cache.Version)
            {
                lists[spells] = (stamp, null);
                return spells.Contains(spell);
            }
            if (cache.Set == null) lists[spells] = cache = (stamp, new HashSet<BlueprintAbility>(spells));
            Interlocked.Increment(ref IndexHits);
            return cache.Set.Contains(spell);
        }

        internal static void BeginCopy(UnitEntityData __1, out ReplayIndex __state)
        {
            __state = null;
            if (!Main.RuntimeOptimizations) spare = null;
            if (enabled && listVersion != null && __1?.PreviewOf.IsEmpty == false)
                current = __state = new ReplayIndex(__1);
        }

        internal static void EndCopy(ReplayIndex __state)
        {
            if (__state == null || !ReferenceEquals(current, __state)) return;
            current = __state.Previous;
            __state.Release();
        }

        internal static bool Toggle(bool value)
        {
            enabled = value;
            if (!value) spare = null;
            return true;
        }
        internal static bool Unload()
        {
            Toggle(false);
            harmony?.UnpatchAll(Owner);
            harmony = null;
            return true;
        }

        // Only the final replay loop may skip a duplicate. Base/mythic leveling and callbacks
        // can call AddKnown on any book, including a non-preview book.
        internal static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var add = AccessTools.DeclaredMethod(typeof(Spellbook), nameof(Spellbook.AddKnown),
                new[] { typeof(int), typeof(BlueprintAbility), typeof(bool) });
            var calls = code.FindAll(i => i.Calls(add));
            int index = calls.Count == 1 ? code.IndexOf(calls[0]) : -1;
            matched = index > 0 && index + 1 < code.Count && code[index - 1].opcode == OpCodes.Ldc_I4_1 &&
                code[index + 1].opcode == OpCodes.Pop;
            if (matched)
                code[index] = new CodeInstruction(code[index]) { opcode = OpCodes.Call, operand = AccessTools.Method(typeof(SpellbookCopy), nameof(Replay)) };
            return code;
        }

        internal static AbilityData FindReusable(Spellbook book, int level, BlueprintAbility spell)
        {
            if (!enabled || level < 0 || spell == null || book?.Owner?.Unit?.PreviewOf.IsEmpty != false ||
                !book.IsKnownOnLevel(spell, level) || (book.SpecialLists.Count > 0 && !book.Blueprint.AllSpellsKnown))
                return null;

            var known = book.GetKnownSpells(level);
            if (known.Count >= KnownIndexThreshold && current != null && ReferenceEquals(current.Target, book.Owner.Unit) &&
                current.TryFind(known, spell, out var found))
            {
                Interlocked.Increment(ref IndexHits);
                return found.IsTemporary ? null : found;
            }
            for (int i = 0; i < known.Count; i++)
                if (known[i]?.Blueprint == spell)
                    return known[i].IsTemporary ? null : known[i];
            return null;
        }

        private static AbilityData Replay(Spellbook book, int level, BlueprintAbility spell, bool raiseEvent)
        {
            AbilityData existing = null;
            try { existing = FindReusable(book, level, spell); }
            catch { /* Unsupported book state goes through the game's own implementation. */ }
            if (existing == null)
            {
                var scope = current;
                if (scope == null || !enabled || !ReferenceEquals(scope.Target, book?.Owner?.Unit) ||
                    !(book.SpecialLists?.Count > 0) || book.Blueprint?.AllSpellsKnown != false)
                    return book.AddKnown(level, spell, raiseEvent);
                scope.NativeSpell = spell;
                try { return book.AddKnown(level, spell, raiseEvent); }
                finally { scope.NativeSpell = null; scope.NativePredicate = null; }
            }
            Interlocked.Increment(ref Skipped);
            CopyScope.NoteAddKnown(true);
            CopyScope.NoteSkipped();
            // Combined spellbooks and mod conversions listen to the native learning event.
            if (raiseEvent) EventBus.RaiseEvent<ILearnSpellHandler>(h => h.HandleLearnSpell());
            return existing;
        }
    }
}
