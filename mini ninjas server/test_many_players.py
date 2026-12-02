"""Can one server actually hold a crowd? Ten players, counted off the wire.

The author: "why does it limit how manny players i can add? why cant i add 100 players if i want too ...
in 1 server".

The old cap was 8 and it was already a lie: a snapshot carries every OTHER player's whole state --
position, facing, speed, which ninja, seventeen animation fields -- so a row is 250-350 bytes and
the sender dropped anything over one 1200-byte datagram IN SILENCE. Past about four players the
snapshots stopped arriving and a session would have looked frozen with nothing said anywhere.

So this test joins ten players, gives each a FAT state (every animation field a real client sends),
and checks:

    1. every player is in the snapshot a client receives -- all nine others, reassembled;
    2. it really was split: more than one chunk, with `more` on all but the last;
    3. no single datagram exceeded the MTU limit;
    4. and a single chunk on its own would NOT have carried them all, which is what proves the
       reassembly is load-bearing rather than decorative.

    python test_many_players.py [exe]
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
PORT = 27991
PLAYERS = 10

# what a real client sends: the routing fields plus everything the clone needs
ANIM = ["clip", "frame", "seg", "seg_seq", "clip_key", "seg_key", "cf", "cr", "co",
        "sf", "sr", "so", "ci", "si", "ak", "wb", "vid"]

fails = []


def check(label, ok, detail=""):
    print(("  PASS  " if ok else "  FAIL  ") + label + (("   " + detail) if detail else ""))
    if not ok:
        fails.append(label)


def join(name):
    s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    s.settimeout(2.0)
    s.sendto(json.dumps({"t": "join", "name": name}).encode(), ("127.0.0.1", PORT))
    try:
        r = json.loads(s.recvfrom(4096)[0].decode())
    except socket.timeout:
        s.close()
        return None
    if r.get("t") != "joined":
        s.close()
        return None
    return {"sock": s, "pid": r["pid"], "key": r["key"]}


def send_fat_pos(c, i):
    msg = {"t": "pos", "pid": c["pid"], "key": c["key"],
           "p": [1000.0 + i, 2105.0, 3000.0 + i], "h": 1.5, "speed": 40.0,
           "prim": 4779, "pe": [1000.0 + i, 2110.0, 3000.0 + i]}
    for n, f in enumerate(ANIM):
        msg[f] = 1000000 + n * 7 + i          # realistic magnitudes: keys are 32-bit hashes
    c["sock"].sendto(json.dumps(msg).encode(), ("127.0.0.1", PORT))


def main() -> int:
    proc = subprocess.Popen([EXE, "--name", "crowd", "--port", str(PORT),
                             "--max", str(PLAYERS + 2), "--tick", "20", "--levels", "x"],
                            stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
    clients = []
    try:
        time.sleep(1.2)
        for i in range(PLAYERS):
            c = join("p%d" % i)
            if c:
                clients.append(c)
        check("ten players can be in one server", len(clients) == PLAYERS,
              "%d joined" % len(clients))
        if not clients:
            return 1

        # everyone reports a full state, twice, so no row is missing for want of an update
        for _ in range(2):
            for i, c in enumerate(clients):
                send_fat_pos(c, i)
            time.sleep(0.2)

        # ---- collect one whole snapshot on the first client, the way the game's client does
        me = clients[0]
        me["sock"].settimeout(2.0)
        chunks, sizes, rows = [], [], {}
        deadline = time.time() + 4.0
        started = False
        while time.time() < deadline:
            try:
                data, _ = me["sock"].recvfrom(65535)
            except socket.timeout:
                break
            msg = json.loads(data.decode())
            if msg.get("t") != "snap":
                continue
            # wait for the start of a fresh snapshot before counting
            if not started:
                if msg.get("more"):
                    started = True
                else:
                    continue                  # a single-chunk snapshot: keep looking for a split
                    # (with ten fat players there will be one)
            sizes.append(len(data))
            chunks.append(msg)
            for p in msg.get("players") or []:
                rows[p["pid"]] = p
            if not msg.get("more"):
                break

        check("the snapshot arrives in more than one piece", len(chunks) > 1,
              "%d chunk(s), sizes %s" % (len(chunks), sizes))
        check("every chunk but the last says `more`",
              all(c.get("more") for c in chunks[:-1]) and not chunks[-1].get("more"),
              "flags %s" % [bool(c.get("more")) for c in chunks])
        check("no datagram is over the MTU limit", all(n <= 1200 for n in sizes),
              "largest %d bytes" % (max(sizes) if sizes else 0))
        check("reassembled, the client sees every other player",
              len(rows) == PLAYERS - 1,
              "%d of %d others" % (len(rows), PLAYERS - 1))
        # ⚠ the point: one chunk alone is NOT enough, so reassembly is load-bearing
        first = len((chunks[0].get("players") or [])) if chunks else 0
        check("one chunk alone would NOT have carried them all", first < PLAYERS - 1,
              "the first chunk held %d of %d" % (first, PLAYERS - 1))

        # and the fat fields survive the trip
        sample = next(iter(rows.values())) if rows else {}
        check("the animation fields are relayed with them",
              all(f in sample for f in ANIM),
              "%d of %d fields present" % (sum(1 for f in ANIM if f in sample), len(ANIM)))

        info = None
        probe = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        probe.settimeout(1.5)
        probe.sendto(b'{"t":"hello"}', ("127.0.0.1", PORT))
        try:
            info = json.loads(probe.recvfrom(4096)[0].decode())
        except socket.timeout:
            pass
        probe.close()
        check("the server reports the crowd", bool(info) and info.get("players") == PLAYERS,
              "players=%s max=%s" % ((info or {}).get("players"), (info or {}).get("max")))

        out = ""
        check("the server never said a packet was too big",
              "too big for one datagram" not in (out or ""), "")
    finally:
        for c in clients:
            try:
                c["sock"].close()
            except OSError:
                pass
        proc.terminate()
        try:
            out = proc.communicate(timeout=5)[0] or ""
        except subprocess.TimeoutExpired:
            proc.kill()
            out = ""
        if "too big for one datagram" in out:
            print("  FAIL  the server reported an oversized packet")
            print("        " + [l for l in out.splitlines() if "too big" in l][0])
            fails.append("oversized packet")
        reg = os.path.join(os.environ.get("LOCALAPPDATA", ""), "MiniNinjasMP", "servers")
        for f in (os.listdir(reg) if os.path.isdir(reg) else []):
            if not f.endswith(".json"):
                continue
            try:
                with open(os.path.join(reg, f), encoding="utf-8-sig") as fh:
                    if int(json.load(fh).get("port") or 0) == PORT:
                        os.remove(os.path.join(reg, f))
            except (OSError, ValueError):
                pass

    print("\n%d check(s) failed" % len(fails))
    return 1 if fails else 0


if __name__ == "__main__":
    raise SystemExit(main())
