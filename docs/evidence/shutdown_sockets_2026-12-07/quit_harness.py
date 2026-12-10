#!/usr/bin/env python3
"""Repeatable shutdown harness for Mesen2-OOS (macOS GUI app).

Launches a private instance (scratch MESEN2_HOME, private socket, unique
instance GUID), drives it into a state, sends a quit, and records:
exit time, exit status/signal, new crash reports, leftover socket/status
files, leftover child processes, and whether settings.json was rewritten.

Only ever signals the PID it started.
"""
import argparse, json, os, shutil, signal, socket, subprocess, sys, tempfile, time, uuid
from pathlib import Path

HERE = Path(__file__).resolve().parent
DIAG = Path.home() / "Library/Logs/DiagnosticReports"


def send(sock_path, obj, timeout=3.0):
    s = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
    s.settimeout(timeout)
    s.connect(sock_path)
    s.sendall((json.dumps(obj) + "\n").encode())
    buf = b""
    while not buf.endswith(b"\n"):
        chunk = s.recv(65536)
        if not chunk:
            break
        buf += chunk
    s.close()
    return json.loads(buf.decode() or "{}")


def wait_socket(path, proc, timeout):
    end = time.time() + timeout
    while time.time() < end:
        if proc.poll() is not None:
            return False
        if os.path.exists(path):
            try:
                r = send(path, {"type": "PING"}, 1.0)
                if r.get("success"):
                    return True
            except OSError:
                pass
        time.sleep(0.2)
    return False


def wait_running(path, timeout):
    end = time.time() + timeout
    while time.time() < end:
        try:
            r = send(path, {"type": "STATE"}, 1.0)
            data = r.get("data")
            if isinstance(data, str):
                try:
                    data = json.loads(data)
                except ValueError:
                    data = {}
            if r.get("success") and isinstance(data, dict) and data.get("running", data.get("isRunning")):
                return True
            if r.get("success") and isinstance(data, dict) and data.get("frame", data.get("frameCount", 0)):
                return True
        except OSError:
            pass
        time.sleep(0.3)
    return False


def crash_reports():
    out = set()
    for d in (DIAG, DIAG / "Retired"):
        if d.is_dir():
            for p in d.glob("Mesen*"):
                out.add(str(p))
    return out


def children(pid):
    r = subprocess.run(["pgrep", "-P", str(pid)], capture_output=True, text=True)
    return [int(x) for x in r.stdout.split()]


class LSProc:
    """Process launched through LaunchServices (`open -g`); not our child."""
    def __init__(self, pid):
        self.pid = pid
        self.returncode = None
    def poll(self):
        try:
            os.kill(self.pid, 0)
            return None
        except ProcessLookupError:
            self.returncode = "exited"
            return self.returncode
    def wait(self, timeout):
        end = time.time() + timeout
        while time.time() < end:
            if self.poll() is not None:
                return self.returncode
            time.sleep(0.05)
        raise subprocess.TimeoutExpired("mesen", timeout)
    def send_signal(self, sig):
        os.kill(self.pid, sig)
    def kill(self):
        try:
            os.kill(self.pid, signal.SIGKILL)
        except ProcessLookupError:
            pass


TEST_BUNDLE_ID = "com.claude.mesen-quit-test"


def front_is_test_app():
    r = subprocess.run("lsappinfo info -only bundleid $(lsappinfo front)", shell=True, capture_output=True, text=True)
    return TEST_BUNDLE_ID in r.stdout


