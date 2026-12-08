# Spectate Agent Session (desktop)

Watch an AI agent's Oracle of Secrets run live from the desktop app while the agent drives
its own (usually `--headless`) Mesen process over the socket API.

Open it from **Oracle > Spectate Agent Session...**, or from the Oracle Tools window
(Cmd/Ctrl+Shift+O, **Capture > Watch an agent session…**). Click **Watch** on a session; the window shows the agent's
screen, the overlay, and the agent's recent socket commands.

## What it shows

| Area | Source |
|---|---|
| Session list | `native_sessions/*.json` records in state `running` (owner, purpose, lane, progress step, ROM), then any `/tmp/*.status` file beside a live socket. Probes labels from `probe_runs/sessions.json`. Refreshes every 3 s. This app's own socket and `oos-rc-play` are left out. |
| Video | `LIVE`: raw BGRA frames to a FIFO `/tmp/mesen2-spectate-<app pid>-<n>.fifo`, about 30 fps (`every` = agent fps / 30). Falls back to `SCREENSHOT` at 8 fps (see below). |
| Overlay (2 Hz) | `STATE` (frame, measured fps, paused, debugger attached), `GAMESTATE` (room/area, mode, hearts, items, Link position), the native_session progress step |
| Agent commands | `COMMAND_HISTORY since=<seq>`; the spectator's own reads (`observer=spectator`) are filtered out. The last `INPUT` is shown over the video. |

## Observer contract

- Sends only `STATE`, `ROMINFO`, `GAMESTATE`, `COMMAND_HISTORY`, `SCREENSHOT` and `LIVE`
  (`status`/`start`/`stop`). Any other command is refused in code (`SpectatorPolicy.AllowedCommands`).
  It never pauses, resumes, sends input, loads or saves state, or attaches the debugger.
- `GAMESTATE` is read only on builds with `COMMAND_HISTORY since=` (2026-11-23 on), where it
  reads WRAM directly. Older builds get video, `STATE` and no game overlay.
- `LIVE stop` is sent only for the stream this window started (its FIFO path). A stream owned by
  another tool (for example `mesen_studio.py live`) is left alone and the window uses screenshots.
  A stream left by a spectator process that has exited is stopped and replaced.
- Frames are dropped, never queued, when the viewer falls behind; the reader keeps only the newest.
- Closing the window, picking another session, or **Stop watching** stops the stream. The agent's
  run continues; a session that ends (socket or process gone) is reported and the last frame stays.

## Cost on the agent's emulator

| Agent run | Video path | Cost |
|---|---|---|
| Normal speed (60 fps) | `LIVE`, every 2nd frame | One 256x224 copy per sent frame on the decode thread; no visible change |
| Unthrottled, build with `frame_gate` | `LIVE`, every Nth frame (~30 fps) | Skipped frames cost a counter increment; sent frames as above |
| Unthrottled, older build | `SCREENSHOT` 8 fps | PNG encoded on the agent's socket thread (~3 ms each); emulation is not slowed, the agent's own socket replies can wait that long |

Older builds render a camera frame on every emulated frame while `LIVE` is on (and process audio
as if recording), which cost an unthrottled run about 15-20%. `frame_gate` (2026-12-07) removed
both; agents get it once their pinned runtime is rebuilt from this line.

## Tests

```sh
dotnet run --project test/agent_spectator                                  # contract tests, fake Mesen socket
dotnet run --project test/agent_spectator -- --live /tmp/agent.sock 10     # watch a real socket for 10 s
```

The contract tests cover discovery, the command allow-list, observer tagging, FIFO frame
reassembly, own-stream-only `LIVE stop`, fallback when another tool streams, takeover of an
abandoned spectator stream, session end, and the unthrottled `frame_gate` rule.
