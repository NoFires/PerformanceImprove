using System;
using System.Collections.Generic;

namespace WrathDeferredNpcViews
{
    // Explicit fallback allowlist for the optional narrow mode. Broad mode accepts normal NPC blueprints.
    internal static class Policy
    {
        internal const string AreaId = "2570015799edf594daf2f076f2f975d8";
        internal const string StoryReturnAreaId = "83a099db95e0e6e4485a20b10ce7c28d";
        internal static readonly HashSet<string> Blueprints = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "6a4b1324c7eb87a49a9c781021734e72", // CommonerFemale01
            "d5eda4da29581a54f883e880c8aeffe4", // CommonerFemale02
            "5203bf31ea57c2240834c14fc6b1e0a1", // CommonerMale01
            "929ba2ebb9c92974ca6a35c73582f671", // CommonerMale02
        };
        internal static bool Allowed(string area, string blueprint, bool allNpcs = true) =>
            string.Equals(area, AreaId, StringComparison.OrdinalIgnoreCase) && Guid.TryParseExact(blueprint, "N", out var parsed) && parsed != Guid.Empty &&
            (allNpcs || Blueprints.Contains(blueprint));
        // No blanket chapter-four exclusion: the actual area variant and combat/script state are decisive.
        internal static bool KnownChapter(int chapter) => chapter >= 3 && chapter <= 6;

        internal static bool NeedsFull(bool safe, bool hasAnchors, bool hasCamera, bool cameraNear,
            double distanceSquared, double radius) =>
            !safe || !hasAnchors || !hasCamera || cameraNear || double.IsNaN(distanceSquared) || double.IsInfinity(distanceSquared) ||
            distanceSquared < 0 || distanceSquared <= radius * radius;

        internal static bool AllowedArea(string areaGuid, bool hideParty, int chapter, bool allPeacefulAreas)
        {
            if (string.IsNullOrEmpty(areaGuid) || hideParty) return false;
            if (!allPeacefulAreas)
                return string.Equals(areaGuid, AreaId, StringComparison.OrdinalIgnoreCase) && KnownChapter(chapter);
            return !string.Equals(areaGuid, StoryReturnAreaId, StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsNonHostileFaction(
            bool hasFaction,
            bool directlyControllable,
            bool isPlayerFaction,
            bool alwaysEnemy,
            bool enemyForEveryone,
            bool attacksPlayer,
            bool unitAttacksPlayer) =>
            hasFaction && !directlyControllable && !isPlayerFaction &&
            !alwaysEnemy && !enemyForEveryone && !attacksPlayer && !unitAttacksPlayer;

        internal static bool EligiblePlaceholderView(
            bool deferPlaceholders,
            bool allPeacefulAreas,
            bool isDrezenArea,
            bool isInGame,
            bool isFinallyDead,
            bool isOptimizedHide,
            bool hasVendorTable,
            bool hasDoll,
            bool hasRagdoll,
            bool hasDismemberment,
            bool hasBlueprint,
            bool isCompanion,
            bool isNonHostileFaction,
            bool hasRoaming = false) =>
            deferPlaceholders && hasBlueprint && isInGame && !isFinallyDead &&
            !hasVendorTable && !hasDoll && !hasRagdoll && !hasDismemberment && !hasRoaming &&
            !isCompanion && isNonHostileFaction &&
            (isOptimizedHide || (!allPeacefulAreas && isDrezenArea));

        internal static bool ShouldCutsceneTripBarrier(
            bool hasPlayer,
            bool hasCutscene,
            bool lockControls,
            bool exclusive,
            bool isBackground)
        {
            if (!hasPlayer || !hasCutscene) return true;
            return lockControls || exclusive;
        }

        internal static bool ShouldCutsceneRequireActor(
            bool deferPlaceholders,
            bool hasPlayerData,
            bool hasCutscene,
            bool lockControls,
            bool exclusive,
            bool isBackground) =>
            !deferPlaceholders || ShouldCutsceneTripBarrier(hasPlayerData, hasCutscene, lockControls, exclusive, isBackground);

        internal static bool ShouldEvaluatorForceRestore(
            bool deferPlaceholders,
            bool loading,
            bool inCutsceneContext,
            bool cutsceneBlocks)
        {
            if (!deferPlaceholders) return true;
            if (loading) return false;
            if (inCutsceneContext && !cutsceneBlocks) return false;
            return true;
        }

        internal const double IngameCooldownSeconds = 0.08;
        internal const double IngameViewportCooldownSeconds = 0.035;
        internal const double IngameBusyBackoffSeconds = 0.05;
        internal const double IngameSlowFrameThresholdSeconds = 0.025;
        internal const double IngameSlowFrameBackoffSeconds = 0.12;
        internal const double IdleScanIntervalSeconds = 0.1;

        internal enum WarmKind
        {
            None = 0,
            OffscreenPrewarm = 1,
            Viewport = 2,
            Urgent = 3
        }

        internal static bool ShouldDeferNonUrgentWarm(float frameDeltaSeconds, int atlasRequestsPending, int dxtRequestsPending)
        {
            if (!float.IsNaN(frameDeltaSeconds) && !float.IsInfinity(frameDeltaSeconds) &&
                frameDeltaSeconds > IngameSlowFrameThresholdSeconds)
                return true;
            return atlasRequestsPending > 0 || dxtRequestsPending > 0;
        }

        internal static double NextIngameScanDelay(WarmKind warmedKind, bool deferredForBackpressure, float frameDeltaSeconds)
        {
            if (warmedKind == WarmKind.Urgent) return 0.0;
            if (warmedKind == WarmKind.Viewport) return IngameViewportCooldownSeconds;
            if (warmedKind == WarmKind.OffscreenPrewarm) return IngameCooldownSeconds;
            if (deferredForBackpressure)
            {
                return (!float.IsNaN(frameDeltaSeconds) && !float.IsInfinity(frameDeltaSeconds) &&
                        frameDeltaSeconds > IngameSlowFrameThresholdSeconds)
                    ? IngameSlowFrameBackoffSeconds
                    : IngameBusyBackoffSeconds;
            }
            return IdleScanIntervalSeconds;
        }
    }
}
