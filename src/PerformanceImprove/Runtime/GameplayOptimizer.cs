using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using Kingmaker.Blueprints.Classes;
using Kingmaker.Blueprints.Facts;
using Kingmaker.EntitySystem;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.UnitLogic;
using Kingmaker.UnitLogic.Buffs;
using Kingmaker.UnitLogic.Buffs.Blueprints;
using Kingmaker.UnitLogic.Commands.Base;
using UnityModManagerNet;

namespace PerformanceImprove.Runtime
{
    internal static class GameplayOptimizer
    {
        private const string Owner = "PerformanceImprove.Gameplay";
        private static Harmony harmony;
        [ThreadStatic] private static MethodInfo installing;
        [ThreadStatic] private static MethodInfo replacement;
        private static AccessTools.FieldRef<EntityFactsManager, EntityFactsCache> factCache;
        internal static long ClassQueries, BuffQueries, FactQueries, OffensiveQueries, SurpriseQueries;

        internal static bool Install(UnityModManager.ModEntry entry)
        {
            if (harmony != null) return true;
            if (!WrathLifecycleFix.GameCompatibility.Matches(typeof(UnitEntityData).Assembly.Location))
            {
                entry?.Logger.Log("Gameplay optimizations skipped on unknown game build.");
                return false;
            }
            harmony = new Harmony(Owner);
            Patch(typeof(UnitProgressionData), nameof(UnitProgressionData.GetClassData), nameof(FindClass));
            Patch(typeof(BuffCollection), nameof(BuffCollection.GetBuff), nameof(FindBuff));
            Patch(typeof(UnitEntityData), nameof(UnitEntityData.HasOffensiveCommand), nameof(HasOffensive));
            Patch(typeof(UnitEntityData), nameof(UnitEntityData.HasSurpriseCommand), nameof(HasSurprise));
            // Leave Mono's shared generic methods alone. Both ordinary entry points call Get<EntityFact>.
            try
            {
                if (Harmony.GetAllPatchedMethods().Any(m => m.DeclaringType == typeof(EntityFactsManager) &&
                    (m.Name == "get_List" || (m.Name == "Get" && m.IsGenericMethod))))
                    throw new InvalidOperationException("fact source patched");
                factCache = AccessTools.FieldRefAccess<EntityFactsManager, EntityFactsCache>("m_Cache");
                Patch(typeof(EntityFactsManager), nameof(EntityFactsManager.Get), nameof(FindFact));
                Patch(typeof(UnitHelper), nameof(UnitHelper.GetFact), nameof(FindUnitFact));
            }
            catch (Exception ex) { entry?.Logger.Log("Fact queries skipped: " + ex.Message); }
            return true;

            void Patch(Type type, string name, string fast)
            {
                try
                {
                    replacement = AccessTools.DeclaredMethod(typeof(GameplayOptimizer), fast);
                    bool isStatic = type == typeof(UnitHelper);
                    var signature = replacement.GetParameters().Skip(isStatic ? 0 : 1).Select(p => p.ParameterType).ToArray();
                    installing = AccessTools.GetDeclaredMethods(type).SingleOrDefault(m => m.Name == name && !m.IsGenericMethod && m.IsStatic == isStatic &&
                        m.GetParameters().Select(p => p.ParameterType).SequenceEqual(signature));
                    if (installing == null || installing.ReturnType != replacement.ReturnType)
                    {
                        entry?.Logger.Log("Gameplay query skipped, signature mismatch: " + name);
                        return;
                    }
                    var owners = Harmony.GetPatchInfo(installing)?.Owners;
                    if (owners != null && owners.Count != 0)
                    {
                        entry?.Logger.Log("Gameplay query skipped: " + name + " patched by " + string.Join(", ", owners));
                        return;
                    }
                    harmony.Patch(installing, transpiler: new HarmonyMethod(typeof(GameplayOptimizer), nameof(Rewrite)));
                }
                catch (Exception ex)
                {
                    entry?.Logger.Log("Gameplay query skipped: " + name + " (" + ex.Message + ")");
                }
                finally { installing = replacement = null; }
            }
        }

