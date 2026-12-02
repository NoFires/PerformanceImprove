# PerformanceImprove 0.5.4

Pathfinder: Wrath of the Righteous 的实验性 UMM + Harmony 优化 Mod。当前面向本机 2.7.0x 程序集（Assembly-CSharp SHA256 `2cb7160b7154d4ffacc77b9c51b1eb26199e1294300f04fdfc073367b2ef8953`），所有功能有独立开关，诊断日志默认开启。

## 功能与开关

- **Level-up subscription cleanup**（默认开）：保存升级控制器遗失的订阅句柄，在原 Stop 回调完成且 `Stopped=true` 后释放；不强制 GC，保持原异常、重入与通知顺序。
- **Drezen NPC models on demand**（默认开）：普通眷泽城延后远处非玩家 NPC 的完整模型，保留逻辑实体；45 米队伍半径 + 镜头预热的按需恢复，队伍/跨场景/宠物/过场/战斗等保护。独立剧情回城地图 `83a099db95e0e6e4485a20b10ce7c28d` 被排除；普通眷泽城区域 `2570015799edf594daf2f076f2f975d8` 生效。0.5.4 改为在 `LoadingProcess.StartLoadingProcess` 包装 `<AfterSceneLoaderFinishedArea>d__*` 迭代器，修复被 `LoadArea` 内联导致的加载屏预热回退。
- **自动清理已成交的可堆叠卖出物品**（默认开）：只处理玩家已成交、已发钱的可堆叠卖出批次；保留独特/命名、任务、钥匙/文书、非堆叠和无法确认安全的物品。**清理后无法回购**，可按需关闭。
- **普通区域切换跳过第二次 `UnloadUnusedAssets`**（默认开）：`Game.LoadArea` 在非读档切换里连续注册两次清理，第二次之前没有任何新资源加载，只跳过第二次；读档切换保持两次。
- **读档跳过无效果的 TabletopTweaks -117 升级**（`SkipNoOpSaveUpgrades`，默认开，2026-10-30 新增）：当某文件的升级链只有 TabletopTweaks 的 `-117` 迁移、且文件文本完全不含 `TabletopTweaks` 时，直接返回原 JSON，省掉解析、遍历、重写和每文件一次的强制 GC。详见下节。
- **会话诊断日志**（默认开）：`Logs/perf-<时间>.jsonl`，记录预览复制、升级/开卡刷新、加载阶段、内存采样与已装 Mod 清单。

实验开关默认关：`FastTextureWait`（加载时多推进角色贴图图集队列；0.5.1 游戏内 A/B 未测出收益，0.5.4 改为默认关）、`SkipFirstCleanupOnSaveLoad`（读档跳过第一次清理，需 ≥12 GB 内存）、`LegacySaveEnchantmentTolerance`（旧档附魔上下文为空时跳过 `RunActionInContext`，0.5.4 改为默认关并补充首次/每50次日志）、`SpellbookCopyFast`（预览复制跳过已学法术）、`DebugReloadAreaKey`（`F11` 普通切换测试钩子）。

## 2026-10-30 读档优化：跳过无效的 TabletopTweaks 迁移

问题：`SaveManager.LoadRoutine` 对同一 32 MB 存档（解压 152 MB JSON、497 个条目）耗时 **96.93 s**。根因不是反序列化，而是 TabletopTweaks-Core 注册的 JSON 升级器 `-117`：`WillUpgrade()` 对所有文件返回 true，`Upgrade()` 对每个文件 `JObject.Parse` → `SelectTokens("..$type")` → 正则替换 → `ToString` → `GC.Collect()`。存档在 TTT Core 未启用时保存（`Versions` 只有 `10,20,30,40,50,60`），所以每次读档都重跑；结果只写入临时 stash，不写回存档。该存档 1.52 亿字符里没有任何 `TabletopTweaks` 字样，迁移是纯空操作。

修复（0.5.2）：Harmony prefix 挂在 `JsonUpgradeSystem.Upgrade(SaveInfo, string, string)`。先用 `IndexOf("TabletopTweaks")` 快速判断；无该子串时再检查私有 `GetUpgraders` 的结果，只有“唯一升级器是 `TabletopTweaks.Core.SaveUpgrades.TabletopTweaksMigration`”时才跳过。其它升级器、混合升级链或反射失败一律回退原方法。与 Performance Fixes、WrathPatches、ModMenu 无冲突（源码核对；游戏内日志确认 `Upgrade` 的补丁 owner 只有本 Mod；ModMenu 只跳过 header.json 的 ShouldUpgrade）。

实测（同一战役内容，502 条目、153 MB JSON）：

