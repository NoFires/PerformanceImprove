using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using HarmonyLib;
using Kingmaker.Blueprints;
using Kingmaker.Blueprints.JsonSystem;
using UnityModManagerNet;

namespace PerformanceImprove.LoadCleanup
{
    /// <summary>
    /// Reflection-only optional optimizations for expensive third-party mod startup work:
    /// 1. Defers <c>CustomNpcPortraits.Main.BlueprintsCache_Patch.popUnitNames()</c> until <c>OnShowGUI</c>
    ///    when <c>SwarmRiddance</c> is off.
    /// 2. Replaces O(N^2) <c>IList.Contains</c> scans in <c>CodexLib.BpCache</c> with O(1) <c>HashSet</c> tracking.
    /// </summary>
    internal static class StartupModOptimizer
    {
        internal const string Owner = "PerformanceImprove.LoadCleanup.StartupModOptimizer";

        private sealed class CodexTarget
        {
            internal readonly Type BpCacheType;
            internal readonly FieldInfo BlueprintsField;
            internal readonly MethodInfo SetIsLoaded;
            internal readonly Dictionary<Type, HashSet<SimpleBlueprint>> SeenByType = new Dictionary<Type, HashSet<SimpleBlueprint>>();

            internal CodexTarget(Type bpCacheType, FieldInfo blueprintsField, MethodInfo setIsLoaded)
            {
                BpCacheType = bpCacheType;
                BlueprintsField = blueprintsField;
                SetIsLoaded = setIsLoaded;
            }
        }

        private static readonly object Sync = new object();
        private static readonly Dictionary<Type, CodexTarget> CodexTargets = new Dictionary<Type, CodexTarget>();
        private static readonly Dictionary<Type, PropertyInfo> CapacityProps = new Dictionary<Type, PropertyInfo>();

        private static UnityModManager.ModEntry entry;
        private static Harmony harmony;
        private static bool installed;

        private static MethodInfo cnpPopUnitNames;
        private static FieldInfo cnpSettingsField;
        private static FieldInfo cnpSwarmField;
        [ThreadStatic] private static bool cnpRunningDeferred;

        internal static volatile bool DeferCnpEnabled;
        internal static volatile bool FastCodexEnabled;
        internal static volatile bool RuntimeOn;

        internal static bool CnpPatched { get; private set; }
        internal static bool CnpDeferred { get; private set; }
        internal static bool CnpMaterialized { get; private set; }
        internal static long CnpMaterializeMs { get; private set; }

        internal static bool CodexPatched { get; private set; }
        internal static long CodexLoadedBlueprints { get; private set; }
        internal static long CodexLoadMs { get; private set; }
        internal static long CodexFastAdds { get; private set; }

        internal static Exception LastError { get; private set; }

        internal static void Configure(bool deferCnp, bool fastCodex)
        {
            DeferCnpEnabled = deferCnp;
            FastCodexEnabled = fastCodex;
        }

        internal static bool Initialize(UnityModManager.ModEntry modEntry, bool deferCnp, bool fastCodex)
        {
            entry = modEntry;
            DeferCnpEnabled = deferCnp;
            FastCodexEnabled = fastCodex;
            RuntimeOn = true;

            if (installed) return true;

            try
            {
                LastError = null;
                harmony = new Harmony(Owner);

                MethodInfo bpInit = AccessTools.DeclaredMethod(typeof(BlueprintsCache), "Init", Type.EmptyTypes);
                if (bpInit != null)
                {
                    harmony.Patch(
                        bpInit,
                        prefix: new HarmonyMethod(typeof(StartupModOptimizer), nameof(EnsureTargetsPatchedPrefix)) { priority = Priority.First });
                }

                ScanAndPatchLoadedAssemblies();
                installed = true;
                entry?.Logger?.Log($"StartupModOptimizer installed (CNP={CnpPatched}, CodexLib={CodexPatched}).");
                return true;
            }
            catch (Exception ex)
            {
                LastError = ex;
                entry?.Logger?.LogException(ex);
                Unload();
                return false;
            }
        }