        // Add the fast path only during our own installation. When a later Harmony owner
        // rebuilds a target, leave its original instructions intact, including all branches.
        private static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions, MethodBase original, ILGenerator generator)
        {
            if (original != installing) return instructions;
            var code = new List<CodeInstruction>(instructions);
            var native = generator.DefineLabel();
            code[0].labels.Add(native);
            code.InsertRange(0, new[]
            {
                new CodeInstruction(OpCodes.Call, AccessTools.PropertyGetter(typeof(Main), nameof(Main.RuntimeOptimizations))),
                new CodeInstruction(OpCodes.Brfalse, native),
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Ldarg_1),
                new CodeInstruction(OpCodes.Call, replacement),
                new CodeInstruction(OpCodes.Ret)
            });
            return code;
        }

        internal static bool Unload()
        {
            harmony?.UnpatchAll(Owner);
            harmony = null;
            return true;
        }

        private static ClassData FindClass(UnitProgressionData data, BlueprintCharacterClass blueprint)
        {
            Interlocked.Increment(ref ClassQueries);
            if (blueprint == null || data.Classes == null) return null;
            if (data.Classes.GetType() != typeof(List<ClassData>)) return Custom(data.Classes, blueprint);
            for (int i = 0; i < data.Classes.Count; i++)
                if (data.Classes[i].CharacterClass == blueprint) return data.Classes[i];
            return null;

            // A mod can reimplement IList indexing. Keep the captured predicate off the common path.
            static ClassData Custom(List<ClassData> list, BlueprintCharacterClass key) =>
                Kingmaker.Utility.LinqExtensions.FirstOrDefault(list, item => item.CharacterClass == key);
        }

        private static Buff FindBuff(BuffCollection collection, BlueprintBuff blueprint)
        {
            Interlocked.Increment(ref BuffQueries);
            var source = collection.Enumerable ?? throw new ArgumentNullException("source");
            if (source.GetType() != typeof(List<Buff>)) return Custom(source, blueprint);
            foreach (var buff in source)
                if (buff.Blueprint == blueprint) return buff;
            return null;

            static Buff Custom(List<Buff> list, BlueprintBuff key) =>
                System.Linq.Enumerable.FirstOrDefault(list, item => item.Blueprint == key);
        }

        private static EntityFact FindUnitFact(UnitDescriptor unit, BlueprintUnitFact blueprint) =>
            FindFact(unit.Unit.Facts, blueprint);

        private static EntityFact FindFact(EntityFactsManager facts, BlueprintFact blueprint)
        {
            Interlocked.Increment(ref FactQueries);
            if (facts == null) throw new NullReferenceException();
            if (blueprint == null) return null;
            var source = factCache(facts).GetOrDefault<EntityFact>(facts.List);
            if (source.GetType() != typeof(List<EntityFact>)) return facts.Get<EntityFact>(blueprint);
            var list = (List<EntityFact>)source;
            for (int i = 0; i < list.Count; i++)
            {
                var fact = list[i];
                if (fact != null && fact.Blueprint == blueprint) return fact;
            }
            return null;
        }

        private static bool HasOffensive(UnitEntityData unit, Predicate<UnitCommand> test)
        {
            Interlocked.Increment(ref OffensiveQueries);
            return HasCommand(unit, test, true);
        }

        private static bool HasSurprise(UnitEntityData unit, Predicate<UnitCommand> test)
        {
            Interlocked.Increment(ref SurpriseQueries);
            return HasCommand(unit, test, false);
        }

        private static bool HasCommand(UnitEntityData unit, Predicate<UnitCommand> test, bool offensive)
        {
            // Keep the game's command source so mods can replace it or change its order.
            var source = unit.GetAllCommands() ?? throw new ArgumentNullException("source");
            foreach (var command in source)
                if (command != null && (offensive ? command.IsOffensiveCommand() : command.IsSurpriseCommand()) &&
                    (test == null || test(command))) return true;
            return false;
        }
    }
}
