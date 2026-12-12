using System;

namespace PerformanceImprove
{
    internal enum Preset { Conservative, Balanced, Aggressive, Custom }

    // Only these values participate. Personal, diagnostic and save-changing options stay separate.
    public sealed class PerformanceProfile
    {
        public bool SaveGc, SkipFirst, SmartUnload, FastTexture, Progression, LazyLevels, Adaptive;
        public bool AllNpcs, Atlases, Portraits;
        public int Burst;
        public float Radius;

        internal static PerformanceProfile Capture(Configuration c) => new PerformanceProfile
        {
            SaveGc = c.SkipSaveGc, SkipFirst = c.SkipFirstCleanupOnSaveLoad, SmartUnload = c.DeferAreaAssetUnload,
            FastTexture = c.FastTextureWait, Progression = c.FastProgressionPanel, LazyLevels = c.LazyPlaceholderLevelUp,
            Adaptive = c.AdaptiveNpcWarmup, AllNpcs = c.Npc.AllNonPartyNpcs, Atlases = c.ReuseCharacterAtlases,
            Portraits = c.FastCustomNpcPortraits, Burst = c.TextureWaitBurst, Radius = c.Npc.PrewarmRadius
        };

        internal void Restore(Configuration c)
        {
            c.SkipSaveGc = SaveGc;
            c.SkipFirstCleanupOnSaveLoad = SkipFirst;
            c.DeferAreaAssetUnload = SmartUnload;
            c.FastTextureWait = FastTexture;
            c.FastProgressionPanel = Progression;
            c.LazyPlaceholderLevelUp = LazyLevels;
            c.AdaptiveNpcWarmup = Adaptive;
            c.Npc.AllNonPartyNpcs = AllNpcs;
            c.ReuseCharacterAtlases = Atlases;
            c.FastCustomNpcPortraits = Portraits;
            c.TextureWaitBurst = Math.Max(1, Math.Min(8, Burst));
            c.Npc.PrewarmRadius = float.IsNaN(Radius) || float.IsInfinity(Radius) ? 45 : Math.Max(25, Math.Min(100, Radius));
        }

        internal static void Apply(Configuration c, Preset preset)
        {
            if (preset == Preset.Custom)
            {
                c.BeforePreset?.Restore(c);
                c.BeforePreset = null;
                return;
            }
            c.BeforePreset ??= Capture(c);
            bool safe = preset == Preset.Conservative;
            bool fast = preset == Preset.Aggressive;
            c.SkipSaveGc = c.SkipFirstCleanupOnSaveLoad = c.DeferAreaAssetUnload = !safe;
            c.FastTextureWait = c.LazyPlaceholderLevelUp = c.Npc.AllNonPartyNpcs = !safe;
            c.ReuseCharacterAtlases = c.FastCustomNpcPortraits = c.FastProgressionPanel = fast;
            c.AdaptiveNpcWarmup = true;
            c.TextureWaitBurst = fast ? 6 : 4;
            c.Npc.PrewarmRadius = safe ? 55 : fast ? 35 : 45;
        }
    }
}
