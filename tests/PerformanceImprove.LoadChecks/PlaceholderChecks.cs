using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using HarmonyLib;
using Kingmaker;
using Kingmaker.AreaLogic.Cutscenes;
using Kingmaker.Blueprints;
using Kingmaker.Blueprints.Classes;
using Kingmaker.Designers.Mechanics.Facts;
using Kingmaker.EntitySystem;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.EntitySystem.Persistence.JsonUtility;
using Kingmaker.EntitySystem.Stats;
using Kingmaker.Items;
using Kingmaker.RuleSystem;
using Kingmaker.RuleSystem.Rules;
using Kingmaker.UnitLogic;
using Kingmaker.UnitLogic.Buffs.Blueprints;
using Kingmaker.UnitLogic.FactLogic;
using Kingmaker.UnitLogic.Parts;
using Lazy = PerformanceImprove.LoadCleanup.LazyPlaceholderLevelUp;

internal static class PlaceholderChecks
{
    internal static void Run(Action<bool, string> check)
    {
        var levels = new AddClassLevels { Levels = 2 };
        var characterClass = new BlueprintCharacterClass { AssetGuid = BlueprintGuid.Parse("6ab4526f94d2e3e439af0599a29b6675") };
        levels.CharacterClass = characterClass;
        var selection = new SelectionEntry();
        var feat = new BlueprintFeatureReference();
        Set(feat, "deserializedGuid", BlueprintGuid.Parse("d09b20029e9abfe4480b356c92095623"));
        Set(selection, "m_Features", new[] { feat });
        var choice = new BlueprintFeatureSelectionReference();
        Set(choice, "deserializedGuid", BlueprintGuid.Parse("247a4068296e8be42890143f451b4b45"));
        Set(selection, "m_Selection", choice);
        levels.Selections = new[] { selection };
        var crowd = new BlueprintUnit
        {
            AssetGuid = BlueprintGuid.Parse("6a4b1324c7eb87a49a9c781021734e72"),
            ComponentsArray = new BlueprintComponent[] { levels }
        };
        check(!Lazy.HasUnsafeDeferredFacts(crowd), "unmodified Drezen commoner passes the component check");
        check(Lazy.ApprovedLiving(crowd, levels), "original Drezen commoner matches the embedded GUID, class and level");
        selection.IsParametrizedFeature = true;
        check(!Lazy.ApprovedLiving(crowd, levels), "a changed commoner feat plan requires native activation");
        selection.IsParametrizedFeature = false;
        check(Lazy.MatchesPlaceholder("npc-01", crowd, "npc-01", crowd) &&
            !Lazy.MatchesPlaceholder("npc-01", crowd, "npc-02", crowd) &&
            !Lazy.MatchesPlaceholder("npc-01", crowd, "npc-01", new BlueprintUnit()) &&
            !Lazy.MatchesPlaceholder(null, crowd, null, crowd) &&
            !Lazy.MatchesPlaceholder("npc-01", null, "npc-01", null),
            "missing data, nested spawns and replacement blueprints cannot inherit a deferred scope");
        levels.Levels = 12;
        check(!Lazy.ApprovedLiving(crowd, levels), "mod-edited level counts keep native activation");
        levels.Levels = 2;
        levels.CharacterClass = new BlueprintCharacterClass { AssetGuid = BlueprintGuid.NewGuid() };
        check(!Lazy.ApprovedLiving(crowd, levels), "mod-edited character classes keep native activation");
        levels.CharacterClass = characterClass;
        crowd.ComponentsArray = new BlueprintComponent[] { levels, new AddLocalMapMarker() };
        check(!Lazy.ApprovedLiving(crowd, levels), "story markers override a commoner's catalog identity");
        crowd.ComponentsArray = new BlueprintComponent[] { levels, levels };
        check(!Lazy.ApprovedLiving(crowd, levels), "multi-class or duplicated level components are not deferred");
        crowd.ComponentsArray = new BlueprintComponent[] { levels, null };
        check(!Lazy.ApprovedLiving(crowd, levels), "damaged component arrays keep native activation");
        crowd.ComponentsArray = new BlueprintComponent[] { levels, new DeathOnLevelStacks() };
        check(Lazy.HasUnsafeDeferredFacts(crowd), "a previous safe result cannot hide later runtime death components");

        var unresolved = new BlueprintUnit { ComponentsArray = new BlueprintComponent[] { levels } };
        AccessTools.Field(typeof(BlueprintUnit), "m_AddFacts").SetValue(unresolved, new BlueprintUnitFactReference[] { null });
        check(Lazy.HasUnsafeDeferredFacts(unresolved), "an unresolved initial fact cannot be treated as harmless");
        var hurlun = new BlueprintUnit
        {
            AssetGuid = BlueprintGuid.Parse("91a49e80ba02793429d70c03547ce92f"),
            ComponentsArray = new BlueprintComponent[] { levels }
        };
        check(!Lazy.ApprovedLiving(hurlun, levels), "Hurlun_DH is excluded even if another mod strips his starting facts");
        var drain = new BlueprintBuff
        {
            AssetGuid = BlueprintGuid.Parse("df95c24fa8c51eb49b2595cf532d40ad"),
            ComponentsArray = new BlueprintComponent[] { new DeathOnLevelStacks() }
        };
        var fact = BlueprintReferenceBase.CreateTyped<BlueprintUnitFactReference>(drain);
        AccessTools.Property(typeof(BlueprintReferenceBase), "Cached").SetValue(fact, drain);
        levels.Levels = 13;
        AccessTools.Field(typeof(BlueprintUnit), "m_AddFacts").SetValue(hurlun, new[] { fact, fact });
        check(Lazy.HasUnsafeDeferredFacts(hurlun) && !Lazy.ApprovedLiving(hurlun, levels),
            "Defenders' Heart two-stack negative level scenario is rejected before class deferral");
        levels.Levels = 2;
        crowd.ComponentsArray = new BlueprintComponent[] { levels };
        VerifyActivation(check, crowd, hurlun, levels);
        AccessTools.Field(typeof(BlueprintUnit), "m_AddFacts").SetValue(crowd, new[] { fact });
        check(!Lazy.ApprovedLiving(crowd, levels), "an approved commoner cannot bypass the initial fact guard");
        crowd.AssetGuid = BlueprintGuid.NewGuid();
        AccessTools.Field(typeof(BlueprintUnit), "m_AddFacts").SetValue(crowd, Array.Empty<BlueprintUnitFactReference>());
        check(!Lazy.ApprovedLiving(crowd, levels), "an unknown mod unit with the same class and levels stays native");
        check(Lazy.ApprovedLiving(crowd, levels, civilian: true),
            "an explicitly peaceful civilian with a safe plan needs no fixed unit ID");
        Set(feat, "deserializedGuid", BlueprintGuid.NewGuid());
        check(!Lazy.ApprovedLiving(crowd, levels, civilian: true), "a peaceful flag never bypasses an unknown feat");
    }

