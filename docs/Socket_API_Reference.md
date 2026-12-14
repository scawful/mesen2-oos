# Mesen2 Socket API Reference

**Version:** 1.0.0 | **Socket Path:** `/tmp/mesen2-<pid>.sock`

## Quick Reference

| Category | Commands |
|----------|----------|
| Control | PING, STATE, HEALTH, PAUSE, RESUME, RESET, FRAME, STEP |
| Memory | READ, READ16, READBLOCK, READBLOCK_BINARY, WRITE, WRITE16, WRITEBLOCK |
| Debugging | CPU, DISASM, BREAKPOINT, TRACE, STEP, STACK_RETADDR |
| Analysis | SNAPSHOT, DIFF, SEARCH, LABELS |
| State | SAVESTATE, LOADSTATE, SAVESTATE_LABEL, SCREENSHOT |
| P-Register | P_WATCH, P_LOG, P_ASSERT |
| Memory Watch | MEM_WATCH_WRITES, MEM_BLAME |
| Symbols | SYMBOLS_LOAD, SYMBOLS_RELOAD, SYMBOLS_RESOLVE |
| ALTTP | GAMESTATE, SPRITES, COLLISION_OVERLAY, COLLISION_DUMP |
| Events | SUBSCRIBE, LOGPOINT |
| Capture | CAMERA, RECORD, AVI_RECORD, AVI_STOP, AVI_STATUS, LIVE, PROJECT, SCREENSHOT |
| Utility | HELP, BATCH, ROMINFO, SPEED, REWIND, CHEAT, INPUT, DEBUG_LOG |

---

## Request/Response Format

**Request:** Newline-delimited JSON
```json
{"type":"COMMAND","param":"value"}
```

**Response:**
```json
{"success":true,"data":{...},"error":"...","errorCode":0,"retryable":false}
```

**Error Codes:**
- `0` - None (success)
- `1` - InvalidRequest
- `2` - MissingParameter
- `3` - InvalidParameter
- `4` - CommandNotFound
- `5` - NotImplemented
- `6` - EmulatorNotRunning
- `7` - DebuggerNotAvailable
- `8` - MemoryOutOfRange
- `9` - RequestTooLarge
- `10` - Timeout
- `11` - ConnectionError
- `12` - InternalError
- `13` - PermissionDenied
- `14` - ResourceExhausted
- `15` - InvalidState

See [Agent Integration Guide](Agent_Integration_Guide.md) for error handling details.

---

## Core Commands

### PING
Check connectivity.
```json
{"type":"PING"}
→ {"success":true,"data":"PONG"}
```

### STATE
Get emulation state.
```json
{"type":"STATE"}
→ {"success":true,"data":{"running":true,"paused":false,"frame":12345,"fps":60.0,"consoleType":1}}
```

### HEALTH
Detailed health check with PC sample.
```json
{"type":"HEALTH"}
→ {"success":true,"data":{"running":true,"paused":false,"debugging":true,"pc":"0x008000",...}}
```

### PAUSE / RESUME / RESET
Control emulation.
```json
{"type":"PAUSE"}
{"type":"PAUSE","wait":"true","timeout_ms":"2000"}
{"type":"RESUME"}
{"type":"RESET"}
```
`PAUSE` accepts optional `"wait":"true"` (and `"timeout_ms"`) to block until `STATE.paused` settles (`"OK"` immediately if already paused).
`RESUME` on an emulator that is not paused changes nothing and returns `"data":"NOT_PAUSED"` with `success:true`.

### FRAME
Run **count** frames (default 1, max 600), then pause again. Optional `"wait":"true"` (and `"timeout_ms"`) blocks until the stepped frame(s) settle in a paused state.
```json
{"type":"FRAME"}
{"type":"FRAME","count":"4","wait":"true"}
```

`FRAME` and `STEP` require a paused emulator (a `PAUSE`, `STEP` or `FRAME` still in flight counts as paused). On a running emulator they return `errorCode` 15 (`InvalidState`); send `PAUSE` first.
`RESUME`, `STEP` and `FRAME` wait up to 2 seconds for the emulation thread to stop. After that they change nothing and return `errorCode` 10 (`Timeout`) with `retryable:true`.

### STEP
Step CPU execution. **count** (optional, default 1): number of steps. **mode** (optional, default `into`): step type. **wait** (optional, default `false`): wait until paused after the step settles.

