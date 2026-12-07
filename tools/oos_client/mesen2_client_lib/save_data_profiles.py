"""Human-editable save-data profiles (item/flag loadouts).

Profiles are the in-place presets in Oracle `Data/debug/presets.json` (shared with the desktop and
Android frontends), plus any JSON files under `Docs/Debugging/Testing/save_data_profiles/` (a file
wins over a preset with the same id).

Format (version 1):
{
  "version": 1,
  "id": "zora_temple_debug",
  "label": "Zora Temple Debug",
  "description": "...",
  "items": { "flute": 4, "ocarina_song": 3 },
  "flags": { "Story_IntroComplete": true },
  "writes": [
    {"addr": "0x7E030F", "type": "u8", "value": 3, "memtype": "WRAM"}
  ]
}
"""

from __future__ import annotations

import json
from dataclasses import dataclass
from pathlib import Path
from typing import Any

from .constants import ITEMS, STORY_FLAGS, SAVEFILE_WRAM_SIZE, SAVEFILE_WRAM_START, OracleRAM
from .paths import PRESETS_PATH, SAVE_DATA_PROFILE_DIR
from . import oracle_data
from .item_profiles import GOLDSTAR_MIGRATED, item_address, decode_legacy_portalrod


SAVEFILE_WRAM_END = SAVEFILE_WRAM_START + SAVEFILE_WRAM_SIZE


@dataclass(frozen=True)
class SaveDataProfile:
    path: Path
    data: dict[str, Any]

    @property
    def profile_id(self) -> str:
        return str(self.data.get("id") or self.path.stem)

    @property
    def label(self) -> str:
        return str(self.data.get("label") or self.profile_id)

    @property
    def description(self) -> str:
        return str(self.data.get("description") or "")


@dataclass(frozen=True)
class ProfileExpectation:
    kind: str
    name: str
    addr: int
    size: int
    value: int | bool
    memtype: str | None = None
    mask: int | None = None
    persistent: bool = False
    encoding: str | None = None


def profile_dir() -> Path:
    return Path(SAVE_DATA_PROFILE_DIR)


def presets_path() -> Path:
    return Path(PRESETS_PATH)


def _preset_profiles() -> dict[str, SaveDataProfile]:
    """In-place presets from Data/debug/presets.json as profiles (id -> profile)."""
    path = presets_path()
    if not path.is_file():
        return {}
    presets = oracle_data.load_presets(path.parent)
    out: dict[str, SaveDataProfile] = {}
    for pid, preset in presets.items():
        if not preset.get("in_place"):
            continue
        out[pid] = SaveDataProfile(path=path, data={
            "version": 1, "id": pid, "label": preset.get("label") or pid,
            "description": preset.get("notes") or "", "preset_writes": preset.get("writes", []),
        })
    return out


def list_profiles() -> list[SaveDataProfile]:
    profiles: dict[str, SaveDataProfile] = {}
    try:
        profiles.update(_preset_profiles())
    except (oracle_data.OracleDataError, ValueError, OSError):
        pass
    root = profile_dir()
    if root.exists():
        for p in sorted(root.glob("*.json")):
            try:
                data = json.loads(p.read_text())
            except Exception:
                continue
            prof = SaveDataProfile(path=p, data=data)
            profiles[prof.profile_id] = prof
    return [profiles[k] for k in sorted(profiles)]


def load_profile(name_or_path: str) -> SaveDataProfile:
    p = Path(name_or_path)
    by_id = not p.suffix and "/" not in name_or_path and "\\" not in name_or_path
    if by_id:
        p = profile_dir() / f"{name_or_path}.json"
    p = p.expanduser()
    if not p.exists():
        if by_id:
            presets = _preset_profiles()
            if name_or_path in presets:
                return presets[name_or_path]
            all_presets = oracle_data.load_presets(presets_path().parent) if presets_path().is_file() else {}
            if name_or_path in all_presets:
                raise ValueError(f"Preset '{name_or_path}' is not in-place (it warps); apply it as a preset, not a profile")
        raise FileNotFoundError(f"Profile not found: {p} (and no in-place preset '{name_or_path}' in {presets_path()})")
    data = json.loads(p.read_text())
    return SaveDataProfile(path=p, data=data)


