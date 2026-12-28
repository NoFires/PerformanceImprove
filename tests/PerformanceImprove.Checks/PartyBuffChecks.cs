using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.Serialization;
using Kingmaker.UI.MVVM._PCView.Other;
using Kingmaker.UI.MVVM._VM.Other;
using Owlcat.Runtime.UI.MVVM;
using PerformanceImprove;

internal static class PartyBuffChecks
{
    // Keep the real ViewBase.Bind/Unbind and VM event. Only replace the Unity rendering callbacks.
    private sealed class Icon : BuffPCView
    {
        internal bool Suppressed, Dimmed;
        protected override void BindViewImplementation() => Dimmed = Suppressed;
        protected override void DestroyViewImplementation() { }
    }

    private static T Blank<T>() => (T)FormatterServices.GetUninitializedObject(typeof(T));
    private static readonly FieldInfo handlers = typeof(BaseDisposable).GetField("m_OnDispose",
        BindingFlags.Instance | BindingFlags.NonPublic);
    private static int Subscribers(BuffVM vm) => ((Delegate)handlers.GetValue(vm))?.GetInvocationList().Length ?? 0;

    internal static void Run(Action<bool, string> check)
    {
        var rows = new List<BuffVM>();
        var icons = new List<BuffPCView>();
        for (int i = 0; i < 8; i++)
        {
            rows.Add(Blank<BuffVM>());
            icons.Add(Blank<Icon>());
            LazyPartyBuffsPatch.BindVisible(icons[i], rows[i]);
        }
        var sixth = rows[5];
        check(Subscribers(sixth) == 1, "expanded sixth buff has one subscriber");
        LazyPartyBuffsPatch.UnbindFrom(icons, 5);
        check(!icons[5].IsBinded && Subscribers(sixth) == 0 && icons[4].IsBinded,
            "collapse unbinds overflow before pooling, leaving visible icons intact");
        icons.RemoveRange(5, 3);
        var removed = rows[0];
        rows.RemoveAt(0);
        void Draw()
        {
            for (int i = 0; i < icons.Count; i++) LazyPartyBuffsPatch.BindVisible(icons[i], rows[i]);
        }
        Draw();
        check(Subscribers(removed) == 0 && Subscribers(sixth) == 1 && ReferenceEquals(icons[4].GetViewModel(), sixth),
            "after removing the first buff, the sixth moves to the main bar exactly once");
        var first = (Icon)icons[0];
        first.Suppressed = true;
        rows.Add(Blank<BuffVM>());
        Draw();
        check(first.Dimmed && Subscribers(rows[0]) == 1, "same VM refreshes suppression on redraw");
        first.Suppressed = false;
        Draw();
        check(!first.Dimmed && Subscribers(rows[0]) == 1, "removing suppression restores the icon without extra subscriptions");
        LazyPartyBuffsPatch.UnbindFrom(icons, 0);
        check(rows.TrueForAll(row => Subscribers(row) == 0), "pet collapse and full clear detach every icon");
    }
}