    private static T Empty<T>() => (T)FormatterServices.GetUninitializedObject(typeof(T));
    private static void Set(object obj, string name, object value) =>
        (AccessTools.Field(obj.GetType(), name) ?? AccessTools.Field(obj.GetType(), "<" + name + ">k__BackingField")).SetValue(obj, value);

    private static bool SkipGetter() => false;
    private static Game game;
    private static bool GetGame(ref Game __result) { __result = game; return false; }
    private static bool GetPlayer(ref Player __result) { __result = Empty<Player>(); return false; }
    private static bool native;
    private static int restoredLevels;
    private static string order;
    private static void Equip() => order += "equip ";
    private static void Restore() => order += "brain ";
    private static bool Replenish(UnitDescriptor unit)
    {
        order += "rest ";
        unit.Brain.RestoreAvailableActions();
        return false;
    }
    private static bool SimulateNative(AddClassLevels __instance)
    {
        native = true;
        if (game != null) restoredLevels = ReadLevels(__instance);
        return false;
    }

    private static int ReadLevels(AddClassLevels levels) =>
        (int)AccessTools.DeclaredMethod(typeof(AddClassLevels), "GetLevels").Invoke(levels, null);

    private static UnitEntityData Activate(BlueprintUnit bp, AddClassLevels levels, bool dead = false, bool drained = false,
        bool optimized = true, bool civilian = true, bool missingHp = false)
    {
        var unit = Empty<UnitEntityData>();
        Set(unit, "UniqueId", "npc-01");
        Set(unit, "Parts", new EntityPartsManager(unit));
        if (drained)
            ((IList)AccessTools.Field(typeof(EntityPartsManager), "m_Parts").GetValue(unit.Parts)).Add(Empty<UnitPartNegativeLevels>());
        unit.Descriptor = Empty<UnitDescriptor>();
        Set(unit.Descriptor, "Unit", unit);
        Set(unit.Descriptor, "OriginalBlueprint", bp);
        Set(unit.Descriptor, "State", Empty<UnitState>());
        Set(unit.Descriptor, "Progression", Empty<UnitProgressionData>());
        Set(unit.Progression, "m_CharacterLevel", 0);
        Set(unit.Progression, "m_MythicLevel", 0);
        Set(unit.Descriptor, "Stats", Empty<CharacterStats>());
        Set(unit.Stats, "HitPoints", Empty<ModifiableValueHitPoints>());
        Set(unit.Stats.HitPoints, "m_BaseValue", 10);
        Set(unit.Stats.HitPoints, "ModifiedValueRaw", 10);
        if (missingHp) Set(unit.Stats, "HitPoints", null);
        var fact = Empty<MainUnitFact>();
        Set(fact, "Manager", new EntityFactsManager(unit));
        var runtime = levels.CreateRuntimeFactComponent();
        runtime.Setup(levels);
        Set(runtime, "Fact", fact);

        var placeholder = Empty<UnitPlaceholderEntityData>();
        Set(placeholder, "m_Blueprint", bp);
        Set(placeholder, "m_Id", unit.UniqueId);
        Set(placeholder, "m_Faction", new BlueprintFaction { Peaceful = civilian });
        Set(placeholder, "m_IsInGame", true);
        Set(placeholder, "m_IsOptimizedHide", optimized);
        Set(placeholder, "m_IsFinallyDead", dead);
        object[] args = { placeholder, null };
        AccessTools.Method(typeof(Lazy), "BecomeUnitPrefix").Invoke(null, args);
        native = false;
        try { runtime.Activate(); }
        finally { AccessTools.Method(typeof(Lazy), "BecomeUnitFinalizer").Invoke(null, new[] { args[1], unit }); }
        return unit;
    }

