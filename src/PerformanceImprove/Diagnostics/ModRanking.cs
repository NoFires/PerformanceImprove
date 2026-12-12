using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection.Emit;
using System.Threading.Tasks;
using HarmonyLib;
using UnityModManagerNet;
using Entry = UnityModManagerNet.UnityModManager.ModEntry;

namespace PerformanceImprove.Diagnostics
{
    internal static class ModRanking
    {
        private const string Owner = "PerformanceImprove.ModRanking";
        private static Harmony harmony;
        private static Task<Dictionary<string, double>> startupRead;
        internal static string Error { get; private set; }
        internal static bool Active => harmony != null;
        internal static readonly Dictionary<string, Totals> Runtime = new Dictionary<string, Totals>();
        internal static readonly Dictionary<string, double> Startup = new Dictionary<string, double>();

        internal sealed class Totals
        {
            internal long Calls, Total, Peak;
            internal double Milliseconds => Total * 1000d / Stopwatch.Frequency;
            internal double MaxMs => Peak * 1000d / Stopwatch.Frequency;
        }

        internal static bool Start()
        {
            if (Active) return true;
            try
            {
                Error = null;
                harmony = new Harmony(Owner);
                foreach (var phase in new[] { "Update", "LateUpdate", "FixedUpdate" })
                    harmony.Patch(AccessTools.DeclaredMethod(typeof(UnityModManager.UI), phase),
                        transpiler: new HarmonyMethod(typeof(ModRanking), nameof(Rewrite)));
                return true;
            }
            catch (Exception ex)
            {
                Error = ex.Message;
                Stop();
                return false;
            }
        }

        internal static bool Stop()
        {
            try { harmony?.UnpatchAll(Owner); }
            catch (Exception ex) { Error = ex.Message; return false; }
            harmony = null;
            startupRead = null;
            Startup.Clear();
            Runtime.Clear();
            return true;
        }

        // Instrument only the UMM dispatcher. Mods retain ownership of their delegates.
        internal static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var invoke = AccessTools.Method(typeof(Action<Entry, float>), "Invoke");
            var site = code.Single(i => i.Calls(invoke));
            site.opcode = OpCodes.Call;
            site.operand = AccessTools.Method(typeof(ModRanking), nameof(Invoke));
            return code;
        }

        private static void Invoke(Action<Entry, float> callback, Entry mod, float dt)
        {
            string id = mod?.Info?.Id;
            if (string.IsNullOrEmpty(id) || id == "PerformanceImprove") { callback(mod, dt); return; }
            if (!Runtime.TryGetValue(id, out var row)) Runtime[id] = row = new Totals();
            long begin = Stopwatch.GetTimestamp();
            try { callback(mod, dt); }
            finally
            {
                long ticks = Stopwatch.GetTimestamp() - begin;
                row.Calls++;
                row.Total += ticks;
                if (ticks > row.Peak) row.Peak = ticks;
            }
        }

        // UMM writes startup timings to the native console, including mods loaded before us.
        internal static Dictionary<string, double> ParseStartup(TextReader reader, IEnumerable<string> known)
        {
            var ids = new HashSet<string>(known);
            var result = new Dictionary<string, double>();
            const string marker = "] Loading time ";
            string line;
            while ((line = reader.ReadLine()) != null)
            {
                if (line.Length < 20 || line[0] != '[' || !line.EndsWith(" s.", StringComparison.Ordinal)) continue;
                int end = line.IndexOf(marker, StringComparison.Ordinal);
                if (end <= 1) continue;
                string id = line.Substring(1, end - 1);
                if (!ids.Contains(id) || result.ContainsKey(id)) continue;
                int start = end + marker.Length;
                if (start >= line.Length - 3) continue;
                string number = line.Substring(start, line.Length - start - 3).Replace(',', '.');
                if (double.TryParse(number, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var seconds)
                    && seconds >= 0 && seconds < 86400) result[id] = seconds * 1000;
            }
            return result;
        }

        internal static void Tick()
        {
            if (!Active || Startup.Count != 0 || Error != null) return;
            try
            {
                if (startupRead == null)
                {
                    string path = UnityEngine.Application.consoleLogPath;
                    if (string.IsNullOrEmpty(path)) path = Path.Combine(UnityEngine.Application.persistentDataPath, "Player.log");
                    var ids = UnityModManager.modEntries.Select(m => m.Info.Id).ToArray();
                    startupRead = Task.Run(() =>
                    {
                        using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                        using (var reader = new StreamReader(f))
                        {
                            if (f.Length > 32 * 1024 * 1024) throw new IOException("Player.log exceeds 32 MiB");
                            return ParseStartup(reader, ids);
                        }
                    });
                }
                if (!startupRead.IsCompleted) return;
                foreach (var pair in startupRead.GetAwaiter().GetResult()) Startup[pair.Key] = pair.Value;
                if (Startup.Count == 0) Error = "No UMM loading times in Player.log";
                startupRead = null;
            }
            catch (Exception ex) { Error = ex.Message; }
        }

        internal static void Emit(LogSink sink, double now)
        {
            if (!Active || sink == null || sink.LimitReached) return;
            foreach (var item in Runtime)
                sink.Write(now, "mod_time", "id", item.Key, "calls", item.Value.Calls,
                    "total_ms", item.Value.Milliseconds, "max_ms", item.Value.MaxMs);
            foreach (var item in Startup)
                sink.Write(now, "mod_time", "id", item.Key, "load_ms", item.Value);
        }
    }
}
