"""Does the session really tick at the rate it says? Counted off the wire.

The author asked for a tick-rate setting, and then: "it does not look like tickrate is 20 or whatever you
said before". A number in a window is not evidence -- so this joins a server for real and COUNTS
the snapshots it sends in a second, at three different rates.

It also checks the rate is advertised, because that is what the clients use: each copy sends its
own position at the session's rate, and the clone interpolates across that interval. A server that
ticks at 30 while telling everyone 20 would look like a smoothing bug forever.

    python test_tick.py [exe]
"""
from __future__ import annotations

import json
import os
import socket
import subprocess
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
EXE = sys.argv[1] if len(sys.argv) > 1 else os.path.join(HERE, "MiniNinjasServer.exe")

fails = []


def check(label, ok, detail=""):
    print(("  PASS  " if ok else "  FAIL  ") + label + (("   " + detail) if detail else ""))
    if not ok:
        fails.append(label)


def ask(port, obj, timeout=1.5):
    s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    s.settimeout(timeout)
    try:
        s.sendto(json.dumps(obj).encode(), ("127.0.0.1", port))
        return json.loads(s.recvfrom(4096)[0].decode())
    except (socket.timeout, ValueError):
        return None
    finally:
        s.close()


def measure(port, hz):
    """Join, hold the slot, and count the snapshots that arrive in one second."""
    s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    s.settimeout(1.0)
    try:
        s.sendto(json.dumps({"t": "join", "name": "ratecheck"}).encode(), ("127.0.0.1", port))
        joined = json.loads(s.recvfrom(4096)[0].decode())
        check("the session says what rate it runs at (%d/s)" % hz, joined.get("tick") == hz,
              "joined carries tick=%s" % joined.get("tick"))
        # a position so the slot is held and snapshots keep coming
        s.sendto(json.dumps({"t": "pos", "pid": joined["pid"], "key": joined["key"],
                             "p": [1, 2, 3]}).encode(), ("127.0.0.1", port))

        # ⚠ Count over a WHOLE second from the first snapshot, not from now: starting the clock
        # mid-interval costs up to one tick and reads as the rate being low.
        got = 0
        start = None
        while True:
            try:
                data, _ = s.recvfrom(4096)
            except socket.timeout:
                break
            if json.loads(data.decode()).get("t") != "snap":
                continue
            now = time.time()
            if start is None:
                start = now
                continue
            got += 1
            if now - start >= 1.0:
                break
        return got
    finally:
        s.close()


def main() -> int:
    for hz, port in ((20, 27981), (10, 27982), (40, 27983), (64, 27985)):
        proc = subprocess.Popen([EXE, "--name", "rate %d" % hz, "--port", str(port),
                                 "--tick", str(hz), "--levels", "x"],
                                stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
        try:
            time.sleep(1.2)
            info = ask(port, {"t": "hello"})
            check("hello reports the rate (%d/s)" % hz, bool(info) and info.get("tick") == hz,
                  "info tick=%s" % (info or {}).get("tick"))
            got = measure(port, hz)
            # A tick or two of wobble is normal. ⚠ This used to allow 20% off, and so let "40" pass at 33:
            # the server never sent more than 32 (2026-12-16: FineTimer, and counting from when it was due).
            ok = abs(got - hz) <= 3
            check("it sends about %d snapshots a second" % hz, ok,
                  "counted %d" % got)
        finally:
            proc.terminate()
            try:
                proc.communicate(timeout=5)
            except subprocess.TimeoutExpired:
                proc.kill()

    # the registry entry carries it too, so the in-game browser can show it
    port = 27984
    proc = subprocess.Popen([EXE, "--name", "rate reg", "--port", str(port), "--tick", "33",
                             "--levels", "x"], stdout=subprocess.PIPE,
                            stderr=subprocess.STDOUT, text=True)
    try:
        time.sleep(1.2)
        reg = os.path.join(os.environ.get("LOCALAPPDATA", ""), "MiniNinjasMP", "servers")
        found = None
        for f in os.listdir(reg):
            if not f.endswith(".json"):
                continue
            with open(os.path.join(reg, f), encoding="utf-8-sig") as fh:
                e = json.load(fh)
            if e.get("port") == port:
                found = e
                break
        check("the registry entry carries the rate", bool(found) and found.get("tick") == 33,
              "entry tick=%s" % (found or {}).get("tick"))
    finally:
        proc.terminate()
        try:
            proc.communicate(timeout=5)
        except subprocess.TimeoutExpired:
            proc.kill()

    # ⚠ A terminated process runs no cleanup on Windows, so its registry entry is left behind. It
    # goes stale within twelve seconds and the browser ignores it, but four leftovers per run is
    # how that folder ended up holding twenty-one dead servers.
    reg = os.path.join(os.environ.get("LOCALAPPDATA", ""), "MiniNinjasMP", "servers")
    swept = 0
    for f in (os.listdir(reg) if os.path.isdir(reg) else []):
        if not f.endswith(".json"):
            continue
        try:
            with open(os.path.join(reg, f), encoding="utf-8-sig") as fh:
                entry = json.load(fh)
            if int(entry.get("port") or 0) in (27981, 27982, 27983, 27984, 27985):
                os.remove(os.path.join(reg, f))
                swept += 1
        except (OSError, ValueError):
            pass
    if swept:
        print("  (cleared %d entry/entries this test left behind)" % swept)

    print("\n%d check(s) failed" % len(fails))
    return 1 if fails else 0


if __name__ == "__main__":
    raise SystemExit(main())