| mode | Description |
|------|-------------|
| `into` | Step one instruction (into calls) |
| `over` | Step over (execute one instruction, do not step into JSR/BSR) |
| `out` | Step out (run until return from current call) |
| `cycle` | Step one CPU cycle |
| `ppu` | Step one PPU cycle |
| `scanline` | Step one scanline |
| `frame` | Step one frame |
| `nmi` | Run until NMI |
| `irq` | Run until IRQ |
| `back` | Step back (rewind one step) |

```json
{"type":"STEP","count":"1"}
{"type":"STEP","count":"10","mode":"over"}
{"type":"STEP","mode":"out"}
```

### OFFER_ROM / OFFER_ROM_STATUS / OFFER_ROM_CLEAR / LOAD_ROM_LIVE
Hand a new build to a running session without losing the in-game save. See `docs/offer_rom.md`.
```json
{"type":"OFFER_ROM","path":"/abs/path/oos168x.sfc","label":"v10","notes":"D6 door fix"}
{"type":"OFFER_ROM_STATUS"}
{"type":"OFFER_ROM_CLEAR"}
{"type":"LOAD_ROM_LIVE"}
{"type":"LOAD_ROM_LIVE","path":"/abs/path/oos168x.sfc","state":"false"}
```

### LOG
Last lines of the Mesen log window (ROM loads, `[Save]` backups, `[SaveState]` build warnings).
```json
{"type":"LOG","lines":"20"}
```

---

## Memory Commands

### READ / READ16
Read 1 or 2 bytes.
```json
{"type":"READ","addr":"0x7E0022"}
{"type":"READ16","addr":"0x7E0022"}
→ {"success":true,"data":"0x42"}
```

### READBLOCK
Read N bytes as hex string.
```json
{"type":"READBLOCK","addr":"0x7E0000","len":"256"}
→ {"success":true,"data":"00FF42..."}
```

### READBLOCK_BINARY
Read N bytes as base64 (50% smaller).
```json
{"type":"READBLOCK_BINARY","addr":"0x7E0000","size":"8192"}
→ {"success":true,"data":{"bytes":"<base64>","size":8192,"addr":"0x7E0000"}}
```

### WRITE / WRITE16 / WRITEBLOCK
Write to memory.
```json
{"type":"WRITE","addr":"0x7E0022","value":"0x42"}
{"type":"WRITE16","addr":"0x7E0022","value":"0x1234"}
{"type":"WRITEBLOCK","addr":"0x7E0000","hex":"A9008D"}
```

---

## Debugging Commands

### CPU
Get CPU register state.
```json
{"type":"CPU"}
→ {"success":true,"data":{"A":"0x42","X":"0x00","Y":"0x00","SP":"0x01FF","PC":"0x008000",...}}
```

### DISASM
Disassemble at address.
```json
{"type":"DISASM","addr":"0x008000","count":"10"}
→ {"success":true,"data":{"entries":[{"addr":"0x008000","bytes":"A9 42","disasm":"LDA #$42"},...]}}
```

### BREAKPOINT
Manage breakpoints.
```json
{"type":"BREAKPOINT","action":"add","addr":"0x008000","bptype":"exec"}
{"type":"BREAKPOINT","action":"add","addr":"0x7E0022","bptype":"write","condition":"A == 0x42"}
{"type":"BREAKPOINT","action":"list"}
{"type":"BREAKPOINT","action":"remove","id":"1"}
{"type":"BREAKPOINT","action":"clear"}
```
**bptype:** `exec`, `read`, `write`, or combinations like `rw`

### TRACE
Get execution trace log.
```json
{"type":"TRACE","count":"20"}
→ {"success":true,"data":{"entries":[{"pc":"0x008000","bytes":"A9 42","disasm":"LDA #$42"},...]}}
```

---

## ALTTP Game State

### GAMESTATE
Get comprehensive game state snapshot.
```json
{"type":"GAMESTATE"}
→ {
  "link": {"x":512,"y":128,"layer":0,"direction":"down","state":0,"pose":0},
  "health": {"current":24,"max":24,"hearts":3.0,"max_hearts":3.0},
  "items": {"magic":128,"rupees":100,"bombs":10,"arrows":30},
  "game": {"mode":7,"submode":0,"indoors":false,"overworld_area":"0x00"}
}
```

