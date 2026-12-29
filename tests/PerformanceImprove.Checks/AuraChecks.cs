using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Serialization;
using HarmonyLib;
using Kingmaker.Blueprints.Classes.Spells;
using Kingmaker.EntitySystem;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.UnitLogic;
using Kingmaker.UnitLogic.Abilities.Blueprints;
using Kingmaker.UnitLogic.Mechanics;
using Kingmaker.Utility;
using Aura = PerformanceImprove.FriendlyAuraScansPatch;
using Area = Kingmaker.EntitySystem.Entities.AreaEffectEntityData;
using Unit = Kingmaker.EntitySystem.Entities.UnitEntityData;

internal static class AuraChecks
{
    private const string Owner = "PerformanceImprove.FriendlyAuraScans";
    private static readonly MethodInfo Update = AccessTools.DeclaredMethod(typeof(Area), "UpdateUnit");
    private static readonly MethodInfo Resist = AccessTools.DeclaredMethod(typeof(Area), "TryOvercomeSpellResistance");
    private static T Blank<T>() => (T)FormatterServices.GetUninitializedObject(typeof(T));
    private static void Set(object obj, string field, object value) => AccessTools.Field(obj.GetType(), field).SetValue(obj, value);

    internal static void Run(Action<bool, string> check)
    {
        var group = new PerformanceImprove.FeatureGroup(null, null);
        var scans = group.FriendlyAuraScans;
        var foreign = new Harmony("AuraChecks.Foreign");
        var prefix = new HarmonyMethod(typeof(AuraChecks), nameof(OtherMod));
        try
        {
            check(scans.Set(true), group.FriendlyAuraError ?? "aura optimization installs");
            var targets = Harmony.GetAllPatchedMethods().Where(m => Harmony.GetPatchInfo(m).Owners.Contains(Owner)).ToList();
            check(targets.Count == 2 && targets.Contains(Update) && targets.Contains(Resist),
                "leave native scans, search radius, movement, teleport and round refresh untouched");
            CheckResistance(check);
            foreign.Patch(Update, prefix: prefix);
            check(group.FriendlyAuraError?.Contains("UpdateUnit") == true, "yield on a later Harmony rebuild");
            check(scans.Set(false) && !Harmony.HasAnyPatches(Owner) && Harmony.HasAnyPatches(foreign.Id),
                "unload only our own hooks");
            check(!scans.Set(true) && !Harmony.HasAnyPatches(Owner) &&
                group.FriendlyAuraError == PerformanceImprove.Main.LastLog, "foreign hook blocks installation cleanly");
            check(scans.Set(false) && group.FriendlyAuraError == null, "clear rejected selection warning");
            foreign.UnpatchAll(foreign.Id);
            foreign.Patch(Resist, prefix: prefix);
            check(!scans.Set(true) && !Harmony.HasAnyPatches(Owner) &&
                group.FriendlyAuraError?.Contains(Resist.Name) == true, "resistance conflict leaves both methods native");
            foreign.UnpatchAll(foreign.Id);
            check(scans.Set(true) && group.FriendlyAuraError == null && scans.Set(false), "retry after conflict removal");
        }
        finally { scans.Unload(); foreign.UnpatchAll(foreign.Id); }

        var changed = PatchProcessor.GetOriginalInstructions(Update).ToList();
        changed.Single(i => i.LoadsConstant("SearchUnitInside")).operand = "Changed";
        check(!Aura.SkipRejected(changed), "unknown search layout rejected");
        changed = PatchProcessor.GetOriginalInstructions(Resist).ToList();
        changed[0] = new CodeInstruction(OpCodes.Nop);
        check(!Aura.DelayCapture(changed), "unknown capture layout rejected");
        changed = PatchProcessor.GetOriginalInstructions(Resist).ToList();
        changed.Insert(6, new CodeInstruction(OpCodes.Ldloc_0));
        check(!Aura.DelayCapture(changed), "unexpected early closure read rejects capture delay");
        CheckMembership(check);
    }

    private static void OtherMod() { }

