"""oos-artifact/1: one artifact layout and manifest for desktop, Android and tools.

Implements docs/oracle_shared_conventions.md section 3.5 and the read-only legacy adapters of
section 6. Schema: schemas/oracle/oos-artifact-1.schema.json.
"""
from __future__ import annotations

import hashlib
import json
import os
import re
import sys
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Iterable, Mapping

SCHEMA = "oos-artifact/1"
KINDS = ("state", "bug", "screenshot", "video", "session")
DIR_KINDS = {"state": "states", "bug": "bugs", "session": "sessions"}
FLAT_KINDS = {"screenshot": ("screenshots", ".png"), "video": ("videos", ".mp4")}
ROLES = ("state", "thumbnail", "screenshot", "video", "report", "telemetry", "other")
SLUG_MAX = 40
LEGACY_SCHEMAS = ("oos-workshop-artifact-v1", "oos-bug-snapshot-v1", "mesen2-oos.bug-capture.v1")


class ArtifactError(ValueError):
    pass


# ---------------------------------------------------------------- ids

def slug(title: str | None) -> str:
    """Lowercase; every run of characters outside [a-z0-9] becomes one '-'; at most 40 characters."""
    s = re.sub(r"[^a-z0-9]+", "-", (title or "").lower()).strip("-")
    return s[:SLUG_MAX].rstrip("-")


def _utc(when: datetime | str | None) -> datetime:
    if when is None:
        return datetime.now(timezone.utc)
    if isinstance(when, str):
        when = datetime.fromisoformat(when.replace("Z", "+00:00"))
    if when.tzinfo is None:
        raise ArtifactError("artifact times must be timezone-aware UTC")
    return when.astimezone(timezone.utc)


def artifact_id(kind: str, title: str | None, when: datetime | str | None = None) -> str:
    if kind not in KINDS:
        raise ArtifactError(f"unknown artifact kind {kind!r}")
    stamp = _utc(when).strftime("%Y%m%dT%H%M%SZ")
    s = slug(title)
    return f"{stamp}-{kind}-{s}" if s else f"{stamp}-{kind}"


def iso_utc(when: datetime | str | None = None) -> str:
    t = _utc(when)
    return t.strftime("%Y-%m-%dT%H:%M:%S.") + f"{t.microsecond // 1000:03d}Z"


# ---------------------------------------------------------------- roots

def default_root(env: Mapping[str, str] | None = None, home: Path | None = None) -> Path:
    """OOS_ARTIFACT_ROOT, else <Mesen home>/Oracle."""
    env = os.environ if env is None else env
    if env.get("OOS_ARTIFACT_ROOT"):
        return Path(env["OOS_ARTIFACT_ROOT"]).expanduser()
    home = home or Path.home()
    if sys.platform == "darwin":
        return home / "Library" / "Application Support" / "Mesen2" / "Oracle"
    if os.name == "nt":
        return home / "Documents" / "Mesen2" / "Oracle"
    return home / ".config" / "Mesen2" / "Oracle"


# ---------------------------------------------------------------- write

