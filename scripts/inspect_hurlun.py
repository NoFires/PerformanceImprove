"""Read one WOTR .zks and print observed Hurlun_DH records and etude states.

Null means missing or unreadable. Counts refer only to serialized entries.
Usage: python scripts/inspect_hurlun.py SAVE.zks | --selftest
"""
import json
import sys
import tempfile
import zipfile
import zlib
from pathlib import Path

HURLUN = "91a49e80ba02793429d70c03547ce92f"
TEMPORARY = "df95c24fa8c51eb49b2595cf532d40ad"
ETUDES = {
    "HurlunToDH": "24e6a99ad95fcc44fa1263fce18d3c35",
    "HurlunInHD": "d1c3ad37814cdba45ad2241d92f63fb8",
    "HurlunDead": "d7169995e449fdc4db861ddf0b9beff8",
    "HurlunKilledByCamellia": "9b81cc87781828444bfd451ee2c556f0",
}


def unit_record(unit):
    kind = unit.get("$type", "").split(",")[0].split(".")[-1]
    if kind == "UnitPlaceholderEntityData" and unit.get("m_Blueprint", "").lower() == HURLUN:
        dead = unit.get("m_IsFinallyDead")
        return {"record": "placeholder", "IsFinallyDead": dead if type(dead) is bool else None}
    if kind != "UnitEntityData":
        return
    descriptor = unit.get("Descriptor", {})
    if (descriptor.get("OriginalBlueprint") or descriptor.get("Blueprint") or "").lower() != HURLUN:
        return
    state = descriptor.get("State", {})
    dead, life = state.get("IsFinallyDead"), state.get("LifeState")
    facts = unit.get("Facts", {}).get("m_Facts")
    parts = unit.get("Parts", {}).get("m_Parts")
    temporary = levels = None
    # A reference alone cannot establish that a list has no matching entries.
    if isinstance(facts, list) and all("Blueprint" in f for f in facts):
        temporary = sum(f["Blueprint"].lower() == TEMPORARY for f in facts)
    if isinstance(parts, list) and all("$type" in p for p in parts):
        counts = [entry.get("Count") for p in parts
                  if p["$type"].split(",")[0].endswith(".UnitPartNegativeLevels")
                  for entry in p["m_LevelsData"]]
        if all(type(n) is int and n >= 0 for n in counts):
            levels = sum(counts)
    return {"record": "full", "IsFinallyDead": dead if type(dead) is bool else None,
            "LifeState": life if life in ("Conscious", "Unconscious", "Dead") else None,
            "TemporaryNegativeLevel": temporary, "UnitPartNegativeLevels": levels}


def inspect_save(path):
    records, states = [], {}
    if path.suffix.lower() != ".zks" or not path.is_file():
        raise ValueError
    with zipfile.ZipFile(path) as archive:
        budget = 512 << 20
        player_seen = False
        for info in archive.infolist():
            name = info.filename.replace("\\", "/").split("/")[-1].lower()
            if not name.endswith(".json"):
                continue
            budget -= info.file_size
            if budget < 0 or info.file_size > 64 << 20:
                raise ValueError
            raw = archive.read(info)
            if name == "player.json":
                if player_seen:
                    raise ValueError
                player_seen = True
                data = json.loads(raw)["EtudesSystem"]["m_EtudesData"]
                states = {row["Key"]: row["Value"] for row in data} if isinstance(data, list) else data
            elif HURLUN.encode() in raw.lower():
                scene = json.loads(raw)
                for unit in scene.get("m_MainState", scene).get("m_EntityData", []):
                    record = unit_record(unit)
                    if record:
                        records.append(record)
    if not player_seen and not records:
        raise ValueError
    allowed = ("Unknown", "Started", "Completed", "PreStarted", "PreCompleted")
    return {"Hurlun_DH": records, "etudes": {
        label: states.get(guid) if states.get(guid) in allowed else None
        for label, guid in ETUDES.items()}}


def selftest():
    with tempfile.TemporaryDirectory() as folder:
        path = Path(folder) / "\u5408\u6210 save.ZKS"
        placeholder = {"$type": "Kingmaker.EntitySystem.Entities.UnitPlaceholderEntityData, Assembly-CSharp",
                       "m_Id": "private", "m_Blueprint": HURLUN, "m_IsFinallyDead": True}
        unit = {"$type": "Kingmaker.EntitySystem.Entities.UnitEntityData, Assembly-CSharp",
                "Descriptor": {"OriginalBlueprint": HURLUN, "State": {"LifeState": "Conscious"}},
                "Facts": {"m_Facts": [{"Blueprint": TEMPORARY}] * 2},
                "Parts": {"m_Parts": [{"$type": "Kingmaker.UnitLogic.Parts.UnitPartNegativeLevels, Assembly-CSharp",
                                       "m_LevelsData": [{"Count": 2}, {"Count": 1}]}]}}
        states = [{"Key": ETUDES["HurlunToDH"], "Value": "Started"},
                  {"Key": ETUDES["HurlunDead"], "Value": "private"}]
        with zipfile.ZipFile(path, "w") as archive:
            archive.writestr("player.json", json.dumps({"EtudesSystem": {"m_EtudesData": states}}))
            archive.writestr("area.json", json.dumps({"m_MainState": {"m_EntityData": [placeholder]}}))
            other = dict(placeholder, m_Blueprint="6b66b00927bd6184388e012358888b35")
            archive.writestr("scene.json", json.dumps({"m_EntityData": [other, unit]}).encode("utf-8-sig"))
        before = path.read_bytes()
        report = inspect_save(path)
        assert path.read_bytes() == before and "private" not in json.dumps(report)
        dead, full = report["Hurlun_DH"]
        assert dead["record"] == "placeholder" and dead["IsFinallyDead"] is True
        assert full["LifeState"] == "Conscious" and full["IsFinallyDead"] is None
        assert full["TemporaryNegativeLevel"] == 2 and full["UnitPartNegativeLevels"] == 3
        assert report["etudes"]["HurlunToDH"] == "Started" and report["etudes"]["HurlunDead"] is None
        partial = unit_record(dict(unit, Facts={"m_Facts": [{"$ref": "2"}]}, Parts={"m_Parts": [{"$ref": "3"}]}))
        assert partial["TemporaryNegativeLevel"] is None and partial["UnitPartNegativeLevels"] is None
        with zipfile.ZipFile(path, "w") as archive:
            archive.writestr("player.json", '{"EtudesSystem":{"m_EtudesData":[]}}')
        assert inspect_save(path)["Hurlun_DH"] == []
        for data in (b"", b"private", None):
            if data is None:
                with zipfile.ZipFile(path, "w") as archive:
                    archive.writestr("player.json", b"{")
            else:
                path.write_bytes(data)
            try:
                inspect_save(path)
            except (ValueError, zipfile.BadZipFile):
                continue
            raise AssertionError("invalid save accepted")
    print("inspect_hurlun.py selftest PASSED")


if __name__ == "__main__":
    if sys.argv[1:] == ["--selftest"]:
        selftest()
    elif len(sys.argv) == 2 and Path(sys.argv[1]).suffix.lower() == ".zks":
        try:
            print(json.dumps(inspect_save(Path(sys.argv[1])), indent=2))
        except (OSError, ValueError, RuntimeError, zipfile.BadZipFile, EOFError, zlib.error,
                KeyError, TypeError, AttributeError):
            sys.exit("Cannot read this .zks archive or its JSON data.")
    else:
        print(__doc__)
        sys.exit(0 if sys.argv[1:] in (["--help"], ["-h"]) else 2)
