using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;

namespace PerformanceImprove.GcTuning
{
    internal enum BootStateKind
    {
        None,
        Ours,
        External,
        Multiple
    }

    internal sealed class OwnershipRecord
    {
        public string Line;
        public int SliceMs;
        public string BeforeSha256;
        public string AfterSha256;
        public bool HasUtf8Bom;
        public string NewLine;
        public string UpdatedUtc;
    }

    internal sealed class BootInspectResult
    {
        internal BootStateKind Kind;
        internal int? ConfiguredValue;
        internal string RawLine;
        internal bool HasBom;
        internal string NewLine;
        internal string OriginalSha256;
    }

    /// <summary>
    /// Ownership-safe editor for Unity's <c>Wrath_Data/boot.config</c>.
    /// Preserves BOM, line endings, and any pre-existing or foreign GC settings.
    /// </summary>
    internal static class BootConfig
    {
        internal const string KeyName = "gc-max-time-slice";
        internal const int MinSliceMs = 1;
        internal const int MaxSliceMs = 8;
        internal const int DefaultSliceMs = 3;
        internal const string OwnershipSuffix = ".PerformanceImprove.json";
        internal const string ForeignBackupSuffix = ".WotRIncrementalGC.original";

        internal static readonly Regex KeyRegex = new Regex(
            @"(?:^|(?<=\r))[ \t]*gc-max-time-slice[ \t]*=[^\r\n]*",
            RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant);

        internal static int ClampSliceMs(int ms)
        {
            if (ms < MinSliceMs) return MinSliceMs;
            if (ms > MaxSliceMs) return MaxSliceMs;
            return ms;
        }

        internal static string FormatLine(int ms) =>
            KeyName + "=" + ClampSliceMs(ms).ToString(CultureInfo.InvariantCulture);

        internal static string Sha256Hex(byte[] bytes)
        {
            byte[] safe = bytes ?? Array.Empty<byte>();
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(safe)).Replace("-", string.Empty).ToLowerInvariant();
        }

        internal static string DecodeUtf8(byte[] source, out bool hasBom)
        {
            byte[] data = source ?? Array.Empty<byte>();
            hasBom = data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF;
            int offset = hasBom ? 3 : 0;
            var strictUtf8 = new UTF8Encoding(false, true);
            string decoded = strictUtf8.GetString(data, offset, data.Length - offset);
            if (decoded.IndexOf('\0') >= 0)
                throw new InvalidDataException("Unsupported boot.config encoding (contains null character).");
            return decoded;
        }

        internal static byte[] EncodeUtf8(string text, bool hasBom)
        {
            byte[] payload = new UTF8Encoding(false, true).GetBytes(text ?? string.Empty);
            if (!hasBom) return payload;
            byte[] result = new byte[3 + payload.Length];
            result[0] = 0xEF;
            result[1] = 0xBB;
            result[2] = 0xBF;
            Buffer.BlockCopy(payload, 0, result, 3, payload.Length);
            return result;
        }

        internal static BootInspectResult Inspect(byte[] bytes, OwnershipRecord record, bool foreignBackupExists)
        {
            bool hasBom;
            string text = DecodeUtf8(bytes, out hasBom);
            string newLine = text.Contains("\r\n") ? "\r\n" : text.Contains("\r") ? "\r" : "\n";
            string sha = Sha256Hex(bytes);
            MatchCollection matches = KeyRegex.Matches(text);

            var result = new BootInspectResult
            {
                HasBom = hasBom,
                NewLine = newLine,
                OriginalSha256 = sha
            };

            if (matches.Count > 1)
            {
                result.Kind = BootStateKind.Multiple;
                return result;
            }

            if (matches.Count == 1)
            {
                string raw = matches[0].Value.TrimEnd('\r');
                result.RawLine = raw;
                result.ConfiguredValue = ParseSliceValue(raw);
                if (foreignBackupExists)
                {
                    result.Kind = BootStateKind.External;
                }
                else
                {
                    bool matchesRecord = record != null &&
                        !string.IsNullOrEmpty(record.Line) &&
                        string.Equals(raw, record.Line, StringComparison.Ordinal);
                    result.Kind = matchesRecord ? BootStateKind.Ours : BootStateKind.External;
                }
                return result;
            }

            result.Kind = foreignBackupExists ? BootStateKind.External : BootStateKind.None;
            return result;
        }

        private static int? ParseSliceValue(string rawLine)
        {
            if (string.IsNullOrEmpty(rawLine)) return null;
            int eq = rawLine.IndexOf('=');
            if (eq < 0) return null;
            string rhs = rawLine.Substring(eq + 1).Trim();
            int parsed;
            return int.TryParse(rhs, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed)
                ? (int?)parsed
                : null;
        }

        internal static byte[] Add(byte[] original, int sliceMs, out OwnershipRecord record)
        {
            BootInspectResult state = Inspect(original, null, false);
            if (state.Kind != BootStateKind.None)
                throw new InvalidOperationException("Cannot add gc-max-time-slice: key already exists (" + state.Kind + ").");

            bool hasBom;
            string text = DecodeUtf8(original, out hasBom);
            int clamped = ClampSliceMs(sliceMs);
            string line = FormatLine(clamped);
            string updatedText = text.Length == 0 ? (line + state.NewLine) : (line + state.NewLine + text);
            byte[] updatedBytes = EncodeUtf8(updatedText, hasBom);

            record = new OwnershipRecord
            {
                Line = line,
                SliceMs = clamped,
                BeforeSha256 = state.OriginalSha256,
                AfterSha256 = Sha256Hex(updatedBytes),
                HasUtf8Bom = hasBom,
                NewLine = state.NewLine,
                UpdatedUtc = DateTime.UtcNow.ToString("O")
            };
            return updatedBytes;
        }

