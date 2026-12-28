using System;
using System.Collections.Generic;
using System.Runtime.Serialization;
using HarmonyLib;
using Kingmaker.Blueprints.Classes;
using Kingmaker.Blueprints.Facts;
using Kingmaker.EntitySystem;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.UnitLogic;
using Kingmaker.UnitLogic.Buffs;
using Kingmaker.UnitLogic.Buffs.Blueprints;
using Kingmaker.UnitLogic.Commands;
using Kingmaker.UnitLogic.Commands.Base;
using PerformanceImprove;
using PerformanceImprove.Runtime;

internal static class GameplayChecks
{
    private static int foreignCalls;

    private sealed class ModBuffs : List<Buff>, IEnumerable<Buff>
    {
        IEnumerator<Buff> IEnumerable<Buff>.GetEnumerator()
        {
            foreach (var item in this)
            {
                yield return item;
                Clear();
            }
        }
    }

    private sealed class ModClasses : List<ClassData>, IList<ClassData>
    {
        ClassData IList<ClassData>.this[int index] { get => this[Count - 1 - index]; set => throw new NotSupportedException(); }
    }

    private static void Foreign() => foreignCalls++;

    private static void ReplaceCommands(ref IEnumerable<UnitCommand> __result) => __result = Array.Empty<UnitCommand>();

    private static T Empty<T>() => (T)FormatterServices.GetUninitializedObject(typeof(T));

