"""Summarize PerformanceImprove JSONL diagnostics.

Usage:
    python scripts/analyze_performance_log.py LOG.jsonl [MORE.jsonl ...] [--out report.md]
    python scripts/analyze_performance_log.py --selftest

Reads the session log written by PerformanceImprove (Mods/PerformanceImprove/Logs/perf-*.jsonl).
Only observations are reported; nothing is inferred beyond the recorded records.
"""
from __future__ import annotations

import argparse
import json
import math
import statistics
from collections import Counter, defaultdict
from datetime import datetime
from pathlib import Path


def read_records(path: Path):
    records = []
    bad = 0
    with path.open(encoding="utf-8-sig", errors="replace") as stream:
        for line in stream:
            line = line.strip()
            if not line:
                continue
            try:
                record = json.loads(line)
                if isinstance(record, dict) and isinstance(record.get("k"), str):
                    records.append(record)
                else:
                    bad += 1
            except json.JSONDecodeError:
                bad += 1
    return records, bad


def fmt_ms(value):
    return f"{value:,.1f}"


def valid_frame(row):
    counts = ("frames", "segment", "over50", "over100", "over250", "long_with_gc", "gc0_delta")
    measurements = ("seconds", "p99_ms", "worst_ms", "ms_in_over50", "mono_heap_mb")
    if any(type(row[k]) is not int or row[k] < 0 for k in counts if k in row):
        return False
    if any(type(row[k]) not in (int, float) or not 0 <= row[k] < math.inf for k in measurements if k in row):
        return False
    return row.get("frames", 0) > 0 and row.get("seconds", 0) > 0 and row.get("segment", 1) > 0


def comparable_frame(row):
    if not valid_frame(row) or not all(k in row for k in ("over50", "over100", "over250", "ms_in_over50")):
        return False
    # Tail counts overlap. LogSink rounds seconds to three decimals.
    minimum = 50 * row["over50"] + 50 * row["over100"] + 150 * row["over250"]
    return (row["over250"] <= row["over100"] <= row["over50"] <= row["frames"]
            and minimum <= row["ms_in_over50"] <= row["seconds"] * 1000 + 0.501
            and bool(row["over50"]) == bool(row["ms_in_over50"]))


def slice_ms(value):
    return f"{value / 1_000_000:.6f}".rstrip("0").rstrip(".") if type(value) is int and value >= 0 else "未知"


def percentile(values, fraction):
    if not values:
        return 0.0
    ordered = sorted(values)
    index = min(len(ordered) - 1, max(0, int(round(fraction * (len(ordered) - 1)))))
    return ordered[index]


def parse_bins(value, frames):
    """Reject partial windows rather than biasing the pooled distribution."""
    if not isinstance(value, str) or not value:
        return None
    bins = {}
    try:
        for pair in value.split(","):
            ms, count = map(int, pair.split(":"))
            if not 0 <= ms <= 1000 or count <= 0 or ms in bins:
                return None
            bins[ms] = count
    except ValueError:
        return None
    return bins if sum(bins.values()) == frames else None


def frame_percentile(entry, fraction):
    if not entry["frames"] or entry["bins"] is None:
        return None
    rank = math.ceil(entry["frames"] * fraction)
    for ms, count in sorted(entry["bins"].items()):
        rank -= count
        if rank <= 0:
            return min(entry["worst_ms"], ms + 0.5) if ms < 1000 else entry["worst_ms"]


def aggregate_frames_by_bucket(frames_records):
    buckets = {}
    for row in frames_records:
        b = str(row.get("bucket") or "unknown")
        entry = buckets.setdefault(
            b,
            {
                "frames": 0,
                "seconds": 0.0,
                "bins": Counter(),
                "max_window_p99": 0.0,
                "worst_ms": 0.0,
                "over50": 0,
                "over100": 0,
                "over250": 0,
                "ms_in_over50": 0.0,
                "long_with_gc": 0,
                "gc0_delta": 0,
                "mono_heap_peak_mb": 0.0,
                "alloc_samples": 0,
                "alloc_bytes": 0,
                "alloc_peak_bytes": 0,
            },
        )
        fr = int(row.get("frames") or 0)
        entry["frames"] += fr
        entry["seconds"] += float(row.get("seconds") or 0.0)
        if entry["bins"] is not None:
            bins = parse_bins(row.get("bins_ms"), fr)
            if bins is None:
                entry["bins"] = None
            else:
                entry["bins"].update(bins)
        entry["max_window_p99"] = max(entry["max_window_p99"], float(row.get("p99_ms") or 0.0))
        entry["worst_ms"] = max(entry["worst_ms"], float(row.get("worst_ms") or 0.0))
        entry["over50"] += int(row.get("over50") or 0)
        entry["over100"] += int(row.get("over100") or 0)
        entry["over250"] += int(row.get("over250") or 0)
        entry["ms_in_over50"] += float(row.get("ms_in_over50") or 0.0)
        entry["long_with_gc"] += int(row.get("long_with_gc") or 0)
        entry["gc0_delta"] += int(row.get("gc0_delta") or 0)
        entry["mono_heap_peak_mb"] = max(entry["mono_heap_peak_mb"], float(row.get("mono_heap_mb") or 0.0))
        samples, total, peak = (row.get(k) for k in ("alloc_samples", "alloc_bytes", "alloc_peak_bytes"))
        if (all(type(n) is int and measured(n) for n in (samples, total, peak))
                and 0 < samples <= fr and peak <= total <= samples * peak):
            entry["alloc_samples"] += samples
            entry["alloc_bytes"] += total
            entry["alloc_peak_bytes"] = max(entry["alloc_peak_bytes"], peak)

    summary = {}
    for b, entry in buckets.items():
        secs = entry["seconds"]
        mins = secs / 60.0 if secs > 0 else 0.0
        fr = entry["frames"]
        summary[b] = {
            "frames": fr,
            "seconds": secs,
            "avg_ms": (secs * 1000.0 / fr) if fr > 0 else 0.0,
            "p50_ms": frame_percentile(entry, 0.50),
            "p95_ms": frame_percentile(entry, 0.95),
            "p99_ms": frame_percentile(entry, 0.99),
            "max_window_p99": entry["max_window_p99"],
            "worst_ms": entry["worst_ms"],
            "over50": entry["over50"],
            "over100": entry["over100"],
            "over250": entry["over250"],
            "over50_per_min": (entry["over50"] / mins) if mins > 0 else 0.0,
            "over100_per_min": (entry["over100"] / mins) if mins > 0 else 0.0,
            "over250_per_min": (entry["over250"] / mins) if mins > 0 else 0.0,
            "ms_in_over50": entry["ms_in_over50"],
            "ms_in_over50_per_min": (entry["ms_in_over50"] / mins) if mins > 0 else 0.0,
            "long_with_gc": entry["long_with_gc"],
            "gc0_delta": entry["gc0_delta"],
            "gc0_per_min": (entry["gc0_delta"] / mins) if mins > 0 else 0.0,
            "mono_heap_peak_mb": entry["mono_heap_peak_mb"],
            "alloc_samples": entry["alloc_samples"],
            "alloc_bytes": entry["alloc_bytes"] if entry["alloc_samples"] else None,
            "alloc_peak_bytes": entry["alloc_peak_bytes"] if entry["alloc_samples"] else None,
        }
    return summary


