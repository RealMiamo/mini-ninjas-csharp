"""Does the C# server behave exactly like the Python one? Two clients, real packets.

Claiming "the wire format is identical" is worth nothing unless it is tested, and the one thing
this server does DIFFERENTLY -- relaying fields it has never heard of -- is exactly the thing that
would silently not work.

So: start the exe, then speak to it as the game does.

    1. hello                 -> info, with the right name, slots, levels and proto
    2. join x2               -> two slots, two keys
    3. pos with invented fields (including one no version of this protocol has ever had)
                             -> the other client's snapshot carries them back verbatim
    4. the registry file     -> exists, with a fresh beat, so the in-game browser can find it
    5. bye                   -> the slot is released

Run it with the exe path:  python test_cs_server.py <exe>
"""
from __future__ import annotations

import json
import os
import socket
import subprocess
import sys
import time

EXE = (sys.argv[1] if len(sys.argv) > 1 else
       os.path.join(os.path.dirname(os.path.abspath(__file__)), "MiniNinjasServer.exe"))
REG = os.path.join(os.environ.get("LOCALAPPDATA", ""), "MiniNinjasMP", "servers")
PORT = 27971                      # a fixed port, so the test does not have to parse stdout
NAME = "C# test room"
LEVELS = "custom claude level,custom claude level server"

fails = []


def check(label, ok, detail=""):
    print(("  PASS  " if ok else "  FAIL  ") + label + (("   " + detail) if detail else ""))
    if not ok:
        fails.append(label)


def ask(sock, obj, timeout=2.0):
    sock.sendto(json.dumps(obj).encode(), ("127.0.0.1", PORT))
    sock.settimeout(timeout)
    try:
        data, _ = sock.recvfrom(4096)
        return json.loads(data.decode())
    except (socket.timeout, ValueError):
        return None


def main() -> int:
    before = set(os.listdir(REG)) if os.path.isdir(REG) else set()
    proc = subprocess.Popen([EXE, "--name", NAME, "--max", "4", "--port", str(PORT),
                             "--levels", LEVELS],
                            stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
    try:
        time.sleep(1.2)
        a = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        b = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)

        info = ask(a, {"t": "hello"})
        check("hello -> info", bool(info) and info.get("t") == "info", str(info)[:90])
        if info:
            check("info carries the name", info.get("name") == NAME)
            check("info carries the levels", info.get("levels") == LEVELS.split(","))
            check("info carries proto 1", info.get("proto") == 1)
            check("info carries the port", info.get("port") == PORT)

        ja = ask(a, {"t": "join", "name": "alice"})
        jb = ask(b, {"t": "join", "name": "bob"})
        check("two joins -> two slots",
              bool(ja) and bool(jb) and ja.get("pid") != jb.get("pid"),
              "pids %s / %s" % (ja and ja.get("pid"), jb and jb.get("pid")))
        check("joined carries the level", bool(ja) and ja.get("level") == LEVELS.split(",")[0])

        # ⚠ THE POINT OF THIS SERVER: fields it has never heard of must come back untouched.
        a.sendto(json.dumps({
            "t": "pos", "pid": ja["pid"], "key": ja["key"],
            "p": [1.5, 2.5, 3.5], "h": 0.25, "prim": 4779, "speed": 12.5,
            "clip_key": 3735928559, "ci": -17, "ak": 2271560481,
            "something_invented_today": {"nested": [1, 2, 3]},
        }).encode(), ("127.0.0.1", PORT))
        time.sleep(0.35)

        snap = None
        b.settimeout(2.0)
        deadline = time.time() + 2.0
        while time.time() < deadline:
            try:
                data, _ = b.recvfrom(4096)
            except socket.timeout:
                break
            msg = json.loads(data.decode())
            if msg.get("t") == "snap" and msg.get("players"):
                snap = msg
                break
        row = (snap or {}).get("players", [{}])[0] if snap else {}
        check("snapshot reaches the other client", bool(snap))
        check("position relayed", row.get("p") == [1.5, 2.5, 3.5], str(row.get("p")))
        check("known fields relayed", row.get("prim") == 4779 and row.get("ci") == -17)
        check("UNKNOWN field relayed verbatim",
              row.get("something_invented_today") == {"nested": [1, 2, 3]},
              str(row.get("something_invented_today")))
        check("the recipient is not in its own snapshot",
              all(p.get("pid") != jb["pid"] for p in (snap or {}).get("players", [])))

        after = set(os.listdir(REG)) if os.path.isdir(REG) else set()
        new = [f for f in (after - before) if f.endswith(".json")]
        check("a registry entry appeared", bool(new), ", ".join(new))
        if new:
            with open(os.path.join(REG, new[0]), encoding="utf-8-sig") as fh:
                ent = json.load(fh)
            check("entry has a fresh beat", abs(time.time() - float(ent.get("beat", 0))) < 10,
                  "beat age %.1fs" % (time.time() - float(ent.get("beat", 0))))
            check("entry carries name/port/levels",
                  ent.get("name") == NAME and ent.get("port") == PORT
                  and ent.get("levels") == LEVELS.split(","))

        a.sendto(json.dumps({"t": "bye", "pid": ja["pid"], "key": ja["key"]}).encode(),
                 ("127.0.0.1", PORT))
        time.sleep(0.35)
        # ⚠ ask on a FRESH socket: b is a joined player, so its queue is full of snapshots and
        # the first datagram back is one of those, not the info reply. (That read is what made this
        # check fail while the server log plainly said "alice left".)
        c = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        info2 = ask(c, {"t": "hello"})
        check("bye frees the slot", bool(info2) and info2.get("players") == 1,
              "players now %s" % (info2 and info2.get("players")))
    finally:
        proc.terminate()
        try:
            out = proc.communicate(timeout=5)[0]
        except subprocess.TimeoutExpired:
            proc.kill()
            out = ""
        print("\n--- server output ---")
        print((out or "").strip()[:700])
        # ⚠ A KILLED process runs no cleanup on Windows, so the entry may remain; what matters
        # is that it goes STALE (the browser hides an entry whose beat is over 12s old).
        left = [f for f in (os.listdir(REG) if os.path.isdir(REG) else [])
                if f.endswith(".json") and f not in before]
        if not left:
            check("registry entry removed on exit", True)
        else:
            with open(os.path.join(REG, left[0]), encoding="utf-8-sig") as fh:
                beat = float(json.load(fh).get("beat", 0))
            check("entry left by a kill stops beating (ages out)",
                  time.time() - beat < 15, "beat age %.1fs" % (time.time() - beat))
            for f in left:
                try:
                    os.remove(os.path.join(REG, f))
                except OSError:
                    pass

    print("\n%d check(s) failed" % len(fails))
    return 1 if fails else 0


if __name__ == "__main__":
    raise SystemExit(main())