def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as fh:
        for chunk in iter(lambda: fh.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def role_for(name: str) -> str:
    n = name.lower()
    if n.endswith(".mss"):
        return "state"
    if n.startswith("thumb") and n.endswith(".png"):
        return "thumbnail"
    if n.endswith(".png"):
        return "screenshot"
    if n.endswith((".mp4", ".avi")):
        return "video"
    if n in ("report.json", "report.md"):
        return "report"
    if "telemetry" in n:
        return "telemetry"
    return "other"


def file_entry(path: Path, role: str | None = None) -> dict:
    return {"name": path.name, "role": role or role_for(path.name), "size": path.stat().st_size,
            "sha256": sha256_file(path)}


def _rom(rom: Mapping[str, Any]) -> dict:
    sha1 = str(rom.get("sha1") or "").lower()
    if not re.fullmatch(r"[0-9a-f]{40}", sha1):
        raise ArtifactError("rom.sha1 (40 hex) is required: it is the restore compatibility key")
    out = {"filename": rom.get("filename"), "sha1": sha1,
           "crc32": str(rom["crc32"]).lower() if rom.get("crc32") else None, "build": rom.get("build")}
    return out


def write_artifact(root: Path, kind: str, *, title: str | None = None, files: Mapping[str, bytes | Path],
                   rom: Mapping[str, Any], source: Mapping[str, Any], game: Mapping[str, Any] | None = None,
                   note: str | None = None, category: str | None = None, tags: Iterable[str] = (),
                   roles: Mapping[str, str] | None = None, when: datetime | str | None = None,
                   warnings: Iterable[str] = (), errors: Iterable[str] = ()) -> Path:
    """Write one artifact and return its manifest path.

    Directory kinds (state, bug, session) write <root>/<dir>/<id>/{files..., manifest.json}.
    Flat kinds (screenshot, video) write <root>/<dir>/<id><ext> plus <id>.json; pass exactly one file.
    """
    root = Path(root)
    base_id = artifact_id(kind, title, when)
    if kind in DIR_KINDS:
        parent = root / DIR_KINDS[kind]
        exists = lambda i: (parent / i).exists()
    else:
        folder, ext = FLAT_KINDS[kind]
        parent = root / folder
        exists = lambda i: (parent / f"{i}{ext}").exists() or (parent / f"{i}.json").exists()
        if len(files) != 1:
            raise ArtifactError(f"{kind} artifacts hold exactly one file")
    parent.mkdir(parents=True, exist_ok=True)
    aid, n = base_id, 2
    while exists(aid):
        aid, n = f"{base_id}-{n}", n + 1

    if kind in DIR_KINDS:
        target = parent / aid
        target.mkdir()
        manifest_path = target / "manifest.json"
        names = {name: target / name for name in files}
    else:
        (only,) = files
        names = {only: parent / f"{aid}{FLAT_KINDS[kind][1]}"}
        manifest_path = parent / f"{aid}.json"

    entries = []
    for name, data in files.items():
        dest = names[name]
        dest.write_bytes(Path(data).read_bytes() if isinstance(data, Path) else data)
        entries.append(file_entry(dest, (roles or {}).get(name)))

    errs = list(errors)
    manifest = {
        "schema": SCHEMA, "id": aid, "kind": kind,
        "status": "partial" if errs else "complete",
        "created_at": iso_utc(when), "title": title or None, "note": note, "category": category,
        "tags": list(tags),
        "source": {"app": source.get("app"), "version": source.get("version"),
                   "build": source.get("build"), "device": source.get("device")},
        "rom": _rom(rom), "game": dict(game) if game else None, "files": entries,
        "warnings": list(warnings), "errors": errs,
    }
    manifest_path.write_text(json.dumps(manifest, indent=2) + "\n")
    return manifest_path


# ---------------------------------------------------------------- read

def _manifest_file(path: Path) -> Path:
    path = Path(path)
    if path.is_dir():
        for name in ("manifest.json", "report.json"):
            if (path / name).is_file():
                return path / name
        raise ArtifactError(f"{path}: no manifest.json or report.json")
    return path


def read_manifest(path: Path) -> dict:
    """Read an oos-artifact/1 manifest, or convert a legacy one in memory (never rewrites the file).

    The returned dict always has 'dir' (folder holding the files). Converted manifests carry
    legacy={schema, path}.
    """
    mpath = _manifest_file(path)
    raw = json.loads(mpath.read_text())
    schema = raw.get("schema")
    if schema == SCHEMA:
        out = dict(raw)
    elif schema == "oos-workshop-artifact-v1":
        out = _from_workshop(raw, mpath)
    elif schema == "oos-bug-snapshot-v1":
        out = _from_android_bug(raw, mpath)
    elif schema == "mesen2-oos.bug-capture.v1":
        out = _from_desktop_bug(raw, mpath)
    else:
        raise ArtifactError(f"{mpath}: unknown artifact schema {schema!r}")
    out["dir"] = str(mpath.parent)
    if schema != SCHEMA:
        out["legacy"] = {"schema": schema, "path": str(mpath)}
    return out


def _lower(v: Any) -> str | None:
    return str(v).lower() if v else None


def _disk_files(folder: Path, names: Iterable[str]) -> list[dict]:
    return [file_entry(folder / n) for n in names if n and (folder / n).is_file()]


def _from_workshop(raw: dict, mpath: Path) -> dict:
    rom = raw.get("rom") or {}
    emu = raw.get("emulator") or {}
    before = raw.get("before") or {}
    return {
        "schema": SCHEMA, "id": raw.get("id") or mpath.parent.name,
        "kind": {"checkpoint": "state", "issue": "bug"}.get(raw.get("kind"), raw.get("kind")),
        "status": raw.get("status") or "complete", "created_at": raw.get("created_at"),
        "title": raw.get("title"), "note": raw.get("note"), "category": raw.get("category"), "tags": [],
        "source": {"app": "legacy", "version": emu.get("version_name"),
                   "build": str(emu["version_code"]) if emu.get("version_code") is not None else None,
                   "device": None},
        "rom": {"filename": rom.get("filename"), "sha1": _lower(rom.get("sha1")),
                "crc32": _lower(rom.get("crc32")), "build": None},
        "game": {"frame": before.get("frame")} if before else None,
        "files": [{"name": f["name"], "role": role_for(f["name"]), "size": f.get("size"),
                   "sha256": _lower(f.get("sha256"))} for f in raw.get("files", [])],
        "warnings": [], "errors": list(raw.get("errors") or []),
    }


def _from_android_bug(raw: dict, mpath: Path) -> dict:
    folder = mpath.parent
    rom = raw.get("rom") or {}
    t = raw.get("telemetry") or {}
    arts = raw.get("artifacts") or {}
    room = t.get("room")
    game = {
        "module": t.get("mode"), "submodule": t.get("sub"),
        "indoors": bool(t.get("indoor")) if t.get("indoor") is not None else None,
        "room": room if room is not None and room >= 0 else None, "area": t.get("area"),
        "link_x": t.get("linkX"), "link_y": t.get("linkY"), "health": t.get("health"),
        "max_health": t.get("maxHealth"), "game_state": t.get("gameState"),
    }
    warnings = []
    for key, ok in (("saveState", "saveStateOk"), ("replayVideo", "replayOk"), ("screenshot", "screenshotOk")):
        if arts.get(key) and not arts.get(ok):
            warnings.append(f"{key} was requested but not captured")
    names = ["report.json"] + [arts.get(k) for k in ("screenshot", "saveState", "replayVideo")]
    return {
        "schema": SCHEMA, "id": folder.name, "kind": "bug", "status": "complete",
        "created_at": raw.get("timestampUtc"), "title": None, "note": raw.get("note") or None,
        "category": raw.get("category"), "tags": [],
        "source": {"app": "mesen-android", "version": None, "build": None, "device": None},
        "rom": {"filename": rom.get("name"), "sha1": _lower(rom.get("sha1")), "crc32": None, "build": None},
        "game": {k: v for k, v in game.items() if v is not None},
        "files": _disk_files(folder, names), "warnings": warnings, "errors": [],
    }


def _from_desktop_bug(raw: dict, mpath: Path) -> dict:
    folder = mpath.parent
    rom = raw.get("loaded_rom") or raw.get("rom") or {}
    loc = raw.get("location") or {}
    g, link = loc.get("game") or {}, loc.get("link") or {}
    game = {"module": g.get("mode"), "submodule": g.get("submode"), "indoors": g.get("indoors"),
            "room": g.get("room_id"), "area": g.get("overworld_area"),
            "link_x": link.get("x"), "link_y": link.get("y")} if loc.get("available") else {}
    names = [(raw.get(k) or {}).get("path") for k in ("screenshot", "state", "savestate")]
    errs = list(raw.get("errors") or [])
    return {
        "schema": SCHEMA, "id": raw.get("capture_id") or folder.name, "kind": "bug",
        "status": raw.get("status") or ("partial" if errs else "complete"),
        "created_at": raw.get("started_at"), "title": None, "note": raw.get("note") or None,
        "category": raw.get("category"), "tags": [],
        "source": {"app": "mesen-desktop", "version": None, "build": None, "device": None},
        "rom": {"filename": rom.get("filename") or Path(str(rom.get("path") or "")).name or None,
                "sha1": _lower(rom.get("sha1")), "crc32": _lower(rom.get("crc32")), "build": None},
        "game": {k: v for k, v in game.items() if v is not None},
        "files": _disk_files(folder, [Path(n).name for n in names if n]),
        "warnings": [], "errors": errs,
    }


# ---------------------------------------------------------------- check / list

def verify(manifest: Mapping[str, Any]) -> list[str]:
    """Problems with the files a manifest lists (missing, size or sha256 mismatch). Empty = intact."""
    folder = Path(manifest["dir"])
    problems = []
    for f in manifest.get("files", []):
        path = folder / f["name"]
        if not path.is_file():
            problems.append(f"{f['name']}: missing")
            continue
        if f.get("size") is not None and path.stat().st_size != f["size"]:
            problems.append(f"{f['name']}: size {path.stat().st_size}, manifest says {f['size']}")
        elif f.get("sha256") and sha256_file(path) != f["sha256"]:
            problems.append(f"{f['name']}: sha256 differs from manifest")
    return problems


def rom_compatible(manifest: Mapping[str, Any], loaded_sha1: str | None) -> bool:
    """The one restore rule: rom.sha1 equals the loaded ROM's sha1 (case-insensitive)."""
    want = ((manifest.get("rom") or {}).get("sha1") or "").lower()
    return bool(want) and want == (loaded_sha1 or "").lower()


def list_artifacts(root: Path, kinds: Iterable[str] = KINDS) -> list[dict]:
    """Manifests under an artifact root, newest first. Unreadable entries are skipped with an 'error' row."""
    root = Path(root)
    out: list[dict] = []
    for kind in kinds:
        if kind in DIR_KINDS:
            candidates = [p for p in (root / DIR_KINDS[kind]).glob("*/") if p.is_dir()]
        else:
            candidates = list((root / FLAT_KINDS[kind][0]).glob("*.json"))
        for p in candidates:
            try:
                out.append(read_manifest(p))
            except (ArtifactError, json.JSONDecodeError, OSError) as exc:
                out.append({"id": p.stem if p.is_file() else p.name, "kind": kind, "error": str(exc),
                            "dir": str(p if p.is_dir() else p.parent)})
    out.sort(key=lambda m: m.get("created_at") or "", reverse=True)
    return out
