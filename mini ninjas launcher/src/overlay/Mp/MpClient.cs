using System.Net;
using System.Net.Sockets;
using System.Text;
using MiniNinjas.Overlay.Console;

namespace MiniNinjas.Overlay.Mp;

/// <summary>Where another player is, as the last snapshot said.</summary>
internal sealed class Peer
{
    public int Pid;
    public string Name = "";
    public float X, Y, Z, Heading, Speed;

    /// <summary>
    /// Which animation clip they are in, as a PORTABLE id plus enough to validate a resolve.
    /// </summary>
    /// <remarks>
    /// Clip header addresses differ between processes, so the key is a hash of the clip's own
    /// frames, rate and data offset, and the index is a distance from an anchor clip both copies
    /// agree on. See P2Body.ResolveClip.
    /// </remarks>
    public uint ClipKey, ClipDataOff, AnchorKey;
    public ushort ClipFrames, ClipRate;
    public int ClipIndex = int.MinValue;

    /// <summary>How far into their clip they are. A DECREASE means it wrapped.</summary>
    public bool HasFrame;
    public float Frame;

    /// <summary>
    /// Which ninja they are, and whether they are wearing the hat.
    /// </summary>
    /// <remarks>
    /// <c>Prim</c> is their geom's model id. <c>Variant</c> is m_lVariantId — the engine's PART
    /// selector, 2 with the hat and 1 without — and <c>VarFlags</c> is m_iAnimVariationFlags, which
    /// moves with it (0x1020 with the hat, 0x20 without). The hat is a model VARIANT, not an item.
    /// </remarks>
    public uint Prim, Variant, VarFlags;

    /// <summary>
    /// Their position as the RENDERER has it — the one that carries the jump.
    /// </summary>
    /// <remarks>
    /// A skinned draw has no world matrix, so the object-to-world transform lives on the render
    /// entry. The ordinary position is a navmesh node and is frozen while airborne.
    /// </remarks>
    public bool HasEntry;
    public float EntryX, EntryY, EntryZ;

    /// <summary>
    /// Their orientation as their renderer has it, and which bone their sword is on.
    /// </summary>
    /// <remarks>
    /// The matrix is used verbatim: a heading from movement is noise while standing, which is the
    /// flip at the end of a hit. <c>SwordBone</c> is 31 for the hand and 34 for the back.
    /// </remarks>
    public bool HasMat;
    public readonly float[] Mat = new float[9];
    public uint SwordBone;

    /// <summary>
    /// Their last animation SEGMENT: an attack, a sword draw or another one-shot.
    /// </summary>
    /// <remarks>
    /// ⚠ A SEGMENT IS AN EVENT, so <c>SegSeq</c> is a counter: the engine issues several segments
    /// for one swing and the chain alternates headers, so a key alone cannot say that a new one
    /// started. Attacks never come through the per-frame blend call at all.
    /// </remarks>
    public uint SegSeq, SegKey, SegDataOff;
    public ushort SegFrames, SegRate;
    public int SegIndex = int.MinValue;
    public long At;                     // Environment.TickCount64 when this arrived
    public bool HasPos;

    /// <summary>Their recent footfalls: [seq, dx, dy, dz, strength] repeated (see FootDust).</summary>
    public float[]? Dust;
    /// <summary>Their recent one-shot effects: [seq, kind, a0..a11, b0..b11] repeated (see RemoteFx).</summary>
    public float[]? Fx;
}

/// <summary>
/// The game side of a session: tells the server where this player is, and is told where everyone
/// else is.
/// </summary>
/// <remarks>
/// This is the C# half of what the Frida worker did, talking to the same server with the same
/// bytes (<c>Tools/mp/protocol.py</c> and <c>mini ninjas server/src/ServerCore.cs</c> are the two
/// existing ends; neither can tell the difference).
/// <para>
/// ⚠ POSITIONS ONLY, DELIBERATELY. This half proves the session: both copies appear in the
/// server window and move. Standing a visible body where the other player is lives next door in
/// <see cref="MpBodies"/>, which borrows an actor the level placed and reads the peers from here --
/// the two are kept apart because a session that is joined is worth having on its own, and because
/// nothing about talking to a server should be able to break on the engine's actor machinery.
/// </para>
/// <para>
/// ⚠ ITS OWN THREAD, NEVER THE RENDER THREAD. Sockets block; the render thread is the game's frame.
/// Everything shared with the console is behind <see cref="_gate"/> and copied out, so a command
/// never touches live state.
/// </para>
/// <para>
/// ⚠ THE SERVER IS NOT TRUSTED TO BE THERE. Every send is wrapped, a lost <c>joined</c> is
/// re-asked for (the server hands back the same slot — it is written to), and a <c>bust</c> means
/// the slot was lost, so it rejoins rather than shouting into a session it is not in.
/// </para>
/// </remarks>
internal static class MpClient
{
    static readonly object _gate = new();
    static readonly Dictionary<int, Peer> _peers = [];

    static Socket? _sock;
    static Thread? _thread;
    static volatile bool _run;

    static IPEndPoint? _server;
    static string _name = "player";
    static int _pid;
    static string _key = "";
    static int _tickHz = 20;
    static string _level = "";
    static string _serverName = "";
    static long _sent, _got, _joinedAt;
    static string _state = "off";

    public static bool Running => _run;
    public static int Pid => _pid;
    public static string State => _state;
    public static string ServerLevel => _level;
    public static string ServerName => _serverName;
    public static string Where => _server?.ToString() ?? "";
    public static long Sent => _sent;
    public static long Received => _got;

    /// <summary>
    /// The session's update rate, as the server advertised it.
    /// </summary>
    /// <remarks>
    /// The server carries its own per session (5..64, 20 by default) and announces it on join and
    /// whenever it changes, so the send rate and the body's interpolation both follow it without
    /// reconnecting.
    /// </remarks>
    public static int TickHz => _tickHz;