        internal static void Toggle(bool value)
        {
            if (!value) PortraitFastPath.Flush();
            RuntimeOn = value;
        }

        internal static void ReleaseCodexIndexes()
        {
            // Late additions rebuild only the needed sets from CodexLib's lists.
            lock (Sync)
            {
                foreach (CodexTarget target in CodexTargets.Values)
                    target.SeenByType.Clear();
            }
        }

        internal static void Unload()
        {
            PortraitFastPath.Unload();
            try { harmony?.UnpatchAll(Owner); } catch { }
            harmony = null;
            installed = false;
            RuntimeOn = false;
            CnpPatched = false;
            CnpDeferred = false;
            CnpMaterialized = false;
            CnpMaterializeMs = 0;
            cnpPopUnitNames = null;
            cnpSettingsField = null;
            cnpSwarmField = null;

            lock (Sync)
            {
                CodexTargets.Clear();
                CapacityProps.Clear();
            }

            CodexPatched = false;
            CodexLoadedBlueprints = 0;
            CodexLoadMs = 0;
            CodexFastAdds = 0;
        }

        internal static bool AttachForTesting(Type cnpMainType, Type codexBpCacheType)
        {
            if (harmony == null) harmony = new Harmony(Owner);
            bool ok = false;
            if (cnpMainType != null) ok |= TryAttachCustomNpcPortraits(cnpMainType);
            if (codexBpCacheType != null) ok |= TryAttachCodexLib(codexBpCacheType);
            return ok;
        }

        internal static void EnsureTargetsPatchedPrefix()
        {
            try { ScanAndPatchLoadedAssemblies(); }
            catch (Exception ex) { LastError = ex; }
        }

        private static void ScanAndPatchLoadedAssemblies()
        {
            Assembly[] assemblies;
            try { assemblies = AppDomain.CurrentDomain.GetAssemblies(); }
            catch { return; }

            foreach (Assembly asm in assemblies)
            {
                if (asm == null || asm.IsDynamic) continue;
                try
                {
                    string name = asm.GetName().Name;
                    if ((!CnpPatched || (PortraitFastPath.Enabled && !PortraitFastPath.Patched)) &&
                        string.Equals(name, "CustomNpcPortraits", StringComparison.Ordinal))
                    {
                        Type mainType = asm.GetType("CustomNpcPortraits.Main", throwOnError: false);
                        if (mainType != null) TryAttachCustomNpcPortraits(mainType);
                    }

                    Type bpCacheType = asm.GetType("CodexLib.BpCache", throwOnError: false);
                    if (bpCacheType != null) TryAttachCodexLib(bpCacheType);
                }
                catch (Exception ex)
                {
                    LastError = ex;
                    entry?.Logger?.Log("StartupModOptimizer skipped assembly: " + ex.Message);
                }
            }
        }

        internal static bool ShouldDeferPopUnitNames(bool deferEnabled, bool runtimeOn, bool runningDeferred, bool hasSettings, bool swarmRiddance) =>
            deferEnabled && runtimeOn && !runningDeferred && hasSettings && !swarmRiddance;