def frame_table(frames):
    out = [
        "| 分段 | 秒 | 帧数 | 均帧 ms | P50 / P95 / P99 ms | 最慢 ms | ≥50ms/min | ≥100ms/min | ≥250ms/min | ≥50ms耗时 ms/min | 长帧与GC重合 | GC0/min | Mono堆峰值 MB |",
        "|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|",
    ]
    groups = {"全程": frames}
    allocations = []
    segments = defaultdict(list)
    for row in frames:
        segments[row.get("segment", 1)].append(row)
    if len(segments) > 1 or 1 not in segments:
        groups.update({f"第 {key} 段": rows for key, rows in segments.items()})
    for name, rows in groups.items():
        summary = aggregate_frames_by_bucket(rows)
        for bucket, s in sorted(summary.items()):
            percentiles = (f"{s['p50_ms']:.1f} / {s['p95_ms']:.1f} / {s['p99_ms']:.1f}"
                           if s["p99_ms"] is not None else f"窗 P99 最大 {s['max_window_p99']:.1f}")
            out.append(
                f"| {name} {bucket} | {s['seconds']:.1f} | {s['frames']} | {s['avg_ms']:.2f} | {percentiles} | {s['worst_ms']:.1f} | "
                f"{s['over50_per_min']:.2f} | {s['over100_per_min']:.2f} | {s['over250_per_min']:.2f} | "
                f"{s['ms_in_over50_per_min']:.1f} | {s['long_with_gc']} | {s['gc0_per_min']:.2f} | {s['mono_heap_peak_mb']:.1f} |"
            )
            samples = s["alloc_samples"]
            mean = f"{s['alloc_bytes'] / samples:.1f}" if samples else "—"
            allocations.append(f"| {name} {cell(bucket)} | {samples}/{s['frames']} | {cell(s['alloc_bytes'])} | "
                               f"{mean} | {cell(s['alloc_peak_bytes'])} |")
    out.extend(["", "分位数按 1 ms 直方图合并估算，≥1000 ms 的区间使用最慢帧。旧日志或缺失直方图的分段只显示窗口 P99 最大值。", ""])
    if any("alloc_samples" in r for r in frames):
        out.extend(["### 每帧托管分配（GC Allocated In Frame）", "",
                    "仅汇总 Unity 计数器的有效样本，缺测显示「—」。分配量反映新分配的字节数，内存占用见内存快照。", "",
                    "| 分段 | 有效样本/帧数 | 样本合计 B | 每样本均值 B | 峰值 B |",
                    "|---|---:|---:|---:|---:|", *allocations, ""])
    return out


def measured(value):
    return type(value) in (int, float) and 0 <= value < 2**63


def cell(value):
    if value is None or value == "":
        return "—"
    return " ".join(str(value).splitlines()).replace("|", r"\|")


def switch(value):
    return "开" if value is True else "关" if value is False else "—"


def clock_ms(value):
    return f"{value:.3f}" if measured(value) else "—"


def runtime_tables(records):
    out, settings, windows = [], [], []
    costs = {"controller": defaultdict(dict), "timing": defaultdict(dict)}
    for row in records:
        kind = row["k"]
        if kind == "dispatch":
            state = row.get("available")
            status = "可用" if state is True else "不可用" if state is False else "状态未知"
            missing = f"。缺失项有 {cell(row['missing'])}" if row.get("missing") else ""
            out.append(f"- 控制器计时{status}{missing}。")
        segment = row.get("segment", 1)
        if type(segment) is not int or segment < 1:
            continue
        if kind in ("session", "segment") and ("runtime_optimizations" in row or "shared_budget" in row):
            settings.append(f"| {segment} | {switch(row.get('runtime_optimizations'))} | "
                            f"{switch(row.get('shared_budget'))} | {switch(row.get('skeleton_requested'))} |")
        if kind == "main_thread" and measured(row.get("seconds")) and row["seconds"] > 0:
            cycles = row.get("cpu_cycles")
            cycles = cycles if type(cycles) is int and measured(cycles) else "—"
            windows.append(f"| {cell(row.get('t'))} | {segment} | {row['seconds']:.3f} | "
                           f"{clock_ms(row.get('cpu_ms'))} | {cycles} | {switch(row.get('dispatcher'))} |")
        if kind not in costs:
            continue
        if kind == "timing" and "segment" not in row:
            segment = 0
        name = row.get("method" if kind == "timing" else "type")
        calls, errors = row.get("calls"), row.get("exceptions", 0)
        total, peak = row.get("total_ms"), row.get("max_ms")
        if not (isinstance(name, str) and name.strip() and type(calls) is int and 0 < calls < 2**63
                and type(errors) is int and 0 <= errors <= calls and measured(total) and measured(peak) and peak <= total):
            continue
        entry = costs[kind][segment].setdefault(name, {"calls": 0, "total": 0.0, "max": 0.0, "errors": 0})
        entry["calls"] += calls
        entry["total"] += total
        entry["max"] = max(entry["max"], peak)
        entry["errors"] += errors

    if out:
        out.append("")
    if settings:
        out.extend(["| 分段 | 运行时优化 | 共享帧预算 | 骨骼复用开关 |", "|---:|---|---|---|", *settings, ""])
    snapshots = [r for r in records if r["k"] == "memory" and "class_queries" in r]
    if snapshots:
        last = snapshots[-1]
        pressure = [r["system_low"] for r in snapshots if type(r.get("system_low")) is bool]
        headroom = []
        for key, title in (("free_physical_mb", "最低可用物理内存"), ("free_commit_mb", "最低可用提交余量")):
            values = [r[key] for r in snapshots if type(r.get(key)) is int and measured(r[key])]
            if values:
                headroom.append(f"{title} {min(values)} MiB")

        def count(key):
            value = last.get(key)
            return str(value) if type(value) is int and measured(value) else "—"

        values = [count(k) for k in ("class_queries", "buff_queries", "offensive_queries", "surprise_queries")]
        values += [switch(last.get("skeleton_reuse")), count("skeleton_hits"), count("budget_batches"),
                   count("budget_skips"), clock_ms(last.get("budget_ms")), count("frustum_hits"), count("fact_queries")]
        out.extend(["### 优化命中与后台工作（末次快照）", "",
                    "查询和骨骼命中从模块载入起累计，预算从上次配置起累计。命中次数不能换算为实际节省的字节或时间。",
                    "，".join([f"系统内存紧张的采样数为 {sum(pressure)}/{len(pressure)}", *headroom]) + "。", "",
                    "| 职业 | 增益 | 攻击指令 | 突袭指令 | 骨骼复用启用 | 骨骼命中 | 后台批次 | 推迟次数 | 后台 ms | 视锥复用 | 效果查询 |",
                    "|---:|---:|---:|---:|---|---:|---:|---:|---:|---:|---:|", "| " + " | ".join(values) + " |", ""])
    if windows:
        out.extend(["### 主线程 CPU 时间（main_thread）", "",
                    "每行对应一个采样窗口。主线程的 CPU 时间与控制器调用的经过时间分别计量，缺测显示「—」。", "",
                    "| 窗口结束秒 | 段 | 窗口秒 | 主线程 CPU ms | 主线程 CPU 周期 | 控制器计时 |",
                    "|---:|---:|---:|---:|---:|---|", *windows, ""])
    for kind, title, limit in (("controller", "控制器", 10), ("timing", "方法", 30)):
        if not costs[kind]:
            continue
        out.extend([f"### {title}耗时（{kind}，每段累计前 {limit}）", "",
                    f"| 段 | {title} | 次数 | 合计 ms | 单次最大 ms | 异常 | 单次平均 ms |",
                    "|---:|---|---:|---:|---:|---:|---:|"])
        for segment, group in sorted(costs[kind].items()):
            for name, entry in sorted(group.items(), key=lambda item: -item[1]["total"])[:limit]:
                out.append(f"| {segment or '未分段'} | {cell(name)} | {entry['calls']} | {entry['total']:.3f} | "
                           f"{entry['max']:.3f} | {entry['errors']} | {entry['total'] / entry['calls']:.3f} |")
        out.append("")
    return out


