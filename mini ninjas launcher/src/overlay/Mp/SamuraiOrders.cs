using System.Text;
using MiniNinjas.Overlay.Console;
using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay.Mp;

/// <summary>
/// The game side of the server's samurai brain (step 1: idle guards and patrols): REPORT this
/// level's stripped samurai data to the server once, and FOLLOW the server's orders.
/// </summary>
/// <remarks>
/// ⚠ ORDERS, NOT PLACEMENT. Moving the game's samurai from outside (MoveToMatPos every frame)
/// crashed three times on the engine's position assert. A move ORDER (ZFFActor slot 338
/// MoveToPosition(pos, dir), the one MpBodies used) never did: the samurai walks there itself, with
/// its own animation and pathfinding. Each order is given ONCE, when the server's changes -- ten a
/// second was the jitter -- and again only if the samurai has stopped short of it.
/// <para>
/// ⚠ THE SQUAD'S OWN PATROL IS PUT ON HOLD (CPPScript::ZSquad +0x44 m_bDisabled), or it would walk
/// the soldiers its own way against the server. The soldiers' own scripts keep running, so they
/// still see a player and fight -- while a samurai is in a fight here its own AI has it, and orders
/// wait (spotting and chasing move to the server in step 2).
/// </para>
/// <para>
/// Squad id = the lowest member id (the same in every copy). Report "elvl" per squad:
/// {lvl, sq, m:[id, prim, x, y, z, dx, dz, ...], r:[x, y, z, ...], p:[endAsIdle, moveSet]}.
/// Orders "eord": {lvl, o:[id, seq, kind, x, y, z, dx, dz, ...]}, kind 0 stand, 1 walk to.
/// </para>
/// </remarks>
internal static unsafe class SamuraiOrders
{
    const uint FN_SCRIPT_DAMAGE = 0x6e0cf0, FN_REF = 0x4f8f60, FN_TO_WORLD = 0x42f090;
    const int SLOT_MOVE_TO_POSITION = 338, ACTOR_POS = 0x458;
    const int SC_SQUAD = 0xd0, SC_TASKS = 0x4, SC_GOALS = 0x54, SC_START_POS = 0x158, SC_START_DIR = 0x164;
    const int SQ_DISABLED = 0x44, SQ_CURRENT = 0xd0;
    const int PATROL_POINTS = 0x74, PATROL_MOVESET = 0x88, PATROL_END_IDLE = 0x8d;

    static bool Plausible(uint p) => p > 0x10000 && p < 0x7ff00000;
    static uint U(IntPtr a) => Mem.Readable(a, 4) ? *(uint*)a : 0;
    static string Cls(uint obj) => Plausible(obj) && Mem.Readable((IntPtr)obj, 4) ? Rtti.Name(*(uint*)obj) : "";

    static int _lvl = int.MinValue, _reportedLvl = int.MinValue;
    static long _reportAt;
    static readonly HashSet<uint> _reportedSquads = [];
    static long _nextTick;
    static readonly List<IntPtr> _held = [];                 // squad scripts we put on hold
    static readonly object _gate = new();
    /// <summary>A server order. Auth (v3) = the player whose copy runs this samurai; 0 = an old server (the lowest player).</summary>
    struct Ord { public int Seq, Kind, Target, Auth; public float X, Y, Z, Dx, Dz, Sx, Sy, Sz; }
    static readonly Dictionary<uint, Ord> _orders = [];
    static int _ordersLvl = int.MinValue;
    sealed class Given
    {
        public int Seq; public long At; public float Tx, Ty, Tz; public bool Released;
        // its own measured pace here, and the multiplier that makes it keep up with its authority
        public float LastPx, LastPz, Speed, Mult = 1f; public long LastPosAt;
        // after OUR player: since when, when it was last told "you see them" and how often, since when it
        // has been idle again, whether what it "sees" is only our word, and what it has done since
        public long MineAt, AlertAt, IdleSince; public int Alerts; public bool Forced, PushedIn, Struck, LateSaid, WasFighting;
        // at its post: since when its eyes have had our player, when it was last calmed, its eyes shut until
        public long SeenAt, CalmedAt, EyesShutUntil;
    }
    static readonly Dictionary<IntPtr, Given> _given = [];
    /// <summary>The server takes "this samurai sees my player" from the copies (orders with "see": 1).</summary>
    static bool _serverEyes;
    static readonly List<uint> _seesUs = [];
    static long _nextSees;
    static int _seenSaid, _alerts, _alertLogs, _seenLogs, _struck, _refusedSeen;
    static long _struckSumMs;
    static int _issued, _waitingFight, _reportSquads, _behLogs;
    /// <summary>Samurai of squads the GAME runs here (a behaviour not decoded): orders 0/1 are not given.</summary>
    static readonly HashSet<uint> _gameRun = [];
    /// <summary>
    /// Those squads, and the ones of them put on hold HERE because another copy runs them: their
    /// behaviour (a patrol, a formation) walked them its own way under the placing -- the pathfinder
    /// went one way while the samurai was shown another. Let go when this copy runs one of them.
    /// </summary>
    static readonly HashSet<IntPtr> _gameRunSquads = [], _folHeld = [];

    static List<uint> Vec(IntPtr at, int max = 64)
    {
        var l = new List<uint>();
        uint b = U(at), e = U(at + 4);
        if (!Plausible(b) || e < b || e - b > 4u * (uint)max) return l;
        for (uint p = b; p < e; p += 4) l.Add(U((IntPtr)p));
        return l;
    }

    static bool SoldierShaped(IntPtr sc)
    {
        var fn = (uint*)((IntPtr)U(sc) + 38 * 4);
        return Mem.Readable((IntPtr)fn, 4) && *fn == (uint)(nint)Mem.Va(FN_SCRIPT_DAMAGE);
    }

    /// <summary>Every actor pointer this class holds, dropped -- without touching a single actor.</summary>
    static void Forget()
    {
        SamuraiPlace.Clear();
        _held.Clear(); _given.Clear(); _reportedSquads.Clear(); _quiet.Clear(); _gameRun.Clear(); _gameRunSquads.Clear(); _folHeld.Clear();
        _behLogs = _alertLogs = _seenLogs = 0; _sped.Clear(); _placed.Clear(); _ownClip.Clear(); _stopped.Clear(); _tooFarLogged.Clear(); _pst.Clear(); _lastSpdSet.Clear();
    }

    /// <summary>
    /// From P2Body's scene-teardown hook, while the level is still whole: the actors are about to be
    /// freed. ⚠ The same level loaded again keeps its level number, so Tick would never notice --
    /// a freed samurai's address reused by a new actor would be moved to an old samurai's spot.
    /// </summary>
    public static void OnSceneTeardown()
    {
        try
        {
            Forget();
            _lvl = int.MinValue;
            lock (_gate) { _orders.Clear(); _trk.Clear(); _skew.Clear(); _ordersLvl = int.MinValue; }
        }
        catch { }
    }

    /// <summary>On the player's engine step.</summary>
    public static void Tick()
    {
        long now = Environment.TickCount64;
        // every frame: the followed samurai are placed (the rest runs ten times a second)
        try { if (EnemyHp.LevelPublic == _lvl && MpClient.InSession) PlaceFrame(now); } catch { }
        if (now < _nextTick) return;
        _nextTick = now + 100;
        try
        {
            int lvl = EnemyHp.LevelPublic;
            if (lvl != _lvl)
            {
                _lvl = lvl;
                Forget();
                lock (_gate) { _orders.Clear(); _trk.Clear(); _skew.Clear(); _ordersLvl = lvl; }
                return;
            }
            if (!MpClient.InSession) { Release(); return; }
            if (now - EnemyHp.LevelAt < 2500) return;          // let the level settle first
            // every 5 s for squads not reported yet: a culled samurai does not step, so it is only
            // known once a player comes near it
            if (_reportedLvl != lvl || now - _reportAt > 5000) { Report(lvl); _reportedLvl = lvl; _reportAt = now; }
            Follow(now);
        }
        catch { }
    }

    // ── the report ──────────────────────────────────────────────────────────────────────────

    static void Report(int lvl)
    {
        var bySquad = new Dictionary<uint, List<(IntPtr A, uint Id, uint Prim, IntPtr Sc)>>();
        foreach (var (a, id, prim) in EnemyHp.Known())
        {
            if (EnemyHp.IsDeadPublic(a) || EnemySync.IsAnimal(a)) continue;
            var sc = EnemyHp.ScriptOfPublic(a);
            if (sc == IntPtr.Zero || !SoldierShaped(sc)) continue;
            uint sq = U(sc + SC_SQUAD);
            if (!Plausible(sq)) continue;
            if (!bySquad.TryGetValue(sq, out var l)) bySquad[sq] = l = [];
            l.Add((a, id, prim, sc));
        }
        int before = _reportSquads;
        foreach (var (sq, members) in bySquad)
        {
            if (_reportedSquads.Contains(sq)) continue;
            var m = new List<double>();
            foreach (var (a, id, prim, sc) in members)
            {
                // the ZIdleGoal spot and facing, or where it started
                float x = *(float*)(sc + SC_START_POS), y = *(float*)(sc + SC_START_POS + 4), z = *(float*)(sc + SC_START_POS + 8);
                float dx = *(float*)(sc + SC_START_DIR), dz = *(float*)(sc + SC_START_DIR + 8);
                foreach (var g in Vec(sc + SC_GOALS))
                    if (Cls(g).Contains("ZIdleGoal") && Mem.Readable((IntPtr)g, 0x30))
                    {
                        var gp = (IntPtr)g;
                        if (*(byte*)(gp + 0x2c) != 0) { x = *(float*)(gp + 0x14); y = *(float*)(gp + 0x18); z = *(float*)(gp + 0x1c); dx = *(float*)(gp + 0x20); dz = *(float*)(gp + 0x28); }
                        break;
                    }
                if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z)) continue;
                m.AddRange([id, prim, x, y, z, float.IsFinite(dx) ? dx : 0, float.IsFinite(dz) ? dz : 1]);
            }
            if (m.Count == 0) continue;
            uint sid = members.Min(t => t.Id);

