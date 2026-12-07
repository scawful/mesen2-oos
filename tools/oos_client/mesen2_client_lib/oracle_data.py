"""Shared Oracle debug data: one data-directory rule, schema checks, save-field edits.

Implements docs/oracle_shared_conventions.md sections 3.1-3.4 for Python. The Android
(Inventory.java / SaveFields.java) and desktop (OracleSaveFields.cs) ports must agree with this
module on tests/fixtures/oracle/conventions_vectors.json.
"""
from __future__ import annotations

import json
import os
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any, Callable, Iterable, Mapping, Protocol

SCHEMAS = {
    "save_fields.json": "oracle-debug-save-fields/1",
    "checkpoints.json": "oracle-debug-checkpoints/1",
    "presets.json": "oracle-debug-presets/1",
    "warps.json": "oracle-debug-warps/1",
}
WRITE_OPS = ("value", "set_bits", "clear_bits")
PRESET_MODES = ("set", "max", "or")
SAVE_START = 0x7EF000
SAVE_SIZE = 0x500
CHECKSUM_TARGET = 0x5A5A
CHECKSUM_FIXUP = 0x4FE
ACTIVE_SLOT_VALUES = {0x0002: 1, 0x0004: 2, 0x0006: 3}


class OracleDataError(ValueError):
    """Shared data is missing, has an unknown schema, or breaks a convention."""


def hexint(value: Any) -> int:
    if isinstance(value, bool):
        raise OracleDataError(f"expected a number, got {value!r}")
    if isinstance(value, int):
        return value
    return int(str(value).strip().replace("$", ""), 16)


# ---------------------------------------------------------------- data directory (§3.2)

def debug_data_candidates(env: Mapping[str, str] | None = None, home: Path | None = None) -> list[Path]:
    env = os.environ if env is None else env
    out: list[Path] = []
    if env.get("OOS_DEBUG_DATA"):
        out.append(Path(env["OOS_DEBUG_DATA"]).expanduser())
    for name in ("OOS_ROOT", "ORACLE_OF_SECRETS_ROOT", "MESEN2_PROJECT_ROOT"):
        if env.get(name):
            out.append(Path(env[name]).expanduser() / "Data" / "debug")
    out.append((home or Path.home()) / "src" / "hobby" / "oracle-of-secrets" / "Data" / "debug")
    return out


def debug_data_dir(env: Mapping[str, str] | None = None, home: Path | None = None) -> Path:
    """First existing candidate: OOS_DEBUG_DATA, OOS_ROOT, ORACLE_OF_SECRETS_ROOT, MESEN2_PROJECT_ROOT, ~/src/hobby."""
    candidates = debug_data_candidates(env, home)
    for path in candidates:
        if path.is_dir():
            return path.resolve()
    raise OracleDataError("Oracle Data/debug not found; tried " + ", ".join(str(p) for p in candidates)
                          + ". Set OOS_DEBUG_DATA to the Data/debug folder.")


def load(name: str, directory: Path | None = None) -> dict:
    """Load one shared file and refuse an unknown schema."""
    path = (directory or debug_data_dir()) / name
    if not path.is_file():
        raise OracleDataError(f"{path} not found")
    doc = json.loads(path.read_text())
    expected = SCHEMAS.get(name)
    if expected and doc.get("schema") != expected:
        raise OracleDataError(f"{path}: schema {doc.get('schema')!r}, this build reads {expected!r}")
    return doc


# ---------------------------------------------------------------- writes (§3.4)

def validate_write(write: Mapping[str, Any], allow_mode: bool = False) -> tuple[int, str, int, str]:
    """Return (addr, op, operand, mode) or raise. Exactly one op; one-byte operand; WRAM address."""
    ops = [op for op in WRITE_OPS if op in write]
    if len(ops) != 1:
        raise OracleDataError(f"write {write.get('addr')}: needs exactly one of value/set_bits/clear_bits, has {ops or 'none'}")
    if "addr" not in write:
        raise OracleDataError("write has no addr")
    addr = hexint(write["addr"])
    if not 0x7E0000 <= addr <= 0x7FFFFF:
        raise OracleDataError(f"write 0x{addr:06X}: address outside WRAM $7E0000-$7FFFFF")
    operand = hexint(write[ops[0]])
    if not 0 <= operand <= 0xFF:
        raise OracleDataError(f"write 0x{addr:06X}: operand 0x{operand:X} is more than one byte")
    mode = write.get("mode", "set")
    if mode != "set" and (not allow_mode or mode not in PRESET_MODES):
        raise OracleDataError(f"write 0x{addr:06X}: mode {mode!r} not allowed")
    return addr, ops[0], operand, mode


