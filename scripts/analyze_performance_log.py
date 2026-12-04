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
import statistics
from collections import defaultdict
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
                records.append(json.loads(line))
            except json.JSONDecodeError:
                bad += 1
    return records, bad


def fmt_ms(value):
    return f"{value:,.1f}"


def percentile(values, fraction):
    if not values:
        return 0.0
    ordered = sorted(values)
    index = min(len(ordered) - 1, max(0, int(round(fraction * (len(ordered) - 1)))))
    return ordered[index]


def aggregate_frames_by_bucket(frames_records):
    buckets = {}
    for row in frames_records:
        b = str(row.get("bucket") or "unknown")
        entry = buckets.setdefault(
            b,
            {
                "frames": 0,
                "seconds": 0.0,
                "p99_weighted": 0.0,
                "worst_ms": 0.0,
                "over50": 0,
                "over100": 0,
                "over250": 0,
                "ms_in_over50": 0.0,
                "long_with_gc": 0,
                "gc0_delta": 0,
                "mono_heap_peak_mb": 0.0,
            },
        )
        fr = int(row.get("frames") or 0)
        entry["frames"] += fr
        entry["seconds"] += float(row.get("seconds") or 0.0)
        entry["p99_weighted"] += float(row.get("p99_ms") or 0.0) * fr
        entry["worst_ms"] = max(entry["worst_ms"], float(row.get("worst_ms") or 0.0))
        entry["over50"] += int(row.get("over50") or 0)
        entry["over100"] += int(row.get("over100") or 0)
        entry["over250"] += int(row.get("over250") or 0)
        entry["ms_in_over50"] += float(row.get("ms_in_over50") or 0.0)
        entry["long_with_gc"] += int(row.get("long_with_gc") or 0)
        entry["gc0_delta"] += int(row.get("gc0_delta") or 0)
        entry["mono_heap_peak_mb"] = max(entry["mono_heap_peak_mb"], float(row.get("mono_heap_mb") or 0.0))

    summary = {}
    for b, entry in buckets.items():
        secs = entry["seconds"]
        mins = secs / 60.0 if secs > 0 else 0.0
        fr = entry["frames"]
        summary[b] = {
            "frames": fr,
            "seconds": secs,
            "avg_ms": (secs * 1000.0 / fr) if fr > 0 else 0.0,
            "p99_ms": (entry["p99_weighted"] / fr) if fr > 0 else 0.0,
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
        }
    return summary


