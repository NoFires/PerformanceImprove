using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using System.Runtime.Serialization;
using HarmonyLib;
using Kingmaker.Blueprints.Classes.Spells;
using Kingmaker.EntitySystem;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.PubSubSystem;
using Kingmaker.UI.MVVM._VM.ServiceWindows.CharacterInfo.Sections.Progression.Main;
using Kingmaker.UnitLogic;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.UnitLogic.Abilities.Blueprints;
using PerformanceImprove;
using PerformanceImprove.Diagnostics;
using UniRx;

internal static class PreviewChecks
{
    private static T Empty<T>() => (T)FormatterServices.GetUninitializedObject(typeof(T));

    internal static void Run(Action<bool, string> check)
    {
        var copy = AccessTools.DeclaredMethod(typeof(UnitHelper), "CopySpellbook");
        var add = AccessTools.DeclaredMethod(typeof(Spellbook), "AddKnown");
        var original = PatchProcessor.GetOriginalInstructions(copy).ToList();
        var after = SpellbookCopy.Rewrite(original).ToList();
        int index = original.FindIndex(i => i.Calls(add));
        check(index >= 0 && original.Count == after.Count && after.Where((i, n) => i != original[n]).Count() == 1 &&
            after[index].Calls(AccessTools.Method(typeof(SpellbookCopy), "Replay")) &&
            after[index].labels.SequenceEqual(original[index].labels) && after[index].blocks.SequenceEqual(original[index].blocks),
            "only the AddKnown replay call is replaced in the shipped CopySpellbook IL");
        var ambiguous = original.Concat(original).ToList();
        check(SpellbookCopy.Rewrite(ambiguous).SequenceEqual(ambiguous), "ambiguous spell replay layout is untouched");
        var changed = original.ToList();
        changed[index + 1] = new CodeInstruction(OpCodes.Nop);
        check(SpellbookCopy.Rewrite(changed).SequenceEqual(changed), "a consumed AddKnown result disables replay skipping");
        try
        {
            check(SpellbookCopy.Install() && Harmony.GetPatchInfo(copy).Transpilers.Count(p => p.owner == SpellbookCopy.Owner) == 1 &&
                Harmony.GetPatchInfo(add)?.Owners.Contains(SpellbookCopy.Owner) != true,
                "spell optimization installs without global AddKnown or diagnostics patches");

            var book = Empty<Spellbook>();
            var owner = Empty<UnitDescriptor>();
            var unit = Empty<UnitEntityData>();
            AccessTools.Property(typeof(Spellbook), "Owner").SetValue(book, owner);
            AccessTools.Property(typeof(UnitDescriptor), "Unit").SetValue(owner, unit);
            var spell = Empty<BlueprintAbility>();
            var known = Empty<AbilityData>();
            AccessTools.Field(typeof(AbilityData), "Blueprint").SetValue(known, spell);
            AccessTools.Field(typeof(Spellbook), "m_KnownSpells").SetValue(book, new[] { new List<AbilityData> { known } });
            AccessTools.Field(typeof(Spellbook), "m_KnownSpellLevels").SetValue(book,
                new Dictionary<BlueprintAbility, List<int>> { [spell] = new List<int> { 0 } });
            AccessTools.Field(typeof(Spellbook), "m_SpecialLists").SetValue(book, new List<BlueprintSpellList>());
            check(SpellbookCopy.FindReusable(book, 0, spell) == null, "real characters keep native duplicate handling");
            object preview = default(EntityRef<UnitEntityData>);
            AccessTools.Field(preview.GetType(), "Id").SetValue(preview, "preview-source");
            unit.PreviewOf = (EntityRef<UnitEntityData>)preview;
            check(ReferenceEquals(SpellbookCopy.FindReusable(book, 0, spell), known),
                "preview duplicate returns the original ability while diagnostics is off");
            check(SpellbookCopy.FindReusable(book, 1, spell) == null && SpellbookCopy.FindReusable(book, -1, spell) == null,
                "other spell levels and invalid requests are never skipped");
            known.IsTemporary = true;
            check(SpellbookCopy.FindReusable(book, 0, spell) == null, "temporary spells can still become permanent");
            known.IsTemporary = false;
            var blueprint = Empty<BlueprintSpellbook>();
            AccessTools.Field(typeof(Spellbook), "Blueprint").SetValue(book, blueprint);
            book.SpecialLists.Add(Empty<BlueprintSpellList>());
            check(SpellbookCopy.FindReusable(book, 0, spell) == null,
                "special lists that can trigger AddSpecial always use native AddKnown");
            blueprint.AllSpellsKnown = true;
            check(ReferenceEquals(SpellbookCopy.FindReusable(book, 0, spell), known),
                "all-spells-known books bypass special processing just like AddKnown");
            book.SpecialLists.Clear();
            ReplayEvents(check, book, spell, known);
        }
        finally { SpellbookCopy.Unload(); }
        check(Harmony.GetPatchInfo(copy)?.Owners.Contains(SpellbookCopy.Owner) != true, "spellbook unload drops its independent hook");
        var outer = CopyScope.Begin(1, 1, 0, 0);
        var finish = AccessTools.Method(typeof(ProbeHost), "CopySpellbookFinalizer");
        finish.Invoke(null, new object[] { null, new Exception() });
        check(ReferenceEquals(outer, CopyScope.Current), "nested copy failure leaves the outer diagnostic scope open");
        finish.Invoke(null, new object[] { outer, null });
        check(!CopyScope.Active, "copy scope ends even if diagnostics was unloaded");
        Progression(check);
    }