        internal static byte[] UpdateValue(byte[] current, OwnershipRecord existing, int sliceMs, out OwnershipRecord updatedRecord)
        {
            BootInspectResult state = Inspect(current, existing, false);
            if (state.Kind != BootStateKind.Ours)
                throw new InvalidOperationException("Cannot update gc-max-time-slice: entry is not owned by PerformanceImprove (" + state.Kind + ").");

            bool hasBom;
            string text = DecodeUtf8(current, out hasBom);
            MatchCollection matches = KeyRegex.Matches(text);
            if (matches.Count != 1)
                throw new InvalidOperationException("Expected exactly one owned gc-max-time-slice entry.");

            int clamped = ClampSliceMs(sliceMs);
            string line = FormatLine(clamped);
            Match match = matches[0];
            string updatedText = text.Substring(0, match.Index) + line + text.Substring(match.Index + match.Length);
            byte[] updatedBytes = EncodeUtf8(updatedText, hasBom);

            updatedRecord = new OwnershipRecord
            {
                Line = line,
                SliceMs = clamped,
                BeforeSha256 = existing.BeforeSha256,
                AfterSha256 = Sha256Hex(updatedBytes),
                HasUtf8Bom = hasBom,
                NewLine = state.NewLine,
                UpdatedUtc = DateTime.UtcNow.ToString("O")
            };
            return updatedBytes;
        }

        internal static byte[] Remove(byte[] current, OwnershipRecord existing)
        {
            BootInspectResult state = Inspect(current, existing, false);
            if (state.Kind != BootStateKind.Ours)
                throw new InvalidOperationException("Cannot remove gc-max-time-slice: entry is not owned by PerformanceImprove (" + state.Kind + ").");

            bool hasBom;
            string text = DecodeUtf8(current, out hasBom);
            MatchCollection matches = KeyRegex.Matches(text);
            if (matches.Count != 1)
                throw new InvalidOperationException("Expected exactly one owned gc-max-time-slice entry.");

            Match match = matches[0];
            int start = match.Index;
            int end = match.Index + match.Length;

            // Consume the trailing line terminator if present; otherwise consume the preceding one.
            if (end + 1 < text.Length && text[end] == '\r' && text[end + 1] == '\n')
                end += 2;
            else if (end < text.Length && (text[end] == '\n' || text[end] == '\r'))
                end += 1;
            else if (start >= 2 && text[start - 2] == '\r' && text[start - 1] == '\n')
                start -= 2;
            else if (start >= 1 && (text[start - 1] == '\n' || text[start - 1] == '\r'))
                start -= 1;

            string updatedText = text.Substring(0, start) + text.Substring(end);
            return EncodeUtf8(updatedText, hasBom);
        }

        internal static void WriteAtomic(string path, byte[] expectedOriginal, byte[] updated)
        {
            if (string.IsNullOrEmpty(path)) throw new ArgumentException("path");
            string tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(tempPath, updated ?? Array.Empty<byte>());
                byte[] current = File.ReadAllBytes(path);
                if (!current.SequenceEqual(expectedOriginal ?? Array.Empty<byte>()))
                    throw new IOException("boot.config changed concurrently before replacement.");
                if (File.Exists(path + ForeignBackupSuffix))
                    throw new IOException("Another incremental GC manager owns boot.config.");
                File.Replace(tempPath, path, null);
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    try { File.Delete(tempPath); } catch { }
                }
            }
        }

        internal static void WriteOwned(string path, byte[] original, byte[] updated, OwnershipRecord record)
        {
            WriteAtomic(path, original, updated);
            try { SaveOwnership(path, record); }
            catch
            {
                // Revert only our own bytes. Never roll back a concurrent edit.
                WriteAtomic(path, updated, original);
                throw;
            }
        }

        internal static string OwnershipPath(string bootPath) => bootPath + OwnershipSuffix;

        internal static OwnershipRecord LoadOwnership(string bootPath)
        {
            if (string.IsNullOrEmpty(bootPath)) return null;
            string metaPath = OwnershipPath(bootPath);
            if (!File.Exists(metaPath)) return null;
            try
            {
                string json = File.ReadAllText(metaPath, Encoding.UTF8);
                var record = JsonConvert.DeserializeObject<OwnershipRecord>(json);
                if (record == null || record.SliceMs != ClampSliceMs(record.SliceMs) ||
                    record.Line != FormatLine(record.SliceMs) ||
                    !Regex.IsMatch(record.BeforeSha256 ?? "", @"\A[0-9a-fA-F]{64}\z") ||
                    !Regex.IsMatch(record.AfterSha256 ?? "", @"\A[0-9a-fA-F]{64}\z"))
                    return null;
                return record;
            }
            catch
            {
                return null;
            }
        }

        internal static void SaveOwnership(string bootPath, OwnershipRecord record)
        {
            if (string.IsNullOrEmpty(bootPath) || record == null) return;
            string metaPath = OwnershipPath(bootPath);
            string tempPath = metaPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                string json = JsonConvert.SerializeObject(record, Formatting.Indented);
                File.WriteAllText(tempPath, json, new UTF8Encoding(false));
                if (File.Exists(metaPath))
                    File.Replace(tempPath, metaPath, null);
                else
                    File.Move(tempPath, metaPath);
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    try { File.Delete(tempPath); } catch { }
                }
            }
        }

        internal static void DeleteOwnership(string bootPath)
        {
            if (string.IsNullOrEmpty(bootPath)) return;
            string metaPath = OwnershipPath(bootPath);
            if (File.Exists(metaPath))
                File.Delete(metaPath);
        }
    }
}
