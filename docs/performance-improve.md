# PerformanceImprove 0.10.0

> **更短的加载时间，更长的寿命**

Pathfinder: Wrath of the Righteous 的 UMM + Harmony 性能优化与诊断套件。当前面向 **v2.7.0x** 程序集（`Assembly-CSharp.dll` SHA256 `2cb7160b7154d4ffacc77b9c51b1eb26199e1294300f04fdfc073367b2ef8953`），所有功能均有独立开关，游戏内 UMM 菜单（`Ctrl + F10`）支持中英文实时切换（`UiLanguage`: `auto` / `zh` / `en`）。

**升级时沿用旧配置，安装前请备份存档。** 新增的后台预热调节与内存增长保护默认开启。图集复用、头像加速、NPC 详情和模组计时默认关闭。商人杂物和世界地图尸体清理沿用原设置，清理后无法通过切换预设恢复物品。

## 0.10.0 使用指南

在菜单顶部选择预设。首次切换会保留当前选项，连续换档仍可点「恢复自定义」返回该快照。点 Save 后快照可跨重启保留。诊断开启时，切换预设会开始新的测量分段。

| 预设 | 清理和职业升级 | 模型范围及预热半径 | 贴图推进与实验功能 |
|---|---|---|---|
| 保守 | 保留读档和切图首轮清理、存档 GC、原版升级 | 仅平民，55 米 | 关闭额外推进和三项实验 |
| 均衡 | 允许在保护条件下跳过首轮清理和存档 GC，按需升级 | 所有符合条件的非队友，45 米 | 推进参数 4，关闭三项实验 |
| 激进 | 同均衡 | 所有符合条件的非队友，35 米 | 推进参数 6，开启图集、头像和进展页实验 |

三档均开启自适应预热。模型总开关、重复清理开关、法术书、日志、增量 GC、商人和尸体清理保持个人设置。头像优化依赖 CustomNpcPortraits，修改后请保存并重启。实验选项可单独关闭，详见[加载规则](load-cleanup.md)。

| 需求 | 设置和行为 |
|---|---|
| 减少远处平民的模型开销 | 关闭「覆盖所有非队友 NPC」后，根据单位当前的和平阵营判断平民。生成、已在场和占位模型使用同一规则。保留距离、剧情、过场、漫游、战斗等限制。 |
| 避免占位单位缺失等级 | 「按需延迟占位 NPC 职业升级」和模型开关独立。职业、专长或初始状态不满足条件时交给游戏立即升级。 |
| 查看哪些 NPC 被延迟 | 展开 NPC 详情。按页查看模型、等级和触发原因，最近记录保留 16 条。未知等级显示问号。关闭后清空记录。 |
| 减少法术书重复工作 | `SpellbookCopyFast` 默认开。预览复制期间索引较长的已知法术和特殊列表。列表变化时重新判断，保留学习通知及神话法术处理。关闭日志仍有效。 |
| 减少汉字首次显示卡顿 | `FastFontRendering` 将职业界面的字体预热拆成每批最多 24 个字形，保留即时缺字处理。 |
| 加快打开角色进展页 | 试用 `FastProgressionPanel`，默认关。跳过过早刷新，复用输入相同的普通职业行。人物、专长、职业或原型变化时重新检查。 |
| 排查长帧 | 在「帧时间对照」里展开最近卡顿与区域内存，观察 ≥100 ms 帧的加载阶段、GC、NPC 工作和已监测的主线程调用。同期事件只能帮助定位线索。 |
| 比较模组耗时 | 独立打开 `ModTimings`，查看 UMM 启动耗时和其他模组更新回调耗时前五。运行排行不含 Harmony 补丁、绘制与后台工作。 |
| 比较两轮帧时间 | 展开「帧时间对照」，预热后点「结束本段并开始下一段」。菜单、加载和游戏分别统计。切换法术书开关时自动分段。 |
| 降低采集开销 | `Diagnostics` 默认开。新增的 `DiagnosticsLightweight` 默认关，开启后仅保留加载阶段、帧时间和内存等基本信息，切换时另开日志。详见[诊断说明](diagnostics-log.md)。 |

### 胡尔伦与职业延迟

胡尔伦在守护者之心的模板（`Hurlun_DH`）有两层临时负等级。相关效果会比较层数与角色等级，仅增加临时生命值无法避免低等级判死。当前版本让他和其他有此风险的单位直接走原版升级。旧档若已经记录死亡或剧情选择，更新不会复活角色或重写剧情。