def apply_write(current: int, write: Mapping[str, Any], allow_mode: bool = False) -> int:
    _addr, op, operand, mode = validate_write(write, allow_mode)
    if op == "set_bits":
        return (current | operand) & 0xFF
    if op == "clear_bits":
        return current & ~operand & 0xFF
    if mode == "max":
        return max(current, operand)
    if mode == "or":
        return (current | operand) & 0xFF
    return operand


def fold_writes(writes: Iterable[Mapping[str, Any]], read: Callable[[int], int],
                allow_mode: bool = False) -> dict[int, int]:
    """Fold writes in file order onto current bytes; returns {addr: final byte} in first-touch order."""
    out: dict[int, int] = {}
    for write in writes:
        addr = validate_write(write, allow_mode)[0]
        current = out[addr] if addr in out else read(addr) & 0xFF
        out[addr] = apply_write(current, write, allow_mode)
    return out


# ---------------------------------------------------------------- save block (§3.4 rule 4)

def active_slot(word: int) -> int | None:
    """$701FFE word -> save slot 1..3, or None: callers must then refuse to write SRAM."""
    return ACTIVE_SLOT_VALUES.get(word & 0xFFFF)


def checksum_fixup(block: bytes | bytearray) -> int:
    """Inverse word written at +$4FE so the 16-bit LE word sum of the block is $5A5A."""
    if len(block) < CHECKSUM_FIXUP:
        raise OracleDataError(f"save block is {len(block)} bytes, need at least 0x{CHECKSUM_FIXUP:X}")
    total = sum(block[i] | (block[i + 1] << 8) for i in range(0, CHECKSUM_FIXUP, 2)) & 0xFFFF
    return (CHECKSUM_TARGET - total) & 0xFFFF


# ---------------------------------------------------------------- save fields (§3.1)

class Memory(Protocol):
    def read_byte(self, addr: int) -> int: ...
    def write_byte(self, addr: int, value: int) -> None: ...


@dataclass
class DictMemory:
    """In-memory bytes for tests and dry runs; unset addresses read 0."""
    data: dict[int, int] = field(default_factory=dict)

    def read_byte(self, addr: int) -> int:
        return self.data.get(addr, 0)

    def write_byte(self, addr: int, value: int) -> None:
        self.data[addr] = value & 0xFF


@dataclass(frozen=True)
class SaveField:
    raw: Mapping[str, Any]

    @property
    def key(self) -> str: return self.raw["key"]
    @property
    def kind(self) -> str: return self.raw["kind"]
    @property
    def label(self) -> str: return self.raw["label"]
    @property
    def tab(self) -> str: return self.raw["tab"]
    @property
    def addr(self) -> int: return hexint(self.raw["addr"])
    @property
    def mask(self) -> int: return hexint(self.raw.get("mask", "0x00"))
    @property
    def max(self) -> int: return int(self.raw.get("max", 0xFF))
    @property
    def step(self) -> int: return int(self.raw.get("step", 1))
    @property
    def names(self) -> list[str] | None: return self.raw.get("names")
    @property
    def owned(self) -> bool: return bool(self.raw.get("owned"))
    @property
    def threshold(self) -> int: return int(self.raw.get("threshold", 0))
    @property
    def toggle_values(self) -> list[int] | None:
        t = self.raw.get("toggle")
        return [hexint(v) for v in t] if t else None


