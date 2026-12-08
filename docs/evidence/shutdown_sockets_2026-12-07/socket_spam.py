#!/usr/bin/env python3
"""Continuously issue socket commands (persistent connection) until killed."""
import json, socket, sys, time

path = sys.argv[1]
cmds = [{"type": "PING"}, {"type": "STATE"}, {"type": "READ", "addr": "0x7E0010"},
        {"type": "CPU"}, {"type": "SCREENSHOT"}, {"type": "READBLOCK", "addr": "0x7E0000", "len": "256"}]
while True:
    try:
        s = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
        s.settimeout(2)
        s.connect(path)
        f = s.makefile("rb")
        i = 0
        while True:
            s.sendall((json.dumps(cmds[i % len(cmds)]) + "\n").encode())
            if not f.readline():
                break
            i += 1
    except OSError:
        time.sleep(0.05)
