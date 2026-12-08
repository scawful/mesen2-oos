# Oracle shared conventions: handheld + desktop

Status: **approved 2026-12-07 (all recommended picks, D1–D6); implemented on branch
`claude/oracle-conventions-20261207`** in this repo and in oracle-of-secrets. Section 7 lists what
was built, how it is tested and what is still open. Sections 0–2 are the audit as written before the
change; their file:line references point at the pre-change code.

Scope: the Oracle of Secrets features that both the Android handheld (Retroid / RG353P) and the
desktop Mesen2-OOS app implement — warps, story checkpoints, presets and live save edits,
save states, screenshots/thumbnails/video, and bug captures.

---

## 0. Baseline: which code this proposal is about

This checkout (`cursor/rg353p-workshop-testing`, HEAD 7719b69b, 2026-09-16) is **not** the newest
Oracle line. The newest line is linear and contains this checkout:

```
7719b69b  this checkout (Sep 16)
  -> github/master 2db0eb18 (Nov 5, +39)
  -> codex/retroid-act-practice-20261202 325d76b1 (Dec 2, +49; handheld 0.1.57)
```

On that line the legacy Workshop (`WorkshopArtifacts*.java`, `oos-workshop-artifact-v1`) was removed
(27942ca8, Android 0.1.47) and replaced by `CheckpointData`/`PresetData`/`Inventory`/`Progression`/
`SaveStateSlots`/`MediaCapture`/`OracleUi.kt`. The desktop gained `OracleCheats.cs`,
`OracleDebugActions.cs`, `OraclePlayCatalog.cs`, `OraclePlayJump.cs`, `OracleToolsPaneView`, and
`tools/oracle_cheats/`. The untracked `OracleKit*.java` and the uncommitted
`OracleToolsWindow`/`OracleDebugPanelViewModel` work in this checkout sit on the Sep 16 base and
overlap files that changed heavily since (`OracleDebugPanelViewModel.cs` ±914 lines,
`OraclePanelBridge.cs` ±459, `MainWindow.axaml.cs` ±246, `SocketServer.cpp` ±1166).

**The audit and proposal target the newest line.** References are relative to:

| Prefix | Location |
|---|---|
| `N:` | `codex/retroid-act-practice-20261202` (worktree `../mesen2-oos-worktrees/retroid-act-practice-20261202`) |
| `A:` | `N:Android/app/src/main/java/ca/mesen/oos/` |
| `H:` | this checkout (Sep 16 base + uncommitted work) |
| `O:` | `~/src/hobby/oracle-of-secrets` |
| `D:` | `~/src/hobby/oos-rg353p` (device scripts moved out of Oracle on 2026-10-06) |

---

## 1. What is already shared (keep)

- `O:Data/debug/` is the de facto source of truth for jump data:
  `warps.json` (`oracle-debug-warps/1`, 80 entrances, 36 areas),
  `checkpoints.json` (`oracle-debug-checkpoints/1`, 41 checkpoints + 20 todo),
  `save_state_library.json` (`version: 1`, 56 entries, 2 sets), plus macro files.
- Android packages byte-identical copies via Gradle `syncOracleData` (`N:Android/app/build.gradle:114-127`).
- Desktop reads them live (`N:UI/Utilities/OracleCheats.cs:390-414`, `N:UI/Utilities/OraclePlayCatalog.cs:204-226`).
  Python reads them via `N:tools/oos_client/mesen2_client_lib/oracle_cheats.py:64-95`.
- Both sides run on the same native core and socket (port 27015 on Android, `adb forward`), so the
  `.mss` format, `SAVESTATE`/`LOADSTATE`/`SCREENSHOT`/`ROMINFO` and the `.label` sidecar are already common.
- In-play feedback already shares a schema: `yaze.review_board_feedback.v2` + `oos.play_feedback.v1`,
  with `play.source` = `mesen-desktop` / `mesen-android` (`N:UI/Utilities/PlaySession.cs:31-36`, `A:PlaySession.java:25-26`).
- Crystal bits (D1 `$02`, D6 `$01`), 8 HP per heart, and the 16-bit inverse checksum
  (`$5A5A − Σ LE words`, fix-up at `+$4FE`, mirror at `+$F00`) agree everywhere audited.

---

## 2. Divergences found, by feature

### 2.1 Warps

