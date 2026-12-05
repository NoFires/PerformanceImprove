using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;

namespace WrathLifecycleFix
{
    internal static class GameCompatibility
    {
        private readonly struct CachedFileHash
        {
            internal readonly long Length;
            internal readonly long LastWriteTicksUtc;
            internal readonly string Sha256Lower;

            internal CachedFileHash(long length, long lastWriteTicksUtc, string sha256Lower)
            {
                Length = length;
                LastWriteTicksUtc = lastWriteTicksUtc;
                Sha256Lower = sha256Lower;
            }
        }

        private static readonly object CacheLock = new object();
        private static readonly Dictionary<string, CachedFileHash> HashCache =
            new Dictionary<string, CachedFileHash>(StringComparer.OrdinalIgnoreCase);

        // The exact Assembly-CSharp used for static analysis and the recorded 2.7.0x runs.
        internal const string SupportedSha256 = "2cb7160b7154d4ffacc77b9c51b1eb26199e1294300f04fdfc073367b2ef8953";

        internal static string GetSha256(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            string fullPath = Path.GetFullPath(path);
            var info = new FileInfo(fullPath);
            if (!info.Exists) throw new FileNotFoundException("Assembly file not found.", fullPath);

            long length = info.Length;
            long ticks = info.LastWriteTimeUtc.Ticks;

            lock (CacheLock)
            {
                if (HashCache.TryGetValue(fullPath, out CachedFileHash cached) &&
                    cached.Length == length &&
                    cached.LastWriteTicksUtc == ticks)
                {
                    return cached.Sha256Lower;
                }
            }

            string computed;
            using (var stream = File.OpenRead(fullPath))
            using (var algorithm = SHA256.Create())
                computed = BitConverter.ToString(algorithm.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();

            lock (CacheLock)
            {
                HashCache[fullPath] = new CachedFileHash(length, ticks, computed);
            }
            return computed;
        }

        internal static bool Matches(string path)
        {
            return string.Equals(GetSha256(path), SupportedSha256, StringComparison.OrdinalIgnoreCase);
        }
    }
}
