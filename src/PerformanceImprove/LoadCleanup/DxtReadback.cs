using System;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;
using UnityEngine.Rendering;
using Dxt = Owlcat.Runtime.Visual.Dxt.DxtCompressorService;
using Request = Owlcat.Runtime.Visual.Dxt.DxtCompressorService.Request;

namespace PerformanceImprove.LoadCleanup
{
    // Only own buffers we submitted. The game's SourceBytes may contain already disposed array copies.
    internal sealed class DxtReadback
    {
        internal static bool Enabled;
        internal static int PendingBytes, Completed, Failed;
        private const int Limit = 64 * 1024 * 1024;
        private static MethodInfo run, callback, worker, done, clear;
        private static AccessTools.FieldRef<Request, bool> complete, failed;
        private static AccessTools.FieldRef<Request, string> message;

        private readonly Request request;
        private readonly int size;
        private readonly Request.CompressDelegate encode;
        private readonly NativeArray<byte>[] inputs;
        private NativeArray<byte> output;
        private int remaining = 1; // Submission itself holds the last reference until all requests are issued.
        private string error;

        internal static void Bind(MethodInfo compressor)
        {
            run = AccessTools.DeclaredMethod(typeof(Request), nameof(Request.Run));
            callback = AccessTools.DeclaredMethod(typeof(Request), nameof(Request.OnReadbackDone));
            done = AccessTools.DeclaredMethod(typeof(Request), nameof(Request.RaiseDoneEvent));
            clear = AccessTools.DeclaredMethod(typeof(Request), nameof(Request.Clear));
            worker = compressor;
            complete = AccessTools.FieldRefAccess<Request, bool>("m_IsComplete");
            failed = AccessTools.FieldRefAccess<Request, bool>("<HasError>k__BackingField");
            message = AccessTools.FieldRefAccess<Request, string>("<ErrorText>k__BackingField");
        }

        internal static void Install(Harmony harmony, MethodInfo compressor)
        {
            Bind(compressor);
            if (!PatchedElsewhere())
                harmony.Patch(run, prefix: new HarmonyMethod(typeof(DxtReadback), nameof(BeforeRun)) { priority = Priority.Last });
        }

        internal static bool PatchedElsewhere() =>
            Conflict(run) || Conflict(callback) || Conflict(worker) || Conflict(done) || Conflict(clear);

        private static bool Conflict(MethodInfo method) =>
            method == null || Harmony.GetPatchInfo(method)?.Owners.Any(id => id != TextureBurst.Owner) == true;

        internal static int Levels(int width, int height, int mips, int skip) =>
            width != height || skip != 0 ? 0 : width == 2048 && mips == 12 ? 10 : width == 1024 && mips == 11 ? 9 : 0;

        // DXT5 encodes 4x4 blocks. As in the game's worker the two smaller mip tails are untouched.
        internal static int Bytes(int size) => (16 * size * size - 64) / 3;

        internal static bool Reserve(int bytes)
        {
            if (Interlocked.Add(ref PendingBytes, bytes) <= Limit) return true;
            Interlocked.Add(ref PendingBytes, -bytes);
            return false;
        }

        private static bool BeforeRun(Request __instance, Dxt.Compression ___Compression, int ___m_SkipMips,
            Request.CompressDelegate ___CompressPtr)
        {
            if (!Enabled || !TextureBurst.Compressing || ___Compression != Dxt.Compression.Dxt5 ||
                ___CompressPtr == null || !(__instance.TextureIn is RenderTexture src) || !src ||
                !SystemInfo.supportsAsyncGPUReadback || src.dimension != TextureDimension.Tex2D ||
                src.antiAliasing != 1 || src.format != RenderTextureFormat.ARGB32 || !src.IsCreated()) return true;
            int size = src.width;
            int levels = Levels(size, src.height, src.mipmapCount, ___m_SkipMips);
            Texture2D dst = __instance.TextureOut;
            if (levels == 0 || !dst || !dst.isReadable || dst.format != TextureFormat.DXT5 ||
                dst.width != size || dst.height != size || dst.mipmapCount != src.mipmapCount ||
                PatchedElsewhere()) return true;
            var batch = new DxtReadback(__instance, size, levels, ___CompressPtr);
            return !batch.Start(src);
        }

        internal DxtReadback(Request request, int size, int levels, Request.CompressDelegate encode)
        {
            this.request = request;
            this.size = size;
            this.encode = encode;
            inputs = new NativeArray<byte>[levels];
        }

        private bool Start(RenderTexture src)
        {
            if (!Reserve(Bytes(size))) return false;
            try
            {
                for (int i = 0; i < inputs.Length; i++)
                {
                    int width = size >> i;
                    inputs[i] = new NativeArray<byte>(4 * width * width, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                }
            }
            catch (Exception) { Release(); return false; }

            // Once submitted, even a disabled mod must wait for every outstanding GPU write.
            for (int i = 0; i < inputs.Length; i++)
            {
                Submitted();
                try
                {
                    int width = size >> i;
                    AsyncGPUReadback.RequestIntoNativeArray(ref inputs[i], src, i, TextureFormat.RGBA32, r => OnData(r, width));
                }
                catch (Exception ex) { Arrive(ex.Message); break; }
            }
            Arrive(null);
            return true;
        }

        internal void Submitted() => Interlocked.Increment(ref remaining);

        private void OnData(AsyncGPUReadbackRequest data, int width)
        {
            string problem = null;
            try
            {
                if (data.hasError || data.width != width || data.height != width || data.layerDataSize != 4 * width * width)
                    problem = "Invalid DXT readback";
            }
            catch (Exception ex) { problem = ex.Message; }
            Arrive(problem);
        }

        internal void Arrive(string problem)
        {
            if (problem != null) Interlocked.CompareExchange(ref error, problem, null);
            if (Interlocked.Decrement(ref remaining) != 0) return;
            if (error == null)
            {
                try
                {
                    if (QueueCompression()) return;
                    error = "DXT output unavailable";
                }
                catch (Exception ex) { error = ex.Message; }
            }
            Finish();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private bool QueueCompression()
        {
            if (!request.TextureIn || !request.TextureOut || !request.TextureOut.isReadable) return false;
            output = request.TextureOut.GetRawTextureData<byte>();
            return output.Length >= Bytes(size) / 4 && ThreadPool.QueueUserWorkItem(Compress);
        }

        private unsafe void Compress(object state)
        {
            try
            {
                var target = (byte*)output.GetUnsafePtr();
                for (int i = 0; i < inputs.Length; i++)
                {
                    int width = size >> i;
                    DxtWorker.Compress(encode, width, width, (byte*)inputs[i].GetUnsafeReadOnlyPtr(), target, true);
                    target += width * width;
                    ReleaseInput(i);
                }
            }
            catch (Exception ex) { error = ex.Message; }
            finally { Finish(); }
        }

        private void ReleaseInput(int index)
        {
            var buffer = inputs[index];
            inputs[index] = default;
            try { if (buffer.IsCreated) buffer.Dispose(); }
            catch (Exception ex) { error ??= ex.Message; }
        }

        private void Release()
        {
            for (int i = 0; i < inputs.Length; i++) ReleaseInput(i);
            Interlocked.Add(ref PendingBytes, -Bytes(size));
        }

        private void Finish()
        {
            Release();
            if (error != null)
            {
                message(request) = error;
                Interlocked.Increment(ref Failed);
                Volatile.Write(ref failed(request), true);
                return;
            }
            Interlocked.Increment(ref Completed);
            Volatile.Write(ref complete(request), true);
        }
    }
}