class SaveFields:
    def __init__(self, doc: Mapping[str, Any]):
        if doc.get("schema") != SCHEMAS["save_fields.json"]:
            raise OracleDataError(f"save_fields schema {doc.get('schema')!r}")
        self.doc = doc
        self.fields = [SaveField(f) for f in doc["fields"]]
        self.by_key = {f.key: f for f in self.fields}

    @classmethod
    def load(cls, directory: Path | None = None) -> "SaveFields":
        return cls(load("save_fields.json", directory))

    def __getitem__(self, key: str) -> SaveField:
        try:
            return self.by_key[key]
        except KeyError:
            raise OracleDataError(f"unknown save field {key!r}") from None

    def tab(self, tab: str) -> list[SaveField]:
        return [f for f in self.fields if f.tab == tab]

    # -- reading
    @staticmethod
    def read(f: SaveField, mem: Memory) -> int:
        if f.kind == "action":
            return 0
        lo = mem.read_byte(f.addr)
        if f.kind == "flag":
            return 1 if lo & f.mask else 0
        if f.kind == "song":
            return 1 if lo >= f.threshold else 0
        if f.kind == "word":
            return lo | (mem.read_byte(f.addr + 1) << 8)
        return lo

    @staticmethod
    def is_owned(f: SaveField, mem: Memory) -> bool:
        """Owned fields count only an exact $01 (the game checks == 1)."""
        return mem.read_byte(f.addr) == 1

    @staticmethod
    def text(f: SaveField, value: int) -> str:
        if f.kind in ("flag", "song"):
            return "ON" if value else "OFF"
        if f.kind == "bits":
            return f"${value:02X}"
        if f.toggle_values:
            return "ON" if value == f.toggle_values[-1] else ("OFF" if value == f.toggle_values[0] else f"Other ({value})")
        if f.names is not None:
            return f.names[value] if 0 <= value < len(f.names) else f"Other ({value})"
        if f.owned:
            return {0: "no", 1: "yes"}.get(value, f"Other ({value})")
        return str(value)

    # -- editing
    def edit(self, f: SaveField, mem: Memory, *, value: int | None = None, flag: bool | None = None,
             toggle: bool = False) -> int:
        """Apply one edit plus its companion writes. Returns the field's new value (read back)."""
        if f.kind == "action":
            raise OracleDataError(f"{f.key} is an action; frontends implement '{f.raw.get('action')}'")
        before = mem.read_byte(f.addr)
        if f.kind == "flag":
            on = (not (before & f.mask)) if flag is None else flag
            new = (before | f.mask) if on else (before & ~f.mask & 0xFF)
            mem.write_byte(f.addr, new)
            self._also(f, mem, "set" if on else "clear", new)
            return self.read(f, mem)
        if f.kind == "song":
            on = (before < f.threshold) if flag is None else flag
            mem.write_byte(f.addr, f.threshold if on else max(0, f.threshold - 1))
            self._also(f, mem, "set" if on else "clear", mem.read_byte(f.addr))
            return self.read(f, mem)
        if toggle:
            if f.toggle_values:
                lo, hi = f.toggle_values[0], f.toggle_values[-1]
                value = lo if before == hi else hi
            else:
                value = 0 if self.read(f, mem) else f.max
        if value is None:
            raise OracleDataError(f"{f.key}: edit needs value, flag or toggle")
        if f.toggle_values and value not in f.toggle_values:
            raise OracleDataError(f"{f.key}: value must be one of {f.toggle_values}")
        if not f.toggle_values:
            value = max(0, min(f.max, int(value)))
        if f.kind == "word":
            mem.write_byte(f.addr, value & 0xFF)
            mem.write_byte(f.addr + 1, (value >> 8) & 0xFF)
        else:
            mem.write_byte(f.addr, value)
        self._also(f, mem, "nonzero" if value else "zero", value)
        return self.read(f, mem)

    def _also(self, f: SaveField, mem: Memory, event: str, value: int) -> None:
        for also in f.raw.get("also", []):
            when = also["when"]
            if not (when == "always" or when == event):
                continue
            addr = hexint(also["addr"])
            op = also["op"]
            cur = mem.read_byte(addr)
            if op == "copy":
                mem.write_byte(addr, value & 0xFF)
                if f.kind == "word":
                    mem.write_byte(addr + 1, (value >> 8) & 0xFF)
            elif op == "raise":
                floor = hexint(also["value"])
                if cur < floor:
                    mem.write_byte(addr, floor)
            elif op == "set_bits":
                mem.write_byte(addr, cur | hexint(also["value"]))
            elif op == "clear_bits":
                mem.write_byte(addr, cur & ~hexint(also["value"]) & 0xFF)
            elif op == "value":
                if "if_equals" not in also or cur == hexint(also["if_equals"]):
                    mem.write_byte(addr, hexint(also["value"]))
            elif op == "lookup":
                table = also["table"]
                if 0 <= value < len(table):
                    mem.write_byte(addr, hexint(table[value]))
            else:
                raise OracleDataError(f"{f.key}: unknown also op {op!r}")


# ---------------------------------------------------------------- presets

def load_presets(directory: Path | None = None) -> dict[str, dict]:
    doc = load("presets.json", directory)
    return {p["id"]: p for p in doc.get("presets", [])}
