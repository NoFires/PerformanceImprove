using System;
using System.Collections.Generic;
using HarmonyLib;
using Kingmaker.UI.MVVM._PCView.Other;
using Kingmaker.UI.MVVM._VM.Other;
using Kingmaker.UI.MVVM._VM.Party;
using Owlcat.Runtime.UI.Utility;
using Owlcat.Runtime.UI.Controls.Selectable;
using UnityEngine;
using View = Kingmaker.UI.MVVM._PCView.Party.UnitBuffPartPCView;
using Pet = Kingmaker.UI.MVVM._VM.Party.UnitBuffPartPetPCView;
using System.Reflection;
using UnityModManagerNet;

namespace PerformanceImprove
{
    internal static class PartyBuffLayout
    {
        internal static int Visible(bool pet, int count) => pet ? 0 : count > 6 ? 5 : count;
        internal static int Required(bool pet, int count, bool expanded) => expanded ? count : Visible(pet, count);
    }

    internal static class LazyPartyBuffsPatch
    {
        private static AccessTools.FieldRef<View, List<BuffPCView>> widgets;
        private static AccessTools.FieldRef<View, BuffPCView> prefab;
        private static AccessTools.FieldRef<View, RectTransform> main, drawer;
        private static AccessTools.FieldRef<View, OwlcatSelectable> trigger;
        private static Func<View, UnitBuffPartVM> model;
        private static Action<View> clear, draw;
        private static Action<Pet> petDraw;
        private static readonly List<WeakReference<View>> tracked = new List<WeakReference<View>>();
        private static readonly HashSet<View> drawing = new HashSet<View>();
        private const string Owner = "PerformanceImprove.LazyPartyBuffs";
        private static Harmony harmony;
        private static bool failed;
        internal static string RuntimeError { get; private set; }
        private static MethodInfo Method(Type type, string name, params Type[] args) =>
            AccessTools.DeclaredMethod(type, name, args) ?? throw new MissingMethodException(type.FullName, name);
        private static HarmonyMethod Hook(string name) => new HarmonyMethod(typeof(LazyPartyBuffsPatch), name);

        internal static bool Toggle(bool value) => value ? Install() : Unload();

        internal static bool Install()
        {
            RuntimeError = null;
            if (UnityModManager.FindMod("WrathTweaks")?.Enabled == true)
                throw new InvalidOperationException("Overlapping patches in WrathTweaks.");
            failed = false;
            harmony = new Harmony(Owner);
            try
            {
                widgets = AccessTools.FieldRefAccess<View, List<BuffPCView>>("m_BuffList");
                prefab = AccessTools.FieldRefAccess<View, BuffPCView>("m_BuffView");
                main = AccessTools.FieldRefAccess<View, RectTransform>("m_MainContainer");
                drawer = AccessTools.FieldRefAccess<View, RectTransform>("m_AdditionalContainer");
                trigger = AccessTools.FieldRefAccess<View, OwlcatSelectable>("m_AdditionalTrigger");
                model = (Func<View, UnitBuffPartVM>)AccessTools.PropertyGetter(typeof(View), "ViewModel").CreateDelegate(typeof(Func<View, UnitBuffPartVM>));
                var clearMethod = Method(typeof(View), "Clear");
                clear = (Action<View>)clearMethod.CreateDelegate(typeof(Action<View>));
                harmony.Patch(clearMethod, prefix: Hook(nameof(BeforeClear)));
                var normal = Method(typeof(View), "DrawBuffs");
                var pet = Method(typeof(Pet), "DrawBuffs");
                harmony.Patch(normal, prefix: Hook(nameof(Render)));
                harmony.Patch(pet, prefix: Hook(nameof(Render)));
                harmony.Patch(Method(typeof(View), "DestroyViewImplementation"), postfix: Hook(nameof(Forget)));
                draw = (Action<View>)normal.CreateDelegate(typeof(Action<View>));
                petDraw = (Action<Pet>)pet.CreateDelegate(typeof(Action<Pet>));
                harmony.Patch(Method(typeof(View), "<BindViewImplementation>b__5_2", typeof(bool)),
                    postfix: Hook(nameof(Hover)));
                return true;
            }
            catch
            {
                Unload();
                throw;
            }
        }

