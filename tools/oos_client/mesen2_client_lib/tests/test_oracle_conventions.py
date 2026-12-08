"""Shared conventions (docs/oracle_shared_conventions.md): run tests/fixtures/oracle vectors and artifacts.

Save-field data comes from this repo's snapshot (Android/app/src/main/assets/oracle), so these tests run
without an Oracle checkout. The drift test compares that snapshot with Oracle Data/debug when one exists.
"""
from __future__ import annotations

import json
import shutil
from pathlib import Path

import pytest

from mesen2_client_lib import oracle_artifacts as oa
from mesen2_client_lib import oracle_data as od

REPO = Path(__file__).resolve().parents[4]
FIXTURES = REPO / "tests" / "fixtures" / "oracle"
SNAPSHOT = REPO / "Android" / "app" / "src" / "main" / "assets" / "oracle"
VECTORS = json.loads((FIXTURES / "conventions_vectors.json").read_text())
SHARED_FILES = ("save_fields.json", "presets.json", "checkpoints.json", "warps.json")


def _mem(before: dict) -> od.DictMemory:
    return od.DictMemory({od.hexint(a): od.hexint(v) for a, v in before.items()})


@pytest.fixture(scope="module")
def fields() -> od.SaveFields:
    return od.SaveFields.load(SNAPSHOT)


def test_vectors_schema():
    assert VECTORS["schema"] == "oos-conventions-vectors/1"


@pytest.mark.parametrize("case", VECTORS["field_edits"], ids=lambda c: c["name"])
def test_field_edit(fields, case):
    mem = _mem(case["before"])
    edit = case["edit"]
    fields.edit(fields[case["key"]], mem, value=edit.get("value"), flag=edit.get("flag"),
                toggle=bool(edit.get("toggle")))
    for addr, want in case["after"].items():
        got = mem.read_byte(od.hexint(addr))
        assert got == od.hexint(want), f"{addr}: got 0x{got:02X}, want {want}"


@pytest.mark.parametrize("case", VECTORS["field_reads"], ids=lambda c: c["name"])
def test_field_read(fields, case):
    f = fields[case["key"]]
    mem = _mem(case["before"])
    value = fields.read(f, mem)
    if "owned" in case:
        assert fields.is_owned(f, mem) is case["owned"]
    if "text" in case:
        assert fields.text(f, value) == case["text"]
    if "flag" in case:
        assert bool(value) is case["flag"]


@pytest.mark.parametrize("case", VECTORS["write_folds"], ids=lambda c: c["name"])
def test_write_fold(case):
    mem = _mem(case["before"])
    out = od.fold_writes(case["writes"], mem.read_byte, allow_mode=True)
    assert {f"0x{a:06X}": f"0x{v:02X}" for a, v in out.items()} == case["after"]


@pytest.mark.parametrize("case", VECTORS["write_rejects"], ids=lambda c: c["name"])
def test_write_reject(case):
    with pytest.raises(od.OracleDataError):
        od.validate_write(case["write"], allow_mode=True)


def test_mode_only_in_presets():
    with pytest.raises(od.OracleDataError):
        od.validate_write({"addr": "0x7EF343", "value": "0x32", "mode": "max"})


@pytest.mark.parametrize("case", VECTORS["active_slot"], ids=lambda c: c["word"])
def test_active_slot(case):
    assert od.active_slot(od.hexint(case["word"])) == case["slot"]


@pytest.mark.parametrize("case", VECTORS["checksum"], ids=lambda c: c["name"])
def test_checksum(case):
    block = bytearray(od.SAVE_SIZE)
    for off, value in case["bytes"].items():
        block[od.hexint(off)] = od.hexint(value)
    assert od.checksum_fixup(block) == od.hexint(case["fixup"])


@pytest.mark.parametrize("case", VECTORS["artifact_ids"], ids=lambda c: c["id"])
def test_artifact_id(case):
    assert oa.artifact_id(case["kind"], case["title"], case["utc"]) == case["id"]
    assert len(oa.slug(case["title"])) <= oa.SLUG_MAX


# ---------------------------------------------------------------- data files

@pytest.mark.parametrize("name", SHARED_FILES)
def test_snapshot_schema(name):
    od.load(name, SNAPSHOT)


def test_unknown_schema_refused(tmp_path):
    (tmp_path / "warps.json").write_text(json.dumps({"schema": "oracle-debug-warps/9"}))
    with pytest.raises(od.OracleDataError, match="this build reads"):
        od.load("warps.json", tmp_path)


def test_data_dir_rule_order(tmp_path):
    a, b = tmp_path / "a", tmp_path / "b"
    (b / "Data" / "debug").mkdir(parents=True)
    env = {"OOS_DEBUG_DATA": str(a), "OOS_ROOT": str(b)}
    assert od.debug_data_dir(env, home=tmp_path) == (b / "Data" / "debug").resolve()  # a does not exist
    a.mkdir()
    assert od.debug_data_dir(env, home=tmp_path) == a.resolve()
    with pytest.raises(od.OracleDataError, match="OOS_DEBUG_DATA"):
        od.debug_data_dir({}, home=tmp_path / "nowhere")


