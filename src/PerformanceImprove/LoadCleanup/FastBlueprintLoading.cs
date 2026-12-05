using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using System.Text;
using System.Threading;
using HarmonyLib;
using Kingmaker;
using Kingmaker.Blueprints;
using Kingmaker.Blueprints.JsonSystem;
using Kingmaker.Blueprints.JsonSystem.BinaryFormat;
using Kingmaker.Blueprints.JsonSystem.Converters;
using Kingmaker.BundlesLoading;
using Kingmaker.Localization;
using Kingmaker.Localization.Shared;
using Kingmaker.Modding;
using UnityEngine;
using UnityModManagerNet;

namespace PerformanceImprove.LoadCleanup
{
    /// <summary>
    /// Accelerates startup blueprint deserialization and mod <c>BlueprintsCache.Init</c> patching
    /// without altering loaded blueprint objects:
    /// 1. Replaces per-object reflection <c>GetConstructor().Invoke()</c> and <c>Activator.CreateInstance</c>
    ///    with compiled <see cref="DynamicMethod"/> factories.
    /// 2. Caches <see cref="PrimitiveSerializer.ReadType"/> GUID-to-Type lookups in a <see cref="ConcurrentDictionary{Guid,Type}"/>
    ///    and reuses <c>m_GuidBuffer</c> in <see cref="PrimitiveSerializer.BlueprintReference"/>.
    /// 3. Pre-reads <c>blueprints-pack.bbp</c> into memory on &gt;= 16 GB RAM machines until <c>MainMenu.Start</c>,
    ///    eliminating tens of thousands of small 4 KB FileStream seeks, then frees the buffer before gameplay.
    /// 4. Temporarily memoizes third-party <c>TagEncyclopediaEntries(string)</c> regex work during startup
    ///    and drops the cache once <c>MainMenu.Start</c> finishes.
    /// </summary>
    internal static class FastBlueprintLoading
    {
        internal const string Owner = "PerformanceImprove.LoadCleanup.FastBlueprintLoading";
        internal const int MinimumMemoryMb = 16000;
        internal const long MaxPackBytes = 512L * 1024L * 1024L;

        private static readonly ConcurrentDictionary<Type, Func<object>> FactoryCache =
            new ConcurrentDictionary<Type, Func<object>>();
        private static readonly ConcurrentDictionary<Guid, Type> TypeByGuidCache =
            new ConcurrentDictionary<Guid, Type>();

        private static readonly object PackStateLock = new object();
        private static MemoryStream memStream;
        private static BinaryReader memReader;
        private static ReflectionBasedSerializer memSerializer;
        private static BlueprintsCache startupPackInstance;
        private static object packLockObj;
        private static volatile bool startupPackActive;

        internal delegate bool TryGetLoadedEntryDelegate(BlueprintsCache cache, BlueprintGuid guid, out uint offset, out SimpleBlueprint blueprint);

        private static FieldInfo primitiveReaderField;
        private static FieldInfo primitiveBufferField;
        private static FieldInfo cacheLockField;
        private static TryGetLoadedEntryDelegate tryGetLoadedEntryDelegate;
        private static Action<BlueprintsCache, BlueprintGuid, uint, SimpleBlueprint> setLoadedEntryDelegate;

        private static readonly object TagLock = new object();
        private static readonly HashSet<MethodInfo> PatchedTagMethods = new HashSet<MethodInfo>();
        private static readonly ConcurrentDictionary<MethodInfo, ConcurrentDictionary<string, string>> TagCaches =
            new ConcurrentDictionary<MethodInfo, ConcurrentDictionary<string, string>>();
        private static volatile Locale cachedTagLocale = Locale.Sound;
        private static volatile bool startupTagCacheActive;

        private static Harmony harmony;
        private static UnityModManager.ModEntry entry;
        private static bool installed;