def stall_table(stalls):
    valid = [s for s in stalls if measured(s.get("ms")) and s["ms"] >= 100]
    if not valid:
        return []
    out = ["### 卡顿明细（stall）", "",
           f"记录到 {len(valid)} 帧耗时至少 100 ms。按耗时列出最慢的 20 帧，事件同时发生不能证明因果关系。", "",
           "| 秒 | 段 | 场景 | 帧时 ms | 区域 | 加载阶段 | GC0 | 恢复视图 | 补等级 | UI 更新 | 最慢调用 | 耗时 ms |",
           "|---:|---:|---|---:|---|---|---:|---:|---:|---:|---|---:|"]
    detail = any("alloc_bytes" in row or "controller" in row for row in valid)
    if detail:
        out[-2] += " 分配 B | 最慢控制器 | 单次 ms | 控制器合计 ms |"
        out[-1] += "---:|---|---:|---:|"
    for row in sorted(valid, key=lambda s: -s["ms"])[:20]:
        peak = row.get("peak")
        elapsed = fmt_ms(row["peak_ms"]) if peak and measured(row.get("peak_ms")) else None
        fields = [row.get("t"), row.get("segment"), cell(row.get("bucket")).lower(), fmt_ms(row["ms"]),
                  row.get("area"), row.get("stage"), row.get("gc0_delta"), row.get("views"), row.get("levels"),
                  row.get("ui_updates"), peak, elapsed]
        if detail:
            allocated, controller = row.get("alloc_bytes"), row.get("controller")
            fields.extend([allocated if type(allocated) is int and measured(allocated) else None, controller,
                           clock_ms(row.get("controller_ms")) if controller else None, clock_ms(row.get("controllers_ms"))])
        out.append("| " + " | ".join(map(cell, fields)) + " |")
    return out + [""]


def visit_table(memories):
    last = {}
    rows = []
    for row in memories:
        area = row.get("area")
        if row.get("reason") != "visit" or not isinstance(area, str) or area in ("", "none", "unavailable"):
            continue
        cells = [cell(row.get("t")), cell(area)]
        for key in ("private_bytes", "unity_reserved", "mono_heap"):
            value = row.get(key)
            if not measured(value) or value < (1 << 20):
                cells.extend(["—", "—"])
                continue
            current = int(value) >> 20
            previous = last.get((area, key))
            cells.extend([str(current), f"{current - previous:+d}" if previous is not None else "—"])
            last[area, key] = current
        if any(value != "—" for value in cells[2::2]):
            rows.append("| " + " | ".join(cells) + " |")
    if not rows:
        return []
    return ["### 重访区域的内存变化（MiB）", "", "各项分别与本会话同一区域上一次有效读数比较。缺失读数或首次对照显示「—」。", "",
            "| 秒 | 区域 | 进程私有 | 变化 | Unity 保留 | 变化 | Mono 堆 | 变化 |",
            "|---:|---|---:|---:|---:|---:|---:|---:|", *rows, ""]


def mod_tables(records):
    startup, runtime = {}, {}
    for row in records:
        name = row.get("id")
        if not isinstance(name, str) or not name.strip():
            continue
        # Independent cumulative snapshots can be interleaved for the same mod.
        if measured(row.get("load_ms")):
            startup[name] = row["load_ms"]
        if (type(row.get("calls")) is int and 0 < row["calls"] < 2**63
                and measured(row.get("total_ms")) and measured(row.get("max_ms")) and row["max_ms"] <= row["total_ms"]):
            runtime[name] = row
    out = []
    if runtime:
        out.extend(["### Mod 运行回调耗时（mod_time）", "",
                    "每个 Mod 取最后一次有效累计值。仅统计 UMM 的 Update、LateUpdate 和 FixedUpdate 回调。", "",
                    "| Mod | 次数 | 合计 ms | 单次均值 ms | 单次最大 ms |", "|---|---:|---:|---:|---:|"])
        for name, row in sorted(runtime.items(), key=lambda pair: -pair[1]["total_ms"]):
            out.append(f"| {cell(name)} | {row['calls']} | {fmt_ms(row['total_ms'])} | "
                       f"{row['total_ms'] / row['calls']:.3f} | {fmt_ms(row['max_ms'])} |")
        out.append("")
    if startup:
        out.extend(["### Mod 启动耗时（mod_time）", "", "| Mod | 加载 ms |", "|---|---:|"])
        for name, elapsed in sorted(startup.items(), key=lambda pair: -pair[1]):
            out.append(f"| {cell(name)} | {fmt_ms(elapsed)} |")
        out.append("")
    return out


def active_mods(row):
    if row.get("complete") is not True:
        return None
    groups = []
    for key in ("umm", "owlcat"):
        raw = row.get(key)
        if not isinstance(raw, str):
            return None
        mods = tuple(item.strip() for item in raw.split(";")) if raw else ()
        if any("@" not in item or not all(item.rsplit("@", 1)) for item in mods):
            return None
        groups.append(mods)
    return groups