- 平民的有效阵营必须明确为和平，且不可由玩家控制、没有中立或敌对标志及攻击目标。仅不主动攻击的中立阵营仍可能参战。
- 存活单位还需匹配低风险的 2 级类人生物职业、普通专长和初始效果。和平平民无需匹配固定角色编号。其他非敌对路人还需属于核对过的普通模板，并处在未入场或优化隐藏状态。负等级、未知效果、额外模板、重要人物、同伴和商人等保留原版流程。
- 脚本转敌、攻击、施法、参战、对话、检视、复活及需要完整存档等场景会触发补级。保存时在主线程预处理，后台写档不再执行职业升级。战斗开始时优先处理参战者、目标、近处和风险未知的单位，远离队伍与镜头的和平路人分帧处理。
- `AdaptiveNpcWarmup` 根据帧耗时和内存压力放缓后台预热。单个模型失败后独立等待 2、4、8 秒再试，紧急恢复不受普通预热间隔限制。
- 「保护性放行」表示交给游戏原版处理的次数。若补级失败，菜单会提示暂停新增活体延迟。请保留较早的存档和 UMM 日志，关闭职业延迟后从异常发生前的存档复测。

## 其他优化与默认行为

本节的秒数、毫秒数和倍数来自 **0.8.x 及更早版本** 的本机记录。新版的保护条件会改变命中范围，实际收益请按相同存档、相同路线重新对照。

- **升级/开卡流畅度与滚轮防抖优化（`FastCharGenAndLevelUp`，0.8.0 新增）**：
  - 批处理切换变体/专长时的 `LevelUpController.UpdatePreview` 全量深拷贝，复用 `RecommendationMarkerVM` 并对搜索栏去重。
  - 优化 `VirtualList` 静止拖拽与 `RectTransform` 增量更新；在 `VirtualListElementsWalker.UpdateUsually` 中过滤仍在视口内的缓冲项，根除向上滚轮滚动抢占底部可见视图并导致重绑定翻倍的不对称卡顿。
  - 在滚轮冷却窗口（`300 ms` / `0.35 s` 防抖，静止悬停保持原版 `0.20 s`）内抑制列表项及阶段面板 `OnPointerExit` 同步重建，并在 `VirtualListElement.DetachView` 时清理残留悬停状态；为 `InfoSectionVM.SetTemplate` 增加同引用及 `TooltipTemplateLevelUp` 语义等价去重。
  - 50+ Mod 实机测试：`InfoSectionView.TooltipDataChanged` 由 **4,855.1 ms（315 次，峰值 351.2 ms）** 降至滚轮测试窗 **219.8 ms（13 次，峰值 91.5 ms）**；`GoUp`（83 次均耗 **0.066 ms**）与 `GoDown`（88 次均耗 **0.065 ms**）持平。
- **动态字体渲染与热预热优化（`FastFontRendering`，0.8.0 新增）**：优化动态 `TMP_FontAsset` 图集规格（`36 px` / `2048×2048`）与 `FontMod` 映射缓存，节流字体磁盘保存、跳过冗余字距（kerning）重扫，批量预加载 `TMP_Text.ParseInputText` 缺字并仅对实际用到的活跃字体预热职业/变体字符（实测 `508–515` 字耗时 **67–68 ms**）。
- **蓝图启动预载加速（`FastBlueprintLoading`，0.8.0 新增）**：开启内存 `.bbp` 包缓冲（`228 MB` 缓冲耗时 **67–202 ms**）、编译类型工厂与 `TypeId` 缓存，并为百科全书标签附加缓存（`18–19` 项耗时 **37–73 ms**）。
- **保存时跳过主线程同步 GC（`SkipSaveGc`）**。仅限已验证的保存协程恢复点和内存余量充足时的一次回收。遇到内存压力或无法取得有效读数时采用原版回收。
- **远距反射探针延后与切图烘焙加速（`FastReflectionProbeBake` + `DeferDistantReflectionProbes`）**：加载期将反射探针切换为 `AllFacesAtOnce` 并临时解除 VSync，近景探针完成后先放行进图，远距探针延迟到进图后完成（眷泽城 68 颗实时探针烘焙 **2.35–2.43 s**）。
- **升级/洗点/开卡订阅清理（`LifecycleCleanup`）**：保存控制器遗失的 UniRx 订阅句柄，在原 `Stop` 回调完成且 `Stopped=true` 后释放；保持原异常、重入与通知顺序（实机验证 `21/21` 关闭即释放）。
- **NPC 模型按需延迟加载（`DeferredNpcViews` + `Npc.DeferPlaceholders` + `Npc.AllPeacefulAreas`）**：延后远处非敌对 NPC 与 `UnitPlaceholderEntityData` 占位模型，保留逻辑实体与任务触发，45 米队伍/镜头半径自动预热恢复，并带帧耗时、图集与 DXT 背压节流；队友、宠物、游荡 NPC `UnitPartRoaming`、过场、对话、战斗及剧情围城图排除。
- **商人已成交杂物清理（`MerchantSaleCleanup`）**：仅清理玩家已成交的可堆叠普通杂物；保留独特/命名、任务、钥匙/文书、未鉴定、未知 Mod 物品、非堆叠装备与商人原库存（`ApprovedItems.json`）。**注意：清理后无法回购**。
- **普通切图跳过重复清理与大内存延后卸载（`SkipDuplicateLoadCleanup` + `DeferAreaAssetUnload` + `SkipFirstCleanupOnSaveLoad`）**：跳过普通切图第二次冗余 `UnloadUnusedAssetsCoroutine`（DLC2 省约 **3.3 s**）；≥16 GB 内存在未达阈值且非世界地图时最多连跳 3 次 Pass 1 卸载（首次进眷泽城 **17.59 s → 14.73 s**，大地图重返 **13.95 s → 10.49 s / -24.8%**）。
- **读档跳过无效 TTT -117 迁移（`SkipNoOpSaveUpgrades`）**：对不含 `TabletopTweaks` 的存档条目直接放行，32 MB 老存档实测 **102.83 s → 5.09 s**（跳过 `333/338` 文件）。
- **读档和切图保护**。内存压力过高或读数无效时保留首轮卸载，强制卸载和两次清理间安排自动存档时保留两轮。TTT 迁移识别 Unicode 转义。详见[触发条件和复测方法](load-cleanup.md)。
- **启动期第三方 Mod 优化（`DeferCustomNpcPortraitsScan` & `FastCodexLibBpCache`）**：延迟 `CustomNpcPortraits.popUnitNames()` 全扫描并替换 `CodexLib.BpCache` O(N²) 查重为 O(1) `HashSet`；同时在 `GameCompatibility.GetSha256` 加入文件哈希缓存减少诊断耗时。
- **增量 GC 与崩溃回退（`IncrementalGc`，默认 3 ms 切片，需重启）**。默认保留外部已有的 `gc-max-time-slice` 设置。只回退本 Mod 管理的配置，连续两次异常启动会触发回退保护。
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
4. **更新时**保留 `Mods/PerformanceImprove/Settings.xml`、`GcGuard.json` 和 `Logs/`，启动后按 `Ctrl + F10` 确认版本 0.10.0。卸载前如启用过增量 GC，请先取消勾选并保存，确认本 Mod 管理的设置已经还原，再移除 Mod 文件夹。

