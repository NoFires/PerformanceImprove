# PerformanceImprove 0.10.0 验证记录

本版把 NPC 预热、界面、资源、内存保护和诊断改动合在一个安装包中。2026 年 12 月 13 日在 Windows 11、16 个逻辑处理器、约 32 GB 内存、RTX 4060、游戏 2.7.0x、Unity 2020.3.48f1、UMM 0.32.4 上复测。游戏程序集 SHA256 为 `2cb7160b7154d4ffacc77b9c51b1eb26199e1294300f04fdfc073367b2ef8953`。

## 实机范围

两轮都用游戏资料、存档、Mods、UMM、启动配置及 GC 配置记录的临时副本。每轮结束恢复原版安装，按备份的 SHA256 逐文件核对 9,719 个文件，差异为零。测试不提交角色升级。日志、存档和第三方程序集均不在安装包里。

- 本机 52 个 UMM 条目中 50 个启用，包括 FontMod、CustomNpcPortraits、TabletopTweaks、WrathPatches 和其他性能模组。测试打开详细诊断、模组计时、NPC 详情、进展页、角色图集及头像实验。
- 首轮读档进入眷泽城。打开职业页，从 1 级角色切到 20 级队友，头像、等级和职业行相应更新。切换均衡并恢复自定义后，日志分别开始第 2、3 段。NPC 详情显示分页队列及近期记录。图集面板记录 69 次构建、69 个 DXT 请求、828 次回读，合并和复用均为 0。头像面板记录推迟解码和实际解码各 1 次。
- 首轮发现 Unity Mono 的进程专用内存和工作集均返回 0。修复后在 Windows 上仅为缺失项调用当前进程的内存计数器。缺值在报告和面板中显示为横线，其他指标仍能对照。
- 第二轮使用最终 DLL，SHA256 为 `56851457c8bcfb0b77a64aefff8aa6d98cf28a76e22f2fb109dd2f7fb79b1d87`。重新读同一眷泽城存档，按 F11 依次完成 4 次无存档的原地重载。随后打开中文升级预览、滚动职业列表、取消预览，进出同一区域内的建筑。室内外切换未被误计为新区域。

## 第二轮实测

下表为进入眷泽城稳定 5 秒后的快照，单位 MiB，按最接近的整数显示。前五次读数取自同一区域重新加载的不同实例。专用内存、工作集、Unity 和 Mono 指标有重叠，不能相加。

| 次序 | 进程专用 | 工作集 | Unity 预留 | Mono 堆 |
|---|---:|---:|---:|---:|
| 首次读档 | 9419 | 5649 | 1873 | 2074 |
| 重载 1 | 9548 | 5686 | 1896 | 2074 |
| 重载 2 | 9421 | 5695 | 1894 | 2074 |
| 重载 3 | 9484 | 5561 | 1902 | 2074 |
| 重载 4 | 9544 | 5724 | 1902 | 2074 |

最后一条 NPC 定时记录累计延迟模型 1,160 次、预热 342 次，仍有 203 个远处模型在等待，失败和容量跳过均为 0。区域卸载会丢弃旧队列，累计次数跨越多个区域实例。

详细探针在游戏内报告缺失 0 项。日志含 23 条法术书复制、70 条至少 100 ms 的长帧记录、50 个模组的启动耗时、6 个其他模组的 UMM 更新回调数据。日志中受监测方法的异常计数和非空错误字段均为 0。其他模组存在依赖或程序集加载提示，旧环境也有类似记录。

已写出的游戏内帧窗口合计 20,454 帧，345.5 秒，均帧 16.89 ms，最慢 1,433.4 ms。计时包括静止、打开界面与进出建筑。最慢帧同期受监测调用不足以解释全部耗时。帧窗口定期写出，临近退出时未写出的窗口不计入。没有同条件开关对照，不能由这些数据推断提升百分比、长期内存稳定性或所有模组组合的兼容性。

## 离线复现

使用 Windows、PowerShell、.NET SDK、.NET Framework 4.8.1 和 Python 3.10 以上环境。先核对项目中的 `Managed`、NuGet 缓存路径及蓝图脚本的游戏目录。

```powershell
dotnet build src/PerformanceImprove -c Release --no-incremental -p:UseSharedCompilation=false
./scripts/build-performance-improve.ps1
dotnet build tests/WrathDeferredNpcViews.Checks -c Release
./tests/WrathDeferredNpcViews.Checks/bin/Release/net481/WrathDeferredNpcViews.Checks.exe
python scripts/analyze_performance_log.py --selftest
python scripts/inspect_hurlun.py --selftest
python scripts/build-crowd-catalog.py --check
```

| 发布脚本托管套件 | 通过项数 |
|---|---:|
| WrathLifecycleFix.Checks | 32 |
| WrathDeferredNpcViews.Checks（合并版） | 159 |
| PerformanceImprove.Checks | 62 |
| PerformanceImprove.MerchantChecks | 40 |
| PerformanceImprove.DiagnosticsChecks | 54 |
| PerformanceImprove.LoadChecks | 754 |
| PerformanceImprove.GcChecks | 117 |
| 合计 | 1218 |

独立 NPC 项目另跑 159 项。ReverseSemantics 8 项、WrathPerformanceLab.Checks 31 项另计。覆盖预设往返、停用失败回退、法术书事件、特殊列表变更、切换角色、字体批次、补丁安装与回退、10 万帧循环及 4,000 次区域记录。安装包逐个校验 DLL、Info.json 和四份说明文件。

另用本机游戏蓝图快照做离线回放。159 个背景模板中 64 个和平、95 个非和平，47 个含嵌套不朽事实。四个 13 级胡尔伦模板在四种条件下均走原版升级，回放故障为零。此项需要本机蓝图快照，未纳入发布脚本。

## 验证边界

- 现有存档副本中未定位到适合复现的酒馆防卫前胡尔伦存活记录。剧情、开战及保存再读档仍需该场景验证。已写入旧档的死亡与剧情不会被改动。
- 图集复用、重复头像复制和大型特殊法术列表的实际命中率依赖场景。首轮图集计数无法证明复用收益。职业预览能正常显示汉字，尚未量化字形上传的净收益。
- 本次同区域多次重载未触发持续增长阈值。增长保护、不可用读数与跨区域历史比较另用托管测试覆盖。未对真实安装制造崩溃或内存耗尽。