### SPRITES
Inspect active sprites (16 slots).
```json
{"type":"SPRITES"}
{"type":"SPRITES","slot":"5"}
{"type":"SPRITES","all":"true"}
→ {"count":5,"sprites":[{"slot":0,"type":"0x0E","state":9,"x":256,"y":192,"health":4,"subtype":0},...]}
```

### COLLISION_OVERLAY
Toggle collision visualization.
```json
{"type":"COLLISION_OVERLAY","action":"enable","colmap":"A"}
{"type":"COLLISION_OVERLAY","action":"disable"}
{"type":"COLLISION_OVERLAY","action":"status"}
```

### COLLISION_DUMP
Export collision map data.
```json
{"type":"COLLISION_DUMP","colmap":"A"}
→ {"colmap":"A","width":64,"height":64,"data":[[0,0,1,...],...]}}
```

---

## Event Subscription

### SUBSCRIBE
Subscribe to real-time events with filtering.
```json
{"type":"SUBSCRIBE","events":"breakpoint_hit,frame_complete"}
{"type":"SUBSCRIBE","action":"list"}
{"type":"SUBSCRIBE","action":"unsubscribe"}
```

**Event types:** `breakpoint_hit`, `frame_complete`, `state_changed`, `logpoint`, `memory_changed`, `p_changed`, `all`

**Events pushed as:**
```json
{"type":"EVENT","event":"breakpoint_hit","data":{...}}
```

---

## P-Register Tracking

### P_WATCH
Enable/disable processor status tracking.
```json
{"type":"P_WATCH","action":"start","depth":"500"}
{"type":"P_WATCH","action":"stop"}
{"type":"P_WATCH","action":"status"}
```

### P_LOG
Get recent P register changes.
```json
{"type":"P_LOG","count":"50"}
→ {"entries":[{"pc":"0x008000","old_p":"0x30","new_p":"0x32","flags_changed":"NZ",...}],"total":150}
```

### DEBUG_LOG
Get recent debug log lines (optional filter).
```json
{"type":"DEBUG_LOG","count":"50","contains":"[SP]"}
→ {"lines":["[SP] SetSP PC=..."],"count":1,"total":128}
```

### P_ASSERT
Break when P doesn't match expected value.
```json
{"type":"P_ASSERT","addr":"0x008000","expected_p":"0x30","mask":"0xFF"}
```

---

## Memory Write Attribution

### MEM_WATCH_WRITES
Track writes to memory regions. **condition** (optional): debugger expression; log only when it evaluates to non-zero (e.g. `0x7E0010==0x07` for GameMode, or `0x7E0010==0x07 && 0x7E001A==0x80` for Mode + INIDISP).
```json
{"type":"MEM_WATCH_WRITES","action":"add","addr":"0x7E0022","size":"2","depth":"100"}
{"type":"MEM_WATCH_WRITES","action":"add","addr":"0x7E001A","size":"1","condition":"0x7E0010==0x07"}
{"type":"MEM_WATCH_WRITES","action":"list"}
{"type":"MEM_WATCH_WRITES","action":"remove","watch_id":"1"}
{"type":"MEM_WATCH_WRITES","action":"clear"}
```

### MEM_BLAME
Get write attribution for watched address. Each entry includes the opcode that performed the write.
```json
{"type":"MEM_BLAME","watch_id":"1"}
{"type":"MEM_BLAME","addr":"0x7E0022"}
→ {"writes":[{"pc":"0x00ABCD","addr":"0x7E0022","value":"0x42","size":1,"opcode":"0x8D","sp":"0x01FF","cycle":12345},...]}
```

**Response fields per write entry:**
| Field | Description |
|-------|-------------|
| `pc` | Program counter that executed the write |
| `addr` | Address written to |
| `value` | Value written (hex) |
| `size` | Write size in bytes (1 or 2) |
| `opcode` | 65816 opcode that performed the write (e.g., `0x8D` = STA abs) |
| `sp` | Stack pointer at time of write |
| `cycle` | CPU cycle count for timeline correlation |

---

## Stack Return Decoder

### STACK_RETADDR
Decode return addresses currently on the CPU stack.
```json
{"type":"STACK_RETADDR","mode":"rtl","count":"4"}
{"type":"STACK_RETADDR","mode":"rts","count":"4","sp":"0x01F0"}
→ {"sp":"0x01FF","mode":"rtl","count":4,"bank":"0x00","entries":[{"index":0,"stack_addr":"0x0001F0","bytes":"FF00A0","raw":"0xA000FF","next":"0xA00100","region":"rom"}]}
```
`region` is a coarse mapper: `rom`, `wram`, `wram_mirror`, `io`, `sram`, or `open_bus`.

