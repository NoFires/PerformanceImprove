using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Serialization;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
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

            Console.WriteLine(checks + " checks passed");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }
}