        internal static bool Unload()
        {
            harmony?.UnpatchAll(Owner);
            harmony = null;
            Restore();
            failed = false;
            RuntimeError = null;
            return true;
        }

        internal static void RecordRuntimeFailure(Exception ex)
        {
            failed = true;
            RuntimeError = $"LazyPartyBuffs disabled after error: {ex.GetType().Name}: {ex.Message}";
            Main.Log(RuntimeError);
        }

        private static void Restore()
        {
            foreach (var weak in tracked.ToArray())
            {
                if (!weak.TryGetTarget(out var view) || view == null) continue;
                try { Redraw(view); }
                catch (Exception ex) { Main.Log("LazyPartyBuffs restore failed: " + ex); }
            }
            tracked.Clear();
        }

        private static void Forget(View __instance)
        {
            for (int i = tracked.Count - 1; i >= 0; i--)
                if (!tracked[i].TryGetTarget(out var v) || v == null || v == __instance) tracked.RemoveAt(i);
        }
        private static void Hover(View __instance)
        {
            if (__instance == null || failed) return;
            Redraw(__instance);
        }
        private static void Redraw(View view)
        {
            if (view == null || model(view) == null) return;
            if (view is Pet p) petDraw(p); else draw(view);
        }

        // Clear also runs on collection reset and view destruction, outside Render.
        private static void BeforeClear(View __instance) => UnbindFrom(widgets(__instance), 0);

        internal static void UnbindFrom(List<BuffPCView> list, int first)
        {
            if (list == null) return;
            // BuffPCView is not an IWidget. Unbind live views before pooling, skipping Unity-destroyed ones.
            for (int i = list.Count - 1; i >= first; i--)
                if (list[i] != null) list[i].Unbind();
        }

        // Same VM, different visual state: other mods refresh suppression in BindViewImplementation.
        internal static void BindVisible(BuffPCView widget, BuffVM row) => widget.Bind(row);

        private static bool Render(View __instance)
        {
            var v = __instance;
            if (failed || v == null) return true;
            if (!drawing.Add(v)) return false;
            try
            {
                var vm = model(v);
                var extra = drawer(v);
                var button = trigger(v);
                bool pet = v is Pet;
                if (vm == null || extra == null || button == null || (!pet && main(v) == null)) return true;
                Track(v);
                var rows = vm.Buffs;
                int visible = PartyBuffLayout.Visible(pet, rows.Count);
                bool overflow = rows.Count > visible;
                button.gameObject.SetActive(overflow);
                if (!overflow && extra.gameObject.activeSelf) extra.gameObject.SetActive(false);
                int need = PartyBuffLayout.Required(pet, rows.Count, extra.gameObject.activeSelf);
                var list = widgets(v);
                UnbindFrom(list, need);
                while (list.Count > need)
                {
                    int last = list.Count - 1;
                    var view = list[last]; list.RemoveAt(last);
                    if (!(view == null)) WidgetFactory.DisposeWidget(view);
                }
                for (int i = 0; i < need; i++)
                {
                    if (i >= list.Count) list.Add(WidgetFactory.GetWidget(prefab(v)));
                    var widget = list[i];
                    var parent = i < visible ? main(v) : extra;
                    if (widget.transform.parent != parent) widget.transform.SetParent(parent, false);
                    if (i > 0 && i != visible)
                    {
                        int previous = list[i - 1].transform.GetSiblingIndex();
                        if (widget.transform.GetSiblingIndex() < previous) widget.transform.SetSiblingIndex(previous);
                    }
                    BindVisible(widget, rows[i]);
                }
                return false;
            }
            catch (Exception ex)
            {
                RecordRuntimeFailure(ex);
                try { clear(v); } catch (Exception e) { Main.Log("LazyPartyBuffs clear failed: " + e); }
                Forget(v);
                Restore();
                return true;
            }
            finally { drawing.Remove(v); }
        }

        private static void Track(View view)
        {
            for (int i = tracked.Count - 1; i >= 0; i--)
            {
                if (!tracked[i].TryGetTarget(out var existing) || existing == null) tracked.RemoveAt(i);
                else if (existing == view) return;
            }
            tracked.Add(new WeakReference<View>(view));
        }
    }
}
