using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.Serialization;
using HarmonyLib;
using Kingmaker.UI.MVVM._VM.Tooltip.Templates;
using PerformanceImprove.LoadCleanup;
using Runtime = PerformanceImprove.Main;

internal static class UiAllocationChecks
{
    private delegate bool ScrollPrefix(object instance, ref bool result);

    internal static void Run(Action<bool, string> check)
    {
        bool previous = Runtime.RuntimeOptimizations;
        try
        {
            check(FastCharGenAndLevelUp.Initialize(null, true) && FastCharGenAndLevelUp.VirtualListPatched,
                "scroll checks use the installed UI fields");
            FastCharGenAndLevelUp.Toggle(true);
            Scroll(check);
            Tooltips(check);
            Glyphs(check);
        }
        finally
        {
            Runtime.RuntimeOptimizations = previous;
            FastCharGenAndLevelUp.Unload();
            FastFontRendering.Unload();
        }
    }

    private static void Compare(Action<bool, string> check, string name, Action run)
    {
        long Measure(bool enabled, out double ms)
        {
            Runtime.RuntimeOptimizations = enabled;
            for (int i = 0; i < 64; i++) run();
            long start = Stopwatch.GetTimestamp();
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 10000; i++) run();
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            ms = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
            return bytes;
        }
        long baseline = Measure(false, out double oldMs);
        long fast = Measure(true, out double newMs);
        check(baseline > fast && fast == 0,
            $"{name} x10000 off/on {baseline}/{fast} bytes, {oldMs:F2}/{newMs:F2} ms");
    }

    private static void Scroll(Action<bool, string> check)
    {
        const string ui = "Owlcat.Runtime.UI.VirtualListSystem.";
        object Blank(string name) => FormatterServices.GetUninitializedObject(Type.GetType(ui + name + ", Owlcat.Runtime.UI", true));
        object provider = Blank("ScrollBarScrollProvider"), tracker = Blank("DragTracker"), scroll = Blank("VirtualListScroll");
        var drag = AccessTools.Field(tracker.GetType(), "m_IsDragged");
        var changed = AccessTools.Field(provider.GetType(), "m_ScrollValueUpdated");
        var link = AccessTools.Field(provider.GetType(), "m_ScrollbarDragTracker");
        var providers = AccessTools.Field(scroll.GetType(), "m_ScrollProviders");
        var list = (IList)Activator.CreateInstance(providers.FieldType);
        list.Add(provider);
        providers.SetValue(scroll, list);
        ScrollPrefix Prefix(string name) => (ScrollPrefix)AccessTools.Method(typeof(FastCharGenAndLevelUp), name)
            .CreateDelegate(typeof(ScrollPrefix));
        var update = Prefix("ScrollUpdatedPrefix");
        var sync = Prefix("UpdateScrollValuePrefix");
        foreach (bool enabled in new[] { false, true })
        {
            Runtime.RuntimeOptimizations = enabled;
            bool result = true;
            changed.SetValue(provider, false);
            link.SetValue(provider, null);
            check(!update(provider, ref result) && !result && sync(scroll, ref result), "missing tracker keeps idle scrollbar behavior");
            link.SetValue(provider, tracker);
            drag.SetValue(tracker, true);
            check(!update(provider, ref result) && !sync(scroll, ref result) && !result, "stationary drag suppresses competing updates");
            changed.SetValue(provider, true);
            drag.SetValue(tracker, false);
            check(update(provider, ref result) && sync(scroll, ref result), "changed scroll and drag release take effect immediately");
        }
        changed.SetValue(provider, false);
        drag.SetValue(tracker, true);
        Compare(check, "stationary scroll + sync", () =>
        {
            bool result = true;
            if (update(provider, ref result) || sync(scroll, ref result) || result) throw new Exception("scroll state changed");
        });
    }

    private static void Tooltips(Action<bool, string> check)
    {
        object Create(out ClassBuildInformation data)
        {
            object result = FormatterServices.GetUninitializedObject(typeof(TooltipTemplateClassBuildInformation));
            data = new ClassBuildInformation { ClassLevel = 7 };
            AccessTools.Field(typeof(TooltipTemplateLevelUp), "LevelupInfo").SetValue(result, data);
            return result;
        }
        object first = Create(out _), second = Create(out var details);
        var equal = (Func<object, object, bool>)AccessTools.Method(typeof(FastCharGenAndLevelUp), "AreSameLevelUpClassTemplate")
            .CreateDelegate(typeof(Func<object, object, bool>));
        Compare(check, "class tooltip identity", () => { if (!equal(first, second)) throw new Exception("tooltip identity changed"); });
        details.ClassLevel = null;
        check(!equal(first, second), "null class level is distinct from a populated level");
        details.ClassLevel = 7;
        details.ShowAutoLevelup = true;
        check(!equal(first, second), "auto level changes invalidate the tooltip");
    }

    private static void Glyphs(Action<bool, string> check)
    {
        var batch = Enumerable.Range(0x4e00, 24).Select(i => (uint)i).ToList();
        uint[] copy = null;
        Compare(check, "24-glyph upload buffer", () => copy = FastFontRendering.CopyGlyphBatch(batch));
        batch.RemoveAt(23);
        batch[0] = 0x20000;
        var tail = FastFontRendering.CopyGlyphBatch(batch);
        check(tail.SequenceEqual(batch) && copy[0] == 0x4e00, "partial glyph batch uses only its own codepoints");
        batch.Add(0x4e44);
        check(FastFontRendering.CopyGlyphBatch(batch).SequenceEqual(batch), "full batch overwrites every slot after a short tail");
        batch.Add(0x4e45);
        var large = FastFontRendering.CopyGlyphBatch(batch);
        check(large.SequenceEqual(batch) && !ReferenceEquals(large, FastFontRendering.CopyGlyphBatch(batch)),
            "larger immediate uploads do not grow the retained buffer");
        Runtime.RuntimeOptimizations = false;
        batch.RemoveAt(24);
        check(!ReferenceEquals(copy, FastFontRendering.CopyGlyphBatch(batch)), "disabling reuse restores independent glyph arrays");
    }
}
