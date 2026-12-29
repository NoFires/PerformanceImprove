using System;
using System.Collections.Generic;
using System.Globalization;
using Kingmaker.Localization;
using Kingmaker.Localization.Shared;
using UnityEngine;

namespace PerformanceImprove
{
    internal static class UiLanguage
    {
        internal const string Auto = "auto";
        internal const string Zh = "zh";
        internal const string En = "en";

        internal static string Normalize(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return Auto;
            switch (value.Trim().ToLowerInvariant())
            {
                case "zh":
                case "zh-cn":
                case "zhcn":
                case "cn":
                case "chinese":
                    return Zh;
                case "en":
                case "en-gb":
                case "en-us":
                case "english":
                    return En;
                case "auto":
                default:
                    return Auto;
            }
        }
    }

    internal static class L10n
    {
        private readonly struct Entry
        {
            internal readonly string Zh;
            internal readonly string En;

            internal Entry(string zh, string en)
            {
                Zh = zh;
                En = en;
            }
        }

        private static readonly Dictionary<string, Entry> Entries = new Dictionary<string, Entry>(StringComparer.Ordinal)
        {
            { "runtime.optimize", new Entry("加快职业、效果和指令查询，减少 NPC 扫描和界面临时分配",
                "Speed up class, fact and command queries and reduce NPC and UI allocations") },
            { "runtime.budget", new Entry("远处 NPC、字体预热和延迟补级共用每帧时间预算",
                "Share a frame budget for distant NPCs, font prewarming and deferred levels") },
            { "runtime.help", new Entry("其他模组已补丁的查询会单独跳过。帧耗时上升或系统内存不足时放缓预热，对话和战斗必需的单位仍立即处理。",
                "Already patched queries are skipped individually. Slow frames or low system memory reduce prewarming. Required actors remain immediate.") },
            { "runtime.skeleton", new Entry("实验性复用角色骨骼任务缓冲区（出现动画异常时关闭）",
                "Experimental skeleton job buffer reuse (disable if animation issues appear)") },
            { "runtime.lights", new Entry("提前提交光照任务（实验性，可能增加 CPU 开销）",
                "Dispatch lighting jobs early (experimental, may increase CPU use)") },
            { "runtime.lights_stats", new Entry("光照任务提前提交 {0}，已提交 {1} 次",
                "Early lighting dispatch {0}    Batches submitted {1}") },
            { "runtime.skeleton_stats", new Entry("骨骼缓冲区 {0}，已借用 {1} 次，最近请求 {2}，容量 {3}",
                "Skeleton buffer {0}    Reused {1} times    Last request {2}    Capacity {3}") },
            { "runtime.thread", new Entry("主线程和游戏控制器计时（详细诊断）",
                "Main thread and controller timings (detailed diagnostics)") },
            { "runtime.thread_help", new Entry("关闭轻量诊断后生效。切换会另开日志。计时有额外开销，完成对照后可关闭。",
                "Requires detailed logging. Starts a new log when toggled. Disable after comparisons to avoid profiling overhead.") },
            { "frames.cpu", new Entry("最近 {0:F1} 秒主线程 CPU 时间 {1}，累计耗时最高的控制器 {2}  {3:F1} ms",
                "Main thread CPU over {0:F1} s  {1}    Top controller by elapsed time  {2}  {3:F1} ms") },
            { "frames.dispatch_missing", new Entry("控制器计时暂不可用，详见日志。", "Controller timing unavailable. See log.") },
            { "frames.budget", new Entry("后台处理 {0} 批，共 {1:F1} ms，预算不足 {2} 次",
                "Background batches {0}    Total {1:F1} ms    Budget deferrals {2}") },
            { "frames.queries", new Entry("累计命中    职业 {0}    增益 {1}    效果 {5}    攻击 {2}    突袭 {3}    视锥 {4}",
                "Hits    Class {0}    Buff {1}    Fact {5}    Offensive {2}    Surprise {3}    Frustum {4}") },
            { "frames.alloc", new Entry("每帧托管分配均值 {0:F1} KiB，峰值 {1:F1} KiB，{2} 个有效样本",
                "Managed allocation per frame  {0:F1} KiB mean    {1:F1} KiB peak    {2} samples") },
            { "frames.alloc_missing", new Entry("每帧托管分配暂无有效读数", "No valid per-frame allocation samples") },
            { "frames.detail", new Entry("控制器 {0}  {1:F2} ms    托管分配 {2}", "Controller  {0}  {1:F2} ms    Managed allocation  {2}") },
            { "preset.title", new Entry("性能预设",
                "Performance presets") },
            { "preset.safe", new Entry("保守",
                "Conservative") },
            { "preset.normal", new Entry("均衡",
                "Balanced") },
            { "preset.fast", new Entry("激进",
                "Aggressive") },
            { "preset.undo", new Entry("恢复自定义",
                "Restore custom") },
            { "preset.note", new Entry("保守保留首轮清理和存档 GC，关闭延迟升级。均衡启用按需加载，激进另开图集、头像和进展页实验。首次切换会保存原有设置，头像优化请保存后重启。",
                "Conservative keeps the first cleanup, save GC and native leveling. Balanced enables deferred work. Aggressive adds experimental atlases, portraits and progression. Your first switch saves the original settings. Save and restart for portraits.") },
            { "preset.ok", new Entry("已应用，点击 Save 保留更改。",
                "Applied. Click Save to keep your changes.") },
            { "preset.error", new Entry("切换失败，已保留原设置。请查看 UMM 日志。",
                "Could not switch profiles. Previous settings retained. Check the UMM log.") },
            { "rank.title", new Entry("模组耗时排行",
                "Mod timings") },
            { "rank.toggle", new Entry("记录 UMM 启动与运行耗时",
                "Measure UMM startup and runtime") },
            { "rank.help", new Entry("启动数据取自本次 Player.log。运行数据仅统计其他模组的 UMM 更新回调，不含 Harmony 补丁、绘制或后台任务。可独立于日志使用。",
                "Startup times come from this session’s Player.log. Runtime covers other mods’ UMM update callbacks only. Patches, GUI and background work are excluded. Works with logging off.") },
            { "rank.load", new Entry("启动耗时前五",
                "Top five by startup time") },
            { "rank.run", new Entry("运行累计耗时前五",
                "Top five by total update time") },
            { "rank.stats", new Entry("{0}    {1:F1} ms · {2} 次 · 平均 {3:F3} ms · 峰值 {4:F2} ms",
                "{0}    {1:F1} ms · {2} calls · mean {3:F3} ms · peak {4:F2} ms") },
            { "activity.title", new Entry("最近卡顿与区域内存",
                "Recent stalls and area memory") },
            { "activity.stalls", new Entry("最近 12 帧 ≥100 ms。GC 和任务只表示同期观察，详细模式下可见受监测的 UI 更新与最慢调用。",
                "Last 12 frames ≥100 ms. Overlap does not establish cause. Detailed mode includes monitored UI updates and the slowest observed call.") },
            { "activity.frame", new Entry("{0:F1} s · {1} · {2:F1} ms    GC {3} · 模型 {4} · 升级 {5} · UI {6}    {7} {8}",
                "{0:F1} s · {1} · {2:F1} ms    GC {3} · views {4} · levels {5} · UI {6}    {7} {8}") },
            { "activity.memory", new Entry("区域稳定 5 秒后采样，括号内是相对上次进入同一区域的变化（MiB）。",
                "Sampled after 5 seconds in an area. Changes since the last visit to the same area appear in brackets (MiB).") },
            { "activity.sample", new Entry("{0}    进程专用 {1} · Unity 预留 {2} · Mono 堆 {3}",
                "{0}    Private {1} · Unity reserved {2} · Mono heap {3}") },
            { "activity.empty", new Entry("等待采样",
                "Waiting for samples") },
            { "assets.guard", new Entry("连续切图内存增长过快时保留原版清理（已触发 {0} 次）",
                "Keep native cleanup on sustained memory growth across loads ({0} activations)") },
            { "assets.atlas", new Entry("[实验] 合并重复的角色图集请求，复用未变化的外观",
                "[Experimental] Coalesce duplicate atlas requests and reuse unchanged appearances") },
            { "assets.atlasStats", new Entry("合并 {0} · 复用 {1} · 构建 {2} 次 / {3} ms · DXT {4} 次 / {5} ms · 回读 {6} 次 / {7} ms（累计，可能重叠）",
                "Merged {0} · reused {1} · builds {2} / {3} ms · DXT {4} / {5} ms · readbacks {6} / {7} ms (totals can overlap)") },
            { "assets.portraits", new Entry("[实验] 跳过重复头像复制，按需解码 CustomNpcPortraits（重启生效）",
                "[Experimental] Skip duplicate copies and decode CustomNpcPortraits on demand (restart required)") },
            { "assets.portraitStats", new Entry("跳过复制 {0} · 推迟解码 {1} · 已解码 {2}",
                "Copies skipped {0} · deferred {1} · decoded {2}") },
            { "assets.inactive", new Entry("补丁未启用。目标缺失或不兼容时沿用原流程。",
                "Patch inactive. Missing or unsupported targets keep their original behavior.") },
            { "npc.adaptive", new Entry("根据帧时间和内存压力调整后台预热速度",
                "Adjust background warmup to frame time and memory pressure") },
            { "npc.detail", new Entry("查看延迟队列和最近 16 条处理记录",
                "Inspect pending work and the last 16 NPC events") },
            { "npc.summary", new Entry("待处理模型 / 等级 {0} / {1} · 已分帧处理 {2} / {3} · 模型失败 {4} · 暂缓重试 {5}",
                "Pending views / levels {0} / {1} · handled over multiple frames {2} / {3} · view failures {4} · retries delayed {5}") },
            { "npc.list", new Entry("待处理",
                "Pending") },
            { "npc.events", new Entry("最近记录",
                "Recent events") },
            { "npc.view_deferred", new Entry("延迟模型",
                "View deferred") },
            { "npc.view_restored", new Entry("已补模型",
                "View restored") },
            { "npc.view_failed", new Entry("模型失败",
                "View failed") },
            { "npc.level_deferred", new Entry("延迟升级",
                "Level deferred") },
            { "npc.level_restored", new Entry("已补等级",
                "Level restored") },
            { "npc.level_protected", new Entry("原版升级",
                "Native leveling") },
            { "npc.level_failed", new Entry("升级失败",
                "Level failed") },
            { "runtime.cache", new Entry("待预热字形 {0} · 法术列表索引命中 {1} · 复用进展行 {2}",
                "Queued glyphs {0} · spell list index hits {1} · progression rows reused {2}") },
            {
                "header.title",
                new Entry(
                    Main.Title + " — 性能优化套件",
                    Main.Title + " — Performance Suite")
            },
            {
                "header.subtitle",
                new Entry(
                    "部分底层加载与内存选项需要重新切图或重启游戏生效；修改后请点击下方 Save 保存配置。",
                    "Some loading and memory options require an area reload or game restart; click Save below to persist changes.")
            },
            {
                "lang.label",
                new Entry("界面语言：", "Language:")
            },
            {
                "lang.auto",
                new Entry("跟随游戏", "Auto")
            },
            {
                "sec.loading.title",
                new Entry("读图与切图加速", "Area Loading & Transitions")
            },
            {
                "sec.loading.skip_dup.label",
                new Entry(
                    "跳过切图时重复的资源与内存清理",
                    "Skip duplicate UnloadUnusedAssets during area transitions")
            },
            {
                "sec.loading.skip_dup.hint",
                new Entry(
                    "跳过普通切图的重复清理。强制卸载、两次清理之间有自动存档时保留两次。",
                    "Skips duplicate cleanup on normal transitions. Both passes run for forced unloads or an autosave between passes.")
            },
            {
                "sec.loading.skip_upgrade.label",
                new Entry(
                    "跳过无效的 TabletopTweaks 存档升级扫描",
                    "Skip no-op TabletopTweaks save-upgrade scan")
            },
            {
                "sec.loading.skip_upgrade.hint",
                new Entry(
                    "当存档 JSON 不含 TabletopTweaks 类型名时跳过其迁移动作；含 TTT 数据的存档仍会正常升级。",
                    "Skips the -117 JSON migration when save data contains no TabletopTweaks types; TTT saves still upgrade normally.")
            },
            {
                "sec.loading.reflect_bake.label",
                new Entry(
                    "读图时加速反射探针烘焙",
                    "Faster reflection probe bake during loading")
            },
            {
                "sec.loading.reflect_bake.hint",
                new Entry(
                    "读图烘焙期间临时切换为 AllFacesAtOnce 并解除垂直同步上限，加载完成后自动恢复原设置。",
                    "Temporarily switches probes to AllFacesAtOnce and uncaps VSync during loading bakes, restoring settings right after.")
            },
            {
                "sec.loading.reflect_defer.label",
                new Entry(
                    "读条仅同步等近处反射探针，远处探针进图后补烘",
                    "Wait only for nearby reflection probes during loading")
            },
            {
                "sec.loading.reflect_defer.hint",
                new Entry(
                    "将场景探针按距主角/镜头距离排序，近处（60m 内或最近 8 颗）完成后立即结束读条等待，远处探针进图后继续完成。",
                    "Sorts scene probes nearest-first, unblocks loading once probes within 60m (min 8) finish, and lets distant probes complete post-load.")
            },
            {
                "sec.loading.reflect_defer.stats",
                new Entry(
                    "反射探针延后：已提前结束等待的远距探针 {0} 颗次",
                    "Distant probes deferred past load: {0}")
            },
            {
                "sec.loading.skip_save_first.label",
                new Entry(
                    "读档时跳过第一次资源清理（需 >= 12 GB 内存）",
                    "Skip first cleanup pass on save load (requires >= 12 GB RAM)")
            },
            {
                "sec.loading.skip_save_first.hint",
                new Entry(
                    "保留最后一次清理。仅在 Unity 保留量低于 4 GiB、Mono 堆低于 3 GiB 且读数有效时跳过第一遍。",
                    "Always keeps the final pass. Skips the first only with valid readings below 4 GiB Unity reserved and 3 GiB Mono heap.")
            },
            {
                "sec.loading.smart_unload.label",
                new Entry(
                    "大内存切小图智能延后资源卸载（需 >= 16 GB 内存）",
                    "Defer normal area UnloadUnusedAssets on large RAM (>= 16 GB)")
            },
            {
                "sec.loading.smart_unload.hint",
                new Entry(
                    "Unity 保留内存低于 4 GiB 且 Mono 堆低于 3 GiB 时，可连续延后最多 3 次首轮卸载。进入世界地图、超限或读数无效时保留首轮。",
                    "Defers the first unload for up to 3 transitions below 4 GiB Unity reserved and 3 GiB Mono heap. Keeps it on the World Map and when readings are high or unavailable.")
            },
            {
                "sec.loading.smart_unload.stats",
                new Entry(
                    "智能延后卸载：已延后 {0} 次（当前连续跳过 {1} / {2}）",
                    "Smart unload deferral: deferred {0} (current streak {1} / {2})")
            },
            {
                "sec.loading.responsive.label",
                new Entry(
                    "读档时让主线程继续刷新加载画面",
                    "Keep the loading screen responsive during threaded save loading")
            },
            {
                "sec.loading.responsive.hint",
                new Entry(
                    "当前状态 {0}。后台任务尚未完成时，下一帧再检查。已让出 {1} 帧，读档总时间可能不变。",
                    "Status {0}. Checks pending work again next frame. Frames yielded {1}. Total load time may stay the same.")
            },
            {
                "sec.loading.save_gc.label",
                new Entry(
                    "跳过存档/自动存档期间的主线程强制 GC.Collect",
                    "Skip blocking main-thread GC.Collect during saves & autosaves")
            },
            {
                "sec.loading.save_gc.hint",
                new Entry(
                    "仅在内存余量充足时跳过存档协程指定位置的强制 GC。内存紧张或读数不可用时保留原版 GC。已跳过 {0} 次。",
                    "Skips the save coroutine's forced GC only with memory headroom. Keeps GC under pressure or when readings are unavailable. Skipped {0} times.")
            },
            {
                "sec.loading.stats",
                new Entry(
                    "读图统计：跳过清理 普通 {0} 次 / 读档 {1} 次 | 跳过无效升级 {2} 个文件（{3} MB）| 反射烘焙加速 {4} 次",
                    "Loading stats: cleanups skipped normal {0} / save {1} | no-op upgrades skipped {2} files ({3} MB) | fast probe bakes {4}")
            },
            {
                "sec.loading.sub_startup",
                new Entry(
                    "启动期第三方 Mod 优化（需重启生效）",
                    "Startup Third-Party Mod Optimizations (restart to apply)")
            },
            {
                "sec.loading.cnp_defer.label",
                new Entry(
                    "延迟 CustomNpcPortraits 启动全库扫描",
                    "Defer CustomNpcPortraits startup blueprint scan")
            },
            {
                "sec.loading.cnp_defer.hint",
                new Entry(
                    "启动时跳过 popUnitNames 全量对话/Buff 扫描（SwarmRiddance 开启时自动回退原版），首次打开其 UMM 界面时按需补扫。",
                    "Skips the popUnitNames full Buff/Cue scan on startup (falls back to native if SwarmRiddance is enabled), running on demand when its UMM menu opens.")
            },
            {
                "sec.loading.codex_fast.label",
                new Entry(
                    "加速 CodexLib 蓝图缓存去重（O(1) 哈希表）",
                    "Optimize CodexLib BpCache deduplication (O(1) HashSet)")
            },
            {
                "sec.loading.codex_fast.hint",
                new Entry(
                    "将 CodexLib 蓝图加载与后续 Mod 注册时的 O(N^2) 线性列表查重改为 O(1) 哈希查重并预分配容量，缓存内容完全一致。",
                    "Replaces O(N^2) list Contains scans in CodexLib.BpCache LoadResources/AddResource with O(1) HashSet and pre-sized capacity.")
            },
            {
                "sec.loading.fast_bp.label",
                new Entry(
                    "启动期蓝图反序列化与 Mod 词条缓存加速（需重启生效）",
                    "Fast startup blueprint deserialization & mod encyclopedia tag cache (restart)")
            },
            {
                "sec.loading.fast_bp.hint",
                new Entry(
                    "缓存构造委托和类型查找。内存至少 16 GB 时尝试只读映射蓝图包。进入主菜单后释放映射和临时索引。",
                    "Caches constructors and type lookups. On systems with at least 16 GB of RAM, tries a read-only blueprint file mapping. Releases the view and temporary indexes at the main menu.")
            },
            {
                "sec.loading.fast_bp.stats",
                new Entry(
                    "映射读取 {0} 条 | 编译构造 {1} 次 | 引用 {2} | 类型缓存 {3} | 词条命中 {4}",
                    "Mapped reads {0} | compiled new {1} | refs {2} | types {3} | tag hits {4}")
            },
            {
                "sec.loading.startup_stats",
                new Entry(
                    "启动加速状态：CustomNpcPortraits={0} | CodexLib={1}",
                    "Startup opt status: CustomNpcPortraits={0} | CodexLib={1}")
            },
            {
                "sec.loading.cnp_not_found",
                new Entry("未检测到", "not detected")
            },
            {
                "sec.loading.cnp_deferred",
                new Entry("已延迟（待打开其菜单）", "deferred (pending menu)")
            },
            {
                "sec.loading.cnp_materialized",
                new Entry("已按需补扫（{0} ms）", "materialized ({0} ms)")
            },
            {
                "sec.loading.cnp_ready",
                new Entry("已挂载（未触发延迟）", "attached (not deferred)")
            },
            {
                "sec.loading.codex_not_found",
                new Entry("未检测到", "not detected")
            },
            {
                "sec.loading.codex_stats",
                new Entry("已加载 {0} 条（{1} ms），快速追加 {2} 次", "loaded {0} ({1} ms), fast adds {2}")
            },
            {
                "sec.loading.codex_ready",
                new Entry("已挂载（等待加载）", "attached (waiting)")
            },
            {
                "sec.npc.title",
                new Entry("NPC 与主城优化", "NPC & Hub Optimization")
            },
            {
                "sec.npc.views.label",
                new Entry("启用 NPC 模型按需延迟加载", "Enable deferred NPC view loading")
            },
            {
                "sec.npc.views.hint",
                new Entry(
                    "进图时先用轻量替身加载非关键远景 NPC，等队伍或镜头靠近再构建完整模型。",
                    "Uses lightweight dummies for distant non-critical NPCs and builds full models when the party or camera approaches.")
            },
            {
                "sec.npc.views.disabled_hint",
                new Entry(
                    "开启上方开关后，可配置覆盖范围、回城占位 NPC 延迟与预加载半径。",
                    "Enable the master toggle above to configure scope, placeholder deferral, and prewarm radius.")
            },
            {
                "sec.npc.views.uninit_hint",
                new Entry(
                    "NPC 延迟加载模块当前未初始化或已停用，请查看下方异常提示或高级状态栏。",
                    "NPC view deferral is currently inactive or uninitialized; check the status or error section below.")
            },
            {
                "sec.npc.lazy_levelup.label",
                new Entry(
                    "按需延迟占位 NPC 职业升级",
                    "Lazy placeholder NPC level-ups")
            },
            {
                "sec.npc.lazy_levelup.hint",
                new Entry(
                    "和平阵营按平民筛选。职业、专长或初始状态有风险时立即按原版升级。延迟单位在转敌、攻击、施法或参战前补齐等级。",
                    "Peaceful factions count as civilians. Risky classes, feats or initial effects level normally. Deferred units level before hostility, attacks, spellcasting or combat.")
            },
            {
                "sec.npc.lazy_levelup.stats",
                new Entry(
                    "已延后 {0} 人（隐藏 {1} / 尸体 {2} / 路人 {3}） | 已补齐 {4} 人 | 保护性放行 {5} 次 | 异常 {6} 次",
                    "Deferred {0} (hidden {1} / dead {2} / crowd {3}) | Restored {4} | Native fallbacks {5} | Errors {6}")
            },
            {
                "sec.npc.lazy_levelup.unavailable",
                new Entry("当前版本未能安装职业延迟补丁，NPC 按原版升级。请查看 UMM 日志。",
                    "Level deferral could not be installed. NPCs level normally. Check the UMM log.")
            },
            {
                "sec.npc.lazy_levelup.suspended",
                new Entry("补齐等级时出错，本次会话已暂停新的存活 NPC 延迟。请查看 UMM 日志。",
                    "A level-up failed. New deferrals of living NPCs are paused for this session. Check the UMM log.")
            },
            {
                "sec.runtime.title",
                new Entry("运行流畅度、内存与商人清理", "Runtime, Memory & Merchant")
            },
            {
                "sec.runtime.lifecycle.label",
                new Entry(
                    "升级与洗点界面订阅生命周期清理",
                    "Level-up & respec subscription lifecycle cleanup")
            },
            {
                "sec.runtime.lifecycle.hint",
                new Entry(
                    "在升级或洗点界面关闭后释放 UniRx 订阅句柄，避免反复打开角色面板后持续掉帧与泄漏。",
                    "Disposes captured UniRx subscriptions after level-up or respec closes, preventing cumulative slowdown.")
            },
            {
                "sec.runtime.merchant.label",
                new Entry(
                    "自动清理已成交的可堆叠卖出物品（保留独特装备与任务道具）",
                    "Discard sold stackable junk automatically (keeps unique & quest items)")
            },
            {
                "sec.runtime.merchant.hint",
                new Entry(
                    "警告：被清理的堆叠卖出物无法回购；商人原有库存、非堆叠物品及无法确认的物品均保持原样。",
                    "Warning: Discarded sold stacks cannot be bought back; native vendor stock, non-stackables, and unverified items stay untouched.")
            },
            {
                "sec.runtime.merchant.stats",
                new Entry(
                    "商人清理统计：已清理 {0} 堆 / 共 {1} 件 | 状态：{2}",
                    "Merchant cleanup stats: removed {0} stacks / {1} items | status: {2}")
            },
            {
                "sec.runtime.merchant.halted",
                new Entry("已暂停（安全回退）", "Paused (safe fallback)")
            },
            {
                "sec.runtime.merchant.active",
                new Entry("正常运行中", "Running normally")
            },
            {
                "sec.runtime.selection_overtip.label",
                new Entry(
                    "选中去重与头顶动画消抖（改善移动连点头像掉帧）",
                    "Selection dedupe & overtip tween guard (fixes portrait click FPS drops)")
            },
            {
                "sec.runtime.selection_overtip.hint",
                new Entry(
                    "已单独选中同一队员时不再重复广播全队切换事件（镜头居中仍生效），并跳过隐藏 NPC 头顶的 DOTween 动画叠加。",
                    "Skips redundant single-unit reselection EventBus broadcasts while keeping camera centering, and guards hidden NPC overtip tweens.")
            },
            {
                "sec.runtime.selection_overtip.stats",
                new Entry(
                    "选中/头顶统计：跳过重复重选 {0} 次 | 跳过隐藏头顶 {1} 次 | 清理重叠动画 {2} 批",
                    "Selection/Overtip stats: skipped reselects {0} | skipped hidden {1} | killed tween batches {2}")
            },
            {
                "sec.runtime.fast_chargen.label",
                new Entry(
                    "开卡与升级界面防重算批处理（变体/专长切换提速）",
                    "Batch CharGen & Level-Up preview rebuilds (faster archetype/feat switching)")
            },
            {
                "sec.runtime.fast_chargen.hint",
                new Entry(
                    "合并切换变体或替换已选专长时多次冗余的人物深拷贝重算，复用未变化的推荐度图标，并跳过重复的搜索列表重建。",
                    "Batches redundant full-unit preview deep-copies when switching archetypes or replacing selected feats, reuses unchanged recommendation markers, and skips duplicate search list rebuilds.")
            },
            {
                "sec.runtime.fast_chargen.stats",
                new Entry(
                    "开卡/升级统计：合并预览重算 {0} 次 | 复用推荐图标 {1} 次 | 跳过重复搜索 {2} 次",
                    "CharGen/Level-Up stats: merged preview rebuilds {0} | reused markers {1} | skipped search rebuilds {2}")
            },
            {
                "sec.runtime.party_buffs.label",
                new Entry("按需加载队伍状态图标", "Load party buff overflow on demand")
            },
            {
                "sec.runtime.party_buffs.hint",
                new Entry("仅展开时创建额外图标，收起时回收。与 WrathTweaks 互斥。", "Recycle hidden icons on collapse. Unavailable with WrathTweaks.")
            },
            {
                "sec.runtime.progression.label",
                new Entry("[实验] 加快角色进展页打开", "[Experimental] Faster character progression panel")
            },
            {
                "sec.runtime.progression.hint",
                new Entry("首次打开只构建一次进展树，关闭时释放等级订阅。已跳过 {0} 次重复刷新。",
                    "Builds the tree once on open and releases its level subscription on close. Skipped {0} refreshes.")
            },
            {
                "sec.runtime.fast_font.label",
                new Entry(
                    "动态字体图集与字偶距优化（缓解升级/开卡中文字体卡顿）",
                    "Dynamic font atlas & kerning fix (eliminates CJK level-up stalls)")
            },
            {
                "sec.runtime.fast_font.hint",
                new Entry(
                    "跳过大字库（>256 字形）新增汉字时的 O(N^2) 全表字偶距重扫，将单参动态字库从 1024@90px 优化为 2048@42px 减少多图集子网格，并缓存 FontMod 映射与去重写盘。",
                    "Skips O(N^2) runtime kerning rescans on large (>256 glyph) dynamic fonts, optimizes 1-arg dynamic atlases from 1024@90px to 2048@42px, and caches FontMod lookups & disk saves.")
            },
            {
                "sec.runtime.fast_font.stats",
                new Entry(
                    "字体优化统计：跳过字偶距重扫 {0} 次 | 优化图集 {1} 个 | FontMod 映射缓存命中 {2} 次 | 跳过写盘 {3} 次",
                    "Font opt stats: skipped kerning rescans {0} | optimized atlases {1} | FontMod cache hits {2} | skipped disk saves {3}")
            },
            {
                "sec.runtime.corpse_cleanup.label",
                new Entry(
                    "离开地图进入大地图后自动清除无特殊战利品尸体",
                    "Auto-clean ordinary corpses when leaving to World Map")
            },
            {
                "sec.runtime.corpse_cleanup.hint",
                new Entry(
                    "进入世界地图暂存原区域时，移除已彻底死亡且不含任务、独特、命名、不可移除或 Mod 道具的普通占位尸体（保留队友与剧情尸体）。",
                    "When stashing an area upon entering the World Map, drops finally-dead corpses carrying only verified common vendor junk (keeps companions and story corpses).")
            },
            {
                "sec.runtime.corpse_cleanup.stats",
                new Entry(
                    "尸体清理统计：已清理 {0} 具（跨越 {1} 个区域）| 保留特殊/带装备尸体 {2} 具",
                    "Corpse cleanup stats: removed {0} corpses across {1} areas | kept {2} with special/kept items")
            },
            {
                "frames.title",
                new Entry("帧时间对照 · 第 {0} 段", "Frame times · Run {0}")
            },
            {
                "frames.help",
                new Entry("先开始新分段，再走同一路线。当前段与上一段分别统计，帧时间越低越好。GC 同帧只表示同时发生。",
                    "Start a run and repeat the same route. Compare it with the previous run. Lower times are better. GC overlap does not imply causation.")
            },
            {
                "frames.ingame", new Entry("游戏中", "In game")
            },
            {
                "frames.loading", new Entry("加载中", "Loading")
            },
            {
                "frames.menu", new Entry("菜单", "Menu")
            },
            {
                "frames.stats",
                new Entry("第 {0} 段  {1:F1} 秒 · {2:F1} FPS  |  P50 / P95 / P99  {3:F1} / {4:F1} / {5:F1} ms  |  最慢 {6:F1} ms  |  ≥50 ms 共 {7} 帧，GC 同帧 {8}",
                    "Run {0}  {1:F1} s · {2:F1} FPS  |  P50 / P95 / P99  {3:F1} / {4:F1} / {5:F1} ms  |  Worst {6:F1} ms  |  ≥50 ms {7} frames, {8} with GC")
            },
            {
                "frames.next",
                new Entry("结束本段并开始下一段", "Finish run and start next")
            },
            {
                "sec.adv.light.label",
                new Entry("轻量诊断（帧时间、内存和加载阶段）", "Lightweight diagnostics (frames, memory and loading stages)")
            },
            {
                "sec.adv.light.hint",
                new Entry("轻量模式跳过逐方法、法术书与反射探针计时。切换模式会另开日志并重置面板计时。",
                    "Skips per-method, spellbook and reflection probe timings. Switching modes starts a new log and resets the frame display.")
            },
            {
                "sec.adv.title",
                new Entry("高级、兼容性与诊断工具", "Advanced, Compatibility & Diagnostics")
            },
            {
                "sec.adv.badge_on",
                new Entry("诊断开", "Diagnostics ON")
            },
            {
                "sec.adv.badge_off",
                new Entry("诊断关", "Diagnostics OFF")
            },
            {
                "sec.adv.sub_compat",
                new Entry("兼容性修复", "Compatibility")
            },
            {
                "sec.adv.legacy_enchant.label",
                new Entry(
                    "[实验] 旧存档附魔容错（上下文为空时跳过 Dispose，默认关）",
                    "[Experimental] Legacy save enchantment tolerance (skip null-context Dispose, default off)")
            },
            {
                "sec.adv.legacy_enchant.hint",
                new Entry(
                    "读取早期版本或卸除 Mod 后的存档时跳过空上下文的附魔清理；已拦截异常回调 {0} 次。",
                    "Skips null-context enchantment teardown on old or modded saves; suppressed {0} calls.")
            },
            {
                "sec.adv.sub_experiments",
                new Entry("附加优化选项", "Additional Optimizations")
            },
            {
                "sec.adv.direct_readback.label",
                new Entry("直接回读角色大图（实验，重启生效）", "Direct atlas readback (experimental, restart required)")
            },
            {
                "sec.adv.direct_readback.hint",
                new Entry("需开启贴图队列加速，关闭图集复用并重启。至少 8 个逻辑处理器。完成 {0} 次，失败 {1} 次。",
                    "Requires atlas queue acceleration, atlas reuse off, a restart and 8+ logical processors. Completed {0}, failed {1}.")
            },
            {
                "sec.adv.fast_texture.label",
                new Entry(
                    "加载时加速角色贴图图集队列",
                    "Burst character texture atlas queue on loading")
            },
            {
                "sec.adv.fast_texture.hint",
                new Entry(
                    "等待贴图压缩时推进队列。至少 8 个逻辑处理器时可并行压缩大图。本次额外推进 {0} 次，辅助线程完成 {1} 个分块。",
                    "Advances the atlas queue while loading. With 8 or more logical processors, large textures can use parallel compression. Extra updates {0}, blocks finished by helpers {1}.")
            },
            {
                "sec.adv.aura_scans.label",
                new Entry("精简光环目标检查", "Optimize aura target checks")
            },
            {
                "sec.adv.aura_scans.hint",
                new Entry("光环和其他区域效果照常扫描。跳过已判定不合格目标的名单查找，减少无需法术抗力检定时的临时分配。保留原版范围、免疫和回合规则。与 WrathTweaks 互斥。", "Keep native scan timing and range for auras and other area effects. Skip roster searches for rejected targets and reduce allocations when no spell resistance roll is needed. Immunity and round rules are unchanged. Unavailable with WrathTweaks.")
            },
            {
                "sec.adv.spellbook_fast.label",
                new Entry(
                    "复制预览法术书时跳过已学法术",
                    "Skip already-known spells when copying spellbooks")
            },
            {
                "sec.adv.spellbook_fast.hint",
                new Entry(
                    "仅限角色预览，关闭诊断仍可用。本次已跳过 {0} 次重复添加。",
                    "Preview only. Works with logging off. Skipped {0} duplicate additions this session.")
            },
            {
                "sec.adv.sub_diag",
                new Entry("诊断日志与调试", "Diagnostics & Debugging")
            },
            {
                "sec.adv.diagnostics.label",
                new Entry(
                    "记录性能诊断日志（生成 JSONL 用于分析读图与帧耗时）",
                    "Record session diagnostics log (JSONL telemetry for load and frame analysis)")
            },
            {
                "sec.adv.diagnostics.path",
                new Entry("当前日志：{0}{1}", "Log file: {0}{1}")
            },
            {
                "sec.adv.diagnostics.limit",
                new Entry("（已达体积上限，停止写入）", " (size cap reached)")
            },
            {
                "sec.adv.debug_reload.label",
                new Entry(
                    "[测试] 按 F11 把当前区域当普通切换重新加载（不存档，仅用于测速）",
                    "[Debug] Press F11 to reload current area as a normal transition (no save, benchmarking only)")
            },
            {
                "sec.adv.sub_status",
                new Entry("模块激活状态", "Active Module Summary")
            },
            {
                "sec.adv.status_summary",
                new Entry(
                    "生命周期={0} | NPC视图={1} | 读图优化={2}（跳清理={3}，升级快路径={4}）| 商人清理={5} | 诊断={6} | 运行时增量GC={7}",
                    "Lifecycle={0} | NpcViews={1} | Load={2} (skipCleanup={3}, saveUpgrade={4}) | Merchant={5} | Diagnostics={6} | RuntimeIncrGC={7}")
            },
            {
                "common.on",
                new Entry("开", "ON")
            },
            {
                "common.off",
                new Entry("关", "OFF")
            },
            {
                "err.title",
                new Entry("模块异常提示", "Module Warnings / Errors")
            },
            {
                "err.lifecycle",
                new Entry("生命周期清理", "Lifecycle")
            },
            {
                "err.npc",
                new Entry("NPC 延迟加载", "NPC views")
            },
            {
                "err.load",
                new Entry("读图优化", "Load cleanup")
            },
            {
                "err.merchant",
                new Entry("商人清理", "Merchant")
            },
            {
                "err.diag",
                new Entry("诊断日志", "Diagnostics")
            }
        };

