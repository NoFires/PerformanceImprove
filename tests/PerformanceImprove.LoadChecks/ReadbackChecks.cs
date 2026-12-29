using System;
using System.Runtime.Serialization;
using HarmonyLib;
using PerformanceImprove;
using PerformanceImprove.LoadCleanup;
using Request = Owlcat.Runtime.Visual.Dxt.DxtCompressorService.Request;

internal static class ReadbackChecks
{
    private static void Foreign() { }

    internal static void Run(Action<bool, string> check)
    {
        var worker = typeof(Request).GetNestedType("<>c__DisplayClass34_0", AccessTools.all);
        var method = AccessTools.DeclaredMethod(worker, "<OnReadbackDone>b__0");
        DxtReadback.Bind(method);
        var foreign = new Harmony("PerformanceImprove.LoadChecks.ForeignReadback");
        try
        {
            check(!DxtReadback.PatchedElsewhere(),
                "direct readback binds the verified request fields");
            foreign.Patch(method, prefix: new HarmonyMethod(typeof(ReadbackChecks), nameof(Foreign)));
            check(DxtReadback.PatchedElsewhere(), "direct readback defers to other request patches");
            foreign.UnpatchAll(foreign.Id);
            foreign.Patch(AccessTools.DeclaredMethod(typeof(Request), nameof(Request.Clear)),
                prefix: new HarmonyMethod(typeof(ReadbackChecks), nameof(Foreign)));
            check(DxtReadback.PatchedElsewhere(), "direct readback defers to a custom cleanup patch");
            CheckBatch(check);
        }
        finally
        {
            foreign.UnpatchAll(foreign.Id);
        }
    }

    private static void CheckBatch(Action<bool, string> check)
    {
        check(!new Configuration().DirectTextureReadback, "direct readback requires explicit opt-in");
        check(DxtReadback.Levels(2048, 2048, 12, 0) == 10 && DxtReadback.Levels(1024, 1024, 11, 0) == 9,
            "direct readback covers exactly the DXT5 mip levels down to 4x4");
        check(DxtReadback.Levels(2048, 1024, 12, 0) == 0 && DxtReadback.Levels(2048, 2048, 11, 0) == 0 &&
              DxtReadback.Levels(1024, 1024, 11, 1) == 0 && DxtReadback.Levels(512, 512, 10, 0) == 0,
            "direct readback rejects non-square, partial, shifted and unsupported chains");

        const int bytes = 22369600;
        check(DxtReadback.Bytes(2048) == bytes && DxtReadback.Bytes(1024) == 5592384,
            "RGBA readback budget counts all encoded mips");
        check(DxtReadback.Reserve(bytes) && DxtReadback.Reserve(bytes) && DxtReadback.Reserve(bytes) &&
              !DxtReadback.Reserve(bytes) && DxtReadback.PendingBytes == 3 * bytes,
            "readback reservations reject excess work without charging it");
        for (int i = 0; i < 3; i++)
        {
            var request = (Request)FormatterServices.GetUninitializedObject(typeof(Request));
            var batch = new DxtReadback(request, 2048, 10, null);
            batch.Submitted();
            batch.Submitted();
            batch.Arrive(i == 0 ? "GPU error" : null);
            batch.Arrive(i == 1 ? "submission error" : null);
            check(!request.IsComplete && DxtReadback.PendingBytes == (3 - i) * bytes,
                "readback waits for the last writer including submission");
            batch.Arrive("late error");
            check(request.HasError && request.IsComplete &&
                request.ErrorText == new[] { "GPU error", "submission error", "late error" }[i] &&
                DxtReadback.PendingBytes == (2 - i) * bytes, "readback publishes the first failure after releasing its budget");
        }
    }
}
