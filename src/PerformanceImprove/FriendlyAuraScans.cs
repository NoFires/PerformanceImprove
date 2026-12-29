using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.Utility;
using UnityModManagerNet;
using Area = Kingmaker.EntitySystem.Entities.AreaEffectEntityData;

namespace PerformanceImprove
{
    internal static class FriendlyAuraScansPatch
    {
        private const string Owner = "PerformanceImprove.FriendlyAuraScans";
        private static Harmony harmony;
        [ThreadStatic] private static MethodBase installing;
        internal static string Conflict { get; private set; }

        internal static bool Toggle(bool value) => value ? Install() : Unload();

        internal static bool Install()
        {
            if (harmony != null) return true;
            Conflict = null;
            if (UnityModManager.FindMod("WrathTweaks")?.Enabled == true)
                throw new InvalidOperationException("Overlapping patches in WrathTweaks.");
            if (!WrathLifecycleFix.GameCompatibility.Matches(typeof(Area).Assembly.Location))
                throw new InvalidOperationException("Unknown game build. Keeping native area checks.");

            var update = AccessTools.DeclaredMethod(typeof(Area), "UpdateUnit");
            var resist = AccessTools.DeclaredMethod(typeof(Area), "TryOvercomeSpellResistance");
            foreach (var method in new[] { update, resist, AccessTools.DeclaredMethod(typeof(UnitReference), "op_Equality"),
                AccessTools.PropertyGetter(typeof(UnitEntityData), "UniqueId"),
                AccessTools.DeclaredMethod(typeof(ProfileScope), "New", new[] { typeof(string), typeof(UnityEngine.Object) }) })
            {
                if (method == null) throw new MissingMethodException("Area effect checks");
                if (Harmony.GetPatchInfo(method)?.Owners.Count > 0)
                {
                    Conflict = $"Keeping native area checks: {method.DeclaringType.Name}.{method.Name} already patched.";
                    Main.Log(Conflict);
                    return false;
                }
            }

            harmony = new Harmony(Owner);
            try
            {
                foreach (var method in new[] { update, resist })
                {
                    installing = method;
                    harmony.Patch(method, transpiler: new HarmonyMethod(typeof(FriendlyAuraScansPatch), nameof(Rewrite)));
                }
                return true;
            }
            catch
            {
                Unload();
                throw;
            }
            finally { installing = null; }
        }

        internal static bool Unload()
        {
            installing = null;
            harmony?.UnpatchAll(Owner);
            harmony = null;
            Conflict = null;
            return true;
        }

        private static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            // A later Harmony owner rebuilding either method gets the untouched instructions.
            if (original != installing)
            {
                Conflict = $"Keeping native {original.Name} after another patch rebuilt it.";
                Main.Log(Conflict);
                return instructions;
            }
            var code = instructions.ToList();
            if (!(original.Name == "UpdateUnit" ? SkipRejected(code) : DelayCapture(code)))
                throw new InvalidOperationException($"Unexpected area effect IL in {original.Name}.");
            return code;
        }

        internal static bool SkipRejected(List<CodeInstruction> code)
        {
            // Both points are outside the search's try/finally. Reuse the native false exit and outer finally.
            var test = AccessTools.DeclaredMethod(typeof(Area), "ShouldUnitBeInside");
            int decision = code.FindIndex(i => i.Calls(test));
            int start = code.FindIndex(i => i.LoadsConstant("SearchUnitInside"));
            int end = code.FindIndex(i => i.opcode == OpCodes.Ldloc_1);
            if (decision < 0 || start != decision + 10 || end <= start || end + 2 >= code.Count ||
                code[decision + 1].opcode != OpCodes.Stloc_1 || code[start - 3].opcode != OpCodes.Endfinally ||
                code[end - 1].opcode != OpCodes.Endfinally || code[end].labels.Count == 0 ||
                code[end + 1].opcode != OpCodes.Brtrue_S || code[end + 2].opcode != OpCodes.Leave)
                return false;
            code.Insert(start, new CodeInstruction(OpCodes.Brfalse, code[end].labels[0]));
            code.Insert(start, new CodeInstruction(OpCodes.Ldloc_1));
            return true;
        }

        internal static bool DelayCapture(List<CodeInstruction> code)
        {
            // Only the resistance lookup captures unit. The descriptor-only immunity path needs just the argument.
            if (code.Count < 5 || code[0].opcode != OpCodes.Newobj || code[1].opcode != OpCodes.Stloc_0 ||
                code[2].opcode != OpCodes.Ldloc_0 || code[3].opcode != OpCodes.Ldarg_1 ||
                code[4].opcode != OpCodes.Stfld || !(code[4].operand is FieldInfo unit) || unit.FieldType != typeof(UnitEntityData))
                return false;
            var results = AccessTools.Field(typeof(Area), "m_SR");
            int search = code.FindIndex(i => i.LoadsField(results)) - 1;
            int branch = code.FindIndex(i => i.opcode == OpCodes.Brtrue_S);
            int read = code.FindIndex(i => i.LoadsField(unit));
            if (branch < 5 || read <= branch + 1 || search <= read ||
                code[search].opcode != OpCodes.Ldarg_0 || code[search].labels.Count != 1 ||
                !Equals(code[branch].operand, code[search].labels[0]) || code[read - 1].opcode != OpCodes.Ldloc_0 ||
                code.GetRange(5, search - 5).Count(i => i.opcode == OpCodes.Ldloc_0) != 1)
                return false;

            code[search].MoveLabelsTo(code[0]);
            code.InsertRange(search, code.GetRange(0, 5));
            code[read - 1] = new CodeInstruction(OpCodes.Ldarg_1);
            code.RemoveAt(read);
            code.RemoveRange(0, 5);
            return true;
        }
    }
}