| Aspect | Android 0.1.57 | Desktop engine A (tools pane) | Desktop engine B (Capture page "Shared jumps") | Python client |
|---|---|---|---|---|
| Data | `warps.json` asset | `Data/debug/warps.json` via `AgentLauncher` root | `Data/debug` via `OOS_DEBUG_DATA` | `Data/debug` via `OOS_ROOT` |
| Root env vars | build-time copy | `MESEN2_PROJECT_ROOT` first (`AgentLauncher.cs:104-131`) | `OOS_DEBUG_DATA` first; ignores `MESEN2_PROJECT_ROOT` (`OraclePlayCatalog.cs:204-216`) | `OOS_ROOT`, `ORACLE_OF_SECRETS_ROOT`; default `parents[4]` is wrong from a worktree (`paths.py:8-12`) |
| Schema check | none | none | rejects unknown, accepts missing (`OraclePlayCatalog.cs:84-91`) | none |
| Destination room/area | JSON | **re-derived from loaded ROM** tables `$02C813`, `$02DD8A`, `$1BB96F` (`OracleCheats.cs:633-660`) | JSON | ROM (+ hole table `$1BB800`, `oracle_cheats.py:322-329`) |
| House entrance | `exit == "cache"` (`A:CheckpointData.java:120`) | room in `$0100-$017F` except `$0104` (`OracleCheats.cs:643`) | unsupported (`OraclePlayCatalog.cs:241-245`) | — |
| Method | door / reload / area-via-prime (`A:Progression.java:297-335`) | door / reload / area-via-prime (`OracleCheats.cs:695-720`) | reload only, no prime | door / reload / area |
| Wait + verify | 15 s / 300 ms settle; modules, room/area, `$7EF3C5`, `$7EF37A` | same | **none** (`OraclePlayJump.cs:39-48`) | modules, room, area, `$7EF3C5`, `$7EF37A` |
| World switch | writes `$7EF3CA`/`$7E0FFF`, **no SRAM sync** (`A:Progression.java:379-386`) | same writes (`OracleCheats.cs:662-671`) | from JSON `area` | same writes |

Further warp tables that disagree with `warps.json`:
- ROM debug console presets (`O:Menu/menu_debug.asm:1714-1756`, 20 rows). Area `$29`, `$5A` and every `$80+` area are absent from `warps.json`; `H:OracleKit.java:235-256` copies this table.
- Python `WARP_LOCATIONS` (`H:tools/oos_client/mesen2_client_lib/constants.py:459-492`): 7 of 8 dungeon areas differ from `warps.json` (e.g. `d1` `0x0C` vs `0x10`). It drives the old `$7FF3C4` mailbox, which is only assembled with `!ENABLE_DEBUG_TOOLS = 1` (default 0).
- Area-name tables `OverworldAreas` (`H:UI/Utilities/OraclePanelBridge.cs:163-175`) and `OVERWORLD_AREAS` (`constants.py:870-929`) disagree with `warps.json` names (e.g. `$23` Ranch vs Wayward Village).
- `checkpoints.json` targets entrance `$29`, `$43` and area `$50`, none of which are in `warps.json`; Android silently drops `abyss-owl` (`A:CheckpointData.java:157-161`).
- `O:Data/debug/README.md` says 38 areas / 15 checkpoints; the files hold 36 / 41.

### 2.2 Story checkpoints (`checkpoints.json`)

| Rule | Android | Desktop A | Desktop B | Python |
|---|---|---|---|---|
| Op precedence | value / set / clear, one per write (`A:CheckpointData.java:259-270`) | **set_bits > clear_bits > value; no op ⇒ write 0** (`OracleCheats.cs:459`) | value > set > clear; no op ⇒ warn | value > set > clear; no op ⇒ raise |
| Unknown `after` | throw | silently truncate (`OracleCheats.cs:520-526`) | warn + drop | raise |
| `location.room` (fall) | **ignored** ⇒ `d8-sky-boss-room` always fails verify | used (`OracleCheats.cs:592-604`) | ignored | ignored |
| Active save slot (`$701FFE`) | 2/4/6 ⇒ /2, else 1 (`A:Progression.java:190-195`) | confirm text uses 2/4/6 rule, **write uses `OraclePanelBridge.ResolveActiveSaveSlot`, raw 1 ⇒ slot 2** (`OraclePanelBridge.cs:887-900`) | 2/4/6 rule | 2/4/6 rule |
| Pause during apply | yes (checkpoints); **no** for in-place presets (`A:Progression.java:173-188`) | yes | no (sequential RMW) | yes |
| Missing `beat` | prints "0 · …" (`A:Progression.java:63-65`) | — | — | — |

The tools pane also hard-codes "replaces save slot 1" (`N:UI/Views/OracleToolsPaneView.axaml:139`).

### 2.3 Presets, profiles and cheats (live save edits)

Field tables exist in **seven** places, none generated from `O:Core/sram.asm`:

| Table | Location |
|---|---|
| Android inventory rows | `A:Inventory.java:66-633` |
| Android checkpoint-side constants | `A:Progression.java:80-113`, `A:TestingTools.java:70-93` |
| Desktop tools pane | `N:UI/Utilities/OracleCheats.cs:35-250` |
| Desktop save-data editor | `N:UI/Utilities/OraclePanelBridge.cs:207-353` |
| Python registry | `N:tools/oos_client/mesen2_client_lib/constants.py:273-452` |
| Python bridge presets | `N:tools/oracle_panel_bridge.py:36-222` |
| Legacy handheld kit (untracked here) | `H:Android/.../OracleKit.java:144-232` |

Preset definitions exist in five places: `N:Android/app/src/main/assets/oracle/presets.json`
(`oracle-debug-presets/1`, 10 presets, **not** synced from Oracle — `build.gradle:123`), the Android
"Max items & gear" kit (`A:Inventory.java:781-838`), C# `OraclePanelBridge.Presets`
(`OraclePanelBridge.cs:391-499`), Python `oracle_panel_bridge.py` presets, and save-data profiles.
The three profiles the macros use (`all_items_no_progress`, `soaring_debug`, `zora_temple_debug`) now
exist only in the AFS archive (`repo-slim-2026-10-06/.../Docs/Debugging/Testing/save_data_profiles`),
so `apply_profile` fails on both desktop (`OracleDebugActions.cs:643-654`) and Python (`paths.py:27`).

