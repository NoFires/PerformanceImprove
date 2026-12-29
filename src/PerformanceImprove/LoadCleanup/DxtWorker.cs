using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using System.Runtime.ExceptionServices;
using System.Threading;
using HarmonyLib;
using UnityModManagerNet;
using WrathLifecycleFix;
using Request = Owlcat.Runtime.Visual.Dxt.DxtCompressorService.Request;
using Encode = Owlcat.Runtime.Visual.Dxt.DxtCompressorService.Request.CompressDelegate;

namespace PerformanceImprove.LoadCleanup
{
    internal static unsafe class DxtWorker
    {
        private const string DxtSha256 = "2a0e0511d48ba0743346a880d5d47945e6dbbd35214b13540c29108de19d5324";
        private static readonly int Processors = Environment.ProcessorCount;
        private static readonly WaitCallback RunHelper = state =>
        {
            try { ((Band)state).Run(true); }
            finally { Interlocked.Decrement(ref queued); }
        };
        private static int queued;
        internal static long Assisted;
        [ThreadStatic] private static bool installing;

        internal static void Install(Harmony harmony, UnityModManager.ModEntry entry)
        {
            if (Processors < 8) return;
            try
            {
                if (!GameCompatibility.Matches(typeof(Kingmaker.Game).Assembly.Location) ||
                    GameCompatibility.GetSha256(typeof(Request).Assembly.Location) != DxtSha256)
                    throw new InvalidOperationException("unsupported game or DXT assembly");
                var type = typeof(Request).GetNestedType("<>c__DisplayClass34_0", AccessTools.all);
                var worker = AccessTools.DeclaredMethod(type, "<OnReadbackDone>b__0", Type.EmptyTypes);
                if (worker == null || Harmony.GetPatchInfo(worker)?.Owners.Count > 0)
                    throw new InvalidOperationException("missing or patched DXT worker");
                installing = true;
                harmony.Patch(worker, transpiler: new HarmonyMethod(typeof(DxtWorker), nameof(Rewrite)));
                if (DxtReadback.Enabled) DxtReadback.Install(harmony, worker);
            }
            catch (Exception ex) { entry?.Logger?.Log("Parallel DXT skipped: " + ex.Message); }
            finally { installing = false; }
        }

        private static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions)
        {
            if (!installing) return instructions;
            var code = instructions.ToList();
            if (!RewriteVerified(code)) throw new InvalidOperationException("unexpected DXT worker");
            return code;
        }

        internal static bool RewriteVerified(List<CodeInstruction> code)
        {
            var invoke = AccessTools.DeclaredMethod(typeof(Encode), "Invoke");
            int i = code.FindIndex(c => c.Calls(invoke));
            if (i < 10 || code[i].opcode != OpCodes.Callvirt || code.Count(c => c.Calls(invoke)) != 1 ||
                !code[i - 10].LoadsField(AccessTools.Field(typeof(Request), "CompressPtr"))) return false;
            code[i].opcode = OpCodes.Call;
            code[i].operand = AccessTools.DeclaredMethod(typeof(DxtWorker), nameof(Compress));
            return true;
        }

        internal static bool Eligible(int width, int height, bool alpha, int processors) =>
            alpha && width == height && (width == 2048 || width == 1024) && processors >= 8;

        internal static void Compress(Encode encode, int width, int height, byte* source, byte* destination, bool alpha)
        {
            if (TextureBurst.Compressing && Eligible(width, height, alpha, Processors) &&
                source != null && destination != null && Thread.CurrentThread.IsThreadPoolThread)
                Split(encode, width, height, source, destination);
            else
                encode(width, height, source, destination, alpha);
        }

        internal static void Split(Encode encode, int width, int height, byte* source, byte* destination)
        {
            // Each aligned row of DXT5 blocks occupies one byte per pixel, RGBA input occupies four.
            int rows = height / 2;
            int offset = width * rows;
            var lower = new Band(encode, width, rows, source + 4 * offset, destination + offset);
            if (!TryQueue(lower))
            {
                encode(width, height, source, destination, true);
                return;
            }
            try { encode(width, rows, source, destination, true); }
            finally { lower.Run(false); }
            lower.Error?.Throw();
        }

        private static bool TryQueue(Band band)
        {
            bool sent = false;
            int count = Interlocked.Increment(ref queued);
            try
            {
                if (count > Math.Min(3, Processors / 4)) return false;
                ThreadPool.GetAvailableThreads(out int available, out _);
                if (available < 2) return false;
                sent = ThreadPool.QueueUserWorkItem(RunHelper, band);
                return sent;
            }
            catch (NotSupportedException) { return false; }
            finally { if (!sent) Interlocked.Decrement(ref queued); }
        }

        private sealed class Band
        {
            private Encode encode;
            private readonly int width, rows;
            private readonly byte* source, destination;
            internal ExceptionDispatchInfo Error;

            internal Band(Encode encode, int width, int rows, byte* source, byte* destination)
            {
                this.encode = encode;
                this.width = width;
                this.rows = rows;
                this.source = source;
                this.destination = destination;
            }

            // The original worker takes over late work or joins a running helper before the game frees the mip.
            internal void Run(bool helper)
            {
                if (!Monitor.TryEnter(this, helper ? 0 : Timeout.Infinite)) return;
                try
                {
                    if (encode == null) return;
                    encode(width, rows, source, destination, true);
                    if (helper) Interlocked.Increment(ref Assisted);
                }
                catch (Exception error) { Error = ExceptionDispatchInfo.Capture(error); }
                finally
                {
                    encode = null;
                    Monitor.Exit(this);
                }
            }
        }
    }
}
