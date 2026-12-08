#!/usr/bin/env python3
"""Headless socket checks (no window, no audio, no input).

usage: socket_headless_test.py <app-bundle> <core-dylib> <rom> <label>

1. splice:   one client SUBSCRIBEs to frame_complete events and then issues
             SCREENSHOT requests on the same connection.  Every received line
             must be valid JSON; a spliced event corrupts a response.
2. agents:   20 connections each AGENT_REGISTER then disconnect; HEALTH must
             not keep counting them.
3. sigterm:  SIGTERM with subscribed/idle clients connected; the process must
             exit, remove its socket/status files, and leave no crash report.
"""
import json, os, shutil, signal, socket, subprocess, sys, tempfile, time, uuid
from pathlib import Path

app, core, rom, label = sys.argv[1:5]
S = Path(__file__).resolve().parent
work = Path(tempfile.mkdtemp(prefix=f"sock-{label}-", dir=S / "runs"))
bundle = work / "app.app"
shutil.copytree(app, bundle, symlinks=True)
shutil.copy2(core, bundle / "Contents/MacOS/MesenCore.dylib")
subprocess.run(["codesign", "--force", "--deep", "-s", "-", str(bundle)], capture_output=True)
home = work / "home"; home.mkdir()
(home / "settings.json").write_text(json.dumps({"Oracle": {"AutoStartGateway": False, "AutoStartYaze": False}}))
sock = str(work / "m.sock")
env = dict(os.environ, MESEN2_HOME=str(home), MESEN2_SOCKET_PATH=sock,
           MESEN2_INSTANCE_GUID=str(uuid.uuid4()), SDL_MAC_BACKGROUND_APP="1")
DIAG = Path.home() / "Library/Logs/DiagnosticReports"
crash0 = set(DIAG.glob("Mesen*"))
log = open(work / "stdout.log", "wb")
proc = subprocess.Popen([str(bundle / "Contents/MacOS/Mesen"), "--headless", "--noaudio", "--noinput", rom],
                        env=env, stdout=log, stderr=subprocess.STDOUT, start_new_session=True)
out = {"label": label, "work": str(work)}


def front_is_us():
    r = subprocess.run("lsappinfo info -only pid $(lsappinfo front)", shell=True, capture_output=True, text=True)
    return f"={proc.pid}" in r.stdout.replace(" ", "")


def rpc(f, s, obj):
    s.sendall((json.dumps(obj) + "\n").encode())


try:
    end = time.time() + 30
    while time.time() < end and not os.path.exists(sock):
        if front_is_us():
            proc.kill(); out["focus_stolen"] = True; raise SystemExit
        time.sleep(0.1)
    time.sleep(2)
    out["focus_stolen"] = front_is_us()

    # 1. splice
    s = socket.socket(socket.AF_UNIX); s.connect(sock); s.settimeout(5)
    f = s.makefile("rb")
    rpc(f, s, {"type": "SUBSCRIBE", "events": "frame_complete"})
    bad = 0; lines = 0; responses = 0; events = 0
    t_end = time.time() + 8
    pending = 0
    while time.time() < t_end:
        if pending < 2:
            rpc(f, s, {"type": "READBLOCK", "addr": "0x7E0000", "len": "65536"}); pending += 1
        line = f.readline()
        if not line:
            break
        lines += 1
        try:
            obj = json.loads(line)
            if obj.get("type") == "EVENT":
                events += 1
            else:
                responses += 1; pending -= 1
                if not obj.get("success") and "first_error" not in out:
                    out["first_error"] = obj.get("error")
        except ValueError:
            bad += 1
            if "corrupt_sample" not in out:
                i = line.find(b'{"type":"EVENT"')
                out["corrupt_sample"] = line[max(0, i - 40):i + 80].decode(errors="replace") if i >= 0 else line[:120].decode(errors="replace")
            pending = max(0, pending - 1)
    s.close()
    out["splice"] = {"lines": lines, "responses": responses, "events": events, "corrupt_lines": bad}

    # 2. agents
    for i in range(20):
        c = socket.socket(socket.AF_UNIX); c.connect(sock); c.settimeout(3)
        cf = c.makefile("rb")
        rpc(cf, c, {"type": "AGENT_REGISTER", "agentId": f"t{i}", "agentName": "test"})
        cf.readline(); c.close()
    time.sleep(0.5)
    c = socket.socket(socket.AF_UNIX); c.connect(sock); c.settimeout(3); cf = c.makefile("rb")
    rpc(cf, c, {"type": "HEALTH"}); health = cf.readline().decode(); c.close()
    time.sleep(1.5)
    status = json.loads(Path(sock.replace(".sock", ".status")).read_text())
    out["agents_after_20_disconnects"] = status.get("registeredAgents")

    # 3. sigterm with clients connected
    clients = []
    for _ in range(3):
        c = socket.socket(socket.AF_UNIX); c.connect(sock); clients.append(c)
    rpc(None, clients[0], {"type": "SUBSCRIBE", "events": "all"})
    time.sleep(0.5)
    t0 = time.time()
    proc.send_signal(signal.SIGTERM)
    try:
        rc = proc.wait(25)
        out["sigterm"] = {"returncode": rc, "seconds": round(time.time() - t0, 2)}
    except subprocess.TimeoutExpired:
        out["sigterm"] = {"hung": True}
        subprocess.run(["sample", str(proc.pid), "3", "-file", str(work / "hang.txt")], capture_output=True)
        proc.kill()
    for c in clients:
        c.close()
finally:
    if proc.poll() is None:
        proc.kill()
    log.close()
time.sleep(4)
out["socket_left"] = os.path.exists(sock)
out["status_left"] = os.path.exists(sock.replace(".sock", ".status"))
out["new_crash_reports"] = sorted(p.name for p in set(DIAG.glob("Mesen*")) - crash0)
print(json.dumps(out))
