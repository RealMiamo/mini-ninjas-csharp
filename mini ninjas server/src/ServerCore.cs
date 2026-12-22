// The session server itself: sockets, slots, snapshots, the registry entry. No UI in here.
//
// Split out of the single-file version so the same logic serves the window and the headless mode.
// Everything that has to agree with the game lives here and nowhere else:
//
//   * the wire format, byte-for-byte the Python server's (Tools/mp/protocol.py) -- the game copies
//     and the in-game `servers` browser cannot tell the difference;
//   * the registry files in %LOCALAPPDATA%\MiniNinjasMP\servers, which is how the browser finds a
//     session with nothing to sign up for;
//   * the LAN discovery answer on 27960.
//
// It does NOT know the names of the fields a client sends in `pos`. Whatever arrives beyond the
// routing fields is kept and handed to everyone else verbatim. That is deliberate: every animation
// field added to the clients (the clip key, the data offset, the directory index, the anchor key)
// used to mean editing the server in three places, and a field forgotten in one of them looked
// exactly like a feature that silently did not work.

using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MiniNinjas.Mp;

public static class Protocol
{
    public const int Proto = 1;
    public const int MaxPacket = 1200;          // one datagram; a snapshot is split to fit
    /// <summary>As many as the window will offer. A relay sends every player to every player, so
    /// the traffic is N*(N-1) rows a tick -- about sixteen is where one machine stops being
    /// comfortable, long before this number. It is a limit, not a recommendation.</summary>
    public const int MaxPlayers = 100;
    public const int TickHz = 20;               // the DEFAULT; each session carries its own
    public const int MinTickHz = 5;
    public const int MaxTickHz = 64;            // The author 2026-12-16: "we would need 64 tick"
    public const double PlayerTimeout = 5.0;    // a crashed copy must not hold a slot
    public const double Heartbeat = 2.0;        // how often the registry entry is refreshed
    public const int DiscoveryPort = 27960;
    public static readonly byte[] DiscoveryMagic = Encoding.ASCII.GetBytes("MNMP?");
}

/// <summary>
/// Who may join an ONLINE server (online/OnlineGate.cs). A server without one lets anybody in: this PC's and
/// the home network's need no account, ever.
/// </summary>
public interface IJoinGate
{
    /// <summary>
    /// Whose ticket is it? Answers once, at once or later from another thread; says nothing while the same ticket
    /// is being asked about already. ⚠ Must not wait: it is called on the socket's thread.
    /// </summary>
    void Ask(IPEndPoint from, string ticket, Action<JoinVerdict> answer);
}

/// <param name="Why">What the player is told when they don't get in.</param>
/// <param name="NewTicket">A new ticket may work (this one is unknown or used up).</param>
public sealed record JoinVerdict(bool In, string Account = "", string Name = "", bool Admin = false, string Why = "", bool NewTicket = false);

public sealed class Player
{
    public required string Name { get; init; }
    /// <summary>Their account, on an online server; "" everywhere else.</summary>
    public string Account { get; init; } = "";
    public required string Key { get; init; }
    public IPEndPoint Addr { get; set; } = new(IPAddress.Any, 0);
    public double Seen { get; set; }
    /// <summary>The server's own samurai copy (heavy AI): never shown, owns every samurai.</summary>
    public bool Brain { get; set; }
    /// <summary>Whatever the client sent in `pos` -- field names unknown to this server.</summary>
    public Dictionary<string, JsonNode?> State { get; } = new();
    /// <summary>The hits this copy has told of ("ehit": its own number -> the health after, -1 = not counted).</summary>
    public Dictionary<long, double> Hits { get; } = new();
    private readonly Queue<long> _hitOrder = new();
    public void RememberHit(long n, double hp)
    {
        if (!Hits.TryAdd(n, hp)) return;
        _hitOrder.Enqueue(n);
        while (_hitOrder.Count > 600) Hits.Remove(_hitOrder.Dequeue());
    }
}

/// <summary>One server's whole state. Guarded by its own lock: the UI reads it while the socket
/// thread writes it.</summary>
public sealed class Session
{
    private static readonly string[] RoutingFields = { "t", "pid", "key" };

    public string Id { get; } = Guid.NewGuid().ToString("N")[..12];
    public string Name { get; set; }
    public int Max { get; set; }
    public string Mod { get; set; }
    public List<string> Levels { get; }
    public string Level { get; set; }
    /// <summary>Snapshots per second. The clients are told, so they send at the same rate and size
    /// their interpolation buffer from it -- a smooth remote player needs to know the interval it
    /// is interpolating across.</summary>
    public int TickHz { get; set; } = Protocol.TickHz;
    public long Tick { get; set; }
    /// <summary>Console commands every player runs when they join, one per line (the window's
    /// "Server rules" editor). Sent in the joined reply, and to everyone when it changes.</summary>
    public string Rules { get; set; } = "";
    public Dictionary<int, Player> Players { get; } = new();
    public int? BrainPid => Players.FirstOrDefault(kv => kv.Value.Brain).Key is var k && k != 0 ? k : null;
    public object Gate { get; } = new();