| 场景 | 版本/开关 | LoadRoutine | 迁移次数 | 跳过 |
| --- | --- | --- | --- | --- |
| 真实旧档（缺 -117） | 0.5.1 | 96.93 s | 338 | 0 |
| 合成旧档（去掉 header -117） | 0.5.2 开 | **5.09 s** | 5（含 TTT 名的文件回退） | 333 / 338 |
| 合成旧档 | 0.5.2 关 | 102.83 s | 338 | 0 |
| 用户当前新档（已含 -117） | 0.5.2 | 2.17 s | 0 | — |

结论：受影响的旧档从约 97–103 s 降到约 5 s（约 20 倍）；已含 `-117` 的存档本来就不跑迁移，没有副作用。合成旧档中 `party.json`、DrezenCapital 的 4 个区域文件、`header.json.ModList.json` 含 TTT 类型名，按设计回退原迁移。

## 2026-10-30 贴图加速修复（0.5.1）

0.5.0 的窗口挂在 `Game.AwaitTextureCompression()` 的工厂返回值上，但加载管理器拿到的是原始迭代器 `<AwaitTextureCompression>d__267`，推进计数恒 0；给迭代器 `MoveNext` 打补丁会被运行时以 `InvalidProgramException` 拒绝。0.5.1 改为在 `LoadingProcess.TickLoading` 前后读取私有 `m_CurrentLoadingProcess`，只有当前阶段是贴图迭代器时开启窗口；不替换枚举器，阶段名与日志格式不变。

游戏内结果：窗口生效（burst 4 推进 903 次、burst 8 推进 2 170 次），但 `AwaitTextureCompression` 时长开启 4.63–5.19 s、关闭 4.78–5.21 s，没有可测收益；burst 8 也不比 burst 4 快。等待更像由 DXT 压缩决定。**不要宣称该开关缩短读档时间**，可关闭以避免额外每帧调用。

## 配置与日志

统一配置 `Mods/PerformanceImprove/Settings.xml`：`LifecycleCleanup`、`DeferredNpcViews`、`MerchantSaleCleanup`、`Diagnostics`、`SkipDuplicateLoadCleanup`、`SkipFirstCleanupOnSaveLoad`、`SkipNoOpSaveUpgrades`、`DiagnosticsSampleSeconds`、`FastTextureWait`、`TextureWaitBurst`、`DiagnosticsMaxMegabytes`、`SpellbookCopyFast`、`DebugReloadAreaKey`、`LegacySaveEnchantmentTolerance`、`Npc` 子设置。各功能日志在 `Logs/` 下，诊断日志 `perf-*.jsonl` 默认 32 MiB 上限。

Harmony owner：`PerformanceImprove.Lifecycle`、`.NpcViews`、`.Merchant`、`.Diagnostics`、`.LoadCleanup`、`.LoadCleanup.TextureBurst`、`.LoadCleanup.SaveUpgrade`、`.LoadCleanup.LegacyEnchantment`。

## 验证边界

构建脚本对合并后的 DLL 运行 6 个套件：订阅清理 32、NPC 57、整合 22、商人 40、诊断 35、加载清理 178，共 **364 项**独立检查，含真实 Harmony、游戏 IL/签名与 dnlib 元数据检查、UniRx 路径、XML 配置、启停与卸载。没有执行完整自动化游戏过图；游戏内仅启动与探针验证见下节，过图/读档/眷泽城收益仍以人工实测为准。

## 2026-10-31 清理跳过修复（0.5.3）

发现此前两个版本的 `UnloadUnusedAssets` 跳过从未生效：跳过补丁挂在 `Game.UnloadUnusedAssetsCoroutine()` 的工厂返回值上，而该调用点在正式版里被内联，前缀根本不会执行。游戏日志一直显示两次真实的清理（约 2.4–3.3 s × 2），UMM 计数恒为 0。

0.5.3 改为在加载管理器接收阶段拦截：对 `LoadingProcess.StartLoadingProcess(IEnumerator, Action, LoadingProcessTag, Func<IDisposable>)` 加前缀，当“当前 LoadArea 注册的清理次数”正好是要跳过的那一次、且传入的是 `Game+<UnloadUnusedAssetsCoroutine>d__*` 迭代器时，换成一个空迭代器。类型判定保证不会误伤其它加载阶段；工厂前缀保留作后备。

游戏内验证（DLC2 存档，同一区域 `DLC2_ApproachesToTheTavern`）：

| 项 | 0.5.2（两次清理） | 0.5.3（跳过第 1 次） |
| --- | ---: | ---: |
| 第 1 次清理 | 3.264 s | **0.003 s（空迭代器）** |
| 第 2 次清理 | 3.017 s | 2.449–2.556 s |
| 同进程第二次读档总时长 | 12.62 s | **7.85 s** |

