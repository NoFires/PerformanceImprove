using System;
using PerformanceImprove;

internal static class RuntimeBudgetChecks
{
    internal static void Run(Action<bool, string> check)
    {
        const ulong mib = 1UL << 20;
        check(BackgroundBudget.LowMemory(1024 * mib, 9000 * mib) &&
            BackgroundBudget.LowMemory(9000 * mib, 512 * mib) &&
            !BackgroundBudget.LowMemory(4096 * mib, 4096 * mib),
            "either low physical or commit headroom triggers protection");
        var budget = new BackgroundBudget();
        budget.Begin(16, false);
        check(budget.Available, "normal frame admits prewarming");
        budget.Spent(0.6);
        check(budget.Available, "small batches may share the same frame");
        budget.Spent(2);
        check(!budget.Available, "NPC and glyph costs consume the same budget");
        budget.Begin(16, true);
        budget.Spent(0.6);
        check(!budget.Available, "pressure reduces the background allowance");
        budget.Begin(25, false);
        budget.Spent(0.6);
        check(!budget.Available, "slow frames reduce the background allowance");
        budget.Begin(55, false);
        check(!budget.Available, "back off after a long frame");
        int grants = 0;
        for (int i = 0; i < 60; i++)
        {
            budget.Begin(80, false);
            if (budget.Available) { grants++; budget.Spent(5); }
        }
        check(grants > 0 && grants < 12, "bounded progress during sustained overload");
        int slowScans = 0;
        for (int i = 1; i <= 60; i++)
        {
            budget.Begin(35, false);
            if (i % 4 == 1 && budget.Available) { slowScans++; budget.Spent(1); }
        }
        check(slowScans > 0, "an infrequent background scan can consume a delayed grant");
        budget.Begin(16, false);
        budget.Spent(double.NaN);
        check(!budget.Available, "invalid costs never allow unlimited work");
        budget.Begin(16, false);
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100000; i++)
        {
            budget.Begin(16, (i & 1) == 0);
            if (budget.Available) budget.Spent(1);
        }
        check(GC.GetAllocatedBytesForCurrentThread() == start, "100k frame budgets allocate zero bytes");
        check(!BackgroundBudget.LowMemory(1536 * mib, 1024 * mib) &&
            BackgroundBudget.LowMemory(1536 * mib - 1, 1024 * mib) &&
            BackgroundBudget.LowMemory(1536 * mib, 1024 * mib - 1), "system memory cutoffs use available bytes");
        bool pressure = BackgroundBudget.UnderPressure(refresh: true);
        if (Environment.OSVersion.Platform == PlatformID.Win32NT)
            check(BackgroundBudget.FreePhysicalMb >= 0 && BackgroundBudget.FreeCommitMb >= 0 &&
                pressure == (BackgroundBudget.FreePhysicalMb < 1536 || BackgroundBudget.FreeCommitMb < 1024),
                "Windows memory readings agree with the pressure decision");
        BackgroundBudget.Configure(true);
        var available = WrathDeferredNpcViews.Main.BackgroundAvailable;
        var spent = WrathDeferredNpcViews.Main.BackgroundSpent;
        BackgroundBudget.Current.Begin(16, false);
        BackgroundBudget.Configure(true);
        check(available() && !BackgroundBudget.Current.Available, "NPC allowance stays paired with its original accounting");
        spent(3);
        check(!available() && BackgroundBudget.Current.Batches == 0, "a late update cannot charge a new budget");
        BackgroundBudget.Configure(false);
        check(BackgroundBudget.Current == null && WrathDeferredNpcViews.Main.BackgroundAvailable == null &&
            WrathDeferredNpcViews.Main.BackgroundSpent == null, "disabling the budget detaches both NPC callbacks");
    }
}