---

## Symbols

### SYMBOLS_LOAD
Load symbol table from a file. Accepts **JSON** (object of symbol name to `{addr, size, type}`) or **Mesen .mlb** (line-based: `MemoryType:Address[:Range]:Label[:Comment]`). Use `file` or `path`; `clear=true` clears existing symbols first.
```json
{"type":"SYMBOLS_LOAD","file":"/path/to/symbols.json","clear":"true"}
{"type":"SYMBOLS_LOAD","path":"/path/to/rom.mlb"}
→ {"loaded":150,"total":150}
```

### SYMBOLS_RELOAD
Hot reload the symbol table without restarting the emulator. With no parameters, reloads from the last file used by `SYMBOLS_LOAD`. With `file` or `path`, reloads from that file (clears existing symbols first). Use after rebuilding the ROM or updating `.mlb`/`.sym`.
```json
{"type":"SYMBOLS_RELOAD"}
{"type":"SYMBOLS_RELOAD","file":"/path/to/rom.mlb"}
→ {"loaded":150,"total":150}
```

### SYMBOLS_RESOLVE
Resolve **symbol name to address** (param `symbol`) or **address to symbol** (param `addr`). For `addr`, returns the most specific label containing that address (smallest range). Response includes `name`, `addr`, `size`, `type`.
```json
{"type":"SYMBOLS_RESOLVE","symbol":"Reset"}
→ {"name":"Reset","addr":"0x008000","size":1,"type":"code"}
{"type":"SYMBOLS_RESOLVE","addr":"0x008000"}
→ {"name":"Reset","addr":"0x008000","size":1,"type":"code"}
```

---

## Agent Discovery Commands

### CAPABILITIES
List supported features and API version.
```json
{"type":"CAPABILITIES"}
→ {"version":"1.1.0","commands":55,"features":["error_codes","validation","yaze_sync",...]}
```

### AGENT_REGISTER
Register agent for tracking and diagnostics.
```json
{"type":"AGENT_REGISTER","agentId":"my_agent","agentName":"My Agent","version":"1.0.0"}
→ {"registered":true,"agentId":"my_agent"}
```

### METRICS
Get performance metrics and statistics.
```json
{"type":"METRICS"}
→ {"totalCommands":1234,"avgLatencyUs":5000,"errorCount":5,"errorRate":0.004,"registeredAgents":2,"activeSubscriptions":1}
```

### COMMAND_HISTORY
Get recent command history (last 1000 commands, all clients).
```json
{"type":"COMMAND_HISTORY","count":"20"}
→ [{"command":"READ","timestamp":"2026-01-24 10:30:45","errorCode":0,"latencyUs":1200,
    "seq":42,"frame":12345,"timeMs":1795480000123,"success":true,"params":{"addr":"0x7E0010"}},...]
```
Poll without gaps with `since` (entries with `seq` greater than `since`, oldest first; `count` defaults to 256):
```json
{"type":"COMMAND_HISTORY","since":"41","count":"1000"}
→ {"latestSeq":57,"oldestSeq":1,"entries":[{"seq":42,...}]}
```
`seq` is monotonic per Mesen process. `oldestSeq > since + 1` means entries were dropped. `params` values are
cut to 96 characters and the object to about 480. The probe spectator (`tools/oos_client/agent_spectator.py`)
tags its own reads with `"observer":"spectator"` and filters them out of the agent's command log.

### LOG_LEVEL
Control logging verbosity.
```json
{"type":"LOG_LEVEL","level":"debug"}
→ {"level":"debug"}
```

## YAZE Integration Commands

### SAVESTATE_SYNC
Notify YAZE editor of a state save.
```json
{"type":"SAVESTATE_SYNC","path":"/path/to/state.mss"}
→ {"synced":true,"path":"/path/to/state.mss","frame":12345}
```

### SAVESTATE_WATCH
Manage YAZE state file watching.
```json
{"type":"SAVESTATE_WATCH","action":"status"}
→ {"watching":true,"lastState":"/path/to/state.mss","lastFrame":12345}
```

## Agent-Friendly Commands

### STATE_DIFF
Get state changes since last call (requires state caching).
```json
{"type":"STATE_DIFF"}
→ {"running":true,"paused":false,"frame":12345,...}
```