    public Session(string name, int max, string mod, IEnumerable<string> levels)
    {
        Name = name;
        Max = Math.Clamp(max, 1, Protocol.MaxPlayers);
        Mod = mod;
        Levels = levels.Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => l.Trim()).ToList();
        Level = Levels.Count > 0 ? Levels[0] : "";
    }

    public static double Now => (DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds;

    public int? SlotOf(IPEndPoint addr)
    {
        foreach (var (pid, pl) in Players)
            if (pl.Addr.Equals(addr)) return pid;
        return null;
    }

    public int? Join(IPEndPoint addr, string? name, string account = "")
    {
        // ⚠ A client that re-asks (its `joined` was lost, or two asks were in flight) must get the
        // SAME slot back. Handing it a second one locks the other copy out of the session.
        if (SlotOf(addr) is int held)
        {
            Players[held].Seen = Now;
            return held;
        }
        for (var pid = 1; pid <= Max; pid++)
        {
            if (Players.ContainsKey(pid)) continue;
            var nm = string.IsNullOrWhiteSpace(name) ? "player" : name!.Trim();
            if (nm.Length > 24) nm = nm[..24];
            Players[pid] = new Player
            {
                Name = nm, Key = Guid.NewGuid().ToString("N")[..8], Addr = addr, Seen = Now, Account = account,
            };
            return pid;
        }
        return null;
    }

    /// <summary>
    /// Everything stands again: samurai, barrels, doors. For an always-on server once everybody has left, or the
    /// next player walks into a level somebody else emptied yesterday.
    /// </summary>
    public void Fresh()
    {
        foreach (var lvl in EnemyLevels()) RespawnEnemies(lvl);     // (a new epoch: an old copy's reports don't count)
        _breaks.Clear();
        _doors.Clear();
        _anims.Clear();
        _animAt.Clear();
        _owners.Clear();
        _near.Clear();
        Worlds.Clear();
    }

    public bool Holds(int pid, string? key) =>
        key is not null && Players.TryGetValue(pid, out var pl) && pl.Key == key;

    public List<int> Expire()
    {
        var now = Now;
        var gone = Players.Where(kv => now - kv.Value.Seen > Protocol.PlayerTimeout)
                          .Select(kv => kv.Key).ToList();
        foreach (var pid in gone) Players.Remove(pid);
        return gone;
    }

    public void ApplyPos(Player pl, JsonObject msg)
    {
        foreach (var (k, v) in msg)
        {
            if (Array.IndexOf(RoutingFields, k) >= 0) continue;
            pl.State[k] = v?.DeepClone();
        }
        pl.Seen = Now;
    }

    // ── shared samurai health: per game level index, the LOWEST health any copy reported ────────
    //
    // ⚠ AN EPOCH PER LEVEL. A respawn bumps it and forgets the table, and a report carrying an older
    // epoch is ignored -- so a hit sent just before the respawn cannot kill a fresh samurai.
    private readonly Dictionary<int, (int Ep, Dictionary<long, (long Prim, double Hp)> Hp)> _enemies = new();

    public IEnumerable<int> EnemyLevels() => _enemies.Keys.ToList();

    /// <summary>The server's own samurai, per game level (ServerSamurai.cs).</summary>
    public Dictionary<int, SamuraiWorld> Worlds { get; } = new();

    /// <summary>Merge one copy's report; true when anything got lower.</summary>
    public bool MergeEnemies(int lvl, int ep, List<double> vals)
    {
        if (!_enemies.TryGetValue(lvl, out var t)) _enemies[lvl] = t = (0, new());
        if (ep != t.Ep) return false;
        bool changed = false;
        for (int i = 0; i + 2 < vals.Count; i += 3)
        {
            if (!double.IsFinite(vals[i]) || !double.IsFinite(vals[i + 2])) continue;
            long id = (long)vals[i], prim = (long)vals[i + 1];
            double hp = Math.Max(0, vals[i + 2]);
            if (t.Hp.TryGetValue(id, out var had) && had.Hp <= hp) continue;
            t.Hp[id] = (prim, hp);
            changed = true;
        }
        return changed;
    }

    /// <summary>
    /// One hit a player landed ("ehit"): THE SERVER TAKES THE HEALTH OFF, whoever hits. Until 2026-12-16
    /// every copy worked out the health by itself and the lowest number won, so two players hitting in
    /// the same moment counted as one hit, and only the damage reached the others -- not the hit.
    /// </summary>
    /// <param name="before">Its health before the hit on the copy that landed it: used for the first hit only.</param>
    /// <returns>Its health now, or null when there is nothing to hit (another epoch, or already dead).</returns>
    public double? HitEnemy(int lvl, int ep, long id, long prim, double drop, double before)
    {
        if (id <= 0 || !double.IsFinite(drop) || !double.IsFinite(before) || drop < 0) return null;
        if (!_enemies.TryGetValue(lvl, out var t)) _enemies[lvl] = t = (0, new());
        if (ep != t.Ep) return null;
        bool known = t.Hp.TryGetValue(id, out var had);
        if (known && (had.Hp <= 0 || had.Prim != prim)) return null;
        double hp = Math.Max(0, (known ? had.Hp : before) - drop);
        // a hit that took nothing (a stun, a sneeze) leaves the table as it was
        if (known || drop > 0) t.Hp[id] = (prim, hp);
        return hp;
    }

    public int RespawnEnemies(int lvl)
    {
        int ep = (_enemies.TryGetValue(lvl, out var t) ? t.Ep : 0) + 1;
        _enemies[lvl] = (ep, new());
        return ep;
    }

    // ── broken barrels / vases / tents: per game level index, the set any copy reported ────────
    //
    // A breakable is its Whole object's geom id (pool index + 1, the same in every copy that loaded the
    // level) and its model id as a guard. Once broken it stays broken for the session on that level.
    private readonly Dictionary<int, Dictionary<long, long>> _breaks = new();

    public IEnumerable<int> BreakLevels() => _breaks.Keys.ToList();

    /// <summary>Add one copy's breaks; true when any is new.</summary>
    public bool AddBreaks(int lvl, List<double> vals)
    {
        if (!_breaks.TryGetValue(lvl, out var t)) _breaks[lvl] = t = new();
        bool changed = false;
        for (int i = 0; i + 1 < vals.Count; i += 2)
        {
            if (!double.IsFinite(vals[i]) || !double.IsFinite(vals[i + 1])) continue;
            long id = (long)vals[i], prim = (long)vals[i + 1];
            if (id <= 0 || t.ContainsKey(id)) continue;
            t[id] = prim;
            changed = true;
        }
        return changed;
    }

    public List<(long Id, long Prim)> BreaksOf(int lvl) =>
        _breaks.TryGetValue(lvl, out var t) ? t.Select(kv => (kv.Key, kv.Value)).ToList() : new();

    /// <summary>Forget a level's breaks (everything stands again for copies that reload it).</summary>
    public int ResetBreaks(int lvl)
    {
        int n = _breaks.TryGetValue(lvl, out var t) ? t.Count : 0;
        _breaks.Remove(lvl);
        return n;
    }

    // ── opened doors: per game level index, which door (geom id) and the push that opened it ─────────
    //
    // The push decides which way it swings, so it is kept with the door. A door, once open, stays open
    // for the session on that level (doors never close in play).
    private readonly Dictionary<int, Dictionary<long, (long Prim, double X, double Y, double Z)>> _doors = new();

    public IEnumerable<int> DoorLevels() => _doors.Keys.ToList();

    /// <summary>Add one copy's openings; true when any door is new.</summary>
    public bool AddDoors(int lvl, List<double> v)
    {
        if (!_doors.TryGetValue(lvl, out var t)) _doors[lvl] = t = new();
        bool changed = false;
        for (int i = 0; i + 4 < v.Count; i += 5)
        {
            if (!double.IsFinite(v[i]) || !double.IsFinite(v[i + 2]) || !double.IsFinite(v[i + 3]) || !double.IsFinite(v[i + 4])) continue;
            long id = (long)v[i];
            if (id <= 0 || t.ContainsKey(id)) continue;                 // the FIRST push decides the swing
            t[id] = ((long)v[i + 1], v[i + 2], v[i + 3], v[i + 4]);
            changed = true;
        }
        return changed;
    }

    public List<(long Id, long Prim, double X, double Y, double Z)> DoorsOf(int lvl) =>
        _doors.TryGetValue(lvl, out var t) ? t.Select(kv => (kv.Key, kv.Value.Prim, kv.Value.X, kv.Value.Y, kv.Value.Z)).ToList() : new();

    // ── one-shot animations (sliding doors...): per level, the LAST start of each, in order ─────────
    //
    // A key is (kind, geom id). Every start gets the level's next sequence number, so a door opened,
    // closed and opened again plays back in that order on everyone, and ends where it ended here.
    private readonly Dictionary<int, (long Seq, Dictionary<(long Kind, long Id), (long Prim, long Msg, long Seq)> Rows)> _anims = new();

    private readonly Dictionary<(int, (long, long)), double> _animAt = new();

    public IEnumerable<int> AnimLevels() => _anims.Keys.ToList();

    public bool AddAnims(int lvl, List<double> v)
    {
        if (!_anims.TryGetValue(lvl, out var t)) _anims[lvl] = t = (0, new());
        long seq = t.Seq;
        bool changed = false;
        for (int i = 0; i + 3 < v.Count; i += 4)
        {
            if (!double.IsFinite(v[i]) || !double.IsFinite(v[i + 1])) continue;
            var key = ((long)v[i], (long)v[i + 1]);
            if (key.Item2 <= 0) continue;
            long m = (long)v[i + 3];
            // ⚠ THE SAME START TWICE IS ONE START: both players walking up to a door start it in their own
            // copy; a second, identical start would replay on the other and snap the door back mid-slide
            if (t.Rows.TryGetValue(key, out var had) && had.Msg == m
                && (had.Seq == seq || (_animAt.TryGetValue((lvl, key), out var at) && Now - at < 5))) continue;
            t.Rows[key] = ((long)v[i + 2], m, ++seq);
            _animAt[(lvl, key)] = Now;
            changed = true;
        }
        _anims[lvl] = (seq, t.Rows);
        return changed;
    }

    public List<(long Kind, long Id, long Prim, long Msg, long Seq)> AnimsOf(int lvl) =>
        _anims.TryGetValue(lvl, out var t)
            ? t.Rows.OrderBy(kv => kv.Value.Seq).Select(kv => (kv.Key.Kind, kv.Key.Id, kv.Value.Prim, kv.Value.Msg, kv.Value.Seq)).ToList()
            : new();

    // ── who runs each samurai: the SERVER decides (the author: "the server should be the host") ────────
    //
    // Each copy reports, twice a second, the samurai within range of its ninja ("enear"). A samurai
    // sticks with the player it is on; when another player in range has at least TWO fewer, one
    // moves over -- so 1 samurai never splits, 2 become 1+1, 3 become 2+1 ("spread evenly"). One
    // with nobody near keeps its owner (or the lowest player number). The owner's copy runs its AI.
    private readonly Dictionary<int, Dictionary<long, int>> _owners = new();
    private readonly Dictionary<int, Dictionary<long, Dictionary<int, (double Dist, double At)>>> _near = new();

    public void ReportNear(int lvl, int pid, List<double> vals)
    {
        if (!_near.TryGetValue(lvl, out var byId)) _near[lvl] = byId = new();
        var now = Now;
        for (int i = 0; i + 1 < vals.Count; i += 2)
        {
            if (!double.IsFinite(vals[i]) || !double.IsFinite(vals[i + 1])) continue;
            long id = (long)vals[i];
            if (!byId.TryGetValue(id, out var by)) byId[id] = by = new();
            by[pid] = (vals[i + 1], now);
        }
    }

    /// <summary>Re-decide the owners of one level; true when any changed.</summary>
    public bool AssignOwners(int lvl)
    {
        if (!_owners.TryGetValue(lvl, out var own)) _owners[lvl] = own = new();
        _near.TryGetValue(lvl, out var near);
        var now = Now;
        var ids = own.Keys.Union(near?.Keys ?? Enumerable.Empty<long>()).ToList();
        var people = Players.Where(kv => !kv.Value.Brain).Select(kv => kv.Key).ToList();
        int lowest = people.Count > 0 ? people.Min() : 0;
        var load = Players.Keys.ToDictionary(p => p, p => own.Values.Count(o => o == p));
        bool changed = false;

        void Give(long id, int to)
        {
            if (own.TryGetValue(id, out var was))
            {
                if (was == to) return;
                if (load.ContainsKey(was)) load[was]--;
            }
            own[id] = to;
            if (load.ContainsKey(to)) load[to]++;
            changed = true;
        }

        foreach (var id in ids)
        {
            var cands = new List<(int Pid, double Dist)>();
            if (near != null && near.TryGetValue(id, out var by))
                foreach (var (pid, r) in by)
                    if (Players.ContainsKey(pid) && now - r.At < 1.5) cands.Add((pid, r.Dist));
            bool hasOwner = own.TryGetValue(id, out var cur) && Players.ContainsKey(cur);
            if (cands.Count == 0)
            {
                if (!hasOwner && lowest != 0) Give(id, lowest);
                continue;
            }
            var best = cands.OrderBy(c => load.GetValueOrDefault(c.Pid)).ThenBy(c => c.Dist).First();
            if (!hasOwner || !cands.Any(c => c.Pid == cur)) { Give(id, best.Pid); continue; }
            if (best.Pid != cur && load.GetValueOrDefault(cur) - load.GetValueOrDefault(best.Pid) >= 2)
                Give(id, best.Pid);
        }
        return changed;
    }

    public IEnumerable<int> OwnerLevels() => _owners.Keys.ToList();

    /// <summary>
    /// A number a client sent, or NaN. ⚠ NEVER GetValue ON WHAT A CLIENT SENT: a word where a number belongs throws,
    /// and here that is later, on the server's own round, where it ended the session for everybody.
    /// </summary>
    private static double Number(JsonNode? n) => n is JsonValue v && v.TryGetValue<double>(out var d) ? d : double.NaN;

    /// <summary>The (non-brain) players whose game is on level <paramref name="lvl"/> (their "gl"), and where.</summary>
    public List<(int Pid, double X, double Y, double Z)> PlayersOn(int lvl)
    {
        var l = new List<(int, double, double, double)>();
        foreach (var (pid, pl) in Players)
        {
            if (pl.Brain) continue;
            if (!pl.State.TryGetValue("gl", out var g) || Number(g) is var gl && (!double.IsFinite(gl) || (int)gl != lvl)) continue;
            if (!pl.State.TryGetValue("p", out var p) || p is not JsonArray a || a.Count < 3) continue;
            double x = Number(a[0]), y = Number(a[1]), z = Number(a[2]);
            if (double.IsFinite(x) && double.IsFinite(y) && double.IsFinite(z)) l.Add((pid, x, y, z));
        }
        return l;
    }

    /// <summary>
    /// The players on this level whose copy says their ninja is hidden ("hid": 1 in "pos": in tall grass,
    /// camouflaged, or on a balance rope) -- never a new target for the samurai.
    /// </summary>
    public HashSet<int> HiddenOn(int lvl)
    {
        var h = new HashSet<int>();
        foreach (var (pid, pl) in Players)
        {
            if (pl.Brain) continue;
            if (!pl.State.TryGetValue("gl", out var g) || Number(g) is var gl && (!double.IsFinite(gl) || (int)gl != lvl)) continue;
            if (pl.State.TryGetValue("hid", out var hv) && hv is JsonValue v && v.TryGetValue<double>(out var d) && d != 0) h.Add(pid);
        }
        return h;
    }

    public List<(long Id, int Pid)> OwnersOf(int lvl) =>
        _owners.TryGetValue(lvl, out var own) ? own.Select(kv => (kv.Key, kv.Value)).ToList() : new();

    public (int Ep, List<(long Id, long Prim, double Hp)> Rows) EnemiesOf(int lvl)
    {
        if (!_enemies.TryGetValue(lvl, out var t)) return (0, new());
        return (t.Ep, t.Hp.Select(kv => (kv.Key, kv.Value.Prim, kv.Value.Hp)).ToList());
    }

    private JsonArray LevelArray() =>
        new(Levels.Select(l => (JsonNode)l!).ToArray());

    public JsonObject Info(int port) => new()
    {
        ["t"] = "info", ["id"] = Id, ["name"] = Name, ["players"] = Players.Count,
        ["max"] = Max, ["level"] = Level, ["mod"] = Mod, ["levels"] = LevelArray(),
        ["proto"] = Protocol.Proto, ["port"] = port, ["tick"] = TickHz,
    };

    /// <summary>Everyone EXCEPT the recipient -- a player knows where it is -- in as many
    /// datagrams as it takes.
    ///
    /// ⚠ A row is 250-350 bytes (position, facing, speed, ninja, seventeen animation fields), so
    /// four players already fill a 1200-byte packet and the sender used to DROP the rest in
    /// silence. Each chunk carries `more: true` except the last, and the LAST IS ALWAYS SENT even
    /// when it is empty, because that is the message that tells a client who has left.</summary>
    public List<JsonObject> SnapshotsFor(int pid)
    {
        const int envelope = 120;               // t, tick, more, brackets, and room to spare
        var packets = new List<JsonObject>();
        var rows = new JsonArray();
        var used = envelope;

        JsonObject Pack(JsonArray r, bool more)
        {
            // the session's level rides along: a copy that missed the one "level" message still follows
            var o = new JsonObject { ["t"] = "snap", ["tick"] = Tick, ["lv"] = Level, ["players"] = r };
            if (more) o["more"] = true;
            return o;
        }

        foreach (var (other, pl) in Players)
        {
            if (other == pid) continue;
            if (pl.Brain) continue;             // the server's samurai copy is nobody's body
            var row = new JsonObject { ["pid"] = other, ["name"] = pl.Name };
            foreach (var (k, v) in pl.State) row[k] = v?.DeepClone();
            var cost = row.ToJsonString().Length + 1;
            if (rows.Count > 0 && used + cost > Protocol.MaxPacket)
            {
                packets.Add(Pack(rows, true));
                rows = new JsonArray();
                used = envelope;
            }
            rows.Add((JsonNode)row);
            used += cost;
        }
        packets.Add(Pack(rows, false));         // always, even empty: this one prunes
        return packets;
    }

    public JsonObject Entry(string host, int port) => new()
    {
        ["id"] = Id, ["name"] = Name, ["host"] = host, ["port"] = port, ["max"] = Max,
        ["mod"] = Mod, ["level"] = Level, ["levels"] = LevelArray(),
        ["players"] = Players.Count, ["copies"] = 0, ["pid"] = Environment.ProcessId,
        ["tick"] = TickHz,
    };
}

