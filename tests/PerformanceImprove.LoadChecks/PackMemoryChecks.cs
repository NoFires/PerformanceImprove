using System;
using System.IO;
using PerformanceImprove.LoadCleanup;

internal static class PackMemoryChecks
{
    internal static void Run(Action<bool, string> check)
    {
        const int length = 4 * 1024 * 1024 + 3;
        string path = Path.GetTempFileName();
        try
        {
            using (var writer = new BinaryWriter(File.Create(path)))
            {
                writer.BaseStream.Position = 65534;
                writer.Write(0x12345678);
                writer.BaseStream.Position = length - 1;
                writer.Write((byte)0xAB);
            }

            using (var game = File.OpenRead(path))
            {
                game.Position = 7;
                long before = GC.GetAllocatedBytesForCurrentThread();
                using var view = FastBlueprintLoading.TryMapPack(path, length);
                long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                check(view is BufferedStream && !view.CanWrite && view.Length == length && allocated < length / 4,
                    "read-only pack view shares the game file and avoids a pack-sized array (" + allocated + " B)");
                using var reader = new BinaryReader(view);
                view.Position = length - 1;
                bool end = reader.ReadByte() == 0xAB && view.ReadByte() == -1;
                view.Position = 65534;
                check(end && reader.ReadInt32() == 0x12345678 && game.Position == 7,
                    "blueprint offsets cross a page, seek backwards and respect EOF without moving the game stream");
                view.Position = 65535;
                check(reader.ReadByte() == 0x56 && view.Position == 65536,
                    "a seek within the buffered page returns the requested blueprint byte");
                check(FastBlueprintLoading.TryMapPack(path, length + 1) == null,
                    "changed blueprint pack size falls back to the game reader");
            }

            using (var exclusive = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
                check(FastBlueprintLoading.TryMapPack(path, length) == null, "unavailable pack falls back without retaining a handle");
        }
        finally { File.Delete(path); }
    }
}