    private static void VerifyActivation(Action<bool, string> check, BlueprintUnit crowd, BlueprintUnit hurlun, AddClassLevels levels)
    {
        var harness = new Harmony("checks.placeholder");
        var saved = (Lazy.Enabled, Lazy.LivingSuspended, Lazy.Faults, Lazy.LastError, Lazy.ProtectedLiving,
            Lazy.DeferredUnits, Lazy.DeferredComponents, Lazy.DeferredHub, Lazy.DeferredDead, Lazy.MaterializedUnits);
        try
        {
            check(Lazy.Initialize(null, true), "install the real placeholder guards for activation checks");
            WrathDeferredNpcViews.NpcDiagnostics.Enabled = true;
            void Skip(Type type, string name) => harness.Patch(AccessTools.PropertyGetter(type, name),
                prefix: new HarmonyMethod(typeof(PlaceholderChecks), nameof(SkipGetter)));
            harness.Patch(AccessTools.PropertyGetter(typeof(Game), "Instance"),
                prefix: new HarmonyMethod(typeof(PlaceholderChecks), nameof(GetGame)));
            harness.Patch(AccessTools.PropertyGetter(typeof(Game), "Player"),
                prefix: new HarmonyMethod(typeof(PlaceholderChecks), nameof(GetPlayer)));
            Skip(typeof(BlueprintUnit), "IsCompanion");
            Skip(typeof(UnitEntityData), "IsMainCharacter");
            Skip(typeof(UnitEntityData), "IsPlayerFaction");
            Skip(typeof(UnitEntityData), "IsDirectlyControllable");
            Skip(typeof(UnitDescriptor), "IsEssentialForGame");
            Skip(typeof(UnitDescriptor), "UseClassEquipment");
            // Only reached when the real prefix allows leveling. Return silently without granting levels.
            harness.Patch(AccessTools.DeclaredMethod(typeof(AddClassLevels), "OnActivate"),
                prefix: new HarmonyMethod(typeof(PlaceholderChecks), nameof(SimulateNative)) { after = new[] { Lazy.Owner } });
            levels.Levels = 13;
            check(!Lazy.HasDeferred(Activate(hurlun, levels)) && native, "Hurlun keeps native activation");
            check(WrathDeferredNpcViews.NpcDiagnostics.Recent()[0].State == "level_protected",
                "a protected story unit is visible in opt-in NPC diagnostics");
            check(!Lazy.HasDeferred(Activate(hurlun, levels, dead: true)) && native, "a saved death flag cannot bypass level drain protection");
            levels.Levels = 2;
            VerifyBudget(check, crowd, levels);
            check(!Lazy.HasDeferred(Activate(crowd, levels, missingHp: true)) && native && Lazy.Faults == saved.Faults,
                "partial spawn data leaves no ghost entry after native activation");
            check(!Lazy.HasDeferred(Activate(crowd, levels, drained: true)) && native, "runtime negative levels block an approved commoner");
            check(!Lazy.HasDeferred(Activate(crowd, levels, optimized: false, civilian: false)) && native,
                "visible potentially combat-capable NPCs need the native optimized-hide flag to defer");
            var unit = Activate(crowd, levels, optimized: false);
            check(Lazy.HasDeferred(unit) && !native && Lazy.Faults == saved.Faults, "real MainUnitFact activation defers a healthy commoner");
            var other = Activate(crowd, levels, civilian: false);
            check(Lazy.PendingLevels == 2 && WrathDeferredNpcViews.NpcDiagnostics.Pending().Length == 2,
                "pending diagnostics identify both deferred units without triggering activation");
            var scene = new SceneEntitiesState("test");
            Set(unit, "HoldingState", scene);
            Set(other, "HoldingState", scene);
            scene.AllEntityData.AddRange(new[] { unit, other });
            Set(unit, "OptimizationLevel", OptimizationLevel.AliveOnly);
            // Keep the game serializer out of the test. The mod must finish leveling before it runs.
            harness.Patch(AccessTools.DeclaredMethod(typeof(SceneEntitiesState), "PreSave"),
                prefix: new HarmonyMethod(typeof(PlaceholderChecks), nameof(SkipGetter)) { priority = Priority.Last });
            game = Empty<Game>();
            try
            {
                Set(game, "Rulebook", new Rulebook());
                var summon = Empty<RuleSummonUnit>();
                Set(summon, "Level", 17);
                game.Rulebook.Context.PushEvent(summon);
                check(ReadLevels(levels) == 17, "ordinary summoning keeps the native summon level override");
                scene.PreSave();
                check(restoredLevels == 2 && ReadLevels(levels) == 17,
                    "a deferred commoner never takes the surrounding summon's level");
            }
            finally { game = null; }
            check(native && !Lazy.HasDeferred(unit) && Lazy.HasDeferred(other),
                "pre-save materializes a full unit without leveling a compact placeholder");
            check(Lazy.PendingLevels == 1 && WrathDeferredNpcViews.NpcDiagnostics.Recent()[0].State == "level_failed",
                "a failed level-up is attributed to its trigger and removed from pending diagnostics");
            var converter = AccessTools.DeclaredMethod(typeof(SceneEntitiesStateConverter), "TryCreatePlaceholder");
            check(Harmony.GetPatchInfo(converter)?.Owners.Contains(Lazy.Owner) != true,
                "background JSON serialization never triggers deferred class activation");
            check(native && !Lazy.HasDeferred(unit) && Lazy.LivingSuspended && Lazy.Faults == saved.Faults + 1 &&
                Lazy.LastError is InvalidOperationException && unit.Progression.CharacterLevel == 0 && Lazy.MaterializedUnits == saved.MaterializedUnits,
                "silent level-zero activation suspends living deferral without counting a success");
            check(!Lazy.HasDeferred(Activate(crowd, levels)) && native, "new living commoners stay native after suspension");
            check(Lazy.HasDeferred(Activate(crowd, levels, dead: true)) && !native, "safe dead units remain eligible after suspension");
            Set(other, "IsDisposed", true);
            Lazy.Configure(false);
            check(!Lazy.HasDeferred(other) && (int)AccessTools.Field(typeof(Lazy), "activeDeferredCount").GetValue(null) == 0,
                "disabling the feature drops expired entries and clears the global fast-path counter");
        }
        finally
        {
            WrathDeferredNpcViews.NpcDiagnostics.Enabled = false;
            AccessTools.Method(typeof(Lazy), "ResetTracking").Invoke(null, null);
            Lazy.Unload();
            harness.UnpatchAll(harness.Id);
            AccessTools.Property(typeof(Lazy), "LivingSuspended").SetValue(null, saved.LivingSuspended);
            (Lazy.Enabled, _, Lazy.Faults, Lazy.LastError, Lazy.ProtectedLiving, Lazy.DeferredUnits, Lazy.DeferredComponents,
                Lazy.DeferredHub, Lazy.DeferredDead, Lazy.MaterializedUnits) = saved;
        }
        check(!Harmony.HasAnyPatches(harness.Id) && !Harmony.HasAnyPatches(Lazy.Owner) &&
            Lazy.LivingSuspended == saved.LivingSuspended && Lazy.Faults == saved.Faults,
            "placeholder activation checks restore runtime guards, counters and Harmony owners");
    }