def _parse_int(value: Any) -> int:
    if isinstance(value, bool):
        return int(value)
    if isinstance(value, int):
        return value
    if isinstance(value, str):
        s = value.strip().lower()
        if s.startswith("0x"):
            return int(s, 16)
        if s.startswith("$"):
            return int(s[1:], 16)
        return int(s)
    raise ValueError(f"Invalid int value: {value!r}")


def _is_wram_memtype(memtype: str | None) -> bool:
    if memtype is None:
        return True
    return str(memtype).strip().upper() == "WRAM"


def is_persistent_save_address(addr: int, *, size: int = 1, memtype: str | None = None) -> bool:
    if not _is_wram_memtype(memtype):
        return False
    end_addr = addr + max(1, size) - 1
    return SAVEFILE_WRAM_START <= addr and end_addr < SAVEFILE_WRAM_END


def iter_profile_expectations(profile: SaveDataProfile, item_profile: str | None = None) -> list[ProfileExpectation]:
    """Parse profile data into normalized operations for apply/verify paths."""
    data = profile.data or {}
    expectations: list[ProfileExpectation] = []

    items = data.get("items") or {}
    if not isinstance(items, dict):
        raise ValueError("Profile 'items' must be a JSON object")
    for key, raw_value in items.items():
        if key not in ITEMS:
            raise ValueError(f"Unknown item in profile: {key}")
        addr = item_address(key, item_profile)
        size = 2 if key == "rupees" else 1
        value = _parse_int(raw_value)
        if key == "portalrod" and value not in (0, 1):
            raise ValueError("portalrod value must be 0 or 1")
        if key == "customrods" and value not in (0, 1, 2):
            raise ValueError("customrods value must be 0, 1, or 2")
        expectations.append(
            ProfileExpectation(
                kind="item",
                name=key,
                addr=addr,
                size=size,
                value=value,
                persistent=is_persistent_save_address(addr, size=size),
                encoding="legacy_portalrod" if key == "portalrod" and item_profile == "legacy" else None,
            )
        )

    if "goldstar_inventory_version" in items and "goldstar" not in items:
        raise ValueError("goldstar_inventory_version needs goldstar in the same profile")
    if "goldstar" in items and "goldstar_inventory_version" in items:
        if _parse_int(items["goldstar_inventory_version"]) != GOLDSTAR_MIGRATED:
            raise ValueError("goldstar needs goldstar_inventory_version 0xA5 in the same profile")
        # Write the version first so set_item("goldstar") sees a migrated save.
        expectations.sort(key=lambda op: op.name != "goldstar_inventory_version")

    if item_profile == "legacy" and "portalrod" in items and "customrods" in items:
        if decode_legacy_portalrod(_parse_int(items["customrods"])) != _parse_int(items["portalrod"]):
            raise ValueError("Legacy customrods and portalrod values conflict")

    flags = data.get("flags") or {}
    if not isinstance(flags, dict):
        raise ValueError("Profile 'flags' must be a JSON object")
    for key, raw_value in flags.items():
        if key not in STORY_FLAGS:
            raise ValueError(f"Unknown flag in profile: {key}")
        addr, _, mask_or_values = STORY_FLAGS[key]
        if isinstance(mask_or_values, int):
            value = bool(raw_value) if isinstance(raw_value, bool) else bool(_parse_int(raw_value))
            expectations.append(
                ProfileExpectation(
                    kind="flag_bit",
                    name=key,
                    addr=addr,
                    size=1,
                    value=value,
                    mask=mask_or_values,
                    persistent=is_persistent_save_address(addr),
                )
            )
        else:
            value = _parse_int(raw_value) & 0xFF
            expectations.append(
                ProfileExpectation(
                    kind="flag_byte",
                    name=key,
                    addr=addr,
                    size=1,
                    value=value,
                    persistent=is_persistent_save_address(addr),
                )
            )

    writes = data.get("writes") or []
    if writes:
        if not isinstance(writes, list):
            raise ValueError("Profile 'writes' must be a list")
        for write_entry in writes:
            if not isinstance(write_entry, dict):
                raise ValueError("Profile 'writes' entries must be objects")
            addr = _parse_int(write_entry.get("addr"))
            wtype = str(write_entry.get("type") or "u8").lower()
            memtype_raw = write_entry.get("memtype")
            memtype = str(memtype_raw).strip() if memtype_raw is not None else None
            memtype = memtype or None
            if wtype == "u16":
                value = _parse_int(write_entry.get("value")) & 0xFFFF
                size = 2
            else:
                value = _parse_int(write_entry.get("value")) & 0xFF
                size = 1
            expectations.append(
                ProfileExpectation(
                    kind="write",
                    name=f"0x{addr:06X}",
                    addr=addr,
                    size=size,
                    value=value,
                    memtype=memtype,
                    persistent=is_persistent_save_address(addr, size=size, memtype=memtype),
                )
            )

    for write_entry in data.get("preset_writes") or []:
        # Shared preset writes: exactly one op each (docs/oracle_shared_conventions.md §3.4).
        addr, op, operand, mode = oracle_data.validate_write(write_entry, allow_mode=True)
        if op == "value" and mode == "max":
            raise ValueError(f"0x{addr:06X}: preset mode 'max' needs the live value; apply it as a preset")
        persistent = is_persistent_save_address(addr)
        if op == "value" and mode == "set":
            expectations.append(ProfileExpectation(kind="write", name=f"0x{addr:06X}", addr=addr, size=1,
                                                   value=operand, persistent=persistent))
        else:
            on = op != "clear_bits"
            expectations.append(ProfileExpectation(kind="bits", name=f"0x{addr:06X}", addr=addr, size=1,
                                                   value=on, mask=operand, persistent=persistent))

    return expectations