def summarize(path: Path, records, bad_lines) -> list[str]:
    out = []
    sessions = [r for r in records if r.get("k") == "session"]
    copies = [r for r in records if r.get("k") == "copy"]
    timings = [r for r in records if r.get("k") == "timing"]
    loadings = [r for r in records if r.get("k") == "loading"]
    memories = [r for r in records if r.get("k") == "memory"]
    probes = [r for r in records if r.get("k") == "probes"]
    frames = [r for r in records if r.get("k") == "frames"]
    probe_bakes = [r for r in records if r.get("k") == "probe_bake"]

    out.append(f"## {path.name}")
    out.append("")
    if not sessions:
        out.append("- 没有 `session` 记录：日志可能被截断，或仍是旧版 Mod 写的。")
    for session in sessions[:1]:
        out.append(f"- 版本：PerformanceImprove {session.get('version')}；游戏 {session.get('game_version')}；Unity {session.get('unity_version')}")
        out.append(f"- 系统：{session.get('os')}；CPU {session.get('cpu_count')} 核；内存 {session.get('system_memory_mb')} MB")
        out.append(f"- Assembly-CSharp SHA256：`{session.get('assembly_sha256')}`")
        out.append(f"- 采样间隔：{session.get('sample_seconds')} s；跳过已学法术：{session.get('skip_known_readd')}")
        if "gc_incremental" in session:
            slice_ms = (float(session.get("gc_slice_ns") or 0) / 1_000_000.0)
            out.append(
                f"- 增量 GC：{session.get('gc_incremental')}（切片 {slice_ms:.1f} ms）；"
                f"boot.config：`{session.get('boot_config_state')}`；"
                f"异常退出计数：{session.get('gc_guard_streak')}"
            )
        mods = [m.strip() for m in str(session.get("mods") or "").split(";") if m.strip()]
        enabled = [m for m in mods if not m.endswith("(off)")]
        out.append(f"- 已装 Mod：{len(enabled)} 启用 / {len(mods)} 个（启用：{'; '.join(enabled[:10])}）")
    for probe in probes[:1]:
        missing = str(probe.get("missing") or "").strip()
        out.append(f"- 探针：缺失 {probe.get('count')} 项" + (f"（{missing[:300]}）" if missing else "（全部挂载成功）"))
    if bad_lines:
        out.append(f"- 警告：{bad_lines} 行无法解析（写入中断或文件被截断）")
    out.append("")

    if frames:
        bucket_summary = aggregate_frames_by_bucket(frames)
        out.append("### 帧时间与卡顿（frames）")
        out.append("")
        out.append("| 分段 | 秒 | 帧数 | 均帧 ms | P99 ms | 最慢 ms | >50ms/min | >100ms/min | >250ms/min | >50ms耗时 ms/min | GC相关卡顿 | GC0/min | Mono堆峰值 MB |")
        out.append("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|")
        for bucket_name in sorted(bucket_summary.keys(), key=lambda k: ({"ingame": 0, "loading": 1, "menu": 2}.get(k, 9), k)):
            s = bucket_summary[bucket_name]
            out.append(
                f"| {bucket_name} | {s['seconds']:.1f} | {s['frames']} | {s['avg_ms']:.2f} | {s['p99_ms']:.1f} | {s['worst_ms']:.1f} | "
                f"{s['over50_per_min']:.2f} | {s['over100_per_min']:.2f} | {s['over250_per_min']:.2f} | "
                f"{s['ms_in_over50_per_min']:.1f} | {s['long_with_gc']} | {s['gc0_per_min']:.2f} | {s['mono_heap_peak_mb']:.1f} |"
            )
        out.append("")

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
        out.append(f"- 若跳过重复再添加，本次可省约 {fmt_ms(saving)} ms（按每次复制的重复比例估算，不是实测收益）")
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

    if timings:
        grouped = {}
        for row in timings:
            key = str(row.get("method"))
            entry = grouped.setdefault(key, {"calls": 0, "total": 0.0, "max": 0.0, "exceptions": 0})
            entry["calls"] += int(row.get("calls") or 0)
            entry["total"] += float(row.get("total_ms") or 0)
            entry["max"] = max(entry["max"], float(row.get("max_ms") or 0))
            entry["exceptions"] += int(row.get("exceptions") or 0)
        ranked = sorted(grouped.items(), key=lambda kv: -kv[1]["total"])[:30]
        out.append("### 方法耗时（前 30）")
        out.append("")
        out.append("| 方法 | 次数 | 合计 ms | 单次最大 ms | 异常 |")
        out.append("|---|---:|---:|---:|---:|")
        for name, entry in ranked:
            out.append(f"| `{name}` | {entry['calls']} | {fmt_ms(entry['total'])} | {fmt_ms(entry['max'])} | {entry['exceptions']}")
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
        private = [float(m.get("private_bytes") or 0) for m in memories if float(m.get("private_bytes") or 0) > 0]
        out.append("### 内存")
        out.append("")
        if private:
            gib = [v / (1024 ** 3) for v in private]
            out.append(f"- 进程私有内存（Mod 内采样）：{len(gib)} 个样本；首 {gib[0]:.2f} GiB；末 {gib[-1]:.2f} GiB；峰值 {max(gib):.2f} GiB")
        else:
            out.append("- 进程私有/工作集读数为 0：Mono 下 `Process` 这两个属性不可用（已知限制），下面是 Unity/Mono 口径。")
            for key, label in (("mono_used", "Mono 已用"), ("mono_heap", "Mono 堆"), ("unity_allocated", "Unity 已分配"), ("unity_reserved", "Unity 已保留")):
                values = [float(m.get(key) or 0) / (1024 ** 3) for m in memories if float(m.get(key) or 0) > 0]
                if values:
                    out.append(f"- {label}：首 {values[0]:.2f} GiB；末 {values[-1]:.2f} GiB；峰值 {max(values):.2f} GiB")
        gc_first, gc_last = memories[0], memories[-1]
        out.append(f"- GC 计数：gen0 {gc_first.get('gc0')}→{gc_last.get('gc0')}；gen1 {gc_first.get('gc1')}→{gc_last.get('gc1')}；gen2 {gc_first.get('gc2')}→{gc_last.get('gc2')}")
        out.append("")

    if not copies and not timings and not loadings and not frames and not probe_bakes:
        out.append("- 没有计时记录：确认诊断开关是打开的，并且这次会话确实做过升级/开卡/进城/跑图操作。")
    return out