### WATCH_TRIGGER
Set up triggers for watch value changes.
```json
{"type":"WATCH_TRIGGER","action":"add","addr":"0x7E0022","value":"0x42","condition":"eq"}
→ {"id":1}
```

## Capture Commands

These work in headless instances (`--headless`), need no window, and never
change game state. `tools/studio/mesen_studio.py` wraps them.

### CAMERA
Virtual camera: crops, zooms, pans and follows over the rendered frame. It only
affects camera screenshots, camera recordings and LIVE; the game and the normal
window are unchanged.

| action | Params |
|--------|--------|
| `get` (default) | — |
| `set` | `mode` (full/manual/follow), `filter` (nearest/bilinear), `width`+`height` (output size, 0 = game size), `x`, `y` (view center in game pixels, negative = frame center), `zoom` (1 = largest crop of the output aspect), `clamp`, `smoothing` (0-1, follow only), `deadzone_x`, `deadzone_y`, follow source params |
| `follow` | Same as `set`, with `mode=follow` |
| `pan` | `x`, `y`, `zoom` (omitted = keep), `frames` (default 60), `ease` (smooth/linear). Switches to manual. |
| `reset` | Back to full frame, no follow source |

Follow source params: `follow_x`, `follow_y` (target position addresses),
optional `scroll_x`, `scroll_y` (subtracted from the target), `offset_x`,
`offset_y`, `size` (1 or 2 bytes), `memtype` (default `wram`). Addresses accept
`0x`, `$` or decimal; `$7E0000-$7FFFFF` maps to WRAM. Use `-1` or `none` to clear.

The output size cannot change while LIVE or a camera RECORD is active.
```json
{"type":"CAMERA","action":"follow","width":"1280","height":"720","zoom":"2","follow_x":"0x7E0022","follow_y":"0x7E0020","scroll_x":"0x7E00E2","scroll_y":"0x7E00E8","offset_x":"8","offset_y":"16"}
{"type":"CAMERA","action":"pan","x":"128","y":"112","zoom":"1","frames":"120"}
→ {"success":true,"data":{"mode":"manual","width":1280,"height":720,"x":...,"zoom":...,"view":{"x":..,"y":..,"w":..,"h":..},"follow":{...}}}
```

### RECORD
Record video (AVI or GIF, with game audio in AVI) or audio only (WAV).

| action | Params |
|--------|--------|
| `status` (default) | — |
| `start` | `path` (absolute), `kind` (avi/gif/wav, default from extension), `codec` (zmbv/cscd/raw, default zmbv), `compression` (0-9, default 6), `camera` (record through CAMERA), `system_hud`, `input_hud`, `overwrite` |
| `stop` | `kind` (video/audio/all, default all) |
```json
{"type":"RECORD","action":"start","path":"/abs/clip.avi","camera":"true"}
→ {"success":true,"data":{"video":{"active":true,"path":"/abs/clip.avi","camera":true},"audio":{"active":false,"path":""}}}
```
A plain recording stops on its own if the game resolution changes; a camera
recording keeps a fixed size.

### LIVE
Stream raw frames and audio to named pipes for a live viewer
(`mesen_studio.py live` runs ffmpeg and a localhost browser page on top of this).
Video is BGRA at the camera output size; audio is s16le stereo at the mixer rate.
Frames are dropped, never queued without bound, when the reader falls behind.

| action | Params |
|--------|--------|
| `status` (default) | — |
| `start` | `video` (existing FIFO), `audio` (optional FIFO), `every` (send every Nth frame, default 1), `downscale` (1-8, box-filter the camera frame before the pipe, default 1) |
| `stop` | — |
```json
{"type":"LIVE","action":"start","video":"/tmp/x/video.fifo","audio":"/tmp/x/audio.fifo"}
→ {"success":true,"data":{"active":true,"width":256,"height":224,"pixel_format":"bgra","fps":60.0988,"every":1,"downscale":1,"sample_rate":48000,"channels":2,"sample_format":"s16le","video":{"connected":false,"sent":0,"dropped":0,"bytes":0},"audio":{...}}}
```
`width`/`height` are the streamed size (camera output size / `downscale`).
`frame_gate: true` (builds from 2026-12-07) means frames skipped by `every` cost
nothing: the camera frame is rendered only for sent frames, and a stream without
an `audio` pipe no longer turns on recording-grade audio processing. Older builds
render every emulated frame while LIVE is on, which slows unthrottled runs.
The desktop app's Oracle > Spectate Agent Session window streams through LIVE
(see `docs/agent_spectator.md`).
A 1280x720 BGRA stream is 220 MB/s; under background QoS a macOS pipe moves far
less, so large cameras should use `downscale`. When reading the audio pipe with
ffmpeg, do not use `-use_wallclock_as_timestamps` on it (ffmpeg stops reading).
LIVE is not available on Windows.

