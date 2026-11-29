"""Checks on the Unity package that do not need Unity.

A package installed from a git URL is read-only, so Unity silently ignores any
file in it that has no .meta file. These tests catch that before users do.
"""

import json
import re
from pathlib import Path

PACKAGE = Path(__file__).parents[1] / "unity-package"
GUID = re.compile(r"^guid: ([0-9a-f]{32})$", re.MULTILINE)


def assets():
    # Unity ignores names that start with a dot or end with a tilde.
    return [
        path
        for path in PACKAGE.rglob("*")
        if path.suffix != ".meta"
        and not any(part.startswith(".") or part.endswith("~") for part in path.relative_to(PACKAGE).parts)
    ]


def test_every_file_and_folder_has_a_meta_file():
    missing = [str(p.relative_to(PACKAGE)) for p in assets() if not p.with_name(p.name + ".meta").is_file()]

    assert missing == []


def test_no_meta_file_is_left_without_its_asset():
    orphans = [str(m.relative_to(PACKAGE)) for m in PACKAGE.rglob("*.meta") if not m.with_suffix("").exists()]

    assert orphans == []


def test_guids_are_present_and_unique():
    guids = []
    for meta in PACKAGE.rglob("*.meta"):
        found = GUID.search(meta.read_text(encoding="utf-8"))
        assert found, meta.name
        guids.append(found.group(1))

    assert len(guids) == len(set(guids))


def test_manifests_are_valid():
    package = json.loads((PACKAGE / "package.json").read_text(encoding="utf-8"))
    assembly = json.loads((PACKAGE / "Editor" / "UnityLocalMcp.Editor.asmdef").read_text(encoding="utf-8"))

    assert package["name"] == "com.isaiahagi.unity-local-mcp"
    assert "com.unity.nuget.newtonsoft-json" in package["dependencies"]
    assert assembly["includePlatforms"] == ["Editor"]