def summarize(path: Path, records, bad_lines) -> list[str]:
    out = []
    sessions = [r for r in records if r.get("k") == "session"]
    if len(sessions) > 1:
        out.append(f"## {path.name} 包含 {len(sessions)} 个会话，以下分开统计")
        if bad_lines:
            out.append(f"- 另有 {bad_lines} 行无法解析。")
        starts = [i for i, r in enumerate(records) if r.get("k") == "session"]
        if starts[0]:
            out.extend(summarize(Path("会话前的记录"), records[:starts[0]], 0))
        for i, (start, end) in enumerate(zip(starts, starts[1:] + [len(records)]), 1):
            out.extend(summarize(Path(f"会话 {i}"), records[start:end], 0))
        return out
    copies = [r for r in records if r.get("k") == "copy"]
    timings = [r for r in records if r.get("k") == "timing"]
    loadings = [r for r in records if r.get("k") == "loading"]
    memories = [r for r in records if r.get("k") == "memory"]
    probes = [r for r in records if r.get("k") == "probes"]
    frames = [r for r in records if r.get("k") == "frames"]
    probe_bakes = [r for r in records if r.get("k") == "probe_bake"]
    stalls = stall_table(r for r in records if r.get("k") == "stall")
    mods_report = mod_tables(r for r in records if r.get("k") == "mod_time")

    out.append(f"## {path.name}")
    out.append("")
    if not sessions:
        out.append("- 没有 `session` 记录：日志可能被截断，或仍是旧版 Mod 写的。")
    for session in sessions[:1]:
        if session.get("lightweight") is True:
            out.append("- 轻量诊断已开启，未采集逐方法、法术书和反射探针计时。")
        if "mod_timings" in session:
            out.append(f"- 开始诊断时 Mod 耗时统计{'已开启' if session['mod_timings'] else '已关闭'}。")
        if type(session.get("main_thread")) is bool:
            out.append(f"- 主线程诊断{'已开启' if session['main_thread'] else '已关闭'}。")
        out.append(f"- 版本：PerformanceImprove {session.get('version')}；游戏 {session.get('game_version')}；Unity {session.get('unity_version')}")
        out.append(f"- 系统：{session.get('os')}；CPU {session.get('cpu_count')} 核；内存 {session.get('system_memory_mb')} MB")
        out.append(f"- Assembly-CSharp SHA256：`{session.get('assembly_sha256')}`")
        out.append(f"- 采样间隔：{session.get('sample_seconds')} s；跳过已学法术：{session.get('skip_known_readd')}")
        if "gc_incremental" in session:
            out.append(
                f"- 增量 GC：{session.get('gc_incremental')}（切片 {slice_ms(session.get('gc_slice_ns'))} ms）；"
                f"boot.config：`{session.get('boot_config_state')}`；"
                f"异常退出计数：{session.get('gc_guard_streak')}"
            )
        mods = [m.strip() for m in str(session.get("mods") or "").split(";") if m.strip()]
        enabled = [m for m in mods if not m.endswith("(off)")]
        out.append(f"- 已装 Mod：{len(enabled)} 启用 / {len(mods)} 个（启用：{'; '.join(enabled[:10])}）")
    for row in (r for r in records if r.get("k") == "mod_set"):
        active = active_mods(row)
        if active is None:
            out.append("- 实际模组清单不完整，无法确认对照环境。")
        else:
            umm, owlcat = active
            out.append(f"- UMM 实际激活 {len(umm)} 个，Owlcat 已应用 {len(owlcat)} 个。"
                       + (f" 原生模组包括 {cell('、'.join(owlcat))}。" if owlcat else ""))
    for probe in probes[:1]:
        missing = str(probe.get("missing") or "").strip()
        out.append(f"- 探针：缺失 {probe.get('count')} 项" + (f"（{missing[:300]}）" if missing else "（全部挂载成功）"))
    if bad_lines:
        out.append(f"- 警告：{bad_lines} 行无法解析（写入中断或文件被截断）")
    out.append("")

    out.extend(runtime_tables(records))
    if frames:
        out.append("### 帧时间与卡顿（frames）")
        out.append("")
        usable = [r for r in frames if valid_frame(r)]
        if len(usable) < len(frames):
            out.extend([f"- 已跳过 {len(frames) - len(usable)} 个帧数、时长或统计值无效的窗口。", ""])
        if usable:
            out.extend(frame_table(usable))

    out.extend(stalls)
    out.extend(mods_report)

    if probe_bakes:
        out.append("### 反射探针烘焙（probe_bake）")
        out.append("")
        out.append("| 秒 | 场景 | 区域 | 实时探针 | 分辨率 | TimeSlicing | VSync | 帧数 | 总耗时 ms | 均帧 ms | 最慢帧 ms |")
        out.append("|---:|---|---|---:|---|---|---:|---:|---:|---:|---:|")
        for pb in probe_bakes:
            out.append(
                f"| {pb.get('t')} | `{pb.get('scene')}` | {pb.get('area')} | "
                f"{pb.get('realtime_probes')}/{pb.get('total_probes')} | `{pb.get('resolutions')}` | "
                f"{pb.get('time_slicing')} | {pb.get('vsync')} | {pb.get('frames')} | "
                f"{fmt_ms(float(pb.get('ms') or 0))} | {fmt_ms(float(pb.get('avg_frame_ms') or 0))} | "
                f"{fmt_ms(float(pb.get('max_frame_ms') or 0))} |"
            )
        out.append("")

    if copies:
        ms = [float(c.get("ms") or 0) for c in copies]
        add_known = sum(int(c.get("add_known") or 0) for c in copies)
        duplicates = sum(int(c.get("add_known_duplicate") or 0) for c in copies)
        skipped = sum(int(c.get("add_known_skipped") or 0) for c in copies)
        add_known_ms = sum(float(c.get("add_known_ms") or 0) for c in copies)
        learn_ms = sum(float(c.get("learn_ms") or 0) for c in copies)
        saving = sum(float(c.get("add_known_ms") or 0) * float(c.get("redundant_share") or 0) for c in copies)
        share = (duplicates / add_known * 100) if add_known else 0.0
        out.append("### 预览复制（开卡/升级）")
        out.append("")
        out.append(f"- 次数 {len(copies)}；合计 {fmt_ms(sum(ms))} ms；均值 {fmt_ms(statistics.fmean(ms))} ms；"
                   f"中位 {fmt_ms(statistics.median(ms))} ms；P95 {fmt_ms(percentile(ms, 0.95))} ms；最大 {fmt_ms(max(ms))} ms")
        out.append(f"- AddKnown 调用 {add_known} 次，其中已学过又被再加 {duplicates} 次"
                   f"（{share:.1f}%）；本次实验已跳过 {skipped} 次")
        out.append(f"- AddKnown 累计 {fmt_ms(add_known_ms)} ms；AddBaseLevel 段累计 {fmt_ms(learn_ms)} ms")
        if not skipped:
            out.append(f"- 重复添加涉及约 {fmt_ms(saving)} ms（按每次复制的重复比例估算，不代表实测收益）")
        areas = defaultdict(int)
        for copy in copies:
            areas[str(copy.get("area"))] += 1
        if areas:
            out.append("- 区域分布：" + "，".join(f"{k}={v}" for k, v in sorted(areas.items(), key=lambda kv: -kv[1])))
        errors = [c for c in copies if c.get("error")]
        out.append(f"- 复制中异常：{len(errors)}")
        out.append("")
        worst = sorted(copies, key=lambda c: -float(c.get("ms") or 0))[:5]
        out.append("最慢 5 次：")
        out.append("")
        out.append("| 秒 | ms | 法术书 | 已学法术 | AddKnown | 重复 | 跳过 | AddKnown ms | 区域 |")
        out.append("|---:|---:|---:|---:|---:|---:|---:|---:|---|")
        for copy in worst:
            out.append(f"| {copy.get('t')} | {fmt_ms(float(copy.get('ms') or 0))} | {copy.get('spellbooks')} | {copy.get('known_spells')} | "
                       f"{copy.get('add_known')} | {copy.get('add_known_duplicate')} | {copy.get('add_known_skipped')} | "
                       f"{fmt_ms(float(copy.get('add_known_ms') or 0))} | {copy.get('area')} |")
        out.append("")

    if loadings:
        stages = defaultdict(lambda: {"calls": 0, "total": 0.0, "max": 0.0})
        for row in loadings:
            key = str(row.get("stage"))
            stages[key]["calls"] += 1
            stages[key]["total"] += float(row.get("ms") or 0)
            stages[key]["max"] = max(stages[key]["max"], float(row.get("ms") or 0))
        out.append("### 加载阶段")
        out.append("")
        out.append("| 阶段 | 次数 | 合计 ms | 最大 ms |")
        out.append("|---|---:|---:|---:|")
        for name, entry in sorted(stages.items(), key=lambda kv: -kv[1]["total"])[:15]:
            out.append(f"| `{name}` | {entry['calls']} | {fmt_ms(entry['total'])} | {fmt_ms(entry['max'])}")
        out.append("")

    if memories:
        out.append("### 内存")
        out.append("")
        for key, label in (("private_bytes", "进程私有内存"), ("working_set_bytes", "工作集"),
                           ("unity_reserved", "Unity 已保留"), ("unity_allocated", "Unity 已分配"),
                           ("mono_heap", "Mono 堆"), ("mono_used", "Mono 已用")):
            values = [m[key] / (1024 ** 3) for m in memories if measured(m.get(key)) and m[key] > 0]
            if not values:
                out.append(f"- {label}无有效读数")
                continue
            final = memories[-1].get(key)
            missing = "，末次缺失" if not measured(final) or final == 0 else ""
            out.append(f"- {label}有效样本 {len(values)}/{len(memories)}，首次 {values[0]:.2f} GiB，"
                       f"最近有效 {values[-1]:.2f} GiB，峰值 {max(values):.2f} GiB{missing}")
        gc_first, gc_last = memories[0], memories[-1]
        out.append(f"- GC 计数：gen0 {gc_first.get('gc0')}→{gc_last.get('gc0')}；gen1 {gc_first.get('gc1')}→{gc_last.get('gc1')}；gen2 {gc_first.get('gc2')}→{gc_last.get('gc2')}")
        out.append("")

        out.extend(visit_table(memories))

    if not any((copies, timings, loadings, frames, probe_bakes, stalls, mods_report, memories)) and not any(
            r["k"] in ("controller", "main_thread") for r in records):
        out.append("- 没有计时记录：确认诊断开关是打开的，并且这次会话确实做过升级/开卡/进城/跑图操作。")
    return out


