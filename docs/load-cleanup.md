# 区域切换、读档与保存（PerformanceImprove 0.9.0 合并版）

打开 UMM（默认 Ctrl + F10）→ PerformanceImprove →「读图与切图加速」。下表为新配置的默认行为。升级会沿用 `Mods/PerformanceImprove/Settings.xml` 中已有的选择，实际启用情况以面板和 UMM 日志为准。

## 哪些清理会跳过

游戏通常在切换区域时安排两次 `UnloadUnusedAssetsCoroutine`。读档时两次之间还会运行 `SaveManager.LoadRoutine`。这里的“第一遍”和“第二遍”按同一次 `Game.LoadArea` 登记的顺序计数。

| 场景 | 设置（默认开） | 生效条件与保留项 |
|---|---|---|
| 普通切图 | `SkipDuplicateLoadCleanup` | 仅跳过相邻的第二遍。两遍之间若登记其他加载任务，就保留第二遍。 |
| 普通切图，目标为小地图 | `DeferAreaAssetUnload` | 还需打开上一项，系统内存 ≥ 16000 MB 且满足下方余量条件。最多连续跳过三次第一遍，下一次执行第一遍。两项同时命中时本次可能两遍都跳过。 |
| 读档，目标为小地图 | `SkipFirstCleanupOnSaveLoad` | 系统内存 ≥ 12000 MB 且满足余量条件时才跳过第一遍。读档后的第二遍始终保留。 |
| 保存或自动保存 | `SkipSaveGc` | 仅在支持的游戏程序集、存档协程指定恢复点且满足余量条件时，跳过该线程的一次无参 `GC.Collect()`。与增量 GC 和读档清理分别控制。 |

**余量条件**要求 Unity 已保留内存低于 4 GiB、Mono 堆低于 3 GiB，且两个读数均有效并大于零。读数不可用或达到阈值时，保留第一遍和存档强制 GC。进入世界地图也保留第一遍。普通切图的第二遍仍由 `SkipDuplicateLoadCleanup` 判断。

**强制卸载、卸载时自动存档**（`WhenAreaIsUnloaded`）或无法识别的加载参数会保留两遍。第三遍及以后的清理始终保留。加载管理器只识别原版清理协程的确切类型，分线程跟踪登记过程。遇到嵌套加载时保留剩余清理，退出或抛错时结束跟踪。

## 其他相关选项

- 默认开启的 `SkipNoOpSaveUpgrades` 只在文件适用的迁移全部为 TabletopTweaks 的 `-117` 且 JSON 不含目标标记时原样返回。普通拼写和 Unicode 转义写法都会检查，其他迁移照常运行。
- **反射探针**。`FastReflectionProbeBake` 默认在读图时用 `AllFacesAtOnce`，符合条件时暂时解除垂直同步并在完成、停用或超时后恢复。`DeferDistantReflectionProbes` 默认单独开启，等主角或相机周围 60 米内的实时探针完成，至少等最近的 8 颗。其余可在进图后继续烘焙。探针不足或无法定位时不提前放行。
- **角色贴图**。在「高级、兼容性与诊断工具」中，`FastTextureWait` 默认开启。只在 `AwaitTextureCompression` 的当前加载步中额外推进图集队列，排空或请求数不再下降即停。`TextureWaitBurst` 默认 4，范围 1–8，包含原调用。额外调用次数不能直接换算成节省的时间。
- **旧存档附魔**。同一高级面板的 `LegacySaveEnchantmentTolerance` 默认关闭。遇到旧附魔未激活导致的加载异常时才考虑开启。它会跳过上下文为空时的附魔回调，建议保留原存档，排查后关闭。
- **启动优化**。默认开启 `DeferCustomNpcPortraitsScan`、`FastCodexLibBpCache` 与 `FastBlueprintLoading`，更改后重启再测。前两项依赖对应 Mod。蓝图包整包预读还要求系统内存 ≥ 16000 MB 且包不超过 512 MiB。

## 如何验证

