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

    private static int Main()
    {
        try
        {
            // 1. Verify the exact retail layout the patch depends on.
            string managed = Environment.GetEnvironmentVariable("WRATH_MANAGED") ??
                @"D:\SteamLibrary\steamapps\common\Pathfinder Second Adventure\Wrath_Data\Managed";
            string gamePath = Path.Combine(managed, "Assembly-CSharp.dll");
            Check(File.Exists(gamePath), "Assembly-CSharp.dll is available for metadata checks");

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
            Check(!new Configuration().SkipFirstCleanupOnSaveLoad, "save-load skip is experimental and defaults to off");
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
            Check(!new Configuration().FastTextureWait, "texture burst defaults to disabled");
            Check(new Configuration().TextureWaitBurst == 4, "texture burst defaults to four updates per frame");
            var burstConfig = new Configuration { FastTextureWait = true, TextureWaitBurst = 6 };
            using (var writer = new StringWriter()) { serializer.Serialize(writer, burstConfig); xml = writer.ToString(); }
            Configuration burstRestored;
            using (var reader = new StringReader(xml)) burstRestored = (Configuration)serializer.Deserialize(reader);
            Check(burstRestored.FastTextureWait && burstRestored.TextureWaitBurst == 6, "texture burst settings round-trip independently");

            // Decoupled load-slot activation and LegacySaveEnchantmentTolerance defaults.
            var emptyLoadConfig = new Configuration
            {
                SkipDuplicateLoadCleanup = false,
                SkipFirstCleanupOnSaveLoad = false,
                FastTextureWait = false,
                SkipNoOpSaveUpgrades = false,
                LegacySaveEnchantmentTolerance = false
            };
            Check(!PerformanceImprove.Main.AnyLoadFeatureEnabled(null) && !PerformanceImprove.Main.AnyLoadFeatureEnabled(emptyLoadConfig),
                "AnyLoadFeatureEnabled is false when all five load sub-features are off");
            Check(PerformanceImprove.Main.AnyLoadFeatureEnabled(new Configuration { SkipDuplicateLoadCleanup = false, SkipNoOpSaveUpgrades = true }),
                "SkipNoOpSaveUpgrades keeps LoadCleanup active even when SkipDuplicateLoadCleanup is off");
            Check(PerformanceImprove.Main.AnyLoadFeatureEnabled(new Configuration { SkipDuplicateLoadCleanup = false, SkipFirstCleanupOnSaveLoad = true }),
                "SkipFirstCleanupOnSaveLoad keeps LoadCleanup active independently");
            Check(PerformanceImprove.Main.AnyLoadFeatureEnabled(new Configuration { SkipDuplicateLoadCleanup = false, FastTextureWait = true }),
                "FastTextureWait keeps LoadCleanup active independently");
            Check(PerformanceImprove.Main.AnyLoadFeatureEnabled(new Configuration { SkipDuplicateLoadCleanup = false, LegacySaveEnchantmentTolerance = true }),
                "LegacySaveEnchantmentTolerance keeps LoadCleanup active independently");

            Check(!new Configuration().LegacySaveEnchantmentTolerance, "legacy enchantment tolerance defaults to disabled");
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
            bool cleanupInstalled = PerformanceImprove.LoadCleanup.Main.Initialize(null);
            if (!cleanupInstalled) Console.Error.WriteLine("LoadCleanup.Main.Initialize failed offline");
            Check(cleanupInstalled, "load-cleanup patches install offline");
            try
            {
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

            // 12. LazyPlaceholderLevelUp (Component B): classification, temp HP guard, configuration,
            // dnlib target verification across Assembly-CSharp.dll, and offline Harmony attach/unload.
            Check(LazyPlaceholderLevelUp.ClassifyPlaceholderDefer(
                false, true, false, true, false, false, false, false, false, false, false, false, false, false, false, true, true, false) == LazyPlaceholderLevelUp.DeferReason.None,
                "lazy level-up stays inactive when disabled");
            Check(LazyPlaceholderLevelUp.ClassifyPlaceholderDefer(
                true, false, false, true, false, false, false, false, false, false, false, false, false, false, false, true, true, false) == LazyPlaceholderLevelUp.DeferReason.None,
                "lazy level-up stays inactive when master toggle is off");
            Check(LazyPlaceholderLevelUp.ClassifyPlaceholderDefer(
                true, true, true, true, false, false, false, false, false, false, false, false, false, false, false, true, true, false) == LazyPlaceholderLevelUp.DeferReason.None,
                "lazy level-up never defers reentrantly while materializing");
            Check(LazyPlaceholderLevelUp.ClassifyPlaceholderDefer(
                true, true, false, false, false, false, false, false, false, false, false, false, false, false, false, true, true, false) == LazyPlaceholderLevelUp.DeferReason.None,
                "lazy level-up only intercepts within BecomeUnit scope");
            Check(LazyPlaceholderLevelUp.ClassifyPlaceholderDefer(
                true, true, false, true, true, false, false, false, false, false, false, false, false, false, false, true, true, false) == LazyPlaceholderLevelUp.DeferReason.None,
                "DoNotApplyAutomatically components are never deferred");
            Check(LazyPlaceholderLevelUp.ClassifyPlaceholderDefer(
                true, true, false, true, false, true, false, false, false, false, false, false, false, false, false, true, true, false) == LazyPlaceholderLevelUp.DeferReason.None,
                "player faction units never deferred");
            Check(LazyPlaceholderLevelUp.ClassifyPlaceholderDefer(
                true, true, false, true, false, false, true, false, false, false, false, false, false, false, false, true, true, false) == LazyPlaceholderLevelUp.DeferReason.None,
                "directly controllable units never deferred");
            Check(LazyPlaceholderLevelUp.ClassifyPlaceholderDefer(
                true, true, false, true, false, false, false, true, false, false, false, false, false, false, false, true, true, false) == LazyPlaceholderLevelUp.DeferReason.None,
                "main character never deferred");
            Check(LazyPlaceholderLevelUp.ClassifyPlaceholderDefer(
                true, true, false, true, false, false, false, false, true, false, false, false, false, false, false, true, true, false) == LazyPlaceholderLevelUp.DeferReason.None,
                "companion blueprint never deferred");
            Check(LazyPlaceholderLevelUp.ClassifyPlaceholderDefer(
                true, true, false, true, false, false, false, false, false, true, false, false, false, false, false, true, true, false) == LazyPlaceholderLevelUp.DeferReason.None,
                "essential unit never deferred");
            Check(LazyPlaceholderLevelUp.ClassifyPlaceholderDefer(
                true, true, false, true, false, false, false, false, false, false, true, false, false, false, false, true, true, false) == LazyPlaceholderLevelUp.DeferReason.None,
                "UseClassEquipment unit never deferred");
            Check(LazyPlaceholderLevelUp.ClassifyPlaceholderDefer(
                true, true, false, true, false, false, false, false, false, false, false, true, false, false, false, true, true, false) == LazyPlaceholderLevelUp.DeferReason.None,
                "doll unit never deferred");
            Check(LazyPlaceholderLevelUp.ClassifyPlaceholderDefer(
                true, true, false, true, false, false, false, false, false, false, false, false, true, false, false, true, true, false) == LazyPlaceholderLevelUp.DeferReason.None,
                "vendor unit never deferred");
            Check(LazyPlaceholderLevelUp.ClassifyPlaceholderDefer(
                true, true, false, true, false, false, false, false, false, false, false, false, false, false, false, false, false, true) == LazyPlaceholderLevelUp.DeferReason.Hidden,
                "hidden placeholder (!isInGame) defers across all areas");
            Check(LazyPlaceholderLevelUp.ClassifyPlaceholderDefer(
                true, true, false, true, false, false, false, false, false, false, false, false, false, true, true, false, false, true) == LazyPlaceholderLevelUp.DeferReason.FinallyDead,
                "dead placeholder (isFinallyDead) defers across all areas");
            Check(LazyPlaceholderLevelUp.ClassifyPlaceholderDefer(
                true, true, false, true, false, false, false, false, false, false, false, false, false, true, false, true, true, false) == LazyPlaceholderLevelUp.DeferReason.HubCrowd,
                "non-hostile optHide hub crowd defers out of combat");
            Check(LazyPlaceholderLevelUp.ClassifyPlaceholderDefer(
                true, true, false, true, false, false, false, false, false, false, false, false, false, true, false, true, false, false) == LazyPlaceholderLevelUp.DeferReason.None,
                "visible hostile optHide unit never deferred");
            Check(LazyPlaceholderLevelUp.ClassifyPlaceholderDefer(
                true, true, false, true, false, false, false, false, false, false, false, false, false, true, false, false, true, false) == LazyPlaceholderLevelUp.DeferReason.None,
                "visible non-optHide NPC never deferred");
            Check(LazyPlaceholderLevelUp.ClassifyPlaceholderDefer(
                true, true, false, true, false, false, false, false, false, false, false, false, false, true, false, true, true, true) == LazyPlaceholderLevelUp.DeferReason.None,
                "hub crowd never deferred while player is in combat");

            Check(LazyPlaceholderLevelUp.ComputeTempHpToAdd(false, 6) == 0, "positive HP needs no temp guard");
            Check(LazyPlaceholderLevelUp.ComputeTempHpToAdd(false, 1) == 0, "MinValue HP=1 needs no temp guard");
            Check(LazyPlaceholderLevelUp.ComputeTempHpToAdd(false, 0) == 10 && LazyPlaceholderLevelUp.ComputeTempHpToAdd(false, -5) == 15,
                "non-positive live HP receives exact temp guard delta to 10");
            Check(LazyPlaceholderLevelUp.ComputeTempHpToAdd(true, 0) == 0, "dead placeholder needs no temp HP guard");

            var defaultConfig = new Configuration();
            Check(!defaultConfig.LazyPlaceholderLevelUp, "Configuration.LazyPlaceholderLevelUp defaults to false");
            Check(!PerformanceImprove.Main.AnyLoadFeatureEnabled(new Configuration
            {
                SkipDuplicateLoadCleanup = false,
                SkipFirstCleanupOnSaveLoad = false,
                FastTextureWait = false,
                SkipNoOpSaveUpgrades = false,
                LegacySaveEnchantmentTolerance = false,
                FastReflectionProbeBake = false,
                LazyPlaceholderLevelUp = false
            }), "AnyLoadFeatureEnabled returns false when all load flags are off");
            Check(PerformanceImprove.Main.AnyLoadFeatureEnabled(new Configuration
            {
                SkipDuplicateLoadCleanup = false,
                SkipFirstCleanupOnSaveLoad = false,
                FastTextureWait = false,
                SkipNoOpSaveUpgrades = false,
                LegacySaveEnchantmentTolerance = false,
                FastReflectionProbeBake = false,
                LazyPlaceholderLevelUp = true
            }), "LazyPlaceholderLevelUp alone activates LoadCleanup feature slot");
            var cfgSerializer = new XmlSerializer(typeof(Configuration));
            string cfgXml;
            using (var sw = new StringWriter()) { cfgSerializer.Serialize(sw, new Configuration { LazyPlaceholderLevelUp = true }); cfgXml = sw.ToString(); }
            Configuration roundTripped;
            using (var sr = new StringReader(cfgXml)) { roundTripped = (Configuration)cfgSerializer.Deserialize(sr); }
            Check(roundTripped.LazyPlaceholderLevelUp, "Configuration XML round-trips LazyPlaceholderLevelUp");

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
                TypeDef dmgType = module.Find("Kingmaker.RuleSystem.Rules.Damage.RuleDealDamage", false);
                Check(dmgType != null && dmgType.Methods.Any(m => m.Name.String == "OnTrigger" && m.ParamDefs.Count == 1),
                    "dnlib confirms RuleDealDamage.OnTrigger(1)");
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

            // 14-16. Selection/Overtip fix, World-map dead corpse cleanup, and smart asset unload deferral.
            RunSelectionOvertipFixChecks(managed, gamePath);
            RunDeadCorpseCleanupChecks(gamePath);
            RunSmartAssetUnloadChecks();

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
        Check(!new Configuration().DeferCustomNpcPortraitsScan && !new Configuration().FastCodexLibBpCache,
            "DeferCustomNpcPortraitsScan and FastCodexLibBpCache default to false");
        Check(!PerformanceImprove.Main.AnyLoadFeatureEnabled(new Configuration { SkipDuplicateLoadCleanup = false, SkipNoOpSaveUpgrades = false }),
            "AnyLoadFeatureEnabled false when startup and load flags all off");
        Check(PerformanceImprove.Main.AnyLoadFeatureEnabled(new Configuration { SkipDuplicateLoadCleanup = false, SkipNoOpSaveUpgrades = false, DeferCustomNpcPortraitsScan = true }) &&
              PerformanceImprove.Main.AnyLoadFeatureEnabled(new Configuration { SkipDuplicateLoadCleanup = false, SkipNoOpSaveUpgrades = false, FastCodexLibBpCache = true }),
            "DeferCustomNpcPortraitsScan and FastCodexLibBpCache each activate LoadCleanup slot");

        var startupCfg = new Configuration { DeferCustomNpcPortraitsScan = true, FastCodexLibBpCache = true };
        var ser = new XmlSerializer(typeof(Configuration));
        string cfgXml;
        using (var w = new StringWriter()) { ser.Serialize(w, startupCfg); cfgXml = w.ToString(); }
        using (var r = new StringReader(cfgXml))
        {
            var copy = (Configuration)ser.Deserialize(r);
            Check(copy.DeferCustomNpcPortraitsScan && copy.FastCodexLibBpCache,
                "Configuration XML round-trips DeferCustomNpcPortraitsScan and FastCodexLibBpCache");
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

        Check(!new Configuration().SmoothSelectionAndOvertips, "Configuration.SmoothSelectionAndOvertips defaults to false");
        Check(PerformanceImprove.Main.AnyLoadFeatureEnabled(new Configuration
        {
            SkipDuplicateLoadCleanup = false,
            SkipNoOpSaveUpgrades = false,
            SmoothSelectionAndOvertips = true
        }), "SmoothSelectionAndOvertips alone activates LoadCleanup slot");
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

        Check(!new Configuration().CleanDeadCorpsesOnWorldMap, "Configuration.CleanDeadCorpsesOnWorldMap defaults to false");
        Check(PerformanceImprove.Main.AnyLoadFeatureEnabled(new Configuration
        {
            SkipDuplicateLoadCleanup = false,
            SkipNoOpSaveUpgrades = false,
            CleanDeadCorpsesOnWorldMap = true
        }), "CleanDeadCorpsesOnWorldMap alone activates LoadCleanup slot");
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

        Check(!new Configuration().DeferAreaAssetUnload, "Configuration.DeferAreaAssetUnload defaults to false");
        Check(PerformanceImprove.Main.AnyLoadFeatureEnabled(new Configuration
        {
            SkipDuplicateLoadCleanup = false,
            SkipNoOpSaveUpgrades = false,
            DeferAreaAssetUnload = true
        }), "DeferAreaAssetUnload alone activates LoadCleanup slot");

        var cfgSer = new XmlSerializer(typeof(Configuration));
        var fullCfg = new Configuration
        {
            SmoothSelectionAndOvertips = true,
            CleanDeadCorpsesOnWorldMap = true,
            DeferAreaAssetUnload = true
        };
        string xml;
        using (var w = new StringWriter()) { cfgSer.Serialize(w, fullCfg); xml = w.ToString(); }
        using (var r = new StringReader(xml))
        {
            var copy = (Configuration)cfgSer.Deserialize(r);
            Check(copy.SmoothSelectionAndOvertips && copy.CleanDeadCorpsesOnWorldMap && copy.DeferAreaAssetUnload,
                "Configuration XML round-trips SmoothSelectionAndOvertips, CleanDeadCorpsesOnWorldMap, and DeferAreaAssetUnload");
        }
    }
}

