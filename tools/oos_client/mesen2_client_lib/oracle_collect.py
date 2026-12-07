"""Collect oos-artifact/1 trees from a handheld or a folder, and convert legacy artifacts.

    python3 -m mesen2_client_lib.oracle_collect --serial <adb serial>        # pull <ext>/Oracle from the device
    python3 -m mesen2_client_lib.oracle_collect --from-dir <artifact root>   # import a local tree
    python3 -m mesen2_client_lib.oracle_collect --convert-legacy <dir>...    # workshop / bug-snapshot / bug-capture dirs

Output: <out>/<kind dir>/<id>/... (same tree as the device). Default out:
<Oracle checkout>/Roms/device-captures/<serial or 'local'>. Only artifacts whose files match their
manifest (size + sha256) are copied; nothing on the device or in the source folder is changed or deleted.
See docs/oracle_shared_conventions.md sections 3.5 and 6.
"""
from __future__ import annotations

import argparse
import json
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path
from typing import Iterable

from . import oracle_artifacts as oa

DEVICE_ROOT = "/storage/emulated/0/Android/data/ca.mesen.oos/files/Oracle"


def _kind_dir(kind: str) -> str:
    if kind in oa.DIR_KINDS:
        return oa.DIR_KINDS[kind]
    return oa.FLAT_KINDS[kind][0]


def import_tree(source: Path, out: Path) -> dict:
    """Copy every verified artifact under an artifact root into out. Existing ids are left alone."""
    result = {"copied": [], "skipped": [], "failed": []}
    for manifest in oa.list_artifacts(source):
        aid = manifest.get("id", "?")
        if "error" in manifest:
            result["failed"].append({"id": aid, "problems": [manifest["error"]]})
            continue
        problems = oa.verify(manifest)
        if problems:
            result["failed"].append({"id": aid, "problems": problems})
            continue
        kind = manifest["kind"]
        dest_parent = out / _kind_dir(kind)
        src_dir = Path(manifest["dir"])
        if kind in oa.DIR_KINDS:
            dest = dest_parent / aid
            if dest.exists():
                result["skipped"].append(aid)
                continue
            dest_parent.mkdir(parents=True, exist_ok=True)
            shutil.copytree(src_dir, dest)
        else:
            dest_json = dest_parent / f"{aid}.json"
            if dest_json.exists():
                result["skipped"].append(aid)
                continue
            dest_parent.mkdir(parents=True, exist_ok=True)
            for f in manifest["files"]:
                shutil.copy2(src_dir / f["name"], dest_parent / f["name"])
            shutil.copy2(src_dir / f"{aid}.json", dest_json)
        result["copied"].append(aid)
    return result


def convert_legacy(folders: Iterable[Path], out: Path) -> dict:
    """Write oos-artifact/1 copies of legacy artifact folders; the originals are not touched."""
    result = {"copied": [], "skipped": [], "failed": []}
    for folder in folders:
        try:
            m = oa.read_manifest(folder)
        except (oa.ArtifactError, json.JSONDecodeError, OSError) as exc:
            result["failed"].append({"id": Path(folder).name, "problems": [str(exc)]})
            continue
        if "legacy" not in m:
            result["skipped"].append(m["id"])
            continue
        problems = oa.verify(m)
        present = [f for f in m["files"] if (Path(m["dir"]) / f["name"]).is_file()]
        if m["kind"] not in oa.DIR_KINDS or not present or not m["rom"].get("sha1"):
            result["failed"].append({"id": m["id"], "problems": problems or ["no files or no ROM sha1"]})
            continue
        files = {f["name"]: Path(m["dir"]) / f["name"] for f in present if f["name"] != "manifest.json"}
        manifest_path = oa.write_artifact(
            out, m["kind"], title=m.get("title") or "legacy", files=files, rom=m["rom"],
            source={"app": "legacy", "version": m["source"].get("version"), "build": m["source"].get("build")},
            game=m.get("game") or None, note=m.get("note"), category=m.get("category"),
            when=m.get("created_at"), warnings=[f"converted from {m['legacy']['schema']} {m['id']}"] + problems,
            errors=["; ".join(problems)] if problems else [])
        doc = json.loads(manifest_path.read_text())
        doc["legacy"] = {"schema": m["legacy"]["schema"], "id": m["id"], "path": m["legacy"]["path"]}
        manifest_path.write_text(json.dumps(doc, indent=2) + "\n")
        result["copied"].append(manifest_path.parent.name)
    return result


def pull_device(serial: str, remote: str, into: Path) -> Path:
    """adb pull the device artifact root into a scratch folder and return the local root."""
    cmd = ["adb", "-s", serial, "pull", remote, str(into)]
    proc = subprocess.run(cmd, capture_output=True, text=True)
    if proc.returncode != 0:
        raise RuntimeError(f"{' '.join(cmd)} failed: {proc.stderr.strip() or proc.stdout.strip()}")
    local = into / Path(remote).name
    if not local.is_dir():
        raise RuntimeError(f"adb pull did not produce {local}")
    return local


def default_out(label: str) -> Path:
    from .paths import REPO_ROOT

    return Path(REPO_ROOT) / "Roms" / "device-captures" / label


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    src = ap.add_mutually_exclusive_group(required=True)
    src.add_argument("--serial", help="adb serial of the handheld")
    src.add_argument("--from-dir", type=Path, help="local artifact root to import")
    src.add_argument("--convert-legacy", type=Path, nargs="+", metavar="DIR", help="legacy artifact folders")
    ap.add_argument("--remote", default=DEVICE_ROOT, help=f"device artifact root (default {DEVICE_ROOT})")
    ap.add_argument("--out", type=Path, help="destination root (default <Oracle>/Roms/device-captures/<serial|local>)")
    ap.add_argument("--json", action="store_true")
    args = ap.parse_args(argv)

    out = args.out or default_out(args.serial or "local")
    if args.convert_legacy:
        result = convert_legacy(args.convert_legacy, out)
    elif args.from_dir:
        result = import_tree(args.from_dir, out)
    else:
        with tempfile.TemporaryDirectory(prefix="oos-collect-") as tmp:
            result = import_tree(pull_device(args.serial, args.remote, Path(tmp)), out)
    result["out"] = str(out)
    if args.json:
        print(json.dumps(result, indent=2))
    else:
        print(f"{len(result['copied'])} copied, {len(result['skipped'])} already present, "
              f"{len(result['failed'])} failed -> {out}")
        for f in result["failed"]:
            print(f"  FAILED {f['id']}: {'; '.join(f['problems'])}")
    return 1 if result["failed"] else 0


if __name__ == "__main__":
    sys.exit(main())
