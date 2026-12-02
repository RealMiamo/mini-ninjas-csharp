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
    struct Ord { public int Seq, Kind, Target; public float X, Y, Z, Dx, Dz, Sx, Sy, Sz; }
    static readonly Dictionary<uint, Ord> _orders = [];
    static int _ordersLvl = int.MinValue;
    sealed class Given
    {
        public int Seq; public long At; public float Tx, Ty, Tz; public bool Released;
        // its own measured pace here, and the multiplier that makes it keep up with its authority
        public float LastPx, LastPz, Speed, Mult = 1f; public long LastPosAt;
    }
    static readonly Dictionary<IntPtr, Given> _given = [];
    static int _issued, _waitingFight, _reportSquads, _behLogs;
    /// <summary>Samurai of squads the GAME runs here (a behaviour not decoded): orders 0/1 are not given.</summary>
    static readonly HashSet<uint> _gameRun = [];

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
                _held.Clear(); _given.Clear(); _reportedSquads.Clear(); _quiet.Clear(); _gameRun.Clear(); _behLogs = 0; _sped.Clear(); _placed.Clear(); _stopped.Clear(); _tooFarLogged.Clear(); _fullPlaceAt.Clear(); _off.Clear();
                lock (_gate) { _orders.Clear(); _fol.Clear(); _ordersLvl = lvl; }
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
                MpClient.SendSamuraiSquad(lvl, sid, m, [], endIdle, moveSet);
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
        foreach (var sq in _held)
            try { if (Mem.Readable(sq + SQ_DISABLED, 1)) *(byte*)(sq + SQ_DISABLED) = 0; } catch { }
        _held.Clear();
        _reportedSquads.Clear();
        _reportedLvl = int.MinValue;
    }

    // ── the orders ──────────────────────────────────────────────────────────────────────────

    /// <summary>From the network thread: "eord".</summary>
    public static void FromServer(int lvl, double[]? o, int version, double[]? seen = null)
    {
        if (o == null) return;
        if (seen != null)
        {
            string pl = string.Join(", ", seen.Select(v => ((int)v).ToString()));
            if (pl != _lastSeen) { _lastSeen = pl; Win32.Log($"samurai brain: the server sees player(s) [{pl}] on level {lvl} -- only they can be noticed"); }
        }
        int w = version >= 2 ? 12 : 8;
        lock (_gate)
        {
            if (lvl != _ordersLvl) return;
            for (int i = 0; i + w - 1 < o.Length; i += w)
            {
                var r = new Ord { Seq = (int)o[i + 1], Kind = (int)o[i + 2], X = (float)o[i + 3], Y = (float)o[i + 4], Z = (float)o[i + 5], Dx = (float)o[i + 6], Dz = (float)o[i + 7] };
                if (w == 12) { r.Target = (int)o[i + 8]; r.Sx = (float)o[i + 9]; r.Sy = (float)o[i + 10]; r.Sz = (float)o[i + 11]; }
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

    // ── the authority's samurai, shown on the other copies ──────────────────────────────────
    struct Fol
    {
        public int From, Ms; public uint Key; public float X, Y, Z, Fx, Fz, Frame, Rate; public long At;
        public bool HasPrev; public float PX, PY, PZ, PFx, PFz; public long PAt;
    }

    // ── clips: the authority's ActivateAnimSegment calls, replayed on the other copies ────────
    /// <summary>The samurai this copy is the authority for this tick (actor -> id).</summary>
    static readonly Dictionary<IntPtr, uint> _authActors = [];
    static readonly List<double> _animOut = [];
    static readonly List<(uint Id, uint Key, int I2, float F3, float F4, float F5)> _animIn = [];
    static bool _replayingClip;
    static int _clipsSent, _clipsPlayed, _clipsMissing, _clipLogs;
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

    // ── placing: a followed samurai is put where its authority's was, every frame ─────────────
    /// <summary>The samurai this copy shows from another copy (actor -> id), placed every frame.</summary>
    static readonly Dictionary<IntPtr, uint> _placed = [];
    static readonly HashSet<IntPtr> _placedNow = [];
    static readonly HashSet<IntPtr> _stopped = [];
    const long PLACE_DELAY_MS = 110;
    const uint FN_CALC_CEN_SIZE = 0x50cf10, FN_MOVE_TO_MAT_POS = 0x517df0, FN_STOP_PATH = 0x517010;
    const int SLOT_MOVE_TO_MAT_POS = 144, SLOT_STOP_PATH = 341, SLOT_SET_ROOT_TM = 317;
    const uint FN_SET_ROOT_TM = 0x516850;
    static readonly Dictionary<IntPtr, long> _fullPlaceAt = [];
    sealed class Off { public bool Placed; public float Px, Py, Pz, X, Y, Z; public int N; }
    static readonly Dictionary<IntPtr, Off> _off = [];

    /// <summary>
    /// The samurai's ROOT position: its geom's +0x24 -- the point MoveToMatPos / SetRootTMParent set.
    /// ⚠ Not the actor's cached +0x458, which can sit above it: placing the root there floated the
    /// samurai up (the author 2026-11-24 20:30: "the samurais seem to randomly float up a bit").
    /// </summary>
    const int SLOT_GET_ACTOR_WORLD_POS = 320;
    const uint FN_GET_ACTOR_WORLD_POS = 0x516900;

    /// <summary>
    /// ZActor::GetActorWorldPosition(float* out) -- slot 320, 0x516900: the actor's model origin
    /// through its transform (0x42f090) = where the actor REALLY is.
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

    static bool RootPos(IntPtr a, float* o)
    {
        var geom = (IntPtr)U(a + 4);
        if (!Plausible((uint)(nint)geom) || !Mem.Readable(geom + 0x24, 12)) return false;
        var p = (float*)(geom + 0x24);
        if (!Sane(p[0]) || !Sane(p[1]) || !Sane(p[2])) return false;
        o[0] = p[0]; o[1] = p[1]; o[2] = p[2];
        return true;
    }
    static int _places, _placeSkips, _layoutLogs, _shownLogs, _rootLogs, _offLogs;
    static long _shownLogAt, _lcLogAt;
    static int _lcLogs;
    static bool Sane(float v) => float.IsFinite(v) && MathF.Abs(v) < 500000f;
    static bool NearOrigin(float x, float y, float z) => MathF.Abs(x) < 1f && MathF.Abs(y) < 1f && MathF.Abs(z) < 1f;
    /// <summary>Never teleported further than this: the two copies disagree that much only when one is wrong.</summary>
    const float PLACE_MAX_JUMP = 1500f;
    static readonly HashSet<uint> _tooFarLogged = [];

    /// <summary>
    /// ⚠ PLACED, NOT WALKED (the author 2026-11-24: "correction movement is too slow. animation seems too
    /// speed up"): ordering the samurai to walk after its authority's could not keep up -- its own
    /// locomotion sets its pace, and neither the move set nor SetMoveSpeedMultiplier made it match,
    /// while the authority's clip played at the authority's speed over it. Now the authority's
    /// samples are replayed: every frame, 110 ms behind, the position and heading between its last
    /// two samples, through MoveToMatPos (slot 144) + CalcCenSize -- the old EnemySync snap.
    /// </summary>
    /// <remarks>
    /// ⚠ THE THREE OLD CRASHES (engine position assert 0x5110bc) were a NaN/huge position (16:27) and a
    /// samurai placed in the very frame it had loaded, one of them hidden (17:41, 17:45). So: never a
    /// value that is not finite and under 500000, never in the level's first 3 s, never while hidden,
    /// and never from a stale sample.
    /// </remarks>
    static void PlaceFrame(long now)
    {
        if (_placed.Count == 0 || now - EnemyHp.LevelAt < 3000) return;
        foreach (var (a, id) in _placed)
        {
            Fol f;
            bool ok;
            lock (_gate) ok = _fol.TryGetValue(id, out f) && now - f.At < FOL_FRESH_MS;
            if (!ok) continue;
            if (EnemyHp.IsDeadPublic(a) || EnemyHp.HiddenPublic(a) || !Mem.Readable(a + ACTOR_POS, 12)
                || !Sane(*(float*)(a + ACTOR_POS)) || !Sane(*(float*)(a + ACTOR_POS + 8))) { _placeSkips++; continue; }
            long t = now - PLACE_DELAY_MS;
            float x, y, z, h = MathF.Atan2(f.Fx, f.Fz);
            if (f.HasPrev && f.At > f.PAt && t < f.At)
            {
                float u = Math.Clamp((t - f.PAt) / (float)(f.At - f.PAt), 0f, 1f);
                x = f.PX + (f.X - f.PX) * u; y = f.PY + (f.Y - f.PY) * u; z = f.PZ + (f.Z - f.PZ) * u;
                float ph = MathF.Atan2(f.PFx, f.PFz), dh = h - ph;
                while (dh > MathF.PI) dh -= 2f * MathF.PI;
                while (dh < -MathF.PI) dh += 2f * MathF.PI;
                h = ph + dh * u;
            }
            else if (f.HasPrev && f.At > f.PAt)
            {
                // a sample late: carry it on along its last velocity, at most 150 ms
                float dt = (f.At - f.PAt) / 1000f, ahead = Math.Min((t - f.At) / 1000f, 0.15f);
                x = f.X + (f.X - f.PX) / dt * ahead; y = f.Y; z = f.Z + (f.Z - f.PZ) / dt * ahead;
            }
            else { x = f.X; y = f.Y; z = f.Z; }
            if (!Sane(x) || !Sane(y) || !Sane(z) || !float.IsFinite(h) || NearOrigin(x, y, z)) { _placeSkips++; continue; }
            var cur = stackalloc float[3];
            if (!WorldPos(a, cur)) { _placeSkips++; continue; }          // not in the world here
            // ⚠ THE OFFSET OF PLACING, LEARNED: where the game says it is (+0x458) after we put it at
            // P, minus P. The authority reports +0x458 too, so the samurai is put at (target - offset).
            // Without it the samurai floated up (the author 20:30); reading geom +0x24 instead sent nothing.
            if (!_off.TryGetValue(a, out var off)) _off[a] = off = new Off();
            if (off.Placed)
            {
                float ox = cur[0] - off.Px, oy = cur[1] - off.Py, oz = cur[2] - off.Pz;
                if (MathF.Abs(ox) < 300f && MathF.Abs(oy) < 300f && MathF.Abs(oz) < 300f)
                {
                    off.X += (ox - off.X) * 0.2f; off.Y += (oy - off.Y) * 0.2f; off.Z += (oz - off.Z) * 0.2f;
                    if (++off.N == 60 && _offLogs++ < 5) Win32.Log($"samurai brain: samurai {id} placing offset learned: {off.X:0.#},{off.Y:0.#},{off.Z:0.#}");
                }
            }
            x -= off.X; y -= off.Y; z -= off.Z;
            float jx = x - cur[0], jy = y - cur[1], jz = z - cur[2];
            if (jx * jx + jy * jy + jz * jz > PLACE_MAX_JUMP * PLACE_MAX_JUMP)
            {
                _placeSkips++;
                if (_tooFarLogged.Add(id)) Win32.Log($"samurai brain: NOT placing samurai {id}: its authority has it at {x:0},{y:0},{z:0}, {MathF.Sqrt(jx * jx + jy * jy + jz * jz):0} units from ours ({cur[0]:0},{cur[1]:0},{cur[2]:0})");
                continue;
            }
            if (Place(a, x, y, z, h)) { _places++; off.Placed = true; off.Px = x; off.Py = y; off.Pz = z; }
            else off.Placed = false;
        }
    }

    static bool Place(IntPtr a, float x, float y, float z, float heading)
    {
        var fn = (IntPtr)U((IntPtr)U(a) + SLOT_MOVE_TO_MAT_POS * 4);
        if (fn != Mem.Va(FN_MOVE_TO_MAT_POS)) return false;
        // ⚠ MoveToMatPos(const float* MATRIX, const float* pos): its first argument goes on to
        // SetRootTMParent (slot 317) as a 3x3 ROTATION MATRIX -- nine floats. A 3-float direction
        // here made it read six floats of stack garbage as the samurai's rotation, and the engine's
        // position check (0x5110bc, |pos through the TM| < 1e6) stopped the game the frame placing
        // began (20:01, 20:10) -- and, it is all but certain, the three old EnemySync crashes too.
        // ⚠ THE LAYOUT IS THE SAMURAI'S OWN: its geom's 3x3 (geom +0) has the forward direction in
        // row 2 (+0x18/+0x20 -- what the authority reports as fx, fz) and up in row 1. Row 0 is
        // then forward x up or up x forward; which one is read off the samurai's OWN matrix, and a
        // samurai whose matrix is not that shape (tilted, scaled, odd) is not placed at all.
        var geom = (IntPtr)U(a + 4);
        if (!Plausible((uint)(nint)geom) || !Mem.Readable(geom, 0x24)) return false;
        var g = (float*)geom;
        for (int i = 0; i < 9; i++) if (!float.IsFinite(g[i])) return false;
        float gl = MathF.Sqrt(g[6] * g[6] + g[8] * g[8]);
        float side = gl > 1e-3f ? (g[0] * -g[8] + g[2] * g[6]) / gl : 0f;   // own row 0 against (-fz, 0, fx)
        if (MathF.Abs(side) < 0.9f || g[4] < 0.9f)
        {
            if (_layoutLogs++ < 3)
                Win32.Log($"samurai brain: NOT placing a samurai -- its matrix is not the expected shape: "
                          + string.Join(" ", Enumerable.Range(0, 9).Select(i => g[i].ToString("0.###"))));
            return false;
        }
        float s = side > 0 ? 1f : -1f, fx = MathF.Sin(heading), fz = MathF.Cos(heading);
        var pos = stackalloc float[3] { x, y, z };
        var mat = stackalloc float[9] { -fz * s, 0f, fx * s, 0f, 1f, 0f, fx, 0f, fz };
        if (_layoutLogs == 0)
        {
            _layoutLogs++;
            Win32.Log($"samurai brain: placing -- a samurai's own matrix {string.Join(" ", Enumerable.Range(0, 9).Select(i => g[i].ToString("0.###")))}; "
                      + $"ours {string.Join(" ", Enumerable.Range(0, 9).Select(i => mat[i].ToString("0.###")))} (row 0 sign {s})");
        }
        try
        {
            for (int i = 0; i < 9; i++) if (!float.IsFinite(mat[i]) || MathF.Abs(mat[i]) > 1.01f) return false;
            // ⚠ EVERY FRAME ONLY THE TRANSFORM: SetRootTMParent (slot 317, 0x516850 -> its geom's
            // vt+0x84). The full MoveToMatPos (room lookup, the actor's room/path record, then the
            // same call) every frame left the samurai frozen in one pose (the author 2026-11-24 20:30:
            // "they arent doing the animation anymore") -- it runs once a second, for the room.
            long now = Environment.TickCount64;
            if (!_fullPlaceAt.TryGetValue(a, out long at) || now - at > 1000)
            {
                _fullPlaceAt[a] = now;
                ((delegate* unmanaged[Thiscall]<IntPtr, float*, float*, void>)fn)(a, mat, pos);
                ((delegate* unmanaged[Thiscall]<IntPtr, void>)Mem.Va(FN_CALC_CEN_SIZE))(a);
                return true;
            }
            var tm = (IntPtr)U((IntPtr)U(a) + SLOT_SET_ROOT_TM * 4);
            if (tm != Mem.Va(FN_SET_ROOT_TM)) return false;
            ((delegate* unmanaged[Thiscall]<IntPtr, float*, float*, void>)tm)(a, mat, pos);
            return true;
        }
        catch { return false; }
    }

    /// <summary>ZActor::StopPathFollowing(0, null) -- slot 341: its own walk would fight the placing.</summary>
    static void StopWalking(IntPtr a)
    {
        if (!_stopped.Add(a)) return;
        var fn = (IntPtr)U((IntPtr)U(a) + SLOT_STOP_PATH * 4);
        if (fn != Mem.Va(FN_STOP_PATH)) return;
        try { ((delegate* unmanaged[Thiscall]<IntPtr, float, float*, void>)fn)(a, 0f, null); } catch { }
    }
    static readonly Dictionary<uint, Fol> _fol = [];
    const long FOL_FRESH_MS = 1000;
    static int _folRows, _folMoves, _folSets, _folLogs;

    /// <summary>From the network thread: "sfol" -- the rows the server accepted from a samurai's authority.</summary>
    public static void FromAuthority(int lvl, int from, double[]? v)
    {
        if (v == null || from <= 0 || from == MpClient.Pid) return;
        long now = Environment.TickCount64;
        lock (_gate)
        {
            if (lvl != _ordersLvl) return;
            for (int i = 0; i + 9 < v.Length; i += 10)
            {
                var r = new Fol
                {
                    From = from, X = (float)v[i + 1], Y = (float)v[i + 2], Z = (float)v[i + 3], Fx = (float)v[i + 4], Fz = (float)v[i + 5],
                    Ms = (int)v[i + 6], Key = (uint)v[i + 7], Frame = (float)v[i + 8], Rate = (float)v[i + 9], At = now,
                };
                if (!Sane(r.X) || !Sane(r.Y) || !Sane(r.Z) || NearOrigin(r.X, r.Y, r.Z)) continue;
                if (!float.IsFinite(r.Fx) || !float.IsFinite(r.Fz) || r.Fx * r.Fx + r.Fz * r.Fz < 1e-6f) { r.Fx = 0; r.Fz = 1; }
                uint id = (uint)v[i];
                if (_fol.TryGetValue(id, out var was) && was.From == from && now - was.At < FOL_FRESH_MS && now > was.At)
                { r.HasPrev = true; r.PX = was.X; r.PY = was.Y; r.PZ = was.Z; r.PFx = was.Fx; r.PFz = was.Fz; r.PAt = was.At; }
                _fol[id] = r;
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

    static void FollowAuthority(IntPtr a, uint id, Given g, in Fol f, long now)
    {
        SetMoveSet(a, f.Ms);
        // ⚠ ITS CLIPS COME AS THE AUTHORITY STARTS THEM (OnClipStart / FromAnim), not by overriding
        // blends: samurai start clips through ActivateAnimSegment and rarely blend by hand
        EnemySync.StopShow(a);
        // ⚠ PLACED EVERY FRAME (PlaceFrame) AND STILL WALKED: its walk/run cycle is the LOCOMOTION's
        // (m_LCMoveAnim +0x500, phase +0x4a4/+0x4a8, speed +0x4b8), not a clip start -- with its walk
        // stopped it played none and slid (21:54). So it keeps getting the move order to where its
        // authority's is heading; the placing keeps it exactly there.
        NormalSpeed(a, g);
        WalkAfter(a, id, g, f, now);
        if (now - _folLcAt > 2000 && _folLcLogs < 30)
        {
            _folLcAt = now; _folLcLogs++;
            Win32.Log($"anim probe: samurai {id} SHOWN here (player {f.From}'s) -- {SamuraiAnimProbe.Lc(a)}; authority move set {f.Ms}");
        }
    }
    static long _folLcAt;
    static int _folLcLogs;

    /// <summary>The move order after the authority's samurai: its locomotion runs, so its walk/run cycle plays.</summary>
    static void WalkAfter(IntPtr a, uint id, Given g, in Fol f, long now)
    {
        float vx = 0, vz = 0;
        if (f.HasPrev && f.At > f.PAt)
        {
            float dt = (f.At - f.PAt) / 1000f;
            vx = (f.X - f.PX) / dt; vz = (f.Z - f.PZ) / dt;
            float sp = MathF.Sqrt(vx * vx + vz * vz);
            if (!float.IsFinite(sp) || sp > 1500f) { vx = vz = 0; }
        }
        bool still = vx * vx + vz * vz < 25f * 25f;
        float lead = Math.Clamp((now - f.At) / 1000f + 0.35f, 0f, 0.8f);
        float tx = still ? f.X : f.X + vx * lead, ty = f.Y, tz = still ? f.Z : f.Z + vz * lead;
        float dx = f.Fx, dz = f.Fz;
        if (!still) { float l = MathF.Sqrt(vx * vx + vz * vz); dx = vx / l; dz = vz / l; }
        float mdx = tx - g.Tx, mdz = tz - g.Tz;
        bool moved = mdx * mdx + mdz * mdz > (still ? 20f * 20f : 50f * 50f);
        bool due = still ? (moved && now - g.At > 150) || now - g.At > 1000 : (moved && now - g.At > 150) || now - g.At > 600;
        if (!due) return;
        var p = stackalloc float[3];
        if (still && WorldPos(a, p))
        {
            // already there, and the order would only restart its walk: leave it standing
            float ex = f.X - p[0], ez = f.Z - p[2];
            if (ex * ex + ez * ez < 30f * 30f && !moved) { g.At = now; return; }
        }
        if (MoveTo(a, tx, ty, tz, dx, dz))
        {
            if (_folLogs++ < 12) Win32.Log($"samurai brain: samurai {id} shown as player {f.From}'s copy runs it -- move set {f.Ms}, clip {f.Key:x8}, heading to {tx:0},{ty:0},{tz:0}{(still ? " (standing)" : "")}");
            g.At = now; g.Tx = tx; g.Ty = ty; g.Tz = tz; _folMoves++;
        }
    }
    static long _matchLogAt;
    static int _orderLogs, _kindChanges, _moveLogs;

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
    sealed class Quieted { public IntPtr Script; public byte[] Saved = []; public byte Attack; }
    static readonly Dictionary<IntPtr, Quieted> _quiet = [];

    /// <summary>The EnemySync/MpBodies recipe: can-attack off, perception switches off, both sight ranges 0.</summary>
    static void Quiet(IntPtr a, IntPtr sc)
    {
        if (_quiet.ContainsKey(a) || !Mem.Readable(sc + MODS_FROM, SCRIPT_CAN_ATTACK + 1 - MODS_FROM)) return;
        var q = new Quieted { Script = sc, Saved = new byte[MODS_TO - MODS_FROM], Attack = *(byte*)(sc + SCRIPT_CAN_ATTACK) };
        for (int o = MODS_FROM; o < MODS_TO; o++) q.Saved[o - MODS_FROM] = *(byte*)(sc + o);
        *(byte*)(sc + SCRIPT_CAN_ATTACK) = 0;
        for (int o = MODS_FROM; o < MODS_TO; o++) { byte cur = *(byte*)(sc + o); if (cur is 0 or 1) *(byte*)(sc + o) = 0; }
        *(float*)(sc + MODS_SIGHT_A) = 0f;
        *(float*)(sc + MODS_SIGHT_B) = 0f;
        _quiet[a] = q;
    }

    /// <summary>Its own AI back, exactly as it was (it fights the player of THIS copy now).</summary>
    static void Unquiet(IntPtr a)
    {
        if (!_quiet.Remove(a, out var q)) return;
        try
        {
            if (EnemyHp.ScriptOfPublic(a) != q.Script || !Mem.Readable(q.Script + MODS_FROM, SCRIPT_CAN_ATTACK + 1 - MODS_FROM)) return;
            for (int o = MODS_FROM; o < MODS_TO; o++) *(byte*)(q.Script + o) = q.Saved[o - MODS_FROM];
            *(byte*)(q.Script + SCRIPT_CAN_ATTACK) = q.Attack;
        }
        catch { }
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

    static readonly List<(uint Id, float X, float Y, float Z, float Fx, float Fz, int Ms, uint Key, float Frame, float Rate)> _authRows = [];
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
    /// The authority for a samurai's position is its target's copy, or the lowest player when no one's
    /// is chased: that copy reports "spos" five times a second.
    /// </remarks>
    static void Follow(long now)
    {
        Dictionary<uint, Ord> orders;
        lock (_gate) orders = new(_orders);
        if (orders.Count == 0) return;
        int me = MpClient.Pid, lowest = LowestPid();
        _authRows.Clear();
        _placedNow.Clear();
        _authActors.Clear();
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
            Fol f;
            bool hasFol;
            lock (_gate) hasFol = _fol.TryGetValue(id, out f) && now - f.At < FOL_FRESH_MS;
            // the authority: its target's copy while it is after someone, else the lowest player --
            // unless the server is passing on another copy's rows for a samurai at its post (it decides)
            bool auth = mine || (o.Kind is 0 or 1 && me == lowest && !hasFol);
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
                if (!g.Released) { Unquiet(a); g.Released = true; _engagedHere++; if (_moveLogs++ < 30) Win32.Log($"samurai brain: samurai {id} is after us -- its own AI has it here"); }
                // ⚠ AND STILL SENT AT US WHILE IT CHASES: its own AI had not noticed us yet, and stood
                // with its locomotion off (21:44, samurai 7397 "chasing" 20 s with LC do 0) -- which
                // every other copy then showed as a samurai crawling. The move order runs it at us
                // until its own AI takes over (RE open: the game's own alert, to wake it directly).
                if (o.Kind == 2 && now - g.At > 400 && PeerPos(me, out float cx, out float cy, out float cz))
                {
                    float ddx = cx - g.Tx, ddz = cz - g.Tz;
                    if (ddx * ddx + ddz * ddz > 40f * 40f || now - g.At > 1500)
                        if (MoveTo(a, cx, cy, cz, o.Dx, o.Dz)) { g.At = now; g.Tx = cx; g.Ty = cy; g.Tz = cz; _issued++; }
                }
                continue;
            }
            if (g.Released) { g.Released = false; g.Seq = -1; }
            Quiet(a, sc);

            // ⚠ "POSITIONS EVERYWHERE": not ours to run -- shown exactly as its authority runs it
            // ⚠ ONLY SAMURAI AFTER SOMEONE ARE PLACED: one at its post or on patrol follows the same
            // server order on every copy by itself. Placing those too put far-off samurai in the air
            // (the author 21:2x: "flying in the air in the background") -- the authority's game does not
            // step a samurai far from its player properly, and its height there is wrong.
            if (!auth && hasFol) { _placedNow.Add(a); _placed[a] = id; FollowAuthority(a, id, g, f, now); continue; }
            EnemySync.StopShow(a); NormalSpeed(a, g);
            // its squad's own behaviour (a patrol not decoded) walks it here: no stand / walk orders
            if (_gameRun.Contains(id) && o.Kind is 0 or 1) continue;

            switch (o.Kind)
            {
                case 0:
                case 1:
                {
                    bool fresh = g.Seq != o.Seq;
                    bool again = false;
                    if (!fresh && now - g.At > 3000 && Mem.Readable(a + ACTOR_POS, 12))
                    {
                        var p = (float*)(a + ACTOR_POS);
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
        if (_placed.Count > 0 && now - _shownLogAt > 5000 && _shownLogs++ < 30)
        {
            _shownLogAt = now;
            Win32.Log($"samurai brain: {_placed.Count} placed (placings {_places}, skipped {_placeSkips}); {EnemySync.ShownStatus()}");
        }
        ClipsTick(EnemyHp.LevelPublic, byId);
        // no longer followed: not placed any more, and its own walk may be stopped again next time
        foreach (var a in _placed.Keys.ToList())
            if (!_placedNow.Contains(a)) { _placed.Remove(a); _stopped.Remove(a); _off.Remove(a); }
        string m = $"{matched} of {known} known actor(s) have a server order ({orders.Count} orders)";
        if (m != _lastMatch && now - _matchLogAt > 3000 && _orderLogs++ < 40) { _lastMatch = m; _matchLogAt = now; Win32.Log("samurai brain: " + m); }
        // ten times a second (every step of this tick): the other copies show these from it
        if (_authRows.Count > 0 && now >= _nextReport) { _nextReport = now + 90; MpClient.SendSamuraiPositions(EnemyHp.LevelPublic, _authRows); }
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
        float fx = 0, fz = 1;
        var geom = (IntPtr)U(a + 4);
        if (Plausible((uint)(nint)geom) && Mem.Readable(geom, 0x24)) { fx = ((float*)geom)[6]; fz = ((float*)geom)[8]; }
        if (!float.IsFinite(fx) || !float.IsFinite(fz) || fx * fx + fz * fz < 1e-6f) { fx = 0; fz = 1; }
        int ms = Mem.Readable(a + ACTOR_MOVE_SET, 1) ? *(sbyte*)(a + ACTOR_MOVE_SET) : -1;
        EnemySync.PlayedOf(a, out uint key, out float frame, out float rate);
        _authRows.Add((id, ap[0], ap[1], ap[2], fx, fz, ms, key, frame, rate));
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
             + $"authority rows heard {_folRows}, move sets copied {_folSets}; {_placed.Count} placed every frame (placings {_places}, skipped {_placeSkips}); clips sent {_clipsSent}, played {_clipsPlayed}, not found {_clipsMissing}; " + SamuraiAnimProbe.Status();
    }
}