## 离线校验与实机复测

发布脚本校验游戏蓝图、只读存档检查工具、日志分析工具和七组托管测试，再核对压缩包内容。离线检查只验证托管行为和补丁挂载。详细诊断中有部分方法必须在 Unity 运行环境中验证。

0.10.0 已在 2.7.0x、UMM 0.32.4、50 个启用模组的环境中使用存档副本测试。完成眷泽城读档、四次原地重载、室内外往返和中文升级预览，验证了长帧、模组耗时及内存采样。进展页切换角色和预设恢复也已在首轮测试中核对。实际帧率收益尚无同条件对照，图集实验在首轮未观察到复用命中。

首次实机复测建议使用酒馆防卫前胡尔伦正常存活的存档副本，验证入场、对话、开始战斗、保存后再读档。若需定位问题，可单独关闭职业延迟并保留模型优化进行对照。分享日志前注意其中包含 Mod 列表与场景名。

## 历史版本摘录

- **v0.8.1**：修复 `LazyPlaceholderLevelUp` 对携带 `TemporaryNegativeLevelO`（含 `DeathOnLevelStacks`）等 Buff 的占位 NPC（如第一章酒馆防卫战前的 `Hurlun_DH`）延迟升级导致提前判死的严重 Bug；升级为保守 `BlueprintBuff` 白名单 + 递归 `AddFacts` 筛查，将 `OnIsInGameChanged` 改为前置补激活，以 `Rulebook.AssignSource` 统一前置拦截所有规则事件，改用不污染 `BaseValue` 的 `Modifier` 临时血量护盾，并在 `Materialize` 后补发 `IUnitInitializedHandler` 重算难度血量倍率及无重复补穿熟练度装备。
- **v0.8.0**：新增开卡/升级预览批处理与 `VirtualList` 向上滚动防抢占/滚轮 Tooltip 防抖/语义去重（`FastCharGenAndLevelUp`）、动态字体图集与预热加速（`FastFontRendering`）、蓝图包内存缓冲与标签缓存（`FastBlueprintLoading`）、保存跳过主线程同步 GC（`SaveGcSkip`）、远距反射探针延后（`DeferDistantReflectionProbes`）及 SHA256 缓存；18 项性能优化全部开箱默认开启（调试与安全兼容开关保持关闭）。
- **v0.7.0**：汇总并正式发布增量 GC 与崩溃回退守护、反射探针加速、占位符按需延迟升级、扩展版占位/和平区域 NPC 延迟、启动期 `CustomNpcPortraits`/`CodexLib` 优化、点选头像重选去重与 Overtip DOTween 清理、回世界地图普通尸体清理、16+ GB 智能切图延后卸载，以及中英文双语分类 UMM 设置界面。
- **v0.5.4**：修复眷泽城加载屏预热回退并解耦加载子开关，修正 `AreaPersistentState` 探针，移除高频音频探针并加固日志落盘。
- **v0.5.3**：改在 `LoadingProcess.StartLoadingProcess` 拦截内联后的 `UnloadUnusedAssetsCoroutine`。
- **v0.5.2**：新增 `SkipNoOpSaveUpgrades` 跳过无效 TabletopTweaks `-117` 迁移。