def build_ab_comparison(parsed_logs, incomplete=False) -> list[str]:
    runs = []
    issues = []
    if incomplete:
        issues.append("存在缺失文件或无法解析的记录")
    profile = {}
    slices = {}
    for path, records in parsed_logs:
        sessions = [r for r in records if r.get("k") == "session"]
        if len(sessions) != 1 or records[0] is not sessions[0]:
            issues.append(f"{path.name} 需要以唯一的 session 记录开头，实际有 {len(sessions)} 条")
            continue
        session = sessions[0]
        inventories = [active_mods(r) for r in records if r.get("k") == "mod_set"]
        active = inventories[0] if inventories else None
        if inventories and (len(inventories) != 1 or active is None):
            issues.append(f"{path.name} 的实际模组清单不完整或重复")
        if profile.setdefault("mod_set", active) != active:
            issues.append(f"{path.name} 的实际模组、版本或加载顺序与其他会话不同")
        for key in ("version", "game_version", "unity_version", "assembly_sha256", "mods",
                    "lightweight", "sample_seconds", "skip_known_readd"):
            value = session.get(key)
            if key in ("lightweight", "skip_known_readd"):
                valid = type(value) is bool
            elif key == "sample_seconds":
                valid = type(value) in (int, float) and 0 < value < math.inf
            else:
                valid = isinstance(value, str) and value.strip().lower() not in ("", "unknown", "unavailable")
            if not valid:
                issues.append(f"{path.name} 未提供有效的 `{key}`")
                continue
            if key == "mods":
                value = sorted(m for m in map(str.strip, value.split(";")) if m and not m.endswith("(off)"))
            elif key == "assembly_sha256":
                value = value.lower()
            if profile.setdefault(key, value) != value:
                issues.append(f"{path.name} 的 `{key}` 与其他会话不一致")

        # Compare legacy sessions with each other, never treat a missing setting as a known off switch.
        for key in ("mod_timings", "runtime_optimizations", "shared_budget", "skeleton_requested", "main_thread"):
            value = session.get(key)
            if (key in session and type(value) is not bool) or profile.setdefault(key, value) is not value:
                issues.append(f"{path.name} 的 `{key}` 无效或与其他会话不同")
            if any(r["k"] == "segment" and (key != "main_thread" or key in r)
                   and r.get(key) is not value for r in records):
                issues.append(f"{path.name} 的分段与会话 `{key}` 设置不一致")
        dispatch = [r.get("available") for r in records if r["k"] == "dispatch"]
        dispatch.extend(r.get("dispatcher") for r in records if r["k"] == "main_thread")
        available = dispatch[0] if dispatch else None
        if (any(type(v) is not bool or v is not available for v in dispatch)
                or profile.setdefault("dispatch", available) is not available):
            issues.append(f"{path.name} 的控制器计时状态无效或与其他会话不同")
        if any(r.get("skeleton_reuse") is not session.get("skeleton_requested")
               for r in records if r["k"] == "memory" and "skeleton_reuse" in r):
            issues.append(f"{path.name} 的骨骼复用实际状态与会话开关不同")
        inc, ns = session.get("gc_incremental"), session.get("gc_slice_ns")
        if type(inc) is not bool or type(ns) is not int or ns < 0 or (inc and ns == 0):
            issues.append(f"{path.name} 的 GC 状态或切片无效")
            continue
        if slices.setdefault(inc, ns) != ns:
            issues.append(f"{path.name} 与同组日志的 GC 切片不同")
        if any(r.get("k") == "segment" and r.get("skip_known_readd") != session.get("skip_known_readd") for r in records):
            issues.append(f"{path.name} 的分段与会话跳过已学法术设置不一致")

        frames = [r for r in records if r.get("k") == "frames" and r.get("bucket") == "ingame"]
        if not frames or not all(comparable_frame(r) for r in frames):
            issues.append(f"{path.name} 缺少有效 ingame 帧样本或长帧统计")
            continue
        if any(r.get("gc_incremental") is not inc or r.get("gc_slice_ns") != ns for r in frames):
            issues.append(f"{path.name} 的 ingame 窗口与会话 GC 状态或切片不一致")
            continue
        ingame = aggregate_frames_by_bucket(frames)["ingame"]
        runs.append({"name": path.name, "incremental": inc, "slice_ms": slice_ms(ns), **ingame})

    off_runs = [r for r in runs if not r["incremental"]]
    on_runs = [r for r in runs if r["incremental"]]
    if not off_runs or not on_runs:
        issues.append("需要至少一轮开启和一轮关闭增量 GC 的有效样本")

    out = ["## 增量 GC A/B 对照", "", "每个日志为一轮，合并该轮所有 ingame 分段，排除加载和菜单。", ""]
    if runs:
        out.append("| 日志 | 增量 GC | 切片 ms | 秒 | 帧数 | 均帧 ms | ≥250ms/min | ≥100ms/min | ≥50ms耗时 ms/min | 最慢 ms | 长帧与GC重合 | GC0/min |")
        out.append("|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|")
    for r in runs:
        out.append(
            f"| {r['name']} | {'ON' if r['incremental'] else 'OFF'} | {r['slice_ms']} | "
            f"{r['seconds']:.1f} | {r['frames']} | {r['avg_ms']:.2f} | {r['over250_per_min']:.2f} | "
            f"{r['over100_per_min']:.2f} | {r['ms_in_over50_per_min']:.1f} | {r['worst_ms']:.1f} | "
            f"{r['long_with_gc']} | {r['gc0_per_min']:.2f} |"
        )
    out.append("")
    if issues:
        return out + ["**不作判定。** 请核对以下条件。", ""] + [f"- {issue}" for issue in issues] + [""]

    off_o250 = statistics.fmean(r["over250_per_min"] for r in off_runs)
    off_ms50 = statistics.fmean(r["ms_in_over50_per_min"] for r in off_runs)
    off_avg = statistics.fmean(r["avg_ms"] for r in off_runs)

    on_o250_ok = all(r["over250_per_min"] <= off_o250 for r in on_runs)
    on_ms50_ok = all(r["ms_in_over50_per_min"] <= off_ms50 for r in on_runs)
    avg_limit = off_avg * 1.03
    on_avg_ok = all(r["avg_ms"] <= avg_limit for r in on_runs)

    on_o250 = statistics.fmean(r["over250_per_min"] for r in on_runs)
    on_ms50 = statistics.fmean(r["ms_in_over50_per_min"] for r in on_runs)
    on_avg = statistics.fmean(r["avg_ms"] for r in on_runs)
    avg_pct = ((on_avg - off_avg) / off_avg * 100.0) if off_avg > 0 else 0.0

    out.append(f"- 关（{len(off_runs)} 轮均值） `≥250ms/min` = {off_o250:.2f}，`≥50ms耗时/min` = {off_ms50:.1f} ms，`avg_ms` = {off_avg:.2f} ms")
    out.append(f"- 开（{len(on_runs)} 轮均值） `≥250ms/min` = {on_o250:.2f}，`≥50ms耗时/min` = {on_ms50:.1f} ms，`avg_ms` = {on_avg:.2f} ms（{avg_pct:+.2f}%）")
    out.append(f"- 每轮开启时 ≥250ms 帧数/min ≤ 关闭组均值 {'PASS' if on_o250_ok else 'FAIL'}")
    out.append(f"- 每轮开启时 ≥50ms 帧耗时/min ≤ 关闭组均值 {'PASS' if on_ms50_ok else 'FAIL'}")
    out.append(f"- 每轮开启时均帧耗时较关闭组均值增幅 ≤ 3% {'PASS' if on_avg_ok else 'FAIL'}")
    out.append("- 请另行核对外部 `sample_runtime_process.py` 采样的 private bytes 峰值增幅 ≤ 10%，且无闪退。")
    out.append("")
    return out


