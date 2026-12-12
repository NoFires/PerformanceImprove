"""Generate the metadata-only baseline for living placeholder level-up deferral."""
import argparse
import json
import zipfile
from pathlib import Path
from uuid import UUID

GAME = Path(r"D:\SteamLibrary\steamapps\common\Pathfinder Second Adventure")
TARGET = Path(__file__).resolve().parents[1] / "src/PerformanceImprove/LoadCleanup/ApprovedCrowd.txt"
COMPONENTS = {"AddClassLevels", "Experience", "ForbidOwnAreaEffects", "AddImmortality"}


def catalog(archive):
    approved = set()
    humanoid = json.loads(archive.read("Classes/Monster/Humanoid/HumanoidClass.jbp"))["AssetId"]
    toughness = json.loads(archive.read("Feats/Toughness.jbp"))["AssetId"]
    for name in archive.namelist():
        if not name.startswith("Units/NPC/Commoners/") or not name.endswith(".jbp"):
            continue
        record = json.loads(archive.read(name))
        data = record["Data"]
        if (data.get("m_AddFacts") not in ([], ["!bp_281a1f606d92728409ee5cbf5599855d"])
                or data.get("m_AdditionalTemplates") != []
                or data.get("IsFake") or data.get("IsCheater")):
            continue
        parts = data["Components"]
        kinds = [part["$type"].split(", ")[-1] for part in parts]
        if kinds.count("AddClassLevels") != 1 or set(kinds) - COMPONENTS:
            continue
        level = parts[kinds.index("AddClassLevels")]
        if (level["DoNotApplyAutomatically"] or level["Levels"] != 2 or level["m_CharacterClass"] != "!bp_" + humanoid
                or level["m_Archetypes"] or level["m_SelectSpells"] or level["m_MemorizeSpells"]
                or len(level["Selections"]) != 1):
            continue
        feat = level["Selections"][0]
        if (feat.get("IsParametrizedFeature") or feat.get("IsFeatureSelectMythicSpellbook")
                or feat.get("m_Selection") != "!bp_247a4068296e8be42890143f451b4b45"
                or feat.get("m_Features") not in (["!bp_" + toughness], ["!bp_231a37321e26551489503e4e1d99e681"])):
            continue
        unit = UUID(record["AssetId"]).hex
        if unit in approved:
            raise ValueError(f"Duplicate unit {unit}")
        approved.add(unit)
    return approved


def verify(archive, approved):
    # Commoners also contains combat classes with passive auras.
    if "54448f07bdec69a45a7e7cf8b89265bb" in approved:
        raise ValueError("Eagle Watch paladin must level immediately")
    # Defenders' Heart: two negative levels before combat must never meet a level-zero placeholder.
    hurlun = json.loads(archive.read("Units/NPC/Unique/Act_1_WorldwoundIncursion/DefendersHeart/Hurlun_DH.jbp"))
    drain = json.loads(archive.read("Buffs/TemporaryNegativeLevel.jbp"))
    if (hurlun["AssetId"] in approved or hurlun["Data"]["m_AddFacts"].count("!bp_" + drain["AssetId"]) != 2
            or not any(part["$type"].endswith(", DeathOnLevelStacks") for part in drain["Data"]["Components"])):
        raise ValueError("Review the Hurlun_DH negative level regression against this build")
    if "6a4b1324c7eb87a49a9c781021734e72" not in approved:
        raise ValueError("Drezen commoner baseline missing")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--check", action="store_true")
    parser.add_argument("--archive", type=Path, default=GAME / "blueprints.zip")
    args = parser.parse_args()
    with zipfile.ZipFile(args.archive) as archive:
        approved = catalog(archive)
        verify(archive, approved)
    content = "".join(unit + "\n" for unit in sorted(approved))
    if args.check:
        if TARGET.read_text(encoding="ascii") != content:
            raise SystemExit("ApprovedCrowd.txt differs from the installed reference archive")
    else:
        TARGET.write_text(content, encoding="ascii", newline="\n")
    print(f"{len(approved)} commoner profiles verified; Hurlun_DH excluded")