def test_every_preset_write_has_one_op():
    for preset in od.load_presets(SNAPSHOT).values():
        for write in preset.get("writes", []):
            od.validate_write(write, allow_mode=True)


def test_snapshot_matches_oracle_checkout():
    """Android/app/src/main/assets/oracle is a copy of Oracle Data/debug; refresh it with Gradle syncOracleData."""
    try:
        source = od.debug_data_dir()
    except od.OracleDataError:
        pytest.skip("no Oracle checkout (set OOS_ROOT)")
    for name in SHARED_FILES:
        if not (source / name).is_file():
            pytest.skip(f"{source} predates {name}")
        assert json.loads((SNAPSHOT / name).read_text()) == json.loads((source / name).read_text()), \
            f"{name}: snapshot differs from {source}; run ./gradlew syncOracleData"


# ---------------------------------------------------------------- artifacts

CURRENT = FIXTURES / "artifacts" / "current" / "states" / "20261207T221530Z-state-d4-boss-door"
LEGACY = FIXTURES / "artifacts" / "legacy"
SHA1 = "0e365616014911f7c6ffda04d9a0cf718bb204c2"


def test_current_manifest_reads_and_verifies():
    m = oa.read_manifest(CURRENT)
    assert m["kind"] == "state" and "legacy" not in m
    assert oa.verify(m) == []
    assert oa.rom_compatible(m, SHA1.upper())
    assert not oa.rom_compatible(m, "0" * 40)


def test_current_manifest_matches_json_schema():
    jsonschema = pytest.importorskip("jsonschema")
    schema = json.loads((REPO / "schemas" / "oracle" / "oos-artifact-1.schema.json").read_text())
    jsonschema.validate(json.loads((CURRENT / "manifest.json").read_text()), schema)


def test_tampered_file_is_reported(tmp_path):
    copy = tmp_path / CURRENT.name
    shutil.copytree(CURRENT, copy)
    (copy / "state.mss").write_bytes(b"x" * 35)
    (copy / "thumb.png").unlink()
    problems = oa.verify(oa.read_manifest(copy))
    assert problems == ["state.mss: sha256 differs from manifest", "thumb.png: missing"]


def test_legacy_workshop_checkpoint():
    (folder,) = (LEGACY / "workshop" / "checkpoints").iterdir()
    m = oa.read_manifest(folder)
    assert m["legacy"]["schema"] == "oos-workshop-artifact-v1"
    assert m["kind"] == "state" and m["source"]["app"] == "legacy"
    assert m["rom"]["sha1"] == SHA1 and m["rom"]["crc32"] == "9109c3a5"
    assert oa.verify(m) == ["state.mss: missing"]  # fixture keeps only the screenshot


def test_legacy_android_bug_snapshot():
    m = oa.read_manifest(LEGACY / "android-bug" / "bug_oracle_20261120_101500")
    assert m["legacy"]["schema"] == "oos-bug-snapshot-v1"
    assert (m["kind"], m["category"], m["created_at"]) == ("bug", "collision", "2026-11-20T10:15:00Z")
    assert m["rom"]["sha1"] == SHA1
    assert m["game"] == {"module": 9, "submodule": 0, "indoors": False, "area": 64, "link_x": 1200,
                         "link_y": 900, "health": 24, "max_health": 48, "game_state": 2}
    assert [f["role"] for f in m["files"]] == ["report", "screenshot"]
    assert oa.verify(m) == []


def test_legacy_desktop_bug_capture():
    m = oa.read_manifest(LEGACY / "desktop-bug" / "bug-20261101-120000-ab12cd")
    assert m["legacy"]["schema"] == "mesen2-oos.bug-capture.v1"
    assert (m["id"], m["note"], m["source"]["app"]) == ("bug-20261101-120000-ab12cd", "door sticks", "mesen-desktop")
    assert m["game"]["room"] == 39 and m["game"]["indoors"] is True
    assert [f["name"] for f in m["files"]] == ["screenshot.png"]
    assert oa.verify(m) == []


def test_unknown_artifact_schema(tmp_path):
    (tmp_path / "manifest.json").write_text(json.dumps({"schema": "something/9"}))
    with pytest.raises(oa.ArtifactError):
        oa.read_manifest(tmp_path)