        internal static bool Enabled = false;
        internal static bool RuntimeOn = true;
        internal static long FastObjectCreates;
        internal static long FastBlueprintRefs;
        internal static long FastTypeLookups;
        internal static long InMemoryPackLoads;
        internal static long TagCacheHits;
        internal static long StartupPackMegabytes;
        internal static long StartupPackLoadMs;
        internal static bool PackReleased;
        internal static long Faults;
        internal static Exception LastError;
        internal static bool HasPatch => installed && harmony != null;

        internal static bool ShouldUseInMemoryPack(
            bool enabled,
            bool runtimeOn,
            int systemMemoryMb,
            long packFileBytes) =>
            enabled && runtimeOn &&
            systemMemoryMb >= MinimumMemoryMb &&
            packFileBytes > 0 &&
            packFileBytes <= MaxPackBytes;

        internal static Func<object> CreateCompiledFactory(Type type)
        {
            if (type == null) throw new ArgumentNullException(nameof(type));
            return FactoryCache.GetOrAdd(type, BuildFactory);
        }

        private static Func<object> BuildFactory(Type type)
        {
            try
            {
                if (type.IsValueType)
                {
                    var dm = new DynamicMethod(
                        "PI_InitVal_" + type.Name,
                        typeof(object),
                        Type.EmptyTypes,
                        typeof(FastBlueprintLoading).Module,
                        skipVisibility: true);
                    ILGenerator il = dm.GetILGenerator();
                    LocalBuilder local = il.DeclareLocal(type);
                    il.Emit(OpCodes.Ldloca_S, local);
                    il.Emit(OpCodes.Initobj, type);
                    il.Emit(OpCodes.Ldloc, local);
                    il.Emit(OpCodes.Box, type);
                    il.Emit(OpCodes.Ret);
                    return (Func<object>)dm.CreateDelegate(typeof(Func<object>));
                }

                ConstructorInfo ctor = type.GetConstructor(Type.EmptyTypes);
                if (ctor != null)
                {
                    var dm = new DynamicMethod(
                        "PI_New_" + type.Name,
                        typeof(object),
                        Type.EmptyTypes,
                        typeof(FastBlueprintLoading).Module,
                        skipVisibility: true);
                    ILGenerator il = dm.GetILGenerator();
                    il.Emit(OpCodes.Newobj, ctor);
                    if (ctor.DeclaringType != typeof(object))
                    {
                        il.Emit(OpCodes.Castclass, typeof(object));
                    }
                    il.Emit(OpCodes.Ret);
                    return (Func<object>)dm.CreateDelegate(typeof(Func<object>));
                }
            }
            catch
            {
                // Fall back to FormatterServices below if DynamicMethod cannot target the type.
            }

            return () => FormatterServices.GetUninitializedObject(type);
        }

        internal static bool IsEncyclopediaTagCandidate(Type type, MethodInfo method) =>
            type != null &&
            (type.Name == "DescriptionTools" || type.Name == "EncyclopediaTool") &&
            method != null &&
            method.IsStatic &&
            method.Name == "TagEncyclopediaEntries" &&
            method.ReturnType == typeof(string) &&
            method.GetParameters().Length == 1 &&
            method.GetParameters()[0].ParameterType == typeof(string);