1. 在[诊断日志](diagnostics-log.md)中启用轻量模式。固定游戏版本、Mod、存档和路线，每组仅改一项。测普通切图的第二遍时先关 `DeferAreaAssetUnload`，测第一遍时保持 `SkipDuplicateLoadCleanup` 开启。
2. 分别记录普通切图、读档、自动保存。核对面板各跳过计数的增量、`loading` 中 `UnloadUnusedAssetsCoroutine`、`LoadRoutine`、`AwaitTextureCompression` 的次数与耗时，以及实际进图时间。被跳过的清理会换成空协程，日志里可能仍有短暂的空任务。
3. 连续切图至少四次，观察 `memory` 中 `unity_reserved`、`mono_heap` 和下一次清理耗时。延后清理可增加峰值内存或把耗时移到下次加载。若内存持续增长、出现资源异常或卡顿加重，关闭相应选项再试。
4. `DebugReloadAreaKey` 默认关闭。开启后 F11 会直接重载当前区域，不会先存档。只用于已另存进度的普通切图测试，不能替代真实读档或跨区域测试。

开发者可在配置好游戏程序集路径的仓库根目录运行离线检查。检查覆盖清理次序、内存边界、嵌套与跨线程隔离、贴图队列和 Harmony 挂载。真实加载时间、峰值内存与其他 Mod 的交互仍需在游戏中测量。

```powershell
dotnet run --project tests/PerformanceImprove.LoadChecks -c Release -p:UsePerformanceImprove=true
```

## 历史依据与实现变更

以下数据来自合并版 0.4.0 的第二段会话（仓库 `docs/runtime-diagnostics-20261022.md`）（2026-10-21，`perf-20261021-233551.jsonl`，启用 3 个 Mod）。它记录了引入清理优化前的耗时。两次普通切图的第二遍清理合计约 5.67 秒，不能据此推算 0.9.0 的净收益。

<details>
<summary>查看 0.4.0 普通切图与读档的原始时间线（时刻单位为秒）</summary>

两次普通切图依次为

| 时刻 | 事件 | 耗时 |
|---:|---|---:|
| 2082.092 | `Game+<UnloadUnusedAssetsCoroutine>` #1 开始 | — |
| 2085.028 | #1 结束 | **2,935.9 ms** |
| 2085.028 | #2 开始 | — |
| 2087.888 | #2 结束 | **2,860.3 ms** |
| 2087.934 | `SceneLoader+<LoadAreaCoroutine>` 开始 | — |

| 时刻 | 事件 | 耗时 |
|---:|---|---:|
| 2114.192 | `Game+<UnloadUnusedAssetsCoroutine>` #1 开始 | — |
| 2117.053 | #1 结束 | **2,861.3 ms** |
| 2117.053 | #2 开始 | — |
| 2119.862 | #2 结束 | **2,809.5 ms** |
| 2119.892 | `SceneLoader+<LoadAreaCoroutine>` 开始（进眷泽城，6,845 ms） | — |

同一会话中的一次读档为

| 时刻 | 事件 | 耗时 |
|---:|---|---:|
| 59.619→62.469 | #1 | 2,850.0 ms |
| 62.469→63.901 | `SaveManager+<LoadRoutine>` | 1,431.9 ms |
| 63.901→66.615 | #2 | 2,712.8 ms |

</details>

- 0.4.1 最初尝试拦截清理协程工厂。当时核对的 `!ManyModsPerformanceFix` 主要优化启动扫描，未改这条加载路径。零售版存在内联，0.5.3 起改在 `LoadingProcess.StartLoadingProcess` 识别清理协程，0.5.4 移除旧拦截并使用 finalizer 清理状态。
- 0.5.0 与 0.5.1 贴图测试（仓库 `docs/runtime-ingame-20261030.md`）记录了从包装工厂返回值改为按 `TickLoading` 判断的过程。旧测试中额外推进生效，但耗时差异落在波动范围内。0.5.0 的读档首遍跳过和 0.5.4 的贴图加速当时默认关闭。
- 旧版 TabletopTweaks 迁移测试（仓库 `docs/runtime-saveupgrade-20261030.md`）与0.5.4 实机验证记录（仓库 `docs/runtime-verify-20261202.md`）各有独立测试条件。独立诊断版 WrathPerformanceLab 的数据格式见旧版说明（仓库 `docs/diagnostic-mod.md`）。