def test_write_round_trip_and_collision(tmp_path):
    rom = {"filename": "oos168x.sfc", "sha1": SHA1.upper(), "crc32": "9109C3A5", "build": "b72"}
    source = {"app": "oos-client", "version": "test"}
    kw = dict(title="D4 boss door!", rom=rom, source=source, when="2026-12-07T22:15:30.123Z",
              game={"module": 7, "room": 136})
    files = {"state.mss": b"state", "thumb.png": (CURRENT / "thumb.png")}
    first = oa.write_artifact(tmp_path, "state", files=files, **kw)
    second = oa.write_artifact(tmp_path, "state", files=files, **kw)
    assert first.parent.name == "20261207T221530Z-state-d4-boss-door"
    assert second.parent.name == "20261207T221530Z-state-d4-boss-door-2"
    m = oa.read_manifest(first)
    assert m["rom"]["sha1"] == SHA1 and m["rom"]["crc32"] == "9109c3a5"
    assert [(f["name"], f["role"]) for f in m["files"]] == [("state.mss", "state"), ("thumb.png", "thumbnail")]
    assert oa.verify(m) == []
    shot = oa.write_artifact(tmp_path, "screenshot", files={"x.png": b"png"}, **kw)
    assert shot.name == "20261207T221530Z-screenshot-d4-boss-door.json"
    assert oa.verify(oa.read_manifest(shot)) == []
    listed = oa.list_artifacts(tmp_path)
    assert {a["id"] for a in listed} == {first.parent.name, second.parent.name, shot.stem}
    jsonschema = pytest.importorskip("jsonschema")
    schema = json.loads((REPO / "schemas" / "oracle" / "oos-artifact-1.schema.json").read_text())
    for path in (first, second, shot):
        jsonschema.validate(json.loads(path.read_text()), schema)


def test_write_needs_rom_sha1(tmp_path):
    with pytest.raises(oa.ArtifactError, match="rom.sha1"):
        oa.write_artifact(tmp_path, "bug", files={"a.png": b""}, rom={}, source={"app": "oos-client"})


def test_default_root_override(tmp_path):
    assert oa.default_root({"OOS_ARTIFACT_ROOT": str(tmp_path)}) == tmp_path
    assert oa.default_root({}, home=tmp_path).name == "Oracle"


# ---------------------------------------------------------------- profiles = in-place presets

def test_profiles_resolve_to_in_place_presets(monkeypatch, tmp_path):
    from mesen2_client_lib import save_data_profiles as sdp

    monkeypatch.setattr(sdp, "PRESETS_PATH", SNAPSHOT / "presets.json")
    monkeypatch.setattr(sdp, "SAVE_DATA_PROFILE_DIR", tmp_path / "none")
    ids = {p.profile_id for p in sdp.list_profiles()}
    assert {"all_items_no_progress", "soaring_debug", "zora_temple_debug", "full"} <= ids
    assert "d1" not in ids  # warping presets are not profiles
    with pytest.raises(ValueError, match="not in-place"):
        sdp.load_profile("d1")
    ops = sdp.iter_profile_expectations(sdp.load_profile("soaring_debug"))
    kinds = {(op.kind, op.addr) for op in ops}
    assert ("bits", 0x7EF3B1) in kinds and ("write", 0x7EF34C) in kinds


# ---------------------------------------------------------------- collector

def test_collect_imports_verified_tree_once(tmp_path):
    from mesen2_client_lib import oracle_collect as oc

    out = tmp_path / "out"
    first = oc.import_tree(FIXTURES / "artifacts" / "current", out)
    assert first["copied"] == [CURRENT.name] and not first["failed"]
    assert oa.verify(oa.read_manifest(out / "states" / CURRENT.name)) == []
    again = oc.import_tree(FIXTURES / "artifacts" / "current", out)
    assert again["skipped"] == [CURRENT.name] and not again["copied"]


def test_collect_refuses_tampered_artifact(tmp_path):
    from mesen2_client_lib import oracle_collect as oc

    src = tmp_path / "src" / "states" / CURRENT.name
    shutil.copytree(CURRENT, src)
    (src / "thumb.png").write_bytes(b"not the png")
    result = oc.import_tree(tmp_path / "src", tmp_path / "out")
    assert not result["copied"] and result["failed"][0]["problems"] == ["thumb.png: size 11, manifest says 760"]
    assert not (tmp_path / "out" / "states").exists()


def test_convert_legacy_writes_new_manifests_and_keeps_originals(tmp_path):
    from mesen2_client_lib import oracle_collect as oc

    (workshop,) = (LEGACY / "workshop" / "checkpoints").iterdir()
    folders = [workshop, LEGACY / "android-bug" / "bug_oracle_20261120_101500",
               LEGACY / "desktop-bug" / "bug-20261101-120000-ab12cd"]
    before = {p: p.read_bytes() for f in folders for p in f.iterdir()}
    result = oc.convert_legacy(folders, tmp_path)
    assert len(result["copied"]) == 3 and not result["failed"]
    assert {p: p.read_bytes() for p in before} == before  # originals untouched
    converted = {m["legacy"]["schema"]: m for m in oa.list_artifacts(tmp_path)}
    assert set(converted) == set(oa.LEGACY_SCHEMAS)
    ws = converted["oos-workshop-artifact-v1"]
    assert ws["kind"] == "state" and ws["status"] == "partial" and ws["id"].startswith("20260915T121917Z-state-legacy")
    for m in converted.values():
        assert m["schema"] == oa.SCHEMA and oa.verify(m) == [] and m["rom"]["sha1"] == SHA1
    jsonschema = pytest.importorskip("jsonschema")
    schema = json.loads((REPO / "schemas" / "oracle" / "oos-artifact-1.schema.json").read_text())
    for m in converted.values():
        jsonschema.validate(json.loads((Path(m["dir"]) / "manifest.json").read_text()), schema)