def build_ab_comparison(parsed_logs) -> list[str]:
    runs = []
    for path, records in parsed_logs:
        sessions = [r for r in records if r.get("k") == "session"]
        frames = [r for r in records if r.get("k") == "frames"]
        if not sessions or not frames or "gc_incremental" not in sessions[0]:
            continue
        inc = bool(sessions[0].get("gc_incremental"))
        slice_ms = float(sessions[0].get("gc_slice_ns") or 0) / 1_000_000.0
        ingame = aggregate_frames_by_bucket(frames).get("ingame")
        if not ingame or ingame["seconds"] <= 0:
            continue
        runs.append({"name": path.name, "incremental": inc, "slice_ms": slice_ms, **ingame})

    off_runs = [r for r in runs if not r["incremental"]]
    on_runs = [r for r in runs if r["incremental"]]
    if not off_runs or not on_runs:
        return []

    out = ["## 增量 GC A/B 对照（ingame 分段）", ""]
    out.append("| 日志 | 增量 GC | 切片 ms | 秒 | 帧数 | 均帧 ms | >250ms/min | >100ms/min | >50ms耗时 ms/min | 最慢 ms | GC相关卡顿 | GC0/min |")
    out.append("|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|")
    for r in runs:
        out.append(
            f"| {r['name']} | {'ON' if r['incremental'] else 'OFF'} | {r['slice_ms']:.1f} | "
            f"{r['seconds']:.1f} | {r['frames']} | {r['avg_ms']:.2f} | {r['over250_per_min']:.2f} | "
            f"{r['over100_per_min']:.2f} | {r['ms_in_over50_per_min']:.1f} | {r['worst_ms']:.1f} | "
            f"{r['long_with_gc']} | {r['gc0_per_min']:.2f} |"
        )
    out.append("")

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

    out.append(f"- 关（{len(off_runs)} 轮均值）：`>250ms/min` = {off_o250:.2f}，`>50ms耗时/min` = {off_ms50:.1f} ms，`avg_ms` = {off_avg:.2f} ms")
    out.append(f"- 开（{len(on_runs)} 轮均值）：`>250ms/min` = {on_o250:.2f}，`>50ms耗时/min` = {on_ms50:.1f} ms，`avg_ms` = {on_avg:.2f} ms（{avg_pct:+.2f}%）")
    out.append(f"- 判定项 1（两轮开 `over250/min` <= 关均值）：{'PASS' if on_o250_ok else 'FAIL'}")
    out.append(f"- 判定项 2（两轮开 `ms_in_over50/min` <= 关均值）：{'PASS' if on_ms50_ok else 'FAIL'}")
    out.append(f"- 判定项 3（两轮开 `avg_ms` 增幅 <= +3%）：{'PASS' if on_avg_ok else 'FAIL'}")
    out.append("- 判定项 4：请另行核对外部 `sample_runtime_process.py` 采样的 private bytes 峰值增幅 <= +10%，且无闪退。")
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

    off_report = "\n".join(summarize(Path("off.jsonl"), off_recs, 0))
    assert "帧时间与卡顿（frames）" in off_report
    assert "反射探针烘焙（probe_bake）" in off_report
    assert "DrezenCapital_Outdoor_Light" in off_report

    ab = "\n".join(build_ab_comparison([(Path("off.jsonl"), off_recs), (Path("on.jsonl"), on_recs)]))
    assert "增量 GC A/B 对照" in ab
    assert "判定项 1（两轮开 `over250/min` <= 关均值）：PASS" in ab
    assert "判定项 2（两轮开 `ms_in_over50/min` <= 关均值）：PASS" in ab
    assert "判定项 3（两轮开 `avg_ms` 增幅 <= +3%）：PASS" in ab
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
    for name in args.logs:
        path = Path(name)
        if not path.is_file():
            report.append(f"## {path.name}\n\n- 文件不存在\n")
            continue
        records, bad = read_records(path)
        parsed_logs.append((path, records))
        report.extend(summarize(path, records, bad))
    if len(parsed_logs) >= 2:
        report.extend(build_ab_comparison(parsed_logs))
    text = "\n".join(report)
    if args.out:
        Path(args.out).write_text(text, encoding="utf-8")
        print(f"wrote {args.out}")
    else:
        print(text)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
