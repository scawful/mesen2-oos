# Mesen2 OOS shutdown and agent-socket fixes — 2026-12-07

**Result:** Three socket-server bugs that affect agents were found, fixed, and verified with headless before/after runs. Termination signals now use the graceful shutdown path, verified in headless mode and with one GUI run each for SIGTERM and Cmd+Q. Nothing is committed.

## Failure modes found

| # | Failure | Evidence | Fix |
|---|---|---|---|
| 1 | **Events spliced into responses.** A client subscribed to events (e.g. `frame_complete`) gets EVENT lines inserted in the middle of large responses, which then fail to parse. The emulation thread wrote events under `_eventLock`; the server thread wrote responses without it, using several partial non-blocking writes. | Baseline: **114 of 4,556 lines corrupt** (sample: hex payload `…63B{"type":"EVENT","event":"frame_complete",…}`). Fixed: 0 corrupt lines in 3 runs. | `SocketServer::WriteClientResponse` holds `_eventLock` while writing to a subscribed client. |
| 2 | **Event writes after the fd is closed.** On disconnect, the server `close()`d the fd **before** removing its subscription, so the emulation thread could write events to a reused fd number (another agent's socket, a status file, a save state). | Code race (same lock gap as #1). | `SocketServer::CloseClient` removes the subscription under `_eventLock`, then closes. Also used for clients left open when the server stops. |
| 3 | **Agent registrations never removed.** `_registeredAgents` is keyed by fd and was never cleaned up on disconnect. In long sessions the `registeredAgents` count drifts, and a new connection that reuses an fd inherits a departed agent's identity. | Baseline: 20 register/disconnect cycles leave `registeredAgents=2` (fd reuse caps it); expected 0. Fixed: 0. | `CloseClient` also removes the agent registration. |
| 4 | **Teardown order.** `Emulator::ReleaseInternal` destroyed the console in `Stop()` **before** stopping the socket server. The managed shutdown also called `EmuApi.Stop()` before `EmuApi.Release()`, so client commands could run against a console being destroyed. | Code race. | The socket server stops first in `ReleaseInternal`. The managed shutdown drops the separate `EmuApi.Stop()`, because `Release()` performs the same `Stop(true, false, true)`. |
| 5 | **Termination signals in the GUI.** SIGTERM, SIGINT and SIGHUP (e.g. an agent running `kill`) made .NET call `exit()` while the UI was live. The atexit release then tore down the core under the Avalonia compositor. | 4 new crash reports (`Mesen-2026-12-07-16420[3-4]*.ips`): SIGSEGV in `AvnGlRenderingSession`/`PostDispatcherCallback`, with `ReleaseEmulator` running under `exit`. Each signal run left the socket file and skipped the shutdown settings save. | `UI/Utilities/ShutdownGuard.cs`: signals post a forced close of the main window (no confirmation prompt). A second signal, or more than 20 s of shutdown, exits immediately with `_exit`. Headless mode uses the same handlers. |
| 6 | **Settings saved last.** `Config.Save()` ran after native teardown, so a crash or hang in teardown lost settings. | Code order. | Settings and window position are now saved before `EmuApi.Release()`. |
| 7 | **Packaged core goes stale.** `dotnet publish -t:BundleApp` never refreshes `Contents/MacOS/MesenCore.dylib`, the first library the app loads. The 16:28 bundle ran a core (UUID A47EA112) from before `34b332b1`/`8350973a`, which explains crash `Mesen-2026-12-07-162803.ips`. | `dwarfdump --uuid`; the core in that bundle lacks the `ReleaseAtProcessExit` strings. | Not changed. Only `tools/install_mesen2_oos.sh --core` refreshes the core inside the app, so test packaged builds through the full build script. `bin/osx-arm64/Release/MesenCore.dylib` now holds the fixed core; the stale copy is backed up in the session scratchpad. |
| 8 | **Stale socket after a crash.** `/tmp/mesen2-redrock-coast-a3a71cbaacde.sock`/`.status` are left over from the Dec 3 crash (a SDL HID crash on the ShortcutKeyHandler thread, not a shutdown crash). Clients that discover instances by globbing `/tmp/mesen2-*.sock` find a dead socket. | Its `.status` pid is dead. | Not fixed. Discovery clients should check the `.status` pid. |

## Verification

- Headless socket test, using the same app with a baseline core and a fixed core: `--headless --noaudio --noinput`, private `MESEN2_HOME`/socket/instance GUID, no window, and focus checked (never stolen). Script: [socket_headless_test.py](evidence/shutdown_sockets_2026-12-07/socket_headless_test.py); results: [socket-headless-results.jsonl](evidence/shutdown_sockets_2026-12-07/socket-headless-results.jsonl).
- Headless SIGTERM with 3 connected clients (one subscribed to all events): baseline exit 143 via the runtime's `exit()` path; fixed exit **0** through `ShutdownGuard` → `EmuApi.Stop` → `Release` in about 1 s. Socket and status files removed, no crash reports (3/3).
- GUI with the fixed build, run once each with a ROM running, 3 socket clients connected and one subscribed to all events (hidden window, `--noaudio`): [gui_once.py](evidence/shutdown_sockets_2026-12-07/gui_once.py).
  - **SIGTERM:** exit 0 in 0.18 s; socket and status files removed; `settings.json` rewritten after the signal; no crash report. The trace shows `Received SIGTERM` → main-window shutdown → `Config.Save` (3 ms) → `EmuApi.Release` (128 ms). [gui-sigterm.json](evidence/shutdown_sockets_2026-12-07/gui-sigterm.json)
  - **Quit Apple event (Cmd+Q path):** exit 0 in 0.25 s; same cleanup; no crash report. [gui-quit.json](evidence/shutdown_sockets_2026-12-07/gui-quit.json)
  - Before the fix, the same SIGTERM case exited by SIGSEGV (rc -11) in about 0.02 s and left the socket behind.
- GUI baseline matrix with the current core: [results-baseline.jsonl](evidence/shutdown_sockets_2026-12-07/results-baseline.jsonl). Cmd+Q-equivalent quit passed when idle, running, paused and under socket spam; every signal case failed.
- Compile check: `dotnet build -c Release -p:OptimizeUi=true -p:UseSharedCompilation=false -p:RuntimeIdentifier=osx-arm64 -p:SelfContained=true` → 0 errors, 6 warnings (none in changed files). The native core builds with CMake Release.

## Not verified

- GUI runs are single samples, not repeated, and SIGINT and SIGHUP were only exercised in headless mode. Every GUI launch of this Avalonia build takes keyboard focus, even with `MESEN2_TEST_HIDDEN_WINDOW=1` and `SDL_MAC_BACKGROUND_APP=1`, so do GUI runs only while the desktop is unattended.
- Not tested: quitting with the Oracle Tools window open, or with the shutdown watchdog actually firing (20 s timeout).
- Long-session behavior other than the registration leak (e.g. the Dec 3 SDL HID crash on the ShortcutKeyHandler thread) was not investigated.

## Files changed

- `Core/Shared/SocketServer.cpp`, `SocketServer.h`: `CloseClient`, `WriteClientResponse`, agent cleanup. These sit alongside existing uncommitted AVI edits in the same files.
- `Core/Shared/Emulator.cpp`: socket server stops before `Stop()` in `ReleaseInternal`.
- `UI/Utilities/ShutdownGuard.cs` (new), `UI/Utilities/HeadlessRunner.cs`, `UI/Windows/MainWindow.axaml.cs`.

## Integration onto codex/retroid-act-practice-20261202 (2026-12-07)

The fix was written on the older `cursor/rg353p-workshop-testing` checkout and ported by hand. That line
already had its own GUI handler (`MainWindow.OnStopSignal`, SIGTERM/SIGINT) and a headless SIGTERM
handler, both logging through `InstanceLog`. The port keeps those log lines and moves both onto
`ShutdownGuard` (the callback now receives the signal), which adds SIGHUP, an immediate `_exit` on a
second signal instead of the runtime's default termination, and the 20 s watchdog. Headless keeps
`Console.CancelKeyPress` on Windows only. The AVI_RECORD/STOP/STATUS socket handlers in the same
files of the old checkout are unrelated and were not ported.