### PROJECT
Report the loaded yaze project. Loading a `.yaze` file as the ROM runs its
`[build] build_target`, or `[files] rom_filename` when no build target is set.
A build target that is set but missing fails the load instead of running the base ROM.
```json
{"type":"PROJECT"}
→ {"success":true,"data":{"loaded":true,"project":"/abs/Oracle-of-Secrets.yaze","name":"Oracle of Secrets","rom":"/abs/Roms/oos168x.sfc","symbols":"/abs/Roms/oos168x.sym","profile":"","current_rom":"/abs/Roms/oos168x.sfc"}}
```

## Utility Commands

### HELP
API discovery.
```json
{"type":"HELP"}
→ {"version":"1.0.0","commands":["PING","STATE",...],"count":55}

{"type":"HELP","command":"BREAKPOINT"}
→ {"command":"BREAKPOINT","description":"...","params":"...","example":{...}}
```

### BATCH
Execute multiple commands in one request.
```json
{"type":"BATCH","commands":"[{\"type\":\"PING\"},{\"type\":\"READ\",\"addr\":\"0x7E0000\"}]"}
→ {"results":[{"type":"PING","success":true,"data":"PONG"},{"type":"READ","success":true,"data":"0x42"}]}
```

### SAVESTATE / LOADSTATE / SAVESTATE_LABEL
```json
{"type":"SAVESTATE","slot":"1","label":"Boss room"}
{"type":"LOADSTATE","slot":"1"}
{"type":"SAVESTATE","path":"/path/to/state.mss"}
{"type":"SAVESTATE_LABEL","action":"get","slot":"1"}
{"type":"SAVESTATE_LABEL","action":"set","slot":"1","label":"Boss room"}
{"type":"SAVESTATE_LABEL","action":"clear","slot":"1"}
```
Notes:
- `label` is optional on `SAVESTATE` and stored in a `.label` sidecar file next to the `.mss`.
- `SAVESTATE_LABEL` supports `action`: `get` (default), `set`, `clear`.

### SCREENSHOT
Capture screen as base64 PNG, or write it to a file. `camera=true` captures
through the virtual camera (see CAMERA) at the camera output size.
```json
{"type":"SCREENSHOT"}
→ {"success":true,"data":"<base64 PNG>"}
{"type":"SCREENSHOT","path":"/abs/shot.png","camera":"true","overwrite":"true"}
→ {"success":true,"data":{"path":"/abs/shot.png","bytes":51234,"width":1280,"height":720}}
```
Output paths must be absolute, the folder must exist, and an existing file is
only replaced with `overwrite=true`. This applies to RECORD as well.

### AVI_RECORD / AVI_STOP / AVI_STATUS
Start or stop the built-in video recorder (same path as the UI AviRecord API).
`path` must be absolute. Codecs: `none`, `zmbv` (default), `cscd`, `gif`.
Refuses to start or stop while a token-owned `VIDEO_RECORD` session is active.
```json
{"type":"AVI_RECORD","path":"/tmp/promo.avi","codec":"zmbv"}
{"type":"AVI_STOP"}
{"type":"AVI_STATUS"}
```

### ROMINFO
Get loaded ROM information.
```json
{"type":"ROMINFO"}
```

### SPEED
Set emulation speed.
```json
{"type":"SPEED","speed":"2.0"}
```

### REWIND
Rewind emulation by frames.
```json
{"type":"REWIND","frames":"60"}
```

### INPUT
Set controller input.
```json
{"type":"INPUT","buttons":"right,a"}
```

---

## Memory Types

Use with `memtype` parameter:
- `SnesMemory` (default) - Full SNES address space
- `SnesWorkRam` / `WRAM` - Work RAM ($7E0000-$7FFFFF)
- `SnesSaveRam` / `SRAM` - Save RAM
- `SnesPrgRom` / `ROM` - Program ROM
- `SnesVideoRam` / `VRAM` - Video RAM
- `SnesSpriteRam` / `OAM` - Sprite attributes
- `SnesCgRam` / `CGRAM` - Color palette RAM