说明：新进程内的首次读档会叠加约 10 s 的 `MatchTimeOfDayCoroutine`（冷启动/探针），总时长会到 21–22 s，与跳过无关；同一次启动内的后续读档回落到 1.3 s 左右。

普通切换（F11 测试钩子，`saveInfo == null`）同样验证：跳过第 2 次清理时总时长 6.59 s，不跳过 9.91 s（第 2 次清理 2.565 s → 0.0045 s），收益约 3.3 s。该开关默认开。

内存：读档跳过第 1 次清理时进程 WS 峰值 3.90 GB，不跳过 3.87 GB（DLC2 小区域，差异在噪声内）；更大区域的峰值仍未知。因此 `SkipFirstCleanupOnSaveLoad` 保持**默认关**（实验项，32 GB 机器可手动开启，约省 3.4 s/读档）；`SkipDuplicateLoadCleanup` 保持默认开。

## 2026-12-02 修复与整理（0.5.4）

基于对代码、离线测试与 10-31 7 小时运行日志的复查，0.5.4 修复以下问题：

1. **眷泽城加载屏预热回退**：`LoadCleanup` 对 `Game.LoadArea` 打补丁后，零售版会把尚未挂钩的 `Game.AfterSceneLoaderFinishedArea()` 工厂内联，使 0.5.0–0.5.3 开启 `SkipDuplicateLoadCleanup` 时 `WarmupSequence` 变为 0 次。0.5.4 改在 `LoadingProcess.StartLoadingProcess` 拦截 `<AfterSceneLoaderFinishedArea>d__*` 并做空引用防护；`EnterSpawner` 补充 `Faction != null` 防护。
2. **加载子开关解耦**：`SkipDuplicateLoadCleanup` 与 `SkipNoOpSaveUpgrades`、`SkipFirstCleanupOnSaveLoad`、`FastTextureWait`、`LegacySaveEnchantmentTolerance` 现由 `Main.AnyLoadFeatureEnabled` 统一控制宿主槽位，关闭 `SkipDuplicateLoadCleanup` 不再连带使其他 4 项静默失效。
3. **`LoadCleanup` 清理与异常重置**：移除旧工厂前缀 `UnloadPrefix`（避免非内联场景下双重计数误跳第一遍清理），并将 `LoadAreaPostfix` 改为 void finalizer `LoadAreaFinalizer`。
4. **诊断探针与日志稳定性**：修正 `Kingmaker.EntitySystem.AreaPersistentState` 命名空间，移除 `AkAudioService` 每帧调用的 `SoundBanksManager.TryToUnloadBanks` 探针（7 小时日志曾触发 1,485,457 次 / 5,280.0 ms），缓存 `Area()` 反射句柄，仅在 `FindKnown` 非空时跳过重复学习，`LogSink` 写入失败重开改用 `FileMode.Append` 并对 `NaN`/`Infinity` 输出 `null`，`BoundedCsv` 建表后立即 `Flush()`。
5. **默认值与可见日志**：`FastTextureWait` 与 `LegacySaveEnchantmentTolerance` 改为默认 `false`；后者命中时首条及每 50 次记日志。

游戏内验证（两轮真实 49 Mod 启动，见 [runtime-verify-20261202.md](runtime-verify-20261202.md)）：
- 两次独立启动均正常到达 `MainMenu.Start()`，Mod 加载时间 0.67–0.73 s、无异常；
- `perf-*.jsonl` 中 `probes` 缺失为 **0**，不再记录 `TryToUnloadBanks`，`merchant-*.csv` / `npc-*.csv` 首行表头已落盘（48 B / 180 B）；
- 第二轮在 `SkipDuplicateLoadCleanup=false` 下确认 `Save-upgrade fast path installed` 独立生效。
- 因当前命令环境位于隔离桌面（`exebox`），无法驱动 Steam 重启到主桌面的游戏窗口，0.5.4 的实际读档、`F11` 切换与眷泽城进入尚未在本轮实机点击验证。

## 安装与回退

退出游戏，把 `PerformanceImprove/` 整个文件夹放进 `Mods/`（覆盖旧版），保留 `Settings.xml` 与 `Logs/`。回退时换回旧文件夹并删除新增配置键即可。安装记录与回退路径在 `analysis/installations/`。

## 下一步

- 手工启动游戏后载入眷泽城或开启 `DebugReloadAreaKey` 按 `F11`，查看最新 `npc-*.csv` 中是否出现 `after_scene_wrapped` / `after_scene_passthrough`，确认 0.5.4 预热恢复。
- 读档剩余成本：此前 DLC2 与主战役日志显示瓶颈在 `LoadAreaCoroutine` 与冷启动 `MatchTimeOfDay`；主菜单启动约 57–63 s，其中 Mods 约 41–50 s（以精简 Mod 为主，不要延迟蓝图补丁初始化）。
