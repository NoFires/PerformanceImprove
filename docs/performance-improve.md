# PerformanceImprove 0.7.0

Pathfinder: Wrath of the Righteous 的 UMM + Harmony 性能优化与诊断套件。当前面向 **v2.7.0x** 程序集（`Assembly-CSharp.dll` SHA256 `2cb7160b7154d4ffacc77b9c51b1eb26199e1294300f04fdfc073367b2ef8953`），所有功能均有独立开关，游戏内 UMM 菜单（`Ctrl + F10`）支持中英文实时切换（`UiLanguage`: `auto` / `zh` / `en`）。

为保证保守兼容，**核心基础模块默认开启，其余 0.6/0.7 新增与实验特性默认全部关闭（`false`）**，可按硬件与需求在菜单中勾选。

## 核心功能（默认开启）

- **升级/洗点/开卡订阅清理（`LifecycleCleanup`，默认开）**：保存控制器遗失的 UniRx 订阅句柄，在原 `Stop` 回调完成且 `Stopped=true` 后释放；不强制 GC，保持原异常、重入与通知顺序（实机验证 `21/21` 关闭即释放）。
- **NPC 模型按需延迟加载（`DeferredNpcViews`，默认开）**：在眷泽城延后远处非玩家 NPC 完整模型，保留逻辑实体与任务触发，45 米队伍/镜头半径自动预热恢复；队友、宠物、特殊外观、游荡 NPC、过场、对话、战斗及剧情变体地图排除。
- **商人已成交杂物清理（`MerchantSaleCleanup`，默认开）**：仅清理玩家已成交的可堆叠普通杂物；保留独特/命名、任务、钥匙/文书、未鉴定、未知 Mod 物品、非堆叠装备与商人原库存（`ApprovedItems.json`）。**注意：清理后无法回购**。
- **普通切图跳过重复清理（`SkipDuplicateLoadCleanup`，默认开）**：在非读档区域切换中，通过拦截 `LoadingProcess.StartLoadingProcess` 跳过第二次冗余的 `UnloadUnusedAssetsCoroutine`（DLC2 实测省约 **3.3 s**，读档仍保留双重清理）。
- **读档跳过无效 TTT -117 迁移（`SkipNoOpSaveUpgrades`，默认开）**：对不含 `"TabletopTweaks"` 字样、且升级链只有 `TabletopTweaks.Core.SaveUpgrades.TabletopTweaksMigration` 的存档 JSON 直接返回原文，跳过 `JObject.Parse`、全树遍历与强制 GC（32 MB 未带 `-117` 老存档实测 **102.83 s → 5.09 s**，跳过 `333/338` 文件；带标记新档无影响）。
- **会话性能诊断（`Diagnostics`，默认开）**：记录过图阶段耗时、UI 延迟、方法统计、反射烘焙与 Unity/Mono 内存采样到 `Mods/PerformanceImprove/Logs/perf-*.jsonl`（默认 32 MiB 上限）。

## 新增可选与实验优化（默认关闭）

可在游戏内 `Ctrl + F10` 打开 `PerformanceImprove` 分组菜单按需启用：

### 1. 读图与切图加速
- **`DeferAreaAssetUnload`（≥16 GB 内存，默认关）**：当系统内存 ≥ 16 GB、Unity Reserved < 4 GiB、Mono 堆 < 3 GiB、非 `forceUnload` 且目标不是大地图时，智能延后常规区域切换的第 1 次 `UnloadUnusedAssetsCoroutine`（最多连续跳过 3 次；进入大地图、超出阈值或第 4 次时自动重置并完整清理）。50 Mod 眷泽城实测：首次进城 **17.59 s → 14.73 s（-2.86 s）**，大地图重返眷泽城 **13.95 s → 10.49 s（-3.46 s / -24.8%）**，Unity Reserved 峰值仅 **2.07 GiB**、Mono 堆峰值 **2.08 GiB**。
- **`FastReflectionProbeBake`（默认关）**：读图烘焙 `ReflectionProbe` 时临时切换为 `AllFacesAtOnce` 并解除 VSync 上限，结束后（或触发 15 s 看门狗/卸载时）恢复原设置。实机 68 颗实时探针烘焙耗时 **2.35–2.43 s**（204 帧，均帧 **11.5–11.9 ms**）。
- **`SkipFirstCleanupOnSaveLoad`（≥12 GB 内存，默认关）**：读档时跳过首次资源清理，保留读档完成后的第二次完整清理（DLC2 实测 **11.24 s → 7.85 s**）。
- **启动期第三方 Mod 优化（需重启生效，默认关）**：
  - `DeferCustomNpcPortraitsScan`：延迟 `CustomNpcPortraits.popUnitNames()` 启动全库扫描（若对方开启 `SwarmRiddance` 则自动回退原版），改为打开其 UMM 设置页时按需补扫（打开时耗时 ~22 ms）。
  - `FastCodexLibBpCache`：将 `CodexLib.BpCache` 启动期及后续注册中的 O(N²) 列表线性去重替换为 O(1) `HashSet` 并预分配容量（实机 31,649 条蓝图加载耗时 ~3.36 s）。