/// <summary>One small JSON file per server, refreshed every couple of seconds: how the in-game
/// browser finds a session with nothing to sign up for.</summary>
public sealed class LocalRegistry
{
    // ⚠ NO BOM. Encoding.UTF8 writes one and the Python reader (json.load) rejects a BOM outright:
    // the entry would exist and the browser would not see the server. Caught by test_server.py.
    private static readonly UTF8Encoding NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public string Dir { get; }

    public LocalRegistry()
    {
        var baseDir = Environment.GetEnvironmentVariable("LOCALAPPDATA")
                      ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Dir = Path.Combine(baseDir, "MiniNinjasMP", "servers");
        Directory.CreateDirectory(Dir);
    }

    private string PathFor(string id) => Path.Combine(Dir, id + ".json");

    public void Publish(JsonObject entry)
    {
        entry["beat"] = Session.Now;
        var p = PathFor(entry["id"]!.GetValue<string>());
        var tmp = p + ".tmp";
        File.WriteAllText(tmp, entry.ToJsonString(), NoBom);
        // ⚠ The rename fails while a reader has the file open, which is often: the browser lists
        // several times a second and this beats every two. Measured on the Python side at 33
        // collisions in 18k reads -- rare per attempt, near-certain over a session.
        for (var attempt = 0; ; attempt++)
        {
            try { File.Move(tmp, p, overwrite: true); return; }
            catch (IOException) when (attempt < 5) { Thread.Sleep(10); }
            catch (UnauthorizedAccessException) when (attempt < 5) { Thread.Sleep(10); }
        }
    }

