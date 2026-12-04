# PerformanceImprove (v0.7.0)

[![Game Version](https://img.shields.io/badge/WotR-2.7.0x-blue.svg)](https://store.steampowered.com/app/1184370/Pathfinder_Wrath_of_the_Righteous/)
[![Mod Loader](https://img.shields.io/badge/Loader-UMM%20%2B%20Harmony-orange.svg)](https://www.nexusmods.com/site/mods/21)
[![Status](https://img.shields.io/badge/Status-Experimental-yellow.svg)](#)

> **Faster save loading, quicker map transitions, smoother town & portrait frames, incremental GC, and cleaner long-playthrough memory for *Pathfinder: Wrath of the Righteous*.**

PerformanceImprove is a Unity Mod Manager (UMM) performance and diagnostic suite for *Pathfinder: Wrath of the Righteous*. Every feature can be toggled independently inside the bilingual (EN / 简体中文) UMM menu (`Ctrl + F10`), and new experimental features default to `Off` for safe opt-in.

> [!NOTE]
> **Please back up your saves before installing.** Compatible with *!ManyModsPerformanceFix*, *WrathPatches*, and *ModMenu*.

---

## 📊 Measured Performance

Tested on a local **v2.7.0x** setup (`50–52` active mods for Drezen / world-map / save-load tests; DLC2 for baseline transition A/B):

| Feature | Default | Measured Result | Notes / What to Expect |
| :--- | :---: | :--- | :--- |
| **Old-Save Speedup (`SkipNoOpSaveUpgrades`)** | `On` | **~100 s → ~5 s** (~20× faster) | Tested on a 32 MB pre-TTT save (`96.9 s` baseline; controlled A/B `102.8 s → 5.1 s`, `333/338` files skipped). Saves with TTT `-117` already load in ~`2.2 s`. |
| **Faster Area Transitions (`SkipDuplicateLoadCleanup`)** | `On` | **~3.3 s saved** per transition (**9.9 s → 6.6 s**) | Skips the duplicate second `UnloadUnusedAssetsCoroutine` pass on normal area transitions. |
| **Smart Area Unload Deferral (`DeferAreaAssetUnload`)** | `Off` | **-2.86 s** / **-3.46 s (-24.8%)** on Drezen transitions | On 16+ GB RAM systems, defers normal transition pass 1 while Unity Reserved < 4 GiB & Mono Heap < 3 GiB (up to 3 consecutive skips; flushes on World Map). Drezen 1st entry `17.59 s → 14.73 s`; World Map → Drezen `13.95 s → 10.49 s` (Reserved peak `2.07 GiB`). |
| **Lazy Placeholder Level-Up (`LazyPlaceholderLevelUp`)** | `Off` | **7,040 ms → 1,499–1,752 ms** (~75–79% faster) | Defers `AddClassLevels` on hidden, dead, and non-hostile hub-crowd `UnitPlaceholderEntityData` until needed (dialog, inspect, combat, faction change, resurrection, serialization). |
| **Fast Reflection Probe Bake (`FastReflectionProbeBake`)** | `Off` | **~2.35–2.43 s** for 68 probes (11.5–11.9 ms/frame) | Temporarily switches loading `ReflectionProbe` baking to `AllFacesAtOnce` and uncaps VSync during loading bakes, restoring settings right after. |
| **Broadened NPC Views (`DeferredNpcViews` + `DeferPlaceholders` / `AllPeacefulAreas`)** | Core `On`, Extended `Off` | Smooth ~54–56 FPS in 50-mod Drezen | Defers distant non-hostile NPC & placeholder views with 45 m proximity/camera prewarm, roaming exclusions, and frame/atlas backpressure throttling. |
| **Startup Mod Optimizations (`DeferCustomNpcPortraitsScan`, `FastCodexLibBpCache`)** | `Off` | Scan deferred (~22 ms on GUI open); `31,649` BPs in `3.36 s` | Defers `CustomNpcPortraits.popUnitNames()` until its UMM menu opens and swaps `CodexLib.BpCache` O(N²) deduplication for O(1) `HashSet`. |
| **Portrait Reselection & Overtip Guard (`SmoothSelectionAndOvertips`)** | `Off` | Prevents redundant `EventBus` & tween buildup | Skips redundant single-unit reselection broadcasts while preserving camera centering, guards hidden non-party overtips, and kills overlapping child DOTweens. |
| **Incremental GC (`IncrementalGc`, 3 ms slice)** | `Off` | Smooths GC stutter via `boot.config` + crash guard | Manages `gc-max-time-slice` cleanly with `GcGuard.json` automatic 2-crash rollback. |
| **World-Map Corpse Cleanup (`CleanDeadCorpsesOnWorldMap`)** | `Off` | Shrinks area stash JSON safely | Drops finally-dead non-essential corpses & placeholders carrying only verified ordinary items (`ApprovedItems.json`) when leaving an area for the World Map. |
| **Extra Cleanup Skip on Save Reload (`SkipFirstCleanupOnSaveLoad`)** | `Off` | **~3.4 s saved** per reload (**11.2 s → 7.9 s**) | Requires 12 GB+ RAM; skips pass 1 cleanup during save loads while keeping final pass 2. |
| **Level-Up / Respec & Merchant Junk Cleanup** | `On` | **21/21** hooks freed; clean vendor lists | Prevents respec memory creep and late-game merchant bloat (**purged sold junk cannot be bought back**). |

> [!TIP]
> The very first save load after launching the game is naturally ~10 seconds slower than subsequent loads in the same session due to initial Unity/shader setup.

---

## ⚡ Features

### Core Modules (Default: On)
- **Old-Save Speedup for TabletopTweaks (`SkipNoOpSaveUpgrades`)**: Skips the TTT `-117` migration for save JSON files that contain no `TabletopTweaks` type names.
- **Drezen NPC Models On-Demand (`DeferredNpcViews`)**: Defers 3D views for distant non-hostile NPCs on entry and restores them smoothly within 45 m (party/pets/companions/roaming/cutscenes/combat/siege excluded).
- **Level-Up / Respec Memory Cleanup (`LifecycleCleanup`)**: Releases captured UniRx subscriptions after `Stopped=true` finishes, preventing respec/chargen accumulation.
- **Faster Area Transitions (`SkipDuplicateLoadCleanup`)**: Skips the duplicate second `UnloadUnusedAssetsCoroutine` queued during normal map transitions.
- **Sold-Item Cleanup (`MerchantSaleCleanup`)**: Automatically clears safe, stackable junk sold by the player after trade completion (**cannot be bought back**). Keeps quest items, unique/named gear, unidentified items, unknown mod items, non-stackable gear, and native stock.
- **Session Diagnostics (`Diagnostics`)**: Logs timings, probe bakes, and memory snapshots to `Mods/PerformanceImprove/Logs/perf-*.jsonl` (32 MiB cap).

### Optional & Experimental Toggles (Default: Off, Enable in `Ctrl + F10`)
- **`DeferAreaAssetUnload`**: On 16+ GB RAM systems, defers normal area-transition pass 1 `UnloadUnusedAssets` while Unity Reserved < 4 GiB and Mono Heap < 3 GiB (max 3 consecutive skips; always flushes on World Map).
- **`FastReflectionProbeBake`**: Switches loading probe bakes to `AllFacesAtOnce` with VSync temporarily uncapped.
- **`LazyPlaceholderLevelUp`**: Defers `AddClassLevels` on hidden/dead/non-hostile hub-crowd placeholders until needed.
- **`Npc.DeferPlaceholders` & `Npc.AllPeacefulAreas`**: Extends deferred NPC models to placeholders and peaceful non-hostile areas with frame-time and atlas/DXT backpressure throttling.
- **`DeferCustomNpcPortraitsScan` & `FastCodexLibBpCache`** *(restart required)*: Speeds up third-party mod startup blueprint scans without altering cached blueprint contents.
- **`IncrementalGc` (`IncrementalGcSliceMs`)** *(restart required)*: Enables Unity incremental GC (`gc-max-time-slice`) in `Wrath_Data/boot.config` with automatic 2-crash rollback protection (`GcGuard.json`).
- **`SmoothSelectionAndOvertips`**: Eliminates redundant single-unit reselection storms on repeated portrait clicks and cleans up overlapping overtip DOTweens.
- **`CleanDeadCorpsesOnWorldMap`**: Removes ordinary finally-dead corpses (carrying only verified vendor-safe junk) when leaving playable areas for the World Map; saves, companions, pets, essential/interactive units, vendors/dolls, and all special/unique/quest/unidentified/mod items are strictly preserved.
- **`SkipFirstCleanupOnSaveLoad`**, **`LegacySaveEnchantmentTolerance`**, **`FastTextureWait`**, **`SpellbookCopyFast`**, **`DebugReloadAreaKey`** (`F11` area reload benchmark key), and **`UiLanguage`** (`auto` / `zh` / `en`).

---

## 📦 Installation & Updating

1. **Back up your saves** first:  
   `%UserProfile%\AppData\LocalLow\Owlcat Games\Pathfinder Wrath Of The Righteous\Saved Games`
2. Drop `PerformanceImprove-0.7.0.zip` into [Unity Mod Manager](https://www.nexusmods.com/site/mods/21), or extract the `PerformanceImprove` folder into `<GameDirectory>/Mods/`.
3. Remove any older standalone `WrathLifecycleFix`, `WrathDeferredNpcViews`, or `WrathPerformanceLab` folders if present.
4. Launch the game, press `Ctrl + F10`, verify version **0.7.0**, and opt into any optional/experimental features you want.

*   **Updating:** Overwrite the mod files, keeping `Mods/PerformanceImprove/Settings.xml`, `GcGuard.json`, and `Logs/` if you want to preserve settings and logs.
*   **Uninstalling:** If you enabled `IncrementalGc`, uncheck it in UMM and click Save once before deleting `Mods/PerformanceImprove/` (so `boot.config` is cleaned up automatically).

---

## 🛠️ Validation & Bug Reporting

*   Verified offline against WotR **v2.7.0x** (`Assembly-CSharp.dll` SHA256 `2cb7160b7154d4ffacc77b9c51b1eb26199e1294300f04fdfc073367b2ef8953`): **690 managed checks across 7 suites** (32 lifecycle, 135 NPC views, 39 integration/UI/L10n, 40 merchant, 35 diagnostics, 315 load cleanup, 94 GC & reflection bake) + standalone `WrathDeferredNpcViews.Checks` (135) + `analyze_performance_log.py --selftest`, **0 warnings / 0 errors**.
*   When reporting issues, please attach your game/mod version (`0.7.0`), `Settings.xml`, `Logs/perf-*.jsonl`, and `Player.log` (note that logs list active mods).

---

## 🇨🇳 中文说明 / Chinese Overview

**PerformanceImprove — 读档、切图提速与运行流畅度优化套件 (v0.7.0)**

专为《开拓者：正义之怒》v2.7.0x 打造的 UMM + Harmony 优化与诊断套件。提供中英文双语分组 UI（`Ctrl + F10`），核心基础功能默认开启，其余 0.6/0.7 新增与实验功能默认关闭，可在游戏内按需勾选开启。

### 主要实测收益（50–52 Mod 本机环境）
*   **老存档 TTT -117 迁移跳过（默认开）**：未启用 TTT 保存的 32 MB 老存档读档 **102.8 s → 5.1 s**（跳过 333/338 文件）。
*   **跳过切图重复清理（默认开）**：DLC2 普通切换省约 **3.3 s**（**9.9 s → 6.6 s**）。
*   **大内存切小图智能延后卸载（`DeferAreaAssetUnload`，≥16 GB，默认关）**：Unity Reserved < 4 GiB 且 Mono 堆 < 3 GiB 时延后普通切图第 1 次资源清理（最多连跳 3 次，进大地图自动清干净并重置）。实测首次进眷泽城 **17.59 s → 14.73 s（-2.86 s）**，大地图重返眷泽城 **13.95 s → 10.49 s（-3.46 s / -24.8%）**，Unity Reserved 峰值 **2.07 GiB**。
*   **占位 NPC 延迟升级（`LazyPlaceholderLevelUp`，默认关）**：`UnitPlaceholderEntityData.BecomeUnit` 总耗时从 **7,040 ms 降至 1,499–1,752 ms（-75%～-79%）**。
*   **反射探针烘焙加速（`FastReflectionProbeBake`，默认关）**：加载期间切为 `AllFacesAtOnce` 并临时解除 VSync，眷泽城 68 颗实时探针烘焙耗时 **2.35–2.43 s**。
*   **扩展版 NPC 按需加载（`Npc.DeferPlaceholders` / `AllPeacefulAreas`，默认关）**：支持和平区域与占位 NPC 延迟，排除游荡 NPC、剧情图、过场与战斗，并带帧率/贴图队列背压节流，眷泽城稳定 **~54–56 FPS**。
*   **启动期第三方 Mod 优化（默认关）**：延迟 `CustomNpcPortraits.popUnitNames()` 启动扫描至打开菜单时（~22 ms）；将 `CodexLib.BpCache` O(N²) 查重改为 O(1) `HashSet`（31,649 条蓝图耗时 3.36 s）。
*   **点选头像居中重选去重与头顶 DOTween 清理（`SmoothSelectionAndOvertips`，默认关）**：连点已选中队员头像居中时跳过重复全队广播（居中正常生效），抑制隐藏 NPC 头顶 Tween 与旧动画叠加。
*   **增量 GC + 崩溃守护（`IncrementalGc`，3 ms 切片，默认关）**：管理 `Wrath_Data/boot.config`，连续 2 次异常退出自动回退关闭。
*   **回世界地图清理普通死尸（`CleanDeadCorpsesOnWorldMap`，默认关）**：离开普通区域进入世界地图暂存时，剔除只含已验证普通物品的彻底死亡普通尸体，严格保留队友、宠物、重要/交互尸体与所有独特/命名/任务/未鉴定/不可移除/未知 Mod 装备，且不影响常规存档。
*   **离线校验**：全部 7 项托管测试套件 **690 项检查** + 独立 NPC 套件 135 项 + 日志工具自检全部通过，0 警告 / 0 错误。