def bits_match(raw: int, op: "ProfileExpectation") -> bool:
    mask = int(op.mask or 0)
    return (raw & mask) == (mask if op.value else 0)


def summarize_expectations(expectations: list[ProfileExpectation]) -> dict[str, int]:
    persistent = sum(1 for entry in expectations if entry.persistent)
    total = len(expectations)
    return {
        "total": total,
        "persistent": persistent,
        "volatile": total - persistent,
    }


def apply_profile(
    client,
    profile: SaveDataProfile,
    *,
    dry_run: bool = False,
    expectations: list[ProfileExpectation] | None = None,
) -> list[str]:
    """Apply a profile using high-level setters + optional raw writes.

    Returns a list of actions taken (for logging/printing).
    """
    actions: list[str] = []
    ops = expectations if expectations is not None else iter_profile_expectations(profile, getattr(client, "item_profile", None))
    # Check the whole operation list before the first write, even for dry runs.
    for op in ops:
        if op.kind == "item":
            expected_addr = item_address(op.name, getattr(client, "item_profile", None))
            if op.addr != expected_addr:
                raise ValueError(f"Item profile does not match expectation for {op.name}")
    names = {op.name for op in ops if op.kind == "item"}
    if "goldstar" in names and "goldstar_inventory_version" not in names:
        client.require_goldstar_migrated()

    # Snapshot every target first so a failed write can put the earlier ones back.
    snapshots: list[list[tuple[int, bytes, str | None]]] = []
    if not dry_run:
        for op in ops:
            op_snapshot = []
            for addr, size, memtype in _op_targets(op):
                data = _read_target(client, addr, size, memtype)
                if len(data) != size:
                    raise RuntimeError(f"Cannot read 0x{addr:06X} before writing; nothing was written")
                op_snapshot.append((addr, data, memtype))
            snapshots.append(op_snapshot)

    for index, op in enumerate(ops):
        try:
            _apply_op(client, op, dry_run, actions)
        except Exception as exc:
            if dry_run:
                raise
            failed = _restore_targets(client, [t for op_snapshot in snapshots[: index + 1] for t in op_snapshot])
            if failed:
                raise ProfileRollbackError(f"{exc}; rollback also failed at {', '.join(failed)}") from exc
            raise

    return actions


