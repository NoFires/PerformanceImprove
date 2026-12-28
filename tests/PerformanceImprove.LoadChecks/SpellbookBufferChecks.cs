using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using HarmonyLib;
using Kingmaker.EntitySystem;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.UnitLogic.Abilities.Blueprints;
using PerformanceImprove;

internal static class SpellbookBufferChecks
{
    private static T Empty<T>() => (T)FormatterServices.GetUninitializedObject(typeof(T));

    private static UnitEntityData Preview()
    {
        var unit = Empty<UnitEntityData>();
        object reference = default(EntityRef<UnitEntityData>);
        AccessTools.Field(reference.GetType(), "Id").SetValue(reference, "preview-source");
        unit.PreviewOf = (EntityRef<UnitEntityData>)reference;
        return unit;
    }

    private static List<AbilityData> Known(int count)
    {
        var field = AccessTools.Field(typeof(AbilityData), "Blueprint");
        var list = new List<AbilityData>(count);
        for (int i = 0; i < count; i++)
        {
            var data = Empty<AbilityData>();
            field.SetValue(data, Empty<BlueprintAbility>());
            list.Add(data);
        }
        return list;
    }

    private static long Index(UnitEntityData unit, List<AbilityData> list)
    {
        SpellbookCopy.BeginCopy(unit, out var scope);
        try
        {
            var spell = list[0].Blueprint;
            if (scope.TryFind(list, spell, out _)) throw new Exception("first query must be native");
            long before = GC.GetAllocatedBytesForCurrentThread();
            if (!scope.TryFind(list, spell, out var found) || !ReferenceEquals(list[0], found))
                throw new Exception("preview spell index lost the first matching entry");
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }
        finally { SpellbookCopy.EndCopy(scope); }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] Seed()
    {
        var target = Preview();
        var list = Known(128);
        Index(target, list);
        return new[] { new WeakReference(target), new WeakReference(list), new WeakReference(list[0]), new WeakReference(list[0].Blueprint) };
    }

    internal static void Run(Action<bool, string> check)
    {
        bool original = Main.RuntimeOptimizations;
        SpellbookCopy.Toggle(true);
        try
        {
            var target = Preview();
            var list = Known(128);
            Main.RuntimeOptimizations = false;
            Index(target, list);
            long baseline = Index(target, list);
            Main.RuntimeOptimizations = true;
            var refs = Seed();
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            check(Array.TrueForAll(refs, weak => !weak.IsAlive), "idle spell buffer releases the target, list, abilities and blueprints");
            long reused = Index(target, list);
            check(baseline > 0 && reused == 0, $"128 known spells, second lookup index allocations off/on {baseline}/{reused} bytes");

            SpellbookCopy.BeginCopy(target, out var outer);
            try
            {
                var spell = list[0].Blueprint;
                outer.TryFind(list, spell, out _);
                outer.TryFind(list, spell, out _);
                Index(target, Known(128));
                check(outer.TryFind(list, spell, out var found) && ReferenceEquals(found, list[0]),
                    "nested copies do not repurpose the active spell buffer");
                var large = Known(1025);
                outer.TryFind(large, large[0].Blueprint, out _);
                outer.TryFind(large, large[0].Blueprint, out _);
                outer.TryFind(list, spell, out _);
            }
            finally { SpellbookCopy.EndCopy(outer); }
            check(Index(target, list) > 0, "an oversized index is discarded even after a smaller list replaces it");
            check(Index(target, list) == 0, "a bounded preview index can be reused again");
            SpellbookCopy.Toggle(false);
            SpellbookCopy.Toggle(true);
            check(Index(target, list) > 0, "disabling spell replay releases its retained buffer");
        }
        finally
        {
            SpellbookCopy.Toggle(false);
            Main.RuntimeOptimizations = original;
        }
    }
}
