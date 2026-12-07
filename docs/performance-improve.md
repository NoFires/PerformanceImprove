# PerformanceImprove 0.8.1

> **更短的加载时间，更长的寿命**

Pathfinder: Wrath of the Righteous 的 UMM + Harmony 性能优化与诊断套件。当前面向 **v2.7.0x** 程序集（`Assembly-CSharp.dll` SHA256 `2cb7160b7154d4ffacc77b9c51b1eb26199e1294300f04fdfc073367b2ef8953`），所有功能均有独立开关，游戏内 UMM 菜单（`Ctrl + F10`）支持中英文实时切换（`UiLanguage`: `auto` / `zh` / `en`）。

自 **0.8.0** 起，**全部 18 项性能优化功能开箱默认开启（`true`）**；仅风险调试/排查兼容开关（`LegacySaveEnchantmentTolerance`、`DebugReloadAreaKey`、`Npc.ProfileOnly`、`IncrementalGcForce`、`IncrementalGcAutoDisabled`）默认保持关闭（`false`），仍可在菜单中按需调整。

## 核心与常规性能优化（0.8.0 默认开启）

- **升级/开卡流畅度与滚轮防抖优化（`FastCharGenAndLevelUp`，0.8.0 新增）**：
  - 批处理切换变体/专长时的 `LevelUpController.UpdatePreview` 全量深拷贝，复用 `RecommendationMarkerVM` 并对搜索栏去重。
  - 优化 `VirtualList` 静止拖拽与 `RectTransform` 增量更新；在 `VirtualListElementsWalker.UpdateUsually` 中过滤仍在视口内的缓冲项，根除向上滚轮滚动抢占底部可见视图并导致重绑定翻倍的不对称卡顿。
  - 在滚轮冷却窗口（`300 ms` / `0.35 s` 防抖，静止悬停保持原版 `0.20 s`）内抑制列表项及阶段面板 `OnPointerExit` 同步重建，并在 `VirtualListElement.DetachView` 时清理残留悬停状态；为 `InfoSectionVM.SetTemplate` 增加同引用及 `TooltipTemplateLevelUp` 语义等价去重。
  - 50+ Mod 实机测试：`InfoSectionView.TooltipDataChanged` 由 **4,855.1 ms（315 次，峰值 351.2 ms）** 降至滚轮测试窗 **219.8 ms（13 次，峰值 91.5 ms）**；`GoUp`（83 次均耗 **0.066 ms**）与 `GoDown`（88 次均耗 **0.065 ms**）持平。
