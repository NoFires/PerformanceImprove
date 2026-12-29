using System;
using System.Collections;
using Kingmaker.Blueprints;
using PerformanceImprove.LoadCleanup;

internal static class CodexIndexChecks
{
    internal static void Run(Action<bool, string> check, IList abilities, Action<SimpleBlueprint> add, SimpleBlueprint replacement)
    {
        // A same-length replacement distinguishes a rebuilt index from a stale one.
        var first = (SimpleBlueprint)abilities[0];
        abilities[0] = replacement;
        FastBlueprintLoading.ReleaseStartupCaches();
        FastBlueprintLoading.ReleaseStartupCaches();
        check(abilities.Count == 2 && ReferenceEquals(abilities[0], replacement),
            "releasing Codex indexes twice preserves the mod's list");
        add(replacement);
        add(first);
        add(first);
        check(abilities.Count == 3 && ReferenceEquals(abilities[2], first),
            "late Codex additions rebuild from current entries and still deduplicate");
    }
}
