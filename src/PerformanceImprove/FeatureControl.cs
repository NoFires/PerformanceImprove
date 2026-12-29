using System;

namespace PerformanceImprove
{
    internal sealed class FeatureSlot
    {
        private readonly Func<bool> initialize, unload;
        private readonly Func<bool, bool> toggle;
        private readonly Action<float> update;
        internal bool Initialized { get; private set; }
        internal bool Active { get; private set; }
        internal string Error { get; private set; }
        internal FeatureSlot(Func<bool> initialize, Func<bool, bool> toggle, Func<bool> unload, Action<float> update)
        { this.initialize = initialize; this.toggle = toggle; this.unload = unload; this.update = update; }
        internal bool Set(bool value)
        {
            if (value == Active) { Error = null; return true; }
            try
            {
                bool ok = value && !Initialized ? initialize() : toggle(value);
                if (!ok) { Error = value ? "Initialization/activation rejected; see UMM log." : "Disable rejected; pending work retained."; return false; }
                if (value) Initialized = true;
                Active = value; Error = null; return true;
            }
            catch (Exception ex) { Error = ex.ToString(); return false; }
        }
        internal void Tick(float delta) { if (Active) update(delta); }
        internal bool Unload()
        {
            if (!Initialized) return true;
            try
            {
                if (!unload()) { Error = "Unload rejected; pending work retained."; return false; }
                Active = Initialized = false; Error = null; return true;
            }
            catch (Exception ex) { Error = ex.ToString(); return false; }
        }
    }

    internal sealed class FeatureGroup
    {
        internal readonly FeatureSlot FriendlyAuraScans;
        internal string FriendlyAuraError => FriendlyAuraScans.Active || FriendlyAuraScans.Error != null
            ? FriendlyAuraScansPatch.Conflict ?? FriendlyAuraScans.Error : null;
        internal readonly FeatureSlot Lifecycle, Npc, Merchant, Diagnostics, LoadCleanup, Spellbook, Progression;
        internal readonly FeatureSlot LazyPartyBuffs;
        internal bool Enabled { get; private set; }
        internal FeatureGroup(FeatureSlot lifecycle, FeatureSlot npc,
            FeatureSlot merchant = null, FeatureSlot diagnostics = null,
            FeatureSlot loadCleanup = null,
            FeatureSlot friendlyAuraScans = null,
            FeatureSlot spellbook = null,
            FeatureSlot progression = null,
            FeatureSlot lazyPartyBuffs = null)
        {
            Lifecycle = lifecycle;
            Npc = npc;
            Merchant = merchant;
            Diagnostics = diagnostics;
            LoadCleanup = loadCleanup;
            FriendlyAuraScans = friendlyAuraScans ?? new FeatureSlot(
                FriendlyAuraScansPatch.Install, FriendlyAuraScansPatch.Toggle, FriendlyAuraScansPatch.Unload, _ => { });
            Spellbook = spellbook;
            Progression = progression;
            LazyPartyBuffs = lazyPartyBuffs ?? new FeatureSlot(
                LazyPartyBuffsPatch.Install, LazyPartyBuffsPatch.Toggle, LazyPartyBuffsPatch.Unload, _ => { });
        }
        internal bool Enable(bool lifecycle, bool npc, bool merchant = false, bool diagnostics = false, bool loadCleanup = false,
            bool spellbook = false, bool progression = false)
        {
            // The session header records the actual replay patch state, including failed installs.
            if (spellbook) Spellbook?.Set(true);
            if (diagnostics) Diagnostics?.Set(true);
            // The load-cleanup patch has no dependency on the other features; install it before any area load starts.
            if (loadCleanup) LoadCleanup?.Set(true);
            if (lifecycle) Lifecycle.Set(true);
            if (npc) Npc.Set(true);
            if (merchant) Merchant?.Set(true);
            if (progression) Progression?.Set(true);
            // One feature may remain usable if another's runtime layout is incompatible.
            Enabled = FriendlyAuraScans.Active || !(lifecycle || npc || merchant || diagnostics || loadCleanup || spellbook || progression) ||
                Lifecycle.Active || Npc.Active || Merchant?.Active == true || LoadCleanup?.Active == true ||
                LazyPartyBuffs.Active || Spellbook?.Active == true || Progression?.Active == true || Diagnostics?.Active == true;
            return Enabled;
        }
        internal bool Disable(Func<bool> stopDispatcher = null)
        {
            // Restore models first and keep observing until teardown finishes.
            var slots = new[] { Npc, Merchant, LoadCleanup, Lifecycle, LazyPartyBuffs, Spellbook, Progression, Diagnostics };
            int stopped = 0;
            bool restoreScans = false;
            foreach (var slot in slots)
            {
                if (slot?.Active != true) continue;
                if (!slot.Set(false)) return RollBack();
                slots[stopped++] = slot;
            }
            if (FriendlyAuraScans.Active)
            {
                if (!FriendlyAuraScans.Set(false)) return RollBack();
                restoreScans = true;
            }
            if (stopDispatcher?.Invoke() == false) return RollBack();
            Enabled = false;
            return true;

            bool RollBack()
            {
                if (restoreScans) FriendlyAuraScans.Set(true);
                // The new session header must see the restored spellbook patch.
                bool reopenLog = stopped > 0 && slots[stopped - 1] == Diagnostics;
                if (reopenLog) stopped--;
                while (stopped > 0) slots[--stopped].Set(true);
                if (reopenLog) Diagnostics.Set(true);
                return false;
            }
        }
        internal bool Unload()
        {
            if (!Npc.Unload() || !(Merchant?.Unload() ?? true) || !(LoadCleanup?.Unload() ?? true) || !Lifecycle.Unload()) return false;
            if (!LazyPartyBuffs.Unload()) return false;
            if (Spellbook?.Unload() == false || Progression?.Unload() == false || Diagnostics?.Unload() == false) return false;
            if (!FriendlyAuraScans.Unload()) return false;
            Enabled = false; return true;
        }
        internal void Tick(float delta) { if (Enabled) { Lifecycle.Tick(delta); Npc.Tick(delta); Merchant?.Tick(delta); LoadCleanup?.Tick(delta); Diagnostics?.Tick(delta); } }
    }
}
