# PerformanceImprove (v0.8.1)

[![Game Version](https://img.shields.io/badge/WotR-2.7.0x-blue.svg)](https://store.steampowered.com/app/1184370/Pathfinder_Wrath_of_the_Righteous/)
[![Mod Loader](https://img.shields.io/badge/Loader-UMM%20%2B%20Harmony-orange.svg)](https://www.nexusmods.com/site/mods/21)
[![Status](https://img.shields.io/badge/Status-v0.8.1-brightgreen.svg)](#)

> **Shorter loading times, longer life. / 更短的加载时间，更长的寿命**

PerformanceImprove is a Unity Mod Manager (UMM) performance and diagnostic suite for *Pathfinder: Wrath of the Righteous*. Since **v0.8.0**, all **18 performance optimizations** are enabled **out of the box** (`On`), while debug/compatibility safety flags (`LegacySaveEnchantmentTolerance`, `DebugReloadAreaKey`, `Npc.ProfileOnly`, `IncrementalGcForce`, `IncrementalGcAutoDisabled`) stay `Off`. Every feature remains independently toggleable inside the bilingual (EN / 简体中文) UMM menu (`Ctrl + F10`).

> [!NOTE]
> **Please back up your saves before installing.** Compatible with *!ManyModsPerformanceFix*, *WrathPatches*, and *ModMenu*.

---

## 📊 Measured Performance

Tested on a local **v2.7.0x** setup (`50–52` active mods for Drezen / world-map / save-load tests; DLC2 for baseline transition A/B):

| Feature | Default | Measured Result | Notes / What to Expect |
| :--- | :---: | :--- | :--- |
| **CharGen / Level-Up & Scrolling (`FastCharGenAndLevelUp`)** | `On` | **`TooltipDataChanged` 4,855 ms → 220 ms** | Batches `UpdatePreview`, reuses recommendation markers, deduplicates searches, filters still-visible entries in `VirtualListElementsWalker.UpdateUsually` to eliminate UP-scroll visible view steals (`GoUp` 0.066 ms vs `GoDown` 0.065 ms), debounces wheel hover tooltips & phase `OnPointerExit`, cleans hover state on `DetachView`, and deduplicates `InfoSectionVM` rebuilds. |
| **Dynamic Font Rendering (`FastFontRendering`)** | `On` | **508–515 glyphs prewarmed in 67–68 ms** | Resizes dynamic TMP atlas (`36 px` / `2048×2048`), caches `FontMod` mappings, skips kerning rescans, batches glyph loads, and prewarms active fonts cleanly. |
| **Fast Blueprint Loading (`FastBlueprintLoading`)** | `On` | **228 MB pack in 67–202 ms; 18–19 tag caches in 37–73 ms** | Buffers blueprint packs in memory, compiles fast factories & `TypeId` cache, and caches encyclopedia tags. |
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
- **Fast Blueprint Loading & Save GC Skip (`FastBlueprintLoading`, `SaveGcSkip`)**: Buffers the `.bbp` blueprint pack in memory (16+ GB RAM), compiles type factories / `TypeId` cache, attaches encyclopedia tag caches, and skips blocking main-thread `GC.Collect()` calls during `SaveManager` saves.
- **Old-Save Speedup & Transitions (`SkipNoOpSaveUpgrades`, `SkipDuplicateLoadCleanup`, `DeferAreaAssetUnload`, `SkipFirstCleanupOnSaveLoad`)**: Skips TTT `-117` no-op migrations, removes duplicate area-transition asset cleanups, and defers pass-1 unloads within safe memory thresholds.
- **Drezen NPC Models, Placeholders & Probe Bakes (`DeferredNpcViews`, `Npc.DeferPlaceholders`, `Npc.AllPeacefulAreas`, `LazyPlaceholderLevelUp`, `FastReflectionProbeBake`, `DeferDistantReflectionProbes`)**: Defers distant non-hostile NPC views and placeholder level-ups with 45 m prewarm & frame/atlas backpressure throttling, plus fast `AllFacesAtOnce` loading reflection bakes with distant-probe deferral.
- **Startup Mod Opts, Incremental GC, Selection/Overtips, Corpse & Merchant Cleanup & Diagnostics**: Defers `CustomNpcPortraits.popUnitNames()`, speeds up `CodexLib.BpCache`, manages `gc-max-time-slice` with `GcGuard.json` crash rollback, removes selection/overtip/DOTween storms, trims safe vendor & World-Map corpse junk (**sold stacks cannot be bought back**), and logs timings/frames/memory to `Mods/PerformanceImprove/Logs/perf-*.jsonl`.

### Safety & Debug Toggles (Default: Off in `Ctrl + F10`)
- **`LegacySaveEnchantmentTolerance`**, **`DebugReloadAreaKey`** (`F11` benchmark reload), **`Npc.ProfileOnly`**, **`IncrementalGcForce`**, **`IncrementalGcAutoDisabled`**, and **`UiLanguage`** (`auto` / `zh` / `en`).

---

## 📦 Installation & Updating

1. **Back up your saves** first:  
   `%UserProfile%\AppData\LocalLow\Owlcat Games\Pathfinder Wrath Of The Righteous\Saved Games`
2. Drop `PerformanceImprove-0.8.1.zip` into [Unity Mod Manager](https://www.nexusmods.com/site/mods/21), or extract the `PerformanceImprove` folder into `<GameDirectory>/Mods/`.
3. Remove any older standalone `WrathLifecycleFix`, `WrathDeferredNpcViews`, or `WrathPerformanceLab` folders if present.
4. Launch the game, press `Ctrl + F10`, verify version **0.8.1**, and customize any toggles as desired (restart if changing `IncrementalGc` or startup mod optimizations).

*   **Updating:** Overwrite the mod files, keeping `Mods/PerformanceImprove/Settings.xml`, `GcGuard.json`, and `Logs/` if you want to preserve settings and logs.
*   **Uninstalling:** If you enabled `IncrementalGc`, uncheck it in UMM and click Save once before deleting `Mods/PerformanceImprove/` (so `boot.config` is cleaned up automatically).

---

## 🛠️ Validation & Bug Reporting

*   Verified offline against WotR **v2.7.0x** (`Assembly-CSharp.dll` SHA256 `2cb7160b7154d4ffacc77b9c51b1eb26199e1294300f04fdfc073367b2ef8953`): **832 managed checks across 7 suites** (32 lifecycle, 135 NPC views, 39 integration/UI/L10n, 40 merchant, 35 diagnostics, 457 load cleanup, 94 GC & reflection bake) + standalone `WrathDeferredNpcViews.Checks` (135) + `analyze_performance_log.py --selftest`, **0 warnings / 0 errors**.
*   When reporting issues, please attach your game/mod version (`0.8.1`), `Settings.xml`, `Logs/perf-*.jsonl`, and `Player.log` (note that logs list active mods).

---

## 🇨🇳 中文说明 / Chinese Overview

**PerformanceImprove (v0.8.1) — 更短的加载时间，更长的寿命**

专为《开拓者：正义之怒》v2.7.0x 打造的 UMM + Harmony 优化与诊断套件。提供中英文双语分组 UI（`Ctrl + F10`）；自 **0.8.0** 起，**全部 18 项性能优化开箱默认开启**，仅兼容排查/调试开关（如 `LegacySaveEnchantmentTolerance`、`DebugReloadAreaKey`、`Npc.ProfileOnly`）默认保持关闭。

### v0.8.1 关键修复
*   **修复 `LazyPlaceholderLevelUp` 导致胡尔伦（`Hurlun_DH`）等带负面等级/Buff 占位 NPC 提前暴毙的问题**：对存活占位 NPC 启用保守 `BlueprintBuff` 白名单与递归 `AddFacts` 筛查（含 `DeathOnLevelStacks`、负值生命修正、模板及未知/第三方 Mod 非空 Buff 一律不延迟），将 `OnIsInGameChanged` 改为前置拦截，统一通过 `Rulebook.AssignSource` 在抗性/豁免/免疫结算前补激活，并改用 `ModifiableValue.Modifier` 血量护盾且在补激活后补发 `IUnitInitializedHandler` 重算难度血量倍率与补穿熟练度装备。

### v0.8.0 主要新增与实测收益（50–52 Mod 本机环境）
*   **开卡 / 升级界面与鼠标滚轮丝滑滚动（`FastCharGenAndLevelUp`，默认开）**：批处理 `UpdatePreview` 深拷贝、复用推荐标记并跳过重复搜索重建；根除 `VirtualList` 向上滚轮抢占底部可见视图问题，在滚轮冷却窗内延迟 Tooltip 并抑制阶段 `OnPointerExit` 同步重建，叠加 `InfoSectionVM` 同语义类模板去重。`TooltipDataChanged` 由 **4,855.1 ms（315 次）降至 219.8 ms（13 次）**，`GoUp`（83 次均耗 **0.066 ms**）与 `GoDown`（88 次均耗 **0.065 ms**）表现一致。
*   **动态字体图集与热预热优化（`FastFontRendering`，默认开）**：调整 `TMP_FontAsset` 图集（`36 px` / `2048×2048`）、缓存 `FontMod` 映射、跳过冗余字距重扫并批量预加载缺字，活跃字体预热 `508–515` 字仅需 **67–68 ms**。
*   **蓝图包加速、保存去 GC 与远距探针延后（`FastBlueprintLoading`、`SaveGcSkip`、`DeferDistantReflectionProbes`，默认开）**：`228 MB` 蓝图包内存缓冲耗时 **67–202 ms**、百科标签缓存 **37–73 ms**；跳过保存时主线程同步 `GC.Collect()`；近景反射探针完成后即放行加载界面。
*   **原有核心与长期优化延续（18 项性能优化全部默认开启，仅调试与兼容开关默认关闭）**：缺 TTT 32 MB 老存档读档 **102.8 s → 5.1 s**；DLC2 切图 **9.9 s → 6.6 s**；大内存智能延后卸载使眷泽城重返 **13.95 s → 10.49 s（-24.8%）**；占位 NPC `BecomeUnit` **7,040 ms → 1,499–1,752 ms（-75%～-79%）**；68 颗探针烘焙 **2.35–2.43 s**；增量 GC（3 ms 切片 + `GcGuard` 自动回退）、头像居中重选去重、回世界地图普通死尸精简及商人杂物清理（**清理后无法回购**）。
*   **离线校验**：全部 7 项托管测试套件 **832 项检查** + 独立 NPC 套件 135 项 + `analyze_performance_log.py --selftest` 全部通过，0 警告 / 0 错误。