def run_selftest() -> int:
    off_recs = [
        {"t": 0, "k": "session", "version": "0.6.0", "game_version": "2.7.0x", "unity_version": "2020.3.48f1",
         "os": "Windows 11", "cpu_count": 16, "system_memory_mb": 32422, "assembly_sha256": "abc",
         "sample_seconds": 15, "skip_known_readd": False, "gc_incremental": False, "gc_slice_ns": 0,
         "boot_config_state": "none", "gc_guard_streak": 0, "mods": "PerformanceImprove@0.6.0"},
        {"t": 60, "k": "frames", "bucket": "ingame", "frames": 3600, "seconds": 60.0, "avg_ms": 16.67,
         "p99_ms": 40.5, "worst_ms": 320.0, "over50": 6, "over100": 4, "over250": 2, "ms_in_over50": 900.0,
         "long_with_gc": 2, "gc0_delta": 5, "mono_heap_mb": 1400.0, "gc_incremental": False, "gc_slice_ns": 0},
        {"t": 20, "k": "probe_bake", "scene": "DrezenCapital_Outdoor_Light", "area": "DrezenCapital",
         "total_probes": 28, "realtime_probes": 28, "resolutions": "128x28", "time_slicing": "IndividualFaces",
         "realtime_enabled": True, "vsync": 1, "target_fps": 120, "frames": 252, "ms": 9100.0,
         "avg_frame_ms": 36.1, "max_frame_ms": 80.0},
    ]
    on_recs = [
        {"t": 0, "k": "session", "version": "0.6.0", "game_version": "2.7.0x", "unity_version": "2020.3.48f1",
         "os": "Windows 11", "cpu_count": 16, "system_memory_mb": 32422, "assembly_sha256": "abc",
         "sample_seconds": 15, "skip_known_readd": False, "gc_incremental": True, "gc_slice_ns": 3000000,
         "boot_config_state": "ours:3", "gc_guard_streak": 0, "mods": "PerformanceImprove@0.6.0"},
        {"t": 60, "k": "frames", "bucket": "ingame", "frames": 3550, "seconds": 60.0, "avg_ms": 16.90,
         "p99_ms": 22.5, "worst_ms": 48.0, "over50": 0, "over100": 0, "over250": 0, "ms_in_over50": 0.0,
         "long_with_gc": 0, "gc0_delta": 6, "mono_heap_mb": 1450.0, "gc_incremental": True, "gc_slice_ns": 3000000},
    ]

    bucket = aggregate_frames_by_bucket([off_recs[1]])["ingame"]
    assert bucket["over250_per_min"] == 2.0
    assert bucket["ms_in_over50_per_min"] == 900.0
    assert abs(bucket["avg_ms"] - (60000.0 / 3600.0)) < 1e-6
    slow = {"bucket": "ingame", "frames": 10, "p99_ms": 200.5, "worst_ms": 201, "bins_ms": "200:10"}
    fast = {"bucket": "ingame", "frames": 990, "p99_ms": 10.5, "worst_ms": 11, "bins_ms": "10:990"}
    merged = aggregate_frames_by_bucket([fast, slow])["ingame"]
    assert merged["p99_ms"] == 10.5, "a weighted mean of window P99 values is not a session percentile"
    assert merged["p50_ms"] == merged["p95_ms"] == 10.5
    table = "\n".join(frame_table([dict(fast, segment=1), dict(slow, segment=2)]))
    assert "全程 ingame" in table and "第 2 段 ingame" in table and "200.5 / 200.5 / 200.5" in table
    for invalid in ("", "10:11", "10:-1", "abc", "1001:10", "10:0,0:10", None):
        mixed = aggregate_frames_by_bucket([fast, dict(slow, bins_ms=invalid)])["ingame"]
        assert mixed["p99_ms"] is None, "missing or malformed histograms cannot yield a merged percentile"

    off_report = "\n".join(summarize(Path("off.jsonl"), off_recs, 0))
    assert "帧时间与卡顿（frames）" in off_report
    assert "窗 P99 最大 40.5" in off_report
    assert "反射探针烘焙（probe_bake）" in off_report
    assert "DrezenCapital_Outdoor_Light" in off_report

    mb = 1 << 20
    visit = {"k": "memory", "t": 5, "reason": "visit", "area": "城门", "private_bytes": 30 * mb,
             "unity_reserved": 18 * mb, "mono_heap": 12 * mb}
    runtime = {"k": "mod_time", "t": 10, "id": "Sample", "calls": 3, "total_ms": 12, "max_ms": 6}
    events = [
        {"k": "stall", "t": 4, "segment": 2, "bucket": "Loading", "ms": 250, "gc0_delta": 1,
         "stage": "Scene", "area": "场景|甲", "views": 2, "levels": 3, "ui_updates": 5, "peak": "VM.Refresh", "peak_ms": 42},
        {"k": "stall", "t": 7, "bucket": "Ingame", "ms": 102, "peak": None, "peak_ms": 0},
        {"k": "stall", "ms": float("nan")}, {"k": "stall", "ms": "bad"},
        visit, dict(visit, t=10, reason="periodic", private_bytes=100 * mb),
        dict(visit, t=15, area="别处", unity_reserved=9 * mb),
        dict(visit, t=20, private_bytes=0), dict(visit, t=21, private_bytes="bad"),
        dict(visit, t=25, private_bytes=32 * mb, unity_reserved=15 * mb),
        runtime, {"k": "mod_time", "id": "Sample", "load_ms": 123},
        dict(runtime, t=20, calls=7, total_ms=21), {"k": "mod_time", "id": "Sample", "load_ms": 105},
        dict(runtime, id="Other", calls=1, total_ms=80, max_ms=80), dict(runtime, total_ms=float("inf")),
        dict(runtime, id=[], total_ms=-1),
    ]
    report = "\n".join(summarize(Path("events.jsonl"), events, 0))
    assert "卡顿明细（stall）" in report and "VM.Refresh" in report and r"场景\|甲" in report
    assert "城门 | 32 | +2 | 15 | -3 | 12 | +0 |" in report
    no_process = dict(visit, private_bytes=0, working_set_bytes=0)
    partial = [no_process, dict(no_process, t=15, unity_reserved=16 * mb, mono_heap=13 * mb)]
    report_missing = "\n".join(summarize(Path("mono.jsonl"), partial, 0))
    assert "进程私有内存无有效读数" in report_missing and "工作集无有效读数" in report_missing
    assert "城门 | — | — | 18 | — | 12 | — |" in report_missing
    assert "城门 | — | — | 16 | -2 | 13 | +1 |" in report_missing
    assert "Unity 已保留" in report_missing and "Mono 堆" in report_missing
    partial.extend([dict(visit, t=25, working_set_bytes=56 * mb, unity_reserved=0),
                    dict(no_process, t=35, working_set_bytes=58 * mb, mono_heap=0)])
    mixed_memory = "\n".join(summarize(Path("partial.jsonl"), partial, 0))
    assert "城门 | 30 | — | — | — | 12 | -1 |" in mixed_memory
    assert "城门 | — | — | 18 | +2 | — | — |" in mixed_memory
    assert "进程私有内存有效样本 1/4" in mixed_memory and "工作集有效样本 2/4" in mixed_memory
    assert "末次缺失" in mixed_memory and "Unity 已保留有效样本 3/4" in mixed_memory
    assert report.count("| Sample |") == 2 and "| Sample | 7 | 21.0 | 3.000 | 6.0 |" in report
    assert "| Sample | 105.0 |" in report and report.index("| Other |") < report.index("| Sample | 7 |")
    assert "没有计时记录" not in report and "卡顿明细" not in off_report

    flags = dict(main_thread=True, runtime_optimizations=True, shared_budget=False, skeleton_requested=False)
    segment = dict(k="segment", segment=2, runtime_optimizations=False, shared_budget=True, skip_known_readd=False)
    window = dict(fast, k="frames", segment=1, seconds=10, alloc_samples=3, alloc_bytes=300, alloc_peak_bytes=200)
    missing = dict(window, segment=2, alloc_samples=0, alloc_bytes=None, alloc_peak_bytes=None)
    dispatch = dict(k="dispatch", available=True, missing="")
    cpu = dict(k="main_thread", segment=2, seconds=1.5, cpu_ms=600, dispatcher=True)
    tick = dict(k="controller", segment=1, type="Tracker|A", calls=2, total_ms=12, max_ms=9, exceptions=0)
    rows = [dict(off_recs[0], **flags), dispatch, window, dict(window, alloc_samples=1, alloc_bytes=0, alloc_peak_bytes=0),
            segment, missing, dict(missing, alloc_samples="bad"), dict(missing, alloc_samples=1, alloc_bytes=1, alloc_peak_bytes=5),
            dict(events[0], alloc_bytes=4200, controller="Slow|UI", controller_ms=51, controllers_ms=80),
            dict(cpu, cpu_cycles=42001345), dict(cpu, cpu_ms=None), dict(cpu, seconds="bad"), dict(cpu, segment=[]),
            tick, dict(tick, calls=3, exceptions=1), dict(tick, segment=2), dict(tick, calls=True),
            dict(tick, total_ms=float("inf")), dict(tick, type=[]), dict(tick, segment=[])]
    rows.extend(dict(tick, type=f"row_{i}", total_ms=i, max_ms=i) for i in range(12))
    details = "\n".join(summarize(Path("runtime.jsonl"), rows, 0))
    assert "主线程诊断已开启" in details and "控制器计时可用" in details
    assert "| 1 | 开 | 关 |" in details and "| 2 | 关 | 开 |" in details
    counters = dict(k="memory", class_queries=770, buff_queries=4, offensive_queries=1, surprise_queries=0, frustum_hits=214, fact_queries=9651,
                    system_low=True, skeleton_reuse=False, skeleton_hits=2, budget_batches=3, budget_skips=8, budget_ms=1.7)
    summary = "\n".join(runtime_tables([dict(off_recs[0], **flags), dict(counters, class_queries=2, system_low=False), counters]))
    assert "| 1 | 开 | 关 | 关 |" in summary and "| 770 | 4 | 1 | 0 | 关 | 2 | 3 | 8 | 1.700 |" in summary
    assert "1/2" in summary and "视锥" in summary and "| 214 | 9651 |" in summary
    minima = "\n".join(runtime_tables([dict(counters, free_physical_mb=1400, free_commit_mb=2048),
                                      dict(counters, free_physical_mb=1999, free_commit_mb=0),
                                      dict(counters, system_low=None, free_physical_mb=-5, free_commit_mb=None)]))
    assert "最低可用物理内存 1400 MiB" in minima and "最低可用提交余量 0 MiB" in minima and "2/2" in minima
    broken = "\n".join(runtime_tables([dict(counters, class_queries=True, buff_queries=-1, budget_ms=math.nan)]))
    assert "| — | — | 1 | 0 | 关 | 2 | 3 | 8 | — |" in broken
    assert "GC Allocated In Frame" in details and "| 第 1 段 ingame | 4/1980 | 300 | 75.0 | 200 |" in details
    assert "| 第 2 段 ingame | 0/2970 | — | — | — |" in details
    assert r"| 4200 | Slow\|UI | 51.000 | 80.000 |" in details
    assert r"| 1 | Tracker\|A | 5 | 24.000 | 9.000 | 1 |" in details
    assert r"| 2 | Tracker\|A | 2 | 12.000 | 9.000 | 0 |" in details
    timing = dict(k="timing", method="Game.Tick/0", calls=2, total_ms=12, max_ms=9, exceptions=0)
    times = "\n".join(runtime_tables([timing, dict(timing, segment=2), dict(timing, segment=2, total_ms=18),
                                      dict(timing, segment=3, total_ms=10), dict(timing, segment=3, total_ms="invalid")]))
    assert "| 未分段 | Game.Tick/0 | 2 | 12.000 | 9.000 | 0 | 6.000 |" in times
    assert "| 2 | Game.Tick/0 | 4 | 30.000 | 9.000 | 0 | 7.500 |" in times
    assert "| 3 | Game.Tick/0 | 2 | 10.000 | 9.000 | 0 | 5.000 |" in times
    assert details.count("| row_") == 9 and details.index("| row_11 |") < details.index("| row_3 |")
    assert "| 2 | 1.500 | 600.000 | 42001345 | 开 |" in details and "| 2 | 1.500 | — | — | 开 |" in details
    assert "\n".join(runtime_tables([dict(cpu, cpu_cycles=x) for x in (-1, True, 2**65, "42", 1.25)])).count("600.000 | — | 开 |") == 5
    disabled = "\n".join(summarize(Path("missing.jsonl"), [dict(dispatch, available=False, missing="unsupported")], 0))
    assert "控制器计时不可用" in disabled and "unsupported" in disabled
    assert "GC Allocated In Frame" not in off_report and "控制器计时" not in off_report

    def compare(*logs):
        return "\n".join(build_ab_comparison([(Path(f"{i}.jsonl"), rows) for i, rows in enumerate(logs)]))

    def rejected(*logs):
        report = compare(*logs)
        assert "不作判定" in report and "PASS" not in report and "FAIL" not in report, report

    # Older sessions have no diagnostic mode marker. Keep measurements visible.
    rejected(off_recs, on_recs)
    assert "3550" in compare(off_recs, on_recs)
    off_recs[0].update(lightweight=False, mods="PerformanceImprove@0.6.0; FontMod@1; Other@1(off)")
    on_recs[0].update(lightweight=False, mods="FontMod@1; PerformanceImprove@0.6.0")
    ab = compare(off_recs, on_recs)
    assert ab.count("PASS") == 3 and "≥250ms/min" in ab and "≥50ms耗时" in ab and "两轮" not in ab
    assert compare(off_recs + events, on_recs) == ab
    ranked_off = [dict(off_recs[0], mod_timings=True), off_recs[1]]
    ranked_on = [dict(on_recs[0], mod_timings=True), on_recs[1]]
    assert compare(ranked_off, ranked_on).count("PASS") == 3
    rejected(ranked_off, [dict(on_recs[0], mod_timings=False), on_recs[1]])
    rejected(ranked_off, ranked_on + [{"k": "segment", "skip_known_readd": False, "mod_timings": False}])
    runtime_off = [dict(off_recs[0], **flags), dispatch, off_recs[1]]
    runtime_on = [dict(on_recs[0], **flags), dispatch, on_recs[1]]
    matched_segment = dict(segment, runtime_optimizations=True, shared_budget=False, skeleton_requested=False)
    assert compare(runtime_off, runtime_on + [matched_segment]).count("PASS") == 3
    rejected(runtime_off, on_recs)
    rejected(runtime_off, [runtime_on[0], dict(dispatch, available=False), runtime_on[2]])
    rejected(runtime_off, runtime_on + [dict(cpu, dispatcher=False)])
    rejected(runtime_off, runtime_on + [dict(counters, skeleton_reuse=True)])
    mods = dict(k="mod_set", complete=True, umm="Alpha@1; Beta@2", owlcat="Sample|Data@3")
    assert compare(runtime_off + [mods], runtime_on + [mods]).count("PASS") == 3
    applied = "\n".join(summarize(Path("mods.jsonl"), runtime_off + [mods], 0))
    assert "UMM 实际激活 2" in applied and r"Owlcat 已应用 1" in applied and r"Sample\|Data@3" in applied
    for variant in ([], [mods, mods], [dict(mods, umm="Beta@2; Alpha@1")], [dict(mods, owlcat="Sample|Data@4")],
                    [dict(mods, complete=False)], [dict(mods, complete=1)], [dict(mods, owlcat=None)]):
        rejected(runtime_off + [mods], runtime_on + variant)
    empty = dict(mods, owlcat="")
    assert compare(runtime_off + [empty], runtime_on + [empty]).count("PASS") == 3
    assert active_mods(dict(empty, umm="")) == [(), ()]
    assert active_mods(dict(empty, owlcat="MissingVersion@")) is None
    rejected(runtime_off + [dict(mods, complete=False)], runtime_on + [dict(mods, complete=False)])
    for key, value in flags.items():
        for bad in (not value, int(value), None):
            rejected(runtime_off, [dict(runtime_on[0], **{key: bad}), *runtime_on[1:]])
        rejected(runtime_off, runtime_on + [dict(matched_segment, **{key: not value})])
    split_events = "\n".join(summarize(Path("events.jsonl"), off_recs + events + on_recs + [runtime, visit], 0))
    assert "| Sample | 3 | 12.0 |" in split_events and split_events.count("城门 | 30 | — |") == 2
    for key, value in (("version", "0.7.0"), ("game_version", "other"), ("unity_version", "other"),
                       ("assembly_sha256", "different"), ("mods", "FontMod@2; PerformanceImprove@0.6.0"),
                       ("lightweight", True), ("skip_known_readd", True), ("sample_seconds", 60),
                       ("gc_incremental", "false"), ("gc_slice_ns", None)):
        rejected(off_recs, [dict(on_recs[0], **{key: value}), on_recs[1]])
    for row in (dict(on_recs[1], frames=0), dict(on_recs[1], seconds=0), dict(on_recs[1], seconds=float("nan")),
                dict(on_recs[1], gc_slice_ns=4000000), dict(on_recs[1], gc_incremental=False),
                dict(on_recs[1], over250=None), dict(on_recs[1], ms_in_over50=-1), dict(on_recs[1], over250=1)):
        rejected(off_recs, on_recs + [row])
    rejected(off_recs, on_recs, [dict(r, gc_slice_ns=4000000) for r in on_recs])
    rejected(off_recs, on_recs, [dict(r, gc_slice_ns=500000) for r in off_recs[:2]])
    rejected(off_recs, on_recs, off_recs + on_recs)
    split = "\n".join(summarize(Path("combined.jsonl"), off_recs + on_recs, 0))
    assert split.count("全程 ingame") == 2 and "7150" not in split
    rejected(off_recs, on_recs, [on_recs[0]])
    rejected(off_recs, on_recs, [on_recs[1]])
    rejected(off_recs, [on_recs[1], on_recs[0]])
    rejected(off_recs, on_recs + [{"k": "segment", "segment": 2, "skip_known_readd": True}])
    rejected(off_recs, off_recs)
    slower = [on_recs[0], dict(on_recs[1], frames=3100)]
    assert compare(off_recs, on_recs, slower).count("FAIL") == 1
    segmented = on_recs + [dict(on_recs[1], segment=2), dict(on_recs[1], bucket="loading")]
    ab = compare(off_recs, segmented)
    assert ab.count("PASS") == 3 and "120.0 | 7100" in ab and "第 2 段 ingame" in "\n".join(frame_table(segmented[1:]))
    assert "PASS" not in "\n".join(build_ab_comparison([(Path("a"), off_recs), (Path("b"), on_recs)], incomplete=True))
    print("analyze_performance_log.py selftest PASSED")
    return 0


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("logs", nargs="*")
    parser.add_argument("--out", default="")
    parser.add_argument("--selftest", action="store_true")
    args = parser.parse_args()

    if args.selftest:
        return run_selftest()
    if not args.logs:
        parser.error("provide at least one LOG.jsonl path or --selftest")

    report = ["# PerformanceImprove 诊断报告", "", f"生成时间：{datetime.now().isoformat(timespec='seconds')}", ""]
    parsed_logs = []
    incomplete = False
    for name in args.logs:
        path = Path(name)
        if not path.is_file():
            incomplete = True
            report.append(f"## {path.name}\n\n- 文件不存在\n")
            continue
        records, bad = read_records(path)
        incomplete |= bad > 0
        parsed_logs.append((path, records))
        report.extend(summarize(path, records, bad))
    if len(args.logs) >= 2:
        report.extend(build_ab_comparison(parsed_logs, incomplete))
    text = "\n".join(report)
    if args.out:
        Path(args.out).write_text(text, encoding="utf-8")
        print(f"wrote {args.out}")
    else:
        print(text)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
