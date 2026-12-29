using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Xml.Serialization;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Kingmaker.Blueprints;
using Kingmaker.Controllers.Units;
using Kingmaker.Designers.EventConditionActionSystem.Conditions;
using Kingmaker.Designers.EventConditionActionSystem.Events;
using Kingmaker.Designers.Mechanics.Buffs;
using Kingmaker.Designers.Mechanics.Facts;
using Kingmaker.EntitySystem;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.EntitySystem.Stats;
using Kingmaker.RuleSystem;
using Kingmaker.RuleSystem.Rules;
using Kingmaker.RuleSystem.Rules.Damage;
using Kingmaker.UnitLogic.Buffs.Blueprints;
using Kingmaker.UnitLogic.Buffs.Components;
using Kingmaker.UnitLogic.FactLogic;
using PerformanceImprove;
using PerformanceImprove.LoadCleanup;

internal static class Program
{
    private static int checks;
    private static void Check(bool value, string name)
    {
        if (!value) throw new Exception(name);
        checks++;
        Console.WriteLine("PASS " + name);
    }

    private sealed class CountingUnitEvaluator : Kingmaker.ElementsSystem.UnitEvaluator
    {
        internal int Reads;
        internal UnitEntityData Target;
        protected override UnitEntityData GetValueInternal() { Reads++; return Target; }
        public override string GetCaption() => "level query";
    }

    private static int levelMaterializations;
    private static void CountMaterialization() => levelMaterializations++;

    private static bool sawPartialLoad;
    private static void FailDuringLoad()
    {
        sawPartialLoad = TextureBurst.HasWindowPatch && SaveUpgrade.HasPatch;
        throw new InvalidOperationException("simulated load feature failure");
    }

    private static void VerifyLoadRollback()
    {
        var harness = new HarmonyLib.Harmony("checks.load.rollback");
        try
        {
            sawPartialLoad = false;
            harness.Patch(HarmonyLib.AccessTools.Method(typeof(LegacyEnchantmentTolerance), "Initialize"),
                prefix: new HarmonyLib.HarmonyMethod(typeof(Program), nameof(FailDuringLoad)));
            Check(!PerformanceImprove.LoadCleanup.Main.Initialize(null) && sawPartialLoad,
                "an exception after two load patches install reports initialization failure without a logger");
            Check(!TextureBurst.RuntimeOn && !SaveUpgrade.RuntimeOn && !FastBlueprintLoading.RuntimeOn && !SaveGcSkip.RuntimeOn,
                "failed initialization disables installed and pending load features");
            Check(!HarmonyLib.Harmony.HasAnyPatches("PerformanceImprove.LoadCleanup") &&
                !HarmonyLib.Harmony.HasAnyPatches(TextureBurst.Owner) && !HarmonyLib.Harmony.HasAnyPatches(SaveUpgrade.Owner),
                "failed initialization removes both parent and child load patches");
        }
        finally { harness.UnpatchAll(harness.Id); }
    }