    private static void VerifyBudget(Action<bool, string> check, BlueprintUnit crowd, AddClassLevels levels)
    {
        var harness = new Harmony("checks.placeholder.budget");
        long restored = Lazy.MaterializedUnits;
        long budgeted = Lazy.BudgetedLevels;
        try
        {
            var replenish = AccessTools.Method(typeof(UnitHelper), "Replenish", new[] { typeof(UnitDescriptor) });
            var restore = AccessTools.Method(typeof(UnitBrain), "RestoreAvailableActions");
            var calls = PatchProcessor.GetOriginalInstructions(replenish).Select(c => c.operand).OfType<MethodInfo>().ToList();
            check(calls.Last() == restore && calls.Any(m => m.Name == "Restore") &&
                calls.Any(m => m.Name == "Rest") && calls.Any(m => m.Name == "RaiseEvent"),
                "native replenishment processes resources, spell rest and events before the final AI restore");
            harness.Patch(replenish, prefix: new HarmonyMethod(typeof(PlaceholderChecks), nameof(Replenish)));
            harness.Patch(restore, prefix: new HarmonyMethod(typeof(PlaceholderChecks), nameof(Restore)));
            harness.Patch(AccessTools.Method(typeof(Lazy), "TryReequipDeferredBlueprintItems"),
                prefix: new HarmonyMethod(typeof(PlaceholderChecks), nameof(Equip)));
            UnitEntityData Create()
            {
                var unit = Activate(crowd, levels);
                Set(unit, "m_IsInGame", true);
                Set(unit.Descriptor, "Brain", new UnitBrain());
                Set(unit.Descriptor, "m_Spellbooks", Activator.CreateInstance(AccessTools.Field(typeof(UnitDescriptor), "m_Spellbooks").FieldType));
                Set(unit.Progression, "m_CharacterLevel", 2);
                return unit;
            }
            var nearby = Create();
            var actor = Create();
            var first = Create();
            var second = Create();
            var scan = AccessTools.Method(typeof(Lazy), "MaterializeTracked");
            Predicate<UnitEntityData> distant = u => !ReferenceEquals(u, nearby);
            order = "";
            scan.Invoke(null, new object[] { "player_combat", null, distant });
            check(!Lazy.HasDeferred(nearby) && Lazy.HasDeferred(actor) && Lazy.PendingLevels == 3 &&
                Lazy.MaterializedUnits == restored + 1, "combat immediately levels a nearby NPC while queuing distant civilians " + Lazy.LastError);
            check(order == "equip rest brain ", "one AI restore follows equipment and resource events, observed " + order);
            scan.Invoke(null, new object[] { "player_combat", null, distant });
            check(((ICollection)AccessTools.Field(typeof(Lazy), "budget").GetValue(null)).Count == 3,
                "repeated combat never duplicates the weak leveling queue");
            AccessTools.Method(typeof(Lazy), "ActorPrefix").Invoke(null, new object[] { actor, null });
            check(!Lazy.HasDeferred(actor) && Lazy.PendingLevels == 2,
                "a named cutscene actor bypasses the combat budget even when its player is unavailable");
            AccessTools.Method(typeof(Lazy), "DrainBudget").Invoke(null, null);
            check(Lazy.BudgetedLevels == budgeted + 1 && !Lazy.HasDeferred(first) && Lazy.HasDeferred(second),
                "one budget slot skips stale actors and levels a single civilian");
            var items = Empty<ItemsCollection>();
            Set(items, "m_Items", new System.Collections.Generic.List<ItemEntity> { Empty<ItemEntitySimple>() });
            Set(second.Descriptor, "m_Inventory", items);
            order = "";
            Lazy.FlushAll("unload");
            check(order == "brain equip rest brain ", "an NPC with items keeps both AI refreshes around equipment and rest");
            check(Lazy.PendingLevels == 0 && Lazy.MaterializedUnits == restored + 4 &&
                ((ICollection)AccessTools.Field(typeof(Lazy), "budget").GetValue(null)).Count == 0,
                "forced unload restores pending civilians synchronously and clears the budget");
        }
        finally
        {
            Lazy.MaterializedUnits = restored;
            AccessTools.Property(typeof(Lazy), "BudgetedLevels").SetValue(null, budgeted);
            harness.UnpatchAll(harness.Id);
        }
    }
}
