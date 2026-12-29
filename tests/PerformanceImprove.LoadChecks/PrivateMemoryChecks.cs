using System;
using PerformanceImprove.LoadCleanup;

internal static class PrivateMemoryChecks
{
    internal static void Run(Action<bool, string> check)
    {
        var growth = new MemoryGrowth();
        bool Sample(long mb) => growth.Observe(1200, 800, mb);
        check(!Sample(6000) && !Sample(6400) && Sample(6896),
            "three rising private memory readings retain cleanup at 896 MiB even with flat Unity and Mono");
        check(!Sample(7400) && Sample(7900), "a guarded transition starts a fresh growth window");

        growth = default;
        check(!Sample(6000) && !Sample(6400) && !Sample(6895) && !Sample(6895) && !Sample(8000),
            "private growth below the threshold or with a plateau does not trigger cleanup");
        check(!Sample(0) && !Sample(9000) && !Sample(10000) && !Sample(9500) && !Sample(11000),
            "missing or falling private readings break the streak");

        growth = default;
        check(!growth.Observe(1000, 800, 6000) && !growth.Observe(1300, 800, 0) &&
            growth.Observe(1512, 800, 6500), "missing private data does not interrupt Unity growth detection");
        check(!growth.Observe(1512, 800, 7100) && !growth.Observe(0, 800, 7700) && !Sample(9000),
            "an invalid engine sample resets the transition history");
    }
}