### 2. NPC 与主城扩展
- **`Npc.DeferPlaceholders` & `Npc.AllPeacefulAreas`（默认关）**：将按需延迟扩展到 `UnitPlaceholderEntityData` 占位 NPC 及其他和平非敌对区域（自动排除游荡 NPC `UnitPartRoaming`、过场、对话、战斗与剧情围城图），并在游玩期加入帧耗时、图集队列与 DXT 压缩背压限流。
- **`LazyPlaceholderLevelUp`（默认关）**：在恢复隐藏、彻底死亡及脱战非敌对主城路人占位符时延后 `AddClassLevels`，仅在进入对话、检视、入战、切换阵营、复活或完整序列化前按需补升级。50 Mod 眷泽城实测：`UnitPlaceholderEntityData.BecomeUnit` 累计耗时从 **7,040.3 ms 降至 1,499.2–1,751.7 ms（约 -75%～-79%）**。

### 3. 流畅度、内存与长局控制
- **`IncrementalGc`（`IncrementalGcSliceMs=3`，需重启生效，默认关）**：安全接管 `Wrath_Data/boot.config` 中的 `gc-max-time-slice` 并附带 `GcGuard.json` 启动看门狗，若连续两次未正常到达主菜单即异常退出会自动回退关闭增量 GC；菜单内支持在线调整时间片（1–8 ms）。
- **`SmoothSelectionAndOvertips`（默认关）**：修复战斗/移动时反复点选已选中单位头像居中镜头导致的冗余 `EventBus` 全队重选广播与技能栏全量重扫（镜头居中保持正常），跳过隐藏非友方 NPC 头顶 Overtip 位移 Tween，并在创建新 Tween 前清理 5 个子对象上重叠的 `DOTween`。
- **`CleanDeadCorpsesOnWorldMap`（默认关）**：仅在离开普通可游玩区域**返回世界地图**、卸载暂存旧区域数据时（不影响常规快速存档/手动存档），自动剔除已彻底死亡且身上仅含已验证普通物品（`ApprovedItems.json`）的非关键尸体与占位尸体；严格保留队友、宠物、核心 NPC、防腐烂/不死单位、可交互尸体、商人/捏脸及任何独特/命名/任务/未鉴定/不可移除/未知 Mod 战利品。

### 4. 高级兼容与对照工具（默认关）
- `LegacySaveEnchantmentTolerance`：旧存档或卸载 Mod 后附魔上下文为空时跳过 `Dispose` 崩溃阻断（常规游玩建议关闭）。
- `FastTextureWait`：读图等待贴图队列加速（历史 6 次重启对照无实质提速收益，默认关）。
- `SpellbookCopyFast` / `DebugReloadAreaKey`（`F11` 原地无存档重载当前区域测速）。

## 安装、更新与卸载

1. **备份存档**：`%UserProfile%\AppData\LocalLow\Owlcat Games\Pathfinder Wrath Of The Righteous\Saved Games`
2. 将发布压缩包直接拖入 UMM 安装，或解压出 `PerformanceImprove/` 覆盖放入 `<游戏目录>/Mods/`。
3. 若曾安装旧版独立 `WrathLifecycleFix`、`WrathDeferredNpcViews` 或 `WrathPerformanceLab`，请删除旧文件夹。
4. **更新时**保留 `Mods/PerformanceImprove/Settings.xml` 与 `Logs/` 即可沿用个人配置；**卸载时**删除 `Mods/PerformanceImprove/`（如启用过 `IncrementalGc`，建议先在游戏内取消勾选并保存一次以自动清理 `boot.config`）。

## 离线校验与安全边界

- 执行 `scripts/build-performance-improve.ps1` 构建发布包（0 警告 / 0 错误）并运行全部 **7 个托管检查套件（共 690 项检查）**：
  - `WrathLifecycleFix.Checks`：32 项
  - `WrathDeferredNpcViews.Checks`（合入模式）：135 项
  - `PerformanceImprove.Checks`：39 项
  - `PerformanceImprove.MerchantChecks`：40 项
  - `PerformanceImprove.DiagnosticsChecks`：35 项
  - `PerformanceImprove.LoadChecks`：315 项
  - `PerformanceImprove.GcChecks`：94 项
- 另通过独立模式 `WrathDeferredNpcViews.Checks`（135 项）及 `python scripts/analyze_performance_log.py --selftest`。
- 本机 50–52 Mod 实机验证：全部探针缺失为 0，模块运行 0 异常，`GcGuard.json` `UncleanStreak=0`。

## 历史版本摘录

- **v0.7.0**：汇总并正式发布增量 GC 与崩溃回退守护、反射探针加速、占位符按需延迟升级、扩展版占位/和平区域 NPC 延迟、启动期 `CustomNpcPortraits`/`CodexLib` 优化、点选头像重选去重与 Overtip DOTween 清理、回世界地图普通尸体清理、16+ GB 智能切图延后卸载，以及中英文双语分类 UMM 设置界面。
- **v0.5.4**：修复眷泽城加载屏预热回退并解耦加载子开关，修正 `AreaPersistentState` 探针，移除高频音频探针并加固日志落盘。
- **v0.5.3**：改在 `LoadingProcess.StartLoadingProcess` 拦截内联后的 `UnloadUnusedAssetsCoroutine`。
- **v0.5.2**：新增 `SkipNoOpSaveUpgrades` 跳过无效 TabletopTweaks `-117` 迁移。