            // a patrolling squad: its route, in world space
            var r = new List<double>();
            int endIdle = 0, moveSet = 0;
            uint cur = U((IntPtr)sq + SQ_CURRENT);
            if (Cls(cur).Contains("Patrol"))
            {
                var gp = (IntPtr)cur;
                endIdle = Mem.Readable(gp + PATROL_END_IDLE, 1) ? *(byte*)(gp + PATROL_END_IDLE) : 0;
                moveSet = (int)U(gp + PATROL_MOVESET);
                foreach (var (wx, wy, wz) in Route(U(gp + PATROL_POINTS))) r.AddRange([wx, wy, wz]);
            }
            // ⚠ ON HOLD ONLY IF THE SERVER CAN RUN IT: standing guards (no behaviour, or an empty one)
            // and patrols whose route was read. Any other behaviour -- a patrol of a kind not decoded
            // yet -- stays the GAME's: holding every squad stopped C07's patrols dead (the author 2026-11-24:
            // "the samurais still weren't doing their routes"). Its authority copy just reports where
            // they are; the other copies place them there.
            string beh = Cls(cur);
            bool serverRuns = cur == 0 || beh.Length == 0 || beh.Contains("Empty") || (beh.Contains("Patrol") && r.Count >= 6);
            if (_behLogs++ < 20) Win32.Log($"samurai brain: squad {sid} ({members.Count} samurai): behaviour '{(beh.Length > 0 ? beh : "none")}'{(beh.Contains("Patrol") ? $", route {r.Count / 3} point(s)" : "")} -- {(serverRuns ? "the server runs it" : "the GAME runs it (not decoded); positions are shared")}");
            if (!serverRuns)
            {
                foreach (var (_, mid, _, _) in members) _gameRun.Add(mid);
                _gameRunSquads.Add((IntPtr)sq);
                MpClient.SendSamuraiSquad(lvl, sid, m, [], endIdle, moveSet, gameRuns: true);
                _reportedSquads.Add(sq);
                _reportSquads++;
                continue;
            }
            if (Mem.Readable((IntPtr)sq + SQ_DISABLED, 1) && *(byte*)((IntPtr)sq + SQ_DISABLED) == 0)
            {
                *(byte*)((IntPtr)sq + SQ_DISABLED) = 1;
                _held.Add((IntPtr)sq);
            }
            MpClient.SendSamuraiSquad(lvl, sid, m, r, endIdle, moveSet);
            _reportedSquads.Add(sq);
            _reportSquads++;
        }
        if (_reportSquads == before) return;
        Win32.Log($"samurai brain: reported {_reportSquads} squad(s) of level {lvl} to the server; {_held.Count} squad(s) put on hold here (the server runs them)");
    }

    static List<(float, float, float)> Route(uint reftab)
    {
        var l = new List<(float, float, float)>();
        if (!Plausible(reftab) || !Cls(reftab).Contains("REFTAB")) return l;
        try
        {
            var vt = (IntPtr)U((IntPtr)reftab);
            int count = ((delegate* unmanaged[Thiscall]<IntPtr, int>)(*(IntPtr*)(vt + 8 * 4)))((IntPtr)reftab);
            var getRef = (delegate* unmanaged[Thiscall]<IntPtr, int, uint>)(*(IntPtr*)(vt + 13 * 4));
            var w = stackalloc float[3];
            for (int i = 0; i < count && i < 64; i++)
            {
                uint r = getRef((IntPtr)reftab, i);
                var obj = r == 0 ? IntPtr.Zero : ((delegate* unmanaged[Cdecl]<uint, IntPtr>)Mem.Va(FN_REF))(r);
                if (obj == IntPtr.Zero) continue;
                var geom = Cls((uint)(nint)obj).Length > 0 && Plausible(U(obj + 4)) ? (IntPtr)U(obj + 4) : obj;
                w[0] = w[1] = w[2] = 0;
                ((delegate* unmanaged[Thiscall]<IntPtr, float*, void>)Mem.Va(FN_TO_WORLD))(geom, w);
                if (float.IsFinite(w[0]) && float.IsFinite(w[1]) && float.IsFinite(w[2])) l.Add((w[0], w[1], w[2]));
            }
        }
        catch { }
        return l;
    }

    /// <summary>Back to the game's own way: the patrols we held go on again.</summary>
    static void Release()
    {
        foreach (var a in _quiet.Keys.ToList()) { Unquiet(a); EnemySync.StopShow(a); NormalSpeed(a, null); }
        SamuraiPlace.Clear();
        _placed.Clear(); _pst.Clear();
        foreach (var sq in _held.Concat(_folHeld))
            try { if (Mem.Readable(sq + SQ_DISABLED, 1)) *(byte*)(sq + SQ_DISABLED) = 0; } catch { }
        _held.Clear(); _folHeld.Clear();
        _reportedSquads.Clear();
        _reportedLvl = int.MinValue;
    }

    // ── the orders ──────────────────────────────────────────────────────────────────────────

    /// <summary>From the network thread: "eord".</summary>
    public static void FromServer(int lvl, double[]? o, int version, double[]? seen = null, bool eyes = false)
    {
        if (o == null) return;
        _serverEyes = eyes;
        if (seen != null)
        {
            string pl = string.Join(", ", seen.Select(v => ((int)v).ToString()));
            if (pl != _lastSeen) { _lastSeen = pl; Win32.Log($"samurai brain: the server sees player(s) [{pl}] on level {lvl} -- only they can be noticed"); }
        }
        int w = version >= 3 ? 13 : version >= 2 ? 12 : 8;
        lock (_gate)
        {
            if (lvl != _ordersLvl) return;
            for (int i = 0; i + w - 1 < o.Length; i += w)
            {
                var r = new Ord { Seq = (int)o[i + 1], Kind = (int)o[i + 2], X = (float)o[i + 3], Y = (float)o[i + 4], Z = (float)o[i + 5], Dx = (float)o[i + 6], Dz = (float)o[i + 7] };
                if (w >= 12) { r.Target = (int)o[i + 8]; r.Sx = (float)o[i + 9]; r.Sy = (float)o[i + 10]; r.Sz = (float)o[i + 11]; }
                if (w >= 13) r.Auth = (int)o[i + 12];
                if (_orders.TryGetValue((uint)o[i], out var before) && before.Auth != r.Auth && r.Auth > 0 && _authLogs++ < 30)
                    Win32.Log($"samurai brain: samurai {(uint)o[i]} is now run by player {r.Auth}'s copy (was {(before.Auth > 0 ? $"player {before.Auth}" : "nobody yet")}){(r.Auth == MpClient.Pid ? " -- that's us" : "")}");
                if (!_orders.TryGetValue((uint)o[i], out var was) || was.Kind != r.Kind) _kindChanges++;
                _orders[(uint)o[i]] = r;
            }
            int[] k = new int[4];
            foreach (var v in _orders.Values) if (v.Kind is >= 0 and < 4) k[v.Kind]++;
            string sum = $"{_orders.Count} samurai: {k[0]} standing, {k[1]} walking, {k[2]} chasing, {k[3]} fighting";
            if (sum != _lastSum && _orderLogs++ < 40) { _lastSum = sum; Win32.Log($"samurai brain: server orders for level {lvl} -- {sum}"); }
        }
    }
    static string _lastSum = "", _lastMatch = "", _lastSeen = "";
    static int _authLogs;

    // ── clips: the authority's ActivateAnimSegment calls, replayed on the other copies ────────
    /// <summary>The samurai this copy is the authority for this tick (actor -> id).</summary>
    static readonly Dictionary<IntPtr, uint> _authActors = [];
    static readonly List<double> _animOut = [];
    static readonly List<(uint Id, uint Key, int I2, float F3, float F4, float F5)> _animIn = [];
    static bool _replayingClip;
    /// <summary>The last clip a samurai shown here started by itself: OUR hit on it makes it flinch at once.</summary>
    static readonly Dictionary<IntPtr, (uint Key, long At)> _ownClip = [];
    static int _clipsSame;
    /// <summary>Is this samurai run by another player's copy, and only shown on this one? (Game thread.)</summary>
    public static bool ShownFromAnother(IntPtr a) => _placed.ContainsKey(a);
    static int _clipsSent, _clipsPlayed, _clipsMissing, _clipLogs;
    static int _ownStarts, _clipsSeenAt, _playedSeenAt, _missingSeenAt;
    static uint _ownLastKey;
    const uint FN_ACTIVATE_SEGMENT = 0x516a80;
    const int SLOT_ACTIVATE_SEGMENT = 100;

    /// <summary>
    /// From the ActivateAnimSegment hook (SamuraiAnimProbe): a samurai started a clip. If this copy is
    /// its authority, the start goes to the others. RE 21:43: one-off clips (idles, attacks, hits)
    /// start here as (clip, 1, 0, -1, 1) mostly; walk/run cycles do NOT (they are the locomotion's
    /// m_LCMoveAnim, +0x500).
    /// </summary>
    public static void OnClipStart(IntPtr a, uint key, int i2, float f3, float f4, float f5)
    {
        // RE (2026-12-09 "some animations dont align up all the way"): a samurai SHOWN here starting a
        // clip of its OWN (not one its authority started) -- its own script still runs on this copy
        if (!_replayingClip && _placed.ContainsKey(a)) { _ownStarts++; _ownLastKey = key; _ownClip[a] = (key, Environment.TickCount64); }
        if (_replayingClip || !_authActors.TryGetValue(a, out uint id)) return;
        if (!float.IsFinite(f3) || !float.IsFinite(f4) || !float.IsFinite(f5)) return;
        lock (_gate) { if (_animOut.Count < 600) _animOut.AddRange([id, key, i2, f3, f4, f5]); }
    }

    /// <summary>From the network thread: "sanim" -- another copy's samurai clip starts.</summary>
    public static void FromAnim(int lvl, int from, double[]? v)
    {
        if (v == null || from == MpClient.Pid) return;
        lock (_gate)
        {
            if (lvl != _ordersLvl) return;
            for (int i = 0; i + 5 < v.Length && _animIn.Count < 200; i += 6)
                _animIn.Add(((uint)v[i], (uint)v[i + 1], (int)v[i + 2], (float)v[i + 3], (float)v[i + 4], (float)v[i + 5]));
        }
    }

    /// <summary>Send ours, play theirs (on the samurai this copy shows from another).</summary>
    static void ClipsTick(int lvl, Dictionary<uint, IntPtr> byId)
    {
        List<double>? send = null;
        List<(uint Id, uint Key, int I2, float F3, float F4, float F5)>? play = null;
        lock (_gate)
        {
            if (_animOut.Count > 0) { send = new(_animOut); _animOut.Clear(); }
            if (_animIn.Count > 0) { play = new(_animIn); _animIn.Clear(); }
        }
        if (send != null) { _clipsSent += send.Count / 6; MpClient.SendSamuraiAnims(lvl, send); }
        if (play == null) return;
        foreach (var (id, key, i2, f3, f4, f5) in play)
        {
            if (!byId.TryGetValue(id, out var a) || !_placed.ContainsKey(a)) continue;      // only ones we show
            // ⚠ IT IS PLAYING THAT ALREADY: our own hit made it flinch here at once, and the copy that runs
            // it now says the same flinch, a moment later -- starting it again would be a stutter
            if (_ownClip.TryGetValue(a, out var mine) && mine.Key == key && Environment.TickCount64 - mine.At < 700) { _clipsSame++; _ownClip.Remove(a); continue; }
            var clip = EnemySync.ClipOf(key);
            if (clip == IntPtr.Zero) { _clipsMissing++; continue; }
            var fn = (IntPtr)U((IntPtr)U(a) + SLOT_ACTIVATE_SEGMENT * 4);
            if (fn != Mem.Va(FN_ACTIVATE_SEGMENT)) continue;
            _replayingClip = true;
            try
            {
                ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, int, float, float, float, IntPtr>)fn)(a, clip, i2, f3, f4, f5);
                _clipsPlayed++;
                if (_clipLogs++ < 10) Win32.Log($"samurai brain: samurai {id} plays clip {key:x8} as its authority started it ({i2}, {f3:0.##}, {f4:0.##}, {f5:0.##})");
            }
            catch { }
            finally { _replayingClip = false; }
        }
    }

    // ── placing: a followed samurai is put where its authority has it, every frame ─────────────
    /// <summary>The samurai this copy shows from another copy (actor -> id).</summary>
    static readonly Dictionary<IntPtr, uint> _placed = [];
    static readonly HashSet<IntPtr> _placedNow = [];
    static readonly HashSet<IntPtr> _stopped = [];
    /// <summary>
    /// ⚠ HOW FAR BEHIND ITS AUTHORITY A FOLLOWED SAMURAI IS SHOWN. Rows come about every 100 ms (one
    /// per Follow tick), so the moment shown must stay behind the newest row by more than that plus
    /// the network's jitter -- otherwise it runs out of rows and has to guess ahead.
    /// </summary>
    const double PLACE_DELAY_MS = 150;
    const uint FN_CALC_CEN_SIZE = 0x50cf10, FN_MOVE_TO_MAT_POS = 0x517df0, FN_STOP_PATH = 0x517010;
    const int SLOT_MOVE_TO_MAT_POS = 144, SLOT_STOP_PATH = 341, SLOT_SET_ROOT_TM = 317;

    /// <summary>What the placing keeps per followed samurai.</summary>
    sealed class PState
    {
        public float S;                                     // the sign of row 0 of its own 3x3 (0 = not read yet)
        public int LastHits = -1; public double LastHitAt;  // the engine's own update placing it through the stub
        public double OutsideAt, ResyncAt;
        public float OutX = float.NaN, OutY, OutZ, OutH;    // the last placing from here
        public bool HasCur; public float Cx, Cy, Cz;        // where it was drawn last frame
        public bool HasT; public float Tx, Ty, Tz;          // where we put it last frame
        public readonly SamuraiTrack.Smoother Sm = new();   // eases it over a new track or a jump in its target
        public bool HasH; public float LastH;               // the heading we put it at last frame
    }
    static readonly Dictionary<IntPtr, PState> _pst = [];
    // what the placing did, for the 5 s log line
    static int _hookPlaces, _outsidePlaces, _resyncs, _bigSteps, _displaced, _releaseResyncs, _frames, _eases, _snaps;
    static float _maxStep, _maxDrift;
    // the turn and the walk: facing checks / how far off; walk speed set; speed overwritten here; walk-cycle checks / sum off
    static int _faceN, _faceOff20, _spdSets, _spdLost, _phN;
    static float _faceMax, _faceSum, _phSum, _spdOurs, _spdTheirs;
    static int _spdN;
    /// <summary>Its move set's walk speed: m_LCMoveSet (+0x4c0) .m_PreferredSpeed (+0x28) x .m_MoveSpeedMultiplier (+0x2c).</summary>
    const int MS_PREFERRED_SPEED = 0x4e8, MS_SPEED_MULT = 0x4ec;
    /// <summary>m_LCState (+0x4a1: 1 = walking), m_LCMovePhase (+0x4a4: where in its walk cycle, 0..1), m_LCSpeed (+0x4b8).</summary>
    const int LC_STATE = 0x4a1, LC_MOVE_PHASE = 0x4a4, LC_SPEED = 0x4b8;
    static uint _maxStepId;

    /// <summary>A clock with sub-millisecond steps: TickCount64 moves in 15.6 ms steps, and a samurai placed by it moved in lumps.</summary>
    static double NowMs() => System.Diagnostics.Stopwatch.GetTimestamp() * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

    /// <summary>
    /// The samurai's ROOT position: its geom's +0x24 -- the point MoveToMatPos / SetRootTMParent set.
    /// ⚠ Not the actor's cached +0x458, which can sit above it: placing the root there floated the
    /// samurai up (the author 2026-11-24 20:30: "the samurais seem to randomly float up a bit").
    /// </summary>
    const int SLOT_GET_ACTOR_WORLD_POS = 320;
    const uint FN_GET_ACTOR_WORLD_POS = 0x516900;

    /// <summary>
    /// ZActor::GetActorWorldPosition(float* out) -- slot 320, 0x516900: the actor's model origin
    /// through its transform (0x42f090) = where the actor REALLY is (where it is drawn).
    /// </summary>
    /// <remarks>
    /// ⚠ +0x458 IS NOT THE POSITION: the prototype PDB names it m_LastShootIntoGroundPosition, the
    /// last point the actor was stuck to the ground. It lags a moving samurai and goes stale for one
    /// far from its player -- every row reported from it was why the shown samurai jittered back and
    /// forth, teleported, and hung in the air in the background (the author 2026-11-24 21:2x).
    /// </remarks>
    static bool WorldPos(IntPtr a, float* o)
    {
        var fn = (IntPtr)U((IntPtr)U(a) + SLOT_GET_ACTOR_WORLD_POS * 4);
        if (fn != Mem.Va(FN_GET_ACTOR_WORLD_POS)) return false;
        o[0] = o[1] = o[2] = float.NaN;
        try { ((delegate* unmanaged[Thiscall]<IntPtr, float*, void>)fn)(a, o); } catch { return false; }
        return Sane(o[0]) && Sane(o[1]) && Sane(o[2]) && !NearOrigin(o[0], o[1], o[2]);
    }

    static int _places, _placeSkips, _layoutLogs, _shownLogs, _rootLogs;
    static long _shownLogAt, _lcLogAt;
    static int _lcLogs;
    static bool Sane(float v) => float.IsFinite(v) && MathF.Abs(v) < 500000f;
    static bool NearOrigin(float x, float y, float z) => MathF.Abs(x) < 1f && MathF.Abs(y) < 1f && MathF.Abs(z) < 1f;
    /// <summary>Never teleported further than this when following begins: the two copies disagree that much only when one is wrong.</summary>
    const float PLACE_MAX_JUMP = 1500f;
    static readonly HashSet<uint> _tooFarLogged = [];
    /// <summary>Its pathfinder (where its own walk has it) is moved to where it is shown once they are this far apart.</summary>
    const float RESYNC_DRIFT = 120f;

    /// <summary>
    /// Every frame, for each followed samurai: where its authority had it PLACE_DELAY_MS ago (between
    /// the two rows around that moment, on the authority's own clock) goes into SamuraiPlace's table,
    /// and the samurai's own update puts it there (see SamuraiPlace). One the engine is NOT updating
    /// -- standing, so UpdatePosition sets nothing -- is placed from here, only when its spot changed.
    /// </summary>
    /// <remarks>
    /// ⚠ THE THREE OLD CRASHES (engine position assert 0x5110bc) were a NaN/huge position (16:27) and a
    /// samurai placed in the very frame it had loaded, one of them hidden (17:41, 17:45). So: never a
    /// value that is not finite and under 500000, never in the level's first 3 s, never while hidden,
    /// and never from a stale row.
    /// <para>
    /// ⚠ ITS OWN WALK STILL RUNS (WalkAfter's move orders), so the walk/run cycle plays; where its
    /// pathfinder gets more than RESYNC_DRIFT from where it is shown, MoveToMatPos (slot 144: navmesh
    /// lookup + the pathfinder's Teleport + the same SetRootTMParent) moves the pathfinder there and
    /// the walk is given again.
    /// </para>
    /// <para>
    /// ⚠ NO "LEARNED OFFSET" ANY MORE: the drawn position and the placed one are the same point (a
    /// standing samurai learned 0). The offset the moving ones learned was the engine putting them
    /// back at their pathfinder's spot each frame -- it ran away to its 300 cap and was itself a jump.
    /// </para>
    /// </remarks>
    static void PlaceFrame(long now)
    {
        if (_placed.Count == 0) { if (SamuraiPlace.Count > 0) SamuraiPlace.Clear(); return; }
        if (now - EnemyHp.LevelAt < 3000) return;
        double nowMs = NowMs(), rt = nowMs - PLACE_DELAY_MS;
        _frames++;
        var cur = stackalloc float[3];
        var eng = stackalloc float[3];
        var mat = stackalloc float[9];
        foreach (var (a, id) in _placed)
        {
            float x, y, z, h, spd = -1, ph = -1;
            bool ok;
            int epoch = 0;
            lock (_gate)
            {
                ok = _trk.TryGetValue(id, out var tr) && now - tr.RecvAt < FOL_FRESH_MS;
                x = y = z = h = 0;
                if (ok) { ok = tr!.SampleAt(rt, out x, out y, out z, out h); epoch = tr.Epoch; tr.MotionAt(rt, out spd, out ph); }
            }
            if (!ok) continue;                                   // gone quiet: it stays where it was put last
            if (EnemyHp.IsDeadPublic(a) || EnemyHp.HiddenPublic(a))
            {
                SamuraiPlace.Remove(a); _placeSkips++;
                if (_pst.TryGetValue(a, out var gone)) gone.Sm.Restart();   // eased in again if it comes back
                continue;
            }
            if (!Sane(x) || !Sane(y) || !Sane(z) || !float.IsFinite(h) || NearOrigin(x, y, z)) { _placeSkips++; continue; }
            if (!WorldPos(a, cur)) { _placeSkips++; continue; }  // not in the world here
            if (!_pst.TryGetValue(a, out var ps)) _pst[a] = ps = new PState();
            bool had = SamuraiPlace.Has(a);
            float jx = x - cur[0], jy = y - cur[1], jz = z - cur[2], j2 = jx * jx + jy * jy + jz * jz;
            if (!had && j2 > PLACE_MAX_JUMP * PLACE_MAX_JUMP)
            {
                _placeSkips++;
                if (_tooFarLogged.Add(id)) Win32.Log($"samurai brain: NOT placing samurai {id}: its authority has it at {x:0},{y:0},{z:0}, {MathF.Sqrt(j2):0} units from ours ({cur[0]:0},{cur[1]:0},{cur[2]:0})");
                continue;
            }
            // a new track (following began, or its authority changed / came back) or a jump in its
            // target: eased onto from where it is drawn, not jumped to (SamuraiTrack.Smoother)
            switch (ps.Sm.Step(epoch, nowMs, true, cur[0], cur[1], cur[2], ref x, ref y, ref z))
            {
                case 1: _eases++; break;
                case 2: _snaps++; break;
            }
            // what was DRAWN: a step of more than 40 units in one frame is a jump the player sees
            if (ps.HasCur)
            {
                float sx = cur[0] - ps.Cx, sy = cur[1] - ps.Cy, sz = cur[2] - ps.Cz, st = MathF.Sqrt(sx * sx + sy * sy + sz * sz);
                if (st > _maxStep) { _maxStep = st; _maxStepId = id; }
                if (st > 40f) _bigSteps++;
            }
            ps.HasCur = true; ps.Cx = cur[0]; ps.Cy = cur[1]; ps.Cz = cur[2];
            SamuraiPlace.Engine(a, out int hits, out int engN, eng);
            if (hits != ps.LastHits)
            {
                if (ps.LastHits >= 0 && hits > ps.LastHits) _hookPlaces += hits - ps.LastHits;
                ps.LastHits = hits; ps.LastHitAt = nowMs;
            }
            bool engineDrives = had && nowMs - ps.LastHitAt < 150;
            // the engine put it through us, yet it is drawn somewhere else: something else moved it
            if (engineDrives && ps.HasT)
            {
                float dx = cur[0] - ps.Tx, dy = cur[1] - ps.Ty, dz = cur[2] - ps.Tz;
                if (dx * dx + dy * dy + dz * dz > 25f * 25f) _displaced++;
            }
            // ⚠ THE TURN WE GAVE IT LAST FRAME, as its root has it now: the check that the facing sticks
            if (ps.HasH && RootRot(a, mat))
            {
                float off = MathF.Abs(SamuraiTrack.WrapHalf((MathF.Atan2(mat[0], mat[2]) - ps.LastH) / (2f * MathF.PI))) * 360f;
                _faceN++; _faceSum += off;
                if (off > _faceMax) _faceMax = off;
                if (off > 20f) _faceOff20++;
            }
            WalkLikeAuthority(a, spd, ph);
            if (!BuildMat(a, h, ps, mat)) { _placeSkips++; continue; }
            ps.HasH = true; ps.LastH = h;
            bool covered = SamuraiPlace.Covers(a) && SamuraiPlace.Set(a, mat, x, y, z);
            ps.HasT = true; ps.Tx = x; ps.Ty = y; ps.Tz = z;
            _places++;
            if (!covered)
            {
                // no stub for this one: the transform from here, every frame (the old way)
                if (SetRootTm(a, mat, x, y, z)) _outsidePlaces++;
                continue;
            }
            // standing (its own update sets nothing): placed from here, only when the spot or heading changed
            if (!engineDrives)
            {
                float ox = x - ps.OutX, oy = y - ps.OutY, oz = z - ps.OutZ, oh = MathF.Abs(h - ps.OutH);
                bool changed = float.IsNaN(ps.OutX) || ox * ox + oy * oy + oz * oz > 0.25f || oh > 0.01f || j2 > 1f;
                if (changed && SetRootTm(a, mat, x, y, z))
                {
                    _outsidePlaces++;
                    ps.OutsideAt = nowMs; ps.OutX = x; ps.OutY = y; ps.OutZ = z; ps.OutH = h;
                }
                continue;
            }
            ps.OutX = float.NaN;
            // its pathfinder, kept near where it is shown
            if (engN > 0)
            {
                float ex = eng[0] - x, ez = eng[2] - z, drift = MathF.Sqrt(ex * ex + ez * ez);
                if (drift > _maxDrift) _maxDrift = drift;
                if (drift > RESYNC_DRIFT && nowMs - ps.ResyncAt > 700)
                {
                    ps.ResyncAt = nowMs;
                    if (FullMove(a, mat, x, y, z))
                    {
                        _resyncs++;
                        if (_given.TryGetValue(a, out var g)) g.At = 0;    // its walk is given again at once
                    }
                }
            }
        }
    }

    /// <summary>
    /// Its own walk as its authority's: the same walk speed (so the same walk / jog / run clip, picked
    /// by speed out of the move set) and the same place in the walk cycle (nudged, not jumped).
    /// </summary>
    /// <remarks>
    /// ⚠ WHY IT RAN WHILE ITS AUTHORITY WALKED (2026-12-09: "their animations dont align"): every frame
    /// UpdatePosition asks the path follower for m_PreferredSpeed x m_MoveSpeedMultiplier of the actor's
    /// move set (+0x4e8 x +0x4ec -> path follower slot 50 SetDesiredSpeed), and 0x5173b0 picks the move
    /// clip whose own pace is nearest the path follower's speed. A patrol sets a walk speed (~100) with
    /// ZActor::SetMoveSet(set, level); on a copy that only SHOWS the samurai its squad is held, so it
    /// kept the run speed (315): the run cycle under a walking samurai, and its path follower running
    /// ahead of where it is shown (pulled back 10-39 times every 5 s).
    /// </remarks>
    static void WalkLikeAuthority(IntPtr a, float spd, float ph)
    {
        if (!Mem.Readable(a + LC_STATE, LC_SPEED + 4 - LC_STATE) || !Mem.Readable(a + MS_PREFERRED_SPEED, 8)) return;
        var pref = (float*)(a + MS_PREFERRED_SPEED);
        if (spd > 0 && spd < 2000f)
        {
            float cur = pref[0] * pref[1];
            if (_lastSpdSet.TryGetValue(a, out float was) && MathF.Abs(cur - was) > 1f) _spdLost++;
            if (MathF.Abs(cur - spd) > 0.5f || MathF.Abs(pref[1] - 1f) > 1e-3f) { pref[0] = spd; pref[1] = 1f; _spdSets++; }
            _lastSpdSet[a] = spd;
            float lc = *(float*)(a + LC_SPEED);
            if (float.IsFinite(lc) && lc > 1f) { _spdN++; _spdOurs += lc; _spdTheirs += spd; }
        }
        // the walk cycle: only while both walk; a fraction of the gap each frame, so the legs never jump
        if (ph >= 0 && *(sbyte*)(a + LC_STATE) == 1)
        {
            var mp = (float*)(a + LC_MOVE_PHASE);
            float mine = *mp;
            if (float.IsFinite(mine) && mine >= 0f && mine <= 1f)
            {
                float d = SamuraiTrack.WrapHalf(ph - mine);
                _phN++; _phSum += MathF.Abs(d);
                if (MathF.Abs(d) > 0.01f) *mp = SamuraiTrack.Wrap01(mine + d * 0.25f);
            }
        }
    }
    static readonly Dictionary<IntPtr, float> _lastSpdSet = [];

    /// <summary>
    /// The turn for a heading, in the form SetRootTMParent takes: row 0 = the facing the authority
    /// reported (row 0 of ITS root turn, RootRot), row 1 = up, row 2 on the side this samurai's own
    /// root turn has it (read once). A samurai whose root turn is not upright is not placed.
    /// </summary>
    /// <remarks>
    /// ⚠ NOT THE ACTOR'S OWN GEOM (actor +4): that is a child node whose 3x3 is the model's constant
    /// axis swap (0 0 1 | 0 1 0 | 1 0 0) -- every authority sent the same "facing" from it, and every
    /// followed samurai faced one way (the author 2026-12-09: "where they face doesent align"). The turn
    /// lives on the ROOT node (geom +0x50 -> +0x60 -> +4) that SetRootTMParent writes.
    /// <para>
    /// ⚠ MoveToMatPos / SetRootTMParent take a 3x3 ROTATION MATRIX -- nine floats. A 3-float direction
    /// made them read six floats of stack garbage as the samurai's rotation, and the engine's position
    /// check (0x5110bc) stopped the game the frame placing began (2026-11-24 20:01, 20:10).
    /// </para>
    /// </remarks>
    static bool BuildMat(IntPtr a, float heading, PState ps, float* mat)
    {
        if (ps.S == 0)
        {
            var own = stackalloc float[9];
            if (!RootRot(a, own)) return false;
            float side = SamuraiTrack.SideSign(own);
            if (MathF.Abs(side) < 0.9f || own[4] < 0.9f)
            {
                if (_layoutLogs++ < 3)
                    Win32.Log($"samurai brain: NOT placing a samurai -- its root turn is not upright: "
                              + string.Join(" ", Enumerable.Range(0, 9).Select(i => own[i].ToString("0.###"))));
                return false;
            }
            ps.S = side > 0 ? 1f : -1f;
            if (_layoutLogs++ < 3)
                Win32.Log($"samurai brain: root turn of a followed samurai {string.Join(" ", Enumerable.Range(0, 9).Select(i => own[i].ToString("0.###")))} -- row 2 on side {ps.S:+0;-0}");
        }
        SamuraiTrack.YawMatrix(MathF.Sin(heading), MathF.Cos(heading), ps.S, mat);
        for (int i = 0; i < 9; i++) if (!float.IsFinite(mat[i]) || MathF.Abs(mat[i]) > 1.01f) return false;
        return true;
    }

    /// <summary>
    /// The samurai's ROOT turn in the world -- what GetActorRootTM (ZFFActor slot 319, 0x5168d0 ->
    /// 0x430520) returns and SetRootTMParent takes -- read from memory, no engine call: the root node
    /// is geom (+4) -> parent (+0x50) -> its owner (+0x60) -> node (+4); its world turn = z, y, x sent
    /// through the node and each parent (+0x50) by the engine's own rotation (RotateByNode).
    /// </summary>
    /// <remarks>
    /// ⚠ READ, NOT CALLED: 0x42f120 stops the game (int3) for a root it does not like, and a geom with
    /// no parent would send GetActorRootTM through a null pointer.
    /// </remarks>
    static bool RootRot(IntPtr a, float* m)
    {
        var geom = (IntPtr)U(a + 4);
        if (!Plausible((uint)(nint)geom)) return false;
        var par = (IntPtr)U(geom + 0x50);
        if (!Plausible((uint)(nint)par)) return false;
        var owner = (IntPtr)U(par + 0x60);
        if (!Plausible((uint)(nint)owner)) return false;
        var node = (IntPtr)U(owner + 4);
        if (!Plausible((uint)(nint)node)) return false;
        if (_rootNodeLogs < 2) { _rootNodeLogs++; Win32.Log($"samurai brain: root node of a samurai = 0x{(nint)node:x} (geom's parent 0x{(nint)par:x}{(node == par ? ", the same node" : "")})"); }
        var v = stackalloc float[3];
        for (int r = 0; r < 3; r++)
        {
            v[0] = r == 2 ? 1f : 0f; v[1] = r == 1 ? 1f : 0f; v[2] = r == 0 ? 1f : 0f;     // row 0 <- z, row 1 <- y, row 2 <- x
            var n = node;
            for (int depth = 0; n != IntPtr.Zero && depth < 16; depth++)
            {
                if (!Mem.Readable(n, 0x54)) return false;
                var nm = (float*)n;
                for (int k = 0; k < 9; k++) if (!float.IsFinite(nm[k])) return false;
                SamuraiTrack.RotateByNode(nm, v);
                var up = (IntPtr)U(n + 0x50);
                n = Plausible((uint)(nint)up) ? up : IntPtr.Zero;
            }
            m[r * 3] = v[0]; m[r * 3 + 1] = v[1]; m[r * 3 + 2] = v[2];
        }
        for (int k = 0; k < 9; k++) if (!float.IsFinite(m[k]) || MathF.Abs(m[k]) > 1.5f) return false;
        return true;
    }
    static int _rootNodeLogs;

    /// <summary>ZActor::SetRootTMParent (0x516850) called straight -- not through the vtable, so not through our stub.</summary>
    static bool SetRootTm(IntPtr a, float* mat, float x, float y, float z)
    {
        var slot = (IntPtr)U((IntPtr)U(a) + SLOT_SET_ROOT_TM * 4);
        if (slot != Mem.Va(SamuraiPlace.FN_SET_ROOT_TM) && !SamuraiPlace.Covers(a)) return false;
        var pos = stackalloc float[3] { x, y, z };
        try { ((delegate* unmanaged[Thiscall]<IntPtr, float*, float*, void>)Mem.Va(SamuraiPlace.FN_SET_ROOT_TM))(a, mat, pos); return true; }
        catch { return false; }
    }

    /// <summary>
    /// ZActor::MoveToMatPos (slot 144, 0x517df0) + CalcCenSize: the navmesh spot for the position, its
    /// pathfinder Teleported there, then the same SetRootTMParent -- where it is shown becomes where its
    /// own walk has it.
    /// </summary>
    static bool FullMove(IntPtr a, float* mat, float x, float y, float z)
    {
        var fn = (IntPtr)U((IntPtr)U(a) + SLOT_MOVE_TO_MAT_POS * 4);
        if (fn != Mem.Va(FN_MOVE_TO_MAT_POS)) return false;
        var pos = stackalloc float[3] { x, y, z };
        try
        {
            ((delegate* unmanaged[Thiscall]<IntPtr, float*, float*, void>)fn)(a, mat, pos);
            ((delegate* unmanaged[Thiscall]<IntPtr, void>)Mem.Va(FN_CALC_CEN_SIZE))(a);
            return true;
        }
        catch { return false; }
    }

    /// <summary>
    /// No longer followed here (its own copy now, dead, or the authority went quiet): its pathfinder is
    /// moved to where it was last shown FIRST, so its own walk goes on from there and not from
    /// wherever its pathfinder had wandered -- that would be the jump.
    /// </summary>
    static void Unfollow(IntPtr a)
    {
        try
        {
            var mat = stackalloc float[9];
            var pos = stackalloc float[3];
            var eng = stackalloc float[3];
            if (!EnemyHp.IsDeadPublic(a) && !EnemyHp.HiddenPublic(a) && SamuraiPlace.Target(a, mat, pos))
            {
                bool engKnown = SamuraiPlace.Engine(a, out _, out int engN, eng) && engN > 0;
                float ex = eng[0] - pos[0], ez = eng[2] - pos[2];
                if (!engKnown || ex * ex + ez * ez > 20f * 20f)
                    if (FullMove(a, mat, pos[0], pos[1], pos[2])) _releaseResyncs++;
            }
        }
        catch { }
        SamuraiPlace.Remove(a);
        _pst.Remove(a);
    }

    /// <summary>ZActor::StopPathFollowing(0, null) -- slot 341: its own walk would fight the placing.</summary>
    static void StopWalking(IntPtr a)
    {
        if (!_stopped.Add(a)) return;
        var fn = (IntPtr)U((IntPtr)U(a) + SLOT_STOP_PATH * 4);
        if (fn != Mem.Va(FN_STOP_PATH)) return;
        try { ((delegate* unmanaged[Thiscall]<IntPtr, float, float*, void>)fn)(a, 0f, null); } catch { }
    }

    // ── the authority's rows, kept as a short track per samurai (SamuraiTrack) ──────────────
    static readonly Dictionary<uint, SamuraiTrack> _trk = [];
    static readonly Dictionary<int, SamuraiTrack.Skew> _skew = [];
    const long FOL_FRESH_MS = SamuraiTrack.FreshMs;
    static int _folRows, _folMoves, _folSets, _folLogs, _folTimed;

    /// <summary>From the network thread: "sfol" -- the rows the server accepted from a samurai's authority (ms = its clock when it sampled them).</summary>
    public static void FromAuthority(int lvl, int from, double[]? v, double? sentMs = null)
    {
        if (v == null || from <= 0 || from == MpClient.Pid) return;
        long now = Environment.TickCount64;
        double recv = NowMs();
        lock (_gate)
        {
            if (lvl != _ordersLvl) return;
            double t = recv;
            if (sentMs is double sm && double.IsFinite(sm) && sm > 0)
            {
                if (!_skew.TryGetValue(from, out var sk)) _skew[from] = sk = new SamuraiTrack.Skew();
                t = sk.Map(sm, recv);
                _folTimed++;
            }
            for (int i = 0; i + 9 < v.Length; i += 10)
            {
                float x = (float)v[i + 1], y = (float)v[i + 2], z = (float)v[i + 3], fx = (float)v[i + 4], fz = (float)v[i + 5];
                if (!Sane(x) || !Sane(y) || !Sane(z) || NearOrigin(x, y, z)) continue;
                uint id = (uint)v[i];
                if (!_trk.TryGetValue(id, out var tr)) _trk[id] = tr = new SamuraiTrack();
                // a new authority, or one that was silent, starts a new track (PlaceFrame eases onto it);
                // a row older than the newest (out of order) is dropped
                if (!tr.Heard(from, now, t, x, y, z, fx, fz, (float)v[i + 8], (float)v[i + 9])) continue;
                tr.Ms = (int)v[i + 6]; tr.Key = (uint)v[i + 7];
                _folRows++;
            }
        }
    }

    const uint FN_FFACTOR_SET_MOVE_SET = 0x5a8940;
    const int SLOT_SET_MOVE_SET = 333, ACTOR_MOVE_SET = 0x4a0;

    /// <summary>
    /// ZFFActor::SetMoveSet(set, -1, false) -- slot 333, how the game's own scripts pick walk / run /
    /// combat run (MoveSet::EMoveSet: 0 run, 1 walk, 2 sprint, 9 combat run, 13 combat walk, 21 block...;
    /// the exe's name table read backwards). The actor keeps the current one in its byte +0x4a0.
    /// </summary>
    static bool SetMoveSet(IntPtr a, int ms)
    {
        if (ms < 0 || ms > 40 || !Mem.Readable(a + ACTOR_MOVE_SET, 1)) return false;
        if (*(sbyte*)(a + ACTOR_MOVE_SET) == ms) return true;
        var fn = (IntPtr)U((IntPtr)U(a) + SLOT_SET_MOVE_SET * 4);
        if (fn != Mem.Va(FN_FFACTOR_SET_MOVE_SET)) return false;       // only the ZFFActor one we read
        try { ((delegate* unmanaged[Thiscall]<IntPtr, int, int, int, void>)fn)(a, ms, -1, 0); _folSets++; return true; }
        catch { return false; }
    }

    /// <summary>
    /// Show a samurai as its authority copy runs it: the same walk/run set, the same clip and frame,
    /// moved by the game's own move order to where the authority's is heading.
    /// </summary>
    /// <remarks>
    /// ⚠ STILL NO PLACING: the move order, aimed a little AHEAD of the reported spot (its velocity
    /// times the report's age plus 0.35 s), so the samurai keeps running instead of stopping at each
    /// report -- the old stop-start was the "animation speed" that did not match.
    /// </remarks>
    const uint FN_ACTOR_SET_SPEED_MULT = 0x516460;
    const int SLOT_SET_MOVE_SPEED_MULT = 349, ACTOR_SPEED_MULT = 0x538;
    static readonly HashSet<IntPtr> _sped = [];

    /// <summary>ZActor::SetMoveSpeedMultiplier(float) -- slot 349, stores actor +0x538 (asserts it is finite).</summary>
    static void SetSpeedMult(IntPtr a, float m)
    {
        if (!float.IsFinite(m)) return;
        m = Math.Clamp(m, 0.5f, 2.2f);
        if (!Mem.Readable(a + ACTOR_SPEED_MULT, 4) || MathF.Abs(*(float*)(a + ACTOR_SPEED_MULT) - m) < 0.01f) return;
        var fn = (IntPtr)U((IntPtr)U(a) + SLOT_SET_MOVE_SPEED_MULT * 4);
        if (fn != Mem.Va(FN_ACTOR_SET_SPEED_MULT)) return;
        try { ((delegate* unmanaged[Thiscall]<IntPtr, float, void>)fn)(a, m); } catch { return; }
        if (MathF.Abs(m - 1f) < 0.01f) _sped.Remove(a); else _sped.Add(a);
    }

    /// <summary>Its own pace again (it is ours to run, or no longer shown).</summary>
    static void NormalSpeed(IntPtr a, Given? g)
    {
        if (g != null) g.Mult = 1f;
        if (_sped.Contains(a)) SetSpeedMult(a, 1f);
    }

    /// <summary>
    /// ⚠ KEEP PACE WITH THE AUTHORITY (the author 2026-11-24: "their walk speed is very slow on 1 screen"):
    /// the same move set does not make the same speed -- this copy's samurai walked its own pace and
    /// fell behind, with the authority's run clip playing over it. Measure how fast it really moves
    /// here, and scale its move speed until it covers the authority's pace plus the gap.
    /// </summary>
    static void Pace(IntPtr a, Given g, float authSpeed, float gap, long now)
    {
        if (!Mem.Readable(a + ACTOR_POS, 12)) return;
        var p = (float*)(a + ACTOR_POS);
        if (g.LastPosAt != 0 && now - g.LastPosAt >= 80)
        {
            float dt = (now - g.LastPosAt) / 1000f, mx = p[0] - g.LastPx, mz = p[2] - g.LastPz;
            float sp = MathF.Sqrt(mx * mx + mz * mz) / dt;
            if (float.IsFinite(sp) && sp < 2000f) g.Speed = g.Speed * 0.5f + sp * 0.5f;
        }
        if (g.LastPosAt == 0 || now - g.LastPosAt >= 80) { g.LastPx = p[0]; g.LastPz = p[2]; g.LastPosAt = now; }
        // the pace it should have: the authority's, plus closing the gap in ~0.7 s
        float want = authSpeed + Math.Clamp(gap - 40f, 0f, 500f) / 0.7f;
        if (want < 30f) { NormalSpeed(a, g); return; }
        if (g.Speed > 30f)
        {
            float target = Math.Clamp(g.Mult * want / g.Speed, 0.5f, 2.2f);
            g.Mult += (target - g.Mult) * 0.4f;
        }
        else g.Mult = Math.Min(2.2f, g.Mult + 0.05f);      // barely moving yet: nudge up slowly
        SetSpeedMult(a, g.Mult);
    }

    static void FollowAuthority(IntPtr a, uint id, Given g, SamuraiTrack tr, long now)
    {
        int ms, from;
        lock (_gate) { ms = tr.Ms; from = tr.From; }
        SetMoveSet(a, ms);
        // ⚠ ITS CLIPS COME AS THE AUTHORITY STARTS THEM (OnClipStart / FromAnim), not by overriding
        // blends: samurai start clips through ActivateAnimSegment and rarely blend by hand
        EnemySync.StopShow(a);
        // ⚠ PLACED EVERY FRAME (PlaceFrame, inside its own update) AND STILL WALKED: its walk/run cycle
        // is the LOCOMOTION's (m_LCMoveAnim +0x500, phase +0x4a4/+0x4a8, speed +0x4b8), not a clip
        // start -- with its walk stopped it played none and slid (21:54). So it keeps getting the move
        // order to where its authority's is heading; the placing shows it exactly there.
        NormalSpeed(a, g);
        WalkAfter(a, id, g, tr, now);
        if (now - _folLcAt > 2000 && _folLcLogs < 30)
        {
            _folLcAt = now; _folLcLogs++;
            Win32.Log($"anim probe: samurai {id} SHOWN here (player {from}'s) -- {SamuraiAnimProbe.Lc(a)}; authority move set {ms}");
        }
    }
    static long _folLcAt;
    static int _folLcLogs;

    /// <summary>The move order after the authority's samurai: its locomotion runs, so its walk/run cycle plays.</summary>
    static void WalkAfter(IntPtr a, uint id, Given g, SamuraiTrack tr, long now)
    {
        float nx, ny, nz, nfx, nfz, vx, vz;
        double age;
        int from, ms; uint key;
        lock (_gate)
        {
            if (tr.S.Count == 0) return;
            var b = tr.S[^1];
            nx = b.X; ny = b.Y; nz = b.Z; nfx = b.Fx; nfz = b.Fz;
            age = Math.Max(0, NowMs() - b.T);
            tr.Velocity(out vx, out vz);
            from = tr.From; ms = tr.Ms; key = tr.Key;
        }
        bool still = vx * vx + vz * vz < 25f * 25f;
        // aimed a little ahead of the newest row, so it keeps going between rows instead of stopping at each
        float lead = (float)Math.Clamp(age / 1000.0 + 0.25, 0.0, 0.6);
        float tx = still ? nx : nx + vx * lead, ty = ny, tz = still ? nz : nz + vz * lead;
        float dx = nfx, dz = nfz;
        if (!still) { float l = MathF.Sqrt(vx * vx + vz * vz); dx = vx / l; dz = vz / l; }
        float mdx = tx - g.Tx, mdz = tz - g.Tz;
        bool moved = mdx * mdx + mdz * mdz > (still ? 20f * 20f : 50f * 50f);
        bool due = still ? (moved && now - g.At > 150) || now - g.At > 1000 : (moved && now - g.At > 150) || now - g.At > 600;
        if (!due) return;
        // ⚠ WHERE ITS OWN WALK HAS IT: the pathfinder's spot (what the engine last asked the stub for),
        // not where it is SHOWN -- that is always the authority's, so "already there" was always true
        var p = stackalloc float[3];
        bool known = SamuraiPlace.Engine(a, out _, out int engN, p) && engN > 0;
        if (!known) known = WorldPos(a, p);
        if (still && known)
        {
            // already there, and the order would only restart its walk: leave it standing
            float ex = nx - p[0], ez = nz - p[2];
            if (ex * ex + ez * ez < 30f * 30f && !moved) { g.At = now; return; }
        }
        if (MoveTo(a, tx, ty, tz, dx, dz))
        {
            if (_folLogs++ < 12) Win32.Log($"samurai brain: samurai {id} shown as player {from}'s copy runs it -- move set {ms}, clip {key:x8}, heading to {tx:0},{ty:0},{tz:0}{(still ? " (standing)" : "")}");
            g.At = now; g.Tx = tx; g.Ty = ty; g.Tz = tz; _folMoves++;
        }
    }
    static long _matchLogAt;
    static int _orderLogs, _kindChanges, _moveLogs;

    /// <summary>Is it busy with something a hit or a spell did to it, or dying?</summary>
    static bool Reacting(IntPtr sc)
    {
        foreach (var t in Vec(sc + SC_TASKS, 16))
        {
            var c = Cls(t);
            if (c.Contains("HitAnim") || c.Contains("Stunned") || c.Contains("Frozen") || c.Contains("Freeze") || c.Contains("Sneeze")
                || c.Contains("Caltrops") || c.Contains("SunRay") || c.Contains("Vulnerable") || c.Contains("Dance")
                || c.Contains("Tornado") || c.Contains("ActorDie") || c.Contains("ActorDead")) return true;
        }
        return false;
    }

    /// <summary>Is this samurai in a fight HERE (its own AI has it until step 2)?</summary>
    static bool Fighting(IntPtr sc)
    {
        foreach (var t in Vec(sc + SC_TASKS, 16))
        {
            var c = Cls(t);
            if (c.Contains("Combat") || c.Contains("Surprise") || c.Contains("Search") || c.Contains("LostTarget")
                || c.Contains("HitAnim") || c.Contains("Die") || c.Contains("Dead")) return true;
        }
        return false;
    }

    // ── quieting: the server decides who a samurai notices ──────────────────────────────────
    const int SCRIPT_CAN_ATTACK = 0x13c, MODS_FROM = 0x8c, MODS_TO = 0xcc, MODS_SIGHT_A = 0x98, MODS_SIGHT_B = 0xa0, SC_CULLED = 0x45;
    sealed class Quieted { public IntPtr Script; public byte[] Saved = []; public byte Attack; public bool EyesOpen; }
    static readonly Dictionary<IntPtr, Quieted> _quiet = [];

    /// <summary>
    /// The EnemySync/MpBodies recipe: can-attack off, its switches off, both sight ranges 0 -- or, with
    /// its eyes open, as far as they reach by themselves: it may see our player (the server is told),
    /// but not strike until the server has said whose it is.
    /// </summary>
    static void Quiet(IntPtr a, IntPtr sc, bool eyes = false)
    {
        if (_quiet.TryGetValue(a, out var had)) { if (had.EyesOpen != eyes && had.Script == sc) SetEyes(had, eyes); return; }
        if (!Mem.Readable(sc + MODS_FROM, SCRIPT_CAN_ATTACK + 1 - MODS_FROM)) return;
        var q = new Quieted { Script = sc, Saved = new byte[MODS_TO - MODS_FROM], Attack = *(byte*)(sc + SCRIPT_CAN_ATTACK) };
        for (int o = MODS_FROM; o < MODS_TO; o++) q.Saved[o - MODS_FROM] = *(byte*)(sc + o);
        *(byte*)(sc + SCRIPT_CAN_ATTACK) = 0;
        for (int o = MODS_FROM; o < MODS_TO; o++)
        {
            // ⚠ NOT THE RED FLASH (+0xc2): our sword still hits one the other player is fighting, and it
            // must turn red here like any other (it is only a switch for how a hit LOOKS)
            if (o == EnemyHp.SCRIPT_FLASHES) continue;
            byte cur = *(byte*)(sc + o);
            if (cur is 0 or 1) *(byte*)(sc + o) = 0;
        }
        _quiet[a] = q;
        SetEyes(q, eyes);
    }

    /// <summary>⚠ The numbers AND the eyes themselves, which keep their own copy (see SamuraiSenses).</summary>
    static void SetEyes(Quieted q, bool open)
    {
        if (!Mem.Readable(q.Script + MODS_SIGHT_A, MODS_SIGHT_B + 4 - MODS_SIGHT_A)) return;
        q.EyesOpen = open;
        for (int i = 0; i < 4; i++)
        {
            *(byte*)(q.Script + MODS_SIGHT_A + i) = open ? q.Saved[MODS_SIGHT_A - MODS_FROM + i] : (byte)0;
            *(byte*)(q.Script + MODS_SIGHT_B + i) = open ? q.Saved[MODS_SIGHT_B - MODS_FROM + i] : (byte)0;
        }
        SamuraiSenses.Eyes(q.Script);
    }

    /// <summary>Its own AI back, exactly as it was (it fights the player of THIS copy now).</summary>
    /// <param name="toFight">The server sends it at our player: it must be able to see.</param>
    static void Unquiet(IntPtr a, bool toFight = false)
    {
        if (!_quiet.Remove(a, out var q)) return;
        try
        {
            if (EnemyHp.ScriptOfPublic(a) != q.Script || !Mem.Readable(q.Script + MODS_FROM, SCRIPT_CAN_ATTACK + 1 - MODS_FROM)) return;
            for (int o = MODS_FROM; o < MODS_TO; o++) *(byte*)(q.Script + o) = q.Saved[o - MODS_FROM];
            *(byte*)(q.Script + SCRIPT_CAN_ATTACK) = q.Attack;
            if (toFight) SamuraiSenses.MakeSighted(q.Script);
            // ⚠ WITHOUT THIS IT STAYS BLIND: the numbers are only read when a goal starts. A samurai sent
            // at us stood about or searched instead of attacking (the author 2026-12-16: "samurais act alot
            // more passive before attacking the players")
            SamuraiSenses.Eyes(q.Script);
        }
        catch { }
    }

    /// <summary>What it is busy with, for the log.</summary>
    static string Busy(IntPtr sc)
    {
        var l = new List<string>();
        foreach (var t in Vec(sc + SC_TASKS, 16)) { var c = Cls(t); if (c.Length > 0) l.Add(c.Replace("CPPScript::", "")); }
        return l.Count > 0 ? string.Join(" > ", l) : "nothing";
    }

    /// <summary>
    /// A samurai the server sent at OUR player: told that it sees them, so the game's own surprise and
    /// fight follow at once -- and told again if it ever falls back to idling while it is still ours.
    /// </summary>
    static void Rouse(IntPtr a, uint id, IntPtr sc, Given g, IntPtr player, bool hidden, long now)
    {
        if (player == IntPtr.Zero) return;
        // ⚠ NOT OUT OF A STUN, A SNEEZE, A KNOCK-BACK OR ITS OWN DEATH: it idles then because it has to
        if (Reacting(sc)) { g.IdleSince = 0; return; }
        int state = SamuraiSenses.State(sc);
        bool sees = SamuraiSenses.Sees(a, player);
        var (obj, visible) = SamuraiSenses.Target(sc);
        bool onUs = visible && obj == (uint)(nint)player;

        if (sees) g.Forced = false;                        // its own eyes have them: from here on the game's
        if (g.Forced && (hidden || now - g.AlertAt > 10000))
        {
            // ⚠ our word is not for good: a ninja who hides from it is looked for, as in the game
            SamuraiSenses.LostSight(sc, player);
            g.Forced = false;
        }
        if (state != 0) g.IdleSince = 0; else if (g.IdleSince == 0) g.IdleSince = now;

        bool first = g.Alerts == 0;
        if (!hidden && (first || state == 0 && now - g.IdleSince > 1500 && now - g.AlertAt > 4000))
        {
            g.AlertAt = now; g.Alerts++; g.PushedIn = false;
            bool did = onUs && state != 0;                 // already at it by itself
            if (!did)
            {
                // it was after the other player a moment ago: into the fight, no second surprise
                bool straight = first && g.WasFighting;
                did = straight ? SamuraiSenses.IntoFight(a, sc, player) : SamuraiSenses.Alert(a, sc, player);
                if (did) { g.Forced = !sees; g.PushedIn = straight; _alerts++; }
            }
            if (_alertLogs++ < 60)
                Win32.Log($"samurai brain: samurai {id} {(onUs && state != 0 ? "had already seen us" : did ? "told that it sees us" : "could NOT be told that it sees us")}{(first ? "" : $" (again, {g.Alerts}x)")} "
                          + $"-- its own eyes {(sees ? "have us" : "do not have us")}, reach {SamuraiSenses.Range(a):0}; state {state} -> {SamuraiSenses.State(sc)}, busy with {Busy(sc)}");
        }
        else if (!hidden && g.Alerts > 0 && !g.PushedIn && state == 0 && now - g.AlertAt > 1200)
        {
            g.PushedIn = true;                             // the alert did not take: straight into the fight
            bool did = SamuraiSenses.IntoFight(a, sc, player);
            if (did && !sees) g.Forced = true;
            if (_alertLogs++ < 60) Win32.Log($"samurai brain: samurai {id} still idle after the alert -- sent straight into the fight{(did ? "" : " (refused)")}; busy with {Busy(sc)}");
        }

        if (!g.Struck)
        {
            foreach (var t in Vec(sc + SC_TASKS, 16))
                if (Cls(t).Contains("Attack"))
                {
                    g.Struck = true; _struck++; _struckSumMs += now - g.MineAt;
                    if (_alertLogs++ < 60) Win32.Log($"samurai brain: samurai {id} first strike {(now - g.MineAt) / 1000.0:0.0} s after it was sent at us");
                    break;
                }
            if (!g.Struck && !g.LateSaid && now - g.MineAt > 15000)
            {
                g.LateSaid = true;
                if (_alertLogs++ < 60) Win32.Log($"samurai brain: samurai {id} has not struck 15 s after it was sent at us -- state {state}, target {(obj == 0 ? "none" : onUs ? "us, seen" : visible ? "someone else" : "not seen")}, eyes {(sees ? "have us" : "do not have us")} (reach {SamuraiSenses.Range(a):0}), busy with {Busy(sc)}");
            }
        }
    }

    /// <summary>Keep it stepping far from OUR player (the engine culls those: script +0x45).</summary>
    static void Wake(IntPtr sc) { if (Mem.Readable(sc + SC_CULLED, 1)) *(byte*)(sc + SC_CULLED) = 0; }

    static bool PeerPos(int pid, out float x, out float y, out float z)
    {
        x = y = z = 0;
        if (pid == MpClient.Pid) return GameApi.WorldPos(out x, out y, out z);
        foreach (var p in MpClient.Peers())
            if (p.Pid == pid) { x = p.X; y = p.Y; z = p.Z; return float.IsFinite(x) && float.IsFinite(z); }
        return false;
    }

    static int LowestPid()
    {
        int lo = MpClient.Pid;
        foreach (var p in MpClient.Peers()) if (p.Pid > 0 && p.Pid < lo) lo = p.Pid;
        return lo;
    }

    static readonly List<(uint Id, float X, float Y, float Z, float Fx, float Fz, int Ms, uint Key, float Spd, float Ph)> _authRows = [];
    static long _nextReport;
    static int _engagedHere;

    /// <summary>
    /// Every samurai the server runs: its own senses OFF (the server notices), driven by the server's
    /// order through the engine's move order; the one fighting OUR player gets its own AI back.
    /// </summary>
    /// <remarks>
    /// Orders (server ServerSamurai.cs): 0 stand, 1 walk to, 2 chase player Target, 3 engage player Target.
    /// Chasing US: run at our position. Chasing/fighting someone else: follow where the samurai really is
    /// (its target's copy reports it, the server passes it on as Sx..Sz), else run at the target.
    /// Engaging US: the samurai's own AI back -- the fight (blocks, attacks, hits, damage) is the game's.
    /// The authority for a samurai's position is the copy the server names (orders v3: its target's
    /// copy while it is after someone, else the player NEAREST its squad); an old server names none,
    /// and then it is the lowest player. That copy reports "spos" ten times a second.
    /// </remarks>
    static void Follow(long now)
    {
        Dictionary<uint, Ord> orders;
        lock (_gate) orders = new(_orders);
        if (orders.Count == 0) return;
        int me = MpClient.Pid, lowest = LowestPid();
        _authRows.Clear();
        _authSampleMs = NowMs();
        _placedNow.Clear();
        _authActors.Clear();
        _sqAuth.Clear(); _sqFollowed.Clear();
        _seesUs.Clear();
        var player = GameApi.Player();
        bool hidden = GameApi.Hidden();
        var byId = new Dictionary<uint, IntPtr>();
        int known = 0, matched = 0;
        foreach (var (a, id, _) in EnemyHp.Known())
        {
            known++;
            byId[id] = a;
            if (!orders.TryGetValue(id, out var o)) continue;
            matched++;
            if (EnemyHp.IsDeadPublic(a) || EnemySync.IsAnimal(a)) { Unquiet(a); EnemySync.StopShow(a); NormalSpeed(a, null); continue; }
            var sc = EnemyHp.ScriptOfPublic(a);
            if (sc == IntPtr.Zero || !SoldierShaped(sc)) continue;
            if (!_given.TryGetValue(a, out var g)) _given[a] = g = new Given { Seq = -1 };
            Wake(sc);

            bool mine = o.Kind is 2 or 3 && o.Target == me;
            SamuraiTrack? tr;
            bool hasFol;
            lock (_gate) hasFol = _trk.TryGetValue(id, out tr) && now - tr.RecvAt < FOL_FRESH_MS && tr.S.Count > 0;
            // ⚠ THE AUTHORITY IS THE SERVER'S CALL (orders v3): its target's copy while it is after
            // someone, else the copy of the player nearest its squad. It was the lowest player always,
            // and a copy whose player is far away does not move its samurai's drawn position at all
            // (ZActor::UpdatePosition returns at once for one off its screen and far from its camera)
            // -- it reported them frozen, then jumping: the teleporting the author saw (2026-12-08).
            bool auth = o.Auth > 0 ? o.Auth == me : mine || (o.Kind is 0 or 1 && me == lowest && !hasFol);
            var sqp = (IntPtr)U(sc + SC_SQUAD);
            if (auth) _sqAuth.Add(sqp);
            if (auth)
            {
                EnemySync.StopShow(a); NormalSpeed(a, _given.GetValueOrDefault(a));
                AddAuthRow(a, id);
                _authActors[a] = id;
                // RE: what a samurai's own locomotion does while it chases / fights (SamuraiAnimProbe)
                if (o.Kind is 2 or 3 && now - _lcLogAt > 2000 && _lcLogs < 40)
                {
                    _lcLogAt = now; _lcLogs++;
                    Win32.Log($"anim probe: samurai {id} {(o.Kind == 2 ? "chasing" : "fighting")} here -- {SamuraiAnimProbe.Lc(a)}; clip starts so far {SamuraiAnimProbe.CallsFor(a)}");
                }
            }

            // ⚠ CHASING US TOO, not only fighting: on a leash of repeated move orders with its AI off,
            // a chasing samurai hesitated (the author 2026-11-24 21:20: "very hesitant to charge the ninja");
            // its own AI charges the way the game does
            if (o.Kind is 2 or 3 && mine)
            {
                // ⚠ THE FIGHT IS THE GAME'S: its own AI, fighting the player of this copy
                if (!g.Released)
                {
                    Unquiet(a, toFight: true); g.Released = true; _engagedHere++;
                    g.MineAt = now; g.AlertAt = g.IdleSince = g.SeenAt = 0; g.Alerts = 0; g.Forced = g.PushedIn = g.Struck = g.LateSaid = false;
                    if (_moveLogs++ < 30) Win32.Log($"samurai brain: samurai {id} is after us -- its own AI has it here");
                }
                Rouse(a, id, sc, g, player, hidden, now);
                g.WasFighting = true;
                // ⚠ SENT AT US ONLY WHILE IT IDLES: a move order on top of its own surprise, fight or
                // search pulled it out of them twice a second. It was given all through the chase while
                // nothing woke its AI (21:44, samurai 7397 "chasing" 20 s with LC do 0).
                if (o.Kind == 2 && !hidden && SamuraiSenses.State(sc) == 0 && !Reacting(sc) && now - g.MineAt > 1500
                    && now - g.At > 400 && PeerPos(me, out float cx, out float cy, out float cz))
                {
                    float ddx = cx - g.Tx, ddz = cz - g.Tz;
                    if (ddx * ddx + ddz * ddz > 40f * 40f || now - g.At > 1500)
                        if (MoveTo(a, cx, cy, cz, o.Dx, o.Dz)) { g.At = now; g.Tx = cx; g.Ty = cy; g.Tz = cz; _issued++; }
                }
                continue;
            }
            bool done = g.Released;                                  // no longer ours to fight
            if (done) { g.Released = false; g.Seq = -1; g.EyesShutUntil = now + 2000; g.SeenAt = 0; }
            g.WasFighting = o.Kind is 2 or 3;

            // ⚠ AT PEACE ITS EYES STAY OPEN: the game's own senses (20 m, its cone, walls, grass) say when
            // it sees OUR player, and the server is told -- the server alone noticed at 10 m at most
            bool eyes = o.Kind is 0 or 1 && _serverEyes && now >= g.EyesShutUntil;
            Quiet(a, sc, eyes);
            if (eyes)
            {
                if (SamuraiSenses.Sees(a, player))
                {
                    _seesUs.Add(id);
                    if (g.SeenAt == 0) { g.SeenAt = now; _seenSaid++; if (_seenLogs++ < 30) Win32.Log($"samurai brain: samurai {id} sees us by itself (its eyes reach {SamuraiSenses.Range(a):0}) -- the server is told"); }
                }
                else if (SamuraiSenses.Target(sc).Obj == 0) g.SeenAt = 0;
                // the server keeps it at peace (it is on its way back, or nobody heard): then it is
                if (g.SeenAt != 0 && now - g.SeenAt > 1500) { g.SeenAt = 0; g.EyesShutUntil = now + 5000; _refusedSeen++; }
            }
            // ⚠ AND NO FIGHT LEFT OVER: one that is not ours to fight here forgets our player -- it would
            // circle us without striking, in a place round us that a samurai which IS after us needs
            else if (done || (now - g.CalmedAt > 1000 && SamuraiSenses.Target(sc).Obj != 0)) { SamuraiSenses.Calm(sc); g.CalmedAt = now; }

            // ⚠ "POSITIONS EVERYWHERE": not ours to run -- shown exactly as its authority runs it.
            // (Far-off samurai "flying in the background" (21:2x) was the authority reporting ones it
            // did not update; the authority is now the copy nearest them.)
            if (!auth && hasFol)
            {
                _placedNow.Add(a); _placed[a] = id; _sqFollowed.Add(sqp);
                FollowAuthority(a, id, g, tr!, now);
                continue;
            }
            EnemySync.StopShow(a); NormalSpeed(a, g);
            // its squad's own behaviour (a patrol not decoded) walks it here: no stand orders.
            // ⚠ BUT THE WALK BACK, YES: the server never patrols such a squad, so a walk order for it is
            // the way back after a chase (to where the chase began). Skipped, nothing took it back:
            // C08's patrol stayed "going back" -- deaf -- for good (the author 2026-12-09: "much more passive").
            if (_gameRun.Contains(id) && o.Kind == 0) continue;
            if (g.SeenAt != 0) continue;                              // it has just seen us: its surprise, not a walk

            switch (o.Kind)
            {
                case 0:
                case 1:
                {
                    bool fresh = g.Seq != o.Seq;
                    bool again = false;
                    var p = stackalloc float[3];
                    // ⚠ WorldPos, not +0x458 (the last ground point, often 0,0,0: "again" every 3 s)
                    if (!fresh && now - g.At > 3000 && WorldPos(a, p))
                    {
                        float dx = o.X - p[0], dz = o.Z - p[2];
                        again = dx * dx + dz * dz > 150f * 150f;
                    }
                    if ((fresh || again) && MoveTo(a, o.X, o.Y, o.Z, o.Dx, o.Dz)) { g.Seq = o.Seq; g.At = now; _issued++; }
                    break;
                }
                case 2:
                case 3:
                {
                    float tx, ty, tz;
                    if (mine) { if (!PeerPos(me, out tx, out ty, out tz)) break; }
                    else if (o.Sx != 0 || o.Sz != 0) { tx = o.Sx; ty = o.Sy; tz = o.Sz; }
                    else if (!PeerPos(o.Target, out tx, out ty, out tz)) break;
                    float mdx = tx - g.Tx, mdz = tz - g.Tz;
                    bool moved = mdx * mdx + mdz * mdz > 60f * 60f;
                    if ((moved && now - g.At > 250) || now - g.At > 1500 || (g.Seq != o.Seq && now - g.At > 250))
                        if (MoveTo(a, tx, ty, tz, o.Dx, o.Dz))
                        {
                            if (g.Seq < 0 || _moveLogs < 30 && g.Tx == 0) { if (_moveLogs++ < 30) Win32.Log($"samurai brain: samurai {id} {(o.Kind == 2 ? "chases" : "fights")} player {o.Target} -- moving it to {tx:0},{ty:0},{tz:0}{(mine ? " (that's us)" : "")}"); }
                            g.Seq = o.Seq; g.At = now; g.Tx = tx; g.Ty = ty; g.Tz = tz; _issued++;
                        }
                        else if (_moveLogs++ < 30) Win32.Log($"samurai brain: the move order for samurai {id} was refused");
                    break;
                }
            }
        }
        if ((_placed.Count > 0 || _frames > 0) && now - _shownLogAt > 5000 && _shownLogs++ < 200)
        {
            _shownLogAt = now;
            Win32.Log($"samurai placing: {_placed.Count} followed over {_frames} frame(s) -- engine placed them through the stub {_hookPlaces}x, "
                      + $"from outside {_outsidePlaces}x, pathfinder pulled back {_resyncs}x (max drift {_maxDrift:0}), handed back {_releaseResyncs}x, eased over a new track / jump {_eases}x (too far, placed at once {_snaps}x); "
                      + $"DRAWN: biggest step in one frame {_maxStep:0} (samurai {_maxStepId}), steps over 40 = {_bigSteps}, moved by something else {_displaced}x; "
                      + $"skipped {_placeSkips}; rows heard {_folRows} ({_folTimed} packet(s) timed by the authority's clock); squads held here for another copy {_folHeld.Count}; "
                      + $"FACING off by avg {(_faceN > 0 ? _faceSum / _faceN : 0):0.0} max {_faceMax:0} deg ({_faceOff20} of {_faceN} over 20); "
                      + $"WALK speed set {_spdSets}x (its own overwrote it {_spdLost}x), speed ours avg {(_spdN > 0 ? _spdOurs / _spdN : 0):0} vs authority {(_spdN > 0 ? _spdTheirs / _spdN : 0):0}, walk cycle off by avg {(_phN > 0 ? _phSum / _phN : 0):0.00} before the nudge ({_phN} checks); "
                      + $"SHOVES of a shown samurai refused {SamuraiPlace.PushRefused - _pushSeen}x{NearestShown()}; "
                      + $"ONE-OFF CLIPS sent {_clipsSent - _clipsSeenAt}, the authority's played here {_clipsPlayed - _playedSeenAt} (not found {_clipsMissing - _missingSeenAt}), "
                      + $"started by a shown samurai ITSELF {_ownStarts}{(_ownStarts > 0 ? $" (last {_ownLastKey:x8})" : "")}");
            _pushSeen = SamuraiPlace.PushRefused;
            _clipsSeenAt = _clipsSent; _playedSeenAt = _clipsPlayed; _missingSeenAt = _clipsMissing; _ownStarts = 0;
            _frames = 0; _hookPlaces = _outsidePlaces = _resyncs = _bigSteps = _displaced = _releaseResyncs = _eases = _snaps = 0;
            _faceN = _faceOff20 = _spdSets = _spdLost = _phN = _spdN = 0; _faceMax = _faceSum = _phSum = _spdOurs = _spdTheirs = 0; _maxStep = _maxDrift = 0; _maxStepId = 0;
        }
        ClipsTick(EnemyHp.LevelPublic, byId);
        // no longer followed: its pathfinder goes to where it was shown, then it is its own again
        var stillKnown = new HashSet<IntPtr>(byId.Values);
        foreach (var a in _placed.Keys.ToList())
        {
            if (_placedNow.Contains(a)) continue;
            if (stillKnown.Contains(a)) Unfollow(a);
            else { SamuraiPlace.Remove(a); _pst.Remove(a); }       // not known any more: not touched
            _placed.Remove(a); _stopped.Remove(a);
        }
        HoldFollowedSquads();
        string m = $"{matched} of {known} known actor(s) have a server order ({orders.Count} orders)";
        if (m != _lastMatch && now - _matchLogAt > 3000 && _orderLogs++ < 40) { _lastMatch = m; _matchLogAt = now; Win32.Log("samurai brain: " + m); }
        // ten times a second (every step of this tick): the other copies show these from it
        if (_authRows.Count > 0 && now >= _nextReport) { _nextReport = now + 90; MpClient.SendSamuraiPositions(EnemyHp.LevelPublic, _authRows, _authSampleMs); }
        if (_seesUs.Count > 0 && now >= _nextSees) { _nextSees = now + 90; MpClient.SendSamuraiSees(EnemyHp.LevelPublic, _seesUs); }
    }

    static double _authSampleMs;
    static int _pushSeen;

    /// <summary>
    /// For the log: the shown samurai nearest our player, if one is close, and what the player's
    /// collision test (ZFFPlayer::CheckPlayerActorCollision 0x5d7910) reads of it -- its state
    /// (+0x566: 0, 2 sleeping, 3 unconscious = not solid), its node's flags (+0x3c: 0x400 off,
    /// 0x1000 solid) and its collision size (+0x794).
    /// </summary>
    static string NearestShown()
    {
        if (_placed.Count == 0 || !GameApi.WorldPos(out float px, out float py, out float pz)) return "";
        IntPtr best = IntPtr.Zero; uint bestId = 0; float bestD = 400f;
        var p = stackalloc float[3];
        foreach (var (a, id) in _placed)
        {
            if (!WorldPos(a, p)) continue;
            float dx = p[0] - px, dz = p[2] - pz, d = MathF.Sqrt(dx * dx + dz * dz);
            if (d < bestD) { bestD = d; best = a; bestId = id; }
        }
        if (best == IntPtr.Zero) return "";
        try
        {
            var geom = (IntPtr)U(best + 4);
            uint ctl = Plausible((uint)(nint)geom) && Mem.Readable(geom + 0x3c, 4) ? *(uint*)(geom + 0x3c) : 0;
            int st = Mem.Readable(best + 0x566, 1) ? *(sbyte*)(best + 0x566) : -1;
            var cs = Mem.Readable(best + 0x794, 12) ? (float*)(best + 0x794) : null;
            return $"; nearest shown samurai {bestId} {bestD:0} away: state {st}, node flags 0x{ctl:x} ({((ctl & 0x1000) != 0 ? "solid" : "NOT solid")}{((ctl & 0x400) != 0 ? ", OFF" : "")}), "
                 + $"size {(cs != null ? $"{cs[0]:0},{cs[1]:0},{cs[2]:0}" : "?")}";
        }
        catch { return ""; }
    }
    static readonly HashSet<IntPtr> _sqAuth = [], _sqFollowed = [];
    static int _holdLogs;

    /// <summary>
    /// A squad the GAME runs (behaviour not decoded) whose samurai another copy runs: its behaviour is
    /// put on hold here (ZSquad +0x44), or it walks them its own way under the placing. Let go again
    /// once this copy runs one of them.
    /// </summary>
    static void HoldFollowedSquads()
    {
        foreach (var sq in _gameRunSquads)
        {
            if (!Mem.Readable(sq + SQ_DISABLED, 1)) continue;
            if (_sqAuth.Contains(sq))
            {
                if (_folHeld.Remove(sq))
                {
                    *(byte*)(sq + SQ_DISABLED) = 0;
                    if (_holdLogs++ < 20) Win32.Log($"samurai brain: squad 0x{(nint)sq:x} is ours to run again -- its own behaviour goes on");
                }
                continue;
            }
            if (_sqFollowed.Contains(sq) && !_folHeld.Contains(sq) && *(byte*)(sq + SQ_DISABLED) == 0)
            {
                *(byte*)(sq + SQ_DISABLED) = 1;
                _folHeld.Add(sq);
                if (_holdLogs++ < 20) Win32.Log($"samurai brain: squad 0x{(nint)sq:x} is run by another copy -- its own behaviour put on hold here");
            }
        }
    }

    /// <summary>One row of what this copy's samurai is doing: where, facing, move set, clip.</summary>
    static void AddAuthRow(IntPtr a, uint id)
    {
        // ⚠ THE ACTOR'S POSITION (+0x458), NOT geom +0x24: for a samurai that is no world position
        // (21:13: not one row was sent with it). The follower learns the offset of its own placing.
        var ap = stackalloc float[3];
        if (!WorldPos(a, ap)) return;
        if (_rootLogs < 3 && Mem.Readable(a + ACTOR_POS, 12))
        {
            _rootLogs++;
            var gp = (float*)(a + ACTOR_POS);
            Win32.Log($"samurai brain: samurai {id} world position {ap[0]:0.#},{ap[1]:0.#},{ap[2]:0.#}; its last ground point (+0x458) {gp[0]:0.#},{gp[1]:0.#},{gp[2]:0.#}");
        }
        // ⚠ NOT IN THE WORLD HERE (hidden, or not spawned yet: its cached position is 0,0,0) -- the
        // other copy placed its samurai 7271 at the origin from such a row and hit the engine's
        // position assert 0x5110bc (2026-11-24 20:01)
        if (EnemyHp.HiddenPublic(a) || NearOrigin(ap[0], ap[1], ap[2])) return;
        // ⚠ ITS FACING = row 0 of its ROOT turn (RootRot), not of the actor's own geom (a constant axis
        // swap: every row said the same). (0, 0) = could not read it: the others keep the last one.
        float fx = 0, fz = 0;
        var rot = stackalloc float[9];
        if (RootRot(a, rot) && rot[4] > 0.9f)
        {
            float l = MathF.Sqrt(rot[0] * rot[0] + rot[2] * rot[2]);
            if (l > 1e-3f) { fx = rot[0] / l; fz = rot[2] / l; }
        }
        int ms = Mem.Readable(a + ACTOR_MOVE_SET, 1) ? *(sbyte*)(a + ACTOR_MOVE_SET) : -1;
        EnemySync.PlayedOf(a, out uint key, out _, out _);
        // its walk: the speed its move set asks for, and where in the walk cycle it is (-1 = not walking)
        float spd = -1, ph = -1;
        if (Mem.Readable(a + MS_PREFERRED_SPEED, 8))
        {
            float v = ((float*)(a + MS_PREFERRED_SPEED))[0] * ((float*)(a + MS_PREFERRED_SPEED))[1];
            if (float.IsFinite(v) && v >= 0 && v < 2000f) spd = v;
        }
        if (Mem.Readable(a + LC_STATE, LC_MOVE_PHASE + 4 - LC_STATE) && *(sbyte*)(a + LC_STATE) == 1)
        {
            float v = *(float*)(a + LC_MOVE_PHASE);
            if (float.IsFinite(v) && v >= 0 && v <= 1) ph = v;
        }
        _authRows.Add((id, ap[0], ap[1], ap[2], fx, fz, ms, key, spd, ph));
    }

    static bool MoveTo(IntPtr a, float x, float y, float z, float dx, float dz)
    {
        if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z) || MathF.Abs(x) > 500000f || MathF.Abs(z) > 500000f) return false;
        float l = MathF.Sqrt(dx * dx + dz * dz);
        if (!float.IsFinite(l) || l < 1e-3f) { dx = 0; dz = 1; } else { dx /= l; dz /= l; }
        var fn = (IntPtr)U((IntPtr)U(a) + SLOT_MOVE_TO_POSITION * 4);
        if (!Plausible((uint)(nint)fn)) return false;
        var pos = stackalloc float[3] { x, y, z };
        var dir = stackalloc float[3] { dx, 0f, dz };
        try { ((delegate* unmanaged[Thiscall]<IntPtr, float*, float*, int>)fn)(a, pos, dir); return true; }
        catch { return false; }
    }

    public static string Status()
    {
        int n, chase = 0, fight = 0;
        lock (_gate) { n = _orders.Count; foreach (var o in _orders.Values) { if (o.Kind == 2) chase++; if (o.Kind == 3) fight++; } }
        return $"samurai brain: {n} samurai run by the server on level {_lvl} ({chase} chasing, {fight} fighting); reported {_reportSquads} squad(s); "
             + $"{_held.Count} squad(s) on hold here, {_quiet.Count} quieted; orders given {_issued}, fights handed to this copy {_engagedHere}; "
             + $"saw us by themselves {_seenSaid}x (left at peace {_refusedSeen}x), told that they see us {_alerts}x, first strike after {(_struck > 0 ? _struckSumMs / 1000.0 / _struck : 0):0.0} s on average ({_struck}); "
             + $"authority rows heard {_folRows}, move sets copied {_folSets}; {_placed.Count} placed every frame (placings {_places}, skipped {_placeSkips}); clips sent {_clipsSent}, played {_clipsPlayed}, not found {_clipsMissing}; " + SamuraiAnimProbe.Status();
    }
}
