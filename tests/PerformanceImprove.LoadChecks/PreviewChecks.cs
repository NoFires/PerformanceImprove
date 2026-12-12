using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using System.Runtime.Serialization;
using HarmonyLib;
using Kingmaker.Blueprints.Classes;
using Kingmaker.Blueprints.Classes.Selection;
using Kingmaker.Blueprints.Classes.Spells;
using Kingmaker.EntitySystem;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.PubSubSystem;
using Kingmaker.UI.MVVM._VM.ServiceWindows.CharacterInfo.Sections.Progression.Feats;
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
        var predicate = SpellbookCopy.SpecialPredicate();
        var special = PatchProcessor.GetOriginalInstructions(predicate).ToList();
        check(SpellbookCopy.RewriteSpecial(special).Count(i => i.Calls(AccessTools.Method(typeof(SpellbookCopy), "ContainsSpecial"))) == 1,
            "the native special-list predicate has one membership call");
        var ambiguousSpecial = special.Concat(special).ToList();
        check(SpellbookCopy.RewriteSpecial(ambiguousSpecial).SequenceEqual(ambiguousSpecial),
            "ambiguous special-list predicates are untouched");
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
            IndexedReplay(check, book, spell, known);
            ReplayEvents(check, book, spell, known);
        }
        finally { SpellbookCopy.Unload(); }
        check(Harmony.GetPatchInfo(copy)?.Owners.Contains(SpellbookCopy.Owner) != true &&
            Harmony.GetPatchInfo(predicate)?.Owners.Contains(SpellbookCopy.Owner) != true, "spellbook unload drops both independent hooks");
        var outer = CopyScope.Begin(1, 1, 0, 0);
        var finish = AccessTools.Method(typeof(ProbeHost), "CopySpellbookFinalizer");
        finish.Invoke(null, new object[] { null, new Exception() });
        check(ReferenceEquals(outer, CopyScope.Current), "nested copy failure leaves the outer diagnostic scope open");
        finish.Invoke(null, new object[] { outer, null });
        check(!CopyScope.Active, "copy scope ends even if diagnostics was unloaded");
        Progression(check);
        IncrementalProgression(check);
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

    private static void IndexedReplay(Action<bool, string> check, Spellbook book, BlueprintAbility spell, AbilityData known)
    {
        var copy = (Action<UnitEntityData, UnitEntityData>)AccessTools.DeclaredMethod(typeof(UnitHelper), "CopySpellbook")
            .CreateDelegate(typeof(Action<UnitEntityData, UnitEntityData>));
        var blueprint = AccessTools.Field(typeof(AbilityData), "Blueprint");
        AbilityData Ability(BlueprintAbility bp)
        {
            var ability = Empty<AbilityData>();
            blueprint.SetValue(ability, bp);
            ability.OverrideSpellLevel = 0;
            return ability;
        }
        UnitEntityData Bind(Spellbook value, UnitDescriptor descriptor, UnitEntityData unit)
        {
            unit.Descriptor = descriptor;
            AccessTools.Field(typeof(UnitDescriptor), "m_Spellbooks").SetValue(descriptor,
                new Dictionary<BlueprintSpellbook, Spellbook> { [book.Blueprint] = value });
            var schools = AccessTools.Field(typeof(Spellbook), "OppositionSchools");
            schools.SetValue(value, Activator.CreateInstance(schools.FieldType));
            return unit;
        }
        var input = Empty<Spellbook>();
        AccessTools.Field(typeof(Spellbook), "Blueprint").SetValue(input, book.Blueprint);
        AccessTools.Field(typeof(Spellbook), "m_SpecialLists").SetValue(input, new List<BlueprintSpellList>());
        AccessTools.Field(typeof(Spellbook), "m_KnownSpells").SetValue(input,
            new[] { Enumerable.Range(0, 6).Select(i => Ability(spell)).ToList() });
        var source = Bind(input, Empty<UnitDescriptor>(), Empty<UnitEntityData>());
        var target = Bind(book, book.Owner, book.Owner.Unit);
        var list = book.GetKnownSpells(0);
        list.InsertRange(0, Enumerable.Range(0, 128).Select(i => Ability(Empty<BlueprintAbility>())));
        var other = Ability(spell);
        list.Add(other);
        var listener = new LearnListener();
        long before = SpellbookCopy.IndexHits;
        using (EventBus.Subscribe(listener))
        {
            listener.Next = () =>
            {
                check(ReferenceEquals(SpellbookCopy.FindReusable(book, 0, spell), known),
                    "copy index returns the first of several identical spells");
                var hits = SpellbookCopy.IndexHits;
                try { copy(Empty<UnitEntityData>(), target); }
                catch (NullReferenceException) { }
                check(ReferenceEquals(SpellbookCopy.FindReusable(book, 0, spell), known) && SpellbookCopy.IndexHits == hits + 1,
                    "a failed nested copy restores the outer index");
                list.Reverse();
                check(ReferenceEquals(SpellbookCopy.FindReusable(book, 0, spell), other),
                    "same-size reordering by a learn handler invalidates the index");
                other.IsTemporary = true;
                check(SpellbookCopy.FindReusable(book, 0, spell) == null, "an indexed temporary first spell still promotes");
                listener.Next = () =>
                {
                    check(!other.IsTemporary, "native replay promotes temporary entries even during indexed copy");
                    list.RemoveAt(0);
                    check(ReferenceEquals(SpellbookCopy.FindReusable(book, 0, spell), known),
                        "removing the first spell exposes the next duplicate");
                };
            };
            copy(source, target);
            check(listener.Calls == 6 && list.Count == 129 && SpellbookCopy.IndexHits > before,
                "the shipped preview copy uses a local index and preserves each learn event");
            before = SpellbookCopy.IndexHits;
            SpellbookCopy.FindReusable(book, 0, spell);
            check(SpellbookCopy.IndexHits == before, "completed copies release their spell index");
            try { copy(Empty<UnitEntityData>(), target); }
            catch (NullReferenceException) { }
            SpellbookCopy.FindReusable(book, 0, spell);
            SpellbookCopy.FindReusable(book, 0, spell);
            check(SpellbookCopy.IndexHits == before, "failed copies release their spell index");
        }
        list.Clear();
        list.Add(known);
        var special = new[] { new List<AbilityData>() };
        target.Proxy = Empty<EntityService.Proxy>();
        AccessTools.Field(typeof(Spellbook), "m_SpecialSpells").SetValue(book, special);
        var large = Enumerable.Range(0, 100).Select(i => Empty<BlueprintAbility>()).ToList();
        large.Add(spell);
        var ordinary = new BlueprintSpellList { SpellsByLevel = new[] { new SpellLevelList(0) } };
        var mythic = new BlueprintSpellList { SpellsByLevel = new[] { new SpellLevelList(0) }, IsMythic = true };
        var filtered = AccessTools.Field(typeof(SpellLevelList), "m_SpellsFiltered");
        filtered.SetValue(ordinary.SpellsByLevel[0], large);
        filtered.SetValue(mythic.SpellsByLevel[0], new List<BlueprintAbility> { spell });
        book.SpecialLists.Add(ordinary);
        book.SpecialLists.Add(mythic);
        book.Blueprint.AllSpellsKnown = false;
        before = SpellbookCopy.IndexHits;
        listener = new LearnListener();
        using (EventBus.Subscribe(listener))
        {
            listener.Next = () => listener.Next = () =>
            {
                large[large.Count - 1] = Empty<BlueprintAbility>();
                listener.Next = () =>
                {
                    large[large.Count - 1] = spell;
                    book.SpecialLists.Reverse();
                    listener.Next = () => book.SpecialLists.Reverse();
                };
            };
            copy(source, target);
            check(listener.Calls == 6 && special[0].Count == 4 && list.Count == 8 &&
                list.Count(data => data.IsFromMythicSpellList) == 1 && special[0].All(data => !data.IsFromMythicSpellList),
                "native AddSpecial keeps ordinary and mythic effects, first-list order, and each learning callback");
            check(SpellbookCopy.IndexHits > before, "preview copy indexes repeated native special-list membership checks");
            before = SpellbookCopy.IndexHits;
            book.AddKnown(0, spell);
            check(SpellbookCopy.IndexHits == before && listener.Calls == 7 && special[0].Count == 5,
                "independent AddKnown calls use the unindexed special-list predicate");
            listener.Next = () =>
            {
                long hits = SpellbookCopy.IndexHits;
                book.AddKnown(0, spell, false);
                book.AddKnown(0, spell, false);
                check(hits == SpellbookCopy.IndexHits, "callbacks inside a copy keep independent special-list searches");
            };
            copy(source, target);
            check(listener.Calls == 13 && special[0].Count == 13, "nested silent learning remains silent and keeps all special entries");
        }
        book.SpecialLists.Clear();
        list.Clear();
        list.Add(known);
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
                vm.DestroyView();
                source.Value = Character(9);
                check(builds == 2 && vm.CurrentLevel.Value == 9, "detaching a view preserves the level subscription for reuse");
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

    private static bool SkipUi() => false;
    private static bool failRow;
    private static bool StubRow(ClassProgressionVM __instance, object __1)
    {
        if (failRow) throw new InvalidOperationException("row failed");
        __instance.ProgressionVms = new List<ProgressionVM>();
        AccessTools.Field(typeof(ClassProgressionVM), "Level").SetValue(__instance,
            new IntReactiveProperty(__1 is ClassData data ? data.Level : 1));
        return false;
    }

    // The retail RefreshData calls Unity's native profiler even with ProfileScope.Disable set.
    private static IDisposable NoProfile(string name, object context) => null;
    private static IEnumerable<CodeInstruction> WithoutProfiler(IEnumerable<CodeInstruction> instructions)
    {
        foreach (var instruction in instructions)
        {
            if (instruction.operand is System.Reflection.MethodInfo method &&
                method.DeclaringType == typeof(Kingmaker.Utility.ProfileScope) && method.Name == "New")
                instruction.operand = AccessTools.Method(typeof(PreviewChecks), nameof(NoProfile));
            yield return instruction;
        }
    }

    private static UnitDescriptor MultiClass(int level, params ClassData[] classes)
    {
        var unit = Character(level);
        var progression = new UnitProgressionData();
        AccessTools.Field(typeof(UnitDescriptor), "Progression").SetValue(unit, progression);
        AccessTools.Field(typeof(UnitProgressionData), "m_CharacterLevel").SetValue(progression, level);
        AccessTools.Field(typeof(UnitProgressionData), "m_MythicLevel").SetValue(progression, 0);
        var features = new FeatureCollection();
        features.Initialize(new EntityFactsManager(null));
        AccessTools.Property(typeof(UnitProgressionData), "Features").SetValue(progression, features);
        progression.Classes.AddRange(classes);
        return unit;
    }

    private static void IncrementalProgression(Action<bool, string> check)
    {
        var harness = new Harmony("checks.progression.rows");
        var refresh = AccessTools.DeclaredMethod(typeof(UnitProgressionVM), "RefreshData");
        var original = PatchProcessor.GetOriginalInstructions(refresh).ToList();
        var rewritten = FastProgression.Rewrite(original).ToList();
        check(original.Count == rewritten.Count && rewritten.Where((i, n) => i != original[n]).Count() == 3,
            "incremental progression only replaces class disposal and two ordinary row constructors");
        var ambiguous = original.Concat(original).ToList();
        check(FastProgression.Rewrite(ambiguous).SequenceEqual(ambiguous), "ambiguous progression IL is left intact");
        try
        {
            harness.Patch(refresh, transpiler: new HarmonyMethod(typeof(PreviewChecks), nameof(WithoutProfiler)));
            foreach (var ctor in AccessTools.GetDeclaredConstructors(typeof(ClassProgressionVM)))
                harness.Patch(ctor, prefix: new HarmonyMethod(typeof(PreviewChecks), nameof(StubRow)));
            harness.Patch(AccessTools.GetDeclaredConstructors(typeof(FeatProgressionVM)).Single(),
                prefix: new HarmonyMethod(typeof(PreviewChecks), nameof(SkipUi)));
            check(FastProgression.Install(), "install incremental refresh beside a third-party transpiler");
            var alpha = new ClassData(Empty<BlueprintCharacterClass>()) { Level = 5 };
            var beta = new ClassData(Empty<BlueprintCharacterClass>()) { Level = 1 };
            var unit = MultiClass(6, alpha, beta);
            using (var source = new ReactiveProperty<UnitDescriptor>(unit))
            using (var vm = new UnitProgressionVM(source))
            {
                void Refresh() => source.SetValueAndForceNotify(unit);
                var a = vm.ClassProgressionVms[0];
                var b = vm.ClassProgressionVms[1];
                var feat = vm.FeatProgressionVM;
                long reused = FastProgression.ReusedRows;
                Refresh();
                check(ReferenceEquals(a, vm.ClassProgressionVms[0]) && ReferenceEquals(b, vm.ClassProgressionVms[1]) &&
                    FastProgression.ReusedRows == reused + 2 && feat.IsDisposed && !vm.FeatProgressionVM.IsDisposed,
                    "unchanged class rows survive forced refresh while feats rebuild");
                vm.SetJustGotClass(beta.CharacterClass);
                var difference = vm.ClassProgressionVms[0];
                check(b.IsDisposed && !a.IsDisposed && ReferenceEquals(a, vm.ClassProgressionVms[1]) &&
                    !ReferenceEquals(difference, b), "selected first-level class uses a fresh difference row in vanilla order");
                vm.SetJustGotClass(null);
                b = vm.ClassProgressionVms[1];
                check(difference.IsDisposed && ReferenceEquals(a, vm.ClassProgressionVms[0]) && !b.IsDisposed,
                    "clearing selection removes the difference view and retains the unaffected row");
                beta.Level++;
                Refresh();
                check(b.IsDisposed && vm.ClassProgressionVms[1].Level.Value == 2 && ReferenceEquals(a, vm.ClassProgressionVms[0]),
                    "a changed class level refreshes its own row");
                b = vm.ClassProgressionVms[1];
                beta.Archetypes.Add(Empty<BlueprintArchetype>());
                Refresh();
                check(b.IsDisposed && ReferenceEquals(a, vm.ClassProgressionVms[0]), "archetype changes refresh their class");
                var selection = new FeatureSelectionData(default);
                unit.Progression.Selections.Add(Empty<BlueprintFeatureSelection>(), selection);
                selection.AddSelection(1, Empty<BlueprintFeature>());
                Refresh();
                check(a.IsDisposed, "selection changes invalidate dependent progressions");
                a = vm.ClassProgressionVms[0];
                selection.SelectionsByLevel[1][0] = Empty<BlueprintFeature>();
                Refresh();
                check(a.IsDisposed, "same-size selection replacements invalidate dependent progressions");
                a = vm.ClassProgressionVms[0];
                AccessTools.Field(typeof(UnitProgressionData), "m_CharacterLevel").SetValue(unit.Progression, 7);
                Refresh();
                check(a.IsDisposed && vm.CurrentLevel.Value == 7, "level changes fully update the progression panel");
                a = vm.ClassProgressionVms[0];
                source.Value = unit = MultiClass(7, alpha, beta);
                check(a.IsDisposed, "same-level character changes cannot reuse the old panel");
                a = vm.ClassProgressionVms[0];
                b = vm.ClassProgressionVms[1];
                unit.Progression.Classes.Remove(beta);
                Refresh();
                check(a.IsDisposed && b.IsDisposed && vm.ClassProgressionVms.Count == 1,
                    "class removal recomputes shared progression membership on remaining rows");
                unit.Progression.Classes.Add(beta);
                Refresh();
                a = vm.ClassProgressionVms[0];
                b = vm.ClassProgressionVms[1];
                failRow = true;
                bool failed = false;
                try { vm.SetJustGotClass(Empty<BlueprintCharacterClass>()); }
                catch (InvalidOperationException ex) { failed = ex.Message == "row failed"; }
                finally { failRow = false; }
                check(failed && a.IsDisposed && b.IsDisposed, "failed class refresh releases all detached rows and preserves errors");
                vm.SetJustGotClass(null);
                a = vm.ClassProgressionVms[0];
                FastProgression.Toggle(false);
                Refresh();
                check(a.IsDisposed, "disabled progression keeps native row replacement");
                FastProgression.Toggle(true);
                Refresh();
                a = vm.ClassProgressionVms[0];
                Refresh();
                vm.Dispose();
                check(a.IsDisposed && vm.ClassProgressionVms.Count == 0, "closing the panel releases retained class rows");
            }
        }
        finally { FastProgression.Unload(); harness.UnpatchAll(harness.Id); }
    }
}