    public void Forget(string id)
    {
        try { File.Delete(PathFor(id)); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

/// <summary>
/// A 1 ms sleep that takes 1 ms, on Windows (Linux does that by itself).
/// </summary>
/// <remarks>
/// ⚠ WITHOUT IT Thread.Sleep(1) TAKES UP TO 16 ms, so the server's rounds came 64 times a second at most and a session at
/// 60 sent every second one: 32 updates a second. And ⚠ asking is not enough on Windows 11: it ignores the wish of a
/// program whose window is minimized or covered, which is the server window behind a game, so that is switched off too.
/// </remarks>
static class FineTimer
{
    [System.Runtime.InteropServices.DllImport("winmm.dll")]
    static extern uint timeBeginPeriod(uint ms);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern IntPtr GetCurrentProcess();
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern bool SetProcessInformation(IntPtr process, int what, uint[] info, int size);

    static int _asked;

    public static void Ask()
    {
        if (!OperatingSystem.IsWindows() || Interlocked.Exchange(ref _asked, 1) == 1) return;
        try
        {
            timeBeginPeriod(1);
            // ProcessPowerThrottling {version 1, control: IGNORE_TIMER_RESOLUTION, state: off}
            SetProcessInformation(GetCurrentProcess(), 4, [1, 4, 0], 12);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
    }
}

/// <summary>The socket loop. Start it, stop it, change its level; it reports what happens.</summary>
public sealed class SessionServer : IDisposable
{
    private readonly LocalRegistry? _registry;
    private Socket? _sock, _disc;
    private Thread? _thread;
    private volatile bool _running;
    private string _host = "127.0.0.1";

    public Session Session { get; }
    public int Port { get; private set; }
    public bool Running => _running;
    public string RegistryDir => _registry?.Dir ?? "";

    /// <summary>Set on an online server: nobody joins without a ticket it accepts.</summary>
    public IJoinGate? JoinGate { get; init; }
    /// <summary>Online: when the last player left; -1 while somebody is in, 0 when it is as new.</summary>
    private double _emptySince;

    // ---- the tap -------------------------------------------------------------------------
    //
    // The author: "can we have a way too see every message the server sends and recievs? like player
    // locations each. only per server so its not just a cluster of all servers."
    //
    // So it lives on the SERVER, not on the window: each one taps its own socket and nothing is
    // ever mixed. Three things keep it cheap enough to leave in a shipping build:
    //
    //   * nothing is formatted unless Tapping is on, which it only is while a view is open;
    //   * `pos` in and `snap` out are 20Hz per player -- the flood -- so they are behind their own
    //     switch and OFF by default. The counters below still count them, which is what you
    //     actually want most of the time;
    //   * lines go into a bounded queue the window drains on its own timer. The socket thread
    //     never waits for the UI, and a window that cannot keep up loses old lines (counted in
    //     TapDropped) rather than slowing the session down.
    private readonly Queue<string> _tap = new();
    private const int TapMax = 4000;

    /// <summary>Record packets. Off = the tap costs one bool test per packet.</summary>
    public volatile bool Tapping;
    /// <summary>Include the 20Hz position/snapshot traffic. Off by default: it is the flood.</summary>
    public volatile bool TapFlood;
    public int TapDropped { get; private set; }
    private bool _saidTooBig;

    public long PacketsIn { get; private set; }
    public long PacketsOut { get; private set; }
    public long BytesIn { get; private set; }
    public long BytesOut { get; private set; }

    private void Tap(bool inbound, string kind, IPEndPoint peer, string json, int bytes)
    {
        if (inbound) { PacketsIn++; BytesIn += bytes; } else { PacketsOut++; BytesOut += bytes; }
        if (!Tapping) return;
        if (!TapFlood && (kind == "pos" || kind == "snap")) return;
        var who = PidOf(peer);
        var line = string.Format("{0:HH:mm:ss.fff}  {1}  {2,-21} {3}{4}",
                                 DateTime.Now, inbound ? "IN " : "OUT", peer,
                                 who > 0 ? "[p" + who + "] " : "", json);
        lock (_tap)
        {
            while (_tap.Count >= TapMax) { _tap.Dequeue(); TapDropped++; }
            _tap.Enqueue(line);
        }
    }

    /// <summary>Which player that address is, so a line says who it was rather than a port number.</summary>
    private int PidOf(IPEndPoint ep)
    {
        foreach (var (pid, pl) in Session.Players)
            if (pl.Addr.Equals(ep)) return pid;
        return 0;
    }

    /// <summary>One row per player for the window: who they are and where they say they are.
    /// Read under the lock and handed back as plain strings, so the UI never touches live state.
    /// The position fields are whatever the client sent -- this server does not define them.</summary>
    public List<string[]> PlayerRows()
    {
        var now = Session.Now;
        var rows = new List<string[]>();
        lock (Session.Gate)
        {
            foreach (var pid in Session.Players.Keys.OrderBy(k => k))
            {
                var pl = Session.Players[pid];
                rows.Add(new[]
                {
                    pid.ToString(), pl.Name, pl.Addr.ToString(),
                    Vec(pl.State.TryGetValue("p", out var pv) ? pv : null),
                    Num(pl.State.TryGetValue("h", out var hv) ? hv : null, "0.00"),
                    Num(pl.State.TryGetValue("speed", out var sv) ? sv : null, "0.0"),
                    (now - pl.Seen).ToString("0.0") + "s",
                    pl.State.Count.ToString(),
                });
            }
        }
        return rows;
    }

    private static string Vec(JsonNode? n)
    {
        if (n is not JsonArray a || a.Count < 3) return "";
        try
        {
            return string.Format("{0:0}, {1:0}, {2:0}",
                a[0]!.GetValue<double>(), a[1]!.GetValue<double>(), a[2]!.GetValue<double>());
        }
        catch (Exception) { return n.ToJsonString(); }
    }

    private static string Num(JsonNode? n, string fmt)
    {
        if (n is null) return "";
        try { return n.GetValue<double>().ToString(fmt); }
        catch (Exception) { return n.ToJsonString(); }
    }

    /// <summary>Everything recorded since the last call. The window drains on its own timer.</summary>
    public List<string> DrainTap()
    {
        lock (_tap)
        {
            var all = new List<string>(_tap);
            _tap.Clear();
            return all;
        }
    }

    /// <summary>Log lines, for the window or the console. Raised from the socket thread.</summary>
    public event Action<string>? Log;

    /// <param name="listed">
    /// Show it in this computer's own list and answer the home network. Not for an online server: its list is the
    /// launcher's service, and the machine it runs on has no game.
    /// </param>
    public SessionServer(Session session, bool listed = true)
    {
        Session = session;
        if (listed) _registry = new LocalRegistry();
    }

    private void Publish() => _registry?.Publish(Session.Entry(_host, Port));

    private void Say(string s) { Log?.Invoke(s); FileLog(s); }

    static readonly object _fileGate = new();
    /// <summary>
    /// server.log next to the exe: what the window shows, plus the samurai brain's state every 5 s.
    /// ⚠ The window alone could not be read after a test -- a 47 s silence on 2026-11-24 had no record.
    /// An always-on server writes for months: past 20 MB the file starts over, and the one before is kept.
    /// </summary>
    public static void FileLog(string s)
    {
        try
        {
            lock (_fileGate)
            {
                var path = Path.Combine(LogDir, "server.log");
                if (++_fileLines % 500 == 0 && new FileInfo(path) is { Exists: true, Length: > 20_000_000 })
                    File.Move(path, Path.Combine(LogDir, "server.old.log"), overwrite: true);
                File.AppendAllText(path, $"{DateTime.Now:HH:mm:ss.fff}  {s}{Environment.NewLine}");
            }
        }
        catch { }
    }
    static long _fileLines;
    /// <summary>Where server.log goes: next to the exe unless told otherwise.</summary>
    public static string LogDir { get; set; } = AppContext.BaseDirectory;

    public void Start(int port)
    {
        if (_running) return;
        _sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        _sock.Bind(new IPEndPoint(IPAddress.Any, port));
        Port = ((IPEndPoint)_sock.LocalEndPoint!).Port;

        // the discovery responder is a second, shared socket, so several servers on one machine
        // can all answer a LAN broadcast
        if (_registry is not null) try
        {
            _disc = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            _disc.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _disc.Bind(new IPEndPoint(IPAddress.Any, Protocol.DiscoveryPort));
        }
        catch (SocketException)
        {
            _disc = null;                   // somebody else has it; local play does not need it
        }

        _host = LocalHost();
        FineTimer.Ask();
        _running = true;
        _thread = new Thread(Loop) { IsBackground = true, Name = "mp-session" };
        _thread.Start();

        Say($"id {Session.Id}");
        Say($"'{Session.Name}' up on port {Port}, {Session.Max} slots, level '{Session.Level}'." +
            (_registry is null ? "  (online)" : _disc is null ? "  (no LAN discovery: port busy)" : ""));
        lock (Session.Gate) Publish();
    }

    public void Stop()
    {
        if (!_running) return;
        _running = false;
        _thread?.Join(500);
        _thread = null;
        try { _sock?.Dispose(); } catch (SocketException) { }
        try { _disc?.Dispose(); } catch (SocketException) { }
        _sock = _disc = null;
        Forget();
        Say("stopped; registry entry removed.");
    }

    /// <summary>Remove this server from the browser's list without waiting for it to go stale.</summary>
    public void Forget() => _registry?.Forget(Session.Id);

    /// <summary>These accounts may not be in here (any more): out, with the reason. (Online servers.)</summary>
    public void Kick(IEnumerable<string> accounts, string why)
    {
        var gone = accounts.Where(a => a.Length > 0).ToHashSet();
        if (gone.Count == 0) return;
        lock (Session.Gate)
            foreach (var (pid, pl) in Session.Players.Where(kv => gone.Contains(kv.Value.Account)).ToList())
            {
                Send(new JsonObject { ["t"] = "no", ["why"] = why }, pl.Addr);
                Session.Players.Remove(pid);
                Say($"{pl.Name} was sent out: {why}");
            }
    }

    /// <summary>The accounts of everybody in it. (Online servers.)</summary>
    public List<string> Accounts()
    {
        lock (Session.Gate) return Session.Players.Values.Select(p => p.Account).Where(a => a.Length > 0).Distinct().ToList();
    }

    /// <summary>Move the session to another level and tell everyone who is in it.</summary>
    public void SetLevel(string level, string who = "the window")
    {
        if (string.IsNullOrWhiteSpace(level)) return;
        lock (Session.Gate)
        {
            Session.Level = level.Trim();
            if (!Session.Levels.Contains(Session.Level)) Session.Levels.Add(Session.Level);
            foreach (var pl in Session.Players.Values)
                Send(new JsonObject { ["t"] = "level", ["level"] = Session.Level }, pl.Addr);
            if (_running) Publish();
        }
        Say($"the session moved to '{Session.Level}' ({who}).");
    }

    /// <summary>New server rules: stored for whoever joins next, and sent to everyone already in.
    /// The clients run a rules text once, so sending the same text again does nothing.</summary>
    public void SetRules(string rules)
    {
        rules ??= "";
        lock (Session.Gate)
        {
            if (Session.Rules == rules) return;
            Session.Rules = rules;
            foreach (var pl in Session.Players.Values)
                Send(new JsonObject { ["t"] = "rules", ["rules"] = rules }, pl.Addr);
        }
        Say("server rules changed; everyone in the session ran them.");
    }

    public (int players, int max, long tick) Snapshot()
    {
        lock (Session.Gate) return (Session.Players.Count, Session.Max, Session.Tick);
    }

    /// <summary>Change how many snapshots a second this session sends. Everyone in it is told, so
    /// they can match their send rate and their interpolation delay without reconnecting.</summary>
    public void SetTick(int hz)
    {
        hz = Math.Clamp(hz, Protocol.MinTickHz, Protocol.MaxTickHz);
        lock (Session.Gate)
        {
            if (Session.TickHz == hz) return;
            Session.TickHz = hz;
            foreach (var pl in Session.Players.Values)
                Send(new JsonObject { ["t"] = "tick", ["tick"] = hz }, pl.Addr);
            if (_running) Publish();
        }
        Say($"tick rate is now {hz}/s.");
    }

    private static string LocalHost()
    {
        try
        {
            using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram,
                                         ProtocolType.Udp);
            probe.Connect("8.8.8.8", 53);           // sends nothing: picks the route's interface
            return ((IPEndPoint)probe.LocalEndPoint!).Address.ToString();
        }
        catch (SocketException) { return "127.0.0.1"; }
    }

    private void Loop()
    {
        var buf = ArrayPool<byte>.Shared.Rent(Protocol.MaxPacket);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        double nextTick = 0, nextBeat = 0, nextEnemies = 0, nextBrain = 0, nextOrders = 0, nextDescribe = 0;
        int failedInARow = 0;
        try
        {
            while (_running)
            {
                // ⚠ ONE FAILED ROUND IS NOT THE END. The rounds work on what the players sent, and a fault there used
                // to stop the session for everybody in it; it is written down and the next round goes on. Only when
                // every round fails is the session really broken.
                try { Round(); failedInARow = 0; }
                catch (Exception e) when (++failedInARow < 200)
                {
                    if (failedInARow == 1 && _failedRounds++ < 50) Say($"a round failed: {e.GetType().Name} {e.Message} {e.StackTrace?.Split('\n')[0].Trim()}");
                    Thread.Sleep(5);
                }
            }

            void Round()
            {
                Drain(_sock, buf, false);
                Drain(_disc, buf, true);

                var now = sw.Elapsed.TotalMilliseconds;
                if (now >= nextTick)
                {
                    // read every pass: changing the rate takes effect on the next snapshot
                    // ⚠ FROM WHEN IT WAS DUE, NOT FROM NOW: every round is a little late, and counting from now
                    // added that up -- a server asked for 60 sent 32 (measured 2026-12-16, with the coarse timer
                    // FineTimer is about). Far behind (the PC slept), it starts over instead of catching up.
                    double every = 1000.0 / Math.Clamp(Session.TickHz, Protocol.MinTickHz,
                                                       Protocol.MaxTickHz);
                    nextTick = now - nextTick > 4 * every ? now + every : nextTick + every;
                    lock (Session.Gate)
                    {
                        Session.Tick++;
                        foreach (var pid in Session.Expire())
                            Say($"player {pid} timed out ({Session.Players.Count}/{Session.Max}).");
                        foreach (var (pid, pl) in Session.Players)
                            foreach (var part in Session.SnapshotsFor(pid))
                                Send(part, pl.Addr);
                    }
                }
                if (now >= nextBrain)
                {
                    // ⚠ THE SERVER RUNS THE SAMURAI: patrols step here, ten times a second, and the
                    // orders go out the moment one changes (and all of them every 2 s for anyone who
                    // missed one)
                    nextBrain = now + 100;
                    bool all = now >= nextOrders;
                    if (all) nextOrders = now + 2000;
                    bool describe = now >= nextDescribe;
                    if (describe) nextDescribe = now + 5000;
                    lock (Session.Gate)
                        foreach (var w in Session.Worlds.Values)
                        {
                            // the players standing on this world's level, and the dead from the shared health
                            foreach (var (id, _, hp) in Session.EnemiesOf(w.Level).Rows) if (hp <= 0) w.MarkDead(id);
                            var on = Session.PlayersOn(w.Level);
                            w.Step(Session.Now, on, Session.HiddenOn(w.Level));
                            if (describe)
                            {
                                var where = string.Join("; ", Session.Players.Select(kv =>
                                    $"p{kv.Key} gl={(kv.Value.State.TryGetValue("gl", out var g) ? g?.ToJsonString() : "none")} p={(kv.Value.State.TryGetValue("p", out var pp) ? pp?.ToJsonString() : "none")}{(kv.Value.State.TryGetValue("hid", out var hh) && hh?.ToJsonString() == "1" ? " HIDDEN" : "")}"));
                                FileLog($"samurai {w.Describe()}; hits taken {HitsTaken}; on this level [{string.Join(", ", on.Select(p => p.Pid))}]; all players: {where}");
                            }
                            if (!w.Changed && !all) continue;
                            w.Changed = false;
                            int sent = 0;
                            foreach (var pkt in w.OrderPackets())
                                foreach (var (_, pl) in Session.Players) { Send(pkt, pl.Addr); sent++; }
                            if (describe) FileLog($"samurai level {w.Level}: orders sent ({sent} packet(s) to {Session.Players.Count} player(s))");
                        }
                }
                if (now >= nextEnemies)
                {
                    // the shared samurai health, again, for anyone who missed a change
                    nextEnemies = now + 2000;
                    lock (Session.Gate)
                    {
                        foreach (var lvl in Session.EnemyLevels())
                            BroadcastEnemies(lvl);
                        foreach (var lvl in Session.BreakLevels())
                            BroadcastBreaks(lvl);
                        foreach (var lvl in Session.DoorLevels())
                            BroadcastDoors(lvl);
                        foreach (var lvl in Session.AnimLevels())
                            BroadcastAnims(lvl);
                        // a player who left gives up their samurai; everyone hears the owners again
                        foreach (var lvl in Session.OwnerLevels())
                        {
                            Session.AssignOwners(lvl);
                            BroadcastOwners(lvl);
                        }
                    }
                }
                if (now >= nextBeat)
                {
                    nextBeat = now + Protocol.Heartbeat * 1000.0;
                    lock (Session.Gate)
                    {
                        Publish();
                        if (JoinGate is not null) FreshWhenEmpty();
                    }
                }
                Thread.Sleep(1);
            }
        }
        catch (Exception e)         // a server thread must not take the window down with it
        {
            Say("the session thread stopped: " + e.Message);
            _running = false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    /// <summary>Half a minute with nobody in it, and an online server's level is as new. (Gate held.)</summary>
    private void FreshWhenEmpty()
    {
        if (Session.Players.Count > 0) { _emptySince = -1; return; }        // (-1: there is something to clean up)
        if (_emptySince == 0) return;
        if (_emptySince < 0) { _emptySince = Session.Now; return; }
        if (Session.Now - _emptySince < EmptyFor) return;
        _emptySince = 0;
        Session.Fresh();
        Say("everybody has left: the level starts over for the next player.");
    }

    /// <summary>Seconds an online server stays as it was after the last player left.</summary>
    public double EmptyFor { get; set; } = 30;

    private long _badPackets, _failedRounds;

    private void Drain(Socket? sock, byte[] buf, bool isDiscovery)
    {
        if (sock is null) return;
        // ⚠ Everything waiting and NO MORE: a loop that reads until the socket is empty can be fed
        // faster than it drains.
        for (var i = 0; i < 64; i++)
        {
            EndPoint from = new IPEndPoint(IPAddress.Any, 0);
            int n;
            try
            {
                if (sock.Available <= 0) return;
                n = sock.ReceiveFrom(buf, SocketFlags.None, ref from);
            }
            catch (SocketException) { return; }
            catch (ObjectDisposedException) { return; }
            if (n <= 0) continue;
            var addr = (IPEndPoint)from;

            if (isDiscovery)
            {
                if (n >= Protocol.DiscoveryMagic.Length &&
                    buf.AsSpan(0, Protocol.DiscoveryMagic.Length)
                       .SequenceEqual(Protocol.DiscoveryMagic))
                {
                    lock (Session.Gate) Send(Session.Info(Port), addr, sock);
                }
                continue;
            }
            // ⚠ ONE BAD PACKET MUST NOT STOP THE SERVER. A field of the wrong kind, or the same name twice,
            // throws where it is read, and Loop ends the session on any exception: online, anybody can
            // send anything.
            try { Handle(buf.AsSpan(0, n), addr); }
            catch (Exception e) when (e is InvalidOperationException or ArgumentException or FormatException
                                      or OverflowException or KeyNotFoundException)
            {
                if (_badPackets++ < 20) FileLog($"a packet from {addr} made no sense: {e.GetType().Name} {e.Message}");
            }
        }
    }

    private void Handle(ReadOnlySpan<byte> data, IPEndPoint addr)
    {
        JsonObject? msg;
        var raw = data.Length;
        try { msg = JsonNode.Parse(data.ToArray()) as JsonObject; }
        catch (JsonException)
        {
            // still worth seeing: a client sending rubbish looks like a client sending nothing
            Tap(true, "?", addr, "<unparsable, " + raw + " bytes>", raw);
            return;
        }
        if (msg?["t"] is null) return;
        var kind = msg["t"]!.ToString();
        lock (Session.Gate) Tap(true, kind, addr, msg.ToJsonString(), raw);

        switch (kind)
        {
            case "hello":
                // ⚠ ONLINE, NEVER ANSWER WITH MORE THAN WAS SENT: the sender's address can be a lie, and a server
                // that turns 13 bytes into 300 is useful for flooding whoever really has it. The game pads it.
                if (JoinGate is not null && raw < 600) break;
                lock (Session.Gate) Send(Session.Info(Port), addr);
                break;

            case "join":
                bool inAlready;
                lock (Session.Gate) inAlready = Session.SlotOf(addr) is not null;
                if (JoinGate is null || inAlready)
                {
                    // ⚠ HEAVY AI IS GONE (the author 2026-11-24: "i dont want that option anymore i just want the
                    // server sided version"): a copy still asking to be the "brain" is an ordinary player
                    if (msg["brain"]?.ToString() is "true" or "True")
                        Say($"{addr} asked to be the samurai copy (heavy AI) -- that is gone; it is an ordinary player");
                    LetIn(addr, msg["name"]?.ToString(), "");
                    break;
                }
                // online: the ticket says who they are, so the name is their account's, never the one sent along
                JoinGate.Ask(addr, msg["ticket"]?.ToString() ?? "", v =>
                {
                    if (v.In) { LetIn(addr, v.Name, v.Account); return; }
                    lock (Session.Gate)
                        Send(new JsonObject { ["t"] = "no", ["why"] = v.Why, ["again"] = v.NewTicket }, addr);
                });
                break;

            case "pos":
                lock (Session.Gate)
                {
                    if (msg["pid"] is null || !int.TryParse(msg["pid"]!.ToString(), out var pid))
                        break;
                    if (!Session.Holds(pid, msg["key"]?.ToString()))
                    {
                        Send(new JsonObject { ["t"] = "bust" }, addr);
                        break;
                    }
                    var pl = Session.Players[pid];
                    pl.Addr = addr;                  // a copy that was restarted keeps its slot
                    Session.ApplyPos(pl, msg);       // every field, whatever they are
                }
                break;

            case "bye":
                lock (Session.Gate)
                {
                    if (msg["pid"] is null || !int.TryParse(msg["pid"]!.ToString(), out var pid))
                        break;
                    if (!Session.Holds(pid, msg["key"]?.ToString())) break;
                    var nm = Session.Players[pid].Name;
                    Session.Players.Remove(pid);
                    Say($"{nm} left ({Session.Players.Count}/{Session.Max}).");
                    Publish();
                }
                break;

            case "ehp":
                lock (Session.Gate)
                {
                    if (!HeldBy(msg, out _)) break;
                    var lvl = msg["lvl"]?.GetValue<int>() ?? int.MinValue;
                    var ep = msg["ep"]?.GetValue<int>() ?? 0;
                    if (msg["e"] is not JsonArray e) break;
                    var vals = e.Select(v => v?.GetValue<double>() ?? double.NaN).ToList();
                    if (Session.MergeEnemies(lvl, ep, vals)) BroadcastEnemies(lvl);
                }
                break;

            case "ehit":
                // a hit one player landed on a samurai: the server takes the health off and tells
                // EVERY copy of the hit -- what kind, from where, how much -- so it is the same hit on
                // every screen: [n, id, prim, type, dx, dy, dz, drop, before, ...]
                lock (Session.Gate)
                {
                    if (!HeldBy(msg, out _)) break;
                    var from = int.Parse(msg["pid"]!.ToString());
                    var lvl = msg["lvl"]?.GetValue<int>() ?? int.MinValue;
                    var ep = msg["ep"]?.GetValue<int>() ?? 0;
                    if (msg["h"] is not JsonArray hits) break;
                    var v = hits.Select(x => x?.GetValue<double>() ?? double.NaN).ToList();
                    var rows = new List<double>();
                    Session.Worlds.TryGetValue(lvl, out var w);
                    for (int i = 0; i + 8 < v.Count; i += 9)
                    {
                        if (!v.Skip(i).Take(9).All(double.IsFinite)) continue;
                        // ⚠ SENT AGAIN UNTIL ANSWERED (a datagram can be lost): counted once, answered each time
                        var pl = Session.Players[from];
                        if (!pl.Hits.TryGetValue((long)v[i], out double hp))
                        {
                            if (Session.HitEnemy(lvl, ep, (long)v[i + 1], (long)v[i + 2], v[i + 7], v[i + 8]) is not double now)
                                hp = -1;                         // nothing to hit: answered, not passed on
                            else
                            {
                                hp = now;
                                HitsTaken++;
                                // being hit is noticing who did it (a hidden ninja stays unseen)
                                w?.Sees(from, new[] { v[i + 1] }, Session.Now);
                            }
                            pl.RememberHit((long)v[i], hp);
                            if (hp >= 0) BroadcastHits(lvl, ep, new() { from, v[i], v[i + 1], v[i + 2], v[i + 3], v[i + 4], v[i + 5], v[i + 6], v[i + 7], hp }, from);
                        }
                        rows.AddRange(new[] { from, v[i], v[i + 1], v[i + 2], v[i + 3], v[i + 4], v[i + 5], v[i + 6], v[i + 7], hp });
                    }
                    if (rows.Count > 0) SendHits(lvl, ep, rows, addr);                    // its own answer
                    // ⚠ the health itself too, for a copy from before "ehits"
                    if (rows.Count > 0) BroadcastEnemies(lvl);
                }
                break;

            case "enear":
                lock (Session.Gate)
                {
                    if (!HeldBy(msg, out _)) break;
                    var from = int.Parse(msg["pid"]!.ToString());
                    var lvl = msg["lvl"]?.GetValue<int>() ?? int.MinValue;
                    if (msg["n"] is not JsonArray n) break;
                    Session.ReportNear(lvl, from, n.Select(v => v?.GetValue<double>() ?? double.NaN).ToList());
                    if (Session.AssignOwners(lvl)) BroadcastOwners(lvl);
                }
                break;

            case "elvl":
                // a copy's stripped report of one squad on its level: kept the first time
                lock (Session.Gate)
                {
                    if (!HeldBy(msg, out var who)) break;
                    var lvl = msg["lvl"]?.GetValue<int>() ?? int.MinValue;
                    if (!Session.Worlds.TryGetValue(lvl, out var w)) Session.Worlds[lvl] = w = new SamuraiWorld(lvl);
                    if (w.Add(msg)) Say($"samurai: {who} reported a squad -- {w.Describe()}");
                }
                break;

            case "esee":
                // samurai at peace whose own eyes have this copy's player: they notice them
                lock (Session.Gate)
                {
                    if (!HeldBy(msg, out _)) break;
                    var lvl = msg["lvl"]?.GetValue<int>() ?? int.MinValue;
                    if (msg["s"] is not JsonArray seen || !Session.Worlds.TryGetValue(lvl, out var w)) break;
                    w.Sees(int.Parse(msg["pid"]!.ToString()), seen.Select(v => v?.GetValue<double>() ?? double.NaN), Session.Now);
                }
                break;

            case "sanim":
                // a copy's samurai clip starts (the ones it is the authority for): to everyone else, as sent
                lock (Session.Gate)
                {
                    if (!HeldBy(msg, out _)) break;
                    var from = int.Parse(msg["pid"]!.ToString());
                    msg.Remove("key");
                    foreach (var (pid, pl) in Session.Players)
                        if (pid != from && !pl.Brain) Send(msg, pl.Addr);
                }
                break;

            case "spos":
                // a copy's samurai positions, for the ones it is the authority for (the world decides)
                lock (Session.Gate)
                {
                    if (!HeldBy(msg, out _)) break;
                    var from = int.Parse(msg["pid"]!.ToString());
                    var lvl = msg["lvl"]?.GetValue<int>() ?? int.MinValue;
                    if (msg["s"] is not JsonArray sa || !Session.Worlds.TryGetValue(lvl, out var w)) break;
                    var on = Session.PlayersOn(lvl);
                    int lowest = on.Count > 0 ? on.Min(p => p.Pid) : from;
                    int width = (msg["v"]?.GetValue<int>() ?? 1) >= 2 ? 10 : 4;
                    var ok = w.Report(from, lowest, sa.Select(v => v?.GetValue<double>() ?? double.NaN).ToList(), Session.Now, width);
                    // ⚠ PASSED ON AT ONCE, not at the next brain step: the other copies show this
                    // samurai exactly as its authority runs it -- where, facing, walk/run set, clip
                    if (ok.Count == 0 || width < 10) break;
                    // ⚠ 10 ROWS A PACKET (~90 bytes each): the datagram limit is 1200
                    for (int at = 0; at < ok.Count; at += 10 * 10)
                    {
                        var s = new JsonArray();
                        foreach (var v in ok.Skip(at).Take(10 * 10)) s.Add((JsonNode)Math.Round(v, 2));
                        var fol = new JsonObject { ["t"] = "sfol", ["lvl"] = lvl, ["pid"] = from, ["s"] = s };
                        // the authority's own clock when it sampled them: the others pace the rows by it,
                        // not by when the datagrams happen to arrive
                        if (msg["ms"] is JsonNode ms) fol["ms"] = ms.GetValue<double>();
                        foreach (var (pid, pl) in Session.Players)
                            if (pid != from && !pl.Brain) Send(fol, pl.Addr);
                    }
                }
                break;

            case "es":
                // the host copy's samurai (position, facing, animation): to everyone else, as sent
                lock (Session.Gate)
                {
                    if (!HeldBy(msg, out _)) break;
                    var from = int.Parse(msg["pid"]!.ToString());
                    msg.Remove("key");
                    foreach (var (pid, pl) in Session.Players)
                        if (pid != from) Send(msg, pl.Addr);
                }
                break;

            case "brk":
                // a copy broke something: kept for the level, and everyone breaks it too
                lock (Session.Gate)
                {
                    if (!HeldBy(msg, out var who)) break;
                    var lvl = msg["lvl"]?.GetValue<int>() ?? int.MinValue;
                    if (msg["b"] is not JsonArray b) break;
                    var vals = b.Select(v => v?.GetValue<double>() ?? double.NaN).ToList();
                    if (Session.AddBreaks(lvl, vals)) BroadcastBreaks(lvl);
                }
                break;

            case "anim":
                lock (Session.Gate)
                {
                    if (!HeldBy(msg, out _)) break;
                    var lvl = msg["lvl"]?.GetValue<int>() ?? int.MinValue;
                    if (msg["a"] is not JsonArray a) break;
                    var vals = a.Select(v => v?.GetValue<double>() ?? double.NaN).ToList();
                    if (Session.AddAnims(lvl, vals)) BroadcastAnims(lvl);
                }
                break;

            case "animq":
                lock (Session.Gate)
                {
                    if (!HeldBy(msg, out _)) break;
                    var lvl = msg["lvl"]?.GetValue<int>() ?? int.MinValue;
                    BroadcastAnims(lvl, addr);
                }
                break;

            case "door":
                // a copy opened doors: kept for the level, and everyone opens them the same way
                lock (Session.Gate)
                {
                    if (!HeldBy(msg, out _)) break;
                    var lvl = msg["lvl"]?.GetValue<int>() ?? int.MinValue;
                    if (msg["d"] is not JsonArray d) break;
                    var vals = d.Select(v => v?.GetValue<double>() ?? double.NaN).ToList();
                    if (Session.AddDoors(lvl, vals)) BroadcastDoors(lvl);
                }
                break;

            case "doorq":
                lock (Session.Gate)
                {
                    if (!HeldBy(msg, out _)) break;
                    var lvl = msg["lvl"]?.GetValue<int>() ?? int.MinValue;
                    BroadcastDoors(lvl, addr);
                }
                break;

            case "brkq":
                // a copy has just arrived on a level: what is already broken there, at once
                lock (Session.Gate)
                {
                    if (!HeldBy(msg, out _)) break;
                    var lvl = msg["lvl"]?.GetValue<int>() ?? int.MinValue;
                    BroadcastBreaks(lvl, addr);
                }
                break;

            case "ehpq":
                // a copy has just arrived on a level: its table NOW, not at the next 2 s round --
                // the wait is what showed an already-dead samurai alive to a joining player
                lock (Session.Gate)
                {
                    if (!HeldBy(msg, out _)) break;
                    var lvl = msg["lvl"]?.GetValue<int>() ?? int.MinValue;
                    var (ep, rows) = Session.EnemiesOf(lvl);
                    var e = new JsonArray();
                    foreach (var (id, prim, hp) in rows) { e.Add((JsonNode)id); e.Add((JsonNode)prim); e.Add((JsonNode)Math.Round(hp, 3)); }
                    Send(new JsonObject { ["t"] = "ehps", ["lvl"] = lvl, ["ep"] = ep, ["e"] = e, ["hits"] = 1 }, addr);
                }
                break;

            case "erespawn":
                lock (Session.Gate)
                {
                    if (!HeldBy(msg, out var who)) break;
                    var lvl = msg["lvl"]?.GetValue<int>() ?? int.MinValue;
                    var ep = Session.RespawnEnemies(lvl);
                    Say($"{who} respawned every samurai on level {lvl} (epoch {ep}).");
                    foreach (var (_, pl) in Session.Players)
                        Send(new JsonObject { ["t"] = "erespawn", ["lvl"] = lvl, ["ep"] = ep }, pl.Addr);
                }
                break;

            case "level":
                // ⚠ REFUSED. A client could move the whole session to another level, unasked and
                // unauthenticated -- "it is supposed to be servers": the server tells the game what
                // to load, never the other way round. the author's session ended up back on a level she
                // had changed away from, and this was the only path by which that could happen
                // without anyone touching the window. Logged rather than silently dropped, so if
                // something IS sending it, it has a name and an address.
                lock (Session.Gate) if (JoinGate is not null && !HeldBy(msg, out _)) break;
                Say($"refused a level change to '{msg["level"]?.ToString() ?? "?"}' from {addr} " +
                    "-- only this window sets the level.");
                break;
        }
    }

    /// <summary>A slot for them (the one they have, when they ask again), and the "joined" that says so.</summary>
    private void LetIn(IPEndPoint addr, string? name, string account)
    {
        lock (Session.Gate)
        {
            var again = Session.SlotOf(addr) is not null;
            var pid = Session.Join(addr, name, account);
            if (pid is null)
            {
                Send(new JsonObject { ["t"] = "full", ["max"] = Session.Max }, addr);
                return;
            }
            var pl = Session.Players[pid.Value];
            Send(new JsonObject
            {
                ["t"] = "joined", ["pid"] = pid.Value, ["key"] = pl.Key,
                ["level"] = Session.Level, ["mod"] = Session.Mod, ["max"] = Session.Max,
                ["levels"] = new JsonArray(Session.Levels.Select(l => (JsonNode)l!).ToArray()),
                ["tick"] = Session.TickHz,
                ["rules"] = Session.Rules,
            }, addr);
            if (again) return;
            Say($"{pl.Name} joined as player {pid} " +
                $"({Session.Players.Count}/{Session.Max}), level '{Session.Level}'.");
            Publish();
        }
    }

    /// <summary>Is this message from a player holding its slot? (Session.Gate held.)</summary>
    private bool HeldBy(JsonObject msg, out string name)
    {
        name = "";
        if (msg["pid"] is null || !int.TryParse(msg["pid"]!.ToString(), out var pid)) return false;
        if (!Session.Holds(pid, msg["key"]?.ToString())) return false;
        name = Session.Players[pid].Name;
        return true;
    }

    /// <summary>Hits players landed on samurai since the server started.</summary>
    public int HitsTaken;

    /// <summary>One hit to everyone but the player who landed it. (Gate held.)</summary>
    private void BroadcastHits(int lvl, int ep, List<double> row, int from)
    {
        foreach (var (pid, pl) in Session.Players) if (pid != from) SendHits(lvl, ep, row, pl.Addr);
    }

    /// <summary>"ehits" {lvl, ep, h:[by, n, id, prim, type, dx, dy, dz, drop, hp, ...]}, at most 10 a packet.</summary>
    private void SendHits(int lvl, int ep, List<double> rows, System.Net.IPEndPoint to)
    {
        for (int at = 0; at < rows.Count; at += 100)
        {
            var h = new JsonArray();
            foreach (var x in rows.Skip(at).Take(100)) h.Add((JsonNode)Math.Round(x, 3));
            Send(new JsonObject { ["t"] = "ehits", ["lvl"] = lvl, ["ep"] = ep, ["h"] = h }, to);
        }
    }

    /// <summary>One level's samurai health to every player, split to fit a datagram. (Gate held.)</summary>
    private void BroadcastEnemies(int lvl)
    {
        var (ep, rows) = Session.EnemiesOf(lvl);
        const int perPacket = 40;
        for (int at = 0; at == 0 || at < rows.Count; at += perPacket)
        {
            var e = new JsonArray();
            foreach (var (id, prim, hp) in rows.Skip(at).Take(perPacket))
            {
                e.Add((JsonNode)id); e.Add((JsonNode)prim); e.Add((JsonNode)Math.Round(hp, 3));
            }
            // "hits": this server takes the hits themselves ("ehit"), not only each copy's numbers
            var o = new JsonObject { ["t"] = "ehps", ["lvl"] = lvl, ["ep"] = ep, ["e"] = e, ["hits"] = 1 };
            foreach (var (_, pl) in Session.Players) Send(o, pl.Addr);
            if (rows.Count == 0) break;
        }
    }

    /// <summary>One level's one-shot animation starts, in order, to every player (or one address). (Gate held.)</summary>
    private void BroadcastAnims(int lvl, System.Net.IPEndPoint? only = null)
    {
        var rows = Session.AnimsOf(lvl);
        const int perPacket = 60;
        for (int at = 0; at == 0 || at < rows.Count; at += perPacket)
        {
            var a = new JsonArray();
            foreach (var (kind, id, prim, m, seq) in rows.Skip(at).Take(perPacket))
            { a.Add((JsonNode)kind); a.Add((JsonNode)id); a.Add((JsonNode)prim); a.Add((JsonNode)m); a.Add((JsonNode)seq); }
            var o = new JsonObject { ["t"] = "anims", ["lvl"] = lvl, ["a"] = a };
            if (only is not null) Send(o, only);
            else foreach (var (_, pl) in Session.Players) Send(o, pl.Addr);
            if (rows.Count == 0) break;
        }
    }

    /// <summary>One level's opened doors to every player (or one address), split to fit a datagram. (Gate held.)</summary>
    private void BroadcastDoors(int lvl, System.Net.IPEndPoint? only = null)
    {
        var rows = Session.DoorsOf(lvl);
        const int perPacket = 40;
        for (int at = 0; at == 0 || at < rows.Count; at += perPacket)
        {
            var d = new JsonArray();
            foreach (var (id, prim, x, y, z) in rows.Skip(at).Take(perPacket))
            {
                d.Add((JsonNode)id); d.Add((JsonNode)prim);
                d.Add((JsonNode)Math.Round(x, 4)); d.Add((JsonNode)Math.Round(y, 4)); d.Add((JsonNode)Math.Round(z, 4));
            }
            var o = new JsonObject { ["t"] = "doors", ["lvl"] = lvl, ["d"] = d };
            if (only is not null) Send(o, only);
            else foreach (var (_, pl) in Session.Players) Send(o, pl.Addr);
            if (rows.Count == 0) break;
        }
    }

    /// <summary>One level's broken objects to every player (or one address), split to fit a datagram. (Gate held.)</summary>
    private void BroadcastBreaks(int lvl, System.Net.IPEndPoint? only = null)
    {
        var rows = Session.BreaksOf(lvl);
        const int perPacket = 120;
        for (int at = 0; at == 0 || at < rows.Count; at += perPacket)
        {
            var b = new JsonArray();
            foreach (var (id, prim) in rows.Skip(at).Take(perPacket)) { b.Add((JsonNode)id); b.Add((JsonNode)prim); }
            var o = new JsonObject { ["t"] = "brks", ["lvl"] = lvl, ["b"] = b };
            if (only is not null) Send(o, only);
            else foreach (var (_, pl) in Session.Players) Send(o, pl.Addr);
            if (rows.Count == 0) break;
        }
    }

    /// <summary>Who runs each samurai on a level, to every player. (Gate held.)</summary>
    private void BroadcastOwners(int lvl)
    {
        var rows = Session.OwnersOf(lvl);
        const int perPacket = 80;
        for (int at = 0; at == 0 || at < rows.Count; at += perPacket)
        {
            var o = new JsonArray();
            foreach (var (id, pid) in rows.Skip(at).Take(perPacket)) { o.Add((JsonNode)id); o.Add((JsonNode)pid); }
            var m = new JsonObject { ["t"] = "eown", ["lvl"] = lvl, ["o"] = o };
            foreach (var (_, pl) in Session.Players) Send(m, pl.Addr);
            if (rows.Count == 0) break;
        }
    }

    private void Send(JsonObject obj, IPEndPoint to, Socket? via = null)
    {
        var sock = via ?? _sock;
        if (sock is null) return;
        var text = obj.ToJsonString();
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length > Protocol.MaxPacket)
        {
            // ⚠ NEVER SILENTLY. This `return` on its own is what made a session of more than four
            // players look frozen: the snapshots were built, dropped here, and nothing was said.
            if (!_saidTooBig)
            {
                _saidTooBig = true;
                Say($"a {bytes.Length}-byte '{obj["t"]}' packet was too big for one datagram and " +
                    "was not sent (the limit is " + Protocol.MaxPacket + "). Snapshots are split " +
                    "to fit, so this is a bug, not a load problem -- please report it.");
            }
            return;
        }
        // ⚠ Called with Session.Gate already held by every caller, which is also what makes
        // PidOf safe here. Do not take the lock again.
        Tap(false, obj["t"]?.ToString() ?? "?", to, text, bytes.Length);
        try { sock.SendTo(bytes, to); }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
    }

    public void Dispose() => Stop();
}