    /// <summary>A copy of what is known about the other players.</summary>
    public static List<Peer> Peers()
    {
        lock (_gate)
            return [.. _peers.Values.Select(p => new Peer
            {
                Pid = p.Pid, Name = p.Name, X = p.X, Y = p.Y, Z = p.Z,
                Heading = p.Heading, Speed = p.Speed, At = p.At, HasPos = p.HasPos,
                ClipKey = p.ClipKey, ClipFrames = p.ClipFrames, ClipRate = p.ClipRate,
                ClipDataOff = p.ClipDataOff, ClipIndex = p.ClipIndex, AnchorKey = p.AnchorKey,
                HasFrame = p.HasFrame, Frame = p.Frame,
                Prim = p.Prim, Variant = p.Variant, VarFlags = p.VarFlags,
                HasEntry = p.HasEntry, EntryX = p.EntryX, EntryY = p.EntryY, EntryZ = p.EntryZ,
                HasMat = p.HasMat, SwordBone = p.SwordBone,
                SegSeq = p.SegSeq, SegKey = p.SegKey, SegFrames = p.SegFrames,
                SegRate = p.SegRate, SegDataOff = p.SegDataOff, SegIndex = p.SegIndex,
                Dust = p.Dust, Fx = p.Fx,
            })];
    }

    /// <summary>Gets a ticket into an online server, or null and why not. ⚠ Waits on the internet.</summary>
    public delegate string? TicketSource(out string why);

    static TicketSource? _tickets;
    static string _ticket = "";
    static int _ticketsGot;

    /// <summary>Join a session. <paramref name="spec"/> is <c>host:port</c> or just a port.</summary>
    /// <param name="tickets">For an online server: it lets nobody in without one (OnlineServers.Ticket).</param>
    public static bool Start(string spec, string name, Action<string> say, TicketSource? tickets = null)
    {
        Stop();
        if (!Resolve(spec, out var ep, out var problem)) { say("join: " + problem); return false; }
        _server = ep;
        _name = string.IsNullOrWhiteSpace(name) ? "player" : name.Trim();
        _pid = 0;
        _key = "";
        _sent = _got = 0;
        _state = "joining";
        _rulesApplied = "";                 // a new session's rules run even if the text matches
        _tickets = tickets;
        _ticket = "";
        _ticketsGot = 0;
        lock (_gate) _peers.Clear();

        try
        {
            _sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)
            {
                ReceiveTimeout = 50,
            };
        }
        catch (Exception e) { say("join: no socket (" + e.Message + ")"); return false; }

