using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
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
        internal static long Skipped;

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
                harmony.Patch(copy, transpiler: new HarmonyMethod(typeof(SpellbookCopy), nameof(Rewrite)));
                if (matched) return Toggle(true);
                Unload();
                return false;
            }
            catch { Unload(); throw; }
        }

        internal static bool Toggle(bool value) { enabled = value; return true; }
        internal static bool Unload()
        {
            enabled = false;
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
            if (existing == null) return book.AddKnown(level, spell, raiseEvent);
            Interlocked.Increment(ref Skipped);
            CopyScope.NoteAddKnown(true);
            CopyScope.NoteSkipped();
            // Combined spellbooks and mod conversions listen to the native learning event.
            if (raiseEvent) EventBus.RaiseEvent<ILearnSpellHandler>(h => h.HandleLearnSpell());
            return existing;
        }
    }
}
