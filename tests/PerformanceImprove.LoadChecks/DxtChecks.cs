using System;
using System.Threading;
using PerformanceImprove.LoadCleanup;

internal static unsafe class DxtChecks
{
    internal static void Run(Action<bool, string> check)
    {
        check(DxtWorker.Eligible(1024, 1024, true, 8) && DxtWorker.Eligible(2048, 2048, true, 16),
            "DXT5 splitting accepts supported square mips on eight or more processors");
        check(!DxtWorker.Eligible(1024, 1024, true, 7) && !DxtWorker.Eligible(2048, 2048, false, 16) &&
            !DxtWorker.Eligible(1024, 2048, true, 16) && !DxtWorker.Eligible(2048, 1024, true, 16) &&
            !DxtWorker.Eligible(512, 512, true, 16) && !DxtWorker.Eligible(1536, 1536, true, 16) &&
            !DxtWorker.Eligible(4096, 4096, true, 16), "DXT splitting rejects other formats, dimensions and smaller CPUs");

        const int pixels = 2048 * 2048;
        fixed (byte* input = new byte[4 * pixels + 32])
        fixed (byte* output = new byte[pixels + 32])
        {
            byte* source = input + 16;
            byte* destination = output + 16;
            if (Environment.ProcessorCount >= 8) JoinHelper(check, source, destination);
            bool split = Saturate(check, source, destination);
            split |= Verify(check, 1024, source, destination);
            split |= Verify(check, 2048, source, destination);
            Failure(check, source, destination, false);
            Failure(check, source, destination, true);
            split |= Verify(check, 1024, source, destination);
            if (Environment.ProcessorCount >= 8)
                check(split, "at least one DXT5 encode exercised both halves");
        }
    }

    private static void JoinHelper(Action<bool, string> check, byte* source, byte* destination)
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var failure = new InvalidOperationException("top half");
        long before = DxtWorker.Assisted;
        const int last = 1024 * 1024 - 1;
        void Encode(int width, int height, byte* src, byte* dst, bool alpha)
        {
            if (dst == destination)
            {
                if (!entered.Wait(5000)) throw new TimeoutException("DXT helper did not start");
                release.Set();
                throw failure;
            }
            entered.Set();
            if (!release.Wait(5000)) throw new TimeoutException("top half did not run");
            Thread.Sleep(10);
            destination[last] = 42;
        }

        Exception observed = null;
        try { DxtWorker.Split(Encode, 1024, 1024, source, destination); }
        catch (Exception ex) { observed = ex; }
        check(ReferenceEquals(observed, failure) && DxtWorker.Assisted == before + 1 && destination[last] == 42,
            "actual helper finishes its last byte before the worker propagates a failure");
    }

    private static bool Saturate(Action<bool, string> check, byte* source, byte* destination)
    {
        // Keep helpers occupied while the top half submits another encode. Never change global pool settings.
        using var release = new ManualResetEventSlim();
        int started = 0, finished = 0, whole = 0;
        void Encode(int width, int height, byte* src, byte* dst, bool alpha)
        {
            if (height == 1024)
            {
                if (width == 1024 && src == source && dst == destination && alpha) whole++;
                release.Set();
            }
            else if (dst == destination && ++started <= 3)
                DxtWorker.Split(Encode, 1024, 1024, source, destination);
            else
            {
                if (!release.Wait(2000)) throw new TimeoutException("DXT helper did not fall back");
                Interlocked.Increment(ref finished);
            }
        }

        DxtWorker.Split(Encode, 1024, 1024, source, destination);
        check(whole == 1 && started == finished, "saturated DXT helpers fall back once and join all pending writes");
        return started > 0;
    }

    private static bool Verify(Action<bool, string> check, int size, byte* source, byte* destination)
    {
        int pixels = size * size;
        for (int i = 0; i < 16; i++)
            destination[i - 16] = destination[pixels + i] = 0xCD;
        for (int i = 0; i < pixels; i++)
        {
            ((int*)source)[i] = i + 1;
            destination[i] = 0;
        }

        int whole = 0, top = 0, bottom = 0, done = 0;
        void Encode(int width, int height, byte* src, byte* dst, bool alpha)
        {
            long offset = dst - destination;
            if (!alpha || width != size || (height != size && height != size / 2) ||
                (offset != 0 && (height != size / 2 || offset != pixels / 2)) || src - source != offset * 4)
                throw new InvalidOperationException("Unexpected DXT5 strip boundaries");
            if (height == size) Interlocked.Increment(ref whole);
            else if (offset == 0) Interlocked.Increment(ref top);
            else Interlocked.Increment(ref bottom);

            // Each 4x4 block emits 16 bytes. Label its four rows by their original pixel positions.
            int* result = (int*)dst;
            for (int y = 0; y < height; y += 4)
                for (int x = 0; x < width; x += 4)
                    for (int row = 0; row < 4; row++)
                        *result++ = ((int*)src)[(y + row) * width + x];
            Interlocked.Increment(ref done);
        }

        DxtWorker.Split(Encode, size, size, source, destination);
        bool split = whole == 0 && top == 1 && bottom == 1 && done == 2;
        check(split || (whole == 1 && top == 0 && bottom == 0 && done == 1),
            size + " DXT5 completes exactly two halves or one full fallback before returning");
        bool valid = true;
        for (int i = 0; i < pixels / 4; i++)
        {
            int pixel = (i / size * 4 + i % 4) * size + i % size / 4 * 4;
            if (((int*)destination)[i] != pixel + 1) valid = false;
        }
        for (int i = 0; i < 16; i++)
            valid &= destination[i - 16] == 0xCD && destination[pixels + i] == 0xCD;
        check(valid, size + " DXT5 preserves block order and both output guards");
        return split;
    }

    private static void Failure(Action<bool, string> check, byte* source, byte* destination, bool failBottom)
    {
        var failure = new InvalidOperationException("simulated compression failure");
        int finished = 0;
        bool fallback = false;
        void Encode(int width, int height, byte* src, byte* dst, bool alpha)
        {
            if (height == 1024) fallback = true;
            if (height == 1024 || (dst != destination) == failBottom) throw failure;
            Thread.Sleep(10);
            Interlocked.Increment(ref finished);
        }

        Exception observed = null;
        try { DxtWorker.Split(Encode, 1024, 1024, source, destination); }
        catch (Exception ex) { observed = ex; }
        check(ReferenceEquals(observed, failure) && finished == (fallback ? 0 : 1),
            "DXT5 joins outstanding writes before propagating the " + (failBottom ? "bottom" : "top") + " failure");
    }
}