        private static bool TryAttachCustomNpcPortraits(Type mainType)
        {
            if (mainType == null || harmony == null) return false;
            if (PortraitFastPath.Enabled && !PortraitFastPath.TryAttach(mainType) && PortraitFastPath.LastError != null)
                entry?.Logger?.Log("CustomNpcPortraits fast path unavailable: " + PortraitFastPath.LastError.Message);
            if (CnpPatched) return false;

            Type bpPatchType = mainType.GetNestedType("BlueprintsCache_Patch", BindingFlags.Public | BindingFlags.NonPublic);
            MethodInfo popUnitNames = bpPatchType?.GetMethod("popUnitNames", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, Type.EmptyTypes, null);
            MethodInfo onShowGui = mainType.GetMethod("OnShowGUI", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(UnityModManager.ModEntry) }, null);
            FieldInfo settingsField = mainType.GetField("settings", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            FieldInfo swarmField = settingsField?.FieldType.GetField("SwarmRiddance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

            if (popUnitNames == null || onShowGui == null || settingsField == null || swarmField == null || swarmField.FieldType != typeof(bool))
                return false;

            cnpPopUnitNames = popUnitNames;
            cnpSettingsField = settingsField;
            cnpSwarmField = swarmField;

            harmony.Patch(
                popUnitNames,
                prefix: new HarmonyMethod(typeof(StartupModOptimizer), nameof(PopUnitNamesPrefix)) { priority = Priority.First });
            harmony.Patch(
                onShowGui,
                prefix: new HarmonyMethod(typeof(StartupModOptimizer), nameof(CnpOnShowGuiPrefix)) { priority = Priority.First });

            CnpPatched = true;
            return true;
        }

        private static bool PopUnitNamesPrefix()
        {
            try
            {
                object settingsObj = cnpSettingsField?.GetValue(null);
                bool swarm = settingsObj != null && cnpSwarmField != null && (bool)cnpSwarmField.GetValue(settingsObj);
                if (!ShouldDeferPopUnitNames(DeferCnpEnabled, RuntimeOn, cnpRunningDeferred, settingsObj != null, swarm))
                    return true;

                CnpDeferred = true;
                entry?.Logger?.Log("Deferred CustomNpcPortraits.popUnitNames() until OnShowGUI.");
                return false;
            }
            catch (Exception ex)
            {
                LastError = ex;
                return true;
            }
        }

        private static void CnpOnShowGuiPrefix()
        {
            try { EnsureCnpMaterialized("on_show_gui"); }
            catch (Exception ex) { LastError = ex; }
        }

        internal static void EnsureCnpMaterialized(string reason)
        {
            lock (Sync)
            {
                if (!CnpDeferred || CnpMaterialized || cnpPopUnitNames == null) return;
                Stopwatch sw = Stopwatch.StartNew();
                cnpRunningDeferred = true;
                try
                {
                    cnpPopUnitNames.Invoke(null, null);
                    CnpMaterialized = true;
                }
                finally
                {
                    cnpRunningDeferred = false;
                    sw.Stop();
                    CnpMaterializeMs = sw.ElapsedMilliseconds;
                }
                entry?.Logger?.Log($"Materialized CustomNpcPortraits.popUnitNames() via {reason} in {CnpMaterializeMs} ms.");
            }
        }

        private static bool TryAttachCodexLib(Type bpCacheType)
        {
            if (bpCacheType == null || harmony == null) return false;
            lock (Sync)
            {
                if (CodexTargets.ContainsKey(bpCacheType)) return false;
            }

            FieldInfo blueprintsField = bpCacheType.GetField("_blueprints", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            PropertyInfo isLoadedProp = bpCacheType.GetProperty("IsLoaded", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo setIsLoaded = isLoadedProp?.GetSetMethod(nonPublic: true);
            MethodInfo loadResources = bpCacheType.GetMethod("LoadResources", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(Stream), typeof(bool) }, null);
            MethodInfo addResource = bpCacheType.GetMethod("AddResource", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(SimpleBlueprint) }, null);

            if (blueprintsField == null ||
                !typeof(Dictionary<Type, IList>).IsAssignableFrom(blueprintsField.FieldType) ||
                isLoadedProp == null ||
                isLoadedProp.PropertyType != typeof(bool) ||
                setIsLoaded == null ||
                loadResources == null ||
                addResource == null)
            {
                return false;
            }

            var target = new CodexTarget(bpCacheType, blueprintsField, setIsLoaded);
            lock (Sync)
            {
                if (CodexTargets.ContainsKey(bpCacheType)) return false;
                CodexTargets[bpCacheType] = target;
            }

            harmony.Patch(
                loadResources,
                prefix: new HarmonyMethod(typeof(StartupModOptimizer), nameof(CodexLoadResourcesPrefix)) { priority = Priority.First });
            harmony.Patch(
                addResource,
                prefix: new HarmonyMethod(typeof(StartupModOptimizer), nameof(CodexAddResourcePrefix)) { priority = Priority.First });

            CodexPatched = true;
            return true;
        }

        private static bool CodexLoadResourcesPrefix(MethodBase __originalMethod, Stream reader, bool checkDupe)
        {
            _ = checkDupe;
            if (!FastCodexEnabled || !RuntimeOn) return true;

            Type keyType = __originalMethod?.DeclaringType;
            CodexTarget target = null;
            if (keyType != null)
            {
                lock (Sync) CodexTargets.TryGetValue(keyType, out target);
            }
            if (target == null) return true;

            if (!(target.BlueprintsField.GetValue(null) is Dictionary<Type, IList> blueprints)) return true;

            Func<BlueprintGuid, SimpleBlueprint> loader = guid =>
            {
                BlueprintsCache cache = ResourcesLibrary.BlueprintsCache;
                return cache != null ? cache.Load(guid) : null;
            };

            Stream stream = reader;
            try
            {
                if (stream == null)
                    stream = target.BpCacheType.Assembly.GetManifestResourceStream("CodexLib.Resources.Blueprints.bin");
            }
            catch
            {
                stream = null;
            }
            if (stream == null) return true;

            Stopwatch sw = Stopwatch.StartNew();
            int loadedCount = 0;
            try
            {
                lock (Sync)
                {
                    using (stream)
                        loadedCount = FastLoadResourcesCore(stream, blueprints, target.SeenByType, loader);
                }
            }
            catch (Exception ex)
            {
                LastError = ex;
                entry?.Logger?.LogException(ex);
            }
            finally
            {
                try { target.SetIsLoaded.Invoke(null, new object[] { true }); } catch { }
                sw.Stop();
            }

            CodexLoadedBlueprints += loadedCount;
            CodexLoadMs += sw.ElapsedMilliseconds;
            entry?.Logger?.Log($"FastCodexLibBpCache loaded {loadedCount} blueprints in {sw.ElapsedMilliseconds} ms.");
            return false;
        }

        private static bool CodexAddResourcePrefix(MethodBase __originalMethod, SimpleBlueprint bp)
        {
            if (!FastCodexEnabled || !RuntimeOn) return true;
            if (bp == null) return false;

            Type keyType = __originalMethod?.DeclaringType;
            CodexTarget target = null;
            if (keyType != null)
            {
                lock (Sync) CodexTargets.TryGetValue(keyType, out target);
            }
            if (target == null) return true;

            if (!(target.BlueprintsField.GetValue(null) is Dictionary<Type, IList> blueprints)) return true;

            lock (Sync)
            {
                FastAddResourceCore(bp, blueprints, target.SeenByType);
                CodexFastAdds++;
            }
            return false;
        }

        internal static int FastLoadResourcesCore(
            Stream stream,
            Dictionary<Type, IList> blueprints,
            Dictionary<Type, HashSet<SimpleBlueprint>> seenByType,
            Func<BlueprintGuid, SimpleBlueprint> loader,
            Func<string, Type> typeResolver = null)
        {
            if (stream == null) throw new ArgumentNullException(nameof(stream));
            if (blueprints == null) throw new ArgumentNullException(nameof(blueprints));
            if (seenByType == null) throw new ArgumentNullException(nameof(seenByType));
            if (loader == null) throw new ArgumentNullException(nameof(loader));

            byte[] guidBuf = new byte[16];
            byte[] buf = new byte[1024];
            int loaded = 0;

            while (ReadBlock(stream, buf, 4, allowCleanEof: true))
            {
                int typeLen = BitConverter.ToInt32(buf, 0);
                if (typeLen <= 0 || typeLen > buf.Length)
                    throw new FormatException("Type length out of range: " + typeLen);

                ReadBlock(stream, buf, typeLen, allowCleanEof: false);
                string typeName = Encoding.ASCII.GetString(buf, 0, typeLen);
                Type type = typeResolver != null ? (typeResolver(typeName) ?? Type.GetType(typeName)) : Type.GetType(typeName);
                if (type == null)
                    throw new FormatException("Type couldn't be parsed '" + typeName + "', length=" + typeLen);

                if (!blueprints.TryGetValue(type, out IList list) || list == null)
                {
                    list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(type));
                    blueprints[type] = list;
                }

                ReadBlock(stream, buf, 4, allowCleanEof: false);
                int count = BitConverter.ToInt32(buf, 0);
                if (count < 0)
                    throw new FormatException("Blueprint count cannot be negative: " + count);

                EnsureListCapacity(list, list.Count + count);
                HashSet<SimpleBlueprint> seen = GetOrSyncSeen(seenByType, type, list);

                for (int i = 0; i < count; i++)
                {
                    ReadBlock(stream, guidBuf, 16, allowCleanEof: false);
                    SimpleBlueprint bp = loader(new BlueprintGuid(guidBuf));
                    if (bp != null && type.IsAssignableFrom(bp.GetType()) && seen.Add(bp))
                    {
                        list.Add(bp);
                        loaded++;
                    }
                }
            }

            return loaded;
        }

