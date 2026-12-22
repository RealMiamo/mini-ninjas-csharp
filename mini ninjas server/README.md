# Mini Ninjas session server

`MiniNinjasServer.exe` — the server the game's own `servers` browser joins. Its source is in
[`src/`](src/) beside it, so the thing that runs and the thing it was built from never drift apart.

The window holds a **list of servers**, the way the Mod Studio panel did. Each row says whether it
is on or off, which port it is on, how many players are in it and what level it is running, and the
buttons act on the row you picked. Several can be on at once: each one is its own socket, its own
port and its own entry in the browser's list.

Press **New server**, set it up below, press **Start**. In each game copy press `C`, type `servers`,
then `join 1`.

* **New server** — adds a row, off, on "any free port" so two servers never collide.
* **Start / Stop** — that row only. Stopping also takes it off the browser's list.
* **Server name / Players** — how it shows up in the in-game browser, and how many slots (up to
  100). A running server keeps the name it started with, so these are editable only while it is off.

  ⚠ **What a big number costs.** This is a relay: every player's snapshot carries every other
  player, so the traffic grows with the SQUARE of the count — at 20 updates/s and ~300 bytes a row,
  4 players is about 72 KB/s and 100 would be ~600 MB/s, which no machine will do. Around sixteen
  is where one machine stops being comfortable. Going properly higher needs the server to send each
  player only the players *near* them, which is not built, and the game needs a clone per remote
  player, which is its own ceiling.
* **Port** — `0` (shown as `any`) means it picks a free one. **Change port** moves a running server;
  anyone connected has to join again, because the game sends to the address it joined on.
* **Updates/s** — how many snapshots a second the session sends: how often a remote player's
  position changes at all, and therefore how much there is to smooth over. 5 to 64, 20 is the default
  (the online server runs at 64; 8 players at 64 measured about 6 Mbit/s of upload and 1% of a core, samurai not counted);
  **Change rate** moves a running session and tells everyone in it. The clients follow it — each
  copy sends its own position at this rate and interpolates the other player across this interval,
  so there is one number rather than three that have to agree.
* **Level** — the same list the launcher and Mod Studio show: every zip under
  `<game>\Scenes\Locations\<code>\` except the shipped `C##` chapters. The box is editable, so a
  shipped chapter (`C01`) can be typed in. **Change level** on a running server tells everyone in
  the session; on a stopped one it sets what it will start on.
* **Game copies / Launch copies** — opens that many game copies. It is **not tied to the server
  list**: if a running server happens to be picked they join it straight away, and otherwise they
  just open, with the in-game browser (`C` -> `servers` -> `join 1`) to pick one later. It runs the launcher's own hook worker
  (one worker spawns every copy — two workers kill each other's game), so the copies get the
  second-instance renaming, the forced window, background play, and `--mp` to join by themselves.
  It needs a Python with **frida** installed; it finds one on the first click (and says which), or
  says what is missing. `MNMP_PYTHON` overrides the choice.
* **Game folder** — found by itself; **Rescan levels** picks up a level you have just built.
* **Delete** — turns that server off, takes it off the browser's list, removes the row, and clears
  the leftover entries a crashed copy left behind.

The list is remembered in `server-settings.json` next to the exe, so the servers you made are still
there next time.

## Watching one server

**Players & traffic >>** swaps the lower half of the window from editing the picked server to
watching it, and **<< Server settings** swaps back. Everything there is about that one row — never
a mix of every server at once.

* **Players** — slot, name, address, the position they last sent, facing, speed, how long since
  they were last heard from, and how many fields their updates carry.
* **The traffic box** — every packet in and out of *that* server, with the time, the direction and
  which player it was.
* **show the 20/s position + snapshot packets** — off by default, because position updates and
  snapshots are 20 a second per player and would bury everything else. The counters at the bottom
  (`N/s in, N/s out`) still count them while they are hidden.
* **pause** freezes the box without stopping the recording; **Clear** empties it.

It is built to be free when nobody is looking: a server only formats packet lines while its view is
open, lines go into a bounded queue the window drains on its own timer, and the socket thread never
waits for the UI. With the view closed the whole thing costs one `if` per packet.

⚠ **The level is the server's to set, not a client's.** A `level` message from a client is refused
and logged with its address. The session moves when this window says so — that is what makes the
in-game browser's answer trustworthy.

It also runs headless, which is what the wire test drives:

    MiniNinjasServer.exe --name "room" --port 27971 --levels "a,b" [--max 4] [--tick 20]

## Tests

    python test_server.py                 # 17 checks: the wire format, two slots, the registry
    python test_tick.py                   # 10 checks: the update rate, COUNTED off the wire
    python test_many_players.py           #  9 checks: ten players in one server, split snapshots
    powershell -File test_gui.ps1         # 45 checks: every button clicked for real

`test_server.py` covers the one thing this server does differently from the Python one it replaced:
it relays `pos` fields it has never heard of, verbatim. Every animation field added to the clients
used to mean editing the server too, and a field forgotten there looked exactly like a feature that
silently did not work.

`test_gui.ps1` clicks the real window through UI Automation and then asks the *socket* whether each
button did what it claimed — a window that opens is not a window that works. It runs two servers at
once on purpose: stopping one must leave the other answering, which is the whole point of a list.

⚠ It never types. UIA's `SetValue` writes the text a `NumericUpDown` is showing without the control
ever parsing it, so the port read back as the old number — intermittently, which is worse than
never. The port is driven by the spinner's own Up button and by letting a server pick a free one.

It also joins a server for real and sends it a position, so the player view and the traffic box are
checked against actual packets rather than against themselves.

`test_many_players.py` is why the cap could be raised at all. A snapshot carries every other
player's whole state, so a row is 250-350 bytes and nine others take **three** datagrams — and the
sender used to DROP anything over one, silently. Past about four players the snapshots simply
stopped arriving. They are now split with `more: true` on every chunk but the last (the last is sent
even when empty, because that is what tells a client who has left), the clients reassemble, and an
oversized packet is reported instead of vanishing.

`test_tick.py` joins for real and counts the snapshots that arrive in a second, at 10, 20 and 40
updates/s. A number in a window is not evidence — and the rate has to be both *advertised* and
*true*, because the clients size their smoothing from what the server claims. One that ticks at 30
while reporting 20 would look like a smoothing bug for ever.

⚠ It never touches `server-settings.json` either: it points the app at a scratch file through
`MNMP_SETTINGS`, and it **refuses to run while a server window is open**. It used to move the real
settings file aside and restore it, which collided with a window actually in use — the restore
brought back a level that had been changed away from, and a player loaded into it and fell through
the terrain.

## Build

    dotnet publish src/MiniNinjasServer.csproj -c Release -o .

Self-contained, single file, **never trimmed** (WinForms resolves controls reflectively; a trimmed
build starts, shows nothing and exits).

## The online server (`online/`)

The same session code without the window, for a Linux machine that is always on. It is on the list the game's Servers
page reads, and lets in only players with a ticket from the launcher's service (admins only, until one opens it on the
launcher's Admin page). `online/put_server.py <address>` puts it on its machine; `python test_online.py <exe>` checks it.
The plan is docs/hosting_plan.md, step 9. This window's own servers and LAN need no account, as before.