- **动态字体渲染与热预热优化（`FastFontRendering`，0.8.0 新增）**：优化动态 `TMP_FontAsset` 图集规格（`36 px` / `2048×2048`）与 `FontMod` 映射缓存，节流字体磁盘保存、跳过冗余字距（kerning）重扫，批量预加载 `TMP_Text.ParseInputText` 缺字并仅对实际用到的活跃字体预热职业/变体字符（实测 `508–515` 字耗时 **67–68 ms**）。
- **蓝图启动预载加速（`FastBlueprintLoading`，0.8.0 新增）**：开启内存 `.bbp` 包缓冲（`228 MB` 缓冲耗时 **67–202 ms**）、编译类型工厂与 `TypeId` 缓存，并为百科全书标签附加缓存（`18–19` 项耗时 **37–73 ms**）。
- **保存时跳过主线程同步 GC（`SaveGcSkip`，0.8.0 新增）**：跳过 `SaveManager` 保存协程内的主线程同步 `GC.Collect()`。
- **远距反射探针延后与切图烘焙加速（`FastReflectionProbeBake` + `DeferDistantReflectionProbes`）**：加载期将反射探针切换为 `AllFacesAtOnce` 并临时解除 VSync，近景探针完成后先放行进图，远距探针延迟到进图后完成（眷泽城 68 颗实时探针烘焙 **2.35–2.43 s**）。
- **升级/洗点/开卡订阅清理（`LifecycleCleanup`）**：保存控制器遗失的 UniRx 订阅句柄，在原 `Stop` 回调完成且 `Stopped=true` 后释放；保持原异常、重入与通知顺序（实机验证 `21/21` 关闭即释放）。
- **NPC 模型按需延迟加载（`DeferredNpcViews` + `Npc.DeferPlaceholders` + `Npc.AllPeacefulAreas`）**：延后远处非敌对 NPC 与 `UnitPlaceholderEntityData` 占位模型，保留逻辑实体与任务触发，45 米队伍/镜头半径自动预热恢复，并带帧耗时、图集与 DXT 背压节流；队友、宠物、游荡 NPC `UnitPartRoaming`、过场、对话、战斗及剧情围城图排除。
- **商人已成交杂物清理（`MerchantSaleCleanup`）**：仅清理玩家已成交的可堆叠普通杂物；保留独特/命名、任务、钥匙/文书、未鉴定、未知 Mod 物品、非堆叠装备与商人原库存（`ApprovedItems.json`）。**注意：清理后无法回购**。
- **普通切图跳过重复清理与大内存延后卸载（`SkipDuplicateLoadCleanup` + `DeferAreaAssetUnload` + `SkipFirstCleanupOnSaveLoad`）**：跳过普通切图第二次冗余 `UnloadUnusedAssetsCoroutine`（DLC2 省约 **3.3 s**）；≥16 GB 内存在未达阈值且非世界地图时最多连跳 3 次 Pass 1 卸载（首次进眷泽城 **17.59 s → 14.73 s**，大地图重返 **13.95 s → 10.49 s / -24.8%**）。
- **读档跳过无效 TTT -117 迁移（`SkipNoOpSaveUpgrades`）**：对不含 `TabletopTweaks` 的存档条目直接放行，32 MB 老存档实测 **102.83 s → 5.09 s**（跳过 `333/338` 文件）。
- **占位 NPC 延迟升级（`LazyPlaceholderLevelUp`）**：脱战非敌对主城路人/隐藏/死亡占位 NPC 延后 `AddClassLevels`（`BecomeUnit` **7,040.3 ms → 1,499.2–1,751.7 ms**，约 `-75%～-79%`）。
- **启动期第三方 Mod 优化（`DeferCustomNpcPortraitsScan` & `FastCodexLibBpCache`）**：延迟 `CustomNpcPortraits.popUnitNames()` 全扫描并替换 `CodexLib.BpCache` O(N²) 查重为 O(1) `HashSet`；同时在 `GameCompatibility.GetSha256` 加入文件哈希缓存减少诊断耗时。
- **增量 GC 与崩溃回退守护（`IncrementalGc`，3 ms 切片，需重启）**：接管 `Wrath_Data/boot.config` 的 `gc-max-time-slice`，连续 2 次异常启动自动回退关闭。
- **头像重选去重、Overtip 清理与回世界地图尸骸精简（`SmoothSelectionAndOvertips` + `CleanDeadCorpsesOnWorldMap`）**：跳过同角色连点重选广播、隐藏 NPC 头顶 Tween 与普通战利品死尸（不触动正常手动/快速存档与任何特殊物品）。
- **会话性能诊断（`Diagnostics`）**：记录加载、滚动方向、UI 重建、烘焙与内存快照至 `Mods/PerformanceImprove/Logs/perf-*.jsonl`（默认 32 MiB 上限）。

## 安全排查与调试开关（默认关闭）

- `LegacySaveEnchantmentTolerance`：旧存档或卸载 Mod 后附魔上下文为空时跳过 `Dispose` 崩溃阻断（仅旧档报错时启用）。
- `DebugReloadAreaKey`：`F11` 原地无存档重载当前区域测速键。
- `Npc.ProfileOnly`：仅测速不拦截 NPC 视图加载。
- `IncrementalGcForce` / `IncrementalGcAutoDisabled`：增量 GC 强制应用与崩溃回退只读状态标识。

## 安装、更新与卸载

