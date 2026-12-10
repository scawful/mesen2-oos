#!/usr/bin/env python3
"""One GUI quit test: ROM running, 3 socket clients (one subscribed to all
events), then SIGTERM or a quit Apple event (Cmd+Q path).
usage: gui_once.py <app-exe> <rom> <sigterm|quit>"""
import json, os, signal, socket, subprocess, sys, tempfile, time, uuid
from pathlib import Path

exe, rom, method = sys.argv[1:4]
S = Path(__file__).resolve().parent
work = Path(tempfile.mkdtemp(prefix=f"gui-{method}-", dir=S / "runs"))
home = work / "home"; home.mkdir()
settings = home / "settings.json"
settings.write_text(json.dumps({"Oracle": {"AutoStartGateway": False, "AutoStartYaze": False}}))
sock = str(work / "m.sock")
env = dict(os.environ, MESEN2_HOME=str(home), MESEN2_SOCKET_PATH=sock, MESEN2_INSTANCE_GUID=str(uuid.uuid4()),
           MESEN2_SHUTDOWN_TRACE="1", MESEN2_TEST_HIDDEN_WINDOW="1", SDL_MAC_BACKGROUND_APP="1")
DIAG = Path.home() / "Library/Logs/DiagnosticReports"
crash0 = set(DIAG.glob("Mesen*")) | set((DIAG / "Retired").glob("Mesen*"))
log = open(work / "stdout.log", "wb")
proc = subprocess.Popen([exe, "--noaudio", rom], env=env, stdout=log, stderr=subprocess.STDOUT, start_new_session=True)
out = {"method": method, "pid": proc.pid, "work": str(work)}


def rpc(obj, timeout=3):
    s = socket.socket(socket.AF_UNIX); s.settimeout(timeout); s.connect(sock)
    s.sendall((json.dumps(obj) + "\n").encode())
    line = s.makefile("rb").readline(); s.close()
    return json.loads(line)


try:
    end = time.time() + 40
    while time.time() < end:
        try:
            if rpc({"type": "PING"}, 1).get("success"):
                break
        except OSError:
            time.sleep(0.2)
    time.sleep(4)  # let the ROM run
    st = json.loads(Path(sock.replace(".sock", ".status")).read_text())
    out["rom_running"] = st.get("emulatorRunning"); out["frames_before_quit"] = st.get("frameCount")
    clients = []
    for i in range(3):
        c = socket.socket(socket.AF_UNIX); c.connect(sock); clients.append(c)
    clients[0].sendall(b'{"type":"SUBSCRIBE","events":"all"}\n')
    time.sleep(0.5)
    mtime0 = settings.stat().st_mtime
    t0 = time.time()
    if method == "sigterm":
        proc.send_signal(signal.SIGTERM)
    else:
        for _ in range(25):
            r = subprocess.run([str(S / "terminate_app"), str(proc.pid)], capture_output=True, text=True)
            if r.returncode == 0:
                break
            time.sleep(0.2)
        out["quit_event"] = r.stdout.strip()
    try:
        out["returncode"] = proc.wait(30)
        out["exit_seconds"] = round(time.time() - t0, 2)
    except subprocess.TimeoutExpired:
        out["hung"] = True
        subprocess.run(["sample", str(proc.pid), "3", "-file", str(work / "hang.txt")], capture_output=True)
        proc.kill()
    for c in clients:
        c.close()
finally:
    if proc.poll() is None:
        proc.kill()
    log.close()
time.sleep(6)
out["socket_left"] = os.path.exists(sock)
out["status_left"] = os.path.exists(sock.replace(".sock", ".status"))
saved = json.loads(settings.read_text(encoding="utf-8-sig"))
out["settings_rewritten_after_quit"] = settings.stat().st_mtime > mtime0 and len(saved) > 1
out["new_crash_reports"] = sorted(p.name for p in (set(DIAG.glob("Mesen*")) | set((DIAG / "Retired").glob("Mesen*"))) - crash0)
out["trace"] = [l for l in (work / "stdout.log").read_text(errors="replace").splitlines() if "[Shutdown]" in l]
print(json.dumps(out, indent=1))