    private static bool Throws<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return true; }
        return false;
    }

    internal static void Run(Action<bool, string> check)
    {
        var classes = new UnitProgressionData();
        var blueprint = Empty<BlueprintCharacterClass>();
        var first = Empty<ClassData>();
        var last = Empty<ClassData>();
        var field = AccessTools.Field(typeof(ClassData), "CharacterClass");
        field.SetValue(first, blueprint);
        field.SetValue(last, blueprint);
        classes.Classes.AddRange(new[] { first, last });

        var buffs = new BuffCollection();
        buffs.Initialize(new EntityFactsManager(null));
        var buffType = Empty<BlueprintBuff>();
        var buff = Empty<Buff>();
        var otherBuff = Empty<Buff>();
        var prop = AccessTools.Property(typeof(EntityFact), "Blueprint");
        prop.SetValue(buff, buffType);
        prop.SetValue(otherBuff, buffType);
        buffs.Enumerable.AddRange(new[] { buff, otherBuff });

        var unit = Empty<UnitEntityData>();
        var descriptor = Empty<UnitDescriptor>();
        AccessTools.Property(typeof(UnitDescriptor), "Unit").SetValue(descriptor, unit);
        var facts = new EntityFactsManager(unit);
        AccessTools.Field(typeof(EntityDataBase), nameof(EntityDataBase.Facts)).SetValue(unit, facts);
        facts.List.AddRange(new EntityFact[] { null, buff, otherBuff });
        // Desktop CLR inlines both wrappers before Harmony can install. Exercise their actual entry points.
        Func<BlueprintFact, EntityFact> get = facts.Get;
        Func<UnitDescriptor, BlueprintUnitFact, EntityFact> getUnit = UnitHelper.GetFact;
        var commands = new UnitCommands(unit);
        AccessTools.Property(typeof(UnitEntityData), "Commands").SetValue(unit, commands);
        var attack = Empty<UnitAttack>();
        var spell = Empty<UnitUseAbility>();
        commands.Raw[1] = attack;
        commands.Queue.AddLast(spell);

        void EdgeCases()
        {
            var empty = new UnitProgressionData();
            check(Empty<UnitProgressionData>().GetClassData(blueprint) == null && empty.GetClassData(blueprint) == null,
                "Kingmaker FirstItem accepts missing and empty class lists");
            empty.Classes.Add(null);
            check(Throws<NullReferenceException>(() => empty.GetClassData(blueprint)), "invalid class still throws");
            AccessTools.Field(typeof(UnitProgressionData), "Classes").SetValue(empty, new ModClasses { first, last });
            check(empty.GetClassData(blueprint) == last, "foreign class list preserves the IList indexer");
            var list = new BuffCollection();
            list.Initialize(new EntityFactsManager(null));
            check(list.GetBuff(buffType) == null, "empty buff collection returns no match");
            list.Enumerable.Add(null);
            check(Throws<NullReferenceException>(() => list.GetBuff(buffType)), "invalid buff still throws");
            list.Enumerable.Insert(0, buff);
            check(list.GetBuff(buffType) == buff, "buff scan ignores invalid elements after the first match");
            var cache = AccessTools.Field(typeof(EntityFactsManager), "m_Cache").GetValue(list.Manager);
            var collections = (System.Collections.IDictionary)AccessTools.Field(typeof(EntityFactsCache), "m_Cache").GetValue(cache);
            collections[typeof(Buff)] = new ModBuffs { buff, otherBuff };
            check(Throws<InvalidOperationException>(() => list.GetBuff(Empty<BlueprintBuff>())),
                "foreign buff iterator retains collection change exception");
            var factCache = AccessTools.Field(typeof(EntityFactsManager), "m_Cache").GetValue(facts);
            var cached = (System.Collections.IDictionary)AccessTools.Field(typeof(EntityFactsCache), "m_Cache").GetValue(factCache);
            cached[typeof(EntityFact)] = new System.Collections.ArrayList { null, "foreign", otherBuff };
            check(get(buffType) == otherBuff && getUnit(descriptor, buffType) == otherBuff,
                "a mod-provided fact cache keeps its own order and ignores unrelated elements");
            cached.Remove(typeof(EntityFact));
            int nested = 0;
            check(unit.HasSurpriseCommand(item =>
            {
                if (!unit.HasSurpriseCommand(inner => inner == attack)) throw new Exception("nested command query");
                nested++;
                return item == spell;
            }) && nested == 2, "nested command scans keep independent predicates and iterators");
            check(Throws<NotSupportedException>(() => unit.HasSurpriseCommand(_ => throw new NotSupportedException())),
                "exceptions from mod predicates propagate");
        }

        long Allocated(bool queryCommands)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 2048; i++)
            {
                if (queryCommands)
                {
                    unit.HasOffensiveCommand();
                    unit.HasSurpriseCommand();
                }
                else
                {
                    classes.GetClassData(blueprint);
                    buffs.GetBuff(buffType);
                    get(buffType);
                    getUnit(descriptor, buffType);
                }
            }
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }

        void Exercise()
        {
            check(classes.GetClassData(null) == null && classes.GetClassData(blueprint) == first &&
                classes.GetClassData(Empty<BlueprintCharacterClass>()) == null, "class query preserves nulls and first match");
            classes.Classes.Reverse();
            check(classes.GetClassData(blueprint) == last, "class query observes reordering");
            classes.Classes.Reverse();
            check(buffs.GetBuff(null) == null && buffs.GetBuff(buffType) == buff, "buff query preserves nulls and first match");
            buffs.Enumerable.Reverse();
            check(buffs.GetBuff(buffType) == otherBuff, "buff query observes reordering");
            buffs.Enumerable.Reverse();
            bool threw = false;
            try { new BuffCollection().GetBuff(buffType); }
            catch (ArgumentNullException error) { threw = error.ParamName == "source"; }
            check(threw, "uninitialized buff query preserves the LINQ source exception");
            check(get(null) == null && getUnit(descriptor, null) == null &&
                get(Empty<BlueprintBuff>()) == null && getUnit(descriptor, Empty<BlueprintBuff>()) == null,
                "fact lookups keep null and unmatched blueprints separate from live effects");
            check(get(buffType) == buff && getUnit(descriptor, buffType) == buff,
                "fact searches skip null elements and return the first instance");
            facts.List.Reverse();
            check(get(buffType) == otherBuff && getUnit(descriptor, buffType) == otherBuff,
                "fact lookups observe changes without keeping a stale cache");
            facts.List.Reverse();

            int calls = 0;
            check(!unit.HasOffensiveCommand(_ => { calls++; return true; }) && calls == 0,
                "offensive predicate runs only for an offensive command");
            check(unit.HasSurpriseCommand(item => { calls++; return item == attack; }) && calls == 1,
                "surprise command short circuits before queued commands");
            check(unit.HasSurpriseCommand(item => { calls++; return item == spell; }) && calls == 3,
                "command scan visits live slots first and then the queue");
            threw = false;
            try
            {
                unit.HasSurpriseCommand(item =>
                {
                    if (item == spell) commands.Queue.AddLast(attack);
                    return false;
                });
            }
            catch (InvalidOperationException) { threw = true; }
            check(threw, "queue mutation during predicates retains fail-fast enumeration");
            commands.Queue.RemoveLast();
        }

        var foreign = new Harmony("PerformanceImprove.Checks.ForeignGameplay");
        var lookup = AccessTools.Method(typeof(UnitProgressionData), nameof(UnitProgressionData.GetClassData));
        bool previous = Main.RuntimeOptimizations;
        try
        {
            Main.RuntimeOptimizations = true;
            Exercise();
            EdgeCases();
            long nativeCommands = Allocated(true);
            check(GameplayOptimizer.Install(null) && GameplayOptimizer.Install(null), "gameplay optimization installs once");
            long initial = GameplayOptimizer.ClassQueries;
            long initialBuffs = GameplayOptimizer.BuffQueries;
            long initialFacts = GameplayOptimizer.FactQueries;
            long initialOffensive = GameplayOptimizer.OffensiveQueries;
            long initialSurprise = GameplayOptimizer.SurpriseQueries;
            Exercise();
            check(GameplayOptimizer.FactQueries == initialFacts + 8,
                $"both fact entry points hit once per lookup ({GameplayOptimizer.FactQueries - initialFacts} of 8)");
            check(GameplayOptimizer.ClassQueries == initial + 4 && GameplayOptimizer.BuffQueries == initialBuffs + 4 &&
                GameplayOptimizer.OffensiveQueries == initialOffensive + 1 && GameplayOptimizer.SurpriseQueries == initialSurprise + 3,
                "each optimized query records exactly one hit");
            Main.RuntimeOptimizations = false;
            check(classes.GetClassData(blueprint) == first && GameplayOptimizer.ClassQueries == initial + 4,
                "runtime switch restores original class lookup");
            Main.RuntimeOptimizations = true;
            EdgeCases();
            Allocated(false);
            check(Allocated(false) == 0, "warmed class, buff and both fact lookups allocate no managed bytes");
            check(Allocated(true) < nativeCommands, "command scans avoid predicate closures");
            var source = AccessTools.Method(typeof(UnitEntityData), nameof(UnitEntityData.GetAllCommands));
            foreign.Patch(source, postfix: new HarmonyMethod(typeof(GameplayChecks), nameof(ReplaceCommands)));
            check(!unit.HasSurpriseCommand(), "late mod command-source replacement is observed");
            initial = GameplayOptimizer.ClassQueries;
            initialBuffs = GameplayOptimizer.BuffQueries;
            foreignCalls = 0;
            foreign.Patch(lookup, postfix: new HarmonyMethod(typeof(GameplayChecks), nameof(Foreign)));
            check(classes.GetClassData(blueprint) == first && foreignCalls == 1 && GameplayOptimizer.ClassQueries == initial,
                "a late foreign patch rebuilds the original class lookup");
            check(GameplayOptimizer.Unload() && GameplayOptimizer.Install(null), "reinstall with an existing foreign owner");
            check(classes.GetClassData(blueprint) == first && foreignCalls == 2 && GameplayOptimizer.ClassQueries == initial,
                "existing foreign owner keeps original lookup");
            check(buffs.GetBuff(buffType) == buff && GameplayOptimizer.BuffQueries == initialBuffs + 1,
                "single-method conflict leaves independent optimization active");
            long hits = GameplayOptimizer.FactQueries;
            foreign.Patch(getUnit.Method, postfix: new HarmonyMethod(typeof(GameplayChecks), nameof(Foreign)));
            check(getUnit(descriptor, buffType) == buff && foreignCalls == 3 && GameplayOptimizer.FactQueries == hits,
                "a later mod patch restores the original static unit fact lookup");
            check(get(buffType) == buff && GameplayOptimizer.FactQueries == hits + 1,
                "the distinct fact manager overload still works");
            foreign.Patch(AccessTools.PropertyGetter(typeof(EntityFactsManager), "List"),
                postfix: new HarmonyMethod(typeof(GameplayChecks), nameof(Foreign)));
            check(GameplayOptimizer.Unload() && GameplayOptimizer.Install(null) &&
                get(buffType) == buff && GameplayOptimizer.FactQueries == hits + 1,
                "a foreign fact source prevents optimization without invoking the patched list getter");
        }
        finally
        {
            GameplayOptimizer.Unload();
            foreign.UnpatchAll(foreign.Id);
            Main.RuntimeOptimizations = previous;
        }
    }
}
