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
            {
                "header.title",
                new Entry(
                    "PerformanceImprove 0.7.0 — 性能优化套件",
                    "PerformanceImprove 0.7.0 — Performance Suite")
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
                    "普通切图会连续注册两次几乎相同的资源清理；开启后跳过冗余的第二次清理（推荐开启）。",
                    "Normal transitions queue two nearly identical cleanup passes; skipping the redundant second pass saves time (recommended).")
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
                    "[实验] 读图时加速反射探针烘焙",
                    "[Experimental] Faster reflection probe bake during loading")
            },
            {
                "sec.loading.reflect_bake.hint",
                new Entry(
                    "读图烘焙期间临时切换为 AllFacesAtOnce 并解除垂直同步上限，加载完成后自动恢复原设置。",
                    "Temporarily switches probes to AllFacesAtOnce and uncaps VSync during loading bakes, restoring settings right after.")
            },
            {
                "sec.loading.skip_save_first.label",
                new Entry(
                    "[实验] 读档时跳过第一次资源清理（需 >= 12 GB 内存）",
                    "[Experimental] Skip first cleanup pass on save load (requires >= 12 GB RAM)")
            },
            {
                "sec.loading.skip_save_first.hint",
                new Entry(
                    "读档末尾仍会执行第二次完整清理；内存充足（>= 12 GB）时开启可进一步缩短读档耗时。",
                    "The final post-load cleanup still runs; skipping the initial pass speeds up save loads on >= 12 GB RAM systems.")
            },
            {
                "sec.loading.smart_unload.label",
                new Entry(
                    "[实验] 大内存切小图智能延后资源卸载（需 >= 16 GB 内存）",
                    "[Experimental] Defer normal area UnloadUnusedAssets on large RAM (>= 16 GB)")
            },
            {
                "sec.loading.smart_unload.hint",
                new Entry(
                    "内存充裕且 Unity 保留 < 4 GB / Mono 堆 < 3 GB 时延后普通切图卸载（最多连续 3 次，进入大地图或超阈值自动完整清理）。",
                    "Defers normal-area asset cleanup while Reserved < 4 GB and Mono < 3 GB (up to 3 consecutive transitions; always flushes on World Map or above thresholds).")
            },
            {
                "sec.loading.smart_unload.stats",
                new Entry(
                    "智能延后卸载：已延后 {0} 次（当前连续跳过 {1} / {2}）",
                    "Smart unload deferral: deferred {0} (current streak {1} / {2})")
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
                    "[实验] 延迟 CustomNpcPortraits 启动全库扫描",
                    "[Experimental] Defer CustomNpcPortraits startup blueprint scan")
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
                    "[实验] 加速 CodexLib 蓝图缓存去重（O(1) 哈希表）",
                    "[Experimental] Optimize CodexLib BpCache deduplication (O(1) HashSet)")
            },
            {
                "sec.loading.codex_fast.hint",
                new Entry(
                    "将 CodexLib 蓝图加载与后续 Mod 注册时的 O(N^2) 线性列表查重改为 O(1) 哈希查重并预分配容量，缓存内容完全一致。",
                    "Replaces O(N^2) list Contains scans in CodexLib.BpCache LoadResources/AddResource with O(1) HashSet and pre-sized capacity.")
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
                    "[实验] 按需延迟占位 NPC 职业升级",
                    "[Experimental] Lazy placeholder NPC level-ups")
            },
            {
                "sec.npc.lazy_levelup.hint",
                new Entry(
                    "场景恢复占位 NPC 时对隐藏、尸体及脱战非敌对路人延后 AddClassLevels，并在对话/检视/入战/复活时补激活。",
                    "Defers AddClassLevels on hidden, dead, and out-of-combat non-hostile placeholders on BecomeUnit; materializes on demand.")
            },
            {
                "sec.npc.lazy_levelup.stats",
                new Entry(
                    "延迟升级统计：已延后 {0} 人（隐藏 {1} / 尸体 {2} / 路人 {3}）| 已补激活 {4} 人",
                    "Lazy level-up stats: deferred {0} (hidden {1} / dead {2} / hub {3}) | materialized {4}")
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
                    "[实验] 选中去重与头顶动画消抖（改善移动连点头像掉帧）",
                    "[Experimental] Selection dedupe & overtip tween guard (fixes portrait click FPS drops)")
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
                "sec.runtime.corpse_cleanup.label",
                new Entry(
                    "[实验] 离开地图进入大地图后自动清除无特殊战利品尸体",
                    "[Experimental] Auto-clean ordinary corpses when leaving to World Map")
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
                new Entry("A/B 对照实验（默认关闭）", "Legacy A/B Experiments (default off)")
            },
            {
                "sec.adv.fast_texture.label",
                new Entry(
                    "[实验] 加载时加速角色贴图图集队列（历史 A/B 无收益，默认关）",
                    "[Experimental] Burst character texture atlas queue on loading (no A/B gain, default off)")
            },
            {
                "sec.adv.fast_texture.hint",
                new Entry(
                    "纹理压缩等待期间每帧多推进图集队列；本次会话已额外推进 {0} 次。",
                    "Runs extra CharacterAtlasService updates while waiting on texture compression; pumped {0} times.")
            },
            {
                "sec.adv.spellbook_fast.label",
                new Entry(
                    "[实验] 复制预览法术书时跳过已学法术（仅 A/B 诊断，默认关）",
                    "[Experimental] Skip already-known spells when copying spellbooks (A/B test, default off)")
            },
            {
                "sec.adv.spellbook_fast.hint",
                new Entry(
                    "跳过重复添加预览单位已掌握的法术，用于对比角色预览创建耗时。",
                    "Skips re-adding spells already known by the unit during preview creation.")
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