Value disagreements (each row = same address, different meaning or range):

| Address | Disagreement | Where |
|---|---|---|
| `$7EF359` Sword | 4 = "Lv4 Master" vs 2 = Master / 4 = Golden vs `sram.asm:354` 2 = Meadow / 4 = Master | `OracleCheats.cs:36`; `OraclePanelBridge.cs:241`; `A:Inventory.java:379`; `constants.py:351` |
| `$7EF3B1` Song of Soaring toggle | sets `$04` only (no Active `$80`, no `$7EF3B2=$A5`) vs full grant (mask + `$80` + saved/current song 3 + sky token + owl `$08` + bird spot) | `OracleCheats.cs:166`; `OraclePanelBridge.cs:303` vs `H:OraclePanelBridge.cs:662-703`, `H:OracleKit.java:343-381` |
| Song 6 | "Epona" vs "Stone" | `OraclePanelBridge.cs:253`; `constants.py:324`; `O:Items/ocarina.asm:11` vs `:28` |
| `$7EF3C5` = 2 | "Sent to Abyss" vs "Kydrog Complete" | `OracleCheats.cs:109`; `OraclePanelBridge.cs:347`; `sram.asm:74` (both, in comment) |
| `$7EF3D6` bit `$10` | "Elder met" vs "Master Sword" | `OracleCheats.cs:121`; `OraclePanelBridge.cs:266` |
| `$7EF3D4`/`$7EF301`/`$7EF302` | bit `$01` (C#, shadows full-byte branch ⇒ `clear_progress` leaves Maku Seed `$02`) vs whole byte (Python) | `OraclePanelBridge.cs:801-812`; `constants.py:411-413` |
| `$7EF34D` Roc's Feather | max 1 (row, Max kit) vs 0..2 Cape (live grid) ⇒ Max kit downgrades Cape | `A:Inventory.java:348,785`; `A:OracleUi.kt:1868-1871` |
| `$7EF395` Deku Sticks | 30 / 10 / 20 / `0x1E` / 5 depending on table | `A:Inventory.java:422,794`; `A:TestingTools.java:154`; `presets.json` |
| `$7EF35C-F` Bottles | 0,2-8 vs 0-10 (incl. 1 Mushroom, 9 Bean, 10 Milk) | `OracleCheats.cs:72`; `constants.py:318-321` |
| `hearts` key | containers 3-20 (C#) vs HP 24-160 (Python) | `OraclePanelBridge.cs:406-416`; `constants.py` |
| Boots off | leaves Ability `$04` (Cheats) vs clears it (Bridge, Python) | `OracleCheats.cs:282`; `OraclePanelBridge.cs:743-746` |
| Owned toggles | checked when ≠ 0, but the game counts only exactly `$01` | `OracleCheatsViewModel.cs:71`; `OracleCheats.cs:90` |
| Value outside a choice list | editor selects choice 0 and Apply writes 0 | `OracleSaveDataEditorViewModel.cs:52-59` |

Naming drift: `$7EF34C` is `Ocarina` (checkpoints.json) vs `Flute` (presets.json, Java);
`OOSPROG`/`OOSPROG2` vs `StoryProgress`/`StoryProgress2`.

### 2.4 Save states and the library

| Aspect | Android 0.1.57 | Desktop | Python | Oracle tooling |
|---|---|---|---|---|
| Slot files | `files/SaveStates/<rom>_<n>.mss`, 10 slots + auto 11 (`A:SaveStateSlots.java:17-28`) | `<SaveStateFolder>/<rom>[_<patch>]_<n>.mss`, 20 slots (`SaveStateSlotHelper.cs:10-71`) | — | — |
| Label | reads `.label`, never writes it | reads/writes `.label` | `SAVESTATE_LABEL` | — |
| Build sidecar | `.build` = `"b61"` from `<rom>.build.json` / in-ROM tag (`A:RomLibrary.java:173-235`) | none | none | — |
| Library manifest | reads `save_state_library.json`; states under `<ext>/OracleLibrary/` (none shipped) | `Data/debug/save_state_library.json`, root `Roms/SaveStates/library` (`OracleStateLibrary.cs:50-111`) | same manifest | same |
| Library naming | — | `oos_<unix>_<label>.mss`, id `<unix>_<label>` | same (no trim) | — |
| Compat check | build-ID string compare (`A:SaveStateSlots.java:118-139`) | **none** | `mesen_state_meta/v1` sidecar: `rom_sha1` vs `ROMINFO`, `state_sha1` (`cli.py:42-99`) | `savestate_guard.py` (`<state>.sha256.json`), `state_library.py` (`rom_sha256`) |
| Hash in manifest | `md5` ignored | writes `md5` | writes `md5` | 3 of 56 entries carry a ROM hash |
| Delete | removes `.mss/.label/.build` | hard delete, no confirmation (`StateLibraryWindow.axaml:22`) | — | — |

Four compatibility schemes coexist: build ID (Android), sha1+crc32+APK sha256 (legacy Workshop,
`H:WorkshopArtifacts.java:232-247`), `mesen_state_meta/v1` rom_sha1 (z3ed/Python), and
`rom_sha256` (`O:Scripts/QA/state_library.py`, `savestate_guard.py`).

### 2.5 Screenshots, thumbnails, video

| Aspect | Android | Desktop | Python / Oracle |
|---|---|---|---|
| Screenshot | `<ext>/Captures/Screenshots/<slug>_yyyyMMdd_HHmmss[_n].png`, native frame (`A:MediaCapture.java:103-185`) | F12: `<ScreenshotFolder>/<rom>_NNN.png`, filtered output size (`BaseVideoFilter.cpp:211-239`) | `shot_<stamp>.png` in `O:Roms/SaveStates/bug_captures` |
| State thumbnail | embedded `.mss` preview (`MesenNative.statePreviewPng`) | library capture writes `oos_<id>.png` beside `.mss` (`OracleDebugActions.cs:397-414`); window doesn't show it | `O:Scripts/QA/library_previews.py` → `~/Library/Application Support/Mesen2/LibraryPreviews/<sha1(rom)[:16]>.png` |
| Preview assets | `assets/oracle/previews/*.png`, 256×224, committed only in mesen2-oos | — | — |
| Video | MP4 H.264 4 Mbps + AAC 128 kbps; replay ring 20 s (`Mp4VideoRecorder.cpp:26-62`) | AVI (ZMBV) / GIF / WAV via `RECORD` | — |
| Sidecar metadata | none | `metadata.screenshot` in library entry | — |

### 2.6 Bug captures and other artifacts

| Artifact | Schema | Producer | Layout |
|---|---|---|---|
| Android bug snapshot | `oos-bug-snapshot-v1`, camelCase keys | `A:MediaCapture.java:205-362` | `<ext>/Captures/BugReports/bug_<slug>_<ts>/{screenshot.png,state.mss,replay.mp4,report.json}` |
| Desktop/Python bug capture | `mesen2-oos.bug-capture.v1`, snake_case | `tools/oos_client/.../capture.py:20-147` | `<out>/bug-YYYYmmdd-HHMMSS-<rand>/{manifest.json,screenshot.png}` (no state) |
| Freeze guard / agent snapshot | none | `cli.py:759-767`, `:1345-1366` | `O:Roms/SaveStates/bug_captures/{state,shot}_<stamp>.*` |
| Desktop "Capture state + screenshot" | — | gateway action `capture_state` | **broken**: gateway script was deleted in `O:` ce1efb5e3 |
| Legacy Workshop checkpoint/issue | `oos-workshop-artifact-v1` | `H:WorkshopArtifacts.java` (removed on `N:`) | `files/Workshop/{checkpoints,issues}/<ts>-<kind>-<sha1[:8]>-<uuid>/` |
| Collected Workshop | `oos-workshop-collection-v1` | `D:oos_workshop_collect.py` | `O:Roms/device-workshop/workshop-<rand>/` |
| Study session | `oos-study-session-v1` | `A:StudySessionRecorder.java` | `<ext>/Captures/Sessions/<ts>_<slug>/` |
| Telemetry | `oos-telemetry-v1` | `tools/oos_client/oos_telemetry.py` | `O:Roms/telemetry/<source>/<date>/<id>/` |
| Status manifest | none (`workshop.json`) | `A:StatusManifest.java` | `files/workshop.json` + `<ext>/workshop.json` |
| In-play feedback | `yaze.review_board_feedback.v2` | both (already shared) | desktop: review boards dir; Android: `<ext>/Captures/BugReports/in-play/` |

Schema-string styles in use: `name/1`, `name-v1`, `name.v1`, `version: 1`, `schema_version: 1`.

---

## 3. Proposed conventions

### 3.1 One home for shared definitions — **`O:Data/debug/`** (decision D2)

All definitions that describe the *game* live in the Oracle repo, next to the ASM they describe,
and both frontends read them. All conventions that describe *artifacts the emulator writes*
live in this repo (`docs/` + JSON Schema files under `schemas/oracle/`).

| File | Status | Contents |
|---|---|---|
| `Data/debug/warps.json` | keep (`oracle-debug-warps/1`) | entrances + areas; add the debug-console presets that are missing (or mark them `todo`) |
| `Data/debug/checkpoints.json` | keep (`oracle-debug-checkpoints/1`; no bump, because `OraclePlayCatalog` refuses unknown schemas) | exactly one op per write, enforced by every loader and by `check_debug_data.py`; `beat` optional and displayed as "—" when absent |
| `Data/debug/presets.json` | **move from Android assets** (`oracle-debug-presets/1`) | FULL + milestone kits; absorbs C#/Python presets, the Android Max kit, and the three archived profiles |
| `Data/debug/save_fields.json` | **new** (`oracle-debug-save-fields/1`) | every editable field: `key`, `symbol` (sram.asm name), `addr`, `kind`, values/bits/labels, `max`, `step`, `group`, `also` (side-effect writes) |
| `Data/debug/save_state_library.json` | keep (`version: 1` → add `schema: "oracle-debug-state-library/1"`) | add `rom_sha1` per entry; `md5` stays as file identity |

`save_fields.json` as built (abridged, `…` = elided; the file documents its own `kinds` and `also_ops`):

```jsonc
{
  "schema": "oracle-debug-save-fields/1",
  "save_block": { "wram": "0x7EF000", "size": "0x500", "checksum_target": "0x5A5A",
                  "checksum_fixup": "0x4FE", "active_slot_word": "0x701FFE",
                  "active_slot_values": { "0x0002": 1, "0x0004": 2, "0x0006": 3 },
                  "slot_main": ["0x700000", "0x700500", "0x700A00"], "mirror_offset": "0xF00" },
  "tabs": [ … items, songs, dungeons, story … ],
  "fields": [
    { "key": "rupees", "tab": "items", "kind": "word", "addr": "0x7EF360", "symbol": "Rupees",
      "max": 999, "step": 50, "also": [{ "when": "always", "addr": "0x7EF362", "op": "copy" }] },
    { "key": "song_bits_soaring", "tab": "songs", "kind": "flag", "addr": "0x7EF3B1", "symbol": "SongBits",
      "mask": "0x04", "also": [
        { "when": "set", "addr": "0x7EF3B1", "op": "set_bits", "value": "0x80" },
        { "when": "set", "addr": "0x7EF3B2", "op": "value", "value": "0xA5" },
        { "when": "set", "addr": "0x7EF412", "op": "raise", "value": "0x01" },
        { "when": "clear", "addr": "0x7EF3B2", "op": "value", "value": "0x00", "if_equals": "0xA5" } ] },
    { "key": "lamp", "tab": "items", "kind": "value", "addr": "0x7EF34A", "symbol": "Lamp", "max": 1, "owned": true },
    …
  ]
}
```

Kinds: `value` (byte, clamped to `max`, optional `names`/`toggle`/`owned`), `word` (16-bit LE), `bits`
(raw byte shown as hex), `flag` (one `mask`), `song` (on when the byte ≥ `threshold`), `action`
(frontend-implemented button). `also` ops: `copy`, `raise`, `set_bits`, `clear_bits`, `value`
(optional `if_equals`), `lookup` (`table[value]`); `when`: `always`, `nonzero`, `set`, `clear`.

Rules:
1. `key` is snake_case and stable; `label` is display text; `symbol` must resolve in `Core/sram.asm`
   (254 `Name = $7EFxxx` lines + `!Bit = $xx` constants are machine-parseable). A validator in the
   Oracle repo fails the build when a `symbol`/`addr` pair drifts.
2. Owned items: `"owned": true` on a `value` field (max 1) writes exactly `$01`/`$00` and reads as owned
   only when `== $01`; any other byte shows as "Other (n)".
3. Choice fields keep unknown values: UIs show "Other (n)" (n in decimal, e.g. "Other (9)") and never
   write unless the user picks.
4. Side effects live in data (`also`, gated by `when`), not in per-frontend code. This covers
   Boots → Ability `$04`, Goldstar → Hookshot ≥ 1 + version `$A5`, Portal Rod → CustomRods ≥ 2,
   Soaring → Active + sky token + owl `$08` + bird spot, hearts → current + refill.
5. Frontends keep only UI layout (grouping/order) in code. The Android `Inventory` rows, C#
   `OracleCheats`/`OraclePanelBridge` tables and Python `ITEMS`/`STORY_FLAGS` are generated from or
   replaced by `save_fields.json`.

Distribution: Android extends `syncOracleData` to `presets.json` and `save_fields.json` (and
`previews/`, if moved). Desktop resolves **one** data directory with one rule (§3.2).

### 3.2 One data-directory rule

`OOS_DEBUG_DATA` (the `Data/debug` folder) → `OOS_ROOT/Data/debug` → `ORACLE_OF_SECRETS_ROOT/Data/debug`
→ `MESEN2_PROJECT_ROOT/Data/debug` → `~/src/hobby/oracle-of-secrets/Data/debug`.
Used by `OracleCheats.cs`, `OraclePlayCatalog.cs`, `oracle_cheats.py`, `paths.py`, `oracle_panel_bridge.py`.
Every loader checks `schema` and refuses an unknown major version with a clear message.

### 3.3 Warps — one engine contract

- **Data:** `warps.json` is the only list. The debug-console preset table in `menu_debug.asm` stays in
  ASM (it runs in-ROM) but each row must appear in `warps.json`; the Oracle validator checks that.
  `WARP_LOCATIONS`, `OverworldAreas`/`OVERWORLD_AREAS` and `OracleKit.WARPS` are deleted.
- **Identity:** entrance `"0x26"`, area `"0x40"`; display ids `entrance:26` / `area:40` (Android's form).
- **Execution:** the door / reload / area-via-prime / fall-to-room write sets in `O:Data/debug/README.md`
  are the spec (Android `Progression.java:276-289` and desktop `OracleCheats.cs:729-787` already match).
  House handling uses `exit == "cache"` from the JSON, not a room-range heuristic.
- **Preconditions + verify:** module `$07/$09/$0B` sub 0, follower ≠ `$02`; wait ≤ 15 s with 300 ms
  settle; verify modules, room/area, `$7EF3C5`, `$7EF37A`.
- **World switch** syncs SRAM (fixes `A:Progression.java:383`).
- Desktop engine B (`OraclePlayJump`) becomes a thin caller of engine A.
- A shared fixture `tests/fixtures/oracle/jump_vectors.json` lists (target, start module/indoors/world) →
  expected ordered writes; the Java, C# (`tools/oracle_play_test`) and Python tests all run it.

### 3.4 Checkpoints and presets — one apply contract

1. Exactly one of `value` / `set_bits` / `clear_bits` per write, else the file is rejected at load.
2. Unknown `after` ⇒ reject the checkpoint with a visible warning (no silent truncation).
3. Fold the chain onto current bytes, **pause**, write, sync SRAM, resume — for checkpoints *and* in-place presets.
4. Active slot: word at `$701FFE` must be 2/4/6 → slot 1/2/3. **Any other value ⇒ refuse to write SRAM**
   and say why (instead of guessing slot 1 or raw+1). UI text names the actual slot.
5. `location` supports `entrance`, `area` and `room` (fall); all frontends honour `room`.
6. Presets add `mode` per write: `set` (default), `max` (keep larger), `or`; replaces the hard-coded
   "preserve" logic in `OraclePanelBridge.cs:693-739` and `oracle_panel_bridge.py:431-446`.

### 3.5 Artifacts — one layout, one manifest (decisions D3, D4)

**Layout** (same relative tree on both sides):

```
<artifact root>/
  states/<id>/        state.mss, thumb.png, manifest.json       (user checkpoints / library captures)
  bugs/<id>/          state.mss, screenshot.png, replay.mp4?, manifest.json
  screenshots/        <id>.png  (+ optional <id>.json)
  videos/             <id>.mp4  (+ optional <id>.json)
  sessions/<id>/      study-session tree as today + manifest.json
  feedback/in-play/feedback-in-play.json   (existing v2 schema, unchanged)
```

- Android root: `getExternalFilesDir(null)/Oracle/` (`/storage/emulated/0/Android/data/ca.mesen.oos/files/Oracle`),
  collectable with `adb pull`, no `run-as` needed.
- Desktop root: `~/Library/Application Support/Mesen2/Oracle/` (Mesen home on other OSes), override `OOS_ARTIFACT_ROOT`.
- Collected device artifacts land in `O:Roms/device-captures/<serial>/<same tree>` (replaces `Roms/device-workshop`).
- Curated library states stay in `O:Roms/SaveStates/library` + `save_state_library.json`; "promote to library"
  copies `states/<id>/` there and appends an entry.
- Slot states (`<rom>_<n>.mss` + `.label`) stay where the core puts them; Android also writes `.label`.

**Id:** `<yyyyMMdd'T'HHmmss'Z'>-<kind>-<slug>` (UTC, slug `[a-z0-9-]{0,40}`, suffix `-2`, `-3` on collision).
Sortable, readable, no UUID.

**Manifest** `manifest.json`, schema `oos-artifact/1`, snake_case:

```jsonc
{
  "schema": "oos-artifact/1",
  "id": "20261207T221530Z-state-d4-boss-door",
  "kind": "state",                    // state | bug | screenshot | video | session
  "status": "complete",               // complete | partial
  "created_at": "2026-12-07T22:15:30.123Z",
  "title": "D4 boss door", "note": null, "category": null,   // category for bugs
  "tags": [],
  "source": { "app": "mesen-android", "version": "0.1.58", "build": "1972", "device": "rg353p" },
  "rom": { "filename": "oos168x.sfc", "sha1": "…", "crc32": "…", "build": "b72" },
  "game": { "module": 7, "submodule": 0, "indoors": true, "room": 136, "area": 0,
            "link_x": 4216, "link_y": 4625, "game_state": 2, "crystals": 0, "pendants": 0,
            "location": "Goron Mines room $088" },
  "files": [ { "name": "state.mss", "role": "state", "size": 100858, "sha256": "…" },
             { "name": "thumb.png", "role": "thumbnail", "size": 4210, "sha256": "…" } ],
  "warnings": [], "errors": []
}
```

**Thumbnails/screenshots:** PNG, native SNES frame **256×224** (or 256×239/512×448 when the core
reports it), unfiltered. `thumb.png` beside every state, also embedded in the `.mss` as today.
The F12 filtered screenshot stays as is (it is a user picture, not an artifact).

**Compatibility check (one rule):** a state restores only when `rom.sha1` matches `ROMINFO.sha1`.
On mismatch, show `rom.build` vs the loaded build and allow "load anyway" only behind an explicit
second confirmation. The APK-hash rule from the legacy Workshop is dropped (it blocked restores after
every APK update). `md5` stays in `save_state_library.json` as file identity, not as a compat key.

**Video:** MP4 (H.264 + AAC) on both sides for clips/replays; desktop adds an MP4 path when it gains one
(AVI stays for ZMBV lossless capture).

### 3.6 Naming and schema strings

- Schema ids: `<family>/<major>` (`oracle-debug-warps/1`, `oos-artifact/1`). Existing `-v1`/`.v1` ids are
  read as aliases and never written again (except the shared review-board feedback schema, owned by yaze).
- JSON keys: snake_case everywhere (Android's camelCase `report.json` becomes an alias on read).
- Addresses in JSON: strings `"0x7EF3B1"`; bytes `"0x04"`.
- Canonical names come from `sram.asm` symbols; the conflicts listed in §2.3 need a canon call (D5).

---

## 4. Decisions (approved 2026-12-07: recommended pick for each)

Recommended pick first.

| # | Decision | Options |
|---|---|---|
| D1 | Implementation baseline | **(a)** `codex/retroid-act-practice-20261202` (newest; has both apps' current code) · (b) this checkout (Sep 16 base; would redo work that already exists on N) · (c) `github/master` (desktop only, no 0.1.57 handheld) |
| D2 | Home of shared game definitions | **(a)** `O:Data/debug/` (already used; Gradle sync exists) · (b) a `data/oracle/` folder in mesen2-oos (frontend-owned, but drifts from ASM) · (c) generate everything from `sram.asm` annotations (most robust, larger ASM edit) |
| D3 | Artifact root folders | **(a)** Android `<ext>/Oracle/`, desktop `~/Library/Application Support/Mesen2/Oracle/` · (b) put desktop artifacts in `O:Roms/Captures/` (next to library; mixes runtime output into the game repo) · (c) keep Android `Captures/` names, map on collect only |
| D4 | Manifest field style and compat key | **(a)** snake_case, `oos-artifact/1`, `rom.sha1` gate + build shown · (b) camelCase (matches Android `report.json`) · (c) gate on `rom.build` only (survives rebuilds of the same build number, but misses real changes) |
| D5 | Canon labels for conflicting values | Sword 2/4 (Meadow/Master vs Master/Golden), song 6 (Epona vs Stone), GameState 2, OOSPROG `$10`. Pick from `sram.asm` unless you say otherwise |
| D6 | Fate of untracked `OracleKit*.java` + uncommitted `OracleToolsWindow` here | **(a)** don't port; fold their good parts (Soaring grant logic, owned = `$01`) into `save_fields.json` on N · (b) rebase this checkout's desktop work onto N first, then unify |

---

## 5. Implementation plan (after go-ahead), each step with tests

1. **Oracle data** (`O:`): move `presets.json` into `Data/debug/`; add `save_fields.json`; restore the three
   profiles as presets; tighten `checkpoints.json` (one op per write); add missing warps; fix README counts;
   add `Scripts/Validate/check_debug_data.py` (schema, sram.asm symbol/addr match, every checkpoint/preset
   location resolves in `warps.json`, every menu_debug preset is in `warps.json`).
2. **Shared fixtures** (this repo): `tests/fixtures/oracle/{jump_vectors,apply_vectors,save_fields_vectors}.json`
   and `schemas/oracle/oos-artifact-1.schema.json`.
3. **Python** (`tools/oos_client`): one data-dir resolver; read `save_fields.json`/`presets.json`; drop
   `WARP_LOCATIONS`/`OVERWORLD_AREAS`; strict apply contract; artifact writer + reader with legacy adapters.
4. **Desktop C#**: `OracleCheats`/`OraclePanelBridge` read `save_fields.json`; `OraclePlayJump` calls engine A;
   slot rule; artifact writer; library window shows thumbnails and checks `rom.sha1`; delete confirmation.
5. **Android**: `Inventory`/`TestingTools`/Max kit read `save_fields.json`/`presets.json`; honour `location.room`;
   pause in-place presets; sync after world switch; write `.label`; move captures to the `Oracle/` tree with
   `oos-artifact/1`; extend `syncOracleData`.
6. **Collector** (`D:oos_workshop_collect.py`): pull the `Oracle/` tree, verify manifests, write to
   `O:Roms/device-captures/<serial>/`.

Done = both sides read the shared files; an artifact written on one side opens on the other (round-trip
test using the same fixture tree in Java, C# and Python); existing tests stay green
(`Android/tests/*Test.java`, `tools/test_artifact_retention.py`, root `test_*.py`, `tools/oos_client/.../tests`,
`tools/oracle_play_test`).

---

## 6. Migration note for existing states and checkpoints

| Existing artifact | Where | What happens |
|---|---|---|
| Slot states `<rom>_<n>.mss` (+ `.label`, Android `.build`) | Mesen `SaveStates/` | Unchanged. Still load by slot. `.build` still read; `.label` now also written on Android. |
| Library states `oos_<unix>_<label>.mss` + `save_state_library.json` | `O:Roms/SaveStates/library` | Unchanged paths. New desktop captures record `metadata.rom_sha1` and also write an `oos-artifact/1` copy under the artifact root. The State Library window shows the `.png` thumbnail, asks before loading an entry whose `rom_sha1` is missing or differs from the loaded ROM, and confirms deletes. Not done yet: adding `schema` to `save_state_library.json` and a backfill of `rom_sha1` for older entries (so those ask before loading). |
| `mesen_state_meta/v1` / `.sha256.json` sidecars | beside library states | Read as compat evidence; not written by frontends. |
| Legacy Workshop checkpoints/issues (`oos-workshop-artifact-v1`) | `O:Roms/device-workshop/workshop-*/` and any device still on ≤ 0.1.46 | Read-only adapter maps `kind checkpoint→state, issue→bug`, `before`→`game`, `files[]` unchanged. `python3 -m mesen2_client_lib.oracle_collect --convert-legacy <dir>…` (run in `tools/oos_client`) writes `oos-artifact/1` copies into `Roms/device-captures/local/`; originals are left in place. |
| Android 0.1.47+ bug snapshots (`oos-bug-snapshot-v1`) | `<ext>/Captures/BugReports/` | Adapter reads camelCase `report.json`; `oracle_collect --convert-legacy` converts pulled folders. New app versions write `Oracle/bugs/`. |
| Android screenshots / videos / sessions | `<ext>/Captures/{Screenshots,Videos,Sessions}` | Left in place; gallery copies unaffected. New captures go to `Oracle/`. The app lists both trees for one release, then only `Oracle/`. |
| Desktop/Python bug captures (`mesen2-oos.bug-capture.v1`, `bug_captures/`) | `O:Roms/SaveStates/bug_captures`, caller dirs | Read through the adapter and convertible with `oracle_collect --convert-legacy`. Its writer (`capture.py:20-147`) is only in the untracked `tools/oos_client` copy on the Sep 16 checkout; this line's `capture.py` writes no bug-capture manifest, so nothing here writes the old schema. |
| Save-data profiles (3 files) | AFS archive only | Restored as `presets.json` entries (ids unchanged, so macros keep working). |

No existing file is deleted or rewritten in place.

---

## 7. As built (2026-12-07)

Branches (nothing committed yet): mesen2-oos `claude/oracle-conventions-20261207` (worktree
`mesen2-oos-worktrees/claude-oracle-conventions-20261207`, from `codex/retroid-act-practice-20261202`) and
oracle-of-secrets `claude/oracle-conventions-20261207` (worktree
`oracle-of-secrets-scratch/claude-oracle-conventions-20261207`, from master).

**One engine per language, one conformance file.** `tests/fixtures/oracle/conventions_vectors.json`
(field edits/reads, write folds/rejects, active slot, checksum, artifact ids) runs in all three:

| Language | Engine | Runner | Result |
|---|---|---|---|
| Python | `tools/oos_client/mesen2_client_lib/oracle_data.py`, `oracle_artifacts.py`, `oracle_collect.py` | `tests/test_oracle_conventions.py` | 71 passed (suite 354) |
| C# | `UI/Utilities/OracleSharedData.cs` | `tools/oracle_play_test` (`dotnet run`) | 47 cases ok |
| Java | `Android/.../SaveFields.java`, `OracleArtifacts.java` | `Android/tests/ConventionsVectorsTest.java` via `run_host_tests.sh` | 131 checks; 13/13 suites |

**Oracle repo:** `Data/debug/save_fields.json` (279 fields, 268 tied to `sram.asm` symbols),
`presets.json` (13: FULL, milestones, the three restored profiles), README table,
`Scripts/Validate/check_debug_data.py` (0 errors, 10 warnings: known unresolved warp targets and
`menu_debug.asm` presets missing from `warps.json`) and `Tests/test_debug_data.py` (7 passed).

**Fixed live bugs (§2):** desktop op precedence and "no op writes 0" (strict one-op parse in
`OracleCheats`, `OraclePlayCatalog`, Python, Java); raw `$701FFE` 1 ⇒ slot 2 and 0 ⇒ slot 1 (all four
codebases now refuse to write SRAM unless 2/4/6); Soaring toggle without the Active bit (desktop flag
writes and Android rows run the shared `also`); Android ignores `location.room`; Android world switch
without SRAM sync; Android in-place presets without pause; `apply_profile` (profiles resolve to in-place
presets); desktop engine B (the Tools pane now runs checkpoints and warps through `OracleCheats`).

**Desktop also:** data dir via the shared rule; in-place `presets.json` entries in the panel's preset
list (folded with `mode`); State Library thumbnails, delete confirmation, `rom_sha1` check before load;
captures record `metadata.rom_sha1` and write an `oos-artifact/1` copy under the artifact root.

**Android also:** `Inventory` rows come from `save_fields.json`; bug captures write `Oracle/bugs/<id>/`
with `manifest.json`; slot saves write `.label`; `syncOracleData` copies `presets.json` and
`save_fields.json` (and copies nothing when the source checkout lacks any of the five files).

**Open items:**
1. Nothing was run on a device or in the live desktop app: pause behaviour, `.label` contents, the
   `Oracle/` tree on the handheld, the library confirmation dialogs and the Tools-pane jump path are
   covered by host tests and builds only.
2. Desktop editor tables (`OracleCheatFields`, `OraclePanelBridge` defs) still hold their own labels and
   use the shared engine for companion writes only. Python `ITEMS`/`STORY_FLAGS` (the `set_item` path)
   do not use `save_fields.json` yet; `oracle_data.SaveFields` is available for them. Android
   `TestingTools` and the Max kit still use hard-coded addresses.
3. `jump_vectors.json` (§3.3), removing `WARP_LOCATIONS`/`OVERWORLD_AREAS`, the `rom_sha1` backfill
   and `schema` key for `save_state_library.json` are not done.
4. `oos-rg353p/oos_workshop_collect.py` (legacy Workshop, `run-as`) is unchanged; the replacement is
   `python3 -m mesen2_client_lib.oracle_collect --serial <serial>` (plain `adb pull` of `Oracle/`).
5. Merge order: Oracle branch first (it adds the files the Android assets snapshot copies), then
   mesen2-oos. `test_oracle_conventions.py::test_snapshot_matches_oracle_checkout` fails if the two drift.