1. **备份存档**：`%UserProfile%\AppData\LocalLow\Owlcat Games\Pathfinder Wrath Of The Righteous\Saved Games`
2. 将发布压缩包直接拖入 UMM 安装，或解压出 `PerformanceImprove/` 覆盖放入 `<游戏目录>/Mods/`。
3. 若曾安装旧版独立 `WrathLifecycleFix`、`WrathDeferredNpcViews` 或 `WrathPerformanceLab`，请删除旧文件夹。
4. **更新时**保留 `Mods/PerformanceImprove/Settings.xml` 与 `Logs/` 即可沿用个人配置；**卸载时**删除 `Mods/PerformanceImprove/`（如启用过 `IncrementalGc`，建议先在游戏内取消勾选并保存一次以自动清理 `boot.config`）。

## 离线校验与安全边界

- 执行 `scripts/build-performance-improve.ps1` 构建发布包（0 警告 / 0 错误）并运行全部 **7 个托管检查套件（共 832 项检查）**：
  - `WrathLifecycleFix.Checks`：32 项
  - `WrathDeferredNpcViews.Checks`（合入模式）：135 项
  - `PerformanceImprove.Checks`：39 项
  - `PerformanceImprove.MerchantChecks`：40 项
  - `PerformanceImprove.DiagnosticsChecks`：35 项
  - `PerformanceImprove.LoadChecks`：457 项
  - `PerformanceImprove.GcChecks`：94 项
- 另通过独立模式 `WrathDeferredNpcViews.Checks`（135 项）及 `python scripts/analyze_performance_log.py --selftest`。
- 本机 50–52 Mod 实机验证：全部探针缺失为 0，`PerformanceImprove` 相关异常 0 次，`GcGuard.json` `UncleanStreak=0`。

## 历史版本摘录

- **v0.8.1**：修复 `LazyPlaceholderLevelUp` 对携带 `TemporaryNegativeLevelO`（含 `DeathOnLevelStacks`）等 Buff 的占位 NPC（如第一章酒馆防卫战前的 `Hurlun_DH`）延迟升级导致提前判死的严重 Bug；升级为保守 `BlueprintBuff` 白名单 + 递归 `AddFacts` 筛查，将 `OnIsInGameChanged` 改为前置补激活，以 `Rulebook.AssignSource` 统一前置拦截所有规则事件，改用不污染 `BaseValue` 的 `Modifier` 临时血量护盾，并在 `Materialize` 后补发 `IUnitInitializedHandler` 重算难度血量倍率及无重复补穿熟练度装备。
- **v0.8.0**：新增开卡/升级预览批处理与 `VirtualList` 向上滚动防抢占/滚轮 Tooltip 防抖/语义去重（`FastCharGenAndLevelUp`）、动态字体图集与预热加速（`FastFontRendering`）、蓝图包内存缓冲与标签缓存（`FastBlueprintLoading`）、保存跳过主线程同步 GC（`SaveGcSkip`）、远距反射探针延后（`DeferDistantReflectionProbes`）及 SHA256 缓存；18 项性能优化全部开箱默认开启（调试与安全兼容开关保持关闭）。
- **v0.7.0**：汇总并正式发布增量 GC 与崩溃回退守护、反射探针加速、占位符按需延迟升级、扩展版占位/和平区域 NPC 延迟、启动期 `CustomNpcPortraits`/`CodexLib` 优化、点选头像重选去重与 Overtip DOTween 清理、回世界地图普通尸体清理、16+ GB 智能切图延后卸载，以及中英文双语分类 UMM 设置界面。
- **v0.5.4**：修复眷泽城加载屏预热回退并解耦加载子开关，修正 `AreaPersistentState` 探针，移除高频音频探针并加固日志落盘。
- **v0.5.3**：改在 `LoadingProcess.StartLoadingProcess` 拦截内联后的 `UnloadUnusedAssetsCoroutine`。
- **v0.5.2**：新增 `SkipNoOpSaveUpgrades` 跳过无效 TabletopTweaks `-117` 迁移。