    private static void VerifyLevelQueries(System.Reflection.MethodInfo condition, System.Reflection.MethodInfo evaluator)
    {
        var harness = new HarmonyLib.Harmony("checks.levelquery");
        var count = HarmonyLib.AccessTools.Field(typeof(LazyPlaceholderLevelUp), "activeDeferredCount");
        object saved = count.GetValue(null);
        try
        {
            harness.Patch(HarmonyLib.AccessTools.Method(typeof(LazyPlaceholderLevelUp), "Materialize"),
                prefix: new HarmonyLib.HarmonyMethod(typeof(Program), nameof(CountMaterialization)));
            count.SetValue(null, 1);
            levelMaterializations = 0;
            T Empty<T>() => (T)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(T));
            var unit = Empty<UnitEntityData>();
            unit.AllowEvaluatorsForSaveOptimization = true;
            unit.Descriptor = Empty<Kingmaker.UnitLogic.UnitDescriptor>();
            HarmonyLib.AccessTools.Field(unit.Descriptor.GetType(), "Progression").SetValue(unit.Descriptor,
                new Kingmaker.UnitLogic.UnitProgressionData());
            var query = new CountingUnitEvaluator { Target = unit };
            bool result = (bool)condition.Invoke(new IsUnitLevelLessThan { Unit = query, Level = 1 }, null);
            int conditionReads = query.Reads;
            query.Reads = 0;
            var level = new UnitCharacterLevel { Unit = query };
            int value = (int)evaluator.Invoke(level, null);
            Check(result && value == 0 && conditionReads == 1 && query.Reads == 2 && levelMaterializations == 2,
                $"level guards reuse the native target (condition reads {conditionReads}, level reads {query.Reads}, guards {levelMaterializations})");
            query.Target = null;
            query.Reads = 0;
            Check((int)evaluator.Invoke(level, null) == 0 && query.Reads == 1 && levelMaterializations == 2,
                "a missing level target retains the native short circuit");
        }
        finally
        {
            count.SetValue(null, saved);
            harness.UnpatchAll(harness.Id);
        }
    }

    private static Configuration CreateAllLoadFlagsOff() => new Configuration
    {
        SkipDuplicateLoadCleanup = false,
        SkipFirstCleanupOnSaveLoad = false,
        FastTextureWait = false,
        SkipNoOpSaveUpgrades = false,
        LegacySaveEnchantmentTolerance = false,
        FastReflectionProbeBake = false,
        LazyPlaceholderLevelUp = false,
        DeferCustomNpcPortraitsScan = false,
        FastCodexLibBpCache = false,
        SmoothSelectionAndOvertips = false,
        CleanDeadCorpsesOnWorldMap = false,
        DeferAreaAssetUnload = false,
        FastCharGenAndLevelUp = false,
        FastFontRendering = false,
        FastBlueprintLoading = false,
        SkipSaveGc = false,
        ResponsiveLoading = false,
        DeferDistantReflectionProbes = false
    };

    private static int Main()
    {
        try
        {
            // 1. Verify the exact retail layout the patch depends on.
            string managed = Environment.GetEnvironmentVariable("WRATH_MANAGED") ??
                @"D:\SteamLibrary\steamapps\common\Pathfinder Second Adventure\Wrath_Data\Managed";
            string gamePath = Path.Combine(managed, "Assembly-CSharp.dll");
            Check(File.Exists(gamePath), "Assembly-CSharp.dll is available for metadata checks");
            var pressure = new MemoryGrowth();
            Check(!pressure.Observe(1100, 650) && !pressure.Observe(1460, 722) && pressure.Observe(1700, 730),
                "sustained Unity growth retains a cleanup before absolute limits");
            Check(!pressure.Observe(1701, 750) && !pressure.Observe(1700, 820) && !pressure.Observe(1700, 0) &&
                !pressure.Observe(1700, 1200), "invalid and falling samples break a memory growth streak");
            Check(!pressure.Observe(1600, 1400) && pressure.Observe(1600, 1620),
                "managed heap pressure is independent of native memory");
            var atlasOnly = CreateAllLoadFlagsOff(); atlasOnly.ReuseCharacterAtlases = true;
            var portraitsOnly = CreateAllLoadFlagsOff(); portraitsOnly.FastCustomNpcPortraits = true;
            Check(PerformanceImprove.Main.AnyLoadFeatureEnabled(atlasOnly) && PerformanceImprove.Main.AnyLoadFeatureEnabled(portraitsOnly),
                "texture reuse and portrait streaming can each run alone");
            LoadGuardChecks.VerifyCleanup(Check);
            PrivateMemoryChecks.Run(Check);
            PackMemoryChecks.Run(Check);
            LoadGuardChecks.VerifySaveHook(Check);
            LoadWaitChecks.Run(Check);
            RankingChecks.Run(Check);
            PreviewChecks.Run(Check);
            SpellbookBufferChecks.Run(Check);
            ControllerChecks.Run(Check);
            SkeletonChecks.Run(Check);
            LightJobChecks.Run(Check);
            DxtChecks.Run(Check);
            DxtPatchChecks.Run(Check);
            ReadbackChecks.Run(Check);
            ProbeChecks.Run(Check);
            CacheChecks.Run(Check);
            PlaceholderChecks.Run(Check);

            using (var module = ModuleDefMD.Load(gamePath))
            {
                TypeDef game = module.Find("Kingmaker.Game", false);
                Check(game != null, "Kingmaker.Game type is present");

                MethodDef loadArea = game.Methods.SingleOrDefault(m => m.Name.String == "LoadArea" && m.ParamDefs.Count == 6);
                Check(loadArea != null && loadArea.IsPrivate, "six-parameter private Game.LoadArea is present");
                string[] names = loadArea.ParamDefs.Select(p => p.Name.String).ToArray();
                Check(names.SequenceEqual(new[] { "area", "enterPoint", "autoSaveMode", "forceUnload", "saveInfo", "callback" }),
                    "LoadArea parameter order is area, enterPoint, autoSaveMode, forceUnload, saveInfo, callback");
                Check(loadArea.MethodSig.Params[4].TypeName == "SaveInfo", "LoadArea parameter 4 is SaveInfo");
                Check(loadArea.MethodSig.Params[5].TypeName == "Action", "LoadArea parameter 5 is Action");

                MethodDef unload = game.Methods.SingleOrDefault(m => m.Name.String == "UnloadUnusedAssetsCoroutine" && m.ParamDefs.Count == 0);
                Check(unload != null && unload.IsPublic, "Game.UnloadUnusedAssetsCoroutine is public and parameterless");
                Check(unload.ReturnType.TypeName == "IEnumerator`1", "UnloadUnusedAssetsCoroutine returns IEnumerator<T>");

                int unloadCalls = loadArea.Body.Instructions.Count(i => i.OpCode.Code == Code.Call &&
                    i.Operand is MethodDef target && target.Name.String == "UnloadUnusedAssetsCoroutine");
                Check(unloadCalls >= 2, "LoadArea still registers at least two UnloadUnusedAssets passes (observed " + unloadCalls + ")");
                Console.WriteLine("INFO LoadArea UnloadUnusedAssets call sites: " + unloadCalls);
            }

            // 2. State machine: only the second call of a normal (non-save) LoadArea is skipped.
            State.End();
            Check(!State.ShouldSkip(), "state outside LoadArea never skips");
            State.Begin(true);
            Check(!State.ShouldSkip(), "normal transition: first cleanup is kept");
            Check(State.ShouldSkip(), "normal transition: second cleanup is skipped");
            Check(!State.ShouldSkip(), "normal transition: a third cleanup (UnloadAllOnEnter) is kept");
            State.End();
            Check(!State.ShouldSkip(), "state reset does not leak a skip");

            State.Begin(false);
            Check(!State.ShouldSkip() && !State.ShouldSkip() && !State.ShouldSkip(), "save transition keeps every cleanup");
            State.End();

            State.Begin(true);
            State.End();
            State.Begin(false);
            Check(!State.ShouldSkip(), "a new save transition clears the previous normal counter");
            State.End();

            // 2b. Save-load first pass: skipped only when configured and the machine has enough memory.
            State.Begin(false, true);
            Check(State.ShouldSkip(), "save transition with save skip: first cleanup is skipped");
            Check(!State.ShouldSkip() && !State.ShouldSkip(), "save transition with save skip: later cleanups are kept");
            Check(State.SkippedIndex == 0 || State.SkippedIndex == 1, "save transition records which pass was skipped");
            State.End();

            State.Begin(false, false);
            Check(!State.ShouldSkip() && !State.ShouldSkip(), "save transition without save skip keeps every cleanup");
            State.End();

            State.Begin(true, true);
            Check(!State.ShouldSkip() && State.ShouldSkip(), "normal transition ignores the save-load switch and still skips the second pass");
            State.End();

            Check(PerformanceImprove.LoadCleanup.Main.ShouldSkipSaveLoadCleanup(true, 32000), "32 GB machine skips the save-load first pass");
            Check(PerformanceImprove.LoadCleanup.Main.ShouldSkipSaveLoadCleanup(true, 12000), "12 GB threshold is inclusive");
            Check(!PerformanceImprove.LoadCleanup.Main.ShouldSkipSaveLoadCleanup(true, 11999), "below 12 GB the save-load first pass is kept");
            Check(!PerformanceImprove.LoadCleanup.Main.ShouldSkipSaveLoadCleanup(false, 32000), "the switch alone controls the save-load skip");
            Check(PerformanceImprove.LoadCleanup.Main.SaveLoadSkipMinimumMemoryMb == 12000, "memory threshold is a named constant");

            // 3. Configuration round-trips the new independent switch.
            var configuration = new Configuration { SkipDuplicateLoadCleanup = false, LifecycleCleanup = false };
            var serializer = new XmlSerializer(typeof(Configuration));
            string xml;
            using (var writer = new StringWriter()) { serializer.Serialize(writer, configuration); xml = writer.ToString(); }
            Configuration restored;
            using (var reader = new StringReader(xml)) restored = (Configuration)serializer.Deserialize(reader);
            Check(!restored.SkipDuplicateLoadCleanup && !restored.LifecycleCleanup, "load-cleanup switch round-trips independently");
            Check(new Configuration().SkipDuplicateLoadCleanup, "load-cleanup switch defaults to true");
            Check(new Configuration().SkipFirstCleanupOnSaveLoad, "save-load first cleanup skip defaults to true");
            Check(new Configuration().SkipNoOpSaveUpgrades, "save-upgrade fast path defaults to on");
            var upgradeConfig = new Configuration { SkipNoOpSaveUpgrades = false };
            using (var writer = new StringWriter()) { serializer.Serialize(writer, upgradeConfig); xml = writer.ToString(); }
            Configuration upgradeRestored;
            using (var reader = new StringReader(xml)) upgradeRestored = (Configuration)serializer.Deserialize(reader);
            Check(!upgradeRestored.SkipNoOpSaveUpgrades, "save-upgrade switch round-trips independently");
            var saveConfig = new Configuration { SkipFirstCleanupOnSaveLoad = false };
            using (var writer = new StringWriter()) { serializer.Serialize(writer, saveConfig); xml = writer.ToString(); }
            Configuration saveRestored;
            using (var reader = new StringReader(xml)) saveRestored = (Configuration)serializer.Deserialize(reader);
            Check(!saveRestored.SkipFirstCleanupOnSaveLoad && saveRestored.SkipDuplicateLoadCleanup, "save-load switch round-trips independently");

            // 4. FeatureGroup owns and tears down the fifth slot without disturbing the existing sequence.
            var sequence = new List<string>();
            FeatureSlot Slot(string name) => new FeatureSlot(
                () => { sequence.Add(name + ":init"); return true; },
                value => { sequence.Add(name + ":" + value); return true; },
                () => { sequence.Add(name + ":unload"); return true; },
                _ => { });
            var group = new FeatureGroup(Slot("life"), Slot("npc"), null, null, Slot("load"));
            Check(group.Enable(true, true, false, false, true) && group.LoadCleanup.Active, "fifth feature initializes under the existing host");
            Check(sequence.Contains("load:init"), "load-cleanup slot initialization runs once");
            Check(group.Disable() && !group.LoadCleanup.Active, "master disable turns the load-cleanup slot off");
            Check(sequence.Contains("load:False"), "master disable calls the load-cleanup toggle");
            Check(group.Enable(true, true, false, false, true) && group.LoadCleanup.Active, "load-cleanup slot re-enables with the master switch");
            Check(group.Unload() && sequence.Contains("load:unload"), "unload releases the load-cleanup slot");

            var onlyLoad = new FeatureGroup(Slot("life2"), Slot("npc2"), null, null, Slot("load2"));
            Check(onlyLoad.Enable(false, false, false, false, true) && onlyLoad.Enabled && onlyLoad.LoadCleanup.Active && !onlyLoad.Lifecycle.Active,
                "load-cleanup can be the only enabled performance feature");
            var failedLoad = new FeatureSlot(() => false, _ => true, () => true, _ => { });
            var tolerant = new FeatureGroup(Slot("life3"), Slot("npc3"), null, null, failedLoad);
            Check(tolerant.Enable(true, true, false, false, true) && tolerant.Lifecycle.Active && !tolerant.LoadCleanup.Active && tolerant.LoadCleanup.Error != null,
                "a rejected load-cleanup patch leaves the other features usable");
            tolerant.Unload();

            // 5. The feature lives in the single merged assembly and uses its own Harmony owner.
            var assembly = typeof(PerformanceImprove.Main).Assembly;
            Check(typeof(State).Assembly == assembly && typeof(PerformanceImprove.LoadCleanup.Main).Assembly == assembly,
                "load-cleanup implementation is compiled into PerformanceImprove.dll");
            Check(!assembly.GetReferencedAssemblies().Any(a => a.Name == "WrathLifecycleFix" || a.Name == "WrathDeferredNpcViews"),
                "load-cleanup does not add a standalone feature dependency");

            // 6. Harmony injection depends on the exact synthetic parameter names.
            var patchType = typeof(PerformanceImprove.LoadCleanup.Main);
            var loadPrefix = patchType.GetMethod("LoadAreaPrefix", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            Check(loadPrefix != null && loadPrefix.GetParameters().Length == 1 &&
                loadPrefix.GetParameters()[0].Name == "__args" && loadPrefix.GetParameters()[0].ParameterType == typeof(object[]),
                "LoadArea prefix exposes Harmony object[] __args");
            var loadFinalizer = patchType.GetMethod("LoadAreaFinalizer", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            Check(loadFinalizer != null && loadFinalizer.ReturnType == typeof(void) && loadFinalizer.GetParameters().Length == 0,
                "LoadArea finalizer is a void parameterless reset hook");
            Check(patchType.GetMethod("UnloadPrefix", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic) == null,
                "legacy inlined factory prefix UnloadPrefix removed");

            // 7. Texture-wait burst: exact coroutine layout, pure gating, and configuration.
            using (var module = ModuleDefMD.Load(gamePath))
            {
                TypeDef game = module.Find("Kingmaker.Game", false);
                MethodDef await = game.Methods.SingleOrDefault(m => m.Name.String == "AwaitTextureCompression" && m.ParamDefs.Count == 0);
                Check(await != null && await.IsPrivate, "Game.AwaitTextureCompression is a private parameterless method");
                Check(await.ReturnType.TypeName == "IEnumerator", "AwaitTextureCompression returns the non-generic IEnumerator");
                TypeDef iterator = game.NestedTypes.FirstOrDefault(t => t.Name.String.StartsWith("<AwaitTextureCompression>"));
                Check(iterator != null, "Game has the AwaitTextureCompression iterator state machine");
                Check(iterator != null && iterator.Interfaces.Any(i => i.Interface.TypeName == "IEnumerator"), "the iterator implements IEnumerator");
                TypeDef loading = module.Find("Kingmaker.EntitySystem.Persistence.LoadingProcess", false);
                Check(loading != null && loading.Fields.Any(f => f.Name.String == "m_CurrentLoadingProcess"),
                    "LoadingProcess exposes m_CurrentLoadingProcess");
                Check(loading != null && loading.Methods.Any(m => m.Name.String == "TickLoading" && m.ParamDefs.Count == 0),
                    "LoadingProcess.TickLoading is parameterless");
                TypeDef upgradeSystem = module.Find("Kingmaker.EntitySystem.Persistence.Versioning.JsonUpgradeSystem", false);
                Check(upgradeSystem != null, "JsonUpgradeSystem type is present");
                MethodDef upgrade = upgradeSystem?.Methods.FirstOrDefault(m => m.Name.String == "Upgrade" && m.ParamDefs.Count == 3);
                Check(upgrade != null && upgrade.IsStatic && upgrade.ReturnType.TypeName == "String",
                    "JsonUpgradeSystem.Upgrade(SaveInfo,string,string) is a static string method");
                Check(upgrade != null && upgrade.MethodSig.Params[0].TypeName == "SaveInfo", "Upgrade takes SaveInfo first");
                MethodDef getUpgraders = upgradeSystem?.Methods.FirstOrDefault(m => m.Name.String == "GetUpgraders" && m.ParamDefs.Count == 2);
                Check(getUpgraders != null && getUpgraders.IsPrivate && getUpgraders.IsStatic,
                    "JsonUpgradeSystem.GetUpgraders(SaveInfo,string) is private static");
                TypeDef atlas = module.Find("Kingmaker.Visual.CharacterSystem.CharacterAtlasService", false);
                Check(atlas != null, "CharacterAtlasService type is present");
                MethodDef update = atlas.Methods.SingleOrDefault(m => m.Name.String == "Update" && m.ParamDefs.Count == 0);
                Check(update != null && update.IsPublic, "CharacterAtlasService.Update is public and parameterless");
                TypeDef cleanupIterator = game.NestedTypes.FirstOrDefault(t => t.Name.String.StartsWith("<UnloadUnusedAssetsCoroutine>"));
                Check(cleanupIterator != null, "Game has the UnloadUnusedAssetsCoroutine iterator state machine");
                Check(cleanupIterator != null && cleanupIterator.Interfaces.Any(i => i.Interface.TypeName == "IEnumerator"),
                    "the cleanup iterator implements IEnumerator");
                MethodDef startLoading = loading.Methods.FirstOrDefault(m => m.Name.String == "StartLoadingProcess" && m.ParamDefs.Count == 4);
                Check(startLoading != null && startLoading.IsPublic, "LoadingProcess.StartLoadingProcess has the 4-parameter overload");
            }
            Check(BurstPolicy.ClampBurst(0) == 1 && BurstPolicy.ClampBurst(1) == 1, "burst lower bound is one update per frame");
            Check(BurstPolicy.ClampBurst(9) == 8 && BurstPolicy.ClampBurst(4) == 4, "burst upper bound is eight updates per frame");
            Check(BurstPolicy.ShouldPump(true, true, true, false), "pump runs only inside the wait window");
            Check(!BurstPolicy.ShouldPump(false, true, true, false), "disabled burst never pumps");
            Check(!BurstPolicy.ShouldPump(true, false, true, false), "feature toggle off stops pumping");
            Check(!BurstPolicy.ShouldPump(true, true, false, false), "pump does not run outside AwaitTextureCompression");
            Check(!BurstPolicy.ShouldPump(true, true, true, true), "re-entrant Update is not pumped again");
            Check(new Configuration().FastTextureWait, "texture burst defaults to enabled");
            Check(new Configuration().TextureWaitBurst == 4, "texture burst defaults to four updates per frame");
            var burstConfig = new Configuration { FastTextureWait = false, TextureWaitBurst = 6 };
            using (var writer = new StringWriter()) { serializer.Serialize(writer, burstConfig); xml = writer.ToString(); }
            Configuration burstRestored;
            using (var reader = new StringReader(xml)) burstRestored = (Configuration)serializer.Deserialize(reader);
            Check(!burstRestored.FastTextureWait && burstRestored.TextureWaitBurst == 6, "texture burst settings round-trip independently");

            // Decoupled load-slot activation and LegacySaveEnchantmentTolerance defaults.
            var emptyLoadConfig = CreateAllLoadFlagsOff();
            Check(!PerformanceImprove.Main.AnyLoadFeatureEnabled(null) && !PerformanceImprove.Main.AnyLoadFeatureEnabled(emptyLoadConfig),
                "AnyLoadFeatureEnabled is false when all load sub-features are off");
            var cfgUpgrade = CreateAllLoadFlagsOff(); cfgUpgrade.SkipNoOpSaveUpgrades = true;
            Check(PerformanceImprove.Main.AnyLoadFeatureEnabled(cfgUpgrade),
                "SkipNoOpSaveUpgrades keeps LoadCleanup active even when other flags are off");
            var cfgSaveFirst = CreateAllLoadFlagsOff(); cfgSaveFirst.SkipFirstCleanupOnSaveLoad = true;
            Check(PerformanceImprove.Main.AnyLoadFeatureEnabled(cfgSaveFirst),
                "SkipFirstCleanupOnSaveLoad keeps LoadCleanup active independently");
            var cfgTex = CreateAllLoadFlagsOff(); cfgTex.FastTextureWait = true;
            Check(PerformanceImprove.Main.AnyLoadFeatureEnabled(cfgTex),
                "FastTextureWait keeps LoadCleanup active independently");
            var cfgLegacy = CreateAllLoadFlagsOff(); cfgLegacy.LegacySaveEnchantmentTolerance = true;
            Check(PerformanceImprove.Main.AnyLoadFeatureEnabled(cfgLegacy),
                "LegacySaveEnchantmentTolerance keeps LoadCleanup active independently");

            Check(!new Configuration().LegacySaveEnchantmentTolerance && !new Configuration().DebugReloadAreaKey,
                "legacy enchantment tolerance and debug F11 reload key default to disabled");
            var legacyConfig = new Configuration { LegacySaveEnchantmentTolerance = true };
            using (var writer = new StringWriter()) { serializer.Serialize(writer, legacyConfig); xml = writer.ToString(); }
            Configuration legacyRestored;
            using (var reader = new StringReader(xml)) legacyRestored = (Configuration)serializer.Deserialize(reader);
            Check(legacyRestored.LegacySaveEnchantmentTolerance, "legacy enchantment tolerance switch round-trips independently");

            // 2026-10-30 in-game run: a postfix on the factory never changed the returned enumerator
            // (the stage stayed <AwaitTextureCompression>d__267 and the pumped counter stayed 0), and the
            // iterator's MoveNext cannot be patched (Harmony alone reproduces InvalidProgramException).
            // The window therefore follows the loading manager: TickLoading + m_CurrentLoadingProcess.
            // No wrapper is inserted, so the stage type in the game log and diagnostics stays unchanged.
            bool textureInstalled = TextureBurst.Initialize(null, true, 4);
            if (!textureInstalled) Console.Error.WriteLine("TextureBurst.Initialize failed: " + TextureBurst.LastError);
            Check(textureInstalled, "texture patches install against the loading manager");
            try
            {
                Check(TextureBurst.HasWindowPatch, "burst window is attached to LoadingProcess.TickLoading");
                Check(TextureBurst.IteratorType != null && TextureBurst.IteratorType.Name.StartsWith("<AwaitTextureCompression>"),
                    "window recognizes the game's texture iterator type");
                Check(TextureBurst.IsWindowProcess(TextureBurst.IteratorType), "the texture iterator opens the wait window");
                Check(!TextureBurst.IsWindowProcess(typeof(string)), "other loading stages never open the wait window");
                Check(!TextureBurst.IsWindowProcess(null), "no current stage means no window");
                var factory = HarmonyLib.AccessTools.Method(typeof(Kingmaker.Game), "AwaitTextureCompression", Type.EmptyTypes);
                var factoryInfo = HarmonyLib.Harmony.GetPatchInfo(factory);
                bool factoryPatched = factoryInfo != null &&
                    (factoryInfo.Prefixes.Any(p => p.owner == TextureBurst.Owner) || factoryInfo.Postfixes.Any(p => p.owner == TextureBurst.Owner));
                Check(!factoryPatched, "the factory return value is no longer wrapped");
                var atlasUpdate = HarmonyLib.AccessTools.Method(typeof(Kingmaker.Visual.CharacterSystem.CharacterAtlasService), "Update", Type.EmptyTypes);
                var atlasInfo = HarmonyLib.Harmony.GetPatchInfo(atlasUpdate);
                Check(atlasInfo != null && atlasInfo.Postfixes.Any(p => p.owner == TextureBurst.Owner), "CharacterAtlasService.Update is patched");
                LoadGuardChecks.VerifyAtlas(Check);
            }
            finally { TextureBurst.Unload(); }
            Check(!TextureBurst.HasWindowPatch, "unload releases the loading-manager patch");

            // 8. Save-upgrade fast path: attach to JsonUpgradeSystem.Upgrade and skip only provable no-ops.
            bool saveUpgradeInstalled = SaveUpgrade.Initialize(null, true);
            if (!saveUpgradeInstalled) Console.Error.WriteLine("SaveUpgrade.Initialize failed: " + SaveUpgrade.LastError);
            Check(saveUpgradeInstalled, "save-upgrade fast path installs against JsonUpgradeSystem.Upgrade");
            try
            {
                Check(SaveUpgrade.HasPatch, "fast path is attached to the upgrade method");
                Check(SaveUpgrade.ShouldSkip("{\"a\":1}", true), "a file without TabletopTweaks names is skipped");
                Check(!SaveUpgrade.ShouldSkip("{\"$type\":\"TabletopTweaks.X\"}", true), "a file that mentions TabletopTweaks is never skipped");
                Check(!SaveUpgrade.ShouldSkip("{\"a\":1}", false), "a mixed upgrader chain is never skipped");
                Check(!SaveUpgrade.ShouldSkip(null, true), "null JSON is never skipped");
                Check(SaveUpgrade.IsTabletopUpgraderName("TabletopTweaks.Core.SaveUpgrades.TabletopTweaksMigration"),
                    "the migration type is recognized by full name");
                Check(!SaveUpgrade.IsTabletopUpgraderName("Kingmaker.EntitySystem.Persistence.Versioning.EmptyUpgrader"),
                    "other upgraders are not the migration");
                SaveUpgrade.Configure(false);
                Check(!SaveUpgrade.Enabled, "the configuration switch turns the fast path off");
                SaveUpgrade.Configure(true);
                Check(SaveUpgrade.Enabled, "the configuration switch turns the fast path back on");
                PerformanceImprove.LoadCleanup.Main.Toggle(false);
                Check(!SaveUpgrade.RuntimeOn, "the master switch disables the fast path at runtime");
                PerformanceImprove.LoadCleanup.Main.Toggle(true);
                Check(SaveUpgrade.RuntimeOn, "the master switch re-enables the fast path at runtime");
            }
            finally { SaveUpgrade.Unload(); }
            Check(!SaveUpgrade.HasPatch, "unload releases the upgrade patch");

            // 9. Cleanup skip is attached where the loading manager receives each process: the
            // coroutine factory is inlined into LoadArea in the shipping build (2026-10-31: the
            // prefix on UnloadUnusedAssetsCoroutine never fired and both cleanups always ran).
            VerifyLoadRollback();
            bool cleanupInstalled = PerformanceImprove.LoadCleanup.Main.Initialize(null);
            if (!cleanupInstalled) Console.Error.WriteLine("LoadCleanup.Main.Initialize failed offline");
            Check(cleanupInstalled, "load-cleanup patches install offline");
            try
            {
                Check(TextureBurst.RuntimeOn && TextureBurst.HasWindowPatch && SaveUpgrade.RuntimeOn && SaveUpgrade.HasPatch,
                    "retry after failed load initialization reinstalls child patches");
                LoadGuardChecks.VerifyLoadPrefix(Check);
                var cleanupType = typeof(Kingmaker.Game)
                    .GetNestedTypes(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)
                    .FirstOrDefault(t => t.Name.StartsWith("<UnloadUnusedAssetsCoroutine>") && typeof(System.Collections.IEnumerator).IsAssignableFrom(t));
                Check(cleanupType != null, "the cleanup iterator type is discoverable");
                Check(PerformanceImprove.LoadCleanup.Main.IsCleanupProcess(cleanupType),
                    "the cleanup iterator is recognized as the skip target");
                Check(!PerformanceImprove.LoadCleanup.Main.IsCleanupProcess(typeof(string)),
                    "other loading processes are not skipped");
                var loadingProcessType = HarmonyLib.AccessTools.TypeByName("Kingmaker.EntitySystem.Persistence.LoadingProcess");
                var start = loadingProcessType
                    .GetMethods(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)
                    .FirstOrDefault(m => m.Name == "StartLoadingProcess" && m.GetParameters().Length == 4);
                var startInfo = HarmonyLib.Harmony.GetPatchInfo(start);
                Check(startInfo != null && startInfo.Prefixes.Any(p => p.owner == "PerformanceImprove.LoadCleanup"),
                    "the skip prefix is attached to StartLoadingProcess");
                var unloadMethod = HarmonyLib.AccessTools.Method(typeof(Kingmaker.Game), "UnloadUnusedAssetsCoroutine", Type.EmptyTypes);
                var unloadInfo = HarmonyLib.Harmony.GetPatchInfo(unloadMethod);
                Check(unloadInfo == null || !unloadInfo.Prefixes.Any(p => p.owner == "PerformanceImprove.LoadCleanup"),
                    "UnloadUnusedAssetsCoroutine factory is no longer double-patched");
                var loadAreaMethod = HarmonyLib.AccessTools.Method(typeof(Kingmaker.Game), "LoadArea",
                    new[] { typeof(Kingmaker.Blueprints.Area.BlueprintArea), typeof(Kingmaker.Blueprints.Area.BlueprintAreaEnterPoint),
                        typeof(Kingmaker.EntitySystem.Persistence.AutoSaveMode), typeof(bool), typeof(Kingmaker.EntitySystem.Persistence.SaveInfo), typeof(Action) });
                var loadAreaInfo = HarmonyLib.Harmony.GetPatchInfo(loadAreaMethod);
                Check(loadAreaInfo != null && loadAreaInfo.Finalizers.Any(p => p.owner == "PerformanceImprove.LoadCleanup"),
                    "Game.LoadArea uses a finalizer to always reset tracking state");
                var prefix = typeof(PerformanceImprove.LoadCleanup.Main)
                    .GetMethod("StartProcessPrefix", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
                Check(prefix != null && prefix.GetParameters().Length == 1 && prefix.GetParameters()[0].ParameterType.IsByRef,
                    "StartProcessPrefix replaces the process enum by reference");
                PerformanceImprove.LoadCleanup.Main.ConfigureNormalSkip(false);
                try
                {
                    loadPrefix.Invoke(null, new object[] { new object[] { null, null, Kingmaker.EntitySystem.Persistence.AutoSaveMode.None, false, null, null } });
                    Check(!State.ShouldSkip() && !State.ShouldSkip(), "ConfigureNormalSkip(false) prevents skipping normal transitions");
                }
                finally
                {
                    State.End();
                    PerformanceImprove.LoadCleanup.Main.ConfigureNormalSkip(true);
                }
            }
            finally { PerformanceImprove.LoadCleanup.Main.Unload(); }

            // 10. Legacy enchantment tolerance: dnlib layout, gating, and Harmony attach/unload.
            using (var module = ModuleDefMD.Load(gamePath))
            {
                TypeDef ench = module.Find("Kingmaker.Blueprints.Items.Ecnchantments.ItemEnchantment", false);
                Check(ench != null, "ItemEnchantment type is present");
                Check(ench != null && ench.Fields.Any(f => f.Name.String == "m_CurrentContext"), "ItemEnchantment exposes m_CurrentContext");
                MethodDef runCtx = ench?.Methods.FirstOrDefault(m => m.Name.String.EndsWith(".RunActionInContext", StringComparison.Ordinal));
                Check(runCtx != null && runCtx.ReturnType.TypeName == "Void", "ItemEnchantment explicit IFactContextOwner.RunActionInContext exists");

                // 11. ProbeHost.StandardProbes metadata validation against Assembly-CSharp.dll.
                bool hasTryUnload = false;
                foreach (var spec in PerformanceImprove.Diagnostics.ProbeHost.StandardProbes)
                {
                    if (spec.Methods.Contains("TryToUnloadBanks")) hasTryUnload = true;
                    TypeDef probed = module.Find(spec.TypeName, false);
                    Check(probed != null, "Probe target type exists: " + spec.TypeName);
                    foreach (string methodName in spec.Methods)
                    {
                        bool found = methodName == ".ctor"
                            ? probed.Methods.Any(m => m.IsInstanceConstructor)
                            : probed.Methods.Any(m => m.Name.String == methodName && !m.HasGenericParameters && m.HasBody);
                        Check(found, "Probe target method exists: " + spec.TypeName + "." + methodName);
                    }
                }
                foreach (var spec in PerformanceImprove.Diagnostics.ProbeHost.ExtraUiProbes)
                {
                    TypeDef probed = null;
                    if (spec.TypeName.StartsWith("TMPro.", StringComparison.Ordinal))
                    {
                        using (var tmpMod = ModuleDefMD.Load(Path.Combine(managed, "Unity.TextMeshPro.dll")))
                        {
                            probed = tmpMod.Find(spec.TypeName, false);
                            Check(probed != null, "Extra UI probe type exists: " + spec.TypeName);
                            foreach (string methodName in spec.Methods)
                            {
                                bool found = methodName == ".ctor"
                                    ? probed.Methods.Any(m => m.IsInstanceConstructor)
                                    : probed.Methods.Any(m => m.Name.String == methodName && !m.HasGenericParameters && m.HasBody);
                                Check(found, "Extra UI probe method exists: " + spec.TypeName + "." + methodName);
                            }
                        }
                        continue;
                    }
                    if (spec.TypeName.StartsWith("Owlcat.Runtime.UI.", StringComparison.Ordinal))
                    {
                        using (var uiMod = ModuleDefMD.Load(Path.Combine(managed, "Owlcat.Runtime.UI.dll")))
                        {
                            probed = uiMod.Find(spec.TypeName, false);
                            Check(probed != null, "Extra UI probe type exists: " + spec.TypeName);
                            foreach (string methodName in spec.Methods)
                            {
                                bool found = methodName == ".ctor"
                                    ? probed.Methods.Any(m => m.IsInstanceConstructor)
                                    : probed.Methods.Any(m => m.Name.String == methodName && !m.HasGenericParameters && m.HasBody);
                                Check(found, "Extra UI probe method exists: " + spec.TypeName + "." + methodName);
                            }
                        }
                        continue;
                    }
                    probed = module.Find(spec.TypeName, false);
                    Check(probed != null, "Extra UI probe type exists: " + spec.TypeName);
                    foreach (string methodName in spec.Methods)
                    {
                        bool found = methodName == ".ctor"
                            ? probed.Methods.Any(m => m.IsInstanceConstructor)
                            : probed.Methods.Any(m => m.Name.String == methodName && !m.HasGenericParameters && m.HasBody);
                        Check(found, "Extra UI probe method exists: " + spec.TypeName + "." + methodName);
                    }
                }
                Check(!hasTryUnload, "per-frame SoundBanksManager.TryToUnloadBanks probe is excluded");
            }

            Check(LegacyEnchantmentTolerance.ShouldSuppress(true, true, null), "null enchantment context is suppressed when active");
            Check(!LegacyEnchantmentTolerance.ShouldSuppress(true, true, new object()), "active enchantment context runs normally");
            Check(!LegacyEnchantmentTolerance.ShouldSuppress(false, true, null), "disabled legacy tolerance never suppresses");
            Check(!LegacyEnchantmentTolerance.ShouldSuppress(true, false, null), "master toggle off never suppresses");
            bool legacyInstalled = LegacyEnchantmentTolerance.Initialize(null, true);
            Check(legacyInstalled, "legacy enchantment tolerance installs offline");
            try
            {
                Check(LegacyEnchantmentTolerance.HasPatch && LegacyEnchantmentTolerance.TargetMethod != null,
                    "legacy enchantment patch attaches to RunActionInContext");
                LegacyEnchantmentTolerance.Configure(false);
                Check(!LegacyEnchantmentTolerance.Enabled, "legacy tolerance switch turns off");
                LegacyEnchantmentTolerance.Configure(true);
                Check(LegacyEnchantmentTolerance.Enabled, "legacy tolerance switch turns back on");
                PerformanceImprove.LoadCleanup.Main.Toggle(false);
                Check(!LegacyEnchantmentTolerance.RuntimeOn, "master switch pauses legacy tolerance at runtime");
                PerformanceImprove.LoadCleanup.Main.Toggle(true);
                Check(LegacyEnchantmentTolerance.RuntimeOn, "master switch resumes legacy tolerance at runtime");
            }
            finally { LegacyEnchantmentTolerance.Unload(); }
            Check(!LegacyEnchantmentTolerance.HasPatch, "unload removes legacy enchantment patch");
            LegacyEnchantmentTolerance.Configure(false);

            // 12. LazyPlaceholderLevelUp (Component B): classification, unsafe blueprint screening,
            // temp HP modifier guard, life-check hard-guard, configuration, dnlib target verification
            // across Assembly-CSharp.dll, and offline Harmony attach/unload.
            Check(LazyPlaceholderLevelUp.ClassifyPlaceholderDefer(
                false, true, false, true, false, false, false, false, false, false, false, false, false, false, false, true, true, false, false) == LazyPlaceholderLevelUp.DeferReason.None,
                "lazy level-up stays inactive when disabled");
            Check(LazyPlaceholderLevelUp.ClassifyPlaceholderDefer(
                true, false, false, true, false, false, false, false, false, false, false, false, false, false, false, true, true, false, false) == LazyPlaceholderLevelUp.DeferReason.None,
                "lazy level-up stays inactive when master toggle is off");
            Check(LazyPlaceholderLevelUp.ClassifyPlaceholderDefer(
                true, true, true, true, false, false, false, false, false, false, false, false, false, false, false, true, true, false, false) == LazyPlaceholderLevelUp.DeferReason.None,
                "lazy level-up never defers reentrantly while materializing");
            Check(LazyPlaceholderLevelUp.ClassifyPlaceholderDefer(
                true, true, false, false, false, false, false, false, false, false, false, false, false, false, false, true, true, false, false) == LazyPlaceholderLevelUp.DeferReason.None,
                "lazy level-up only intercepts within BecomeUnit scope");
            Check(LazyPlaceholderLevelUp.ClassifyPlaceholderDefer(
                true, true, false, true, true, false, false, false, false, false, false, false, false, false, false, true, true, false, false) == LazyPlaceholderLevelUp.DeferReason.None,
                "DoNotApplyAutomatically components are never deferred");
            Check(LazyPlaceholderLevelUp.ClassifyPlaceholderDefer(
                true, true, false, true, false, true, false, false, false, false, false, false, false, false, false, true, true, false, false) == LazyPlaceholderLevelUp.DeferReason.None,
                "player faction units never deferred");
            Check(LazyPlaceholderLevelUp.ClassifyPlaceholderDefer(
                true, true, false, true, false, false, true, false, false, false, false, false, false, false, false, true, true, false, false) == LazyPlaceholderLevelUp.DeferReason.None,
                "directly controllable units never deferred");
            Check(LazyPlaceholderLevelUp.ClassifyPlaceholderDefer(
                true, true, false, true, false, false, false, true, false, false, false, false, false, false, false, true, true, false, false) == LazyPlaceholderLevelUp.DeferReason.None,
                "main character never deferred");
            Check(LazyPlaceholderLevelUp.ClassifyPlaceholderDefer(
                true, true, false, true, false, false, false, false, true, false, false, false, false, false, false, true, true, false, false) == LazyPlaceholderLevelUp.DeferReason.None,
                "companion blueprint never deferred");
            Check(LazyPlaceholderLevelUp.ClassifyPlaceholderDefer(
                true, true, false, true, false, false, false, false, false, true, false, false, false, false, false, true, true, false, false) == LazyPlaceholderLevelUp.DeferReason.None,
                "essential unit never deferred");
            Check(LazyPlaceholderLevelUp.ClassifyPlaceholderDefer(
                true, true, false, true, false, false, false, false, false, false, true, false, false, false, false, true, true, false, false) == LazyPlaceholderLevelUp.DeferReason.None,
                "UseClassEquipment unit never deferred");
            Check(LazyPlaceholderLevelUp.ClassifyPlaceholderDefer(
                true, true, false, true, false, false, false, false, false, false, false, true, false, false, false, true, true, false, false) == LazyPlaceholderLevelUp.DeferReason.None,
                "doll unit never deferred");
            Check(LazyPlaceholderLevelUp.ClassifyPlaceholderDefer(
                true, true, false, true, false, false, false, false, false, false, false, false, true, false, false, true, true, false, false) == LazyPlaceholderLevelUp.DeferReason.None,
                "vendor unit never deferred");
            Check(LazyPlaceholderLevelUp.ClassifyPlaceholderDefer(
                true, true, false, true, false, false, false, false, false, false, false, false, false, false, false, false, true, false, false) == LazyPlaceholderLevelUp.DeferReason.Hidden,
                "hidden non-hostile placeholder defers outside combat across all areas");
            Check(LazyPlaceholderLevelUp.ClassifyPlaceholderDefer(
                true, true, false, true, false, false, false, false, false, false, false, false, false, false, false, false, true, true, false) == LazyPlaceholderLevelUp.DeferReason.None,
                "hidden living spawns during an existing fight receive their levels immediately");
            Check(LazyPlaceholderLevelUp.ClassifyPlaceholderDefer(
                true, true, false, true, false, false, false, false, false, false, false, false, false, false, false, false, false, false, false) == LazyPlaceholderLevelUp.DeferReason.None,
                "hidden hostiles never inherit the peaceful civilian behavior");
            Check(LazyPlaceholderLevelUp.ClassifyPlaceholderDefer(
                true, true, false, true, false, false, false, false, false, false, false, false, false, true, true, false, false, true, false) == LazyPlaceholderLevelUp.DeferReason.FinallyDead,
                "dead placeholder (isFinallyDead) defers across all areas");
            Check(LazyPlaceholderLevelUp.ClassifyPlaceholderDefer(
                true, true, false, true, false, false, false, false, false, false, false, false, false, true, false, true, true, false, false) == LazyPlaceholderLevelUp.DeferReason.HubCrowd,
                "non-hostile optHide hub crowd defers out of combat");
            Check(LazyPlaceholderLevelUp.ClassifyPlaceholderDefer(
                true, true, false, true, false, false, false, false, false, false, false, false, false, true, false, true, false, false, false) == LazyPlaceholderLevelUp.DeferReason.None,
                "visible hostile optHide unit never deferred");
            Check(LazyPlaceholderLevelUp.ClassifyPlaceholderDefer(
                true, true, false, true, false, false, false, false, false, false, false, false, false, true, false, false, true, false, false) == LazyPlaceholderLevelUp.DeferReason.None,
                "visible non-optHide NPC never deferred");
            Check(LazyPlaceholderLevelUp.ClassifyPlaceholderDefer(
                true, true, false, true, false, false, false, false, false, false, false, false, false, true, false, true, true, true, false) == LazyPlaceholderLevelUp.DeferReason.None,
                "hub crowd never deferred while player is in combat");
            Check(LazyPlaceholderLevelUp.ClassifyPlaceholderDefer(
                true, true, false, true, false, false, false, false, false, false, false, false, false, false, false, false, false, false, true) == LazyPlaceholderLevelUp.DeferReason.None,
                "living hidden placeholder with unsafe facts never deferred");
            Check(LazyPlaceholderLevelUp.ClassifyPlaceholderDefer(
                true, true, false, true, false, false, false, false, false, false, false, false, false, true, false, true, true, false, true) == LazyPlaceholderLevelUp.DeferReason.None,
                "living hub crowd placeholder with unsafe facts (e.g. Hurlun_DH) never deferred");
            Check(LazyPlaceholderLevelUp.ClassifyPlaceholderDefer(
                true, true, false, true, false, false, false, false, false, false, false, false, false, true, true, false, false, false, true) == LazyPlaceholderLevelUp.DeferReason.None,
                "dangerous facts activate before SetupUnit restores the saved death state");
            Check(LazyPlaceholderLevelUp.ClassifyPlaceholderDefer(
                true, true, false, true, false, false, false, false, false, false, false, false, false, false, true, false, false, false, true) == LazyPlaceholderLevelUp.DeferReason.None,
                "hidden dead placeholders with dangerous facts also use native initialization");

            Check(LazyPlaceholderLevelUp.IsUnsafeDeferredComponent(new DeathOnLevelStacks()) &&
                  LazyPlaceholderLevelUp.IsUnsafeDeferredComponent(new BuffSaveOrDieEachRound()) &&
                  LazyPlaceholderLevelUp.IsUnsafeDeferredComponent(new EvaluatedUnitHealthTrigger()) &&
                  LazyPlaceholderLevelUp.IsUnsafeDeferredComponent(new BuffDamageEachRound()) &&
                  LazyPlaceholderLevelUp.IsUnsafeDeferredComponent(new BuffPoisonStatDamageContext()) &&
                  LazyPlaceholderLevelUp.IsUnsafeDeferredComponent(new TemporaryHitPointsPerLevel()),
                "IsUnsafeDeferredComponent flags lethal, level-dependent, and HP-trigger components");
            Check(LazyPlaceholderLevelUp.IsUnsafeDeferredComponent(new AddGenericStatBonus { Stat = StatType.HitPoints, Value = -5 }) &&
                  !LazyPlaceholderLevelUp.IsUnsafeDeferredComponent(new AddGenericStatBonus { Stat = StatType.HitPoints, Value = 5 }) &&
                  !LazyPlaceholderLevelUp.IsUnsafeDeferredComponent(new AddGenericStatBonus { Stat = StatType.Strength, Value = -2 }),
                "IsUnsafeDeferredComponent flags negative AddGenericStatBonus HitPoints only");
            Check(LazyPlaceholderLevelUp.IsUnsafeDeferredComponent(new AddStatBonus { Stat = StatType.HitPoints, Value = -5 }) &&
                  !LazyPlaceholderLevelUp.IsUnsafeDeferredComponent(new AddStatBonus { Stat = StatType.HitPoints, Value = 5 }),
                "IsUnsafeDeferredComponent flags negative AddStatBonus HitPoints only");
            Check(!LazyPlaceholderLevelUp.IsUnsafeDeferredComponent(null) &&
                  !LazyPlaceholderLevelUp.IsUnsafeDeferredComponent(new Kingmaker.Blueprints.Classes.AddClassLevels()) &&
                  !LazyPlaceholderLevelUp.IsUnsafeDeferredComponent(new Kingmaker.Blueprints.Classes.Experience.Experience()) &&
                  !LazyPlaceholderLevelUp.HasUnsafeDeferredFacts(null),
                "IsUnsafeDeferredComponent and HasUnsafeDeferredFacts treat benign and null inputs safely");

            Check(LazyPlaceholderLevelUp.IsBenignDeferredBuff(null) &&
                  LazyPlaceholderLevelUp.IsBenignDeferredBuff(new BlueprintBuff { name = "EmptyMarkerBuff", ComponentsArray = Array.Empty<BlueprintComponent>() }) &&
                  LazyPlaceholderLevelUp.IsBenignDeferredBuff(new BlueprintBuff { name = "NPC_ProtectionXp", ComponentsArray = new BlueprintComponent[] { new AddStatBonus { Stat = StatType.AC, Value = 1 } } }) &&
                  LazyPlaceholderLevelUp.IsBenignDeferredBuff(new BlueprintBuff { name = "NPC_Immortality", ComponentsArray = new BlueprintComponent[] { new AddStatBonus { Stat = StatType.AC, Value = 1 } } }) &&
                  LazyPlaceholderLevelUp.IsBenignDeferredBuff(new BlueprintBuff { name = "NPC_Immortality_RepurposeBuff", ComponentsArray = new BlueprintComponent[] { new AddStatBonus { Stat = StatType.AC, Value = 1 } } }) &&
                  LazyPlaceholderLevelUp.IsBenignDeferredBuff(new BlueprintBuff { name = "AttachAeonEyeBuffIfPlayerIsAeon", ComponentsArray = new BlueprintComponent[] { new AddStatBonus { Stat = StatType.AC, Value = 1 } } }),
                "IsBenignDeferredBuff permits null, zero-component markers, and audited town-NPC buffs");
            Check(!LazyPlaceholderLevelUp.IsBenignDeferredBuff(new BlueprintBuff { name = "NPC_Immortality", ComponentsArray = new BlueprintComponent[] { new DeathOnLevelStacks() } }) &&
                  !LazyPlaceholderLevelUp.IsBenignDeferredBuff(new BlueprintBuff { name = "TemporaryNegativeLevelO", ComponentsArray = new BlueprintComponent[] { new AddStatBonus { Stat = StatType.AC, Value = 1 } } }) &&
                  !LazyPlaceholderLevelUp.IsBenignDeferredBuff(new BlueprintBuff { name = "ModCustomBuff", ComponentsArray = new BlueprintComponent[] { new AddStatBonus { Stat = StatType.AC, Value = 1 } } }),
                "IsBenignDeferredBuff rejects unsafe components on allowlisted buffs and all unknown/mod non-empty buffs");
            Check(!LazyPlaceholderLevelUp.HasUnsafeDeferredFacts(new BlueprintUnit { ComponentsArray = new BlueprintComponent[] { new Kingmaker.Blueprints.Classes.AddClassLevels() } }) &&
                  LazyPlaceholderLevelUp.HasUnsafeDeferredFacts(new BlueprintUnit { ComponentsArray = new BlueprintComponent[] { new DeathOnLevelStacks() } }),
                "HasUnsafeDeferredFacts evaluates BlueprintUnit ComponentsArray accurately");

            Check(LazyPlaceholderLevelUp.ComputeTempHpToAdd(false, 6, 6) == 0, "positive base/raw HP needs no temp guard");
            Check(LazyPlaceholderLevelUp.ComputeTempHpToAdd(false, 0, 0) == 10 && LazyPlaceholderLevelUp.ComputeTempHpToAdd(false, 0, -5) == 15,
                "MaxHP=0 live placeholder receives temp HP modifier delta to 10 despite MinValue=1 clamping");
            Check(LazyPlaceholderLevelUp.ComputeTempHpToAdd(false, 0, 12) == 0, "live placeholder with >=10 raw HP needs no temp guard");
            Check(LazyPlaceholderLevelUp.ComputeTempHpToAdd(true, 0, 0) == 0, "dead placeholder needs no temp HP guard");

            Check(!LazyPlaceholderLevelUp.ShouldMaterializeOnLifeCheck(false, 0, 0, false, false, 10, false, false),
                "healthy deferred placeholder needs no life-check materialization");
            Check(!LazyPlaceholderLevelUp.ShouldMaterializeOnLifeCheck(true, 100, 0, true, true, 0, true, true),
                "already finally-dead placeholder is not re-materialized on life-check");
            Check(LazyPlaceholderLevelUp.ShouldMaterializeOnLifeCheck(false, 1, 0, false, false, 10, false, false) &&
                  LazyPlaceholderLevelUp.ShouldMaterializeOnLifeCheck(false, 0, 1, false, false, 10, false, false) &&
                  LazyPlaceholderLevelUp.ShouldMaterializeOnLifeCheck(false, 0, 0, true, false, 10, false, false) &&
                  LazyPlaceholderLevelUp.ShouldMaterializeOnLifeCheck(false, 0, 0, false, true, 10, false, false) &&
                  LazyPlaceholderLevelUp.ShouldMaterializeOnLifeCheck(false, 0, 0, false, false, 0, false, false) &&
                  LazyPlaceholderLevelUp.ShouldMaterializeOnLifeCheck(false, 0, 0, false, false, 10, true, false) &&
                  LazyPlaceholderLevelUp.ShouldMaterializeOnLifeCheck(false, 0, 0, false, false, 10, false, true),
                "life-check guard materializes before lethality on any damage, kill flag, zero HP, negative levels, or petrified");

            var defaultConfig = new Configuration();
            Check(defaultConfig.LazyPlaceholderLevelUp, "Configuration.LazyPlaceholderLevelUp defaults to true");
            Check(!PerformanceImprove.Main.AnyLoadFeatureEnabled(CreateAllLoadFlagsOff()),
                "AnyLoadFeatureEnabled returns false when all load flags are off");
            var cfgLazy = CreateAllLoadFlagsOff(); cfgLazy.LazyPlaceholderLevelUp = true;
            Check(PerformanceImprove.Main.AnyLoadFeatureEnabled(cfgLazy),
                "LazyPlaceholderLevelUp alone activates LoadCleanup feature slot");
            var cfgSerializer = new XmlSerializer(typeof(Configuration));
            string cfgXml;
            using (var sw = new StringWriter()) { cfgSerializer.Serialize(sw, new Configuration { LazyPlaceholderLevelUp = false }); cfgXml = sw.ToString(); }
            Configuration roundTripped;
            using (var sr = new StringReader(cfgXml)) { roundTripped = (Configuration)cfgSerializer.Deserialize(sr); }
            Check(!roundTripped.LazyPlaceholderLevelUp, "Configuration XML round-trips disabled LazyPlaceholderLevelUp");

            using (var module = ModuleDefMD.Load(gamePath))
            {
                TypeDef ph = module.Find("Kingmaker.EntitySystem.Entities.UnitPlaceholderEntityData", false);
                Check(ph != null && ph.Methods.Any(m => m.Name.String == "BecomeUnit" && m.ParamDefs.Count == 0),
                    "dnlib confirms UnitPlaceholderEntityData.BecomeUnit()");
                foreach (string f in new[] { "m_Blueprint", "m_IsInGame", "m_IsFinallyDead", "m_IsOptimizedHide",
                    "m_VendorTable", "m_Faction", "m_DollData" })
                    Check(ph != null && ph.Fields.Any(fd => fd.Name.String == f), "dnlib confirms placeholder field " + f);

                TypeDef addLvl = module.Find("Kingmaker.Blueprints.Classes.AddClassLevels", false);
                Check(addLvl != null && addLvl.Methods.Any(m => m.Name.String == "OnActivate" && m.ParamDefs.Count == 0),
                    "dnlib confirms AddClassLevels.OnActivate()");
                TypeDef compDelegate = module.Find("Kingmaker.EntitySystem.EntityFactComponentDelegate`2", false);
                TypeDef compCtx = compDelegate?.NestedTypes.FirstOrDefault(nt => nt.Name.String == "ComponentEventContext");
                Check(compCtx != null && compCtx.Fields.Any(fd => fd.Name.String == "m_Runtime"),
                    "dnlib confirms EntityFactComponentDelegate.ComponentEventContext.m_Runtime");
                TypeDef unitType = module.Find("Kingmaker.EntitySystem.Entities.UnitEntityData", false);
                Check(unitType != null && unitType.Methods.Any(m => m.Name.String == "OnIsInGameChanged" && m.ParamDefs.Count == 0),
                    "dnlib confirms UnitEntityData.OnIsInGameChanged()");
                TypeDef combatStateType = module.Find("Kingmaker.Controllers.Combat.UnitCombatState", false);
                Check(combatStateType != null &&
                    combatStateType.Methods.Any(m => m.Name.String == "JoinCombat" && m.ParamDefs.Count == 1) &&
                    combatStateType.Fields.Any(f => f.Name.String == "Unit" && f.FieldType.TypeName == "UnitEntityData"),
                    "dnlib confirms UnitCombatState JoinCombat(1) and Unit field");
                TypeDef playerType = module.Find("Kingmaker.Player", false);
                Check(playerType != null && playerType.Methods.Any(m => m.Name.String == "UpdateIsInCombat" && m.ParamDefs.Count == 0),
                    "dnlib confirms Player.UpdateIsInCombat()");
                TypeDef descType = module.Find("Kingmaker.UnitLogic.UnitDescriptor", false);
                Check(descType != null &&
                    descType.Methods.Any(m => m.Name.String == "SwitchFactions" && m.ParamDefs.Count == 3) &&
                    descType.Methods.Any(m => m.Name.String == "Resurrect" && m.ParamDefs.Count == 3) &&
                    descType.Methods.Any(m => m.Name.String == "ResurrectAndFullRestore" && m.ParamDefs.Count == 1),
                    "dnlib confirms UnitDescriptor SwitchFactions(3), Resurrect(3), and ResurrectAndFullRestore(1)");
                TypeDef dialogType = module.Find("Kingmaker.Controllers.Dialog.DialogController", false);
                Check(dialogType != null && dialogType.Methods.Any(m => m.Name.String == "StartDialog" && m.ParamDefs.Count == 5),
                    "dnlib confirms DialogController.StartDialog(5)");
                TypeDef tooltipType = module.Find("Kingmaker.UI.MVVM._VM.Tooltip.Templates.TooltipTemplateUnitInspect", false);
                Check(tooltipType != null && tooltipType.Methods.Any(m => m.IsInstanceConstructor && m.MethodSig.Params.Count == 1 && m.MethodSig.Params[0].TypeName == "UnitEntityData"),
                    "dnlib confirms TooltipTemplateUnitInspect..ctor(UnitEntityData)");
                TypeDef inspectType = module.Find("Kingmaker.Inspect.InspectUnitsManager", false);
                Check(inspectType != null &&
                    inspectType.Methods.Any(m => m.Name.String == "ForceRevealUnitInfo" && m.ParamDefs.Count == 1) &&
                    inspectType.Methods.Any(m => m.Name.String == "TryMakeKnowledgeCheck" && m.ParamDefs.Count == 1),
                    "dnlib confirms InspectUnitsManager ForceRevealUnitInfo and TryMakeKnowledgeCheck");
                TypeDef upgType = module.Find("Kingmaker.EntitySystem.Entities.UnitUpgraderHelper", false);
                Check(upgType != null && upgType.Methods.Any(m => m.Name.String == "ApplyUpgraders" && m.ParamDefs.Count == 4),
                    "dnlib confirms UnitUpgraderHelper.ApplyUpgraders(4)");
                TypeDef convType = module.Find("Kingmaker.EntitySystem.Persistence.JsonUtility.SceneEntitiesStateConverter", false);
                Check(convType != null && convType.Methods.Any(m => m.Name.String == "TryCreatePlaceholder" && m.ParamDefs.Count == 1),
                    "dnlib confirms SceneEntitiesStateConverter.TryCreatePlaceholder(1)");
                TypeDef gameType = module.Find("Kingmaker.Game", false);
                Check(gameType != null && gameType.Methods.Any(m => m.Name.String == "DisposeState" && m.ParamDefs.Count == 0),
                    "dnlib confirms Game.DisposeState()");
                TypeDef hpType = module.Find("Kingmaker.EntitySystem.Stats.ModifiableValueHitPoints", false);
                Check(hpType != null && hpType.Methods.Any(m => m.Name.String == "get_MinValue"),
                    "dnlib confirms ModifiableValueHitPoints.get_MinValue");
                TypeDef efcType = module.Find("Kingmaker.EntitySystem.EntityFactComponent", false);
                Check(efcType != null && efcType.Methods.Any(m => m.Name.String == "Activate" && m.ParamDefs.Count == 0),
                    "dnlib confirms EntityFactComponent.Activate()");
                TypeDef deathStacksType = module.Find("Kingmaker.Designers.Mechanics.Facts.DeathOnLevelStacks", false);
                Check(deathStacksType != null && deathStacksType.Methods.Any(m => m.Name.String == "OnActivate" && m.ParamDefs.Count == 0),
                    "dnlib confirms DeathOnLevelStacks.OnActivate()");
                TypeDef lifeCtrlType = module.Find("Kingmaker.Controllers.Units.UnitLifeController", false);
                Check(lifeCtrlType != null && lifeCtrlType.Methods.Any(m => m.Name.String == "ForceTickOnUnit" && m.ParamDefs.Count == 1),
                    "dnlib confirms UnitLifeController.ForceTickOnUnit(UnitEntityData)");
                TypeDef rulebookType = module.Find("Kingmaker.RuleSystem.Rulebook", false);
                Check(rulebookType != null && rulebookType.Methods.Any(m => m.Name.String == "AssignSource" && m.ParamDefs.Count == 1),
                    "dnlib confirms Rulebook.AssignSource(RulebookEvent)");
                TypeDef ruleEvtType = module.Find("Kingmaker.RuleSystem.RulebookEvent", false);
                Check(ruleEvtType != null && ruleEvtType.Methods.Any(m => m.Name.String == "GetRuleTarget" && m.ParamDefs.Count == 0),
                    "dnlib confirms RulebookEvent.GetRuleTarget()");
                TypeDef initHandlerType = module.Find("Kingmaker.PubSubSystem.IUnitInitializedHandler", false);
                Check(initHandlerType != null && initHandlerType.Methods.Any(m => m.Name.String == "HandleUnitInitialized" && m.ParamDefs.Count == 0),
                    "dnlib confirms IUnitInitializedHandler.HandleUnitInitialized()");
                TypeDef itemSlotType = module.Find("Kingmaker.Items.Slots.ItemSlot", false);
                Check(itemSlotType != null &&
                    itemSlotType.Methods.Any(m => m.Name.String == "CanInsertItem" && m.ParamDefs.Count == 2) &&
                    itemSlotType.Methods.Any(m => m.Name.String == "InsertItem" && m.ParamDefs.Count == 1),
                    "dnlib confirms ItemSlot CanInsertItem(2) and InsertItem(1)");
                TypeDef addFactsType = module.Find("Kingmaker.UnitLogic.FactLogic.AddFacts", false);
                Check(addFactsType != null && addFactsType.Methods.Any(m => m.Name.String == "get_Facts" && m.ParamDefs.Count == 0),
                    "dnlib confirms AddFacts.get_Facts");
                TypeDef lvlLessType = module.Find("Kingmaker.Designers.EventConditionActionSystem.Conditions.IsUnitLevelLessThan", false);
                Check(lvlLessType != null && lvlLessType.Methods.Any(m => m.Name.String == "CheckCondition" && m.ParamDefs.Count == 0),
                    "dnlib confirms IsUnitLevelLessThan.CheckCondition()");
                TypeDef unitCharLvlType = module.Find("Kingmaker.Designers.EventConditionActionSystem.Conditions.UnitCharacterLevel", false);
                Check(unitCharLvlType != null && unitCharLvlType.Methods.Any(m => m.Name.String == "GetValueInternal" && m.ParamDefs.Count == 0),
                    "dnlib confirms UnitCharacterLevel.GetValueInternal()");
            }

            bool lazyInstalled = LazyPlaceholderLevelUp.Initialize(null, true);
            if (!lazyInstalled) Console.Error.WriteLine("LazyPlaceholderLevelUp.Initialize failed: " + LazyPlaceholderLevelUp.LastError);
            Check(lazyInstalled, "lazy placeholder level-up installs offline against Assembly-CSharp");
            try
            {
                Check(LazyPlaceholderLevelUp.HasPatch && LazyPlaceholderLevelUp.Enabled, "lazy placeholder Harmony patches attach cleanly");
                Check(LazyPlaceholderLevelUp.GetCurrentRuntime() == null && LazyPlaceholderLevelUp.Faults == 0,
                    "GetCurrentRuntime returns null outside event context without throwing");
                var rt = new Kingmaker.EntitySystem.EntityFactComponentDelegate<
                    Kingmaker.EntitySystem.Entities.UnitEntityData,
                    Kingmaker.Blueprints.Classes.AddClassLevelsData>.ComponentRuntime();
                using (rt.RequestEventContext())
                {
                    Check(ReferenceEquals(LazyPlaceholderLevelUp.GetCurrentRuntime(), rt),
                        "GetCurrentRuntime resolves closed ComponentEventContext runtime inside event context");
                }
                Check(LazyPlaceholderLevelUp.GetCurrentRuntime() == null && LazyPlaceholderLevelUp.Faults == 0,
                    "GetCurrentRuntime returns null after exiting event context");

                Check(LazyPlaceholderLevelUp.GetCurrentEmptyDataRuntime() == null && LazyPlaceholderLevelUp.Faults == 0,
                    "GetCurrentEmptyDataRuntime returns null outside event context without throwing");
                var emptyRt = new UnitBuffComponentDelegate<EmptyComponentData>.UnitBuffComponentRuntime();
                using (emptyRt.RequestEventContext())
                {
                    Check(ReferenceEquals(LazyPlaceholderLevelUp.GetCurrentEmptyDataRuntime(), emptyRt),
                        "GetCurrentEmptyDataRuntime resolves closed EmptyComponentData runtime inside event context");
                }
                Check(LazyPlaceholderLevelUp.GetCurrentEmptyDataRuntime() == null && LazyPlaceholderLevelUp.Faults == 0,
                    "GetCurrentEmptyDataRuntime returns null after exiting event context");

                var onInGameMethod = HarmonyLib.AccessTools.DeclaredMethod(typeof(UnitEntityData), "OnIsInGameChanged", Type.EmptyTypes);
                var onInGameInfo = HarmonyLib.Harmony.GetPatchInfo(onInGameMethod);
                Check(onInGameInfo != null &&
                      onInGameInfo.Prefixes.Any(p => p.owner == LazyPlaceholderLevelUp.Owner) &&
                      !onInGameInfo.Postfixes.Any(p => p.owner == LazyPlaceholderLevelUp.Owner),
                    "OnIsInGameChanged uses a Prefix (not Postfix) before Buffs activate");

                var deathStacksMethod = HarmonyLib.AccessTools.DeclaredMethod(typeof(DeathOnLevelStacks), "OnActivate", Type.EmptyTypes);
                var forceTickMethod = HarmonyLib.AccessTools.DeclaredMethod(typeof(UnitLifeController), "ForceTickOnUnit", new[] { typeof(UnitEntityData) });
                var assignSourceMethod = HarmonyLib.AccessTools.DeclaredMethod(typeof(Rulebook), "AssignSource", new[] { typeof(RulebookEvent) });
                var lvlLessMethod = HarmonyLib.AccessTools.DeclaredMethod(typeof(IsUnitLevelLessThan), "CheckCondition", Type.EmptyTypes);
                var charLvlMethod = HarmonyLib.AccessTools.DeclaredMethod(typeof(UnitCharacterLevel), "GetValueInternal", Type.EmptyTypes);
                VerifyLevelQueries(lvlLessMethod, charLvlMethod);
                CombatChecks.Run(Check);
                Check(HarmonyLib.Harmony.GetPatchInfo(deathStacksMethod)?.Prefixes.Any(p => p.owner == LazyPlaceholderLevelUp.Owner) == true &&
                      HarmonyLib.Harmony.GetPatchInfo(forceTickMethod)?.Prefixes.Any(p => p.owner == LazyPlaceholderLevelUp.Owner) == true &&
                      HarmonyLib.Harmony.GetPatchInfo(assignSourceMethod)?.Prefixes.Any(p => p.owner == LazyPlaceholderLevelUp.Owner) == true &&
                      HarmonyLib.Harmony.GetPatchInfo(lvlLessMethod)?.Transpilers.Any(p => p.owner == LazyPlaceholderLevelUp.Owner) == true &&
                      HarmonyLib.Harmony.GetPatchInfo(charLvlMethod)?.Transpilers.Any(p => p.owner == LazyPlaceholderLevelUp.Owner) == true,
                    "life, rulebook and level query guards attach under LazyPlaceholderLevelUp.Owner");

                var dealDmgMethod = HarmonyLib.AccessTools.DeclaredMethod(typeof(RuleDealDamage), "OnTrigger", new[] { typeof(RulebookEventContext) });
                var drainEnergyMethod = HarmonyLib.AccessTools.DeclaredMethod(typeof(RuleDrainEnergy), "OnTrigger", new[] { typeof(RulebookEventContext) });
                var statDmgMethod = HarmonyLib.AccessTools.DeclaredMethod(typeof(RuleDealStatDamage), "OnTrigger", new[] { typeof(RulebookEventContext) });
                Check(HarmonyLib.Harmony.GetPatchInfo(dealDmgMethod)?.Prefixes.Any(p => p.owner == LazyPlaceholderLevelUp.Owner) != true &&
                      HarmonyLib.Harmony.GetPatchInfo(drainEnergyMethod)?.Prefixes.Any(p => p.owner == LazyPlaceholderLevelUp.Owner) != true &&
                      HarmonyLib.Harmony.GetPatchInfo(statDmgMethod)?.Prefixes.Any(p => p.owner == LazyPlaceholderLevelUp.Owner) != true,
                    "lagging OnTrigger rule patches are superseded by early Rulebook.AssignSource prefix");
                LazyPlaceholderLevelUp.Configure(false);
                Check(!LazyPlaceholderLevelUp.Enabled, "lazy placeholder switch turns off");
                LazyPlaceholderLevelUp.Configure(true);
                Check(LazyPlaceholderLevelUp.Enabled, "lazy placeholder switch turns back on");
                LazyPlaceholderLevelUp.Toggle(false);
                Check(!LazyPlaceholderLevelUp.RuntimeOn, "lazy placeholder runtime gate turns off");
                LazyPlaceholderLevelUp.Toggle(true);
                Check(LazyPlaceholderLevelUp.RuntimeOn, "lazy placeholder runtime gate turns back on");
            }
            finally { LazyPlaceholderLevelUp.Unload(); }
            Check(!LazyPlaceholderLevelUp.HasPatch, "unload removes lazy placeholder patches");
            LazyPlaceholderLevelUp.Configure(false);

            // 13. StartupModOptimizer: CustomNpcPortraits scan deferral + CodexLib BpCache O(1) HashSet.
            RunStartupModOptimizerChecks(managed);

            // 14-20. Selection/Overtip, World-map dead corpses, Smart unload, CharGen, Blueprint loading, Save GC & Distant probes, Font rendering.
            RunSelectionOvertipFixChecks(managed, gamePath);
            RunDeadCorpseCleanupChecks(gamePath);
            RunSmartAssetUnloadChecks();
            RunFastCharGenChecks(gamePath);
            RunFastBlueprintLoadingChecks(gamePath);
            RunSaveGcAndDistantProbeChecks(gamePath);
            RunFastFontRenderingChecks(managed);
            UiAllocationChecks.Run(Check);

            Console.WriteLine(checks + " checks passed");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    private sealed class FakeAbilityBp : SimpleBlueprint { }
    private sealed class FakeFeatureBp : SimpleBlueprint { }
    private sealed class FakeOtherBp : SimpleBlueprint { }

    private sealed class SurrogateCnpSettings
    {
        public bool SwarmRiddance;
    }

    private static class SurrogateCnpMain
    {
        public static SurrogateCnpSettings settings = new SurrogateCnpSettings();
        public static int PopRuns;

        public static class BlueprintsCache_Patch
        {
            [MethodImpl(MethodImplOptions.NoInlining)]
            public static void popUnitNames() => PopRuns++;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void OnShowGUI(UnityModManagerNet.UnityModManager.ModEntry _) { }
    }

    private static class SurrogateBpCache
    {
        private static readonly Dictionary<Type, IList> _blueprints = new Dictionary<Type, IList>
        {
            { typeof(FakeAbilityBp), new List<FakeAbilityBp>() }
        };

        public static bool IsLoaded { get; private set; }
        public static int OriginalLoadCalls;
        public static int OriginalAddCalls;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void LoadResources(Stream reader = null, bool checkDupe = true) => OriginalLoadCalls++;
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void AddResource(SimpleBlueprint bp) => OriginalAddCalls++;
        public static List<FakeAbilityBp> GetAbilities() => (List<FakeAbilityBp>)_blueprints[typeof(FakeAbilityBp)];
    }

    private static void WriteCodexBlock(BinaryWriter writer, Type type, IEnumerable<Guid> guids)
    {
        byte[] typeBytes = Encoding.ASCII.GetBytes(type.AssemblyQualifiedName);
        writer.Write(typeBytes.Length);
        writer.Write(typeBytes);
        Guid[] arr = guids.ToArray();
        writer.Write(arr.Length);
        foreach (Guid g in arr)
            writer.Write(g.ToByteArray());
    }

    private static void RunStartupModOptimizerChecks(string managed)
    {
        // 1. Decision table for popUnitNames deferral
        Check(StartupModOptimizer.ShouldDeferPopUnitNames(true, true, false, true, false),
            "StartupModOptimizer defers popUnitNames when enabled, active, and SwarmRiddance=false");
        Check(!StartupModOptimizer.ShouldDeferPopUnitNames(false, true, false, true, false) &&
              !StartupModOptimizer.ShouldDeferPopUnitNames(true, false, false, true, false) &&
              !StartupModOptimizer.ShouldDeferPopUnitNames(true, true, true, true, false) &&
              !StartupModOptimizer.ShouldDeferPopUnitNames(true, true, false, false, false) &&
              !StartupModOptimizer.ShouldDeferPopUnitNames(true, true, false, true, true),
            "StartupModOptimizer fails open when disabled, inactive, reentrant, missing settings, or SwarmRiddance=true");

        // 2. FastLoadResourcesCore and FastAddResourceCore correctness + Capacity + dedupe + resync
        Guid ab1 = Guid.NewGuid();
        Guid ab2 = Guid.NewGuid();
        Guid abNull = Guid.NewGuid();
        Guid abWrong = Guid.NewGuid();
        Guid ft1 = Guid.NewGuid();
        Guid ft2 = Guid.NewGuid();
        Guid ft3 = Guid.NewGuid();

        var bpMap = new Dictionary<BlueprintGuid, SimpleBlueprint>
        {
            { new BlueprintGuid(ab1), new FakeAbilityBp() },
            { new BlueprintGuid(ab2), new FakeAbilityBp() },
            { new BlueprintGuid(abWrong), new FakeOtherBp() },
            { new BlueprintGuid(ft1), new FakeFeatureBp() },
            { new BlueprintGuid(ft2), new FakeFeatureBp() },
            { new BlueprintGuid(ft3), new FakeFeatureBp() }
        };

        var ms = new MemoryStream();
        using (var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true))
        {
            WriteCodexBlock(bw, typeof(FakeAbilityBp), new[] { ab1, ab1, abNull, abWrong, ab2 });
            WriteCodexBlock(bw, typeof(FakeFeatureBp), new[] { ft1, ft2, ft3 });
        }
        ms.Position = 0;

        var blueprints = new Dictionary<Type, IList>();
        var seenByType = new Dictionary<Type, HashSet<SimpleBlueprint>>();
        int loaded = StartupModOptimizer.FastLoadResourcesCore(
            ms,
            blueprints,
            seenByType,
            guid => bpMap.TryGetValue(guid, out SimpleBlueprint sb) ? sb : null);
        Check(loaded == 5 &&
              blueprints[typeof(FakeAbilityBp)].Count == 2 &&
              ((List<FakeAbilityBp>)blueprints[typeof(FakeAbilityBp)]).Capacity >= 5 &&
              blueprints[typeof(FakeFeatureBp)].Count == 3,
            "FastLoadResourcesCore deduplicates, filters wrong/null types, and pre-sizes List.Capacity");

        var abilityExtra = new FakeAbilityBp();
        Check(!StartupModOptimizer.FastAddResourceCore(bpMap[new BlueprintGuid(ab1)], blueprints, seenByType),
            "FastAddResourceCore skips already-loaded blueprint in O(1)");
        Check(StartupModOptimizer.FastAddResourceCore(abilityExtra, blueprints, seenByType) &&
              blueprints[typeof(FakeAbilityBp)].Count == 3,
            "FastAddResourceCore appends new assignable blueprint");

        var externalFeature = new FakeFeatureBp();
        blueprints[typeof(FakeFeatureBp)].Add(externalFeature);
        Check(!StartupModOptimizer.FastAddResourceCore(externalFeature, blueprints, seenByType) &&
              blueprints[typeof(FakeFeatureBp)].Count == 4,
            "FastAddResourceCore resyncs seen set if list changed externally");
        Check(!StartupModOptimizer.FastAddResourceCore(null, blueprints, seenByType),
            "FastAddResourceCore ignores null blueprint");

        // Scale sanity check (2,000 Load + 500 Add)
        var bulkGuids = Enumerable.Range(0, 2000).Select(_ => Guid.NewGuid()).ToArray();
        var bulkMap = bulkGuids.ToDictionary(g => new BlueprintGuid(g), _ => (SimpleBlueprint)new FakeFeatureBp());
        var bulkStream = new MemoryStream();
        using (var bw = new BinaryWriter(bulkStream, Encoding.ASCII, leaveOpen: true))
            WriteCodexBlock(bw, typeof(FakeFeatureBp), bulkGuids);
        bulkStream.Position = 0;
        var bulkBlueprints = new Dictionary<Type, IList>();
        var bulkSeen = new Dictionary<Type, HashSet<SimpleBlueprint>>();
        int bulkLoaded = StartupModOptimizer.FastLoadResourcesCore(
            bulkStream,
            bulkBlueprints,
            bulkSeen,
            g => bulkMap[g]);
        int extraAdded = 0;
        for (int i = 0; i < 500; i++)
            if (StartupModOptimizer.FastAddResourceCore(new FakeFeatureBp(), bulkBlueprints, bulkSeen))
                extraAdded++;
        Check(bulkLoaded == 2000 && extraAdded == 500 && bulkBlueprints[typeof(FakeFeatureBp)].Count == 2500,
            "FastLoadResourcesCore + FastAddResourceCore handle 2,500 blueprints without duplicates");

        // 3 & 4. Live Harmony surrogate checks for BlueprintsCache.Init + CustomNpcPortraits + CodexLib
        SurrogateCnpMain.settings = new SurrogateCnpSettings { SwarmRiddance = false };
        SurrogateCnpMain.PopRuns = 0;
        SurrogateBpCache.OriginalLoadCalls = 0;
        SurrogateBpCache.OriginalAddCalls = 0;
        SurrogateBpCache.GetAbilities().Clear();

        var bpInitMethod = HarmonyLib.AccessTools.DeclaredMethod(typeof(Kingmaker.Blueprints.JsonSystem.BlueprintsCache), "Init", Type.EmptyTypes);
        bool optInit = StartupModOptimizer.Initialize(null, true, true);
        if (!optInit) Console.Error.WriteLine("StartupModOptimizer.Initialize failed: " + StartupModOptimizer.LastError);
        Check(optInit && HarmonyLib.Harmony.GetPatchInfo(bpInitMethod)?.Prefixes.Any(p => p.owner == StartupModOptimizer.Owner) == true,
            "StartupModOptimizer installs offline and attaches BlueprintsCache.Init prefix");
        try
        {
            Check(StartupModOptimizer.AttachForTesting(typeof(SurrogateCnpMain), typeof(SurrogateBpCache)) &&
                  StartupModOptimizer.CnpPatched && StartupModOptimizer.CodexPatched,
                "StartupModOptimizer attaches Harmony prefixes to CustomNpcPortraits and CodexLib surrogates");

            // Deferred when SwarmRiddance=false
            SurrogateCnpMain.BlueprintsCache_Patch.popUnitNames();
            Check(SurrogateCnpMain.PopRuns == 0 && StartupModOptimizer.CnpDeferred && !StartupModOptimizer.CnpMaterialized,
                "CustomNpcPortraits popUnitNames defers cleanly when SwarmRiddance=false");

            // Even after toggling setting off, opening OnShowGUI must materialize the deferred scan once
            StartupModOptimizer.Configure(false, true);
            SurrogateCnpMain.OnShowGUI(null);
            SurrogateCnpMain.OnShowGUI(null);
            Check(SurrogateCnpMain.PopRuns == 1 && StartupModOptimizer.CnpMaterialized,
                "CustomNpcPortraits OnShowGUI materializes deferred scan exactly once");

            // CodexLib AddResource fast prefix
            var a1 = new FakeAbilityBp();
            var a2 = new FakeAbilityBp();
            SurrogateBpCache.AddResource(a1);
            SurrogateBpCache.AddResource(a1);
            SurrogateBpCache.AddResource(a2);
            SurrogateBpCache.AddResource(null);
            Check(SurrogateBpCache.OriginalAddCalls == 0 &&
                  SurrogateBpCache.GetAbilities().Count == 2 &&
                  StartupModOptimizer.CodexFastAdds == 3,
                "CodexLib AddResource routes through O(1) fast prefix and deduplicates");
            CodexIndexChecks.Run(Check, SurrogateBpCache.GetAbilities(), SurrogateBpCache.AddResource, new FakeAbilityBp());

            // Toggling FastCodex off falls back to original
            StartupModOptimizer.Configure(false, false);
            SurrogateBpCache.AddResource(new FakeAbilityBp());
            Check(SurrogateBpCache.OriginalAddCalls == 1,
                "Disabling FastCodex falls back to original CodexLib.AddResource");
        }
        finally
        {
            StartupModOptimizer.Unload();
        }
        Check(!StartupModOptimizer.CnpPatched && !StartupModOptimizer.CodexPatched &&
              (HarmonyLib.Harmony.GetPatchInfo(bpInitMethod)?.Prefixes.Any(p => p.owner == StartupModOptimizer.Owner) != true),
            "StartupModOptimizer.Unload removes all patches including BlueprintsCache.Init");

        SurrogateCnpMain.PopRuns = 0;
        SurrogateCnpMain.BlueprintsCache_Patch.popUnitNames();
        Check(SurrogateCnpMain.PopRuns == 1, "Unloaded CustomNpcPortraits surrogate runs directly");

        // 5. Configuration defaults, AnyLoadFeatureEnabled, and XML round-trip
        Check(new Configuration().DeferCustomNpcPortraitsScan && new Configuration().FastCodexLibBpCache,
            "DeferCustomNpcPortraitsScan and FastCodexLibBpCache default to true");
        Check(!PerformanceImprove.Main.AnyLoadFeatureEnabled(CreateAllLoadFlagsOff()),
            "AnyLoadFeatureEnabled false when startup and load flags all off");
        var cfgCnp = CreateAllLoadFlagsOff(); cfgCnp.DeferCustomNpcPortraitsScan = true;
        var cfgCodex = CreateAllLoadFlagsOff(); cfgCodex.FastCodexLibBpCache = true;
        Check(PerformanceImprove.Main.AnyLoadFeatureEnabled(cfgCnp) &&
              PerformanceImprove.Main.AnyLoadFeatureEnabled(cfgCodex),
            "DeferCustomNpcPortraitsScan and FastCodexLibBpCache each activate LoadCleanup slot");

        var startupCfg = new Configuration { DeferCustomNpcPortraitsScan = false, FastCodexLibBpCache = false };
        var ser = new XmlSerializer(typeof(Configuration));
        string cfgXml;
        using (var w = new StringWriter()) { ser.Serialize(w, startupCfg); cfgXml = w.ToString(); }
        using (var r = new StringReader(cfgXml))
        {
            var copy = (Configuration)ser.Deserialize(r);
            Check(!copy.DeferCustomNpcPortraitsScan && !copy.FastCodexLibBpCache,
                "Configuration XML round-trips disabled DeferCustomNpcPortraitsScan and FastCodexLibBpCache");
        }

        // 6. Optional installed third-party mod metadata checks via dnlib
        string modsRoot = Path.GetFullPath(Path.Combine(managed, "..", "..", "Mods"));
        string cnpDll = Path.Combine(modsRoot, "CustomNpcPortraits", "CustomNpcPortraits.dll");
        if (File.Exists(cnpDll))
        {
            using var mod = ModuleDefMD.Load(cnpDll);
            TypeDef mainType = mod.Find("CustomNpcPortraits.Main", false);
            TypeDef bpPatch = mainType?.NestedTypes.FirstOrDefault(t => t.Name.String == "BlueprintsCache_Patch");
            FieldDef settingsFld = mainType?.Fields.FirstOrDefault(f => f.Name.String == "settings");
            TypeDef settingsType = settingsFld?.FieldType.TryGetTypeDef() ?? mod.Find("CustomNpcPortraits.Settings", false);
            Check(mainType != null &&
                  bpPatch?.Methods.Any(m => m.Name.String == "popUnitNames" && m.MethodSig?.Params.Count == 0) == true &&
                  mainType.Methods.Any(m => m.Name.String == "OnShowGUI" && m.MethodSig?.Params.Count == 1) &&
                  settingsFld != null &&
                  settingsType?.Fields.Any(f => f.Name.String == "SwarmRiddance" && f.FieldType.FullName == "System.Boolean") == true,
                "dnlib confirms CustomNpcPortraits popUnitNames, OnShowGUI, settings, and SwarmRiddance");
        }

        string codexDll = Path.Combine(modsRoot, "DarkCodex", "CodexLib.dll");
        if (File.Exists(codexDll))
        {
            using var mod = ModuleDefMD.Load(codexDll);
            TypeDef bpCache = mod.Find("CodexLib.BpCache", false);
            PropertyDef isLoadedProp = bpCache?.Properties.FirstOrDefault(p => p.Name.String == "IsLoaded");
            bool hasBin = mod.Resources.Any(r => r.Name.String == "CodexLib.Resources.Blueprints.bin");
            Check(bpCache != null &&
                  bpCache.Fields.Any(f => f.Name.String == "_blueprints") &&
                  isLoadedProp?.SetMethod != null &&
                  bpCache.Methods.Any(m => m.Name.String == "LoadResources" && m.MethodSig?.Params.Count == 2) &&
                  bpCache.Methods.Any(m => m.Name.String == "AddResource" && m.MethodSig?.Params.Count == 1) &&
                  hasBin,
                "dnlib confirms CodexLib.BpCache _blueprints, IsLoaded, LoadResources, AddResource, and Blueprints.bin");
        }
    }

    private static void RunSelectionOvertipFixChecks(string managed, string gamePath)
    {
        Check(SelectionOvertipFix.ShouldSkipRedundantSingleSelect(true, true, true, true, true, true, 1, true),
            "SelectionOvertipFix skips redundant single reselection of identical controllable unit");
        Check(!SelectionOvertipFix.ShouldSkipRedundantSingleSelect(false, true, true, true, true, true, 1, true) &&
              !SelectionOvertipFix.ShouldSkipRedundantSingleSelect(true, false, true, true, true, true, 1, true) &&
              !SelectionOvertipFix.ShouldSkipRedundantSingleSelect(true, true, false, true, true, true, 1, true) &&
              !SelectionOvertipFix.ShouldSkipRedundantSingleSelect(true, true, true, false, true, true, 1, true) &&
              !SelectionOvertipFix.ShouldSkipRedundantSingleSelect(true, true, true, true, false, true, 1, true) &&
              !SelectionOvertipFix.ShouldSkipRedundantSingleSelect(true, true, true, true, true, false, 1, true) &&
              !SelectionOvertipFix.ShouldSkipRedundantSingleSelect(true, true, true, true, true, true, 2, true) &&
              !SelectionOvertipFix.ShouldSkipRedundantSingleSelect(true, true, true, true, true, true, 0, true) &&
              !SelectionOvertipFix.ShouldSkipRedundantSingleSelect(true, true, true, true, true, true, 1, false),
            "SelectionOvertipFix preserves multi-select, different unit, empty, non-controllable, and toggle-off selections");

        Check(SelectionOvertipFix.ShouldSkipInactiveOvertipTween(true, true, false, false),
            "SelectionOvertipFix skips tweens on hidden non-party overtips");
        Check(!SelectionOvertipFix.ShouldSkipInactiveOvertipTween(true, true, true, false) &&
              !SelectionOvertipFix.ShouldSkipInactiveOvertipTween(true, true, false, true) &&
              !SelectionOvertipFix.ShouldSkipInactiveOvertipTween(false, true, false, false) &&
              !SelectionOvertipFix.ShouldSkipInactiveOvertipTween(true, false, false, false),
            "SelectionOvertipFix keeps active overtips and party overtips running");

        using (var mod = ModuleDefMD.Load(gamePath))
        {
            TypeDef selType = mod.Find("Kingmaker.UI.Selection.SelectionManagerPC", false);
            Check(selType != null &&
                  selType.Methods.Any(m => m.Name.String == "SelectUnit" && m.MethodSig?.Params.Count == 4),
                "dnlib confirms SelectionManagerPC.SelectUnit(4)");

            TypeDef otType = mod.Find("Kingmaker.UI.Overtip.OvertipController", false);
            TypeDef otBaseType = mod.Find("Kingmaker.UI.Overtip.OvertipControllerBase", false);
            Check(otType != null && otBaseType != null &&
                  otType.Methods.Any(m => m.Name.String == "TweenComponentsToPlace" && m.MethodSig?.Params.Count == 0) &&
                  otType.Fields.Any(f => f.Name.String == "m_CombatPanel") &&
                  otType.Fields.Any(f => f.Name.String == "m_CombatPanelHitPoints") &&
                  otType.Fields.Any(f => f.Name.String == "m_CombatPanelCooldown") &&
                  otType.Fields.Any(f => f.Name.String == "CombatText") &&
                  otBaseType.Fields.Any(f => f.Name.String == "BarkPanel"),
                "dnlib confirms OvertipController.TweenComponentsToPlace and tween target fields");
        }

        string dotweenDll = Path.Combine(managed, "DOTween.dll");
        Check(File.Exists(dotweenDll), "DOTween.dll is available for metadata verification");
        using (var dtMod = ModuleDefMD.Load(dotweenDll))
        {
            TypeDef dtType = dtMod.Find("DG.Tweening.DOTween", false);
            Check(dtType != null && dtType.Methods.Any(m =>
                    m.Name.String == "Kill" &&
                    m.IsStatic &&
                    m.ReturnType.FullName == "System.Int32" &&
                    m.MethodSig?.Params.Count == 2 &&
                    m.MethodSig.Params[0].FullName == "System.Object" &&
                    m.MethodSig.Params[1].FullName == "System.Boolean"),
                "dnlib confirms DG.Tweening.DOTween.Kill(object, bool)");
        }

        bool selInstalled = SelectionOvertipFix.Initialize(null, true);
        if (!selInstalled) Console.Error.WriteLine("SelectionOvertipFix.Initialize failed: " + SelectionOvertipFix.LastError);
        Check(selInstalled, "SelectionOvertipFix installs offline against Assembly-CSharp");
        try
        {
            Check(SelectionOvertipFix.HasPatch && SelectionOvertipFix.Enabled && SelectionOvertipFix.Faults == 0,
                "SelectionOvertipFix Harmony patches attach cleanly");
            SelectionOvertipFix.Configure(false);
            Check(!SelectionOvertipFix.Enabled, "SelectionOvertipFix Configure(false) disables runtime optimization");
            SelectionOvertipFix.Toggle(false);
            Check(!SelectionOvertipFix.RuntimeOn, "SelectionOvertipFix Toggle(false) turns off runtime gate");
            SelectionOvertipFix.Toggle(true);
        }
        finally { SelectionOvertipFix.Unload(); }
        Check(!SelectionOvertipFix.HasPatch, "SelectionOvertipFix.Unload removes Harmony patches");
        SelectionOvertipFix.Configure(false);

        Check(new Configuration().SmoothSelectionAndOvertips, "Configuration.SmoothSelectionAndOvertips defaults to true");
        var cfgSelOnly = CreateAllLoadFlagsOff(); cfgSelOnly.SmoothSelectionAndOvertips = true;
        Check(PerformanceImprove.Main.AnyLoadFeatureEnabled(cfgSelOnly), "SmoothSelectionAndOvertips alone activates LoadCleanup slot");
    }

    private static void RunDeadCorpseCleanupChecks(string gamePath)
    {
        Check(DeadCorpseCleanup.ShouldArmWorldMapCleanup(true, true, true, true, false, true, true),
            "DeadCorpseCleanup arms only when leaving playable area to World Map");
        Check(!DeadCorpseCleanup.ShouldArmWorldMapCleanup(false, true, true, true, false, true, true) &&
              !DeadCorpseCleanup.ShouldArmWorldMapCleanup(true, false, true, true, false, true, true) &&
              !DeadCorpseCleanup.ShouldArmWorldMapCleanup(true, true, false, true, false, true, true) &&
              !DeadCorpseCleanup.ShouldArmWorldMapCleanup(true, true, true, false, false, true, true) &&
              !DeadCorpseCleanup.ShouldArmWorldMapCleanup(true, true, true, true, true, true, true) &&
              !DeadCorpseCleanup.ShouldArmWorldMapCleanup(true, true, true, true, false, false, true) &&
              !DeadCorpseCleanup.ShouldArmWorldMapCleanup(true, true, true, true, false, true, false),
            "DeadCorpseCleanup ignores save loads, missing areas, GlobalMap->GlobalMap, and area->area transitions");

        Check(DeadCorpseCleanup.ShouldRemoveDeadCorpse(true, false, false, false, false, false, true),
            "DeadCorpseCleanup approves ordinary finally-dead non-essential corpse");
        Check(!DeadCorpseCleanup.ShouldRemoveDeadCorpse(false, false, false, false, false, false, true) &&
              !DeadCorpseCleanup.ShouldRemoveDeadCorpse(true, true, false, false, false, false, true) &&
              !DeadCorpseCleanup.ShouldRemoveDeadCorpse(true, false, true, false, false, false, true) &&
              !DeadCorpseCleanup.ShouldRemoveDeadCorpse(true, false, false, true, false, false, true) &&
              !DeadCorpseCleanup.ShouldRemoveDeadCorpse(true, false, false, false, true, false, true) &&
              !DeadCorpseCleanup.ShouldRemoveDeadCorpse(true, false, false, false, false, true, true) &&
              !DeadCorpseCleanup.ShouldRemoveDeadCorpse(true, false, false, false, false, false, false),
            "DeadCorpseCleanup preserves alive, party/essential, non-decomposing, immortal, interactive, vendor/doll, and special-loot corpses");

        Check(DeadCorpseCleanup.ShouldActivateAreaUnloadScope(true, true, "area-1", "AREA-1", true, false),
            "DeadCorpseCleanup activates unload scope only after CurrentlyLoadedArea clears and outside save");
        Check(!DeadCorpseCleanup.ShouldActivateAreaUnloadScope(false, true, "area-1", "area-1", true, false) &&
              !DeadCorpseCleanup.ShouldActivateAreaUnloadScope(true, false, "area-1", "area-1", true, false) &&
              !DeadCorpseCleanup.ShouldActivateAreaUnloadScope(true, true, null, "area-1", true, false) &&
              !DeadCorpseCleanup.ShouldActivateAreaUnloadScope(true, true, "", "area-1", true, false) &&
              !DeadCorpseCleanup.ShouldActivateAreaUnloadScope(true, true, "area-1", "area-2", true, false) &&
              !DeadCorpseCleanup.ShouldActivateAreaUnloadScope(true, true, "area-1", "area-1", false, false) &&
              !DeadCorpseCleanup.ShouldActivateAreaUnloadScope(true, true, "area-1", "area-1", true, true),
            "DeadCorpseCleanup rejects disabled, missing/mismatched GUID, still-loaded area, or active SaveManager save");

        Check(!PerformanceImprove.Merchant.ItemProtection.SafeForCorpseCleanup(null) &&
              PerformanceImprove.Merchant.ItemProtection.Catalog.Count > 1000,
            "ItemProtection.SafeForCorpseCleanup handles null safely and shares ApprovedItems catalog");

        using (var mod = ModuleDefMD.Load(gamePath))
        {
            TypeDef areaStateType = mod.Find("Kingmaker.EntitySystem.AreaPersistentState", false);
            TypeDef convType = mod.Find("Kingmaker.EntitySystem.Persistence.JsonUtility.SceneEntitiesStateConverter", false);
            TypeDef areaType = mod.Find("Kingmaker.Blueprints.Area.BlueprintArea", false);
            TypeDef spawnerCorpseType = mod.Find("Kingmaker.View.Spawners.Components.SpawnerCorpseInteraction", false);
            TypeDef phType = mod.Find("Kingmaker.EntitySystem.Entities.UnitPlaceholderEntityData", false);
            TypeDef saveMgrType = mod.Find("Kingmaker.EntitySystem.Persistence.SaveManager", false);
            Check(areaStateType?.Methods.Any(m => m.Name.String == "PreSave" && m.MethodSig?.Params.Count == 0) == true &&
                  areaStateType?.Methods.Any(m => m.Name.String == "Dispose" && m.MethodSig?.Params.Count == 0) == true &&
                  convType?.Methods.Any(m => m.Name.String == "WriteJson" && m.MethodSig?.Params.Count == 3) == true &&
                  convType?.Methods.Any(m => m.Name.String == "ShouldSerialize" && m.MethodSig?.Params.Count == 1) == true &&
                  areaType?.Fields.Any(f => f.Name.String == "IsGlobalMap" && f.FieldType.FullName == "System.Boolean") == true &&
                  spawnerCorpseType?.NestedTypes.Any(nt => nt.Name.String == "CorpseInteractionUnitPart") == true &&
                  phType?.Fields.Any(f => f.Name.String == "m_Inventory") == true &&
                  phType?.Fields.Any(f => f.Name.String == "m_Body") == true &&
                  saveMgrType?.Methods.Any(m => m.Name.String == "get_CurrentState") == true,
                "dnlib confirms AreaPersistentState, SceneEntitiesStateConverter, IsGlobalMap, CorpseInteractionUnitPart, placeholder loot, and SaveManager.CurrentState");
        }

        bool corpseInstalled = DeadCorpseCleanup.Initialize(null, true);
        if (!corpseInstalled) Console.Error.WriteLine("DeadCorpseCleanup.Initialize failed: " + DeadCorpseCleanup.LastError);
        Check(corpseInstalled, "DeadCorpseCleanup installs offline against Assembly-CSharp");
        try
        {
            Check(DeadCorpseCleanup.HasPatch && DeadCorpseCleanup.Enabled && DeadCorpseCleanup.Faults == 0,
                "DeadCorpseCleanup Harmony patches attach cleanly");
            DeadCorpseCleanup.Configure(false);
            Check(!DeadCorpseCleanup.Enabled, "DeadCorpseCleanup Configure(false) disables cleanup");
        }
        finally { DeadCorpseCleanup.Unload(); }
        Check(!DeadCorpseCleanup.HasPatch, "DeadCorpseCleanup.Unload removes Harmony patches");
        DeadCorpseCleanup.Configure(false);

        Check(new Configuration().CleanDeadCorpsesOnWorldMap, "Configuration.CleanDeadCorpsesOnWorldMap defaults to true");
        var cfgCorpseOnly = CreateAllLoadFlagsOff(); cfgCorpseOnly.CleanDeadCorpsesOnWorldMap = true;
        Check(PerformanceImprove.Main.AnyLoadFeatureEnabled(cfgCorpseOnly), "CleanDeadCorpsesOnWorldMap alone activates LoadCleanup slot");
    }

    private static void RunSmartAssetUnloadChecks()
    {
        Check(PerformanceImprove.LoadCleanup.Main.ShouldDeferNormalFirstUnload(true, true, false, false, 32000, 1950, 1600, 0),
            "ShouldDeferNormalFirstUnload defers pass 1 when 16+ GB RAM and memory usage healthy");
        Check(PerformanceImprove.LoadCleanup.Main.ShouldDeferNormalFirstUnload(true, true, false, false, 16000, 4095, 3071, 2),
            "ShouldDeferNormalFirstUnload allows up to max consecutive skips below ceiling");
        Check(!PerformanceImprove.LoadCleanup.Main.ShouldDeferNormalFirstUnload(false, true, false, false, 32000, 1950, 1600, 0) &&
              !PerformanceImprove.LoadCleanup.Main.ShouldDeferNormalFirstUnload(true, false, false, false, 32000, 1950, 1600, 0) &&
              !PerformanceImprove.LoadCleanup.Main.ShouldDeferNormalFirstUnload(true, true, true, false, 32000, 1950, 1600, 0) &&
              !PerformanceImprove.LoadCleanup.Main.ShouldDeferNormalFirstUnload(true, true, false, true, 32000, 1950, 1600, 0) &&
              !PerformanceImprove.LoadCleanup.Main.ShouldDeferNormalFirstUnload(true, true, false, false, 15999, 1950, 1600, 0) &&
              !PerformanceImprove.LoadCleanup.Main.ShouldDeferNormalFirstUnload(true, true, false, false, 32000, 4096, 1600, 0) &&
              !PerformanceImprove.LoadCleanup.Main.ShouldDeferNormalFirstUnload(true, true, false, false, 32000, 1950, 3072, 0) &&
              !PerformanceImprove.LoadCleanup.Main.ShouldDeferNormalFirstUnload(true, true, false, false, 32000, -1, 1600, 0) &&
              !PerformanceImprove.LoadCleanup.Main.ShouldDeferNormalFirstUnload(true, true, false, false, 32000, 1950, -1, 0) &&
              !PerformanceImprove.LoadCleanup.Main.ShouldDeferNormalFirstUnload(true, true, false, false, 32000, 1950, 1600, 3),
            "ShouldDeferNormalFirstUnload forces real cleanup on ForceUnload, GlobalMap, low RAM, high memory, unavailable metrics, or streak limit");

        State.BeginPasses(true, true, firstIsSmartArea: true);
        Check(State.ShouldSkip() && State.SkippedIndex == 1 && State.SkippedSmartFirst,
            "State.BeginPasses marks pass 1 as smart area skip");
        Check(State.ShouldSkip() && State.SkippedIndex == 2 && !State.SkippedSmartFirst,
            "State.BeginPasses skips redundant pass 2 on normal transition");
        Check(!State.ShouldSkip(), "State.BeginPasses keeps optional pass 3 (UnloadAllOnEnter)");
        State.End();

        Check(new Configuration().DeferAreaAssetUnload, "Configuration.DeferAreaAssetUnload defaults to true");
        var cfgUnloadOnly = CreateAllLoadFlagsOff(); cfgUnloadOnly.DeferAreaAssetUnload = true;
        Check(PerformanceImprove.Main.AnyLoadFeatureEnabled(cfgUnloadOnly), "DeferAreaAssetUnload alone activates LoadCleanup slot");

        var cfgSer = new XmlSerializer(typeof(Configuration));
        var fullCfg = new Configuration
        {
            SmoothSelectionAndOvertips = false,
            CleanDeadCorpsesOnWorldMap = false,
            DeferAreaAssetUnload = false
        };
        string xml;
        using (var w = new StringWriter()) { cfgSer.Serialize(w, fullCfg); xml = w.ToString(); }
        using (var r = new StringReader(xml))
        {
            var copy = (Configuration)cfgSer.Deserialize(r);
            Check(!copy.SmoothSelectionAndOvertips && !copy.CleanDeadCorpsesOnWorldMap && !copy.DeferAreaAssetUnload,
                "Configuration XML round-trips disabled SmoothSelectionAndOvertips, CleanDeadCorpsesOnWorldMap, and DeferAreaAssetUnload");
        }
    }

    private sealed class DummyPublicCtorObj
    {
        public int Value = 42;
    }

    private sealed class DummyPrivateCtorObj
    {
        public int Value = 7;
        private DummyPrivateCtorObj() { }
    }

    private struct DummyStructObj
    {
        public int X { get; set; }
    }

    private static class SurrogateTagTools
    {
        public static string TagEncyclopediaEntries(string description) => description;
        public static void HelperMethod(string x) { }
    }

    private sealed class DescriptionTools
    {
        public static string TagEncyclopediaEntries(string text) => "[" + text + "]";
        public static string TagEncyclopediaEntries(string text, int extra) => text;
        public string InstanceMethod(string text) => text;
    }

    private static void RunFastCharGenChecks(string gamePath)
    {
        Check(FastCharGenAndLevelUp.ShouldDeferUpdatePreview(true, true, false, true, false) &&
              FastCharGenAndLevelUp.ShouldDeferUpdatePreview(true, true, false, false, true) &&
              !FastCharGenAndLevelUp.ShouldDeferUpdatePreview(false, true, false, true, true) &&
              !FastCharGenAndLevelUp.ShouldDeferUpdatePreview(true, false, false, true, true) &&
              !FastCharGenAndLevelUp.ShouldDeferUpdatePreview(true, true, true, true, true) &&
              !FastCharGenAndLevelUp.ShouldDeferUpdatePreview(true, true, false, false, false),
            "FastCharGenAndLevelUp defers UpdatePreview only inside active non-flushing batch/archetype removal scopes");

        Check(FastCharGenAndLevelUp.ShouldReuseRecommendationMarker(true, true, true, 1, 1) &&
              !FastCharGenAndLevelUp.ShouldReuseRecommendationMarker(false, true, true, 1, 1) &&
              !FastCharGenAndLevelUp.ShouldReuseRecommendationMarker(true, false, true, 1, 1) &&
              !FastCharGenAndLevelUp.ShouldReuseRecommendationMarker(true, true, false, 1, 1) &&
              !FastCharGenAndLevelUp.ShouldReuseRecommendationMarker(true, true, true, 1, 0),
            "FastCharGenAndLevelUp reuses RecommendationMarkerVM only when enabled and recommendation value matches");

        Check(FastCharGenAndLevelUp.ShouldSkipSearchRebuild(true, true, true, "power", "power") &&
              FastCharGenAndLevelUp.ShouldSkipSearchRebuild(true, true, true, null, "") &&
              !FastCharGenAndLevelUp.ShouldSkipSearchRebuild(true, true, false, "", "") &&
              !FastCharGenAndLevelUp.ShouldSkipSearchRebuild(true, true, true, "power", "cleave") &&
              !FastCharGenAndLevelUp.ShouldSkipSearchRebuild(false, true, true, "power", "power"),
            "FastCharGenAndLevelUp skips duplicate consecutive search list rebuilds");

        using (var mod = ModuleDefMD.Load(gamePath))
        {
            TypeDef levelUpType = mod.Find("Kingmaker.UnitLogic.Class.LevelUp.LevelUpController", false);
            TypeDef stateVmType = mod.Find("Kingmaker.UI.MVVM._VM.CharGen.Phases.FeatureSelector.CharGenFeatureSelectorStateVM", false);
            TypeDef itemVmType = mod.Find("Kingmaker.UI.MVVM._VM.CharGen.Phases.FeatureSelector.CharGenFeatureSelectorItemVM", false);
            TypeDef classVmType = mod.Find("Kingmaker.UI.MVVM._VM.CharGen.Phases.Class.CharGenClassPhaseVM", false);
            TypeDef phaseBaseType = mod.Find("Kingmaker.UI.MVVM._VM.CharGen.Phases.CharGenPhaseBaseVM", false);
            TypeDef selViewType = mod.Find("Kingmaker.UI.MVVM._PCView.CharGen.Phases.FeatureSelector.CharGenFeatureSelectorPCView", false);
            TypeDef recVmType = mod.Find("Kingmaker.UI.MVVM._VM.Other.RecommendationMarkerVM", false);

            Check(levelUpType != null &&
                  levelUpType.Methods.Any(m => m.Name.String == "UpdatePreview" && m.MethodSig?.Params.Count == 0) &&
                  levelUpType.Methods.Any(m => m.Name.String == "RemoveArchetype" && m.MethodSig?.Params.Count == 0) &&
                  levelUpType.Methods.Any(m => m.Name.String == "RemoveArchetype" && m.MethodSig?.Params.Count == 1) &&
                  levelUpType.Methods.Any(m => m.Name.String == "RemoveClass" && m.MethodSig?.Params.Count == 0) &&
                  levelUpType.Fields.Any(f => f.Name.String == "m_RecalculatePreview"),
                "dnlib confirms LevelUpController batching targets and m_RecalculatePreview");

            Check(stateVmType != null &&
                  stateVmType.Methods.Any(m => m.Name.String == "SetFeature" && m.MethodSig?.Params.Count == 1) &&
                  stateVmType.Fields.Any(f => f.Name.String == "m_LevelUpController") &&
                  classVmType != null &&
                  classVmType.Methods.Any(m => m.Name.String == "OnSelectorArchetypeChanged" && m.MethodSig?.Params.Count == 1) &&
                  phaseBaseType != null &&
                  phaseBaseType.Fields.Any(f => f.Name.String == "m_LevelUpController"),
                "dnlib confirms CharGenFeatureSelectorStateVM and CharGenClassPhaseVM batching targets");

            Check(itemVmType != null &&
                  itemVmType.Methods.Any(m => m.Name.String == "UpdateRecommendation" && m.MethodSig?.Params.Count == 0) &&
                  itemVmType.Fields.Any(f => f.Name.String == "FeatureRecommendation") &&
                  itemVmType.Fields.Any(f => f.Name.String == "m_FeatureRecommendationValue") &&
                  itemVmType.Fields.Any(f => f.Name.String == "m_CanDropLevelupPlan") &&
                  recVmType?.Fields.Any(f => f.Name.String == "Recommendation") == true &&
                  selViewType != null &&
                  selViewType.Methods.Any(m => m.Name.String == "OnSearchRequestChanged" && m.MethodSig?.Params.Count == 1) &&
                  selViewType.Methods.Any(m => m.Name.String == "BindViewImplementation" && m.MethodSig?.Params.Count == 0),
                "dnlib confirms RecommendationMarker reuse and search dedupe targets");
        }

        Check(FastCharGenAndLevelUp.ShouldSkipStationaryScrollUpdate(true, true, false) &&
              !FastCharGenAndLevelUp.ShouldSkipStationaryScrollUpdate(true, true, true) &&
              !FastCharGenAndLevelUp.ShouldSkipStationaryScrollUpdate(false, true, false) &&
              !FastCharGenAndLevelUp.ShouldSkipStationaryScrollUpdate(true, false, false),
            "FastCharGenAndLevelUp skips stationary VirtualList scrollbar-drag ticks when scroll value did not change");

        Check(FastCharGenAndLevelUp.ShouldSuppressScrollValueSync(true, true, true) &&
              !FastCharGenAndLevelUp.ShouldSuppressScrollValueSync(true, true, false) &&
              !FastCharGenAndLevelUp.ShouldSuppressScrollValueSync(false, true, true) &&
              !FastCharGenAndLevelUp.ShouldSuppressScrollValueSync(true, false, true),
            "FastCharGenAndLevelUp suppresses competing UpdateScrollValue sync while scrollbar thumb is dragged");

        Check(!FastCharGenAndLevelUp.IsMouseWheelScrollActive(1000L, 0L, 1000L, FastCharGenAndLevelUp.MouseWheelHoverCooldownMs) &&
              FastCharGenAndLevelUp.IsMouseWheelScrollActive(1050L, 1000L, 1000L, FastCharGenAndLevelUp.MouseWheelHoverCooldownMs) &&
              FastCharGenAndLevelUp.IsMouseWheelScrollActive(1299L, 1000L, 1000L, FastCharGenAndLevelUp.MouseWheelHoverCooldownMs) &&
              !FastCharGenAndLevelUp.IsMouseWheelScrollActive(1300L, 1000L, 1000L, FastCharGenAndLevelUp.MouseWheelHoverCooldownMs) &&
              !FastCharGenAndLevelUp.IsMouseWheelScrollActive(999L, 1000L, 1000L, FastCharGenAndLevelUp.MouseWheelHoverCooldownMs) &&
              FastCharGenAndLevelUp.MouseWheelHoverCooldownMs < (int)(FastCharGenAndLevelUp.WheelHoverDebounceSeconds * 1000f) &&
              FastCharGenAndLevelUp.SelectHoverDebounceSeconds(false) == FastCharGenAndLevelUp.HoverDebounceSeconds &&
              FastCharGenAndLevelUp.SelectHoverDebounceSeconds(true) == FastCharGenAndLevelUp.WheelHoverDebounceSeconds,
            "FastCharGenAndLevelUp.IsMouseWheelScrollActive and adaptive wheel debounce honor cushion invariants");

        Check(FastCharGenAndLevelUp.ShouldSuppressPhasePointerExit(true, true, true) &&
              !FastCharGenAndLevelUp.ShouldSuppressPhasePointerExit(true, true, false) &&
              !FastCharGenAndLevelUp.ShouldSuppressPhasePointerExit(false, true, true) &&
              !FastCharGenAndLevelUp.ShouldSuppressPhasePointerExit(true, false, true),
            "FastCharGenAndLevelUp suppresses phase OnPointerExit only while wheel-scrolling");

        var simBuffer = new System.Collections.ArrayList { "vis1", "off1", "vis2", null, "off2" };
        int removedVis = FastCharGenAndLevelUp.FilterVisibleBufferEntries(simBuffer, new object(), (_, el) => el.ToString().StartsWith("vis", StringComparison.Ordinal));
        Check(removedVis == 2 && simBuffer.Count == 3 &&
              Equals(simBuffer[0], "off1") && simBuffer[1] == null && Equals(simBuffer[2], "off2") &&
              FastCharGenAndLevelUp.FilterVisibleBufferEntries(null, new object(), (_, __) => true) == 0 &&
              FastCharGenAndLevelUp.FilterVisibleBufferEntries(simBuffer, null, (_, __) => true) == 0,
            "FastCharGenAndLevelUp.FilterVisibleBufferEntries removes only visible buffer entries safely");

        object clsA = new object(), clsB = new object(), archA = new object(), archB = new object();
        object unitA = new object(), unitB = new object(), stateA = new object(), ctrlA = new object();
        Check(FastCharGenAndLevelUp.AreClassTooltipIdentitiesEqual(typeof(string), typeof(string), clsA, clsA, archA, archA, 2, 2, true, true, unitA, unitA, stateA, stateA, null, null, true, true, ctrlA, ctrlA, false, false) &&
              !FastCharGenAndLevelUp.AreClassTooltipIdentitiesEqual(typeof(string), typeof(object), clsA, clsA, archA, archA, 2, 2, true, true, unitA, unitA, stateA, stateA, null, null, true, true, ctrlA, ctrlA, false, false) &&
              !FastCharGenAndLevelUp.AreClassTooltipIdentitiesEqual(typeof(string), typeof(string), clsA, clsB, archA, archA, 2, 2, true, true, unitA, unitA, stateA, stateA, null, null, true, true, ctrlA, ctrlA, false, false) &&
              !FastCharGenAndLevelUp.AreClassTooltipIdentitiesEqual(typeof(string), typeof(string), clsA, clsA, archA, archB, 2, 2, true, true, unitA, unitA, stateA, stateA, null, null, true, true, ctrlA, ctrlA, false, false) &&
              !FastCharGenAndLevelUp.AreClassTooltipIdentitiesEqual(typeof(string), typeof(string), clsA, clsA, archA, archA, 2, 3, true, true, unitA, unitA, stateA, stateA, null, null, true, true, ctrlA, ctrlA, false, false) &&
              !FastCharGenAndLevelUp.AreClassTooltipIdentitiesEqual(typeof(string), typeof(string), clsA, clsA, archA, archA, 2, 2, true, false, unitA, unitA, stateA, stateA, null, null, true, true, ctrlA, ctrlA, false, false) &&
              !FastCharGenAndLevelUp.AreClassTooltipIdentitiesEqual(typeof(string), typeof(string), clsA, clsA, archA, archA, 2, 2, true, true, unitA, unitB, stateA, stateA, null, null, true, true, ctrlA, ctrlA, false, false) &&
              !FastCharGenAndLevelUp.AreClassTooltipIdentitiesEqual(typeof(string), typeof(string), clsA, clsA, archA, archA, 2, 2, true, true, unitA, unitA, stateA, stateA, null, null, true, true, ctrlA, ctrlA, false, true),
            "FastCharGenAndLevelUp.AreClassTooltipIdentitiesEqual distinguishes identical vs changed class tooltips");

        Check(FastCharGenAndLevelUp.ShouldDeferImmediateHoverTooltip(true, true, true) &&
              !FastCharGenAndLevelUp.ShouldDeferImmediateHoverTooltip(true, true, false) &&
              !FastCharGenAndLevelUp.ShouldDeferImmediateHoverTooltip(false, true, true) &&
              !FastCharGenAndLevelUp.ShouldDeferImmediateHoverTooltip(true, false, true),
            "FastCharGenAndLevelUp defers immediate hover tooltips only while actively wheel-scrolling");

        Check(FastCharGenAndLevelUp.ShouldSkipInfoSectionRebuild(true, true, true, false) &&
              FastCharGenAndLevelUp.ShouldSkipInfoSectionRebuild(true, true, false, true) &&
              !FastCharGenAndLevelUp.ShouldSkipInfoSectionRebuild(true, true, false, false) &&
              !FastCharGenAndLevelUp.ShouldSkipInfoSectionRebuild(false, true, true, true) &&
              !FastCharGenAndLevelUp.ShouldSkipInfoSectionRebuild(true, false, true, true),
            "FastCharGenAndLevelUp skips redundant InfoSectionVM.SetTemplate double builds");

        string uiDllPath = Path.Combine(Path.GetDirectoryName(gamePath), "Owlcat.Runtime.UI.dll");
        string unirxDllPath = Path.Combine(Path.GetDirectoryName(gamePath), "Owlcat.Runtime.UniRx.dll");
        Check(File.Exists(uiDllPath), "Owlcat.Runtime.UI.dll is available for VirtualList checks");
        Check(File.Exists(unirxDllPath), "Owlcat.Runtime.UniRx.dll is available for DelayedInvoker checks");
        using (var uiMod = ModuleDefMD.Load(uiDllPath))
        {
            TypeDef sbProv = uiMod.Find("Owlcat.Runtime.UI.VirtualListSystem.ScrollBarScrollProvider", false);
            TypeDef dragTracker = uiMod.Find("Owlcat.Runtime.UI.VirtualListSystem.DragTracker", false);
            TypeDef vlScroll = uiMod.Find("Owlcat.Runtime.UI.VirtualListSystem.VirtualListScroll", false);
            TypeDef vlElement = uiMod.Find("Owlcat.Runtime.UI.VirtualListSystem.VirtualListElement", false);
            TypeDef vlWalker = uiMod.Find("Owlcat.Runtime.UI.VirtualListSystem.VirtualListElementsWalker", false);
            TypeDef vlEngineIface = uiMod.Find("Owlcat.Runtime.UI.VirtualListSystem.IVirtualListLayoutEngine", false);
            TypeDef vlPadding = uiMod.Find("Owlcat.Runtime.UI.VirtualListSystem.VirtualListLayoutPadding", false);
            TypeDef vlExt = uiMod.Find("Owlcat.Runtime.UI.VirtualListSystem.VirtualListLayoutSettingsExtensions", false);
            TypeDef scrollHandler = uiMod.Find("Owlcat.Runtime.UI.VirtualListSystem.ScrollHandler", false);
            TypeDef hasVm = uiMod.Find("Owlcat.Runtime.UI.MVVM.IHasViewModel", false);

            Check(sbProv?.Methods.Any(m => m.Name.String == "ScrollUpdated" && m.MethodSig?.Params.Count == 0) == true &&
                  sbProv?.Fields.Any(f => f.Name.String == "m_ScrollValueUpdated") == true &&
                  sbProv?.Fields.Any(f => f.Name.String == "m_ScrollbarDragTracker") == true &&
                  dragTracker?.Fields.Any(f => f.Name.String == "m_IsDragged") == true &&
                  vlScroll?.Methods.Any(m => m.Name.String == "UpdateScrollValue" && m.MethodSig?.Params.Count == 0) == true &&
                  vlScroll?.Methods.Any(m => m.Name.String == "SetContentPosition" && m.MethodSig?.Params.Count == 1) == true &&
                  vlScroll?.Fields.Any(f => f.Name.String == "m_ScrollProviders") == true &&
                  vlScroll?.Fields.Any(f => f.Name.String == "m_Content") == true &&
                  vlScroll?.Fields.Any(f => f.Name.String == "m_Settings") == true &&
                  vlElement?.Methods.Any(m => m.Name.String == "UpdateViewRectTransform" && m.MethodSig?.Params.Count == 0) == true &&
                  vlElement?.Methods.Any(m => m.Name.String == "DetachView" && m.MethodSig?.Params.Count == 0) == true &&
                  vlWalker?.Methods.Any(m => m.Name.String == "UpdateUsually" && m.MethodSig?.Params.Count == 0) == true &&
                  vlWalker?.Fields.Any(f => f.Name.String == "m_Buffer") == true &&
                  vlWalker?.Fields.Any(f => f.Name.String == "m_LayoutEngine") == true &&
                  vlEngineIface?.Methods.Any(m => m.Name.String == "IsInFieldOfView" && m.MethodSig?.Params.Count == 1) == true &&
                  vlPadding?.Fields.Any(f => f.Name.String == "Left") == true &&
                  vlPadding?.Fields.Any(f => f.Name.String == "Right") == true &&
                  vlPadding?.Fields.Any(f => f.Name.String == "Top") == true &&
                  vlPadding?.Fields.Any(f => f.Name.String == "Bottom") == true &&
                  vlExt?.Methods.Any(m => m.Name.String == "GetVector2FromFloat" && m.MethodSig?.Params.Count == 2) == true &&
                  scrollHandler?.Methods.Any(m => m.Name.String == "OnScroll" && m.MethodSig?.Params.Count == 1) == true &&
                  hasVm?.Methods.Any(m => m.Name.String == "GetViewModel" && m.MethodSig?.Params.Count == 0) == true,
                "dnlib confirms VirtualList, ScrollHandler, and IHasViewModel targets");
        }
        using (var unirxMod = ModuleDefMD.Load(unirxDllPath))
        {
            TypeDef delayedInvoker = unirxMod.Find("Owlcat.Runtime.UniRx.DelayedInvoker", false);
            Check(delayedInvoker?.Methods.Any(m => m.Name.String == "InvokeInTime" && m.MethodSig?.Params.Count == 3) == true,
                "dnlib confirms DelayedInvoker.InvokeInTime(Action, float, bool) target");
        }
        using (var gameMod = ModuleDefMD.Load(gamePath))
        {
            TypeDef scrollRectExt = gameMod.Find("Kingmaker.UI.Common.ScrollRectExtended", false);
            TypeDef classView = gameMod.Find("Kingmaker.UI.MVVM._PCView.CharGen.Phases.Class.CharGenClassSelectorItemPCView", false);
            TypeDef classItemVm = gameMod.Find("Kingmaker.UI.MVVM._VM.CharGen.Phases.Class.CharGenClassSelectorItemVM", false);
            TypeDef featureView = gameMod.Find("Kingmaker.UI.MVVM._PCView.CharGen.Phases.FeatureSelector.CharGenFeatureSelectorItemPCView", false);
            TypeDef featureItemVm = gameMod.Find("Kingmaker.UI.MVVM._VM.CharGen.Phases.FeatureSelector.CharGenFeatureSelectorItemVM", false);
            TypeDef spellView = gameMod.Find("Kingmaker.UI.MVVM._PCView.CharGen.Phases.Spells.CharGenSpellSelectorItemPCView", false);
            TypeDef spellItemVm = gameMod.Find("Kingmaker.UI.MVVM._VM.CharGen.Phases.Spells.CharGenSpellSelectorItemVM", false);
            TypeDef raceView = gameMod.Find("Kingmaker.UI.MVVM._PCView.CharGen.Phases.Race.CharGenRaceSelectorItemPCView", false);
            TypeDef raceItemVm = gameMod.Find("Kingmaker.UI.MVVM._VM.CharGen.Phases.Race.CharGenRaceSelectorItemVM", false);
            TypeDef infoSectionVm = gameMod.Find("Kingmaker.UI.MVVM._VM.InfoWindow.InfoSectionVM", false);
            TypeDef infoBaseVm = gameMod.Find("Kingmaker.UI.MVVM._VM.InfoWindow.InfoBaseVM", false);
            TypeDef classPhaseView = gameMod.Find("Kingmaker.UI.MVVM._PCView.CharGen.Phases.Class.CharGenClassPhaseDetailedPCView", false);
            TypeDef featurePhaseView = gameMod.Find("Kingmaker.UI.MVVM._PCView.CharGen.Phases.FeatureSelector.CharGenFeatureSelectorPhaseDetailedPCView", false);
            TypeDef racePhaseView = gameMod.Find("Kingmaker.UI.MVVM._PCView.CharGen.Phases.Race.CharGenRacePhaseDetailedPCView", false);
            TypeDef tooltipLevelUp = gameMod.Find("Kingmaker.UI.MVVM._VM.Tooltip.Templates.TooltipTemplateLevelUp", false);
            TypeDef levelUpInfo = gameMod.Find("Kingmaker.UI.MVVM._VM.Tooltip.Templates.LevelUpInformation", false);
            TypeDef classInfo = gameMod.Find("Kingmaker.UI.MVVM._VM.Tooltip.Templates.ClassInformation", false);
            TypeDef classBuildInfo = gameMod.Find("Kingmaker.UI.MVVM._VM.Tooltip.Templates.ClassBuildInformation", false);

            Check(scrollRectExt?.Methods.Any(m => m.Name.String == "OnScroll" && m.MethodSig?.Params.Count == 1) == true &&
                  classView?.Methods.Any(m => m.Name.String == "OnPointerEnter" && m.MethodSig?.Params.Count == 1) == true &&
                  classView?.Methods.Any(m => m.Name.String == "OnPointerExit" && m.MethodSig?.Params.Count == 1) == true &&
                  classView?.Fields.Any(f => f.Name.String == "m_PointerIsHover") == true &&
                  classView?.Fields.Any(f => f.Name.String == "m_TooltipDelay") == true &&
                  classItemVm?.Methods.Any(m => m.Name.String == "UpdateTooltipTemplate" && m.MethodSig?.Params.Count == 0) == true &&
                  featureView?.Methods.Any(m => m.Name.String == "OnPointerEnter" && m.MethodSig?.Params.Count == 1) == true &&
                  featureItemVm?.Methods.Any(m => m.Name.String == "TryShowTooltip" && m.MethodSig?.Params.Count == 0) == true &&
                  spellView?.Methods.Any(m => m.Name.String == "OnPointerEnter" && m.MethodSig?.Params.Count == 1) == true &&
                  spellItemVm?.Methods.Any(m => m.Name.String == "TryShowTooltip" && m.MethodSig?.Params.Count == 0) == true &&
                  raceView?.Methods.Any(m => m.Name.String == "OnPointerEnter" && m.MethodSig?.Params.Count == 1) == true &&
                  raceItemVm?.Methods.Any(m => m.Name.String == "TryShowTooltip" && m.MethodSig?.Params.Count == 0) == true &&
                  classPhaseView?.Methods.Any(m => m.Name.String == "OnPointerExit" && m.MethodSig?.Params.Count == 1) == true &&
                  featurePhaseView?.Methods.Any(m => m.Name.String == "OnPointerExit" && m.MethodSig?.Params.Count == 1) == true &&
                  racePhaseView?.Methods.Any(m => m.Name.String == "OnPointerExit" && m.MethodSig?.Params.Count == 1) == true &&
                  infoSectionVm?.Methods.Any(m => m.Name.String == "SetTemplate" && m.MethodSig?.Params.Count == 1) == true &&
                  infoSectionVm?.Fields.Any(f => f.Name.String == "m_TooltipTemplate") == true &&
                  infoSectionVm?.Methods.Any(m => m.Name.String == "get_InfoVM") == true &&
                  infoBaseVm?.Methods.Any(m => m.Name.String == "get_MainTemplate") == true &&
                  tooltipLevelUp?.Fields.Any(f => f.Name.String == "LevelupInfo") == true &&
                  levelUpInfo?.Fields.Any(f => f.Name.String == "Unit") == true &&
                  levelUpInfo?.Fields.Any(f => f.Name.String == "LevelUpState") == true &&
                  levelUpInfo?.Fields.Any(f => f.Name.String == "ParentFeatureSelection") == true &&
                  classInfo?.Fields.Any(f => f.Name.String == "Class") == true &&
                  classInfo?.Fields.Any(f => f.Name.String == "Archetype") == true &&
                  classInfo?.Fields.Any(f => f.Name.String == "ClassLevel") == true &&
                  classInfo?.Fields.Any(f => f.Name.String == "PrerequisitesDone") == true &&
                  classBuildInfo?.Fields.Any(f => f.Name.String == "LevelUpController") == true &&
                  classBuildInfo?.Fields.Any(f => f.Name.String == "ShowAutoLevelup") == true,
                "dnlib confirms CharGen hover tooltip debounce, phase OnPointerExit, and InfoSectionVM semantic dedup targets");
        }

        Type sbProvType = HarmonyLib.AccessTools.TypeByName("Owlcat.Runtime.UI.VirtualListSystem.ScrollBarScrollProvider")
            ?? Type.GetType("Owlcat.Runtime.UI.VirtualListSystem.ScrollBarScrollProvider, Owlcat.Runtime.UI", false);
        Type vlScrollType = HarmonyLib.AccessTools.TypeByName("Owlcat.Runtime.UI.VirtualListSystem.VirtualListScroll")
            ?? Type.GetType("Owlcat.Runtime.UI.VirtualListSystem.VirtualListScroll, Owlcat.Runtime.UI", false);
        Type vlElementType = HarmonyLib.AccessTools.TypeByName("Owlcat.Runtime.UI.VirtualListSystem.VirtualListElement")
            ?? Type.GetType("Owlcat.Runtime.UI.VirtualListSystem.VirtualListElement, Owlcat.Runtime.UI", false);
        Type vlWalkerType = HarmonyLib.AccessTools.TypeByName("Owlcat.Runtime.UI.VirtualListSystem.VirtualListElementsWalker")
            ?? Type.GetType("Owlcat.Runtime.UI.VirtualListSystem.VirtualListElementsWalker, Owlcat.Runtime.UI", false);
        Type scrollHandlerRtType = HarmonyLib.AccessTools.TypeByName("Owlcat.Runtime.UI.VirtualListSystem.ScrollHandler")
            ?? Type.GetType("Owlcat.Runtime.UI.VirtualListSystem.ScrollHandler, Owlcat.Runtime.UI", false);
        Type scrollRectExtRtType = HarmonyLib.AccessTools.TypeByName("Kingmaker.UI.Common.ScrollRectExtended");
        Type classViewRtType = HarmonyLib.AccessTools.TypeByName("Kingmaker.UI.MVVM._PCView.CharGen.Phases.Class.CharGenClassSelectorItemPCView");
        Type featureViewRtType = HarmonyLib.AccessTools.TypeByName("Kingmaker.UI.MVVM._PCView.CharGen.Phases.FeatureSelector.CharGenFeatureSelectorItemPCView");
        Type spellViewRtType = HarmonyLib.AccessTools.TypeByName("Kingmaker.UI.MVVM._PCView.CharGen.Phases.Spells.CharGenSpellSelectorItemPCView");
        Type raceViewRtType = HarmonyLib.AccessTools.TypeByName("Kingmaker.UI.MVVM._PCView.CharGen.Phases.Race.CharGenRaceSelectorItemPCView");
        Type classPhaseRtType = HarmonyLib.AccessTools.TypeByName("Kingmaker.UI.MVVM._PCView.CharGen.Phases.Class.CharGenClassPhaseDetailedPCView");
        Type featurePhaseRtType = HarmonyLib.AccessTools.TypeByName("Kingmaker.UI.MVVM._PCView.CharGen.Phases.FeatureSelector.CharGenFeatureSelectorPhaseDetailedPCView");
        Type racePhaseRtType = HarmonyLib.AccessTools.TypeByName("Kingmaker.UI.MVVM._PCView.CharGen.Phases.Race.CharGenRacePhaseDetailedPCView");
        Type infoSectionRtType = HarmonyLib.AccessTools.TypeByName("Kingmaker.UI.MVVM._VM.InfoWindow.InfoSectionVM");

        var scrollUpdatedMethod = HarmonyLib.AccessTools.DeclaredMethod(sbProvType, "ScrollUpdated", Type.EmptyTypes);
        var updateScrollValueMethod = HarmonyLib.AccessTools.DeclaredMethod(vlScrollType, "UpdateScrollValue", Type.EmptyTypes);
        var setContentPositionMethod = HarmonyLib.AccessTools.DeclaredMethod(vlScrollType, "SetContentPosition", new[] { typeof(float) });
        var updateViewRectMethod = HarmonyLib.AccessTools.DeclaredMethod(vlElementType, "UpdateViewRectTransform", Type.EmptyTypes);
        var updateUsuallyMethod = HarmonyLib.AccessTools.DeclaredMethod(vlWalkerType, "UpdateUsually", Type.EmptyTypes);
        var shOnScrollMethod = scrollHandlerRtType?.GetMethods(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.DeclaredOnly).FirstOrDefault(m => m.Name == "OnScroll" && m.GetParameters().Length == 1);
        var srOnScrollMethod = scrollRectExtRtType?.GetMethods(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.DeclaredOnly).FirstOrDefault(m => m.Name == "OnScroll" && m.GetParameters().Length == 1);
        var clsEnterMethod = classViewRtType?.GetMethods(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly).FirstOrDefault(m => m.Name == "OnPointerEnter" && m.GetParameters().Length == 1);
        var clsExitMethod = classViewRtType?.GetMethods(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly).FirstOrDefault(m => m.Name == "OnPointerExit" && m.GetParameters().Length == 1);
        var detachViewMethod = HarmonyLib.AccessTools.DeclaredMethod(vlElementType, "DetachView", Type.EmptyTypes);
        var featEnterMethod = featureViewRtType?.GetMethods(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.DeclaredOnly).FirstOrDefault(m => m.Name == "OnPointerEnter" && m.GetParameters().Length == 1);
        var spellEnterMethod = spellViewRtType?.GetMethods(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.DeclaredOnly).FirstOrDefault(m => m.Name == "OnPointerEnter" && m.GetParameters().Length == 1);
        var raceEnterMethod = raceViewRtType?.GetMethods(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.DeclaredOnly).FirstOrDefault(m => m.Name == "OnPointerEnter" && m.GetParameters().Length == 1);
        var classPhaseExitMethod = classPhaseRtType?.GetMethods(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly).FirstOrDefault(m => m.Name == "OnPointerExit" && m.GetParameters().Length == 1);
        var featurePhaseExitMethod = featurePhaseRtType?.GetMethods(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly).FirstOrDefault(m => m.Name == "OnPointerExit" && m.GetParameters().Length == 1);
        var racePhaseExitMethod = racePhaseRtType?.GetMethods(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly).FirstOrDefault(m => m.Name == "OnPointerExit" && m.GetParameters().Length == 1);
        var setTemplateMethod = infoSectionRtType?.GetMethods(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.DeclaredOnly).FirstOrDefault(m => m.Name == "SetTemplate" && m.GetParameters().Length == 1);

        bool charGenInstalled = FastCharGenAndLevelUp.Initialize(null, true);
        if (!charGenInstalled) Console.Error.WriteLine("FastCharGenAndLevelUp.Initialize failed: " + FastCharGenAndLevelUp.LastError);
        Check(charGenInstalled, "FastCharGenAndLevelUp installs offline against Assembly-CSharp");
        try
        {
            Check(FastCharGenAndLevelUp.HasPatch && FastCharGenAndLevelUp.Enabled &&
                  FastCharGenAndLevelUp.VirtualListPatched && FastCharGenAndLevelUp.HoverTooltipPatched &&
                  FastCharGenAndLevelUp.InfoSectionDedupPatched && FastCharGenAndLevelUp.Faults == 0 &&
                  HarmonyLib.Harmony.GetPatchInfo(scrollUpdatedMethod)?.Prefixes.Any(p => p.owner == FastCharGenAndLevelUp.Owner) == true &&
                  HarmonyLib.Harmony.GetPatchInfo(updateScrollValueMethod)?.Prefixes.Any(p => p.owner == FastCharGenAndLevelUp.Owner) == true &&
                  HarmonyLib.Harmony.GetPatchInfo(setContentPositionMethod)?.Prefixes.Any(p => p.owner == FastCharGenAndLevelUp.Owner) == true &&
                  HarmonyLib.Harmony.GetPatchInfo(updateViewRectMethod)?.Prefixes.Any(p => p.owner == FastCharGenAndLevelUp.Owner) == true &&
                  HarmonyLib.Harmony.GetPatchInfo(updateUsuallyMethod)?.Prefixes.Any(p => p.owner == FastCharGenAndLevelUp.Owner) == true &&
                  HarmonyLib.Harmony.GetPatchInfo(shOnScrollMethod)?.Prefixes.Any(p => p.owner == FastCharGenAndLevelUp.Owner) == true &&
                  HarmonyLib.Harmony.GetPatchInfo(srOnScrollMethod)?.Prefixes.Any(p => p.owner == FastCharGenAndLevelUp.Owner) == true &&
                  HarmonyLib.Harmony.GetPatchInfo(clsEnterMethod)?.Prefixes.Any(p => p.owner == FastCharGenAndLevelUp.Owner) == true &&
                  HarmonyLib.Harmony.GetPatchInfo(clsExitMethod)?.Postfixes.Any(p => p.owner == FastCharGenAndLevelUp.Owner) == true &&
                  HarmonyLib.Harmony.GetPatchInfo(detachViewMethod)?.Postfixes.Any(p => p.owner == FastCharGenAndLevelUp.Owner) == true &&
                  HarmonyLib.Harmony.GetPatchInfo(featEnterMethod)?.Prefixes.Any(p => p.owner == FastCharGenAndLevelUp.Owner) == true &&
                  HarmonyLib.Harmony.GetPatchInfo(spellEnterMethod)?.Prefixes.Any(p => p.owner == FastCharGenAndLevelUp.Owner) == true &&
                  HarmonyLib.Harmony.GetPatchInfo(raceEnterMethod)?.Prefixes.Any(p => p.owner == FastCharGenAndLevelUp.Owner) == true &&
                  HarmonyLib.Harmony.GetPatchInfo(classPhaseExitMethod)?.Prefixes.Any(p => p.owner == FastCharGenAndLevelUp.Owner) == true &&
                  HarmonyLib.Harmony.GetPatchInfo(featurePhaseExitMethod)?.Prefixes.Any(p => p.owner == FastCharGenAndLevelUp.Owner) == true &&
                  HarmonyLib.Harmony.GetPatchInfo(racePhaseExitMethod)?.Prefixes.Any(p => p.owner == FastCharGenAndLevelUp.Owner) == true &&
                  HarmonyLib.Harmony.GetPatchInfo(setTemplateMethod)?.Prefixes.Any(p => p.owner == FastCharGenAndLevelUp.Owner) == true,
                "FastCharGenAndLevelUp Harmony patches (VirtualList, UpdateUsually, HoverDebounce, PhaseExit, InfoDedup) attach cleanly");
            FastCharGenAndLevelUp.Configure(false);
            Check(!FastCharGenAndLevelUp.Enabled, "FastCharGenAndLevelUp Configure(false) disables runtime optimization");
            FastCharGenAndLevelUp.Toggle(false);
            Check(!FastCharGenAndLevelUp.RuntimeOn, "FastCharGenAndLevelUp Toggle(false) disables runtime gate");
            FastCharGenAndLevelUp.Toggle(true);
        }
        finally { FastCharGenAndLevelUp.Unload(); }
        Check(!FastCharGenAndLevelUp.HasPatch && !FastCharGenAndLevelUp.VirtualListPatched &&
              !FastCharGenAndLevelUp.HoverTooltipPatched && !FastCharGenAndLevelUp.InfoSectionDedupPatched &&
              HarmonyLib.Harmony.GetPatchInfo(scrollUpdatedMethod)?.Owners.Contains(FastCharGenAndLevelUp.Owner) != true &&
              HarmonyLib.Harmony.GetPatchInfo(updateScrollValueMethod)?.Owners.Contains(FastCharGenAndLevelUp.Owner) != true &&
              HarmonyLib.Harmony.GetPatchInfo(setContentPositionMethod)?.Owners.Contains(FastCharGenAndLevelUp.Owner) != true &&
              HarmonyLib.Harmony.GetPatchInfo(updateViewRectMethod)?.Owners.Contains(FastCharGenAndLevelUp.Owner) != true &&
              HarmonyLib.Harmony.GetPatchInfo(updateUsuallyMethod)?.Owners.Contains(FastCharGenAndLevelUp.Owner) != true &&
              HarmonyLib.Harmony.GetPatchInfo(shOnScrollMethod)?.Owners.Contains(FastCharGenAndLevelUp.Owner) != true &&
              HarmonyLib.Harmony.GetPatchInfo(srOnScrollMethod)?.Owners.Contains(FastCharGenAndLevelUp.Owner) != true &&
              HarmonyLib.Harmony.GetPatchInfo(clsEnterMethod)?.Owners.Contains(FastCharGenAndLevelUp.Owner) != true &&
              HarmonyLib.Harmony.GetPatchInfo(clsExitMethod)?.Owners.Contains(FastCharGenAndLevelUp.Owner) != true &&
              HarmonyLib.Harmony.GetPatchInfo(detachViewMethod)?.Owners.Contains(FastCharGenAndLevelUp.Owner) != true &&
              HarmonyLib.Harmony.GetPatchInfo(featEnterMethod)?.Owners.Contains(FastCharGenAndLevelUp.Owner) != true &&
              HarmonyLib.Harmony.GetPatchInfo(spellEnterMethod)?.Owners.Contains(FastCharGenAndLevelUp.Owner) != true &&
              HarmonyLib.Harmony.GetPatchInfo(raceEnterMethod)?.Owners.Contains(FastCharGenAndLevelUp.Owner) != true &&
              HarmonyLib.Harmony.GetPatchInfo(classPhaseExitMethod)?.Owners.Contains(FastCharGenAndLevelUp.Owner) != true &&
              HarmonyLib.Harmony.GetPatchInfo(featurePhaseExitMethod)?.Owners.Contains(FastCharGenAndLevelUp.Owner) != true &&
              HarmonyLib.Harmony.GetPatchInfo(racePhaseExitMethod)?.Owners.Contains(FastCharGenAndLevelUp.Owner) != true &&
              HarmonyLib.Harmony.GetPatchInfo(setTemplateMethod)?.Owners.Contains(FastCharGenAndLevelUp.Owner) != true,
            "FastCharGenAndLevelUp.Unload removes all Harmony patches cleanly");
        FastCharGenAndLevelUp.Configure(false);

        Check(new Configuration().FastCharGenAndLevelUp, "Configuration.FastCharGenAndLevelUp defaults to true");
        var cfgCharGenOnly = CreateAllLoadFlagsOff(); cfgCharGenOnly.FastCharGenAndLevelUp = true;
        Check(PerformanceImprove.Main.AnyLoadFeatureEnabled(cfgCharGenOnly), "FastCharGenAndLevelUp alone activates LoadCleanup slot");
    }

    private static void RunFastBlueprintLoadingChecks(string gamePath)
    {
        Check(FastBlueprintLoading.ShouldUseInMemoryPack(true, true, 16000, 240_000_000L) &&
              FastBlueprintLoading.ShouldUseInMemoryPack(true, true, 32422, FastBlueprintLoading.MaxPackBytes) &&
              !FastBlueprintLoading.ShouldUseInMemoryPack(false, true, 32422, 240_000_000L) &&
              !FastBlueprintLoading.ShouldUseInMemoryPack(true, false, 32422, 240_000_000L) &&
              !FastBlueprintLoading.ShouldUseInMemoryPack(true, true, 15999, 240_000_000L) &&
              !FastBlueprintLoading.ShouldUseInMemoryPack(true, true, 32422, 0L) &&
              !FastBlueprintLoading.ShouldUseInMemoryPack(true, true, 32422, FastBlueprintLoading.MaxPackBytes + 1L),
            "FastBlueprintLoading enforces >= 16 GB RAM and bounded pack size for read-only mapping");

        var pubObj = FastBlueprintLoading.CreateCompiledFactory(typeof(DummyPublicCtorObj))() as DummyPublicCtorObj;
        var privObj = FastBlueprintLoading.CreateCompiledFactory(typeof(DummyPrivateCtorObj))() as DummyPrivateCtorObj;
        object boxedVal = FastBlueprintLoading.CreateCompiledFactory(typeof(DummyStructObj))();
        Check(pubObj != null && pubObj.Value == 42 &&
              privObj != null &&
              boxedVal is DummyStructObj ds && ds.X == 0,
            "FastBlueprintLoading.CreateCompiledFactory instantiates public-ctor, private-ctor, and struct types cleanly");

        Check(FastBlueprintLoading.IsEncyclopediaTagCandidate(
                  typeof(DescriptionTools),
                  typeof(DescriptionTools).GetMethod("TagEncyclopediaEntries", new[] { typeof(string) })) &&
              !FastBlueprintLoading.IsEncyclopediaTagCandidate(
                  typeof(SurrogateTagTools),
                  typeof(SurrogateTagTools).GetMethod("TagEncyclopediaEntries", new[] { typeof(string) })) &&
              !FastBlueprintLoading.IsEncyclopediaTagCandidate(
                  typeof(DescriptionTools),
                  typeof(DescriptionTools).GetMethod("TagEncyclopediaEntries", new[] { typeof(string), typeof(int) })) &&
              !FastBlueprintLoading.IsEncyclopediaTagCandidate(
                  typeof(DescriptionTools),
                  typeof(DescriptionTools).GetMethod("InstanceMethod", new[] { typeof(string) })),
            "FastBlueprintLoading identifies exact static TagEncyclopediaEntries(string) mod candidates");

        using (var mod = ModuleDefMD.Load(gamePath))
        {
            TypeDef rbsType = mod.Find("Kingmaker.Blueprints.JsonSystem.BinaryFormat.ReflectionBasedSerializer", false);
            TypeDef psType = mod.Find("Kingmaker.Blueprints.JsonSystem.BinaryFormat.PrimitiveSerializer", false);
            TypeDef cacheType = mod.Find("Kingmaker.Blueprints.JsonSystem.BlueprintsCache", false);
            TypeDef cacheEntryType = cacheType?.NestedTypes.FirstOrDefault(t => t.Name.String == "BlueprintCacheEntry");
            TypeDef menuType = mod.Find("Kingmaker.MainMenu", false);

            Check(rbsType?.Methods.Any(m => m.Name.String == "CreateObject" && m.MethodSig?.Params.Count == 1) == true &&
                  psType?.Methods.Any(m => m.Name.String == "BlueprintReference" && m.MethodSig?.Params.Count == 2) == true &&
                  psType?.Methods.Any(m => m.Name.String == "ReadType" && m.MethodSig?.Params.Count == 0) == true &&
                  psType?.Fields.Any(f => f.Name.String == "m_Reader") == true &&
                  psType?.Fields.Any(f => f.Name.String == "m_GuidBuffer") == true &&
                  cacheType?.Methods.Any(m => m.Name.String == "Init" && m.MethodSig?.Params.Count == 0) == true &&
                  cacheType?.Methods.Any(m => m.Name.String == "Load" && m.MethodSig?.Params.Count == 1) == true &&
                  cacheType?.Methods.Any(m => m.Name.String == "AddCachedBlueprint" && m.MethodSig?.Params.Count == 2) == true &&
                  cacheType?.Methods.Any(m => m.Name.String == "RemoveCachedBlueprint" && m.MethodSig?.Params.Count == 1) == true &&
                  cacheType?.Fields.Any(f => f.Name.String == "m_Lock") == true &&
                  cacheType?.Fields.Any(f => f.Name.String == "m_LoadedBlueprints") == true &&
                  cacheEntryType?.Fields.Any(f => f.Name.String == "Offset") == true &&
                  cacheEntryType?.Fields.Any(f => f.Name.String == "Blueprint") == true &&
                  menuType?.Methods.Any(m => m.Name.String == "Start" && m.MethodSig?.Params.Count == 0) == true,
                "dnlib confirms ReflectionBasedSerializer, PrimitiveSerializer, BlueprintsCache, BlueprintCacheEntry, and MainMenu targets");
        }

        bool bpInstalled = FastBlueprintLoading.Initialize(null, true);
        if (!bpInstalled) Console.Error.WriteLine("FastBlueprintLoading.Initialize failed: " + FastBlueprintLoading.LastError);
        Check(bpInstalled, "FastBlueprintLoading installs offline against Assembly-CSharp");
        try
        {
            Check(FastBlueprintLoading.HasPatch && FastBlueprintLoading.Enabled && FastBlueprintLoading.Faults == 0,
                "FastBlueprintLoading Harmony patches attach cleanly");

            var fakeCache = new Kingmaker.Blueprints.JsonSystem.BlueprintsCache();
            var existingBp = new FakeFeatureBp();
            var guid1 = BlueprintGuid.NewGuid();
            var guid2 = BlueprintGuid.NewGuid();
            FastBlueprintLoading.SetLoadedEntry(fakeCache, guid1, 123u, existingBp);
            FastBlueprintLoading.SetLoadedEntry(fakeCache, guid2, 456u, null);
            Check(FastBlueprintLoading.TryGetLoadedEntry(fakeCache, guid1, out uint off1, out SimpleBlueprint bp1) &&
                  off1 == 123u &&
                  ReferenceEquals(bp1, existingBp),
                "FastBlueprintLoading.TryGetLoadedEntry returns pre-loaded singleton blueprint without duplicating it");
            Check(FastBlueprintLoading.TryGetLoadedEntry(fakeCache, guid2, out uint off2, out SimpleBlueprint bp2) &&
                  off2 == 456u &&
                  bp2 == null &&
                  !FastBlueprintLoading.TryGetLoadedEntry(fakeCache, BlueprintGuid.NewGuid(), out _, out _),
                "FastBlueprintLoading.TryGetLoadedEntry distinguishes unloaded offset entries and missing GUIDs");

            FastBlueprintLoading.Configure(false);
            Check(!FastBlueprintLoading.Enabled, "FastBlueprintLoading Configure(false) disables optimization");
            FastBlueprintLoading.Toggle(false);
            Check(!FastBlueprintLoading.RuntimeOn, "FastBlueprintLoading Toggle(false) turns off runtime gate");
            FastBlueprintLoading.Toggle(true);
        }
        finally { FastBlueprintLoading.Unload(); }
        Check(!FastBlueprintLoading.HasPatch, "FastBlueprintLoading.Unload removes Harmony patches");
        FastBlueprintLoading.Configure(false);

        Check(new Configuration().FastBlueprintLoading, "Configuration.FastBlueprintLoading defaults to true");
        var cfgBpOnly = CreateAllLoadFlagsOff(); cfgBpOnly.FastBlueprintLoading = true;
        Check(PerformanceImprove.Main.AnyLoadFeatureEnabled(cfgBpOnly), "FastBlueprintLoading alone activates LoadCleanup slot");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void InvokeGcCollectForTest() => GC.Collect();

    private static void RunSaveGcAndDistantProbeChecks(string gamePath)
    {
        Check(SaveGcSkip.ShouldSkipSaveGc(true, true, true),
            "SaveGcSkip skips GC.Collect only when enabled, runtime on, and inside SaveRoutine tick");
        Check(!SaveGcSkip.ShouldSkipSaveGc(false, true, true) &&
              !SaveGcSkip.ShouldSkipSaveGc(true, false, true) &&
              !SaveGcSkip.ShouldSkipSaveGc(true, true, false),
            "SaveGcSkip never skips GC.Collect outside active enabled save tick");

        bool[] mask1 = FastReflectionBake.SelectNearProbeIndices(
            new[] { 4000f, 100f, 5000f, float.PositiveInfinity, 900f },
            60f * 60f,
            2);
        Check(mask1.SequenceEqual(new[] { false, true, false, false, true }),
            "FastReflectionBake selects probes within radius and ignores infinite non-realtime probes");

        bool[] mask2 = FastReflectionBake.SelectNearProbeIndices(
            new[] { 10000f, 5000f, 9000f, 6000f },
            60f * 60f,
            2);
        Check(mask2.SequenceEqual(new[] { false, true, false, true }),
            "FastReflectionBake guarantees nearest minCount probes even when all are beyond radius");

        using (var mod = ModuleDefMD.Load(gamePath))
        {
            TypeDef saveMgrType = mod.Find("Kingmaker.EntitySystem.Persistence.SaveManager", false);
            TypeDef saveRoutineType = saveMgrType?.NestedTypes.FirstOrDefault(t => t.Name.String.StartsWith("<SaveRoutine>"));
            MethodDef moveNext = saveRoutineType?.Methods.FirstOrDefault(m => m.Name.String == "MoveNext");
            int gcCalls = moveNext?.Body?.Instructions.Count(i =>
                i.OpCode.Code == Code.Call && i.Operand is IMethod m && m.FullName == "System.Void System.GC::Collect()") ?? 0;
            Check(gcCalls == 1, "dnlib confirms SaveRoutine.MoveNext has exactly one GC.Collect() call");

            TypeDef loadingType = mod.Find("Kingmaker.EntitySystem.Persistence.LoadingProcess", false);
            Check(loadingType?.Methods.Any(m => m.Name.String == "TickLoading" && m.MethodSig?.Params.Count == 0) == true &&
                  loadingType?.Fields.Any(f => f.Name.String == "m_CurrentLoadingProcess") == true,
                "dnlib confirms LoadingProcess.TickLoading and m_CurrentLoadingProcess targets");

            TypeDef lightType = mod.Find("Kingmaker.Visual.DayNightCycle.LightController", false);
            TypeDef bakingProbeType = lightType?.NestedTypes.FirstOrDefault(t => t.Name.String == "BakingProbe");
            Check(lightType?.Methods.Any(m => m.Name.String == "get_IsProbeBaking") == true &&
                  bakingProbeType?.Fields.Any(f => f.Name.String == "m_Probe") == true,
                "dnlib confirms LightController.get_IsProbeBaking and BakingProbe.m_Probe");
        }

        var gcCollectMethod = HarmonyLib.AccessTools.Method(typeof(GC), nameof(GC.Collect), Type.EmptyTypes);
        var loadingTickMethod = HarmonyLib.AccessTools.Method(
            HarmonyLib.AccessTools.TypeByName("Kingmaker.EntitySystem.Persistence.LoadingProcess"),
            "TickLoading",
            Type.EmptyTypes);
        bool saveGcInstalled = SaveGcSkip.Initialize(null, true);
        if (!saveGcInstalled) Console.Error.WriteLine("SaveGcSkip.Initialize failed: " + SaveGcSkip.LastError);
        Check(saveGcInstalled, "SaveGcSkip installs offline against Assembly-CSharp");
        try
        {
            var gcPatches = HarmonyLib.Harmony.GetPatchInfo(gcCollectMethod);
            var tickPatches = HarmonyLib.Harmony.GetPatchInfo(loadingTickMethod);
            Check(SaveGcSkip.HasPatch && SaveGcSkip.Enabled && SaveGcSkip.IteratorType != null &&
                  gcPatches?.Prefixes.Any(p => p.owner == SaveGcSkip.Owner) == true &&
                  tickPatches?.Prefixes.Any(p => p.owner == SaveGcSkip.Owner) == true,
                "SaveGcSkip Harmony hooks attach cleanly to TickLoading and GC.Collect");
            Check(SaveGcSkip.IsSaveRoutineProcess(SaveGcSkip.IteratorType) && !SaveGcSkip.IsSaveRoutineProcess(typeof(string)),
                "SaveGcSkip matches exact SaveRoutine iterator type");

            long skippedBefore = SaveGcSkip.SkippedSaveGcs;
            InvokeGcCollectForTest();
            Check(SaveGcSkip.SkippedSaveGcs == skippedBefore,
                "SaveGcSkip does not suppress normal GC.Collect outside SaveRoutine tick");

            SaveGcSkip.Configure(false);
            Check(!SaveGcSkip.Enabled, "SaveGcSkip Configure(false) turns off GC skipping");
            SaveGcSkip.Toggle(false);
            Check(!SaveGcSkip.RuntimeOn, "SaveGcSkip Toggle(false) disables runtime gate");
            SaveGcSkip.Toggle(true);
            Check(SaveGcSkip.RuntimeOn, "SaveGcSkip Toggle(true) restores runtime gate");
        }
        finally { SaveGcSkip.Unload(); }
        Check(!SaveGcSkip.HasPatch &&
              HarmonyLib.Harmony.GetPatchInfo(gcCollectMethod)?.Owners.Contains(SaveGcSkip.Owner) != true &&
              HarmonyLib.Harmony.GetPatchInfo(loadingTickMethod)?.Owners.Contains(SaveGcSkip.Owner) != true,
            "SaveGcSkip.Unload removes all Harmony hooks cleanly");
        SaveGcSkip.Configure(false);

        Type lightControllerType = HarmonyLib.AccessTools.TypeByName("Kingmaker.Visual.DayNightCycle.LightController");
        var isProbeBakingGetter = HarmonyLib.AccessTools.PropertyGetter(lightControllerType, "IsProbeBaking");
        var isProbeBakingPostfix = HarmonyLib.AccessTools.Method(typeof(FastReflectionBake), "IsProbeBakingPostfix");
        const string probeOwner = "PerformanceImprove.LoadChecks.IsProbeBaking";
        var probeHarmony = new HarmonyLib.Harmony(probeOwner);
        try
        {
            probeHarmony.Patch(
                isProbeBakingGetter,
                postfix: new HarmonyLib.HarmonyMethod(isProbeBakingPostfix));
            var probePatches = HarmonyLib.Harmony.GetPatchInfo(isProbeBakingGetter);
            Check(probePatches?.Postfixes.Any(p => p.owner == probeOwner) == true,
                "FastReflectionBake.IsProbeBakingPostfix attaches cleanly to LightController.get_IsProbeBaking");
            FastReflectionBake.ConfigureDistantDeferral(true);
            Check(FastReflectionBake.DeferDistantEnabled,
                "FastReflectionBake distant deferral flag toggles cleanly");
            FastReflectionBake.Configure(false);
            Check(FastReflectionBake.DeferDistantEnabled,
                "Disabling FastReflectionProbeBake preserves DeferDistantEnabled independently");
            FastReflectionBake.ConfigureDistantDeferral(false);
            Check(!FastReflectionBake.DeferDistantEnabled, "FastReflectionBake disables distant deferral cleanly");
        }
        finally
        {
            probeHarmony.UnpatchAll(probeOwner);
            FastReflectionBake.ConfigureDistantDeferral(false);
            FastReflectionBake.Configure(false);
        }
        Check(HarmonyLib.Harmony.GetPatchInfo(isProbeBakingGetter)?.Owners.Contains(probeOwner) != true,
            "IsProbeBaking postfix unpatches cleanly");

        string tmpHashFile = Path.Combine(Path.GetTempPath(), "pi-sha-cache-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllText(tmpHashFile, "alpha");
            string h1 = WrathLifecycleFix.GameCompatibility.GetSha256(tmpHashFile);
            string h2 = WrathLifecycleFix.GameCompatibility.GetSha256(tmpHashFile);
            File.WriteAllText(tmpHashFile, "beta-changed");
            string h3 = WrathLifecycleFix.GameCompatibility.GetSha256(tmpHashFile);
            Check(!string.IsNullOrEmpty(h1) && h1 == h2 && h1 != h3,
                "GameCompatibility.GetSha256 caches matching file metadata and invalidates on change");
        }
        finally
        {
            try { if (File.Exists(tmpHashFile)) File.Delete(tmpHashFile); } catch { }
        }

        var dflt = new Configuration();
        Check(dflt.FastCharGenAndLevelUp && dflt.FastBlueprintLoading && dflt.SkipSaveGc &&
              dflt.DeferDistantReflectionProbes && dflt.SpellbookCopyFast,
            "All optimization Configuration flags default to true");
        Check(!dflt.DebugReloadAreaKey && !dflt.LegacySaveEnchantmentTolerance &&
              !dflt.IncrementalGcForce && !dflt.IncrementalGcAutoDisabled,
            "Debug, crash-guard override, and legacy-save tolerance flags stay false by default");
        var cfgSaveGcOnly = CreateAllLoadFlagsOff(); cfgSaveGcOnly.SkipSaveGc = true;
        var loadWaitOnly = CreateAllLoadFlagsOff(); loadWaitOnly.ResponsiveLoading = true;
        Check(PerformanceImprove.Main.AnyLoadFeatureEnabled(loadWaitOnly), "ResponsiveLoading alone activates the loading slot");
        var cfgDistantOnly = CreateAllLoadFlagsOff(); cfgDistantOnly.DeferDistantReflectionProbes = true;
        Check(PerformanceImprove.Main.AnyLoadFeatureEnabled(cfgSaveGcOnly) &&
              PerformanceImprove.Main.AnyLoadFeatureEnabled(cfgDistantOnly),
            "SkipSaveGc and DeferDistantReflectionProbes independently activate LoadCleanup slot");

        var ser = new XmlSerializer(typeof(Configuration));
        var cfg = new Configuration
        {
            FastCharGenAndLevelUp = false,
            FastBlueprintLoading = false,
            SkipSaveGc = false,
            ResponsiveLoading = false,
            EarlyLightJobs = true,
            DeferDistantReflectionProbes = false
        };
        string xml;
        using (var w = new StringWriter()) { ser.Serialize(w, cfg); xml = w.ToString(); }
        using (var r = new StringReader(xml))
        {
            var copy = (Configuration)ser.Deserialize(r);
            Check(!copy.ResponsiveLoading && copy.EarlyLightJobs, "worker scheduling options round-trip independently");
            Check(!copy.FastCharGenAndLevelUp && !copy.FastBlueprintLoading && !copy.SkipSaveGc && !copy.DeferDistantReflectionProbes,
                "Configuration XML round-trips disabled optimization flags cleanly");
        }
    }

    private static void RunFastFontRenderingChecks(string managed)
    {
        Check(!FastFontRendering.ShouldSkipRuntimeKerningRescan(true, true, 0) &&
              !FastFontRendering.ShouldSkipRuntimeKerningRescan(true, true, FastFontRendering.MaxKerningGlyphCount) &&
              FastFontRendering.ShouldSkipRuntimeKerningRescan(true, true, FastFontRendering.MaxKerningGlyphCount + 1) &&
              !FastFontRendering.ShouldSkipRuntimeKerningRescan(false, true, 1000) &&
              !FastFontRendering.ShouldSkipRuntimeKerningRescan(true, false, 1000),
            "FastFontRendering skips runtime kerning rescans only when enabled and glyphCount > 256");

        Check(FastFontRendering.ShouldOptimizeDynamicAtlas(true, true, true) &&
              !FastFontRendering.ShouldOptimizeDynamicAtlas(false, true, true) &&
              !FastFontRendering.ShouldOptimizeDynamicAtlas(true, false, true) &&
              !FastFontRendering.ShouldOptimizeDynamicAtlas(true, true, false),
            "FastFontRendering optimizes dynamic atlas creation only when active with valid font");

        Check(FastFontRendering.ShouldSkipRedundantFontSave(true, true, 5, 5) &&
              !FastFontRendering.ShouldSkipRedundantFontSave(true, true, -1, 5) &&
              !FastFontRendering.ShouldSkipRedundantFontSave(true, true, 5, 6) &&
              !FastFontRendering.ShouldSkipRedundantFontSave(false, true, 5, 5) &&
              !FastFontRendering.ShouldSkipRedundantFontSave(true, false, 5, 5),
            "FastFontRendering skips redundant FontMod encountered-font disk saves when count unchanged");

        Check(FastFontRendering.DynamicSamplingPointSize == 36,
            "FastFontRendering uses 36px sampling on 2048x2048 atlas to keep CJK glyphs on first atlas");

        var glyphOut = new List<uint>();
        var glyphSeen = new HashSet<uint>();
        int richCount = FastFontRendering.CollectMissingUnicodesFlags(
            "<color=#FF0000>魔战士\r\n\t魔能</color> a < b",
            true,
            0,
            cp => cp == ' ',
            glyphOut,
            glyphSeen,
            0);
        Check(richCount == 7 &&
              glyphOut.SequenceEqual(new uint[] { '魔', '战', '士', '能', 'a', '<', 'b' }),
            "FastFontRendering.CollectMissingUnicodes skips rich-text tags/control/known/duplicates while preserving unclosed '<'");

        glyphOut.Clear();
        glyphSeen.Clear();
        int styleCount = FastFontRendering.CollectMissingUnicodesFlags("Ab\uD840\uDC00", false, 0x10 /* UpperCase */, null, glyphOut, glyphSeen, 0);
        Check(styleCount == 3 &&
              glyphOut.SequenceEqual(new uint[] { 'A', 'B', 0x20000u }),
            "FastFontRendering.CollectMissingUnicodes applies UpperCase folding and decodes UTF-16 surrogate pairs");

        glyphOut.Clear();
        glyphSeen.Clear();
        int lowerCapCount = FastFontRendering.CollectMissingUnicodesFlags("XYZ", false, 0x08 /* LowerCase */, null, glyphOut, glyphSeen, 2);
        Check(lowerCapCount == 2 &&
              glyphOut.SequenceEqual(new uint[] { 'x', 'y' }),
            "FastFontRendering.CollectMissingUnicodes applies LowerCase folding and enforces maxCount cap");

        string tmpPath = Path.Combine(managed, "Unity.TextMeshPro.dll");
        Check(File.Exists(tmpPath), "Unity.TextMeshPro.dll is available for font rendering checks");
        using (var mod = ModuleDefMD.Load(tmpPath))
        {
            TypeDef fontType = mod.Find("TMPro.TMP_FontAsset", false);
            TypeDef textType = mod.Find("TMPro.TMP_Text", false);
            Check(fontType?.Methods.Any(m => m.Name.String == "CreateFontAsset" && m.MethodSig?.Params.Count == 1) == true &&
                  fontType?.Methods.Any(m => m.Name.String == "CreateFontAsset" && m.MethodSig?.Params.Count == 8) == true &&
                  fontType?.Methods.Any(m => m.Name.String == "RegisterFontAssetForFontFeatureUpdate" && m.MethodSig?.Params.Count == 1) == true &&
                  fontType?.Methods.Any(m => m.Name.String == "UpdateGlyphAdjustmentRecords" && m.MethodSig?.Params.Count == 0) == true &&
                  fontType?.Methods.Any(m => m.Name.String == "TryAddCharacters" && m.MethodSig?.Params.Count == 3 && m.MethodSig.Params[0].FullName == "System.UInt32[]") == true &&
                  fontType?.Fields.Any(f => f.Name.String == "m_GlyphIndexList") == true &&
                  fontType?.Fields.Any(f => f.Name.String == "m_GlyphIndexListNewlyAdded") == true &&
                  fontType?.Fields.Any(f => f.Name.String == "m_MissingUnicodesFromFontFile") == true &&
                  textType?.Methods.Any(m => m.Name.String == "ParseInputText" && m.MethodSig?.Params.Count == 0) == true &&
                  textType?.Fields.Any(f => f.Name.String == "m_text") == true &&
                  textType?.Fields.Any(f => f.Name.String == "m_fontAsset") == true &&
                  textType?.Fields.Any(f => f.Name.String == "m_isRichText") == true &&
                  textType?.Fields.Any(f => f.Name.String == "m_fontStyle") == true &&
                  textType?.Fields.Any(f => f.Name.String == "m_inputSource") == true,
                "dnlib confirms TMP_FontAsset and TMP_Text kerning, batching, and glyph-list targets");
        }
        using (var gameMod = ModuleDefMD.Load(Path.Combine(managed, "Assembly-CSharp.dll")))
        {
            TypeDef classPhaseVm = gameMod.Find("Kingmaker.UI.MVVM._VM.CharGen.Phases.Class.CharGenClassPhaseVM", false);
            TypeDef classItemVm = gameMod.Find("Kingmaker.UI.MVVM._VM.CharGen.Phases.Class.CharGenClassSelectorItemVM", false);
            Check(classPhaseVm?.Methods.Any(m => m.Name.String == "CreateClassListSelector" && m.MethodSig?.Params.Count == 0) == true &&
                  classPhaseVm?.Fields.Any(f => f.Name.String == "m_ClassesVMs") == true &&
                  classItemVm?.Fields.Any(f => f.Name.String == "DisplayName") == true &&
                  classItemVm?.Fields.Any(f => f.Name.String == "Class") == true,
                "dnlib confirms CharGenClassPhaseVM prewarm targets");
        }

        Type tmpFontAssetType = HarmonyLib.AccessTools.TypeByName("TMPro.TMP_FontAsset");
        Type tmpTextType = HarmonyLib.AccessTools.TypeByName("TMPro.TMP_Text");
        Type unityFontType = HarmonyLib.AccessTools.TypeByName("UnityEngine.Font");
        Type classPhaseType = HarmonyLib.AccessTools.TypeByName("Kingmaker.UI.MVVM._VM.CharGen.Phases.Class.CharGenClassPhaseVM");
        var create1Method = HarmonyLib.AccessTools.DeclaredMethod(tmpFontAssetType, "CreateFontAsset", new[] { unityFontType });
        var regFeatureMethod = HarmonyLib.AccessTools.DeclaredMethod(tmpFontAssetType, "RegisterFontAssetForFontFeatureUpdate", new[] { tmpFontAssetType });
        var updKerningMethod = HarmonyLib.AccessTools.DeclaredMethod(tmpFontAssetType, "UpdateGlyphAdjustmentRecords", Type.EmptyTypes);
        var parseInputMethod = HarmonyLib.AccessTools.DeclaredMethod(tmpTextType, "ParseInputText", Type.EmptyTypes);
        var createClassListMethod = HarmonyLib.AccessTools.DeclaredMethod(classPhaseType, "CreateClassListSelector", Type.EmptyTypes);

        bool fontInstalled = FastFontRendering.Initialize(null, true);
        if (!fontInstalled) Console.Error.WriteLine("FastFontRendering.Initialize failed: " + FastFontRendering.LastError);
        Check(fontInstalled, "FastFontRendering installs offline against Unity.TextMeshPro.dll");
        try
        {
            Check(FastFontRendering.HasPatch && FastFontRendering.Enabled &&
                  FastFontRendering.TextBatchPatched && FastFontRendering.CharGenPrewarmPatched &&
                  FastFontRendering.Faults == 0 &&
                  HarmonyLib.Harmony.GetPatchInfo(create1Method)?.Prefixes.Any(p => p.owner == FastFontRendering.Owner) == true &&
                  HarmonyLib.Harmony.GetPatchInfo(regFeatureMethod)?.Prefixes.Any(p => p.owner == FastFontRendering.Owner) == true &&
                  HarmonyLib.Harmony.GetPatchInfo(updKerningMethod)?.Prefixes.Any(p => p.owner == FastFontRendering.Owner) == true &&
                  HarmonyLib.Harmony.GetPatchInfo(parseInputMethod)?.Prefixes.Any(p => p.owner == FastFontRendering.Owner) == true &&
                  HarmonyLib.Harmony.GetPatchInfo(createClassListMethod)?.Postfixes.Any(p => p.owner == FastFontRendering.Owner) == true,
                "FastFontRendering Harmony patches attach cleanly to TMP_FontAsset, TMP_Text, and CharGen targets");

            FastFontRendering.Configure(false);
            Check(!FastFontRendering.Enabled, "FastFontRendering Configure(false) disables optimization");
            FastFontRendering.Toggle(false);
            Check(!FastFontRendering.RuntimeOn, "FastFontRendering Toggle(false) turns off runtime gate");
            FastFontRendering.Toggle(true);
            Check(FastFontRendering.RuntimeOn, "FastFontRendering Toggle(true) restores runtime gate");
        }
        finally { FastFontRendering.Unload(); }
        Check(!FastFontRendering.HasPatch && !FastFontRendering.TextBatchPatched && !FastFontRendering.CharGenPrewarmPatched &&
              HarmonyLib.Harmony.GetPatchInfo(create1Method)?.Owners.Contains(FastFontRendering.Owner) != true &&
              HarmonyLib.Harmony.GetPatchInfo(regFeatureMethod)?.Owners.Contains(FastFontRendering.Owner) != true &&
              HarmonyLib.Harmony.GetPatchInfo(updKerningMethod)?.Owners.Contains(FastFontRendering.Owner) != true &&
              HarmonyLib.Harmony.GetPatchInfo(parseInputMethod)?.Owners.Contains(FastFontRendering.Owner) != true &&
              HarmonyLib.Harmony.GetPatchInfo(createClassListMethod)?.Owners.Contains(FastFontRendering.Owner) != true,
            "FastFontRendering.Unload cleanly removes all TMP_FontAsset, TMP_Text, and CharGen Harmony patches");
        FastFontRendering.Configure(true);

        Check(new Configuration().FastFontRendering, "Configuration.FastFontRendering defaults to true");
        var cfgFontOnly = CreateAllLoadFlagsOff(); cfgFontOnly.FastFontRendering = true;
        Check(PerformanceImprove.Main.AnyLoadFeatureEnabled(cfgFontOnly),
            "FastFontRendering alone activates LoadCleanup slot");

        var fontSer = new XmlSerializer(typeof(Configuration));
        string fontXml;
        using (var w = new StringWriter()) { fontSer.Serialize(w, new Configuration { FastFontRendering = false }); fontXml = w.ToString(); }
        using (var r = new StringReader(fontXml))
        {
            var copy = (Configuration)fontSer.Deserialize(r);
            Check(!copy.FastFontRendering, "Configuration XML round-trips disabled FastFontRendering");
        }
    }
}

