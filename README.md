# PerformanceImprove (v0.5.4)

[![Game Version](https://img.shields.io/badge/WotR-2.7.0x-blue.svg)](https://store.steampowered.com/app/1184370/Pathfinder_Wrath_of_the_Righteous/)
[![Mod Loader](https://img.shields.io/badge/Loader-UMM%20%2B%20Harmony-orange.svg)](https://www.nexusmods.com/site/mods/21)
[![Status](https://img.shields.io/badge/Status-Experimental-yellow.svg)](#)

> **Faster save loading, quicker map transitions, lighter Drezen NPC rendering, and cleaner long-playthrough memory for *Pathfinder: Wrath of the Righteous*.**

PerformanceImprove is an experimental Unity Mod Manager (UMM) mod built to cut down frustrating load times and late-game bloat in *Pathfinder: Wrath of the Righteous*. Every feature can be turned on or off independently inside the in-game UMM menu (`Ctrl + F10`).

> [!NOTE]
> **Early Preview:** Please back up your saves before installing. This mod is compatible with *Performance Fixes*, *WrathPatches*, and *ModMenu*.

---

## 📊 Measured Performance

Tested on a local v2.7.0x setup (`52` mods for save-loading tests; a small DLC2 area for map-transition tests). Here is what actually improved speed, what didn't, and what is still awaiting full benchmarks:

| Feature | Default | In-Game Result | Notes / What to Expect |
| :--- | :---: | :--- | :--- |
| **Old-Save Speedup (TabletopTweaks)** | `On` | **~100 s → ~5 s** (~20× faster) | Tested on a 32 MB save made before TabletopTweaks-Core was enabled (real old save: **96.9 s**; A/B copy: **102.8 s → 5.1 s**). Saves already created with TTT active already load in ~**2.2 s** and aren't affected. |
| **Faster Area Transitions** | `On` | **~3.3 s saved** per transition (**9.9 s → 6.6 s**) | Measured on DLC2 map transitions. Even in lightly modded games, the skipped duplicate cleanup step typically cost ~2.7–2.9 s every time you changed areas. |
| **Extra Cleanup Skip on Save Reload** | `Off` | **~3.4 s saved** per reload (**11.2 s → 7.9 s**) | Optional toggle (`SkipFirstCleanupOnSaveLoad`, requires 12 GB+ RAM). DLC2 memory peak was **3.90 GB vs 3.87 GB**, but large hubs like Drezen haven't been tested yet. |
| **Texture Queue Boost** | `Off` | **4.6–5.2 s (On)** vs **4.8–5.2 s (Off)** | Tested across 6 fresh launches — **no real speedup**, so it is off by default in 0.5.4. |
| **Drezen NPC Models On-Demand** | `On` | **28/28** distant NPCs deferred & restored smoothly | Functionally verified in-game (0.5.4 also fixed a loading-screen pre-warm bug). Full before/after Drezen load-time & VRAM benchmark pending. |
| **Level-Up / Respec Memory Cleanup** | `On` | **21/21** UI hooks cleaned up on close | Prevents gradual memory buildup during heavy respec/level-up sessions (baseline grew leftover objects 4 → 18). Not an instant FPS booster. |
| **Sold-Junk Cleanup** | `On` | Keeps late-game vendor shops clean | Passed 40 offline safety checks; targets long-campaign shop lag rather than single-trade speed. **No buyback.** |

> [!TIP]
> The very first save load right after launching the game is always ~**10 seconds** slower than reloading later in the same session — that is normal game startup overhead, not caused by this mod.

### How to check timings on your own mod setup
1. Leave **Session Diagnostics** turned `On`.
2. Load a save or switch areas, then check `Mods/PerformanceImprove/Logs/perf-*.jsonl` or look for `Loading is ended` in `GameLogFull.txt`.
3. To do a quick A/B comparison on any map, you can enable `DebugReloadAreaKey` in UMM (`Ctrl + F10`) and press `F11` to reload the current map without saving, once with a feature On and once Off.

---

## ⚡ Features

### Core Modules (Default: On)

| Feature | Description |
| :--- | :--- |
| **Old-Save Speedup for TabletopTweaks** | Stops TabletopTweaks-Core from re-scanning and rewriting hundreds of unrelated save files every time you load an older save. Files that actually contain TTT data still update normally. |
| **Drezen NPC Models On-Demand** | Delays loading 3D character models for distant NPCs when entering regular Drezen, while keeping quests, dialogue, and scripts working. Models load in smoothly when your party or camera comes within 45 m. *(Party members, pets, companions, special rigs, cutscenes, combat units, and story-altered Drezen are excluded.)* |
| **Level-Up / Respec Memory Cleanup** | Cleans up leftover UI references after closing level-up, character creation, or respec windows, preventing memory creep without causing garbage-collection hitches. |
| **Faster Area Transitions** | Skips a redundant duplicate asset-cleanup step when traveling between maps. Save loading keeps both cleanup steps by default. |
| **Sold-Item Cleanup** | Automatically clears safe, stackable junk items sold to merchants after payment completes so vendor inventories don't bloat late-game. Quest items, unique/named gear, unidentified items, unknown mod items, non-stackable gear, and original shop stock are kept. |
| **Session Diagnostics** | Saves loading timings, UI timing stats, and memory snapshots to `Mods/PerformanceImprove/Logs/perf-*.jsonl` (32 MiB cap per session). |

> [!WARNING]
> **Sold-Item Cleanup is irreversible:** cleared junk items **cannot** be bought back. Turn this option off in UMM if you use merchants for storage or rely on buyback.

### Optional / Experimental Toggles (Default: Off)

*   `SkipFirstCleanupOnSaveLoad`: Also skips the first cleanup pass when loading a save (12 GB+ RAM only; saves ~3.4 s on small maps, large-map RAM impact untested).
*   `FastTextureWait`: Steps the character texture queue faster during loading screens (tested with no measurable speedup; off by default in 0.5.4).
*   `LegacySaveEnchantmentTolerance`: Helps very old saves bypass an outdated item-enchantment error during loading (keep off in normal play so real bugs aren't hidden).
*   `SpellbookCopyFast`: Experimental tweak to skip re-copying already-known spells in character/level-up previews (requires Diagnostics On).
*   `DebugReloadAreaKey`: Pressing `F11` reloads the current area without saving for quick before/after load timing tests.

---

## 📦 Installation & Updating

1. **Back up your saves** first:  
   `%UserProfile%\AppData\LocalLow\Owlcat Games\Pathfinder Wrath Of The Righteous\Saved Games`
2. Drop the release `.zip` into [Unity Mod Manager](https://www.nexusmods.com/site/mods/21), or extract the `PerformanceImprove` folder into `<GameDirectory>/Mods/`.
3. Remove any older standalone `WrathLifecycleFix`, `WrathDeferredNpcViews`, or `WrathPerformanceLab` folders if present (all features are merged here).
4. Launch the game, press `Ctrl + F10`, verify version **0.5.4**, and adjust toggles as desired.

*   **Updating:** Overwrite the mod files, keeping `Mods/PerformanceImprove/Settings.xml` and `Logs/` if you want to keep your settings and logs.
*   **Uninstalling:** Delete `Mods/PerformanceImprove/`. *(Removing the mod does not bring back items already purged by Sold-Item Cleanup; load an earlier save if needed.)*

---

## 🛠️ Bug Reporting

Please include:
1. Game version, mod version (`0.5.4`), and your `Mods/PerformanceImprove/Settings.xml`.
2. Steps to reproduce the issue.
3. The session log from `Mods/PerformanceImprove/Logs/perf-*.jsonl` (and `Player.log` if something crashed).

> [!NOTE]
> Diagnostic logs include your active mod list to help diagnose conflicts. Please review before sharing publicly.

---

<details>
<summary><b>Technical Details & Changelog (For Modders / Developers)</b></summary>

*   **Game Target:** Built and verified against WotR **v2.7.0x** (`Assembly-CSharp.dll` SHA256 `2cb7160b7154d4ffacc77b9c51b1eb26199e1294300f04fdfc073367b2ef8953`). Checked against *!ManyModsPerformanceFix*, *WrathPatches*, and *ModMenu* for zero overlapping Harmony targets on `JsonUpgradeSystem.Upgrade`, `Game.LoadArea`, and `LoadingProcess.StartLoadingProcess`.
*   **Validation:** Runs 6 managed test suites against `PerformanceImprove.dll` — **364 independent checks** (32 lifecycle, 57 NPC views, 22 integration, 40 merchant, 35 diagnostics, 178 load cleanup) with 0 warnings/errors, plus 49-mod startup verification (`~0.67–0.73 s` init, `0` missing probes).
*   **v0.5.4:** Fixed Drezen loading-screen warmup regression by intercepting `<AfterSceneLoaderFinishedArea>d__*` in `LoadingProcess.StartLoadingProcess` (avoiding retail `LoadArea` inlining); decoupled `SkipDuplicateLoadCleanup` from the other 4 load sub-switches via `AnyLoadFeatureEnabled`; removed redundant `UnloadPrefix` and switched `Game.LoadArea` reset to a void `LoadAreaFinalizer`; fixed `Kingmaker.EntitySystem.AreaPersistentState` probe (`0` missing) and removed per-frame `SoundBanksManager.TryToUnloadBanks` (`1.48M` calls / `5.28 s` overhead in a 7 h run); fixed `LogSink` reopen to append and guarded NaN/Infinity; flushed `BoundedCsv` headers immediately; changed `FastTextureWait` and `LegacySaveEnchantmentTolerance` defaults to `false`.
*   **v0.5.3:** Intercepted `<UnloadUnusedAssetsCoroutine>d__*` in `LoadingProcess.StartLoadingProcess` (verified A/B on DLC2: normal transition `9.91 s → 6.59 s`, save reload `11.24 s → 7.85 s`); added `DebugReloadAreaKey` (`F11`) and `LegacySaveEnchantmentTolerance`.
*   **v0.5.2:** Added `SkipNoOpSaveUpgrades` Harmony prefix on `JsonUpgradeSystem.Upgrade` for TabletopTweaks `-117` migration (`102.83 s → 5.09 s` on affected 32 MB pre-TTT save; `333/338` no-op files skipped).
*   **v0.5.1:** Fixed `FastTextureWait` wait window via `LoadingProcess.TickLoading`; 6-run A/B confirmed 903–2,170 extra queue pumps yielded no measurable speedup.

</details>

---

## 🇨🇳 中文说明 / Chinese Overview

**PerformanceImprove — 读档、切图提速与长局内存优化 Mod (v0.5.4)**

专为《开拓者：正义之怒》打造的轻量优化与排查工具 Mod，目标是在不改动游戏规则的前提下缩短读档/过图等待、减轻主城渲染与长局卡顿。所有功能均可在游戏内 UMM 菜单（`Ctrl + F10`）独立开关。

### 实测效果

以下为本机 v2.7.0x 游戏内实测（读档测于 52 Mod 主战役，过图测于 DLC2 小区域）：

| 功能 | 默认 | 游戏内实测结果 | 说明与适用范围 |
| :--- | :---: | :--- | :--- |
| **老存档 TTT 迁移提速** | `开` | **约 100 秒 → 约 5 秒**（约 20 倍） | 针对在未启用 TabletopTweaks-Core 时保存、后又装回 TTT 读取的老存档（32 MB 原老档 96.9 s，对照 102.8 s → 5.1 s）。已带 TTT 标记的新档本来就只需约 2.2 s，不受影响。 |
| **跳过切图重复清理** | `开` | 每次切图省约 **3.3 秒**（**9.9 s → 6.6 s**） | 跳过进出图时游戏连续执行两遍的重复清理。即使只装两三个 Mod，这一步原本也要耗时约 2.7–2.9 秒。 |
| **读档跳过首轮清理** | `关` | 重载读档省约 **3.4 秒**（**11.2 s → 7.9 s**） | 仅 12 GB+ 内存生效。DLC2 小图内存峰值 3.90 GB vs 3.87 GB；眷泽城等大图内存峰值未测，因此默认关闭。 |
| **角色贴图队列加速** | `关` | **4.6–5.2 s（开）** vs **4.8–5.2 s（关）** | 6 次重启对照证实**没有提速效果**，0.5.4 起默认关闭。 |
| **眷泽城 NPC 按需加载** | `开` | 实机验证 **28/28** 正常延迟与恢复 | 0.5.4 修复了此前加载屏预热未生效的回退；完整进城耗时与显存 A/B 待测。 |
| **升级/洗点内存清理** | `开` | 实机验证 **21/21** 关闭即释放 | 修前洗点对照曾导致残留对象从 4 涨到 18；主要防止长局越玩越卡，不直接拉高瞬时帧率。 |
| **商人杂物精简** | `开` | 防止后期商人库存膨胀卡顿 | 通过 40 项安全检查；不宣称单次交易加速。**清理后无法回购。** |

*提示：刚打开游戏后的第一次读档，本身会比同一局后续读档多约 10 秒初始化耗时，属于游戏正常现象；想自己测速可保留诊断日志，在 `Mods/PerformanceImprove/Logs/perf-*.jsonl` 或 `GameLogFull.txt` 的 `Loading is ended` 查看耗时（也可打开 `DebugReloadAreaKey` 按 `F11` 不存档重载当前地图对比）。*

### 主要功能
*   **老存档 TTT 迁移提速**：装有 TabletopTweaks-Core 时，避免读取早年老存档每次都要全盘重写几百个无关文件。
*   **眷泽城 NPC 按需加载**：在普通眷泽城先不加载远处非关键 NPC 的 3D 模型，队伍或视角靠近 45 米内再平滑加载（队友、宠物、特殊模型、过场、对话、战斗单位和剧情版眷泽城均完全排除）。
*   **升级/洗点内存清理**：关闭开卡、洗点或升级界面后自动清理遗留引用，不触发强制掉帧垃圾回收。
*   **跳过切图重复清理**：常规进出图跳过第二遍重复清理；读档默认保留双重清理以保证稳妥。
*   **商人售出物精简**：成交后清理普通可堆叠杂物，保留任务、独特/命名、未鉴定物品与商人原库存。**注意：清理后无法回购，把商人当仓库用请关闭。**
*   **会话性能日志**：输出过图、UI 耗时和内存采样到本地日志，方便自测或反馈问题。
*   **默认关闭的可选开关**：`SkipFirstCleanupOnSaveLoad`（读档跳首次清理）、`FastTextureWait`（贴图加速，已实测无收益）、`LegacySaveEnchantmentTolerance`（早年老存档附魔报错容错，正常游玩建议保持关闭）、`SpellbookCopyFast`（法术书复制实验开关）、`DebugReloadAreaKey`（`F11` 测速键）。

### 注意事项
*   适配游戏版本 **2.7.0x**，与 *Performance Fixes*、*WrathPatches*、*ModMenu* 兼容；若装过旧版独立 `WrathLifecycleFix` / `WrathDeferredNpcViews` / `WrathPerformanceLab` 请先删除。
*   更新时保留 `Settings.xml` 与 `Logs/` 即可沿用个人配置。