def run(args):
    root = Path(tempfile.mkdtemp(prefix="mesen-quit-", dir=args.workdir))
    home = root / "home"
    home.mkdir()
    settings = home / "settings.json"
    settings.write_text(json.dumps({"Oracle": {"AutoStartGateway": False, "AutoStartYaze": False}}))
    if args.seed_profile:
        # Reuse extracted deps from a previous run so first-launch extraction is not timed.
        for f in Path(args.seed_profile).glob("*.dylib"):
            shutil.copy2(f, home / f.name)
    sock = str(root / "m.sock")
    env = dict(os.environ)
    env.update({
        "MESEN2_HOME": str(home),
        "MESEN2_SOCKET_PATH": sock,
        "MESEN2_INSTANCE_GUID": str(uuid.uuid4()),
        "MESEN2_SHUTDOWN_TRACE": "1",
        "MESEN2_TEST_HIDDEN_WINDOW": "1",
        "SDL_MAC_BACKGROUND_APP": "1",
    })
    cmd = [args.app_exe, "--noaudio"]
    if args.rom:
        cmd.append(args.rom)
    before_crash = crash_reports()
    settings_mtime0 = settings.stat().st_mtime
    log = open(root / "stdout.log", "wb")
    focus = {"stolen": False, "stop": False, "pid": None}
    def watch_focus():
        while not focus["stop"]:
            if front_is_test_app():
                focus["stolen"] = True
                subprocess.run(["pkill", "-9", "-f", args.app_exe])
            time.sleep(0.1)
    import threading
    threading.Thread(target=watch_focus, daemon=True).start()
    app_bundle = str(Path(args.app_exe).parents[2])
    open_cmd = ["open", "-g", "-n", "-a", app_bundle, "-o", str(root / "stdout.log"), "--stderr", str(root / "stdout.log")]
    for k in ("MESEN2_HOME", "MESEN2_SOCKET_PATH", "MESEN2_INSTANCE_GUID", "MESEN2_SHUTDOWN_TRACE", "MESEN2_TEST_HIDDEN_WINDOW", "SDL_MAC_BACKGROUND_APP"):
        open_cmd += ["--env", f"{k}={env[k]}"]
    open_cmd += ["--args"] + cmd[1:]
    subprocess.run(open_cmd, check=True)
    status_path = sock.replace(".sock", ".status")
    pid = None
    end = time.time() + 40
    while time.time() < end and pid is None and not focus["stolen"]:
        try:
            pid = json.loads(open(status_path).read())["pid"]
        except (OSError, ValueError, KeyError):
            time.sleep(0.1)
    if pid is None:
        focus["stop"] = True
        subprocess.run(["pkill", "-9", "-f", args.app_exe])
        return {"scenario": args.scenario, "method": args.method, "error": "no status/pid", "focus_stolen": focus["stolen"], "root": str(root)}
    proc = LSProc(pid)
    result = {"scenario": args.scenario, "method": args.method, "pid": proc.pid, "root": str(root)}
    try:
        if not wait_socket(sock, proc, 40):
            result["error"] = "socket never came up"
            return result
        if args.rom:
            result["rom_running"] = wait_running(sock, 20)
        time.sleep(args.settle)
        clients = []
        if "paused" in args.scenario:
            result["pause"] = send(sock, {"type": "PAUSE"}).get("success")
        if "clients" in args.scenario:
            for _ in range(3):
                c = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
                c.connect(sock)
                clients.append(c)
        spam_proc = None
        if "spam" in args.scenario:
            spam_proc = subprocess.Popen([sys.executable, str(HERE / "socket_spam.py"), sock],
                                         stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            time.sleep(1.0)
        if args.pre_quit_hook:
            subprocess.run(args.pre_quit_hook.replace("{pid}", str(proc.pid)), shell=True)
        result["children_before"] = children(proc.pid)
        settings_mtime0 = settings.stat().st_mtime
        t0 = time.time()
        if args.method == "terminate":
            for _attempt in range(25):
                r = subprocess.run([str(HERE / "terminate_app"), str(proc.pid)], capture_output=True, text=True)
                result["terminate"] = r.stdout.strip()
                if r.returncode == 0:
                    break
                time.sleep(0.2)
            t0 = time.time()
        elif args.method == "sigterm":
            proc.send_signal(signal.SIGTERM)
        elif args.method == "sigint":
            proc.send_signal(signal.SIGINT)
        elif args.method == "sighup":
            proc.send_signal(signal.SIGHUP)
        try:
            rc = proc.wait(args.timeout)
            result["exit_seconds"] = round(time.time() - t0, 2)
            result["returncode"] = rc
        except subprocess.TimeoutExpired:
            result["exit_seconds"] = None
            result["hung"] = True
            sample = root / "hang.sample.txt"
            subprocess.run(["sample", str(proc.pid), "3", "-file", str(sample)], capture_output=True)
            result["sample"] = str(sample)
            proc.kill()
            proc.wait(10)
        for c in clients:
            c.close()
        if spam_proc:
            spam_proc.kill()
    finally:
        focus["stop"] = True
        if proc.poll() is None:
            proc.kill()
        log.close()
    result["focus_stolen"] = focus["stolen"]
    time.sleep(args.crash_wait)
    result["new_crash_reports"] = sorted(crash_reports() - before_crash)
    result["socket_left"] = os.path.exists(sock)
    result["status_left"] = os.path.exists(sock.replace(".sock", ".status"))
    try:
        st = json.loads(settings.read_text(encoding="utf-8-sig"))
        result["settings_saved"] = settings.stat().st_mtime > settings_mtime0 and len(st) > 1  # rewritten after quit was sent
        result["settings_oracle"] = st.get("Oracle", {}).get("AutoStartGateway")
    except Exception as ex:  # noqa
        result["settings_saved"] = f"unreadable: {ex}"
    result["children_left"] = [c for c in result.get("children_before", []) if os.path.exists(f"/proc/{c}") or subprocess.run(["kill", "-0", str(c)], capture_output=True).returncode == 0]
    ok = (not result.get("hung") and result.get("returncode") is not None and not result["new_crash_reports"] and not focus["stolen"]
          and not result["socket_left"] and result.get("settings_saved") is True)
    result["ok"] = ok
    return result


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--app-exe", required=True)
    ap.add_argument("--rom")
    ap.add_argument("--scenario", default="idle")
    ap.add_argument("--method", default="terminate", choices=["terminate", "sigterm", "sigint", "sighup"])
    ap.add_argument("--timeout", type=float, default=15)
    ap.add_argument("--settle", type=float, default=2)
    ap.add_argument("--crash-wait", type=float, default=3)
    ap.add_argument("--workdir", default=str(HERE / "runs"))
    ap.add_argument("--seed-profile")
    ap.add_argument("--pre-quit-hook")
    ap.add_argument("--repeat", type=int, default=1)
    args = ap.parse_args()
    Path(args.workdir).mkdir(parents=True, exist_ok=True)
    results = []
    for i in range(args.repeat):
        r = run(args)
        r["iteration"] = i
        print(json.dumps(r), flush=True)
        results.append(r)
        if r.get("focus_stolen"):
            print("ABORT: test app took focus", flush=True)
            sys.exit(3)
    passed = sum(1 for r in results if r.get("ok"))
    print(f"SUMMARY scenario={args.scenario} method={args.method} passed={passed}/{len(results)}", flush=True)


if __name__ == "__main__":
    main()