    private static void CheckResistance(Action<bool, string> check)
    {
        var query = (Func<Area, Unit, bool>)Resist.CreateDelegate(typeof(Func<Area, Unit, bool>));
        var area = Blank<Area>();
        var context = Blank<MechanicsContext>();
        var blueprint = Blank<BlueprintAbilityAreaEffect>();
        var unit = Blank<Unit>();
        unit.Descriptor = Blank<UnitDescriptor>();
        Set(unit, "Parts", new EntityPartsManager(unit));
        Set(area, "m_Context", context);
        Set(area, "m_Blueprint", blueprint);
        check(query(area, unit), "missing caster keeps native resistance result");
        object caster = default(EntityRef<Unit>);
        Set(caster, "m_Proxy", new EntityService.Proxy("caster") { Entity = unit });
        Set(caster, "Id", "caster");
        Set(context, "m_CasterRef", caster);
        check(ReferenceEquals(context.MaybeCaster, unit) && query(area, unit), "no resistance required");
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10000; i++) query(area, unit);
        check(GC.GetAllocatedBytesForCurrentThread() == before, "no closure allocations for ordinary aura entry");
        Set(context, "<SpellDescriptor>k__BackingField", SpellDescriptor.Fire);
        check(query(area, unit), "descriptor-only immunity path can still read the target");
        bool reachedTarget = false;
        try { query(area, null); } catch (NullReferenceException) { reachedTarget = true; }
        check(reachedTarget, "descriptor-only check still evaluates the target");

        blueprint.SpellResistance = true;
        var field = AccessTools.Field(typeof(Area), "m_SR");
        var results = (IList)Activator.CreateInstance(field.FieldType);
        var entry = Activator.CreateInstance(field.FieldType.GetGenericArguments()[0]);
        Set(entry, "UnitRef", new UnitReference((string)null));
        results.Add(entry);
        field.SetValue(area, results);
        foreach (bool resisted in new[] { true, false })
        {
            Set(entry, "Resisted", resisted);
            check(query(area, unit) == !resisted && results.Count == 1, "reuse native resistance result " + resisted);
        }
    }

    private static bool inside;
    private static int tests, searches;

    private static IDisposable Scope(string name, UnityEngine.Object context)
    {
        if (name == "SearchUnitInside") searches++;
        return null;
    }

    private static bool Inside(Area area, Unit unit) { tests++; return inside; }
    private static bool Moving(Unit unit) => false;

    // Drive the retail membership loop without a Unity scene or a physics controller.
    private static IEnumerable<CodeInstruction> Probe(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        if (!Aura.SkipRejected(code)) throw new InvalidOperationException("Unexpected UpdateUnit layout.");
        foreach (var i in code)
        {
            if (!(i.operand is MethodInfo method)) continue;
            if (method.DeclaringType == typeof(ProfileScope) && method.Name == "New")
                i.operand = AccessTools.Method(typeof(AuraChecks), nameof(Scope));
            else if (method.Name == "ShouldUnitBeInside" || method.Name == "get_HasMotionThisTick")
            {
                i.opcode = OpCodes.Call;
                i.operand = AccessTools.Method(typeof(AuraChecks), method.Name == "ShouldUnitBeInside" ? nameof(Inside) : nameof(Moving));
            }
        }
        return code;
    }

    private static void CheckMembership(Action<bool, string> check)
    {
        var h = new Harmony("AuraChecks.Membership");
        try
        {
            h.Patch(Update, transpiler: new HarmonyMethod(typeof(AuraChecks), nameof(Probe)));
            var run = (Action<Area, Unit>)Update.CreateDelegate(typeof(Action<Area, Unit>));
            var area = Blank<Area>();
            var unit = Blank<Unit>();
            var field = AccessTools.Field(typeof(Area), "m_UnitsInside");
            var list = (IList)Activator.CreateInstance(field.FieldType);
            var info = field.FieldType.GetGenericArguments()[0];
            var seen = AccessTools.Field(info, "InsideThisTick");
            list.Add(Activator.CreateInstance(info));
            list.Add(Activator.CreateInstance(info));
            field.SetValue(area, list);
            tests = searches = 0;
            foreach (bool accepted in new[] { false, true, false, true })
            {
                inside = accepted;
                seen.SetValue(list[0], false);
                run(area, unit);
                check((bool)seen.GetValue(list[0]) == accepted && !(bool)seen.GetValue(list[1]) && list.Count == 2,
                    "same-frame eligibility change preserves first-match order " + accepted);
            }
            check(tests == 4 && searches == 2, "test every candidate and search only for accepted targets");
        }
        finally { h.UnpatchAll(h.Id); }
    }
}
