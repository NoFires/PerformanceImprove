"""Manage and inspect Incremental GC boot.config ownership and Settings.xml for A/B tests.

Usage:
    python scripts/set-incremental-gc.py --status
    python scripts/set-incremental-gc.py --on [--slice 3]
    python scripts/set-incremental-gc.py --off
"""
from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import sys
import uuid
import xml.etree.ElementTree as ET
from datetime import datetime, timezone
from pathlib import Path

import psutil

DEFAULT_GAME = Path(r"D:\SteamLibrary\steamapps\common\Pathfinder Second Adventure")
KEY_RE = re.compile(r"^[ \t]*gc-max-time-slice[ \t]*=[^\r\n]*", re.IGNORECASE | re.MULTILINE)
OWNERSHIP_SUFFIX = ".PerformanceImprove.json"
FOREIGN_BACKUP_SUFFIX = ".WotRIncrementalGC.original"
MIN_SLICE = 1
MAX_SLICE = 8


def clamp_slice(value: int) -> int:
    return max(MIN_SLICE, min(MAX_SLICE, int(value)))


def sha256_hex(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest().lower()


def decode_utf8(data: bytes) -> tuple[str, bool]:
    has_bom = data.startswith(b"\xef\xbb\xbf")
    text = (data[3:] if has_bom else data).decode("utf-8", errors="strict")
    if "\x00" in text:
        raise ValueError("Unsupported boot.config encoding (contains NUL)")
    return text, has_bom


def encode_utf8(text: str, has_bom: bool) -> bytes:
    payload = text.encode("utf-8")
    return (b"\xef\xbb\xbf" + payload) if has_bom else payload


def load_ownership(boot_path: Path) -> dict | None:
    meta = Path(str(boot_path) + OWNERSHIP_SUFFIX)
    if not meta.is_file():
        return None
    try:
        return json.loads(meta.read_text(encoding="utf-8"))
    except Exception:
        return None


def save_ownership(boot_path: Path, record: dict) -> None:
    meta = Path(str(boot_path) + OWNERSHIP_SUFFIX)
    tmp = Path(f"{meta}.{uuid.uuid4().hex}.tmp")
    try:
        tmp.write_text(json.dumps(record, indent=2), encoding="utf-8")
        os.replace(tmp, meta)
    finally:
        if tmp.exists():
            tmp.unlink()


def delete_ownership(boot_path: Path) -> None:
    meta = Path(str(boot_path) + OWNERSHIP_SUFFIX)
    if meta.is_file():
        meta.unlink()


def inspect_boot(boot_path: Path) -> tuple[str, int | None, str | None, bytes]:
    data = boot_path.read_bytes()
    text, _ = decode_utf8(data)
    foreign_backup = Path(str(boot_path) + FOREIGN_BACKUP_SUFFIX).exists()
    record = load_ownership(boot_path)
    matches = list(KEY_RE.finditer(text))
    if len(matches) > 1:
        return "multiple", None, None, data
    if len(matches) == 1:
        raw = matches[0].group(0).rstrip("\r")
        val = None
        if "=" in raw:
            try:
                val = int(raw.split("=", 1)[1].strip())
            except ValueError:
                val = None
        if foreign_backup:
            return "external", val, raw, data
        if record and isinstance(record.get("Line"), str) and raw == record["Line"]:
            return "ours", val, raw, data
        return "external", val, raw, data
    if foreign_backup:
        return "external", None, None, data
    return "none", None, None, data


def write_atomic(boot_path: Path, expected: bytes, updated: bytes) -> None:
    tmp = Path(f"{boot_path}.{uuid.uuid4().hex}.tmp")
    try:
        tmp.write_bytes(updated)
        if boot_path.read_bytes() != expected:
            raise RuntimeError("boot.config changed concurrently before replacement.")
        os.replace(tmp, boot_path)
    finally:
        if tmp.exists():
            tmp.unlink()


def add_or_update_boot(boot_path: Path, slice_ms: int) -> str:
    kind, current_val, _, data = inspect_boot(boot_path)
    slice_ms = clamp_slice(slice_ms)
    line = f"gc-max-time-slice={slice_ms}"
    if kind in ("external", "multiple"):
        raise RuntimeError(f"Refusing to modify boot.config (state={kind}, value={current_val}).")
    text, has_bom = decode_utf8(data)
    newline = "\r\n" if "\r\n" in text else "\n"

    if kind == "none":
        updated_text = (line + newline) if not text else (line + newline + text)
        updated = encode_utf8(updated_text, has_bom)
        write_atomic(boot_path, data, updated)
        save_ownership(boot_path, {
            "Line": line,
            "SliceMs": slice_ms,
            "BeforeSha256": sha256_hex(data),
            "AfterSha256": sha256_hex(updated),
            "HasUtf8Bom": has_bom,
            "NewLine": "\r\n" if newline == "\r\n" else "\n",
            "UpdatedUtc": datetime.now(timezone.utc).isoformat(),
        })
        return f"added ({line})"

    # kind == "ours"
    if current_val == slice_ms:
        return f"unchanged (ours:{slice_ms})"
    record = load_ownership(boot_path) or {}
    m = KEY_RE.search(text)
    assert m is not None
    updated_text = text[:m.start()] + line + text[m.end():]
    updated = encode_utf8(updated_text, bool(record.get("HasUtf8Bom", has_bom)))
    write_atomic(boot_path, data, updated)
    record.update({
        "Line": line,
        "SliceMs": slice_ms,
        "AfterSha256": sha256_hex(updated),
        "UpdatedUtc": datetime.now(timezone.utc).isoformat(),
    })
    save_ownership(boot_path, record)
    return f"updated (ours:{current_val} -> {slice_ms})"


def remove_boot(boot_path: Path) -> str:
    kind, current_val, _, data = inspect_boot(boot_path)
    if kind == "none":
        delete_ownership(boot_path)
        return "unchanged (none)"
    if kind != "ours":
        raise RuntimeError(f"Refusing to remove non-owned boot.config entry (state={kind}, value={current_val}).")
    text, has_bom = decode_utf8(data)
    m = KEY_RE.search(text)
    assert m is not None
    start, end = m.start(), m.end()
    if text[end:end + 2] == "\r\n":
        end += 2
    elif text[end:end + 1] in ("\n", "\r"):
        end += 1
    elif start >= 2 and text[start - 2:start] == "\r\n":
        start -= 2
    elif start >= 1 and text[start - 1:start] in ("\n", "\r"):
        start -= 1
    updated = encode_utf8(text[:start] + text[end:], has_bom)
    write_atomic(boot_path, data, updated)
    delete_ownership(boot_path)
    return "removed"


def update_settings_xml(settings_path: Path, enabled: bool, slice_ms: int | None) -> str:
    if not settings_path.is_file():
        return "Settings.xml missing (skipped)"
    raw = settings_path.read_text(encoding="utf-8-sig")
    root = ET.fromstring(raw)

    def set_tag(tag: str, text_val: str) -> None:
        el = root.find(tag)
        if el is None:
            el = ET.SubElement(root, tag)
        el.text = text_val

    set_tag("IncrementalGc", "true" if enabled else "false")
    if slice_ms is not None:
        set_tag("IncrementalGcSliceMs", str(clamp_slice(slice_ms)))
    set_tag("IncrementalGcAutoDisabled", "false")

    ET.indent(root, space="  ")
    serialized = '<?xml version="1.0" encoding="utf-8"?>\n' + ET.tostring(root, encoding="unicode") + "\n"
    settings_path.write_text(serialized, encoding="utf-8")
    return f"IncrementalGc={'true' if enabled else 'false'}"


def assert_game_stopped() -> None:
    running = [p.pid for p in psutil.process_iter(["pid", "name"]) if (p.info.get("name") or "").lower() == "wrath.exe"]
    if running:
        raise RuntimeError(f"Wrath.exe is running (PIDs: {running}); exit the game before changing boot.config.")


def print_status(game_dir: Path) -> None:
    boot_path = game_dir / "Wrath_Data/boot.config"
    settings_path = game_dir / "Mods/PerformanceImprove/Settings.xml"
    guard_path = game_dir / "Mods/PerformanceImprove/GcGuard.json"
    print(f"GameDir: {game_dir}")
    if boot_path.is_file():
        kind, val, raw, _ = inspect_boot(boot_path)
        print(f"boot.config: state={kind}, value={val}, line={raw!r}")
        print(f"ownership: {load_ownership(boot_path)}")
        print(f"foreign_backup_exists: {Path(str(boot_path) + FOREIGN_BACKUP_SUFFIX).exists()}")
    else:
        print("boot.config: MISSING")
    if settings_path.is_file():
        root = ET.fromstring(settings_path.read_text(encoding="utf-8-sig"))
        print("Settings.xml:", {t: root.findtext(t) for t in ("IncrementalGc", "IncrementalGcForce", "IncrementalGcSliceMs", "IncrementalGcAutoDisabled")})
    if guard_path.is_file():
        print("GcGuard.json:", json.loads(guard_path.read_text(encoding="utf-8")))


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    group = parser.add_mutually_exclusive_group(required=True)
    group.add_argument("--on", action="store_true", help="Enable Incremental GC in boot.config and Settings.xml")
    group.add_argument("--off", action="store_true", help="Disable Incremental GC and remove owned boot.config line")
    group.add_argument("--status", action="store_true", help="Print current status without modifying files")
    parser.add_argument("--slice", type=int, default=3, help="Time slice in ms (1..8, default 3)")
    parser.add_argument("--game-dir", type=Path, default=DEFAULT_GAME, help="Game installation directory")
    args = parser.parse_args()

    if args.status:
        print_status(args.game_dir)
        return 0

    assert_game_stopped()
    boot_path = args.game_dir / "Wrath_Data/boot.config"
    settings_path = args.game_dir / "Mods/PerformanceImprove/Settings.xml"
    if args.on:
        boot_msg = add_or_update_boot(boot_path, args.slice)
        xml_msg = update_settings_xml(settings_path, True, args.slice)
        print(f"Enabled Incremental GC: boot.config={boot_msg}, settings={xml_msg}")
    else:
        boot_msg = remove_boot(boot_path)
        xml_msg = update_settings_xml(settings_path, False, None)
        print(f"Disabled Incremental GC: boot.config={boot_msg}, settings={xml_msg}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