        internal static IEnumerable<string> AllKeys => Entries.Keys;

        internal static bool ResolveIsChinese(
            string languageSetting,
            Locale? gameLocale,
            Locale? packLocale,
            string uiCultureName,
            bool systemIsChinese = false)
        {
            string mode = UiLanguage.Normalize(languageSetting);
            if (mode == UiLanguage.Zh) return true;
            if (mode == UiLanguage.En) return false;

            if (gameLocale.HasValue && gameLocale.Value != Locale.Sound)
                return gameLocale.Value == Locale.zhCN;
            if (packLocale.HasValue && packLocale.Value != Locale.Sound)
                return packLocale.Value == Locale.zhCN;
            if (!string.IsNullOrEmpty(uiCultureName))
                return uiCultureName.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
            return systemIsChinese;
        }

        internal static bool CurrentIsChinese(Configuration config)
        {
            Locale? gameLocale = null;
            Locale? packLocale = null;
            string uiCultureName = null;
            bool systemIsChinese = false;

            try { gameLocale = LocalizationManager.CurrentLocale; } catch { }
            try { packLocale = LocalizationManager.CurrentPack?.Locale; } catch { }
            try { uiCultureName = CultureInfo.CurrentUICulture?.Name; } catch { }
            try
            {
                SystemLanguage sysLang = Application.systemLanguage;
                systemIsChinese = sysLang == SystemLanguage.Chinese ||
                    sysLang == SystemLanguage.ChineseSimplified ||
                    sysLang == SystemLanguage.ChineseTraditional;
            }
            catch { }

            return ResolveIsChinese(config?.UiLanguage, gameLocale, packLocale, uiCultureName, systemIsChinese);
        }

        internal static string Get(string key, bool zh)
        {
            if (string.IsNullOrEmpty(key) || !Entries.TryGetValue(key, out Entry entry))
                return key ?? string.Empty;
            return zh ? entry.Zh : entry.En;
        }

        internal static (string Zh, string En) GetPair(string key)
        {
            if (string.IsNullOrEmpty(key) || !Entries.TryGetValue(key, out Entry entry))
                return (null, null);
            return (entry.Zh, entry.En);
        }

        internal static string Format(string key, bool zh, params object[] args)
        {
            string template = Get(key, zh);
            if (args == null || args.Length == 0) return template;
            return string.Format(CultureInfo.InvariantCulture, template, args);
        }
    }
}
