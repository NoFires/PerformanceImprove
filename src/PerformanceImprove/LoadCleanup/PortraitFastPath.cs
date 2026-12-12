using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Kingmaker.Blueprints;
using UnityEngine;

namespace PerformanceImprove.LoadCleanup
{
    internal static class PortraitFastPath
    {
        private const string Owner = "PerformanceImprove.LoadCleanup.Portraits";
        private static Harmony harmony;
        private static MethodInfo create;
        private static Func<string, Vector2Int, TextureFormat, Sprite> decode;
        private static bool enabled;
        internal static bool Patched { get; private set; }
        internal static long SkippedCopies, Deferred, Decoded;
        internal static Exception LastError { get; private set; }

        // The supported CNP startup code registers exactly one Image2Sprite replacement.
        private static Dictionary<PortraitData, Sprite> map;
        private static PortraitData key;
        private static Sprite last;
        private static string path;
        private static Vector2Int size;
        private static TextureFormat format;
        private static long length, modified;
        private static bool decoding;

        internal static bool Enabled
        {
            get => enabled;
            set { enabled = value; if (!value) Flush(); }
        }

        internal static bool TryAttach(Type main)
        {
            if (!enabled || Patched || main == null) return false;
            try
            {
                var loader = main.Assembly.GetType("ExtensionMethods.PortraitLoader+Image2Sprite");
                var startup = main.GetNestedType("BlueprintsCache_Patch");
                var small = main.GetNestedType("SmallPortraitInjector");
                if (loader == null || startup == null || small == null) return false;
                return Install(AccessTools.DeclaredMethod(main, "CopyFilesRecursively", new[] { typeof(DirectoryInfo), typeof(DirectoryInfo) }),
                    AccessTools.DeclaredMethod(startup, "Postfix", Type.EmptyTypes),
                    AccessTools.DeclaredMethod(loader, "Create", new[] { typeof(string), typeof(Vector2Int), typeof(TextureFormat) }),
                    AccessTools.DeclaredMethod(small, "Prefix", new[] { typeof(PortraitData), typeof(Sprite).MakeByRefType() }));
            }
            catch (Exception ex) { LastError = ex; return false; }
        }

        internal static bool Install(MethodInfo copy, MethodInfo startup, MethodInfo loader, MethodInfo getter)
        {
            if (copy == null || startup == null || getter == null || loader == null || !loader.IsStatic ||
                loader.ReturnType != typeof(Sprite) || !copy.IsStatic || !startup.IsStatic || !getter.IsStatic) return false;
            try
            {
                create = loader;
                decode = (Func<string, Vector2Int, TextureFormat, Sprite>)loader.CreateDelegate(typeof(Func<string, Vector2Int, TextureFormat, Sprite>));
                harmony = new Harmony(Owner);
                harmony.Patch(getter, prefix: new HarmonyMethod(typeof(PortraitFastPath), nameof(OnGet)));
                harmony.Patch(copy, transpiler: new HarmonyMethod(typeof(PortraitFastPath), nameof(RewriteCopy)));
                harmony.Patch(startup, transpiler: new HarmonyMethod(typeof(PortraitFastPath), nameof(RewriteDecode)));
                LastError = null;
                return Patched = true;
            }
            catch (Exception ex) { LastError = ex; Unload(); return false; }
        }

        private static IEnumerable<CodeInstruction> RewriteCopy(IEnumerable<CodeInstruction> input)
        {
            var code = input.ToList();
            var copy = AccessTools.Method(typeof(FileInfo), nameof(FileInfo.CopyTo), new[] { typeof(string), typeof(bool) });
            if (code.Count(i => i.Calls(copy)) != 1) throw new InvalidOperationException("CNP copy layout changed");
            var ins = code.Single(i => i.Calls(copy));
            ins.opcode = OpCodes.Call;
            ins.operand = AccessTools.Method(typeof(PortraitFastPath), nameof(CopyIfNeeded));
            return code;
        }

        private static FileInfo CopyIfNeeded(FileInfo source, string destination, bool overwrite)
        {
            if (enabled && StartupModOptimizer.RuntimeOn && !overwrite)
            {
                try
                {
                    var existing = new FileInfo(destination);
                    if (existing.Exists && source.Length == existing.Length && source.LastWriteTimeUtc == existing.LastWriteTimeUtc)
                    {
                        SkippedCopies++;
                        return existing;
                    }
                }
                catch (Exception ex) { LastError = ex; }
            }
            return source.CopyTo(destination, overwrite);
        }

        private static IEnumerable<CodeInstruction> RewriteDecode(IEnumerable<CodeInstruction> input)
        {
            var code = input.ToList();
            int index = code.FindIndex(i => i.Calls(create));
            var setter = AccessTools.PropertySetter(typeof(Dictionary<PortraitData, Sprite>), "Item");
            if (index < 0 || index + 1 >= code.Count || !code[index + 1].Calls(setter) || code.Count(i => i.Calls(create)) != 1)
                throw new InvalidOperationException("CNP startup image layout changed");
            code[index].opcode = OpCodes.Call;
            code[index].operand = AccessTools.Method(typeof(PortraitFastPath), nameof(Register));
            code[index + 1].opcode = OpCodes.Nop;
            code[index + 1].operand = null;
            return code;
        }

        private static void Register(Dictionary<PortraitData, Sprite> replacements, PortraitData portrait, string file,
            Vector2Int dimensions, TextureFormat textureFormat)
        {
            if (!enabled || !StartupModOptimizer.RuntimeOn || key != null || replacements.ContainsKey(portrait) || !File.Exists(file))
            {
                replacements[portrait] = decode(file, dimensions, textureFormat);
                return;
            }
            map = replacements;
            key = portrait;
            path = file;
            size = dimensions;
            format = textureFormat;
            length = -1;
            Deferred++;
        }

        private static void OnGet(PortraitData __0)
        {
            if (!ReferenceEquals(__0, key) || key == null || decoding) return;
            try
            {
                decoding = true;
                if (map.TryGetValue(key, out Sprite current) ? !ReferenceEquals(current, last) : !ReferenceEquals(last, null))
                {
                    Forget();
                    return;
                }
                var info = new FileInfo(path);
                if (!info.Exists || (info.Length == length && info.LastWriteTimeUtc.Ticks == modified))
                    return;
                length = info.Length;
                modified = info.LastWriteTimeUtc.Ticks;
                Sprite result = decode(path, size, format);
                if (ReferenceEquals(result, null)) return;
                map[key] = last = result;
                Decoded++;
            }
            catch (IOException ex) { length = -1; LastError = ex; }
            catch (Exception ex) { LastError = ex; }
            finally { decoding = false; }
        }

        private static void Forget()
        {
            key = null;
            map = null;
            last = null;
            path = null;
        }

        internal static void Flush()
        {
            if (key != null && ReferenceEquals(last, null)) OnGet(key);
            Forget();
        }

        internal static void Unload()
        {
            Flush();
            try { harmony?.UnpatchAll(Owner); } catch { }
            harmony = null;
            Patched = false;
            decode = null;
            create = null;
        }
    }
}