    private sealed class LearnListener : ILearnSpellHandler
    {
        internal int Calls;
        internal Action Next;
        public void HandleLearnSpell()
        {
            Calls++;
            var next = Next;
            Next = null;
            next?.Invoke();
        }
    }

    private static void ReplayEvents(Action<bool, string> check, Spellbook book, BlueprintAbility spell, AbilityData known)
    {
        var replay = (Func<Spellbook, int, BlueprintAbility, bool, AbilityData>)AccessTools.Method(typeof(SpellbookCopy), "Replay")
            .CreateDelegate(typeof(Func<Spellbook, int, BlueprintAbility, bool, AbilityData>));
        var listener = new LearnListener();
        using (EventBus.Subscribe(listener))
        {
            long skipped = SpellbookCopy.Skipped;
            var result = replay(book, 0, spell, true);
            check(!CopyScope.Active && listener.Calls == 1 && ReferenceEquals(result, known) &&
                book.GetKnownSpells(0).Count == 1 && SpellbookCopy.Skipped == skipped + 1,
                "with diagnostics off, replay still notifies learn handlers once without duplicating the entry");
            replay(book, 0, spell, false);
            check(listener.Calls == 1, "silent replay does not raise a learn event");
            var stats = CopyScope.Begin(1, 1, 0, 0);
            try
            {
                listener.Next = () => replay(book, 0, spell, true);
                replay(book, 0, spell, true);
                check(listener.Calls == 3 && stats.SkippedAddKnown == 2 && stats.DuplicateAddKnown == 2 &&
                    stats.AddKnown == 2 && book.GetKnownSpells(0).Count == 1,
                    "reentrant learn events preserve both callbacks and diagnostic counts");
            }
            finally { CopyScope.End(); }
            known.IsTemporary = true;
            replay(book, 0, spell, true);
            check(!known.IsTemporary && listener.Calls == 4 && book.GetKnownSpells(0).Count == 1 &&
                SpellbookCopy.Skipped == skipped + 4, "temporary promotion uses the native path and notifies once");
            SpellbookCopy.Toggle(false);
            check(SpellbookCopy.FindReusable(book, 0, spell) == null, "spellbook toggle restores native duplicate handling");
            replay(book, 0, spell, true);
            check(listener.Calls == 5 && book.GetKnownSpells(0).Count == 2 && SpellbookCopy.Skipped == skipped + 4,
                "disabling the optimization restores native duplicate insertion and a single learn notification");
        }
    }

    private static int builds;
    private static bool CountRefresh() { builds++; return false; }

    private static UnitDescriptor Character(int level)
    {
        var unit = Empty<UnitDescriptor>();
        var progression = Empty<UnitProgressionData>();
        AccessTools.Field(typeof(UnitProgressionData), "m_CharacterLevel").SetValue(progression, level);
        AccessTools.Field(typeof(UnitProgressionData), "m_MythicLevel").SetValue(progression, 0);
        AccessTools.Field(typeof(UnitDescriptor), "Progression").SetValue(unit, progression);
        return unit;
    }

    private static void Progression(Action<bool, string> check)
    {
        // Exercise the shipped constructor, subscriptions and disposal without Unity's blueprint data.
        var counter = new Harmony("checks.progression");
        var method = AccessTools.DeclaredMethod(typeof(UnitProgressionVM), "RefreshData");
        counter.Patch(method, prefix: new HarmonyMethod(typeof(PreviewChecks), nameof(CountRefresh)) { priority = Priority.Last });
        try
        {
            using (var source = new ReactiveProperty<UnitDescriptor>(Character(5)))
            {
                builds = 0;
                var vm = new UnitProgressionVM(source);
                check(builds == 2, "unpatched game refreshes progression twice on open");
                vm.Dispose();
            }
            check(!new Configuration().FastProgressionPanel && FastProgression.Install(),
                "progression patch is opt-in and installs on the shipped game");
            using (var source = new ReactiveProperty<UnitDescriptor>(Character(5)))
            {
                builds = 0;
                var vm = new UnitProgressionVM(source);
                check(builds == 1 && FastProgression.Skipped == 1, "patched progression builds once on open");
                check(vm.CurrentLevel.Value == 5 && vm.LevelProgressionVM.EntryVms.Count == 20,
                    "first render has all level rows and the correct level");
                source.Value = Character(9);
                check(builds == 2 && vm.CurrentLevel.Value == 9, "character changes still refresh exactly once");
                vm.SetJustGotClass(Empty<Kingmaker.Blueprints.Classes.BlueprintCharacterClass>());
                check(builds == 3, "newly selected classes still refresh exactly once");
                FastProgression.Toggle(false);
                vm.Dispose();
                check(AccessTools.Field(source.GetType(), "root").GetValue(source) == null,
                    "disposing the progression panel after disabling removes both unit subscriptions");
                using (var disabled = new UnitProgressionVM(source))
                    check(builds == 5, "disabled panel uses vanilla refresh behavior");
            }
            FastProgression.Toggle(true);
            using (var source = new ReactiveProperty<UnitDescriptor>())
            using (var vm = new UnitProgressionVM(source))
            {
                check(builds == 6 && vm.CurrentLevel.Value == 0, "no initial unit still gets the full refresh");
                source.Value = Character(4);
                check(builds == 7 && vm.CurrentLevel.Value == 4, "late unit assignment renders normally");
            }
        }
        finally { FastProgression.Unload(); counter.UnpatchAll(counter.Id); }
        check(Harmony.GetPatchInfo(method)?.Owners.Contains(FastProgression.Owner) != true, "progression unpatch leaves no refresh hooks");
    }
}
