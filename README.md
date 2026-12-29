# PerformanceImprove (v0.11.0)

[![Game Version](https://img.shields.io/badge/WotR-2.7.0x-blue.svg)](https://store.steampowered.com/app/1184370/Pathfinder_Wrath_of_the_Righteous/)
[![Mod Loader](https://img.shields.io/badge/Loader-UMM%20%2B%20Harmony-orange.svg)](https://www.nexusmods.com/site/mods/21)
[![Status](https://img.shields.io/badge/Status-v0.11.0-brightgreen.svg)](#)

> **Shorter loading times, longer life. / 更短的加载时间，更长的寿命**

PerformanceImprove is a Unity Mod Manager performance and diagnostic suite for *Pathfinder: Wrath of the Righteous*. Open the bilingual menu with `Ctrl + F10`. Updates preserve saved settings. Try Balanced for everyday play, or leave your custom settings in place.

> [!NOTE]
> **Back up your saves before installing.** Merchant and corpse cleanup can permanently remove items. See the [0.11.0 checks](docs/verification-0.11.0.md) for tested saves, mod combinations and measurement limits.

## What's new in 0.11.0

- **Runtime optimizations** speed up fact lookups and reduce temporary allocations in class, buff and command queries, camera frustum checks, NPC scans and character UI. The new query patches yield to other Harmony owners on the same targets.
- **Save loading** keeps the new area's NPC queue through scene cleanup and prepares actors needed by active animations under the loading screen.
- **Shared frame budget** spreads optional prewarming over multiple frames. When available physical memory or commit headroom runs low, the memory guard keeps native cleanups and limits preloading.
- **Main thread diagnostics** show CPU time, controller timings and long frames. Missing allocation samples stay marked as unavailable. Enable this option in detailed mode for comparisons.
- **Skeleton job buffer reuse** is experimental and disabled by default. The game retains ownership of its native allocations.
- **Responsive loading** keeps the loading screen updating while the game reads a save in the background. Enabled by default. Total load time may stay the same.
- **Parallel character texture compression** shares the existing `FastTextureWait` switch. During the texture wait, PCs with at least eight logical processors can split large DXT5 textures between two workers. The game applies the results.
- **Memory management** uses a read-only blueprint file mapping where supported and tracks private memory growth across area changes. Experimental direct texture readback is off by default. To try it, enable the atlas queue, disable atlas reuse and restart.
- **Early lighting job dispatch** lets Unity start lighting work while the main thread prepares the remaining render passes. This experimental option can increase CPU use and is off by default.
- **Optional party UI and aura optimizations** load extra buff icons on expansion and skip redundant lookups for rejected area targets. Both default to off. The game controls scan timing and range. Thanks to [cccccjjjjoker](https://github.com/cccccjjjjoker) for the party UI and original aura contributions.

## What's new in 0.10.0

- **Presets.** Conservative keeps native leveling, first-pass cleanup and save GC. Balanced defers eligible work. Aggressive also enables three experiments. Restore custom returns to the settings saved before your first switch.
- **NPCs.** Restore combatants and nearby actors first, stagger distant peaceful NPCs, and back off failed models individually. Hurlun and other level-sensitive actors keep the original leveling path. The optional queue view includes 16 recent events.
- **Character UI.** Spread CJK font prewarming across frames and index large spell lists during preview copies. The optional progression panel can reuse unchanged class rows.
- **Assets and memory.** Sustained memory growth restores both cleanup passes. Try character atlas reuse and the CustomNpcPortraits fast path separately. Both default to off. [See the loading rules](docs/load-cleanup.md).
- **Diagnostics.** Inspect frames of 100 ms or more, same-area memory changes and optional UMM startup and update rankings. [See measurement limits](docs/diagnostics-log.md).

---

## 📊 Historical measurements through v0.8.0

These older measurements predate the 0.9.0 and 0.10.0 safety checks. They used a local **v2.7.0x** setup with 50–52 active mods for Drezen, world-map and save-load tests, and DLC2 for the baseline transition comparison.

| Feature | Default | Measured Result | Notes / What to Expect |
| :--- | :---: | :--- | :--- |
| **CharGen / Level-Up & Scrolling (`FastCharGenAndLevelUp`)** | `On` | **`TooltipDataChanged` 4,855 ms → 220 ms** | Batches `UpdatePreview`, reuses recommendation markers, deduplicates searches, filters still-visible entries in `VirtualListElementsWalker.UpdateUsually` to eliminate UP-scroll visible view steals (`GoUp` 0.066 ms vs `GoDown` 0.065 ms), debounces wheel hover tooltips & phase `OnPointerExit`, cleans hover state on `DetachView`, and deduplicates `InfoSectionVM` rebuilds. |
| **Dynamic Font Rendering (`FastFontRendering`)** | `On` | **508–515 glyphs prewarmed in 67–68 ms** | Resizes dynamic TMP atlas (`36 px` / `2048×2048`), caches `FontMod` mappings, skips kerning rescans, batches glyph loads, and prewarms active fonts cleanly. |
| **Fast Blueprint Loading (`FastBlueprintLoading`)** | `On` | Avoids a 228.76 MiB managed array on the tested pack | Maps the file read-only during startup, caches constructors and types, and bounds temporary encyclopedia text. |
| **Save GC Skip (`SaveGcSkip`)** | `On` | **Skips blocking save-time `GC.Collect`** | Removes synchronous main-thread `GC.Collect()` inside `SaveManager`'s save coroutine. |
| **Old-Save Speedup (`SkipNoOpSaveUpgrades`)** | `On` | **~100 s → ~5 s** (~20× faster) | Tested on a 32 MB pre-TTT save (`96.9 s` baseline; controlled A/B `102.8 s → 5.1 s`, `333/338` files skipped). Saves with TTT `-117` already load in ~`2.2 s`. |
| **Faster Area Transitions (`SkipDuplicateLoadCleanup`)** | `On` | **~3.3 s saved** per transition (**9.9 s → 6.6 s**) | Skips the duplicate second `UnloadUnusedAssetsCoroutine` pass on normal area transitions. |
| **Smart Area Unload Deferral (`DeferAreaAssetUnload`)** | `On` | **-2.86 s** / **-3.46 s (-24.8%)** on Drezen transitions | On 16+ GB RAM systems, defers normal transition pass 1 while Unity Reserved < 4 GiB & Mono Heap < 3 GiB (up to 3 consecutive skips; flushes on World Map). Drezen 1st entry `17.59 s → 14.73 s`; World Map → Drezen `13.95 s → 10.49 s` (Reserved peak `2.07 GiB`). |
| **Lazy Placeholder Level-Up (`LazyPlaceholderLevelUp`)** | `On` | **7,040 ms → 1,499–1,752 ms** (~75–79% faster) | Defers `AddClassLevels` on hidden, dead, and non-hostile hub-crowd `UnitPlaceholderEntityData` until needed (dialog, inspect, combat, faction change, resurrection, serialization). |
| **Fast Reflection Probe Bake (`FastReflectionProbeBake` + `DeferDistantReflectionProbes`)** | `On` | **~2.35–2.43 s** for 68 probes (11.5–11.9 ms/frame) | Temporarily switches loading `ReflectionProbe` baking to `AllFacesAtOnce`, uncaps VSync during loading bakes, and defers distant probes until post-load. |
| **Broadened NPC Views (`DeferredNpcViews` + `DeferPlaceholders` / `AllPeacefulAreas`)** | `On` | Smooth ~54–56 FPS in 50-mod Drezen | Defers distant non-hostile NPC & placeholder views with 45 m proximity/camera prewarm, roaming exclusions, and frame/atlas backpressure throttling. |
| **Startup Mod Optimizations (`DeferCustomNpcPortraitsScan`, `FastCodexLibBpCache`)** | `On` | Scan deferred (~22 ms on GUI open); `31,649` BPs in `2.27–3.36 s` | Defers `CustomNpcPortraits.popUnitNames()` until its UMM menu opens and swaps `CodexLib.BpCache` O(N²) deduplication for O(1) `HashSet`. |
| **Portrait Reselection & Overtip Guard (`SmoothSelectionAndOvertips`)** | `On` | Prevents redundant `EventBus` & tween buildup | Skips redundant single-unit reselection broadcasts while preserving camera centering, guards hidden non-party overtips, and kills overlapping child DOTweens. |
| **Incremental GC (`IncrementalGc`, 3 ms slice)** | `On` | Smooths GC stutter via `boot.config` + crash guard | Manages `gc-max-time-slice` cleanly with `GcGuard.json` automatic 2-crash rollback. |
| **World-Map Corpse Cleanup (`CleanDeadCorpsesOnWorldMap`)** | `On` | Shrinks area stash JSON safely | Drops finally-dead non-essential corpses & placeholders carrying only verified ordinary items (`ApprovedItems.json`) when leaving an area for the World Map. |
| **Extra Cleanup Skip on Save Reload (`SkipFirstCleanupOnSaveLoad`)** | `On` | **~3.4 s saved** per reload (**11.2 s → 7.9 s**) | Requires 12 GB+ RAM; skips pass 1 cleanup during save loads while keeping final pass 2. |
| **Level-Up / Respec & Merchant Junk Cleanup** | `On` | **21/21** hooks freed; clean vendor lists | Prevents respec memory creep and late-game merchant bloat (**purged sold junk cannot be bought back**). |

> [!TIP]
> The very first save load after launching the game is naturally ~10 seconds slower than subsequent loads in the same session due to initial Unity/shader setup.

---

## ⚡ Features

### Out-of-the-Box Optimizations (Default: On)
- **CharGen, Level-Up & Smooth Scrolling (`FastCharGenAndLevelUp`)**: Batches `UpdatePreview` copies, reuses `RecommendationMarkerVM`, deduplicates feature-search rebuilds, eliminates `VirtualList` stationary-drag/UP-scroll view-stealing (`UpdateUsually` buffer filtering + `RectTransform` diffing), debounces wheel hover tooltips & phase `OnPointerExit`, cleans hover state on `VirtualListElement.DetachView`, and deduplicates `InfoSectionVM.SetTemplate` rebuilds both by reference and by `TooltipTemplateLevelUp` class identity.
- **Dynamic TMP Font Rendering (`FastFontRendering`)**: Tunes dynamic TMP atlas sizing (`36 px` / `2048×2048`), skips redundant kerning rescans, caches `FontMod` mappings, throttles font disk saves, batches glyph loads in `TMP_Text.ParseInputText`, and prewarms active fonts during class selection.
- **Fast blueprint loading and save GC (`FastBlueprintLoading`, `SkipSaveGc`)**. Maps the blueprint pack on supported systems and skips a single verified collection in the save coroutine when [memory checks](docs/load-cleanup.md) pass.
- **Old-Save Speedup & Transitions (`SkipNoOpSaveUpgrades`, `SkipDuplicateLoadCleanup`, `DeferAreaAssetUnload`, `SkipFirstCleanupOnSaveLoad`)**: Skips TTT `-117` no-op migrations, removes duplicate area-transition asset cleanups, and defers pass-1 unloads within safe memory thresholds.
- **Drezen NPC Models, Placeholders & Probe Bakes (`DeferredNpcViews`, `Npc.DeferPlaceholders`, `Npc.AllPeacefulAreas`, `LazyPlaceholderLevelUp`, `FastReflectionProbeBake`, `DeferDistantReflectionProbes`)**: Defers distant non-hostile NPC views and placeholder level-ups with 45 m prewarm & frame/atlas backpressure throttling, plus fast `AllFacesAtOnce` loading reflection bakes with distant-probe deferral.
- **Startup Mod Opts, Incremental GC, Selection/Overtips, Corpse & Merchant Cleanup & Diagnostics**: Defers `CustomNpcPortraits.popUnitNames()`, speeds up `CodexLib.BpCache`, manages `gc-max-time-slice` with `GcGuard.json` crash rollback, removes selection/overtip/DOTween storms, trims safe vendor & World-Map corpse junk (**sold stacks cannot be bought back**), and logs timings/frames/memory to `Mods/PerformanceImprove/Logs/perf-*.jsonl`.

### Safety & Debug Toggles (Default: Off in `Ctrl + F10`)
- **`LegacySaveEnchantmentTolerance`**, **`DebugReloadAreaKey`** (`F11` benchmark reload), **`Npc.ProfileOnly`**, **`IncrementalGcForce`**, **`IncrementalGcAutoDisabled`**, and **`UiLanguage`** (`auto` / `zh` / `en`).

---

## 📦 Installation & Updating

1. **Back up your saves** first:  
   `%UserProfile%\AppData\LocalLow\Owlcat Games\Pathfinder Wrath Of The Righteous\Saved Games`
2. Drop `PerformanceImprove-0.11.0.zip` into [Unity Mod Manager](https://www.nexusmods.com/site/mods/21), or extract the `PerformanceImprove` folder into `<GameDirectory>/Mods/`.
3. Remove any older standalone `WrathLifecycleFix`, `WrathDeferredNpcViews`, or `WrathPerformanceLab` folders if present.
4. Launch the game, press `Ctrl + F10`, verify version **0.11.0**, and customize any toggles as desired (restart if changing `IncrementalGc` or startup mod optimizations).

*   **Updating:** Overwrite the mod files, keeping `Mods/PerformanceImprove/Settings.xml`, `GcGuard.json`, and `Logs/` if you want to preserve settings and logs.
*   **Uninstalling:** If you enabled `IncrementalGc`, uncheck it in UMM and click Save once before deleting `Mods/PerformanceImprove/` (so `boot.config` is cleaned up automatically).

---

## 🛠️ Validation & Bug Reporting

*   The local release script `scripts/build-performance-improve.ps1` checks the NPC catalog against `blueprints.zip`, tests both Python tools, runs seven managed suites and verifies the ZIP manifest against the DLL, metadata and documentation. See the [validation notes](docs/verification-0.11.0.md) for prerequisites and in-game checks.
*   Include the game and mod versions, reproduction steps, relevant settings and a log excerpt when reporting problems. Logs include the list of active mods.

---

## 🇨🇳 中文说明 / Chinese Overview

**PerformanceImprove v0.11.0** 面向《开拓者：正义之怒》v2.7.0x。先备份存档，再用 UMM 安装。覆盖升级请保留 `Settings.xml`、`GcGuard.json` 和 `Logs/`。按 `Ctrl + F10` 打开[功能与安全说明](docs/performance-improve.md)中对应的开关。

### v0.11.0 变化

- 默认优化职业、增益和指令查询，复用视锥平面、字体及法术书的临时缓冲区，减少 NPC 扫描的重复工作。其他 MOD 已修改的查询会单独跳过。
- 远处 NPC、字体预热和后台补级共享帧预算。系统内存紧张时优先保留清理，战斗和对话所需的单位仍立即恢复。
- 可选主线程诊断能查看 CPU 时间、控制器耗时和长帧。骨骼任务缓冲区复用属于实验功能，两项均默认关闭。详见[测量方法](docs/diagnostics-log.md)和[验证记录](docs/verification-0.11.0.md)。
- 默认开启读档画面刷新，后台任务还没完成时主线程可以继续更新画面。读档总时间可能不变。另有提前提交光照任务的实验选项，可能增加 CPU 开销，默认关闭。
- 沿用默认开启的贴图队列加速开关 `FastTextureWait`。至少有 8 个逻辑处理器时，在加载画面等待贴图期间并行压缩大尺寸 DXT5 图层，游戏仍负责回读、应用和释放贴图。
- 感谢 [cccccjjjjoker](https://github.com/cccccjjjjoker) 贡献队伍图标按需加载和最初的光环优化。新版光环优化保留原版扫描时机和范围，跳过无用的目标查找，减少临时分配。两项默认关闭。

### v0.10.0 变化

- **性能预设**。保守、均衡、激进三档可切换，支持恢复首次切换前的自定义配置。预设保留个人的增量 GC、商人、尸体和日志设置。
- **平民和战斗**。优先恢复参战者和附近单位，远处和平平民分帧处理。胡尔伦等有负等级风险的单位仍由游戏立即升级。新增待处理队列、最近 16 条记录和单个模型的失败重试间隔。
- **角色界面**。汉字预热拆到多帧，法术书预览为长列表建立临时索引，关闭日志仍有效。进展页实验可复用未变化的职业行。
- **资源和内存**。连续切图内存增长过快时恢复两遍清理。角色图集复用、CustomNpcPortraits 头像优化默认关闭。详见[加载规则](docs/load-cleanup.md)。
- **诊断**。查看 ≥100 ms 的长帧、同一区域重访内存变化，以及可选的 UMM 启动和更新耗时排行。详见[采样方法](docs/diagnostics-log.md)和[验证记录](docs/verification-0.10.0.md)。

### v0.8.1 历史修复
*   **修复 `LazyPlaceholderLevelUp` 导致胡尔伦（`Hurlun_DH`）等带负面等级/Buff 占位 NPC 提前暴毙的问题**：对存活占位 NPC 启用保守 `BlueprintBuff` 白名单与递归 `AddFacts` 筛查（含 `DeathOnLevelStacks`、负值生命修正、模板及未知/第三方 Mod 非空 Buff 一律不延迟），将 `OnIsInGameChanged` 改为前置拦截，统一通过 `Rulebook.AssignSource` 在抗性/豁免/免疫结算前补激活，并改用 `ModifiableValue.Modifier` 血量护盾且在补激活后补发 `IUnitInitializedHandler` 重算难度血量倍率与补穿熟练度装备。

### v0.8.x 历史记录（50–52 Mod 本机环境）
*   **开卡 / 升级界面与鼠标滚轮丝滑滚动（`FastCharGenAndLevelUp`，默认开）**：批处理 `UpdatePreview` 深拷贝、复用推荐标记并跳过重复搜索重建；根除 `VirtualList` 向上滚轮抢占底部可见视图问题，在滚轮冷却窗内延迟 Tooltip 并抑制阶段 `OnPointerExit` 同步重建，叠加 `InfoSectionVM` 同语义类模板去重。`TooltipDataChanged` 由 **4,855.1 ms（315 次）降至 219.8 ms（13 次）**，`GoUp`（83 次均耗 **0.066 ms**）与 `GoDown`（88 次均耗 **0.065 ms**）表现一致。
*   **动态字体图集与热预热优化（`FastFontRendering`，默认开）**：调整 `TMP_FontAsset` 图集（`36 px` / `2048×2048`）、缓存 `FontMod` 映射、跳过冗余字距重扫并批量预加载缺字，活跃字体预热 `508–515` 字仅需 **67–68 ms**。
*   **蓝图加载和内存管理**。启动时尝试只读映射蓝图包，避免在托管堆上创建整包数组。进入主菜单后释放映射和临时索引。内存紧张时保留原版清理，暂停额外的贴图队列推进。另有默认关闭的[直接回读选项](docs/load-cleanup.md)。
*   **保存和远距探针**。内存充足时允许跳过存档时的一次同步 `GC.Collect()`。近景反射探针完成后即放行加载界面。
*   **原有核心与长期优化延续（18 项性能优化全部默认开启，仅调试与兼容开关默认关闭）**：缺 TTT 32 MB 老存档读档 **102.8 s → 5.1 s**；DLC2 切图 **9.9 s → 6.6 s**；大内存智能延后卸载使眷泽城重返 **13.95 s → 10.49 s（-24.8%）**；占位 NPC `BecomeUnit` **7,040 ms → 1,499–1,752 ms（-75%～-79%）**；68 颗探针烘焙 **2.35–2.43 s**；增量 GC（3 ms 切片 + `GcGuard` 自动回退）、头像居中重选去重、回世界地图普通死尸精简及商人杂物清理（**清理后无法回购**）。
*   **0.8.1 离线校验**：全部 7 项托管测试套件 **832 项检查** + 独立 NPC 套件 135 项 + `analyze_performance_log.py --selftest` 全部通过，0 警告 / 0 错误。