        Win32.BeginTimePeriod();            // (so the waits in the loop end when they should)
        _run = true;
        _thread = new Thread(Loop) { IsBackground = true, Name = "mn-mp" };
        _thread.Start();
        say($"joining {ep} as {_name} ...");
        Win32.Log($"mp: joining {ep} as {_name}");
        return true;
    }

    public static void Stop()
    {
        if (!_run && _sock is null) return;
        _run = false;
        try
        {
            if (_pid > 0 && _sock is not null && _server is not null)
                SendRaw($"{{\"t\":\"bye\",\"pid\":{_pid},\"key\":{Json.Quote(_key)}}}");
        }
        catch { }
        try { _thread?.Join(300); } catch { }
        try { _sock?.Dispose(); } catch { }
        _sock = null;
        _thread = null;
        _state = "off";
        _pid = 0;
        lock (_gate) _peers.Clear();
        Win32.Log("mp: left the session");
    }

    /// <summary>`host:port`, `:port` or `port` -> an endpoint on this machine unless told otherwise.</summary>
    public static bool Resolve(string spec, out IPEndPoint ep, out string problem)
    {
        ep = new IPEndPoint(IPAddress.Loopback, 0);
        problem = "";
        var s = (spec ?? "").Trim();
        if (s.Length == 0) { problem = "no server given"; return false; }
        var host = "127.0.0.1";
        var portText = s;
        int colon = s.LastIndexOf(':');
        if (colon >= 0)
        {
            if (colon > 0) host = s[..colon];
            portText = s[(colon + 1)..];
        }
        if (!int.TryParse(portText, out var port) || port is < 1 or > 65535)
        { problem = $"'{spec}' is not a port"; return false; }
        if (!IPAddress.TryParse(host, out var ip))
        {
            try
            {
                var found = Dns.GetHostAddresses(host)
                               .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
                if (found is null) { problem = $"'{host}' did not resolve"; return false; }
                ip = found;
            }
            catch (Exception e) { problem = $"'{host}' did not resolve ({e.Message})"; return false; }
        }
        ep = new IPEndPoint(ip, port);
        return true;
    }

    /// <summary>
    /// Ask one server what it is, without joining. Used by the `servers` listing.
    /// </summary>
    /// <remarks>Its own short-lived socket, so it can be called while a session is running.</remarks>
    public static string? Hello(IPEndPoint ep, int timeoutMs = 350) => OnlineServers.Hello(ep, timeoutMs);

    /// <summary>Not in this session, and why: told in the console, and no more asking.</summary>
    static void TurnedAway(string why)
    {
        _state = "refused";
        _pid = 0;
        _run = false;
        lock (_gate) _peers.Clear();
        Win32.Log("mp: not let in: " + why);
        DevConsole.Log("the server: " + why);
    }

    // ── the loop ────────────────────────────────────────────────────────────────────────────
    static void Loop()
    {
        long nextJoin = 0;
        var pace = new SendClock();
        var buf = new byte[4096];
        while (_run)
        {
            try
            {
                long now = Environment.TickCount64;

                if (_pid == 0 && now >= nextJoin)
                {
                    // an online server: a ticket first, got here so nothing of the game waits for it
                    if (_tickets is not null && _ticket.Length == 0)
                    {
                        var t = _tickets(out var why);
                        if (!_run) break;
                        if (t is null) { TurnedAway(why); break; }
                        _ticket = t;
                        _ticketsGot++;
                    }
                    SendRaw($"{{\"t\":\"join\",\"name\":{Json.Quote(_name)}" + (Options.Brain ? ",\"brain\":true" : "")
                            + (_ticket.Length > 0 ? $",\"ticket\":{Json.Quote(_ticket)}" : "") + "}");
                    nextJoin = Environment.TickCount64 + 1000;
                }
                TryGoToLevel(now);

                // One message a round, and never waiting for one past the next position: a wait that only a message
                // ended sent our position when the server's next snapshot came, not when it was due.
                if (_pid > 0 && pace.Due(_tickHz)) SendPos();
                if (!_sock!.Poll(_pid > 0 ? pace.Wait() : 50_000, SelectMode.SelectRead)) continue;
                int n;
                var from = (EndPoint)new IPEndPoint(IPAddress.Any, 0);
                try { n = _sock.ReceiveFrom(buf, ref from); }
                catch (SocketException) { continue; }
                if (n <= 0) continue;
                _got++;
                Handle(Encoding.UTF8.GetString(buf, 0, n));
            }
            catch (Exception e)
            {
                Win32.Log("mp: " + e.Message);
                Thread.Sleep(200);
            }
        }
    }

    static string _rulesApplied = "";

    /// <summary>
    /// The server's rules: console commands every player in the session runs, one per line, the
    /// way the server window's "Server rules" editor holds them.
    /// </summary>
    /// <remarks>
    /// ⚠ ONCE PER TEXT, not once per message. A rejoin (after a "bust") repeats the joined reply,
    /// and running `load C01` again on every rejoin would throw the player back to the start.
    /// Blank lines and lines starting with <c>#</c> or <c>//</c> are notes. Each command is echoed
    /// into the console with where it came from, so a player can see what the server did.
    /// </remarks>
    static void ApplyRules(string? text)
    {
        text ??= "";
        if (text == _rulesApplied) return;
        _rulesApplied = text;
        int n = 0;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("//")) continue;
            DevConsole.Queue(line, "server rule");
            n++;
        }
        Win32.Log($"mp: server rules: {n} command(s)");
        if (n > 0) DevConsole.Log($"the server ran {n} rule command(s) on this copy");
    }

    static string _brainLoaded = "";

    /// <summary>The server's samurai copy goes wherever the session is, by itself (once per level).</summary>
    static void BrainFollowLevel()
    {
        if (!Options.Brain || _level.Length == 0 || _level == _brainLoaded) return;
        _brainLoaded = _level;
        Win32.Log($"mp: BRAIN -- loading the session's level '{_level}' to run its samurai");
        DevConsole.Queue("load " + _level, "server brain");
    }

    /// <summary>
    /// The session's level changed (the server window's Change level): every copy loads it.
    /// </summary>
    /// <remarks>
    /// ⚠ EVERYONE FOLLOWS (the author: "when i switch levels it switches level for all players"): only the server
    /// window can change it (a client's request is refused), so each copy runs the same `load` the brain
    /// uses, which takes vanilla and custom names. Snapshots carry the level too ("lv"), so a copy that
    /// missed the one "level" datagram (seen 2026-11-24: one of two copies never heard it) still follows.
    /// </remarks>
    static void FollowLevel(string level, string from)
    {
        var was = _level;
        _level = level;
        if (string.Equals(level, was, StringComparison.OrdinalIgnoreCase)) return;
        Win32.Log($"mp: the session moved to level {_level} (from {from})");
        if (Options.Brain) { BrainFollowLevel(); return; }
        if (_level.Length == 0) return;
        _goPending = false; _wentToLevel = true;      // this load is the one `go` was waiting for
        DevConsole.Log($"the server moved the session to '{_level}' -- loading it");
        DevConsole.Queue("load " + _level, "server level change");
    }

    static volatile bool _goPending, _wentToLevel;

    /// <summary>
    /// Started with <c>go</c> (the launcher's LAN button): load the session's level once, as soon as
    /// we are joined and the main menu is really up.
    /// </summary>
    /// <remarks>
    /// ⚠ NOT BEFORE THE MENU: a copy started joined is still in its intro movies when the server answers,
    /// and a level load then is a load from nowhere. The menu announces itself (MenuHook.FrontendAt);
    /// three seconds after that the page is parsed. A copy already in a level is left alone.
    /// The load is the console's own `load`, queued like a server level change.
    /// </remarks>
    static void TryGoToLevel(long now)
    {
        if (!_goPending || _level.Length == 0) return;      // no level yet: the level message loads it (FollowLevel)
        long fe = MenuHook.FrontendAt;
        if (fe == 0 || now - fe < 3000) return;
        _goPending = false;
        if (GameApi.Player() != IntPtr.Zero) { Win32.Log("mp: started to join and go, but a level is already up -- staying"); return; }
        _wentToLevel = true;
        Win32.Log($"mp: started from the launcher's LAN button -- going to the session's level '{_level}'");
        DevConsole.Queue("load " + _level, "joined from the launcher");
    }

    static void Handle(string msg)
    {
        var t = Json.Str(msg, "t");
        switch (t)
        {
            case "joined":
                _pid = Json.Int(msg, "pid");
                _key = Json.Str(msg, "key") ?? "";
                _tickHz = Math.Clamp(Json.Int(msg, "tick", 20), 5, SendClock.MaxHz);
                _level = Json.Str(msg, "level") ?? "";
                _state = "in";
                _joinedAt = Environment.TickCount64;
                _ticketsGot = 0;
                Win32.Log($"mp: joined as player {_pid}, level '{_level}', {_tickHz} Hz");
                DevConsole.Log($"joined as player {_pid}" +
                               (_level.Length > 0 ? $" — the session is on '{_level}'" : ""));
                ApplyRules(Json.Str(msg, "rules"));
                BrainFollowLevel();
                if (Options.GoToLevel && !_wentToLevel && !Options.Brain) _goPending = true;
                break;

            case "rules":
                ApplyRules(Json.Str(msg, "rules"));
                break;

            case "snap":
                ApplySnapshot(msg);
                if (Json.Str(msg, "lv") is { Length: > 0 } lv && !string.Equals(lv, _level, StringComparison.OrdinalIgnoreCase))
                    FollowLevel(lv, "a snapshot");
                break;

            case "level":
                FollowLevel(Json.Str(msg, "level") ?? _level, "the level message");
                break;

            case "tick":
                _tickHz = Math.Clamp(Json.Int(msg, "tick", _tickHz), 5, SendClock.MaxHz);
                break;

            case "full":
                _state = "full";
                DevConsole.Log($"that session is full ({Json.Int(msg, "max")} players)");
                _run = false;
                break;

            case "no":
                // an online server doesn't let us in (or not any more). A ticket it doesn't know is used up or too
                // old -- the server was started again, say: one more, but not for ever
                if (_pid == 0 && _tickets is not null && Json.Bool(msg, "again") && _ticketsGot < 4)
                {
                    Win32.Log("mp: that ticket is used up -- getting another");
                    _ticket = "";
                    break;
                }
                TurnedAway(Json.Str(msg, "why") ?? "you can't be on this server");
                break;

            case "bust":
                // the slot was lost (the server restarted, or we were timed out): ask again
                Win32.Log("mp: the server does not know this slot, rejoining");
                _pid = 0;
                _state = "joining";
                break;

            case "info":
                _serverName = Json.Str(msg, "name") ?? "";
                break;

            case "ehps":
                EnemyHp.FromServer(Json.Int(msg, "lvl", int.MinValue), Json.Int(msg, "ep"), Json.Floats(msg, "e"), Json.Int(msg, "hits") == 1);
                break;

            case "ehits":
                EnemyHp.FromServerHits(Json.Int(msg, "lvl", int.MinValue), Json.Int(msg, "ep"), Json.Doubles(msg, "h"));
                break;

            case "anims":
                SlidingDoors.FromServer(Json.Int(msg, "lvl", int.MinValue), Json.Doubles(msg, "a") ?? []);
                break;

            case "doors":
                Doors.FromServer(Json.Int(msg, "lvl", int.MinValue), Json.Doubles(msg, "d") ?? []);
                break;

            case "brks":
                Breakables.FromServer(Json.Int(msg, "lvl", int.MinValue), Json.Floats(msg, "b") ?? []);
                break;

            case "erespawn":
                EnemyHp.ServerRespawn(Json.Int(msg, "lvl", int.MinValue), Json.Int(msg, "ep"));
                break;

            case "es":
                EnemySync.FromHost(Json.Int(msg, "lvl", int.MinValue), Json.Int(msg, "pid", -1), Json.Doubles(msg, "e"));
                break;

            case "eord":
                SamuraiOrders.FromServer(Json.Int(msg, "lvl", int.MinValue), Json.Doubles(msg, "o"), Json.Int(msg, "v", 1), Json.Doubles(msg, "pl"), Json.Int(msg, "see") == 1);
                break;

            case "sanim":
                SamuraiOrders.FromAnim(Json.Int(msg, "lvl", int.MinValue), Json.Int(msg, "pid", -1), Json.Doubles(msg, "a"));
                break;

            case "sfol":
                SamuraiOrders.FromAuthority(Json.Int(msg, "lvl", int.MinValue), Json.Int(msg, "pid", -1), Json.Doubles(msg, "s"), Json.Num(msg, "ms"));
                break;

            case "eown":
                EnemySync.FromServerOwners(Json.Int(msg, "lvl", int.MinValue), Json.Doubles(msg, "o"));
                break;
        }
    }

    /// <summary>Joined, with a slot: messages can be sent.</summary>
    public static bool InSession => _run && _pid > 0;

    /// <summary>The lowest player number in the session: who owns a samurai the server has not assigned.</summary>
    public static int LowestPid
    {
        get
        {
            lock (_gate) return _peers.Count == 0 ? _pid : Math.Min(_pid, _peers.Keys.Min());
        }
    }

    public static int PeerCount { get { lock (_gate) return _peers.Count; } }

    /// <summary>The samurai near our ninja, for the server's split: "enear" {lvl, n:[id, dist, ...]}.</summary>
    public static void SendEnemyNear(int lvl, List<double> rows)
    {
        if (!InSession) return;
        var sb = new StringBuilder(64 + 12 * rows.Count);
        sb.Append("{\"t\":\"enear\",\"pid\":").Append(_pid).Append(",\"key\":").Append(Json.Quote(_key))
          .Append(",\"lvl\":").Append(lvl).Append(",\"n\":[");
        for (int i = 0; i < rows.Count && i < 120; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(((long)rows[i]).ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        sb.Append("]}");
        SendRaw(sb.ToString());
    }

    /// <summary>The host's samurai: "es" {lvl, e:[id,prim,x,y,z,fx,fz,clipKey,frame,rate,...]}.</summary>
    public static void SendEnemyState(int lvl, List<double> rows)
    {
        if (!InSession) return;
        const int per = 10, rowsPer = 12;
        for (int at = 0; at < rows.Count; at += per * rowsPer)
        {
            var sb = new StringBuilder(96 + 80 * rowsPer);
            sb.Append("{\"t\":\"es\",\"pid\":").Append(_pid).Append(",\"key\":").Append(Json.Quote(_key))
              .Append(",\"lvl\":").Append(lvl).Append(",\"e\":[");
            int end = Math.Min(rows.Count, at + per * rowsPer);
            for (int i = at; i < end; i++)
            {
                if (i > at) sb.Append(',');
                int col = (i - at) % per;
                // ids, models and clip keys are integers; the rest to a few decimals
                if (col is 0 or 1 or 7) sb.Append(((long)rows[i]).ToString(System.Globalization.CultureInfo.InvariantCulture));
                else sb.Append(rows[i].ToString("0.###", System.Globalization.CultureInfo.InvariantCulture));
            }
            sb.Append("]}");
            SendRaw(sb.ToString());
        }
    }

    /// <summary>Samurai health this copy saw drop: "ehp" {lvl, ep, e:[id,prim,hp,...]}.</summary>
    public static void SendEnemyHp(int lvl, int ep, List<(uint Id, uint Prim, float Hp)> rows)
    {
        if (!InSession) return;
        for (int at = 0; at < rows.Count; at += 40)
        {
            var sb = new StringBuilder(64 + 24 * 40);
            sb.Append("{\"t\":\"ehp\",\"pid\":").Append(_pid).Append(",\"key\":").Append(Json.Quote(_key))
              .Append(",\"lvl\":").Append(lvl).Append(",\"ep\":").Append(ep).Append(",\"e\":[");
            for (int i = at; i < Math.Min(rows.Count, at + 40); i++)
            {
                if (i > at) sb.Append(',');
                sb.Append(rows[i].Id).Append(',').Append(rows[i].Prim).Append(',').Append(Json.F(rows[i].Hp));
            }
            sb.Append("]}");
            SendRaw(sb.ToString());
        }
    }

    /// <summary>
    /// The samurai this copy is the authority for: "spos" v2 {lvl, ms, s:[id, x, y, z, fx, fz, moveSet,
    /// clipKey, walkSpeed, walkPhase, ...]} (fx, fz = row 0 of its root turn; walkPhase -1 = not walking;
    /// the last two were the clip's frame and rate before 2026-12-09, which nothing read). The server passes the accepted rows on to the others ("sfol"), with
    /// ms -- this copy's clock when it sampled them, so the others pace them by it.
    /// </summary>
    public static void SendSamuraiPositions(int lvl, List<(uint Id, float X, float Y, float Z, float Fx, float Fz, int Ms, uint Key, float Spd, float Ph)> rows, double sampleMs)
    {
        if (!InSession) return;
        // ⚠ 10 ROWS A PACKET (~90 bytes each): 24 would pass the 1200-byte datagram limit
        for (int at = 0; at < rows.Count; at += 10)
        {
            var sb = new StringBuilder(80 + 90 * 10);
            sb.Append("{\"t\":\"spos\",\"v\":2,\"pid\":").Append(_pid).Append(",\"key\":").Append(Json.Quote(_key))
              .Append(",\"lvl\":").Append(lvl)
              .Append(",\"ms\":").Append(Math.Round(sampleMs, 1).ToString(System.Globalization.CultureInfo.InvariantCulture))
              .Append(",\"s\":[");
            for (int i = at; i < Math.Min(rows.Count, at + 10); i++)
            {
                if (i > at) sb.Append(',');
                var r = rows[i];
                sb.Append(r.Id).Append(',').Append(Json.F(r.X)).Append(',').Append(Json.F(r.Y)).Append(',').Append(Json.F(r.Z))
                  .Append(',').Append(Json.F(r.Fx)).Append(',').Append(Json.F(r.Fz)).Append(',').Append(r.Ms)
                  .Append(',').Append(r.Key).Append(',').Append(Json.F(r.Spd)).Append(',').Append(Json.F(r.Ph));
            }
            sb.Append("]}");
            SendRaw(sb.ToString());
        }
    }

    /// <summary>Hits OUR player landed: "ehit" {lvl, ep, h:[n, id, prim, type, dx, dy, dz, drop, before, ...]}, 10 a packet.</summary>
    public static void SendEnemyHits(int lvl, int ep, List<double> rows)
    {
        if (!InSession) return;
        for (int at = 0; at < rows.Count; at += 90)
        {
            var sb = new StringBuilder(96 + 8 * 90);
            sb.Append("{\"t\":\"ehit\",\"pid\":").Append(_pid).Append(",\"key\":").Append(Json.Quote(_key))
              .Append(",\"lvl\":").Append(lvl).Append(",\"ep\":").Append(ep).Append(",\"h\":[");
            for (int i = at; i < Math.Min(rows.Count, at + 90); i++)
            {
                if (i > at) sb.Append(',');
                sb.Append(Math.Round(rows[i], 3).ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            SendRaw(sb.Append("]}").ToString());
        }
    }

    /// <summary>The samurai at peace whose own eyes have OUR player right now: "esee" {lvl, s:[id, ...]}. The server notices by it.</summary>
    public static void SendSamuraiSees(int lvl, List<uint> ids)
    {
        if (!InSession) return;
        var sb = new StringBuilder(96 + 8 * ids.Count);
        sb.Append("{\"t\":\"esee\",\"pid\":").Append(_pid).Append(",\"key\":").Append(Json.Quote(_key))
          .Append(",\"lvl\":").Append(lvl).Append(",\"s\":[");
        for (int i = 0; i < Math.Min(ids.Count, 60); i++) { if (i > 0) sb.Append(','); sb.Append(ids[i]); }
        SendRaw(sb.Append("]}").ToString());
    }

    /// <summary>Clip starts of the samurai this copy is the authority for: "sanim" {lvl, a:[id, key, i2, f3, f4, f5, ...]}.</summary>
    public static void SendSamuraiAnims(int lvl, List<double> rows)
    {
        if (!InSession) return;
        for (int at = 0; at < rows.Count; at += 6 * 14)
        {
            var sb = new StringBuilder(96 + 70 * 14);
            sb.Append("{\"t\":\"sanim\",\"pid\":").Append(_pid).Append(",\"key\":").Append(Json.Quote(_key))
              .Append(",\"lvl\":").Append(lvl).Append(",\"a\":[");
            for (int i = at; i < Math.Min(rows.Count, at + 6 * 14); i++)
            {
                if (i > at) sb.Append(',');
                double v = rows[i];
                if ((i - at) % 6 is 0 or 1 or 2) sb.Append((long)v); else sb.Append(Json.F((float)v));
            }
            sb.Append("]}");
            SendRaw(sb.ToString());
        }
    }

    /// <summary>One squad's stripped data for the server's samurai brain: "elvl" ("g": 1 = its behaviour is the GAME's here).</summary>
    public static void SendSamuraiSquad(int lvl, uint squadId, List<double> members, List<double> route, int endIdle, int moveSet, bool gameRuns = false)
    {
        if (!InSession) return;
        var c = System.Globalization.CultureInfo.InvariantCulture;
        var sb = new StringBuilder(128 + 12 * (members.Count + route.Count));
        sb.Append("{\"t\":\"elvl\",\"pid\":").Append(_pid).Append(",\"key\":").Append(Json.Quote(_key))
          .Append(",\"lvl\":").Append(lvl).Append(",\"sq\":").Append(squadId).Append(",\"m\":[");
        for (int i = 0; i < members.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(i % 7 is 0 or 1 ? ((long)members[i]).ToString(c) : members[i].ToString("0.###", c));
        }
        sb.Append("],\"r\":[");
        for (int i = 0; i < route.Count; i++) { if (i > 0) sb.Append(','); sb.Append(route[i].ToString("0.#", c)); }
        sb.Append("],\"p\":[").Append(endIdle).Append(',').Append(moveSet).Append(']');
        if (gameRuns) sb.Append(",\"g\":1");
        sb.Append('}');
        SendRaw(sb.ToString());
    }

    /// <summary>Just arrived on a level: ask for its samurai health table straight away.</summary>
    public static void AskEnemyTable(int lvl)
    {
        if (!InSession) return;
        SendRaw($"{{\"t\":\"ehpq\",\"pid\":{_pid},\"key\":{Json.Quote(_key)},\"lvl\":{lvl}}}");
    }

    /// <summary>Things this copy broke: "brk" {lvl, b:[id,prim,...]}.</summary>
    public static void SendBreaks(int lvl, List<(uint Id, uint Prim)> rows)
    {
        if (!InSession) return;
        for (int at = 0; at < rows.Count; at += 60)
        {
            var sb = new StringBuilder(64 + 16 * 60);
            sb.Append("{\"t\":\"brk\",\"pid\":").Append(_pid).Append(",\"key\":").Append(Json.Quote(_key))
              .Append(",\"lvl\":").Append(lvl).Append(",\"b\":[");
            for (int i = at; i < Math.Min(rows.Count, at + 60); i++)
            {
                if (i > at) sb.Append(',');
                sb.Append(rows[i].Id).Append(',').Append(rows[i].Prim);
            }
            sb.Append("]}");
            SendRaw(sb.ToString());
        }
    }

    /// <summary>Doors this copy opened: "door" {lvl, d:[id,prim,fx,fy,fz,...]}.</summary>
    public static void SendDoors(int lvl, List<(uint Id, uint Prim, float X, float Y, float Z)> rows)
    {
        if (!InSession) return;
        for (int at = 0; at < rows.Count; at += 30)
        {
            var sb = new StringBuilder(64 + 48 * 30);
            sb.Append("{\"t\":\"door\",\"pid\":").Append(_pid).Append(",\"key\":").Append(Json.Quote(_key))
              .Append(",\"lvl\":").Append(lvl).Append(",\"d\":[");
            for (int i = at; i < Math.Min(rows.Count, at + 30); i++)
            {
                if (i > at) sb.Append(',');
                var r = rows[i];
                sb.Append(r.Id).Append(',').Append(r.Prim).Append(',').Append(Json.F(r.X)).Append(',').Append(Json.F(r.Y)).Append(',').Append(Json.F(r.Z));
            }
            sb.Append("]}");
            SendRaw(sb.ToString());
        }
    }

    /// <summary>One-shot animations this copy started (sliding doors...): "anim" {lvl, a:[kind,id,prim,msg,...]}.</summary>
    public static void SendAnims(int lvl, List<(byte Kind, uint Id, uint Prim, uint Msg)> rows)
    {
        if (!InSession) return;
        for (int at = 0; at < rows.Count; at += 40)
        {
            var sb = new StringBuilder(64 + 32 * 40);
            sb.Append("{\"t\":\"anim\",\"pid\":").Append(_pid).Append(",\"key\":").Append(Json.Quote(_key))
              .Append(",\"lvl\":").Append(lvl).Append(",\"a\":[");
            for (int i = at; i < Math.Min(rows.Count, at + 40); i++)
            {
                if (i > at) sb.Append(',');
                var r = rows[i];
                sb.Append(r.Kind).Append(',').Append(r.Id).Append(',').Append(r.Prim).Append(',').Append(r.Msg);
            }
            sb.Append("]}");
            SendRaw(sb.ToString());
        }
    }

    /// <summary>Just arrived on a level: ask which one-shot animations already ran there.</summary>
    public static void AskAnims(int lvl)
    {
        if (!InSession) return;
        SendRaw($"{{\"t\":\"animq\",\"pid\":{_pid},\"key\":{Json.Quote(_key)},\"lvl\":{lvl}}}");
    }

    /// <summary>Just arrived on a level: ask which doors are already open there.</summary>
    public static void AskDoors(int lvl)
    {
        if (!InSession) return;
        SendRaw($"{{\"t\":\"doorq\",\"pid\":{_pid},\"key\":{Json.Quote(_key)},\"lvl\":{lvl}}}");
    }

    /// <summary>Just arrived on a level: ask what is already broken there.</summary>
    public static void AskBreaks(int lvl)
    {
        if (!InSession) return;
        SendRaw($"{{\"t\":\"brkq\",\"pid\":{_pid},\"key\":{Json.Quote(_key)},\"lvl\":{lvl}}}");
    }

    /// <summary>Ask the server to bring every samurai on a level back, for everyone.</summary>
    public static void SendEnemyRespawn(int lvl)
    {
        if (!InSession) return;
        SendRaw($"{{\"t\":\"erespawn\",\"pid\":{_pid},\"key\":{Json.Quote(_key)},\"lvl\":{lvl}}}");
    }

    /// <remarks>
    /// ⚠ THE LAST PACKET OF A SNAPSHOT IS WHAT PRUNES. The server splits a snapshot across
    /// datagrams and marks every one but the last with <c>more</c>; only the unmarked one may
    /// remove players we no longer heard about, or a four-player session would lose everybody who
    /// did not fit in the first datagram.
    /// </remarks>
    static void ApplySnapshot(string msg)
    {
        var rows = Json.Rows(msg, "players");
        bool last = !Json.Bool(msg, "more");
        var seen = new HashSet<int>();
        lock (_gate)
        {
            foreach (var row in rows)
            {
                int pid = Json.Int(row, "pid", -1);
                if (pid < 0) continue;
                seen.Add(pid);
                if (!_peers.TryGetValue(pid, out var p)) _peers[pid] = p = new Peer { Pid = pid };
                p.Name = Json.Str(row, "name") ?? p.Name;
                if (Json.Vec3(row, "p", out var x, out var y, out var z))
                {
                    p.X = x; p.Y = y; p.Z = z; p.HasPos = true;
                }
                if (Json.Num(row, "h") is double h) p.Heading = (float)h;
                if (Json.Num(row, "frame") is double fr) { p.Frame = (float)fr; p.HasFrame = true; }
                if (Json.Num(row, "clip_key") is double ck) p.ClipKey = (uint)ck;
                if (Json.Num(row, "cf") is double cf) p.ClipFrames = (ushort)cf;
                if (Json.Num(row, "cr") is double cr) p.ClipRate = (ushort)cr;
                if (Json.Num(row, "co") is double co) p.ClipDataOff = (uint)co;
                if (Json.Num(row, "ci") is double ci) p.ClipIndex = (int)ci;
                if (Json.Num(row, "ak") is double ak) p.AnchorKey = (uint)ak;
                if (Json.Vec3(row, "pe", out var ex, out var ey, out var ez))
                {
                    p.EntryX = ex; p.EntryY = ey; p.EntryZ = ez; p.HasEntry = true;
                }
                if (Json.Mat9(row, "pm", p.Mat)) p.HasMat = true;
                if (Json.Num(row, "wb") is double wb) p.SwordBone = (uint)wb;
                if (Json.Num(row, "seg_seq") is double sq) p.SegSeq = (uint)sq;
                if (Json.Num(row, "seg_key") is double sk) p.SegKey = (uint)sk;
                if (Json.Num(row, "sf") is double sf) p.SegFrames = (ushort)sf;
                if (Json.Num(row, "sr") is double sr) p.SegRate = (ushort)sr;
                if (Json.Num(row, "so") is double so) p.SegDataOff = (uint)so;
                if (Json.Num(row, "si") is double si) p.SegIndex = (int)si;
                if (Json.Num(row, "prim") is double pm) p.Prim = (uint)pm;
                if (Json.Num(row, "vid") is double vd) p.Variant = (uint)vd;
                if (Json.Num(row, "vf") is double vf) p.VarFlags = (uint)vf;
                if (Json.Num(row, "speed") is double sp) p.Speed = (float)sp;
                if (Json.Floats(row, "fd") is float[] fd) p.Dust = fd;
                if (Json.Floats(row, "fx") is float[] fxv) p.Fx = fxv;
                p.At = Environment.TickCount64;
            }
            // ⚠ A PLAYER IS DROPPED ON AGE, NOT ON ABSENCE FROM ONE DATAGRAM. The rows of one
            // snapshot arrive split across several packets, so "not in this one" does not mean
            // gone — but the last packet of a snapshot is the one that can say so, and anything
            // that has not been mentioned for two seconds has left (or its copy died).
            if (last)
            {
                var stale = _peers.Where(kv => !seen.Contains(kv.Key)
                                               && Environment.TickCount64 - kv.Value.At > 2000)
                                  .Select(kv => kv.Key).ToList();
                foreach (var pid in stale) _peers.Remove(pid);
            }
        }
    }

    /// <remarks>
    /// ⚠ SENT EVEN WITH NOWHERE TO REPORT. In a menu or during a load there is no player to read,
    /// and a client that goes quiet is timed out of its slot after five seconds — so the next
    /// thing it said came back as <c>bust</c> and it had to rejoin, which is a session that looks
    /// like it keeps dropping. A <c>pos</c> with no <c>p</c> keeps the slot and tells the others
    /// exactly the truth: this player is in the session but is not anywhere yet.
    /// </remarks>
    static bool _wasHidden;
    static int _hidLogs;

    static void SendPos()
    {
        var sb = new StringBuilder(160);
        sb.Append("{\"t\":\"pos\",\"pid\":").Append(_pid)
          .Append(",\"key\":").Append(Json.Quote(_key));
        // the GAME's level index, so the server's samurai brain knows who stands on which level
        sb.Append(",\"gl\":").Append(EnemyHp.LevelPublic);
        // ⚠ HIDDEN (grass / camouflage / balance rope): the server never makes us a NEW target then
        // (the author 2026-12-09). Sent EVERY time, 0 or 1 -- the server keeps the last value of each field.
        bool hid = GameApi.Hidden();
        sb.Append(",\"hid\":").Append(hid ? 1 : 0);
        if (hid != _wasHidden)
        {
            _wasHidden = hid;
            if (_hidLogs++ < 60) Win32.Log(hid ? "mp: our ninja is HIDDEN -- samurai that have not seen us will not pick us"
                                               : "mp: our ninja is out of hiding");
        }
        if (GameApi.WorldPos(out var x, out var y, out var z))
            sb.Append(",\"p\":[").Append(Json.F(x)).Append(',').Append(Json.F(y)).Append(',').Append(Json.F(z))
              .Append("],\"h\":").Append(Json.F(HeadingFrom(x, z)))
              .Append(",\"speed\":").Append(Json.F(_speed));

        // ⚠ WHICH CLIP WE ARE IN, so the others can pose our body with OUR animation rather than
        // with whatever their own player happens to be doing. Portable: a content hash plus a
        // directory index from a shared anchor. The server relays whatever we put here verbatim.
        if (P2Body.MyClip(out var ck, out var cf, out var cr, out var co, out var ci, out var ak,
                          out var cfr))
            sb.Append(",\"frame\":").Append(Json.F(cfr))
              .Append(",\"clip_key\":").Append(ck)
              .Append(",\"cf\":").Append(cf)
              .Append(",\"cr\":").Append(cr)
              .Append(",\"co\":").Append(co)
              .Append(",\"ci\":").Append(ci)
              .Append(",\"ak\":").Append(ak);

        // ⚠ AND WHERE THE RENDERER HAS US, which is the only place the jump exists: the position
        // above is a navmesh node and does not move while airborne.
        if (P2Body.MyEntryPos(out var ex, out var ey, out var ez))
            sb.Append(",\"pe\":[").Append(Json.F(ex)).Append(',').Append(Json.F(ey))
              .Append(',').Append(Json.F(ez)).Append(']');

        // ⚠ AND OUR ORIENTATION AS THE RENDERER HAS IT. Sent as nine floats and used verbatim,
        // because a heading derived from movement is a noise direction while standing still.
        if (P2Body.MyEntryMat(_matBuf))
        {
            var mat = _matBuf;
            sb.Append(",\"pm\":[");
            for (int i = 0; i < 9; i++) { if (i > 0) sb.Append(','); sb.Append(Json.F(mat[i])); }
            sb.Append(']');
        }

        // ⚠ AND OUR LAST SEGMENT. An attack, a sword draw or any other one-shot never reaches the
        // per-frame blend call, so it travels as its own event: a counter plus the clip's identity.
        if (P2Body.MySegment(out var sq, out var sk, out var sf, out var sr, out var so, out var si))
            sb.Append(",\"seg_seq\":").Append(sq)
              .Append(",\"seg_key\":").Append(sk)
              .Append(",\"sf\":").Append(sf)
              .Append(",\"sr\":").Append(sr)
              .Append(",\"so\":").Append(so)
              .Append(",\"si\":").Append(si);

        // which bone our sword is on: 31 the hand, 34 the back
        var wb = P2Body.MySwordBone();
        if (wb != 0) sb.Append(",\"wb\":").Append(wb);

        // which ninja we are, and whether the hat is on
        if (P2Body.MyLook(out var prim, out var vid, out var vf))
            sb.Append(",\"prim\":").Append(prim)
              .Append(",\"vid\":").Append(vid)
              .Append(",\"vf\":").Append(vf);

        // our recent footfalls, so the others can kick up the same dust under our body
        FootDust.AppendTo(sb);
        RemoteFx.AppendTo(sb);
        sb.Append('}');
        SendRaw(sb.ToString());
    }

    // ── which way we are facing, from where we have been ────────────────────────────────────
    //
    // ⚠ FROM MOVEMENT, NOT FROM A FIELD. The body a session stands for has to face somewhere, and
    // the player's own orientation is a matrix in the render-side transform; the direction of
    // travel is what the Frida worker used and it is right whenever anyone is looking. A stationary
    // player keeps the last heading rather than snapping to north.
    static float _lastX, _lastZ, _heading, _speed;
    static readonly float[] _matBuf = new float[9];
    static bool _haveLast;

    /// <summary>
    /// Which way we are facing, from where we have been.
    /// </summary>
    /// <remarks>
    /// ⚠ THE THRESHOLD IS THE WHOLE BUG behind a body that turns around when its player hits
    /// while standing still: at half a unit the delta is noise, so its direction is arbitrary and a
    /// hit's jitter can spin the body. So the step has to be real (<see cref="FACE_MIN"/>), and a
    /// NEAR-REVERSAL is refused unless the step is unambiguously big
    /// (<see cref="FACE_TRUST"/>) -- jitter then cannot flip the facing, while a genuine turn still
    /// lands immediately.
    /// <para>
    /// ⚠ AND IT TURNS ON EVERY QUALIFYING SAMPLE. Requiring two consecutive samples to agree --
    /// which is what I tried -- updates the facing every other sample and the body jitters as it
    /// walks.
    /// </para>
    /// </remarks>
    // ⚠ THE SENDER'S OWN NUMBERS, which are not the local facing path's. The JS compares
    // SQUARED distances here -- hd2 > 25.0 and hd2 > 400.0 -- i.e. 5 units to believe a direction
    // and 20 units before one may REVERSE the facing. I had 8 for the reversal, taken from the
    // local path, and a hit's lunge clears 8 easily: the body still spun at the end of a swing.
    const float FACE_MIN = 5.0f;
    const float FACE_TRUST = 20.0f;

    static float _dirX, _dirZ = 1f;

    /// <summary>
    /// ⚠ C01: the game position's z is PINNED (21584) while the ninja is drawn elsewhere, so a
    /// heading from its motion only saw sideways steps -- "doesn't rotate the right way". On
    /// shipped levels (not the known-good custom one) the heading follows the DRAWN position.
    /// </summary>
    static float HeadingFrom(float x, float z)
    {
        if (P2Body.MotionFromEntry && P2Body.MyEntryPos(out var ex, out _, out var ez)) return Heading(ex, ez);
        return Heading(x, z);
    }

    static float Heading(float x, float z)
    {
        float movedHeading = 0f;
        bool confident = false;

        if (_haveLast)
        {
            float dx = x - _lastX, dz = z - _lastZ;
            float dl = MathF.Sqrt(dx * dx + dz * dz);
            _speed = dl;
            if (dl > FACE_MIN)
            {
                float nx = dx / dl, nz = dz / dl;
                movedHeading = MathF.Atan2(nx, nz);
                float fdot = nx * _dirX + nz * _dirZ;
                if (fdot > -0.2f || dl > FACE_TRUST)
                {
                    _dirX = nx; _dirZ = nz;
                    // moving forward, unambiguously: here the movement direction IS the facing,
                    // which is the only moment a candidate can be scored honestly
                    confident = fdot > 0.7f && dl > FACE_MIN;
                }
                else _faceRejected++;
            }
        }
        _lastX = x; _lastZ = z; _haveLast = true;

        float fromMatrix = TrueFacing(movedHeading, confident);
        return float.IsNaN(fromMatrix) ? MathF.Atan2(_dirX, _dirZ) : fromMatrix;
    }

    static long _faceRejected;

    // ── the player's REAL facing, calibrated against the matrix ──────────────────────────────

    /// <summary>
    /// The candidate element pairs that could encode the forward direction.
    /// </summary>
    /// <remarks>
    /// ⚠ CALIBRATED, NEVER GUESSED. Picking a basis out of this matrix by eye is what made the
    /// body invisible once already. Each candidate is scored only while the player is moving
    /// unambiguously forward -- the one moment when the movement direction and the facing are the
    /// same thing -- and nothing is used until one has clearly won.
    /// </remarks>
    static readonly (int A, int B, float S)[] FaceCandidates =
    [
        (0, 2, 1f), (0, 2, -1f), (2, 0, 1f), (2, 0, -1f),
        (6, 8, 1f), (6, 8, -1f), (8, 6, 1f), (8, 6, -1f),
    ];

    static readonly float[] _faceScore = new float[8];
    static int _faceSamples, _facePick = -1;
    static bool _saidFacing;

    static float TrueFacing(float movedHeading, bool confident)
    {
        if (!P2Body.MyEntryMat(_matBuf)) return float.NaN;

        if (_facePick < 0)
        {
            if (!confident) return float.NaN;
            for (int i = 0; i < FaceCandidates.Length; i++)
            {
                var (ai, bi, sign) = FaceCandidates[i];
                float ang = MathF.Atan2(_matBuf[ai] * sign, _matBuf[bi] * sign);
                float d = ang - movedHeading;
                while (d > MathF.PI) d -= MathF.PI * 2f;
                while (d < -MathF.PI) d += MathF.PI * 2f;
                _faceScore[i] += MathF.Cos(d);
            }
            if (++_faceSamples < 30) return float.NaN;

            int best = 0;
            for (int i = 1; i < _faceScore.Length; i++) if (_faceScore[i] > _faceScore[best]) best = i;
            // it has to be a clear win, and actually agree: otherwise keep using movement
            float second = float.MinValue;
            for (int i = 0; i < _faceScore.Length; i++) if (i != best && _faceScore[i] > second) second = _faceScore[i];
            if (_faceScore[best] < _faceSamples * 0.8f || _faceScore[best] - second < _faceSamples * 0.3f)
            {
                _faceSamples = 0;
                Array.Clear(_faceScore);
                return float.NaN;
            }
            _facePick = best;
            var (pa, pb, ps) = FaceCandidates[best];
            Win32.Log($"mp: the player's facing reads from the render entry's 3x3 "
                      + $"(elements {pa}/{pb}{(ps < 0 ? ", negated" : "")}, agreement "
                      + $"{_faceScore[best] / _faceSamples:0.00}) — standing turns and backing up "
                      + "are now right, not inferred from movement");
        }

        var (a, b, sg) = FaceCandidates[_facePick];
        float outAng = MathF.Atan2(_matBuf[a] * sg, _matBuf[b] * sg);
        if (!float.IsFinite(outAng)) return float.NaN;
        if (!_saidFacing) _saidFacing = true;
        return outAng;
    }

    static void SendRaw(string json)
    {
        try
        {
            if (_sock is null || _server is null) return;
            _sock.SendTo(Encoding.UTF8.GetBytes(json), _server);
            _sent++;
        }
        catch (Exception e) { Win32.Log("mp send: " + e.Message); }
    }

    /// <summary>One line for `mp` and `show all`.</summary>
    public static string Status()
    {
        if (!_run) return "mp: not in a session  (`servers` then `join 1`)";
        var peers = Peers();
        var who = peers.Count == 0 ? "nobody else yet" : string.Join(", ",
            peers.Select(p => $"{p.Name}#{p.Pid}" + (p.HasPos ? "" : " (no position)")));
        return $"mp: {_state} at {Where} as player {_pid}" +
               (_level.Length > 0 ? $", level '{_level}'" : "") +
               $"  —  {who}  [sent {_sent}, got {_got}]";
    }
}