        internal static bool FastAddResourceCore(
            SimpleBlueprint bp,
            Dictionary<Type, IList> blueprints,
            Dictionary<Type, HashSet<SimpleBlueprint>> seenByType)
        {
            if (bp == null || blueprints == null || seenByType == null) return false;
            Type bpType = bp.GetType();
            bool addedAny = false;

            foreach (KeyValuePair<Type, IList> kv in blueprints)
            {
                if (kv.Key == null || kv.Value == null) continue;
                if (!kv.Key.IsAssignableFrom(bpType)) continue;

                HashSet<SimpleBlueprint> seen = GetOrSyncSeen(seenByType, kv.Key, kv.Value);
                if (seen.Add(bp))
                {
                    kv.Value.Add(bp);
                    addedAny = true;
                }
            }

            return addedAny;
        }

        private static HashSet<SimpleBlueprint> GetOrSyncSeen(
            Dictionary<Type, HashSet<SimpleBlueprint>> seenByType,
            Type key,
            IList list)
        {
            if (!seenByType.TryGetValue(key, out HashSet<SimpleBlueprint> seen) || seen.Count != list.Count)
            {
                seen = new HashSet<SimpleBlueprint>();
                foreach (object item in list)
                {
                    if (item is SimpleBlueprint sb) seen.Add(sb);
                }
                seenByType[key] = seen;
            }
            return seen;
        }

        private static void EnsureListCapacity(IList list, int minimumCapacity)
        {
            Type listType = list.GetType();
            PropertyInfo prop;
            lock (Sync)
            {
                if (!CapacityProps.TryGetValue(listType, out prop))
                {
                    prop = listType.GetProperty("Capacity", BindingFlags.Public | BindingFlags.Instance);
                    if (prop != null && (prop.PropertyType != typeof(int) || !prop.CanRead || !prop.CanWrite))
                        prop = null;
                    CapacityProps[listType] = prop;
                }
            }
            if (prop == null) return;
            int current = (int)prop.GetValue(list, null);
            if (minimumCapacity > current)
                prop.SetValue(list, minimumCapacity, null);
        }

        private static bool ReadBlock(Stream stream, byte[] buffer, int count, bool allowCleanEof)
        {
            int offset = 0;
            while (offset < count)
            {
                int read = stream.Read(buffer, offset, count - offset);
                if (read == 0)
                {
                    if (allowCleanEof && offset == 0) return false;
                    throw new EndOfStreamException();
                }
                offset += read;
            }
            return true;
        }
    }
}