class ProfileRollbackError(RuntimeError):
    """A profile write failed and some earlier targets could not be restored."""


def _memtype_kwargs(memtype: str | None) -> dict[str, str]:
    return {"memtype": memtype} if memtype else {}


def _op_targets(op: ProfileExpectation) -> list[tuple[int, int, str | None]]:
    """Every address an operation's setter can write, not just op.addr."""
    targets = [(op.addr, op.size, op.memtype)]
    if op.kind == "item" and op.name == "boots":
        # set_item("boots") also sets the run bit in the ability byte.
        targets.append((OracleRAM.ABILITY_FLAGS, 1, None))
    return targets


def _read_target(client, addr: int, size: int, memtype: str | None) -> bytes:
    return bytes(client.bridge.read_block(addr, size, **_memtype_kwargs(memtype)))


def _restore_targets(client, snapshots: list[tuple[int, bytes, str | None]]) -> list[str]:
    """Write snapshots back newest first, past any failure; return the addresses that failed."""
    failed: list[str] = []
    for addr, data, memtype in reversed(snapshots):
        for offset, byte in enumerate(data):
            try:
                ok = client.bridge.write_memory(addr + offset, byte, **_memtype_kwargs(memtype))
            except Exception:
                ok = False
            if not ok:
                failed.append(f"0x{addr + offset:06X}")
    return failed


def _apply_op(client, op: ProfileExpectation, dry_run: bool, actions: list[str]) -> None:
    if op.kind == "item":
        value = int(op.value)
        actions.append(f"item:{op.name}={value}")
        if not dry_run and not client.set_item(op.name, value):
            raise RuntimeError(f"Failed to set item: {op.name}")
        return

    if op.kind == "flag_bit":
        value = bool(op.value)
        actions.append(f"flag:{op.name}={'1' if value else '0'}")
        if not dry_run and not client.set_flag(op.name, value):
            raise RuntimeError(f"Failed to set flag bit: {op.name}")
        return

    if op.kind == "flag_byte":
        value = int(op.value) & 0xFF
        actions.append(f"flag:{op.name}=0x{value:02X}")
        if not dry_run and not client.set_flag(op.name, value):
            raise RuntimeError(f"Failed to set flag byte: {op.name}")
        return

    if op.kind == "write":
        value = int(op.value)
        memtype = op.memtype
        mem_name = memtype or "default"
        if op.size == 2:
            actions.append(f"write16:{op.addr:06X}={value:04X}({mem_name})")
            if not dry_run and not client.bridge.write_memory16(op.addr, value, memtype=memtype):
                raise RuntimeError(f"Failed write16 at 0x{op.addr:06X}")
        else:
            actions.append(f"write8:{op.addr:06X}={value:02X}({mem_name})")
            if not dry_run and not client.bridge.write_memory(op.addr, value, memtype=memtype):
                raise RuntimeError(f"Failed write8 at 0x{op.addr:06X}")
        return

    if op.kind == "bits":
        mask = int(op.mask or 0)
        verb = "set_bits" if op.value else "clear_bits"
        actions.append(f"{verb}:{op.addr:06X}&{mask:02X}")
        if not dry_run:
            data = client.bridge.read_block(op.addr, 1)
            if len(data) != 1:
                raise RuntimeError(f"Failed read at 0x{op.addr:06X}")
            new = (data[0] | mask) if op.value else (data[0] & ~mask & 0xFF)
            if not client.bridge.write_memory(op.addr, new):
                raise RuntimeError(f"Failed write8 at 0x{op.addr:06X}")
        return

    raise ValueError(f"Unsupported profile operation kind: {op.kind}")
