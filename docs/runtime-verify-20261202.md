# 0.5.4 游戏内验证记录（2026-12-02）

时间：2026-12-02 22:05–22:13（Asia/Hong_Kong）
环境：Pathfinder: Wrath of the Righteous 2.7.0x（`Assembly-CSharp.dll` SHA256 `2cb7160b7154d4ffacc77b9c51b1eb26199e1294300f04fdfc073367b2ef8953`），49 启用 / 51 个 Mod

## 已验证项（真实进程启动与探针）

### 第一轮：默认配置启动（`SkipDuplicateLoadCleanup=true`）
- 归档：`analysis/runtime/verify-0.5.4/run1-perf-20261202-220513.jsonl`、`run1-npc-20261202-220514-3280f0.csv`、`run1-merchant-20261202-220514-bab3d3.csv`、`run1-lifecycle-20261202-220513-0abcd8.csv`
- `PerformanceImprove 0.5.4` 正常初始化并激活，耗时 `0.69–0.73 s`（`!!ModTimer`: `685 ms`），无 Mod 异常。
- 诊断探针：`{"t":0.198,"k":"probes","count":0,"missing":""}`——此前缺失的 `Kingmaker.EntitySystem.AreaPersistentState` 现已正确挂载；每帧热点 `SoundBanksManager.TryToUnloadBanks` 已移除。
- `BoundedCsv` 表头立即落盘：`merchant-*.csv` 为 `48 B`、`npc-*.csv` 为 `180 B`（不再在无交易/无进图会话中留空文件）。
- `GameLogFull.txt` 在 `[58.2381 - System]: MainMenu.Start()` 正常到达主菜单。

### 第二轮：加载子开关解耦启动（`SkipDuplicateLoadCleanup=false` + `SkipNoOpSaveUpgrades=true`）
- 归档：`analysis/runtime/verify-0.5.4/run2-perf-20261202-221140.jsonl`、`analysis/runtime/verify-0.5.4/run2-summary.json`
- `PerformanceImprove 0.5.4` 正常初始化，耗时 `0.67 s`（`!!ModTimer`: `665 ms`），无异常。
- `Player.log` 明确记录：
  - `[PerformanceImprove] Save-upgrade fast path installed: ... TabletopTweaks migration present: True; patch owners on Upgrade: PerformanceImprove.LoadCleanup.SaveUpgrade.`
  - `[PerformanceImprove] Area-load cleanup skip controller installed (normal duplicate skip=False, save-load first pass only on >= 12000 MB).`
- `probes` 为 `{"t":0.226,"k":"probes","count":0,"missing":""}`，`TryToUnloadBanks` 出现次数为 `0`。
- `MainMenu.Start()` 正常到达主菜单。

## 未覆盖项与环境边界

- 本次自动化命令运行在隔离桌面 `WinSta0\exebox-HTADQ2HWJHAKQM6KGHZKKXL3GJ`，直接启动 `Wrath.exe` 后会由 Steam 重启到用户主桌面 `WinSta0\Default`，导致 `scripts/ingame-driver.ps1` 无法跨桌面枚举窗口、截图、点击“继续”或发送 `F11`。
- 因此 **0.5.4 的实际读档、`F11` 普通切换、`WarmupSequence`（`after_scene_wrapped` / `after_scene_passthrough`）以及眷泽城进入** 未在本轮实机点击验证，需由玩家在主桌面手动进图/切图一次后核对最新 `npc-*.csv` 与 `perf-*.jsonl`。

## 清理与还原核对

- 全部 `Wrath.exe` 进程已正常终止；
- `Mods/PerformanceImprove/Settings.xml` 已恢复 clean 0.5.4 默认值（`SkipDuplicateLoadCleanup=true`、`FastTextureWait=false`、`LegacySaveEnchantmentTolerance=false`、`DebugReloadAreaKey=false` 等）；
- `UnityModManager/Params.xml` 与安装前备份字节级一致（`<ShowOnStart>1</ShowOnStart>`）；
- 存档目录全部 53 个 `.zks` 文件 SHA256 与安装前清单一一核对无变化。