        internal static bool Initialize(UnityModManager.ModEntry modEntry, bool configuredEnabled)
        {
            entry = modEntry;
            Enabled = configuredEnabled;
            LastError = null;
            if (installed) return true;

            try
            {
                MethodInfo createObject = AccessTools.DeclaredMethod(
                    typeof(ReflectionBasedSerializer),
                    "CreateObject",
                    new[] { typeof(Type) })
                    ?? throw new MissingMethodException(typeof(ReflectionBasedSerializer).FullName, "CreateObject");

                MethodInfo bpRef = AccessTools.DeclaredMethod(
                    typeof(PrimitiveSerializer),
                    "BlueprintReference",
                    new[] { typeof(BlueprintReferenceBase).MakeByRefType(), typeof(Type) })
                    ?? throw new MissingMethodException(typeof(PrimitiveSerializer).FullName, "BlueprintReference");

                MethodInfo readType = AccessTools.DeclaredMethod(
                    typeof(PrimitiveSerializer),
                    "ReadType",
                    Type.EmptyTypes)
                    ?? throw new MissingMethodException(typeof(PrimitiveSerializer).FullName, "ReadType");

                primitiveReaderField = AccessTools.Field(typeof(PrimitiveSerializer), "m_Reader")
                    ?? throw new MissingFieldException(typeof(PrimitiveSerializer).FullName, "m_Reader");
                primitiveBufferField = AccessTools.Field(typeof(PrimitiveSerializer), "m_GuidBuffer")
                    ?? throw new MissingFieldException(typeof(PrimitiveSerializer).FullName, "m_GuidBuffer");

                MethodInfo cacheInit = AccessTools.DeclaredMethod(typeof(BlueprintsCache), "Init", Type.EmptyTypes)
                    ?? throw new MissingMethodException(typeof(BlueprintsCache).FullName, "Init");
                MethodInfo cacheLoad = AccessTools.DeclaredMethod(typeof(BlueprintsCache), "Load", new[] { typeof(BlueprintGuid) })
                    ?? throw new MissingMethodException(typeof(BlueprintsCache).FullName, "Load");
                cacheLockField = AccessTools.Field(typeof(BlueprintsCache), "m_Lock")
                    ?? throw new MissingFieldException(typeof(BlueprintsCache).FullName, "m_Lock");
                tryGetLoadedEntryDelegate = BuildTryGetLoadedEntryDelegate();
                setLoadedEntryDelegate = BuildSetLoadedEntryDelegate();

                MethodInfo menuStart = AccessTools.DeclaredMethod(typeof(MainMenu), "Start", Type.EmptyTypes)
                    ?? throw new MissingMethodException(typeof(MainMenu).FullName, "Start");

                harmony = new Harmony(Owner);
                harmony.Patch(
                    createObject,
                    prefix: new HarmonyMethod(typeof(FastBlueprintLoading), nameof(CreateObjectPrefix)) { priority = Priority.First });
                harmony.Patch(
                    bpRef,
                    prefix: new HarmonyMethod(typeof(FastBlueprintLoading), nameof(BlueprintReferencePrefix)) { priority = Priority.First });
                harmony.Patch(
                    readType,
                    prefix: new HarmonyMethod(typeof(FastBlueprintLoading), nameof(ReadTypePrefix)) { priority = Priority.First });
                harmony.Patch(
                    cacheInit,
                    prefix: new HarmonyMethod(typeof(FastBlueprintLoading), nameof(CacheInitPrefix)) { priority = Priority.First },
                    postfix: new HarmonyMethod(typeof(FastBlueprintLoading), nameof(CacheInitPostfix)) { priority = Priority.First });
                harmony.Patch(
                    cacheLoad,
                    prefix: new HarmonyMethod(typeof(FastBlueprintLoading), nameof(CacheLoadPrefix)) { priority = Priority.Last });
                harmony.Patch(
                    menuStart,
                    postfix: new HarmonyMethod(typeof(FastBlueprintLoading), nameof(MainMenuStartPostfix)) { priority = Priority.Last });

                installed = true;
                entry?.Logger?.Log("Fast blueprint loading installed (enabled=" + Enabled + ").");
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

        internal static bool Configure(bool value)
        {
            Enabled = value;
            if (!value) ReleaseStartupCaches();
            return true;
        }

        internal static bool Toggle(bool runtimeOn)
        {
            RuntimeOn = runtimeOn;
            if (!runtimeOn) ReleaseStartupCaches();
            return true;
        }

        internal static void Unload()
        {
            installed = false;
            ReleaseStartupCaches();
            try { harmony?.UnpatchAll(Owner); } catch { }
            harmony = null;
            primitiveReaderField = null;
            primitiveBufferField = null;
            cacheLockField = null;
            tryGetLoadedEntryDelegate = null;
            setLoadedEntryDelegate = null;
            FactoryCache.Clear();
            TypeByGuidCache.Clear();
            lock (TagLock)
            {
                PatchedTagMethods.Clear();
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int ReadUnitySystemMemoryMb() => SystemInfo.systemMemorySize;

        private static int SafeReadSystemMemoryMb()
        {
            try { return ReadUnitySystemMemoryMb(); }
            catch { return -1; }
        }

        private static bool CreateObjectPrefix(Type type, ref object __result)
        {
            if (!Enabled || !RuntimeOn || type == null) return true;
            try
            {
                __result = CreateCompiledFactory(type)();
                Interlocked.Increment(ref FastObjectCreates);
                return false;
            }
            catch
            {
                return true;
            }
        }

        private static bool BlueprintReferencePrefix(object __instance, ref BlueprintReferenceBase obj, Type type)
        {
            if (!Enabled || !RuntimeOn || __instance == null || type == null) return true;
            if (__instance is PrimitiveSerializer ps && ps.WriteMode) return true;

            try
            {
                BinaryReader reader = primitiveReaderField?.GetValue(__instance) as BinaryReader;
                byte[] buf = primitiveBufferField?.GetValue(__instance) as byte[];
                if (reader == null || buf == null || buf.Length != 16) return true;

                int offset = 0;
                while (offset < 16)
                {
                    int read = reader.Read(buf, offset, 16 - offset);
                    if (read <= 0) break;
                    offset += read;
                }

                BlueprintGuid guid;
                if (offset == 16)
                {
                    guid = new BlueprintGuid(buf);
                }
                else
                {
                    byte[] partial = new byte[offset];
                    Buffer.BlockCopy(buf, 0, partial, 0, offset);
                    guid = new BlueprintGuid(partial);
                }

                if (!(CreateCompiledFactory(type)() is BlueprintReferenceBase created))
                    return true;

                created.ReadGuidFromGuid(guid);
                obj = created;
                Interlocked.Increment(ref FastBlueprintRefs);
                return false;
            }
            catch
            {
                return true;
            }
        }

        private static bool ReadTypePrefix(object __instance, ref Type __result)
        {
            if (!Enabled || !RuntimeOn || __instance == null) return true;

            BinaryReader reader = primitiveReaderField?.GetValue(__instance) as BinaryReader;
            byte[] buf = primitiveBufferField?.GetValue(__instance) as byte[];
            if (reader == null || buf == null || buf.Length != 16) return true;

            int offset = 0;
            while (offset < 16)
            {
                int read = reader.Read(buf, offset, 16 - offset);
                if (read <= 0) break;
                offset += read;
            }
            if (offset < 16) Array.Clear(buf, offset, 16 - offset);

            var guid = new Guid(buf);
            if (guid == Guid.Empty)
            {
                __result = null;
                return false;
            }

            if (TypeByGuidCache.TryGetValue(guid, out Type cached))
            {
                __result = cached;
                Interlocked.Increment(ref FastTypeLookups);
                return false;
            }

            try
            {
                Type resolved = ((GuidClassBinder)Json.Serializer.Binder).BindToType("", guid.ToString("N"));
                if (resolved != null) TypeByGuidCache[guid] = resolved;
                __result = resolved;
                Interlocked.Increment(ref FastTypeLookups);
                return false;
            }
            catch (KeyNotFoundException)
            {
                throw new NotImplementedException($"TypeId {guid} is not found in type cache");
            }
        }

        private static void CacheInitPrefix()
        {
            if (!Enabled || !RuntimeOn) return;
            try
            {
                InstallEncyclopediaTagCaches();
            }
            catch (Exception ex)
            {
                RecordFault("InstallTagCaches", ex);
            }
        }

        internal static bool TryGetLoadedEntry(BlueprintsCache cache, BlueprintGuid guid, out uint offset, out SimpleBlueprint blueprint)
        {
            if (cache != null && tryGetLoadedEntryDelegate != null)
                return tryGetLoadedEntryDelegate(cache, guid, out offset, out blueprint);
            offset = 0;
            blueprint = null;
            return false;
        }

        internal static void SetLoadedEntry(BlueprintsCache cache, BlueprintGuid guid, uint offset, SimpleBlueprint blueprint)
        {
            if (cache != null)
                setLoadedEntryDelegate?.Invoke(cache, guid, offset, blueprint);
        }

        private static void CacheInitPostfix(BlueprintsCache __instance)
        {
            if (!Enabled || !RuntimeOn || __instance == null) return;
            try
            {
                string path = BundlesLoadService.BundlesPath("blueprints-pack.bbp");
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;

                var info = new FileInfo(path);
                if (!ShouldUseInMemoryPack(Enabled, RuntimeOn, SafeReadSystemMemoryMb(), info.Length))
                    return;

                Stopwatch sw = Stopwatch.StartNew();
                byte[] bytes = File.ReadAllBytes(path);
                var ms = new MemoryStream(bytes, writable: false);
                var binReader = new BinaryReader(ms);
                PropertyInfo assetListProp = AccessTools.Property(typeof(UnityObjectConverter), "AssetList")
                    ?? throw new MissingMemberException(typeof(UnityObjectConverter).FullName, "AssetList");
                object assetList = assetListProp.GetValue(null, null);
                ConstructorInfo primCtor = typeof(PrimitiveSerializer).GetConstructors()
                    .FirstOrDefault(c =>
                    {
                        ParameterInfo[] ps = c.GetParameters();
                        return ps.Length == 2 && ps[0].ParameterType == typeof(BinaryReader);
                    })
                    ?? throw new MissingMethodException(typeof(PrimitiveSerializer).FullName, ".ctor(BinaryReader, BlueprintReferencedAssets)");
                var primSerializer = (PrimitiveSerializer)primCtor.Invoke(new[] { binReader, assetList });
                var serializer = new ReflectionBasedSerializer(primSerializer);
                object lockObj = cacheLockField?.GetValue(__instance) ?? new object();

                ReleaseStartupPackOnly();
                lock (PackStateLock)
                {
                    memStream = ms;
                    memReader = binReader;
                    memSerializer = serializer;
                    startupPackInstance = __instance;
                    packLockObj = lockObj;
                    PackReleased = false;
                    startupPackActive = true;
                }

                sw.Stop();
                StartupPackMegabytes = bytes.Length / (1024L * 1024L);
                StartupPackLoadMs = sw.ElapsedMilliseconds;
                entry?.Logger?.Log("FastBlueprintLoading: buffered " + StartupPackMegabytes + " MB pack in " + StartupPackLoadMs + " ms.");
            }
            catch (Exception ex)
            {
                ReleaseStartupPackOnly();
                RecordFault("CacheInitPostfix", ex);
            }
        }

        private static bool CacheLoadPrefix(BlueprintsCache __instance, BlueprintGuid guid, ref SimpleBlueprint __result)
        {
            if (!startupPackActive || !Enabled || !RuntimeOn || !ReferenceEquals(__instance, startupPackInstance))
                return true;

            object lockTarget = packLockObj;
            if (lockTarget == null || tryGetLoadedEntryDelegate == null || setLoadedEntryDelegate == null)
                return true;

            lock (lockTarget)
            {
                if (!startupPackActive || !ReferenceEquals(__instance, startupPackInstance) || memStream == null || memSerializer == null)
                    return true;

                if (!tryGetLoadedEntryDelegate(__instance, guid, out uint offset, out SimpleBlueprint existing))
                    return true;

                if (existing != null)
                {
                    __result = existing;
                    return false;
                }

                if (offset == 0)
                {
                    __result = null;
                    return false;
                }

                memStream.Position = offset;
                SimpleBlueprint bp = null;
                try
                {
                    memSerializer.Blueprint(ref bp);
                }
                catch (Exception ex)
                {
                    PFLog.Default.Error($"Exception when load blueprint. BlueprintGuid = {guid}");
                    ReleaseStartupPackOnly();
                    RecordFault("CacheLoadBlueprint", ex);
                    throw;
                }

                if (bp == null)
                {
                    __result = null;
                    return false;
                }

                object replacement = null;
                OwlcatModificationsManager.Instance?.OnResourceLoaded(bp, guid.ToString(), out replacement);
                bp = (replacement as SimpleBlueprint) ?? bp;
                bp.OnEnable();
                setLoadedEntryDelegate(__instance, guid, offset, bp);
                Interlocked.Increment(ref InMemoryPackLoads);
                __result = bp;
                return false;
            }
        }

        private static void MainMenuStartPostfix()
        {
            ReleaseStartupCaches();
        }

        internal static void ReleaseStartupCaches()
        {
            ReleaseStartupPackOnly();
            startupTagCacheActive = false;
            TagCaches.Clear();
        }

        private static void ReleaseStartupPackOnly()
        {
            object outerLock = packLockObj;
            if (outerLock != null)
            {
                lock (outerLock)
                {
                    DisposeStartupPackInternal();
                }
            }
            else
            {
                DisposeStartupPackInternal();
            }
        }

        private static void DisposeStartupPackInternal()
        {
            lock (PackStateLock)
            {
                bool wasActive = startupPackActive || memStream != null;
                startupPackActive = false;
                startupPackInstance = null;
                packLockObj = null;
                memSerializer = null;
                try { memReader?.Dispose(); } catch { }
                try { memStream?.Dispose(); } catch { }
                memReader = null;
                memStream = null;
                if (wasActive) PackReleased = true;
            }
        }

        private static TryGetLoadedEntryDelegate BuildTryGetLoadedEntryDelegate()
        {
            FieldInfo dictField = AccessTools.Field(typeof(BlueprintsCache), "m_LoadedBlueprints")
                ?? throw new MissingFieldException(typeof(BlueprintsCache).FullName, "m_LoadedBlueprints");
            Type entryType = typeof(BlueprintsCache).GetNestedType("BlueprintCacheEntry", BindingFlags.NonPublic | BindingFlags.Public)
                ?? throw new MissingMemberException(typeof(BlueprintsCache).FullName, "BlueprintCacheEntry");
            FieldInfo offsetField = AccessTools.Field(entryType, "Offset")
                ?? throw new MissingFieldException(entryType.FullName, "Offset");
            FieldInfo bpField = AccessTools.Field(entryType, "Blueprint")
                ?? throw new MissingFieldException(entryType.FullName, "Blueprint");
            MethodInfo tryGetValue = AccessTools.DeclaredMethod(
                dictField.FieldType,
                "TryGetValue",
                new[] { typeof(BlueprintGuid), entryType.MakeByRefType() })
                ?? throw new MissingMethodException(dictField.FieldType.FullName, "TryGetValue");

            var dm = new DynamicMethod(
                "PI_TryGetLoadedBlueprintEntry",
                typeof(bool),
                new[]
                {
                    typeof(BlueprintsCache),
                    typeof(BlueprintGuid),
                    typeof(uint).MakeByRefType(),
                    typeof(SimpleBlueprint).MakeByRefType()
                },
                typeof(FastBlueprintLoading).Module,
                skipVisibility: true);
            ILGenerator il = dm.GetILGenerator();
            LocalBuilder entryLocal = il.DeclareLocal(entryType);
            Label foundLabel = il.DefineLabel();

            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stind_I4);
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Stind_Ref);

            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, dictField);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloca_S, entryLocal);
            il.Emit(OpCodes.Callvirt, tryGetValue);
            il.Emit(OpCodes.Brtrue_S, foundLabel);

            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(foundLabel);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldloca_S, entryLocal);
            il.Emit(OpCodes.Ldfld, offsetField);
            il.Emit(OpCodes.Stind_I4);

            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Ldloca_S, entryLocal);
            il.Emit(OpCodes.Ldfld, bpField);
            il.Emit(OpCodes.Stind_Ref);

            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ret);

            return (TryGetLoadedEntryDelegate)dm.CreateDelegate(typeof(TryGetLoadedEntryDelegate));
        }

        private static Action<BlueprintsCache, BlueprintGuid, uint, SimpleBlueprint> BuildSetLoadedEntryDelegate()
        {
            FieldInfo dictField = AccessTools.Field(typeof(BlueprintsCache), "m_LoadedBlueprints")
                ?? throw new MissingFieldException(typeof(BlueprintsCache).FullName, "m_LoadedBlueprints");
            Type entryType = typeof(BlueprintsCache).GetNestedType("BlueprintCacheEntry", BindingFlags.NonPublic | BindingFlags.Public)
                ?? throw new MissingMemberException(typeof(BlueprintsCache).FullName, "BlueprintCacheEntry");
            FieldInfo offsetField = AccessTools.Field(entryType, "Offset")
                ?? throw new MissingFieldException(entryType.FullName, "Offset");
            FieldInfo bpField = AccessTools.Field(entryType, "Blueprint")
                ?? throw new MissingFieldException(entryType.FullName, "Blueprint");
            MethodInfo setItem = AccessTools.PropertySetter(dictField.FieldType, "Item")
                ?? throw new MissingMethodException(dictField.FieldType.FullName, "set_Item");

            var dm = new DynamicMethod(
                "PI_SetLoadedBlueprintEntry",
                typeof(void),
                new[] { typeof(BlueprintsCache), typeof(BlueprintGuid), typeof(uint), typeof(SimpleBlueprint) },
                typeof(FastBlueprintLoading).Module,
                skipVisibility: true);
            ILGenerator il = dm.GetILGenerator();
            LocalBuilder entryLocal = il.DeclareLocal(entryType);

            il.Emit(OpCodes.Ldloca_S, entryLocal);
            il.Emit(OpCodes.Initobj, entryType);
            il.Emit(OpCodes.Ldloca_S, entryLocal);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Stfld, offsetField);
            il.Emit(OpCodes.Ldloca_S, entryLocal);
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Stfld, bpField);

            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, dictField);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloc, entryLocal);
            il.Emit(OpCodes.Callvirt, setItem);
            il.Emit(OpCodes.Ret);

            return (Action<BlueprintsCache, BlueprintGuid, uint, SimpleBlueprint>)
                dm.CreateDelegate(typeof(Action<BlueprintsCache, BlueprintGuid, uint, SimpleBlueprint>));
        }

        private static void InstallEncyclopediaTagCaches()
        {
            if (harmony == null) return;
            startupTagCacheActive = true;
            try { cachedTagLocale = LocalizationManager.CurrentLocale; }
            catch { cachedTagLocale = Locale.enGB; }

            var prefix = new HarmonyMethod(typeof(FastBlueprintLoading), nameof(TagEncyclopediaPrefix)) { priority = Priority.First };
            var postfix = new HarmonyMethod(typeof(FastBlueprintLoading), nameof(TagEncyclopediaPostfix)) { priority = Priority.First };
            Stopwatch sw = Stopwatch.StartNew();
            int patchedCount = 0;

            Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
            foreach (Assembly asm in assemblies)
            {
                if (asm == null || asm.IsDynamic) continue;
                string asmName = asm.GetName().Name ?? string.Empty;
                if (IsSystemOrGameAssembly(asmName)) continue;

                string dotted = asmName.Replace('-', '.');
                foreach (string fullTypeName in new[]
                {
                    "BlueprintCore.Utils.EncyclopediaTool",
                    asmName + ".DescriptionTools",
                    asmName + ".Utilities.DescriptionTools",
                    dotted + ".Utilities.DescriptionTools",
                    asmName + ".EncyclopediaTool",
                    asmName + ".Utilities.EncyclopediaTool"
                })
                {
                    Type t;
                    try { t = asm.GetType(fullTypeName, throwOnError: false); }
                    catch { continue; }
                    if (t == null) continue;

                    MethodInfo method = AccessTools.DeclaredMethod(t, "TagEncyclopediaEntries", new[] { typeof(string) });
                    if (!IsEncyclopediaTagCandidate(t, method)) continue;

                    lock (TagLock)
                    {
                        if (!PatchedTagMethods.Add(method)) continue;
                    }

                    TagCaches.TryAdd(method, new ConcurrentDictionary<string, string>(StringComparer.Ordinal));
                    harmony.Patch(method, prefix: prefix, postfix: postfix);
                    patchedCount++;
                }
            }

            sw.Stop();
            if (patchedCount > 0)
            {
                entry?.Logger?.Log("FastBlueprintLoading: attached " + patchedCount +
                    " encyclopedia tag caches in " + sw.ElapsedMilliseconds + " ms.");
            }
        }

        private static bool IsSystemOrGameAssembly(string name)
        {
            if (string.IsNullOrEmpty(name)) return true;
            return name == "mscorlib" ||
                   name == "netstandard" ||
                   name.StartsWith("System", StringComparison.Ordinal) ||
                   name.StartsWith("Microsoft", StringComparison.Ordinal) ||
                   name.StartsWith("Unity", StringComparison.Ordinal) ||
                   name.StartsWith("Mono.", StringComparison.Ordinal) ||
                   name.StartsWith("Assembly-CSharp", StringComparison.Ordinal) ||
                   name.StartsWith("Owlcat", StringComparison.Ordinal) ||
                   name.StartsWith("Newtonsoft", StringComparison.Ordinal) ||
                   name == "0Harmony" ||
                   name == "dnlib" ||
                   name == "UniRx" ||
                   name == "PerformanceImprove";
        }

        private static bool TagEncyclopediaPrefix(MethodBase __originalMethod, string __0, ref string __result, out bool __state)
        {
            __state = false;
            if (!startupTagCacheActive || !Enabled || !RuntimeOn || string.IsNullOrEmpty(__0)) return true;
            if (!(__originalMethod is MethodInfo mi) || !TagCaches.TryGetValue(mi, out ConcurrentDictionary<string, string> cache))
                return true;

            try
            {
                Locale nowLocale = LocalizationManager.CurrentLocale;
                if (nowLocale != cachedTagLocale)
                {
                    cachedTagLocale = nowLocale;
                    foreach (ConcurrentDictionary<string, string> c in TagCaches.Values)
                        c.Clear();
                }
            }
            catch { }

            if (cache.TryGetValue(__0, out string cached))
            {
                __result = cached;
                Interlocked.Increment(ref TagCacheHits);
                return false;
            }

            __state = true;
            return true;
        }

        private static void TagEncyclopediaPostfix(MethodBase __originalMethod, string __0, string __result, bool __state)
        {
            if (!__state || !startupTagCacheActive || string.IsNullOrEmpty(__0) || __result == null) return;
            if (__originalMethod is MethodInfo mi && TagCaches.TryGetValue(mi, out ConcurrentDictionary<string, string> cache))
            {
                if (cache.Count < 8192)
                    cache.TryAdd(__0, __result);
            }
        }

        private static void RecordFault(string source, Exception ex)
        {
            Interlocked.Increment(ref Faults);
            LastError = ex;
            try { entry?.Logger?.Log("FastBlueprintLoading (" + source + "): " + ex); } catch { }
        }
    }
}
