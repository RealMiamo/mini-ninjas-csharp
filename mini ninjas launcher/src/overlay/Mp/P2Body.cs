using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay.Mp;

/// <summary>
/// The second player: a <c>ZLNKOBJ</c> body WE BUILD, placed and animated from the remote
/// player's snapshots.
/// </summary>
/// <remarks>
/// This is the C# port of the Frida console's <c>p2</c> subsystem — the real second player, not
/// the borrowed-actor path in <see cref="MpBodies"/>, which turns one of the level's own enemies
/// into the remote player and is switched off. The author: "in the python version we arent using the
/// samurai anymore too become the other player we have a unique reversed enigneered second player
/// no using other entities."
/// <para>
/// The full history is scripts/python/docs/subsystems/coop_second_player.md. Everything here is
/// transcribed from the working JS, including the orderings and the refusals, because almost every
/// one of them was paid for with a crash.
/// </para>
/// <para>
/// ⚠ THE ORDER OF THE BUILD IS LOAD-BEARING:
/// </para>
/// <code>
///   build       ZGROUP::CreateGeom + ClassInit (slot 62, which creates the BONES), in the
///               PLAYER'S room -- not "the main room"; they differ
///   bind        m_iAnimVariationFlags, m_lVariantId, m_iVisionID, the geom's light list, and
///               (entity) the player's m_pGameEntity
///   dynparent   borrow the player's ZBaseGeomRoomList index -- BEFORE live
///   live        copy a DRAWN geom's control word (0x40000000 | 0x1000)
///   draw        the engine's own assigner grants m_lDrawEntryId
///   attach      the room draw-list splice -- the step that actually makes it visible
/// </code>
/// <para>
/// ⚠ <c>dynparent</c> MUST precede <c>live</c>: SetDynamicParent int3s once control bit
/// 0x40000000 is set. ⚠ Never overwrite m_Model: ClassInit has already set it and writing the
/// player's crashes the draw. ⚠ The whole build happens in ONE tick, so the engine never sees a
/// half-built object — which is why it runs from the frame tick and not from a worker thread.
/// </para>
/// </remarks>
internal static unsafe class P2Body
{
    // ── addresses, all from the working JS ───────────────────────────────────────────────────

    /// <summary>ZGROUP::CreateGeom — thiscall(room, name, type, 1) -> the new object.</summary>
    const uint FN_CREATE_GEOM = 0x4fcad0;

    /// <summary>The draw-entry assigner — thiscall(renderer, geom, arg2) -> entry.</summary>
    const uint FN_DRAW_ASSIGN = 0x46ee30;

    /// <summary>SetBoneFrameBlend. Watched, never called on our body: it crashes.</summary>
    const uint FN_BLEND = 0x525400;

    /// <summary>The gate CreateGeom checks; it must read 0.</summary>
    const uint GATE = 0x883ffc;

    /// <summary>[0x883ff8]+0x2c is the ZBaseGeomRoomList table, stride 28, element 0 the ZROOM.</summary>
    const uint IDX_MGR = 0x883ff8;
    const int IDX_TABLE = 0x2c, IDX_STRIDE = 28;

    const uint GAME_DATA = 0x86382c;
    const int PLAYER_BODY = 0xa2c;

    /// <summary>[0x863810] -> +0xa8 -> +0x98 is the MAIN room. A different root from GAME_DATA.</summary>
    const uint ENGINE_DATA = 0x863810;
    const int ED_P1 = 0xa8, P1_MAIN_ROOM = 0x98;

    const uint VT_ZLNKOBJ = 0x77c124;
    const uint VT_ZROOM = 0x777e14;

    /// <summary>The ZLNKOBJ type id CreateGeom is asked for.</summary>
    const uint TYPE_ZLNKOBJ = 0x200006;

    // vtable slots (prototype layout == retail, proven for this class)
    const int SLOT_SET_MAT_POS = 31;     // (mat3x3*, pos*) — placement
    const int SLOT_SEGMENT = 100;        // ActivateAnimSegment2 — WATCHED, never called on our body
    const int SLOT_CLASS_INIT = 62;      // creates the bones
    const int SLOT_ACTIVATE_ANIM = 101;  // (header, 3) -> clip object
    const int SLOT_UPD_ANIM = 160;       // (float) — UpdateAnimationsAndGroundLink
    const int SLOT_ROOM_ATTACH = 93;     // on the ZROOM: (geom, 1)
    const int SLOT_ROOM_DETACH = 94;     // on the ZROOM: DetachGeom(geom, bool), 0x50bca0

    // object offsets
    const int O_GEOM = 0x04;
    const int O_TAG = 0x0c;              // byte +0x0e must read 5
    const int O_VARIANT = 0x4c;
    const int O_ENTITY = 0x50;
    const int O_VISION = 0x80;
    const int O_ANIM_COLL = 0x88;
    const int O_ANIM_TN = 0x94;
    const int O_ANIM_VAR_FLAGS = 0x98;
    const int O_BONE = 0x9c;

    // geom offsets
    const int G_POS = 0x24;
    const int G_CEN = 0x30;
    const int G_CTRL = 0x3c;
    const int G_RADIUS = 0x4c;
    const int G_PARENT = 0x50;
    const int G_LIGHTS = 0x54;
    const int G_DRAW = 0x58;
    const int G_DYNPARENT = 0x5a;
    const int G_RESOURCE = 0x60;
    const int G_PRIM = 0x68;

    const uint CTRL_DRAWN = 0x40000000;
    const uint CTRL_HAS_ENTRY = 0x1000;
    const uint CTRL_VALIDATOR_BAD = 0x400;

    // the orientation defaults, measured live in the JS (p2Swap/p2YawFlip/p2YawOff)
    const bool YAW_SWAP = true;
    const bool YAW_FLIP = false;
    const float YAW_OFF_DEG = 180f;

    // ── captured from the engine's own calls ─────────────────────────────────────────────────

    static IntPtr _renderer, _drawArg2;
    static long _assignerSeen;

    /// <summary>The clip the PLAYER is in, as SetBoneFrameBlend reports it every frame.</summary>
    static IntPtr _playerClip;
    static float _playerFrame;
    static long _clipSeen;

    /// <summary>
    /// Every clip header we have seen, by its PORTABLE key, plus the anchor.
    /// </summary>
    /// <remarks>
    /// ⚠ ADDRESSES ARE PER-SESSION, SO A CLIP TRAVELS AS A KEY. The key is a hash of the clip's own
    /// frames, rate and data offset — content, not location — so the same clip hashes the same in
    /// both copies. The ANCHOR is the clip with the lowest data offset, which is a property of the
    /// .anm file and therefore the same clip in both; every other clip can then be expressed as a
    /// distance from it in 0x50 slots, which is how a clip neither copy has hashed yet is still
    /// resolvable.
    /// </remarks>
    static readonly Dictionary<uint, IntPtr> _keyOf = [];
    static readonly Dictionary<uint, List<IntPtr>> _byLen = [];
    static uint _anchorKey;
    static IntPtr _anchorAddr;
    static uint _anchorOff = uint.MaxValue;

    const int CLIP_STRIDE = 0x50;
    const int CLIP_FRAMES = 0x02;      // u16
    const int CLIP_RATE = 0x04;        // u16
    const int CLIP_DATA_OFF = 0x0c;    // u32

    // The last committed region the walk probed inside: one VirtualQuery per region, not per probe.
    static IntPtr _regLo, _regHi;

    /// <summary>
    /// Is this address readable, without a syscall when it is in the region we last queried?
    /// </summary>
    /// <remarks>
    /// ⚠ THE WALK STEPS THOUSANDS OF ADDRESSES. Mem.Readable is a VirtualQuery each time, and
    /// paying that per stride on the render thread is the animation hitch while walking or
    /// crouching. The clip array lives inside one allocation, so one query gives bounds that serve
    /// every probe until a step leaves them.
    /// </remarks>
    static bool Probe(IntPtr at, int len)
    {
        if ((nint)at >= (nint)_regLo && (nint)at + len <= (nint)_regHi) return true;
        if (!Mem.ReadableRegion(at, len, out var lo, out var hi)) return false;
        _regLo = lo; _regHi = hi;
        return true;
    }

    internal static bool IsClipPublic(IntPtr p) => IsClip(p);
    internal static uint ClipKeyPublic(IntPtr hdr) => ClipKey(hdr);
    internal const int ClipStride = CLIP_STRIDE, ClipFramesOff = CLIP_FRAMES, ClipRateOff = CLIP_RATE;

    /// <summary>Does this look like an animation clip header at all?</summary>
    static bool IsClip(IntPtr p) => IsClip(p, false);

    /// <summary>
    /// As above; <paramref name="known"/> says the caller has already proved it readable.
    /// </summary>
    static bool IsClip(IntPtr p, bool known)
    {
        try
        {
            if (!Plausible(p)) return false;
            if (!known && !Probe(p, 0x10)) return false;
            ushort fr = *(ushort*)(p + CLIP_FRAMES);
            if (fr < 1 || fr > 20000) return false;
            ushort fps = *(ushort*)(p + CLIP_RATE);
            if (fps < 1 || fps > 240) return false;
            uint off = *(uint*)(p + CLIP_DATA_OFF);
            return off != 0 && off < 0x8000000;
        }
        catch { return false; }
    }

    /// <summary>The clip's content key: FNV-1a over its frames, its rate and its data offset.</summary>
    static uint ClipKey(IntPtr hdr) => ClipKey(hdr, false);

    static uint ClipKey(IntPtr hdr, bool known)
    {
        try
        {
            if (!IsClip(hdr, known)) return 0;
            uint h = 0x811c9dc5;
            ushort[] fs = [*(ushort*)(hdr + CLIP_FRAMES), *(ushort*)(hdr + CLIP_RATE)];
            uint off = *(uint*)(hdr + CLIP_DATA_OFF);
            for (int i = 0; i < 2; i++)
            {
                h = Fnv(h, (byte)(fs[i] & 0xff));
                h = Fnv(h, (byte)((fs[i] >> 8) & 0xff));
            }
            for (int b = 0; b < 4; b++) h = Fnv(h, (byte)((off >> (b * 8)) & 0xff));
            return h;
        }
        catch { return 0; }
    }

    static uint Fnv(uint h, byte b)
    {
        h ^= b;
        h += (h << 1) + (h << 4) + (h << 7) + (h << 8) + (h << 24);
        return h;
    }

    static uint LenKey(ushort fr, ushort fps) => (uint)((fr & 0xffff) * 1000 + (fps & 0x3ff));

    // ── growing the directory by walking the array ───────────────────────────────────────────

    static IntPtr _walkLo, _walkHi, _walkSeed;
    static bool _walkLoEnd, _walkHiEnd, _walkDone;
    static int _walkMissLo, _walkMissHi, _walkProbes;

    /// <summary>
    /// Key the whole clip array, a few steps per frame.
    /// </summary>
    /// <remarks>
    /// ⚠ A DIRECTORY BUILT ONLY FROM WHAT WE HAVE PLAYED CANNOT RESOLVE WHAT WE HAVEN'T. Slow walk
    /// and crouch are ordinary clips; if this copy's player never does them they are simply absent,
    /// and the one tier that can resolve an unseen clip (anchor + index) needs enough of the array
    /// known for the anchor to agree between copies. So the array is walked: clip headers are 0x50
    /// apart, so stepping outward from one we HAVE seen finds the rest.
    /// <para>
    /// A direction gives up after 512 consecutive misses or 0x80000 from the seed, there is a hard
    /// cap on probes, and only 24 steps run per frame -- it is amortised, not a scan.
    /// </para>
    /// <para>
    /// ⚠ IT NEEDS A SEED: the array is found FROM a clip, so a collection this copy has never
    /// played anything from cannot be walked at all. That is said in the log, because otherwise a
    /// remote ninja whose clips will not resolve looks like a fault rather than a missing seed.
    /// </para>
    /// </remarks>
    static void WalkClips()
    {
        if (_walkDone) return;
        try
        {
            if (_walkSeed == IntPtr.Zero)
            {
                if (!IsClip(_playerClip)) return;           // nothing to start from yet
                _walkSeed = _walkLo = _walkHi = _playerClip;
            }

            for (int budget = 24; budget-- > 0;)
            {
                if (++_walkProbes > 16384) { _walkDone = true; break; }

                if (!_walkLoEnd)
                {
                    var d = (IntPtr)((nint)_walkLo - CLIP_STRIDE);
                    if ((nint)d <= 0 || (nint)_walkSeed - (nint)d > 0x80000 || _walkMissLo > 512)
                        _walkLoEnd = true;
                    else
                    {
                        _walkLo = d;
                        // probe once, test once: NoteClip used to re-test the header through ClipKey
                        if (Probe(d, 0x10) && IsClip(d, true)) { NoteClip(d, true); _walkMissLo = 0; }
                        else _walkMissLo++;
                    }
                }

                if (!_walkHiEnd)
                {
                    var u = (IntPtr)((nint)_walkHi + CLIP_STRIDE);
                    if ((nint)u - (nint)_walkSeed > 0x80000 || _walkMissHi > 512)
                        _walkHiEnd = true;
                    else
                    {
                        _walkHi = u;
                        if (Probe(u, 0x10) && IsClip(u, true)) { NoteClip(u, true); _walkMissHi = 0; }
                        else _walkMissHi++;
                    }
                }

                if (_walkLoEnd && _walkHiEnd)
                {
                    _walkDone = true;
                    int n;
                    lock (_gate) n = _keyOf.Count;
                    Win32.Log($"p2 clips: {n} keyed, 0x{(nint)_walkLo:x}..0x{(nint)_walkHi:x} "
                              + $"({_walkProbes} probes) — slow walk, crouch and anything else this "
                              + "copy has not played can now resolve");
                    break;
                }
            }
        }
        catch { _walkDone = true; }
    }

    /// <summary>A new level, or a new ninja: the array has to be found again.</summary>
    static void ResetWalk()
    {
        _walkLo = _walkHi = _walkSeed = IntPtr.Zero;
        _walkLoEnd = _walkHiEnd = _walkDone = false;
        _walkMissLo = _walkMissHi = _walkProbes = 0;
        _regLo = _regHi = IntPtr.Zero;
    }

    /// <summary>Remember a clip we have been shown, so a peer's key can be resolved later.</summary>
    static void NoteClip(IntPtr hdr) => NoteClip(hdr, false);

    static void NoteClip(IntPtr hdr, bool known)
    {
        uint k = ClipKey(hdr, known);
        if (k == 0) return;
        lock (_gate)
        {
            // ⚠ ONE DICTIONARY PROBE DECIDES EVERYTHING. The per-length list used to be searched
            // with Contains -- O(n) -- for every clip the walk keys, which is quadratic over a few
            // hundred clips and lands on the render thread during exactly the seconds the walk is
            // running. A key that is not already here is by construction one we have not listed.
            if (!_keyOf.TryAdd(k, hdr)) return;

            uint off = *(uint*)(hdr + CLIP_DATA_OFF);
            if (off < _anchorOff) { _anchorOff = off; _anchorAddr = hdr; _anchorKey = k; }

            uint lk = LenKey(*(ushort*)(hdr + CLIP_FRAMES), *(ushort*)(hdr + CLIP_RATE));
            if (!_byLen.TryGetValue(lk, out var l)) _byLen[lk] = l = [];
            l.Add(hdr);
        }
    }

    /// <summary>Our own current clip, as the fields a peer needs to resolve it.</summary>
    public static bool MyClip(out uint key, out ushort frames, out ushort rate, out uint dataOff,
                              out int index, out uint anchorKey, out float frame)
    {
        key = 0; frames = 0; rate = 0; dataOff = 0; index = int.MinValue; anchorKey = 0;
        // ⚠ HOW FAR INTO THE CLIP WE ARE. This is what lets the other copy know a clip has WRAPPED
        // rather than guess its length from frames/rate — the guess is what made the body cut its
        // clip short or sit in a finished pose before restarting.
        frame = _playerFrame;
        var hdr = _playerClip;
        // no blend from the player for a second (C01's village): the clip it last STARTED, its
        // frame from the time since -- wrapped, so the other copy sees it loop
        if (_blendAt == 0 && IsClip(_startedClip))
        {
            hdr = _startedClip;
            ushort fr = *(ushort*)(hdr + CLIP_FRAMES), rt = *(ushort*)(hdr + CLIP_RATE);
            frame = (Environment.TickCount64 - _startedAt) / 1000f * rt;
            if (fr > 1) frame %= fr;
        }
        if (!IsClip(hdr))
        {
            // ⚠ SAY WHY, ONCE: on C01 one copy sent no clip at all ("key 0x0 frames 0"), so the
            // other copy's body had nothing of theirs to play
            if (!_saidMyClip && _clipSeen > 50)
            {
                _saidMyClip = true;
                string what = Plausible(hdr) && Mem.Readable(hdr, 0x10)
                    ? $"frames {*(ushort*)(hdr + CLIP_FRAMES)} rate {*(ushort*)(hdr + CLIP_RATE)} data 0x{*(uint*)(hdr + CLIP_DATA_OFF):x}"
                    : "unreadable";
                Win32.Log($"p2: OUR clip 0x{(nint)hdr:x} is not recognised as a clip ({what}) after {_clipSeen} blend calls -- nothing is sent");
            }
            return false;
        }
        try
        {
            key = ClipKey(hdr);
            frames = *(ushort*)(hdr + CLIP_FRAMES);
            rate = *(ushort*)(hdr + CLIP_RATE);
            dataOff = *(uint*)(hdr + CLIP_DATA_OFF);
            lock (_gate)
            {
                anchorKey = _anchorKey;
                if (_anchorAddr != IntPtr.Zero)
                    index = (int)(((nint)hdr - (nint)_anchorAddr) / CLIP_STRIDE);
            }
            return key != 0;
        }
        catch { return false; }
    }

    /// <summary>
    /// A peer's clip, resolved to a header in THIS process.
    /// </summary>
    /// <remarks>
    /// ⚠ EVERY TIER IS VALIDATED, so this can never hand the engine the wrong clip: a key match is
    /// exact by construction, the directory index is accepted only when the header at that slot
    /// reports the frames and rate the peer sent, and the fallback requires an exact data-offset
    /// match. An unresolvable clip returns zero and the body keeps what it has — the JS is explicit
    /// that substituting "the last clip that resolved" makes unrelated one-shots come out as sword
    /// swings.
    /// </remarks>
    static IntPtr ResolveClip(uint key, ushort frames, ushort rate, uint dataOff,
                              int index, uint anchorKey)
    {
        try
        {
            lock (_gate)
            {
                if (key != 0 && _keyOf.TryGetValue(key, out var hit)) return hit;

                if (index != int.MinValue && anchorKey != 0
                    && _keyOf.TryGetValue(anchorKey, out var anchor))
                {
                    var cand = (IntPtr)((nint)anchor + (nint)index * CLIP_STRIDE);
                    if (IsClip(cand)
                        && (frames == 0 || *(ushort*)(cand + CLIP_FRAMES) == frames)
                        && (rate == 0 || *(ushort*)(cand + CLIP_RATE) == rate))
                    {
                        if (key != 0) _keyOf[key] = cand;
                        return cand;
                    }
                }

                if (frames != 0 && rate != 0 && dataOff != 0
                    && _byLen.TryGetValue(LenKey(frames, rate), out var l))
                    foreach (var p in l)
                        if (IsClip(p) && *(uint*)(p + CLIP_DATA_OFF) == dataOff)
                        {
                            if (key != 0) _keyOf[key] = p;
                            return p;
                        }
            }
        }
        catch { }
        return IntPtr.Zero;
    }

    static bool _on;
    static readonly object _gate = new();

    sealed class Clone
    {
        public IntPtr Obj;          // the ZLNKOBJ
        public IntPtr Geom;         // its base geom
        public int Step;            // how far through the build sequence it is
        public IntPtr HeldClip;     // the clip we last activated on it
        public bool Said, SaidAttach, PlacedOnce;
        public bool BuildQueued;    // its build is waiting for / running on the game thread
        public int Warm;

        /// <summary>Where the body is being eased to, and when it was last eased.</summary>
        public bool HasSmooth;
        public float SmX, SmY, SmZ;
        public long SmAt;
        public int Snaps;

        /// <summary>The held clip's own length, and when it was started — for the keep-alive.</summary>
        public long ClipMs, ClipAt;
        public int IdleRetries;

        /// <summary>How far into their clip they were last time: a decrease is a wrap.</summary>
        public float FrameWas;

        /// <summary>Their heading, eased: it arrives 20 times a second and is drawn far oftener.</summary>
        public float Yaw;
        public bool HasYaw;
        public bool ClipIsSegment;

        /// <summary>The last segment event we acted on, and how long it owns the body.</summary>
        public uint SegSeqSeen;
        public uint SegKeyLast;
        public long SegAt, SegBusyUntil;

        /// <summary>Locomotion is suppressed until this, while their clip is unchanged.</summary>
        public long SegHoldUntil;
        public long FrameMovedAt;      // last time their blend frame moved
        public uint RoomParent;        // the m_pParent the main-room attach gave it
        public IntPtr BuildRoom;       // the room the body was created in (it is in that room's list)
        public bool Attached;          // detached from BuildRoom and attached to the main room, once
        public uint Entity;            // shipped levels: the lent game entity, held ONLY during our own step
        public IntPtr Group;           // shipped levels: the body's OWN parent group (placed instead of the body)
        public float[] GroupCen = new float[3];  // the copied bounds' centre offset (before CentreGroupAt)
        public bool FitPending;        // Place asked for a room fit; the game thread runs it
        public int Fits;
        public long FitAt;             // the last engine room fit of its group (RefitRooms)
        public float FitX, FitY, FitZ;
        public bool Regrant;           // our own ninja changed: drop and re-grant the draw entry
        public long RegrantAt;         // not before this (debounced over a burst of switches)
        public long BlankSince, RepairAt;  // the draw entry has had no position since / last self-repair
        public long StuckSince, KickAt;    // drawn away from where it is placed since / last kick
        public int Kicks;
        public long SceneryCheckAt;
        public int SceneryUnfiles;
        public bool MarkStuck;
        public bool SaidNoLight;
        public int LightLists;
        public int MarkClears;
        public bool SaidStaleStep, SaidEntryFix, RelinkPending, DropEntryPending;
        public long RelinkAt, HealthySince;
        public int Relinks, EntryFixes, Notices;
        public int MatChecks, MatSame;
        public int EngineSteps, OurSteps;   // DIAG: since the last status line
        public int LateTicks;          // status ticks since it settled (the late compare runs at 3)
        public long EngineStepAt;      // when the ENGINE last stepped this body itself
        public bool GroupPlain;        // the group set to identity once (positions go through the root)
        public float ShX, ShY, ShZ;    // where its blob shadow goes
        public bool ShadowOn;
        public bool SawFrame, SaidHold;
        public uint SegHoldKey;

        /// <summary>What the body currently wears, so a change can be acted on once.</summary>
        public uint WornPrim, WornVariant, WornVarFlags;
        public bool GotItems, SaidInstance;
        public int CmpRuns;
        public long CmpAt;
        public HashSet<int>? CmpDiff;
        public long ItemsAt;
        public int ItemsGen;        // P2Items.FoundGen at its last give: a newer one means items turned up
        public float X, Y, Z, Heading;
    }

    static readonly Dictionary<int, Clone> _clones = [];

    /// <summary>
    /// Which animation collection each model uses, learned from the local player.
    /// </summary>
    /// <remarks>
    /// ⚠ THE COLLECTION MUST MATCH THE SKELETON. Handing a 48-bone database to a 57-bone ninja
    /// makes every pose lookup return nothing. The engine does not offer a model -> collection
    /// lookup, so the only honest source is watching the LOCAL player change character and
    /// recording the pair — which is exactly what the JS does. A remote ninja whose model this copy
    /// has never worn therefore falls back to the local player's collection, and that is said in
    /// the log rather than left to look like a bug.
    /// </remarks>
    static readonly Dictionary<uint, (uint Coll, uint Tn)> _collByPrim = [];
    static uint _collSeenPrim;

    /// <summary>Note the local player's model and its collection, when the model changes.</summary>
    static void LearnCollection()
    {
        try
        {
            var pb = PlayerBody();
            var pg = GeomOf(pb);
            if (pg == IntPtr.Zero) return;
            uint prim = U32(pg + G_PRIM);
            if (prim == 0 || prim == _collSeenPrim) return;
            _collSeenPrim = prim;
            uint coll = U32(pb + O_ANIM_COLL);
            if (coll == 0) return;
            _collByPrim[prim] = (coll, U32(pb + O_ANIM_TN));
            Win32.Log($"p2: model {prim} uses animation collection 0x{coll:x} (learned from the player)");
        }
        catch { }
    }

    /// <summary>The renderer's id -> entry table, and the fields of an entry we need.</summary>
    /// <remarks>
    /// ⚠ THE FAST PATH, NOT A SCAN. FUN_0046ee30 opens with
    /// <c>if (geom->+0x58) return this->+0x34cd8[geom->+0x58]</c>, so the renderer we captured
    /// carries the table, and the entry's own back-pointer at +0xa4 validates the lookup. Sweeping
    /// memory for the entry instead cost 22 seconds per lookup on the render thread.
    /// </remarks>
    const int ENTRY_TABLE = 0x34cd8;
    const int ENTRY_POS = 0x34;        // three floats: the real world position, jump included
    const int ENTRY_GEOM = 0xa4;       // back-pointer to the base geom

    /// <summary>
    /// The player's TRUE world position, read render-side.
    /// </summary>
    /// <remarks>
    /// ⚠ THE NAVMESH NODE IS FROZEN WHILE AIRBORNE. That is what we have been sending, and it is
    /// why a remote jump arrived flattened to the ground. A skinned draw has no world matrix, so
    /// the object-to-world transform lives on the render entry; this is where Hiro's 152-unit jump
    /// actually is.
    /// </remarks>
    public static bool MyEntryPos(out float x, out float y, out float z)
    {
        x = y = z = 0;
        try
        {
            if (_renderer == IntPtr.Zero) return false;
            var pg = GeomOf(PlayerBody());
            if (pg == IntPtr.Zero || !Mem.Readable(pg + G_DRAW, 2)) return false;
            ushort id = *(ushort*)(pg + G_DRAW);
            if (id == 0) return false;

            var slot = _renderer + ENTRY_TABLE + id * 4;
            if (!Mem.Readable(slot, 4)) return false;
            var entry = (IntPtr)(*(uint*)slot);
            if (!Plausible(entry) || !Mem.Readable(entry + ENTRY_GEOM, 4)) return false;
            // the entry's own back-pointer: a stale or wrong table can never pass this
            if (*(uint*)(entry + ENTRY_GEOM) != (uint)(nint)pg) return false;

            if (!Mem.Readable(entry + ENTRY_POS, 12)) return false;
            var p = (float*)(entry + ENTRY_POS);
            if (!float.IsFinite(p[0]) || !float.IsFinite(p[1]) || !float.IsFinite(p[2])) return false;
            x = p[0]; y = p[1]; z = p[2];
            return true;
        }
        catch { return false; }
    }

    const int ENTRY_MAT = 0x10;        // nine floats: what the renderer orients the player with
    const uint VT_ZFFACTOR_BODY = 0x78adf4;

    /// <summary>
    /// Any geom's object-to-world transform, from its render entry (3x3 at +0x10, position at +0x34),
    /// validated by the entry's back-pointer -- for turning a bone's LOCAL position into the world.
    /// </summary>
    public static bool EntryTransform(IntPtr geom, float* mat9, float* pos3)
    {
        try
        {
            if (_renderer == IntPtr.Zero || !Plausible(geom) || !Mem.Readable(geom + G_DRAW, 2)) return false;
            ushort id = *(ushort*)(geom + G_DRAW);
            if (id == 0) return false;
            var slot = _renderer + ENTRY_TABLE + id * 4;
            if (!Mem.Readable(slot, 4)) return false;
            var entry = (IntPtr)(*(uint*)slot);
            if (!Plausible(entry) || !Mem.Readable(entry + ENTRY_GEOM, 4)) return false;
            if (*(uint*)(entry + ENTRY_GEOM) != (uint)(nint)geom) return false;
            if (!Mem.Readable(entry + ENTRY_MAT, 0x30)) return false;
            var m = (float*)(entry + ENTRY_MAT);
            for (int i = 0; i < 9; i++) { if (!float.IsFinite(m[i])) return false; mat9[i] = m[i]; }
            var p = (float*)(entry + ENTRY_POS);
            for (int i = 0; i < 3; i++) { if (!float.IsFinite(p[i])) return false; pos3[i] = p[i]; }
            return true;
        }
        catch { return false; }
    }

    /// <summary>
    /// The player's orientation as the RENDERER has it.
    /// </summary>
    /// <remarks>
    /// ⚠ THIS, NOT A HEADING. A heading derived from movement cannot be right while standing: there
    /// is either no delta or a noise-direction one, which is both the wrong spawn facing and the
    /// flip at the end of a hit (recoil clears any sane deadzone and the body spins). This matrix
    /// is what the renderer actually uses, determinant -1 included, so it is copied verbatim.
    /// <para>
    /// Each element of a rotation is bounded, and an all-zero matrix is refused because a fresh
    /// entry reads zeros for a frame.
    /// </para>
    /// </remarks>
    public static bool MyEntryMat(float[] outMat)
    {
        try
        {
            if (_renderer == IntPtr.Zero) return false;
            var pg = GeomOf(PlayerBody());
            if (pg == IntPtr.Zero || !Mem.Readable(pg + G_DRAW, 2)) return false;
            ushort id = *(ushort*)(pg + G_DRAW);
            if (id == 0) return false;
            var slot = _renderer + ENTRY_TABLE + id * 4;
            if (!Mem.Readable(slot, 4)) return false;
            var entry = (IntPtr)(*(uint*)slot);
            if (!Plausible(entry) || !Mem.Readable(entry + ENTRY_GEOM, 4)) return false;
            if (*(uint*)(entry + ENTRY_GEOM) != (uint)(nint)pg) return false;
            if (!Mem.Readable(entry + ENTRY_MAT, 36)) return false;

            var m = (float*)(entry + ENTRY_MAT);
            float mag = 0f;
            for (int i = 0; i < 9; i++)
            {
                float v = m[i];
                if (!float.IsFinite(v) || MathF.Abs(v) > 4.0f) return false;
                mag += MathF.Abs(v);
            }
            if (mag < 0.5f) return false;
            for (int i = 0; i < 9; i++) outMat[i] = m[i];
            return true;
        }
        catch { return false; }
    }

    /// <summary>
    /// The clip this copy has seen its own player use while airborne, per sword bone.
    /// </summary>
    /// <remarks>
    /// ⚠ A JUMP IS IDENTIFIABLE WITHOUT RESOLVING IT. "while this player is off the ground
    /// whatever clip it is playing is its jump" -- off the ground meaning the render-entry position
    /// above the navmesh position, which is the same measure that carries a jump over the wire.
    /// Kept per SWORD BONE because "the variant follows from the sword state: that is the clip the
    /// engine chose for it". It is the stand-in for a peer whose own jump clip will not resolve,
    /// and it beats sliding upwards in a run cycle.
    /// </remarks>
    static readonly Dictionary<uint, IntPtr> _jumpClip = [];
    static bool _saidJumpLearned;

    /// <summary>Note the local player's jump clip, while they are off the ground.</summary>
    static void LearnJumpClip()
    {
        try
        {
            if (!IsClip(_playerClip)) return;
            if (!MyEntryPos(out _, out var ey, out _)) return;
            if (!MiniNinjas.Overlay.Console.GameApi.WorldPos(out _, out var ny, out _)) return;
            if (ey - ny <= 25f) return;                       // on the ground

            uint bone = P2Items.PlayerSwordBone();
            if (bone is not (31u or 34u)) bone = 34u;
            if (_jumpClip.TryGetValue(bone, out var had) && had == _playerClip) return;
            _jumpClip[bone] = _playerClip;
            if (!_saidJumpLearned)
            {
                _saidJumpLearned = true;
                Win32.Log($"p2: learned a jump clip (0x{(nint)_playerClip:x}, sword bone {bone}) "
                          + "for a peer whose own will not resolve");
            }
        }
        catch { }
    }

    /// <summary>The learned jump clip for a sword state, or any we have.</summary>
    static IntPtr JumpClipFor(uint bone)
    {
        if (_jumpClip.TryGetValue(bone, out var a) && IsClip(a)) return a;
        if (_jumpClip.TryGetValue(34u, out var b) && IsClip(b)) return b;
        if (_jumpClip.TryGetValue(31u, out var c) && IsClip(c)) return c;
        return IntPtr.Zero;
    }

    const int ENTRY_INSTANCE = 0x80;   // the third word of m_RenderEntryInstanceTable

    /// <summary>The render entry for a geom, through the renderer's own id table.</summary>
    static IntPtr EntryOf(IntPtr geom)
    {
        try
        {
            if (_renderer == IntPtr.Zero || geom == IntPtr.Zero) return IntPtr.Zero;
            if (!Mem.Readable(geom + G_DRAW, 2)) return IntPtr.Zero;
            ushort id = *(ushort*)(geom + G_DRAW);
            if (id == 0) return IntPtr.Zero;
            var slot = _renderer + ENTRY_TABLE + id * 4;
            if (!Mem.Readable(slot, 4)) return IntPtr.Zero;
            var e = (IntPtr)(*(uint*)slot);
            if (!Plausible(e) || !Mem.Readable(e + ENTRY_GEOM, 4)) return IntPtr.Zero;
            return *(uint*)(e + ENTRY_GEOM) == (uint)(nint)geom ? e : IntPtr.Zero;
        }
        catch { return IntPtr.Zero; }
    }

    /// <summary>
    /// Compare the player's render entry with the body's, and report what persistently differs.
    /// </summary>
    /// <remarks>
    /// The cloth and the head tie duplicate and attach successfully (`True`) and still do not draw,
    /// so the field that decides it is in the render entry. ⚠ NOTHING IS WRITTEN: copying a
    /// guessed offset into a live entry is how a float at +0x80 got overwritten.
    /// <para>
    /// ⚠ AND THE COMPARISON HAS TO BE TAKEN WHEN BOTH ENTRIES ARE POPULATED. A freshly granted
    /// entry reads zeros for a frame, so comparing one against a filled one reports almost every
    /// word as different and means nothing -- which is exactly what the first attempt produced.
    /// Three samples, two seconds apart, and only the words that differ EVERY time are kept.
    /// </para>
    /// </remarks>
    static void CompareEntries(Clone c, long now)
    {
        if (c.SaidInstance) return;
        if (c.CmpAt != 0 && now - c.CmpAt < 2000) return;
        try
        {
            var mine = EntryOf(GeomOf(PlayerBody()));
            var theirs = EntryOf(c.Geom);
            if (mine == IntPtr.Zero || theirs == IntPtr.Zero) return;
            if (!Populated(mine) || !Populated(theirs)) return;   // not filled in yet

            var seen = new HashSet<int>();
            for (int o = 0; o < 0xC0; o += 4)
            {
                if (!Mem.Readable(mine + o, 4) || !Mem.Readable(theirs + o, 4)) break;
                if (*(uint*)(mine + o) != *(uint*)(theirs + o)) seen.Add(o);
            }

            c.CmpAt = now;
            c.CmpRuns++;
            if (c.CmpDiff is null) c.CmpDiff = seen;
            else c.CmpDiff.IntersectWith(seen);

            if (c.CmpRuns < 3) return;
            c.SaidInstance = true;

            var sb = new System.Text.StringBuilder();
            foreach (var o in c.CmpDiff.OrderBy(x => x))
            {
                uint a = *(uint*)(mine + o), b = *(uint*)(theirs + o);
                sb.Append($"  +0x{o:x2}  player 0x{a:x8}  body 0x{b:x8}");
                if (a < 0x1000 && b < 0x1000) sb.Append("   <- both small ints");
                else if ((a & 0xff000000) == 0 && (b & 0xff000000) == 0) sb.Append("   <- packed bytes?");
                sb.Append('\n');
            }
            Win32.Log($"p2 entrycmp: {c.CmpDiff.Count} word(s) differ in all 3 samples, player "
                      + $"0x{(nint)mine:x} vs body 0x{(nint)theirs:x} (both populated). The cloth and "
                      + $"head tie attach but do not draw, so the deciding field is one of these:\n{sb}");
        }
        catch { }
    }

    /// <summary>Has this entry been filled in? Its object-to-world 3x3 is the JS's own test.</summary>
    static bool Populated(IntPtr entry)
    {
        try
        {
            if (!Mem.Readable(entry + ENTRY_MAT, 36)) return false;
            var m = (float*)(entry + ENTRY_MAT);
            float mag = 0f;
            for (int i = 0; i < 9; i++)
            {
                if (!float.IsFinite(m[i])) return false;
                mag += MathF.Abs(m[i]);
            }
            return mag > 0.5f;
        }
        catch { return false; }
    }

    /// <summary>Which bone the player's sword is on: 31 the hand, 34 the back.</summary>
    public static uint MySwordBone() => P2Items.PlayerSwordBone();

    /// <summary>
    /// A model id the OTHER copies should show us in (`costume`), 0 = our own ninja. It rides in the
    /// snapshot's "prim" field, so each copy builds our body with that model the way a ninja switch
    /// does (Build -> prim before ClassInit = that model's own skeleton). Our own screen is untouched.
    /// </summary>
    public static uint Costume;

    /// <summary>Our own model and hat state, for the snapshot.</summary>
    public static bool MyLook(out uint prim, out uint variant, out uint varFlags)
    {
        prim = 0; variant = 0; varFlags = 0;
        var pb = PlayerBody();
        var pg = GeomOf(pb);
        if (pg == IntPtr.Zero) return false;
        prim = Costume != 0 ? Costume : U32(pg + G_PRIM);
        variant = U32(pb + O_VARIANT);
        varFlags = U32(pb + O_ANIM_VAR_FLAGS);
        return prim != 0;
    }

    // ── install ──────────────────────────────────────────────────────────────────────────────

    static int _fitLogs;

    static string GeomName(IntPtr g)
    {
        try
        {
            uint np = U32(g + 0x6c);
            if (np < 0x10000 || np >= 0x7ff00000 || !Mem.Readable((IntPtr)np, 2)) return "";
            var b = (byte*)np; int n = 0;
            while (n < 48 && b[n] >= 0x20 && b[n] < 0x7f) n++;
            return n > 0 && (n == 48 || b[n] == 0) ? new string((sbyte*)b, 0, n) : "";
        }
        catch { return ""; }
    }
    static readonly Dictionary<nint, int> _fitSeen = [];

    /// <summary>0x430850 (thiscall geom): the engine fits a moving geom into rooms -- asserts if its WORLD centre is past 1e6.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnRoomFit(Regs* r)
    {
        try
        {
            var g = (IntPtr)r->Ecx;
            if (!Plausible(g) || !Mem.Readable(g, 0x70) || _fitLogs > 120) return;
            var f = (float*)g;
            bool wild = false;
            for (int k = 9; k < 15; k++) if (!(MathF.Abs(f[k]) < 200000f)) wild = true;   // +0x24..+0x38
            // ours: the geom or one of its parents (up to 6) is a body, a body's group, or under them
            string who = "";
            var p = g;
            for (int d = 0; d < 7 && Plausible(p) && who.Length == 0; d++)
            {
                foreach (var c in _clones.Values)
                {
                    if (p == c.Geom) who = d == 0 ? "a body" : $"under a body (depth {d})";
                    else if (c.Group != IntPtr.Zero && p == GeomOf(c.Group)) who = d == 0 ? "a body's group" : $"under a body's group (depth {d})";
                }
                foreach (var c in _parked)
                    if (who.Length == 0 && (p == c.Geom || (c.Group != IntPtr.Zero && p == GeomOf(c.Group)))) who = $"a PARKED body's (depth {d})";
                if (!Mem.Readable(p + G_PARENT, 4)) break;
                p = (IntPtr)U32(p + G_PARENT);
            }
            // the engine's own test (0x4308f2..0x43098b): the local centre taken to WORLD by 0x42f090
            var wc = stackalloc float[3];
            wc[0] = f[12]; wc[1] = f[13]; wc[2] = f[14];
            ((delegate* unmanaged[Thiscall]<IntPtr, float*, void>)Mem.Va(0x42f090))(g, wc);
            float wl = MathF.Sqrt(wc[0] * wc[0] + wc[1] * wc[1] + wc[2] * wc[2]);
            if (!(wl <= 1e6f))
            {
                var chain = new System.Text.StringBuilder();
                var q = g;
                for (int d = 0; d < 8 && Plausible(q) && Mem.Readable(q, 0x70); d++)
                {
                    var qf = (float*)q;
                    var qo = (IntPtr)U32(q + G_RESOURCE);
                    string qc = Plausible(qo) && Mem.Readable(qo, 4) && U32(qo) > 0x700000 && U32(qo) < 0x900000 ? Rtti.Name(U32(qo)) : "-";
                    chain.Append($"\n   [{d}] 0x{(nint)q:x} {qc} \"{GeomName(q)}\" ctl 0x{U32(q + G_CTRL):x} mat {qf[0]:0.##},{qf[1]:0.##},{qf[2]:0.##}/{qf[3]:0.##},{qf[4]:0.##},{qf[5]:0.##}/{qf[6]:0.##},{qf[7]:0.##},{qf[8]:0.##} pos {qf[9]:0},{qf[10]:0},{qf[11]:0} centre {qf[12]:0},{qf[13]:0},{qf[14]:0}");
                    q = (IntPtr)U32(q + G_PARENT);
                }
                Win32.Log($"p2 roomfit: ⚠ THE ASSERT -- geom 0x{(nint)g:x} ({(who.Length > 0 ? who : "not ours")}) world centre {wc[0]:0},{wc[1]:0},{wc[2]:0}; chain:{chain}");
                return;
            }
            if (who.Length == 0 && !wild) return;
            _fitSeen.TryGetValue(g, out var n);
            if (n >= 3 && !wild) return;
            _fitSeen[g] = n + 1;
            _fitLogs++;
            var own = (IntPtr)U32(g + G_RESOURCE);
            string oc = Plausible(own) && Mem.Readable(own, 4) && U32(own) > 0x700000 && U32(own) < 0x900000 ? Rtti.Name(U32(own)) : "-";
            var par = (IntPtr)U32(g + G_PARENT);
            Win32.Log($"p2 roomfit: geom 0x{(nint)g:x} ({(who.Length > 0 ? who : "not ours")}{(wild ? ", WILD" : "")}) owner {oc} ctl 0x{U32(g + G_CTRL):x} "
                      + $"pos {f[9]:0},{f[10]:0},{f[11]:0} centre {f[12]:0},{f[13]:0},{f[14]:0} size {f[16]:0},{f[17]:0},{f[18]:0} "
                      + $"parent 0x{(nint)par:x}{(Plausible(par) && Mem.Readable(par, 0x30) ? $" at {((float*)par)[9]:0},{((float*)par)[10]:0},{((float*)par)[11]:0}" : "")}");
        }
        catch { }
    }

    public static void Install()
    {
        try
        {
            // which geom the engine was fitting into rooms when it asserted at 0x43098b (C01/C07 crash
            // on changing ninja): logs ours, and any geom with a wild position or centre
#if !SHIP_BUILD
            // dev builds only: a release overlay (build with -p:ShipBuild=true) leaves this hook out
            CtxHook.Attach(Mem.Va(0x430850), (IntPtr)(delegate* unmanaged[Cdecl]<Regs*, void>)&OnRoomFit);
#endif
            bool a = CtxHook.Attach(Mem.Va(FN_DRAW_ASSIGN),
                                    (IntPtr)(delegate* unmanaged[Cdecl]<Regs*, void>)&OnAssigner);
            bool b = CtxHook.Attach(Mem.Va(FN_BLEND),
                                    (IntPtr)(delegate* unmanaged[Cdecl]<Regs*, void>)&OnBlend);

            // ⚠ THE CADENCE COMES FROM THE ENGINE, NOT FROM A FRAME WE GUESS AT. The body's
            // animation advances one step per call to slot 160, so its speed is that call's rate.
            // Taking it from D3D failed twice: EndScene runs several times a frame, "is this the
            // presented target" cannot be decided in a windowed resized copy (it starved the body
            // completely), and Present is hooked but never called because this engine presents
            // through the swap chain. The engine advances the PLAYER by calling this same function
            // on it — so watching that call gives one body step per player step exactly.
            // ⚠ WATCH THE SEGMENT PATH TOO. An attack, a sword draw and the other one-shots never
            // come through the per-frame blend call; they arrive here. Without this the body keeps
            // whatever locomotion clip its player was reporting and walks through its own swing.
            var segFn = (IntPtr)(*(uint*)(Mem.Va(VT_ZLNKOBJ) + SLOT_SEGMENT * 4));
            if (Plausible(segFn))
                CtxHook.Attach(segFn, (IntPtr)(delegate* unmanaged[Cdecl]<Regs*, void>)&OnSegment);

            // ⚠ ON C01 THE PLAYER IS NEVER BLENDED through SetBoneFrameBlend (2000 calls, not one
            // on the ZFFPlayer): its clips are STARTED through ActivateAnim (slot 101) /
            // ActivateAnimSegment (slot 99) instead. Both are watched for the player, so a copy
            // always has a clip of its own to send.
            foreach (int sl in (int[])[SLOT_ACTIVATE_ANIM, 99])
            {
                var fnA = (IntPtr)(*(uint*)(Mem.Va(VT_ZLNKOBJ) + sl * 4));
                if (Plausible(fnA) && fnA != segFn)
                    CtxHook.Attach(fnA, (IntPtr)(delegate* unmanaged[Cdecl]<Regs*, void>)&OnActivateAnim);
            }

            var upd = (IntPtr)(*(uint*)(Mem.Va(VT_ZLNKOBJ) + SLOT_UPD_ANIM * 4));
            bool c = Plausible(upd)
                     && CtxHook.Attach(upd, (IntPtr)(delegate* unmanaged[Cdecl]<Regs*, void>)&OnPlayerStep);
            _stepHooked = c;
            if (c) Win32.Log($"p2: following the engine's own animation step (slot {SLOT_UPD_ANIM} at 0x{(nint)upd:x})");
            else Win32.Log("p2: could not watch the engine's animation step — the bodies will be "
                           + "advanced on a clock, which looks slow");

            // ⚠ THE SCENE TEARDOWN: bodies and their items are retired before the main room is
            // deleted, or quitting dies on a double free (see OnSceneTeardown).
            bool t = CtxHook.Attach(Mem.Va(FN_SCENE_TEARDOWN),
                                    (IntPtr)(delegate* unmanaged[Cdecl]<Regs*, void>)&OnSceneTeardown);
            Win32.Log(t ? $"p2: watching the scene teardown (0x{FN_SCENE_TEARDOWN:x}) — bodies retire before it"
                        : "p2: could NOT watch the scene teardown — quitting with a body may crash");

            P2Items.Install();
            FootDust.Install();
            FxProbe.Install();               // dev only: effect lookups by name
            RemoteFx.Install();              // our jump-slam explosion, replayed by the others
            try
            {
                // ⚠ THE SWITCH-IN CLIP IS PLAYED THROUGH 0x526320 (the ninja-switch task's call), which
                // neither slot 99 nor 101 sees -- recorded as a segment so it travels like an attack
                bool sp = CtxHook.Attach(Mem.Va(0x526320), (IntPtr)(delegate* unmanaged[Cdecl]<Regs*, void>)&OnPlayAnim);
                Win32.Log(sp ? "p2: watching the player's 0x526320 one-shots (the switch-in animation)" : "p2: could NOT watch 0x526320");
            }
            catch { }
            EnemyHp.Install();
            EnemyHits.Install();
            Breakables.Install();
            SamuraiAnimProbe.Install();
            SamuraiPlace.Install();          // followed samurai placed inside their own update (slot 317)
            CrashGuard.Install();            // the C07 build-frame crashes (0x42e770 / 0x476ced): survived + named
            Doors.Install();
            SlidingDoors.Install();
            _on = a && b;
            Win32.Log(_on
                ? "p2: watching the draw assigner and the player's clips"
                : $"p2: could not install the watches (assigner={a}, blend={b}) — no second player");
        }
        catch (Exception e) { Win32.Log("p2: " + e.Message); }
    }

    /// <summary>
    /// The renderer and the second argument, taken from the engine's own calls.
    /// </summary>
    /// <remarks>
    /// ⚠ NOTHING HERE IS GUESSED. The assigner is thiscall(renderer, geom, arg2); we need the
    /// renderer and whatever the engine passes as arg2 so the call can be REPLAYED verbatim on our
    /// own geom. It only runs while a level loads, which is why this is a watch and not a lookup.
    /// </remarks>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnAssigner(Regs* r)
    {
        try
        {
            _renderer = (IntPtr)r->Ecx;
            _drawArg2 = *(IntPtr*)CtxHook.Arg(r, 2);
            _assignerSeen++;
            // DIAG: is the renderer asking for our bodies' draw entries? (watched geoms set by Status)
            var ag = *(nint*)CtxHook.Arg(r, 1);
            if (ag != 0) { if (ag == _watch0) _watchHits0++; else if (ag == _watch1) _watchHits1++; }
        }
        catch { }
    }

    static int _stepBusy;
    static bool _shutdown;

    /// <summary>The player's own step (slot 160) is hooked: the tick runs THERE, on the game thread.</summary>
    static bool _stepHooked;
    static long _playerStepAt;

    /// <summary>
    /// Is this body still ours to call virtuals on?
    /// </summary>
    /// <remarks>
    /// ⚠ CHECKED BEFORE EVERY ENGINE CALL, because quitting frees these objects underneath us
    /// and the per-frame work then calls slot 160, SetMatPos and the attach slots on freed memory
    /// -- which is the freeze on quit. The test is the one the project already trusts for a
    /// possibly-dead object: its vtable is still the class's.
    /// </remarks>
    static bool BodyLive(Clone c)
    {
        if (c.Obj == IntPtr.Zero || !Plausible(c.Obj)) return false;
        try
        {
            if (!Mem.Readable(c.Obj, 4)) return false;
            return *(uint*)c.Obj == VT_ZLNKOBJ;
        }
        catch { return false; }
    }

    /// <summary>
    /// Has the game started tearing down?
    /// </summary>
    /// <remarks>
    /// ⚠ LATCHED. A half-torn-down engine can hand back a plausible-looking player pointer again
    /// for a frame, and resuming work on that is the same crash a frame later.
    /// </remarks>
    static bool ShuttingDown()
    {
        if (_shutdown) return true;
        if (PlayerBody() != IntPtr.Zero) return false;
        return false;                       // no player yet is not the same as shutting down
    }

    /// <summary>The game is going away: stop touching anything it owns.</summary>
    public static void Shutdown()
    {
        if (_shutdown) return;
        _shutdown = true;
        lock (_gate) { _clones.Clear(); _building.Clear(); }
        Win32.Log("p2: the game is shutting down — the bodies are released and nothing more is called");
    }

    /// <summary>
    /// The engine has just advanced the PLAYER's animation: advance the bodies with it.
    /// </summary>
    /// <remarks>
    /// ⚠ ONLY WHEN `ecx` IS THE PLAYER, and behind a busy flag — stepping a clone calls this very
    /// function, so without both it would recurse. The JS guards its own mirror calls the same way.
    /// </remarks>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnPlayerStep(Regs* r)
    {
        try
        {
            if (_stepBusy != 0) return;
            var self = (IntPtr)r->Ecx;
            // every character body steps through here (slot 160 is 0x528370 on ZLNKOBJ, ZFFActor and
            // ZFFPlayer alike) -- the hitbox view's list of enemies comes from it, at no extra cost
            var pb = PlayerBody();
            if (self != pb) EnemyHp.See(self);
            if (self != pb && _stepBusy == 0 && !_ourBodyStep)
            {
                // is the ENGINE stepping one of our bodies (not us)? -- the C02 push theory
                bool ours = false;
                lock (_gate) foreach (var cc in _clones.Values) if (cc.Obj == self) { ours = true; cc.EngineStepAt = Environment.TickCount64; cc.EngineSteps++; break; }
                if (ours && !_saidEngineSteps)
                {
                    _saidEngineSteps = true;
                    Win32.Log($"p2: the ENGINE steps our body 0x{(nint)self:x} itself (entity now 0x{U32(self + O_ENTITY):x})");
                }
            }
            if (pb == IntPtr.Zero || self != pb) return;
            Watchdog.Beat();                    // a freeze gets its location logged
            RunPendingRefits();                 // the engine's room fit, on ITS thread
            while (_gameQueue.TryDequeue(out var job)) { try { job(); } catch (Exception e) { Win32.Log("game-thread job: " + e.Message); } }
            _stepBusy = 1;
            try
            {
                _playerStepAt = Environment.TickCount64;
                // ⚠ THE BODIES' TICK RUNS HERE, ON THE GAME THREAD (2026-12-09) -- see TickCore. Inside the
                // busy flag, so a body step it causes is not taken for the engine's own.
                TickCore();
                // ⚠ THE BODY'S WALK MUST NOT REACH THE PLAYER (shipped levels only). The author, C02: "moving
                // towards the other player makes the other one run away, moving away makes them go
                // towards each other" -- each copy's OWN ninja got the other's movement. The body
                // shares the player's m_pGameEntity (it does not animate without it), and its step
                // writes its walk into that entity, which the player then applies on its own step.
                // The player's position fields never changed during the body update (19:39), so the
                // whole ENTITY is snapshotted before and written back after.
                IntPtr ent = Shipped && Mem.Readable(pb + O_ENTITY, 4) ? (IntPtr)U32(pb + O_ENTITY) : IntPtr.Zero;
                bool entOk = Plausible(ent) && Mem.Readable(ent, ENTITY_SNAPSHOT);
                var entSave = stackalloc byte[ENTITY_SNAPSHOT];
                if (entOk) Buffer.MemoryCopy((void*)ent, entSave, ENTITY_SNAPSHOT, ENTITY_SNAPSHOT);
                Advance();
                if (entOk)
                {
                    int diff = 0, first = -1;
                    for (int k = 0; k < ENTITY_SNAPSHOT; k++)
                        if (((byte*)ent)[k] != entSave[k]) { diff++; if (first < 0) first = k; }
                    if (diff > 0)
                    {
                        Buffer.MemoryCopy(entSave, (void*)ent, ENTITY_SNAPSHOT, ENTITY_SNAPSHOT);
                        if (_entLogs++ < 4) Win32.Log($"p2: the body update changed {diff} byte(s) of the player's game entity (first at +0x{first:x}) -- put back");
                    }
                }
                // ⚠ THE SERVER'S SAMURAI COPY ONLY DOES WHAT IT NEEDS (the author): no shadows, dust or
                // sword watch -- nobody looks at it -- and it runs at 30 frames a second
                if (!Options.Brain)
                {
                    AddBlobShadows(); P2Items.WatchPlayerSword();
                    try { FootDust.Tick(MpClient.Peers(), DustBodyAt); } catch { }
                    try { RemoteFx.Tick(MpClient.Peers()); } catch { }
                }
                try { EnemyHp.Tick(); } catch { }
                try { Breakables.Tick(); } catch { }
                try { Doors.Tick(); } catch { }
                try { SlidingDoors.Tick(); } catch { }
                try { Mp.Costume.Tick(); } catch { }
                try { EnemySync.Tick(); } catch { }
                try { SamuraiOrders.Tick(); } catch { }
                if (Options.Brain) BrainThrottle();
            }
            finally { _stepBusy = 0; }
        }
        catch { _stepBusy = 0; }
    }

    static long _brainFrameAt;
    static bool _brainMuted;

    [DllImport("winmm.dll")] static extern int waveOutSetVolume(IntPtr hwo, uint vol);

    /// <summary>
    /// The brain: cap the whole game at ~30 frames a second (this hook runs once per game frame,
    /// on the game's own thread, so a short sleep here slows everything uniformly), and mute it.
    /// </summary>
    static void BrainThrottle()
    {
        if (!_brainMuted)
        {
            _brainMuted = true;
            // on Vista and later this is the process's own volume in the mixer, whatever the
            // engine plays its sound through
            try { waveOutSetVolume(IntPtr.Zero, 0); Win32.Log("brain: muted, capped at 30 frames a second"); } catch { }
        }
        long now = Environment.TickCount64;
        long wait = 33 - (now - _brainFrameAt);
        if (wait > 0 && wait <= 33) Thread.Sleep((int)wait);
        _brainFrameAt = Environment.TickCount64;
    }

    /// <summary>Our own last segment, as the fields a peer needs to resolve and sequence it.</summary>
    static uint _segKey, _segSo;
    static ushort _segSf, _segSr;
    static int _segSi = int.MinValue;
    static uint _segSeq;

    /// <summary>
    /// The engine has started a SEGMENT on somebody: if it is the player, that is an event to send.
    /// </summary>
    /// <remarks>
    /// ⚠ A SEGMENT IS AN EVENT, NOT A STATE, so it travels as a counter plus the clip's identity.
    /// A key alone cannot work: the engine issues several segments for one swing and the chain
    /// ALTERNATES headers, so the receiver needs to know that a NEW one started.
    /// </remarks>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnSegment(Regs* r)
    {
        try
        {
            var self = (IntPtr)r->Ecx;
            var pb = PlayerBody();
            if (pb == IntPtr.Zero || self != pb) return;

            var hdr = *(IntPtr*)CtxHook.Arg(r, 1);
            RecordSegment(hdr);
        }
        catch { }
    }

    /// <summary>0x526320 (thiscall(obj, header, flags, f, f, f)): a one-shot the player's tasks play.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnPlayAnim(Regs* r)
    {
        try
        {
            var pb = PlayerBody();
            if (pb == IntPtr.Zero || (IntPtr)r->Ecx != pb) return;
            var hdr = *(IntPtr*)CtxHook.Arg(r, 1);
            // ⚠ ONLY THE SWITCH CLIP (2026-11-23 08:27): this call also plays the wall-hit recoil, and
            // sent as a segment the body kept the recoil -- the model stuck at the wall while its
            // shadow walked on. The switch task plays its clip BEFORE the model changes, so no time
            // window works; the clip itself does: our current ninja's "/KujiMagic/KujiKamiDisruptor".
            _switchAnimName = _switchAnimName != IntPtr.Zero ? _switchAnimName : Mem.AllocAnsi("/KujiMagic/KujiKamiDisruptor");
            var kuji = ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, IntPtr>)Mem.Va(0x5295d0))(pb, _switchAnimName);
            if (hdr != kuji) return;
            // the same clip through the segment slot a moment ago: already recorded
            if (hdr == _segHdr && Environment.TickCount64 - _segAtMs < 150) return;
            if (Environment.TickCount64 - _ourSwitchAt < 3000)
                Win32.Log($"p2 switchclips: +{Environment.TickCount64 - _ourSwitchAt} ms 0x526320 played 0x{(nint)hdr:x}{(hdr == _ourKujiHdr ? " = the KujiKamiDisruptor lookup" : "")}");
            RecordSegment(hdr);
        }
        catch { }
    }

    static IntPtr _segHdr;

    static void RecordSegment(IntPtr hdr)
    {
        try
        {
            if (!IsClip(hdr)) return;
            MiniNinjas.Overlay.Console.Speedrun.PlayerAnim(hdr);          // one-shots (a stand-up) too
            _segHdr = hdr;

            _segKey = ClipKey(hdr);
            _segSf = *(ushort*)(hdr + CLIP_FRAMES);
            _segSr = *(ushort*)(hdr + CLIP_RATE);
            _segSo = *(uint*)(hdr + CLIP_DATA_OFF);
            lock (_gate)
                _segSi = _anchorAddr != IntPtr.Zero
                         && ((nint)hdr - (nint)_anchorAddr) % CLIP_STRIDE == 0
                         ? (int)(((nint)hdr - (nint)_anchorAddr) / CLIP_STRIDE)
                         : int.MinValue;
            _segSeq++;
            _segAtMs = Environment.TickCount64;
            NoteClip(hdr);
        }
        catch { }
    }

    static long _segAtMs;

    /// <summary>When our player's last one-shot started, and how long it is (ms), for timing logs.</summary>
    public static (long At, int LenMs) MySegmentTiming() =>
        (_segAtMs, _segSr > 0 ? _segSf * 1000 / _segSr : 0);

    /// <summary>Our own last segment, for the snapshot.</summary>
    public static bool MySegment(out uint seq, out uint key, out ushort sf, out ushort sr,
                                 out uint so, out int si)
    {
        seq = _segSeq; key = _segKey; sf = _segSf; sr = _segSr; so = _segSo; si = _segSi;
        return _segSeq != 0;
    }

    /// <summary>
    /// Which clip the player is in, read off the engine every frame.
    /// </summary>
    /// <remarks>
    /// ⚠ THIS IS THE ONLY READOUT THERE IS. During ordinary play the player receives no
    /// ActivateAnim calls at all — only SetBoneFrameBlend(header, frame), every frame, with an
    /// advancing frame. So the player's clip is observed here and started on our body through slot
    /// 101, the one entry proven safe on it.
    /// <para>
    /// ⚠ THE CALLBACK ONLY RECORDS. The JS calls ActivateAnim from inside this hook behind a
    /// re-entry guard; doing engine calls from a hand-written stub's callback is a risk this port
    /// does not need to take, because the frame tick runs microseconds later and a clip change
    /// lands a frame late at worst.
    /// </para>
    /// </remarks>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnBlend(Regs* r)
    {
        try
        {
            var self = (IntPtr)r->Ecx;
            var pb = PlayerBody();
            // ⚠ ON C01 THE PLAYER IS BLENDED THROUGH ANOTHER OBJECT: "OUR clip 0x0 ... after 5307
            // blend calls" -- not one call had ecx == the player, so nothing was ever sent and the
            // other copy's body played the local player's moves. An object with the player's own
            // base geom IS the player's body.
            bool mine = self == pb;
            if (!mine && pb != IntPtr.Zero && Plausible(self))
            {
                var pg = GeomOf(pb);
                mine = pg != IntPtr.Zero && GeomOf(self) == pg;
                NoteBlender(self, pb, mine);
            }
            if (!mine) { EnemySync.OnBlend(r, self); return; }
            if (pb == IntPtr.Zero) return;
            _playerClip = *(IntPtr*)CtxHook.Arg(r, 1);
            _blendAt = Environment.TickCount64;
            _playerFrame = *(float*)CtxHook.Arg(r, 2);
            _clipSeen++;
            MiniNinjas.Overlay.Console.Speedrun.PlayerAnim(_playerClip);   // the frame an animation starts
            // the directory a peer's key is resolved against; a hash of eight bytes and, only on a
            // key we have not seen, one dictionary insert
            NoteClip(_playerClip);
        }
        catch { }
    }

    static IntPtr _startedClip;
    static long _startedAt, _blendAt;
    static int _startedLog;

    /// <summary>The player STARTED a clip (ActivateAnim / ActivateAnimSegment): arg1 is its header.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnActivateAnim(Regs* r)
    {
        try
        {
            var pb = PlayerBody();
            if (pb == IntPtr.Zero || (IntPtr)r->Ecx != pb) return;
            var hdr = *(IntPtr*)CtxHook.Arg(r, 1);
            if (!IsClip(hdr)) return;
            _startedClip = hdr;
            _startedAt = Environment.TickCount64;
            NoteClip(hdr);
            if (_walkSeed == IntPtr.Zero) _walkSeed = _walkLo = _walkHi = hdr;   // the directory can be walked from it
            if (_startedLog++ < 3) Win32.Log($"p2: the player started clip 0x{(nint)hdr:x} ({*(ushort*)(hdr + CLIP_FRAMES)} frames @ {*(ushort*)(hdr + CLIP_RATE)})");
            // DEV: what our own ninja plays around a switch -- which clip is the switch animation?
            if (Environment.TickCount64 - _ourSwitchAt < 3000)
                Win32.Log($"p2 switchclips: +{Environment.TickCount64 - _ourSwitchAt} ms our ninja started clip 0x{(nint)hdr:x} "
                          + $"({*(ushort*)(hdr + CLIP_FRAMES)} frames @ {*(ushort*)(hdr + CLIP_RATE)}){(hdr == _ourKujiHdr ? " = the KujiKamiDisruptor lookup" : "")}");
        }
        catch { }
    }

    static readonly Dictionary<uint, int> _blenders = [];
    static int _blendCalls;
    static bool _saidBlenders;

    /// <summary>Once: which objects the blend call animates, while ours is never one of them.</summary>
    static void NoteBlender(IntPtr self, IntPtr pb, bool mine)
    {
        if (_saidBlenders || _playerClip != IntPtr.Zero) return;
        try
        {
            uint vt = Mem.Readable(self, 4) ? *(uint*)self : 0;
            _blenders[vt] = _blenders.GetValueOrDefault(vt) + 1;
            if (++_blendCalls < 2000) return;
            _saidBlenders = true;
            uint pvt = Mem.Readable(pb, 4) ? *(uint*)pb : 0;
            var list = string.Join(", ", _blenders.OrderByDescending(kv => kv.Value).Take(8)
                .Select(kv => $"0x{kv.Key:x} {(kv.Key > 0x700000 && kv.Key < 0x900000 ? Rtti.Name(kv.Key) : "?")} x{kv.Value}"));
            Win32.Log($"p2: the player (0x{(nint)pb:x}, {Rtti.Name(pvt)}, geom 0x{(nint)GeomOf(pb):x}) was never blended in 2000 calls; "
                      + $"blended were: {list}; same-geom match now {mine}");
        }
        catch { }
    }

    // ── the pointers the build needs ─────────────────────────────────────────────────────────

    static bool Plausible(IntPtr p) => (nint)p > 0x10000 && (nint)p < 0x7ff00000;

    /// <summary>The player object, for P2Items' attach watch.</summary>
    public static IntPtr PlayerBodyPublic() => PlayerBody();

    /// <summary>DIAG: the player's geom, and whether a geom is one of our bodies (and stuck right now).</summary>
    public static IntPtr PlayerGeomPublic() => GeomOf(PlayerBody());
    public static int BodyState(IntPtr g)
    {
        // the render-thread probes call this: never BLOCK on the game thread's lock there
        if (_clones.Count == 0 || !Monitor.TryEnter(_gate)) return 0;
        try
        {
            foreach (var c in _clones.Values)
                if (c.Geom == g) return c.StuckSince != 0 && Environment.TickCount64 - c.StuckSince > 500 ? 2 : 1;
        }
        finally { Monitor.Exit(_gate); }
        return 0;
    }

    /// <summary>DIAG: where we want the body whose geom is <paramref name="g"/> (racy, no lock).</summary>
    public static string WantOf(IntPtr g)
    {
        if (!Monitor.TryEnter(_gate)) return "?";
        try { foreach (var c in _clones.Values) if (c.Geom == g) return $"{c.SmX:0},{c.SmY:0},{c.SmZ:0}"; }
        finally { Monitor.Exit(_gate); }
        return "-";
    }

    static readonly System.Collections.Concurrent.ConcurrentQueue<Action> _gameQueue = new();

    /// <summary>Run <paramref name="job"/> on the game thread, at the player's next engine step.</summary>
    public static void OnGameThread(Action job) => _gameQueue.Enqueue(job);

    /// <summary>DIAG: any remote body at all (racy read, for the probes' early-out).</summary>
    public static bool AnyBody => _clones.Count > 0;

    /// <summary>DIAG: the group OBJECT holding the body whose geom is <paramref name="g"/> (zero if none).</summary>
    public static IntPtr GroupOfBodyGeom(IntPtr g)
    {
        lock (_gate)
            foreach (var c in _clones.Values)
                if (c.Geom == g) return c.Group;
        return IntPtr.Zero;
    }

    /// <summary>A peer's live body and its group OBJECT (shipped levels; zero elsewhere).</summary>
    /// <remarks>⚠ THE OBJECT, NOT ITS GEOM: 0x4fa220 reads the base geom at +0x04 of what it is given -- a
    /// bare geom there read a matrix float as a pointer (AV at 0x430270, 2026-11-23 08:08 wall hit).</remarks>
    public static (IntPtr Body, IntPtr Group) BodyOf(int pid)
    {
        lock (_gate)
        {
            if (!_clones.TryGetValue(pid, out var c) || c.Obj == IntPtr.Zero || c.Warm != 0) return (IntPtr.Zero, IntPtr.Zero);
            return (c.Obj, c.Group);
        }
    }

    /// <summary>The main room, for P2Items' duplicate calls.</summary>
    /// <summary>The room items are made in and attached to: see AttachRoom (the main room, or a vanilla level's build room).</summary>
    public static IntPtr MainRoomPublic() => AttachRoom();

    static IntPtr PlayerBody()
    {
        try
        {
            var g = (IntPtr)(*(uint*)Mem.Va(GAME_DATA));
            if (!Plausible(g) || !Mem.Readable(g + PLAYER_BODY, 4)) return IntPtr.Zero;
            var pb = (IntPtr)(*(uint*)(g + PLAYER_BODY));
            return Plausible(pb) ? pb : IntPtr.Zero;
        }
        catch { return IntPtr.Zero; }
    }

    /// <summary>
    /// Which of OUR engine objects <paramref name="g"/> is (a body, its group, an item copy), or "" --
    /// for CrashGuard's reports. Never blocks: called from inside an exception on the game thread.
    /// </summary>
    public static string WhoseGeom(IntPtr g)
    {
        if (!Plausible(g)) return "";
        if (Monitor.TryEnter(_gate, 20))
        {
            try
            {
                foreach (var kv in _clones)
                {
                    if (g == kv.Value.Geom) return $"OUR body geom (player {kv.Key})";
                    if (g == GeomOf(kv.Value.Group)) return $"OUR body's group geom (player {kv.Key})";
                }
                foreach (var c in _parked)
                {
                    if (g == c.Geom) return "a PARKED body's geom";
                    if (g == GeomOf(c.Group)) return "a PARKED body's group geom";
                }
            }
            catch { }
            finally { Monitor.Exit(_gate); }
        }
        string s = P2Items.WhoseGeom(g);
        if (s.Length == 0 && g == GeomOf(PlayerBody())) s = "the PLAYER's own geom";
        return s;
    }

    static IntPtr GeomOf(IntPtr obj)
    {
        try
        {
            if (!Plausible(obj) || !Mem.Readable(obj + O_GEOM, 4)) return IntPtr.Zero;
            var g = (IntPtr)(*(uint*)(obj + O_GEOM));
            return Plausible(g) ? g : IntPtr.Zero;
        }
        catch { return IntPtr.Zero; }
    }

    /// <summary>
    /// The PLAYER's room, through its geom's room-list index.
    /// </summary>
    /// <remarks>
    /// ⚠ THE PLAYER'S ROOM, NOT "THE MAIN ROOM" — they differ, and building in the wrong one is
    /// one of the ways the body never appears. m_iDynamicParentNr (+0x5a) indexes a table of
    /// ZBaseGeomRoomList at [[0x883ff8]+0x2c] with stride 28, whose element 0 is the ZROOM.
    /// </remarks>
    static IntPtr PlayerRoomPublicSafe() { try { return PlayerRoom(out _); } catch { return IntPtr.Zero; } }

    static IntPtr PlayerRoom(out ushort index)
    {
        index = 0;
        try
        {
            var mgr = (IntPtr)(*(uint*)Mem.Va(IDX_MGR));
            if (!Plausible(mgr) || !Mem.Readable(mgr + IDX_TABLE, 4)) return IntPtr.Zero;
            var baseAddr = (IntPtr)(*(uint*)(mgr + IDX_TABLE));
            if (!Plausible(baseAddr)) return IntPtr.Zero;

            var pg = GeomOf(PlayerBody());
            if (pg == IntPtr.Zero || !Mem.Readable(pg + G_DYNPARENT, 2)) return IntPtr.Zero;
            index = *(ushort*)(pg + G_DYNPARENT);
            if (index == 0) return IntPtr.Zero;

            // ⚠ THE ORIGINAL LOOKUP FIRST, EXACTLY AS IT WAS: element 0 of the player's room-list
            // record. This is what the working custom level used; asking the engine first (added for
            // C01) could hand the body a DIFFERENT room there -- The author: "you broke it on custom level".
            {
                var ent0 = baseAddr + (index - 1) * IDX_STRIDE;
                if (Mem.Readable(ent0, 4))
                {
                    var r0 = (IntPtr)(*(uint*)ent0);
                    if (Plausible(r0) && Mem.Readable(r0, 4) && *(uint*)r0 == VT_ZROOM)
                    {
                        RoomFromEngine = false;
                        return r0;
                    }
                }
            }

            // only when that finds nothing (C01): the engine's own "which room" -- 0x4fa220 (obj -> geom -> 0x430270,
            // which reads [[0x883ff8]+0xc]+0xc at index*0x70 and resolves it). On C01 the index
            // does not point into the +0x2c table at all (18:37: a run of consecutive addresses),
            // which is why the body never got built on a vanilla level.
            try
            {
                var er = ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr>)Mem.Va(0x4fa220))(PlayerBody());
                if (Plausible(er) && Mem.Readable(er, 4))
                {
                    uint vt0 = *(uint*)er;
                    if (vt0 == VT_ZROOM || (vt0 > 0x700000 && vt0 < 0x900000 && Rtti.Name(vt0).Contains("ROOM", StringComparison.OrdinalIgnoreCase)))
                    {
                        // the old table did not find it: a vanilla level (see P2Items.Give's cloth rule)
                        RoomFromEngine = !TableRoomOk(baseAddr, index);
                        return er;
                    }
                    if (!_saidEngineRoom)
                    {
                        _saidEngineRoom = true;
                        Win32.Log($"p2: the engine's room call gave 0x{(nint)er:x} (vtable 0x{vt0:x} '{(vt0 > 0x700000 && vt0 < 0x900000 ? Rtti.Name(vt0) : "-")}') -- not a room");
                    }
                }
            }
            catch { }

            // ⚠ SEARCH THE ROOM LIST, don't assume element 0. On the custom level element 0 of the
            // ZBaseGeomRoomList (m_pRooms[6] + m_cNrRooms, stride 28) is the ZROOM; on C01 it was
            // not a room at all (index 5726), and building in the main room instead crashed both
            // copies (0x42dcc0, 18:34). Every element, and one pointer deeper, is tried; the first
            // that IS a room (by vtable, or by class name) is used. Nothing found = no build.
            foreach (int ix in (int[])[index - 1, index])
            {
                var ent = baseAddr + ix * IDX_STRIDE;
                if (ix < 0 || !Mem.Readable(ent, IDX_STRIDE)) continue;
                for (int k = 0; k < 6; k++)
                {
                    var cand = (IntPtr)(*(uint*)(ent + k * 4));
                    foreach (var c in (IntPtr[])[cand, Plausible(cand) && Mem.Readable(cand, 4) ? (IntPtr)(*(uint*)cand) : IntPtr.Zero])
                    {
                        if (!Plausible(c) || !Mem.Readable(c, 4)) continue;
                        uint vt = *(uint*)c;
                        if (vt == VT_ZROOM || (vt > 0x700000 && vt < 0x900000 && Rtti.Name(vt).Contains("ROOM", StringComparison.OrdinalIgnoreCase)))
                        {
                            if (!_saidRoomClass && (ix != index - 1 || k != 0 || c != cand))
                            {
                                _saidRoomClass = true;
                                Win32.Log($"p2: the player's room found at list {ix - (index - 1)}, element {k}{(c != cand ? ", one pointer deeper" : "")}: {Rtti.Name(vt)}");
                            }
                            return c;
                        }
                    }
                }
            }
            if (!_saidRoomClass)
            {
                _saidRoomClass = true;
                var ent = baseAddr + (index - 1) * IDX_STRIDE;
                var w = new System.Text.StringBuilder();
                for (int k = 0; k < 7 && Mem.Readable(ent + k * 4, 4); k++) w.Append($"{*(uint*)(ent + k * 4):x} ");
                Win32.Log($"p2: no room in the player's room list (index {index}): {w}-- the body waits");
            }
            return IntPtr.Zero;
        }
        catch { return IntPtr.Zero; }
    }
    static bool _saidRoomClass, _saidEngineRoom, _saidUnresolved, _saidNoAttach, _saidMyClip, _saidNoBorrow;

    /// <summary>The body's room came from the engine's call, not the old table: a vanilla level.</summary>
    public static bool RoomFromEngine { get; private set; }

    /// <summary>The 28-byte room-list record a +0x5a number names, if the table has it.</summary>
    static IntPtr RoomRecord(ushort index)
    {
        try
        {
            if (index == 0) return IntPtr.Zero;
            var mgr = (IntPtr)(*(uint*)Mem.Va(IDX_MGR));
            if (!Plausible(mgr) || !Mem.Readable(mgr + IDX_TABLE, 4)) return IntPtr.Zero;
            var baseAddr = (IntPtr)(*(uint*)(mgr + IDX_TABLE));
            var ent = baseAddr + (index - 1) * IDX_STRIDE;
            return Plausible(baseAddr) && Mem.Readable(ent, IDX_STRIDE) ? ent : IntPtr.Zero;
        }
        catch { return IntPtr.Zero; }
    }

    static bool TableRoomOk(IntPtr baseAddr, ushort index)
    {
        try
        {
            var ent = baseAddr + (index - 1) * IDX_STRIDE;
            if (index == 0 || !Mem.Readable(ent, 4)) return false;
            var r = (IntPtr)(*(uint*)ent);
            return Plausible(r) && Mem.Readable(r, 4) && *(uint*)r == VT_ZROOM;
        }
        catch { return false; }
    }

    /// <summary>
    /// The MAIN room, which is NOT the player's room.
    /// </summary>
    /// <remarks>
    /// ⚠ THE ASYMMETRY IS LOAD-BEARING, and the JS carries a warning that it was lost once by
    /// tidying it away -- which is the same mistake this port made. The body is BUILT in the
    /// PLAYER's room, but the attach must target the MAIN room: that splices the geom into the list
    /// the renderer actually walks, whereas attaching to the player's own room produces a
    /// SELF-REFERENTIAL link -- a draw list of one -- and the body stays invisible while looking
    /// correct by every other measure.
    /// </remarks>
    static IntPtr MainRoom()
    {
        try
        {
            var g = (IntPtr)(*(uint*)Mem.Va(ENGINE_DATA));
            if (!Plausible(g) || !Mem.Readable(g + ED_P1, 4)) return IntPtr.Zero;
            var p1 = (IntPtr)(*(uint*)(g + ED_P1));
            if (!Plausible(p1) || !Mem.Readable(p1 + P1_MAIN_ROOM, 4)) return IntPtr.Zero;
            var room = (IntPtr)(*(uint*)(p1 + P1_MAIN_ROOM));
            if (!Plausible(room) || !Mem.Readable(room, 4)) return IntPtr.Zero;
            return *(uint*)room == VT_ZROOM ? room : IntPtr.Zero;
        }
        catch { return IntPtr.Zero; }
    }

    /// <summary>
    /// Splice a geom into the MAIN room's dynamic draw list, the way the body is.
    /// </summary>
    /// <remarks>
    /// ⚠ THE MAIN ROOM, with m_pParent nulled across the call so the worker does not early-out on
    /// "already in this room"; the parent is restored if the call did not set one. Attaching to the
    /// player's own room gives a self-referential link -- a draw list of one -- which is exactly
    /// what the cloth duplicate's +0x5c showed.
    /// </remarks>
    /// <summary>
    /// Where the body and its items are attached: the MAIN room on a level whose room table found
    /// the player's room (the custom levels: one room), but on a VANILLA level the room the body was
    /// BUILT in. Attaching a body built in one room to another room, with its parent cleared so the
    /// attach does not early-out, left it in BOTH rooms' lists -- and the first move made the
    /// engine's position update (0x511020 -> 0x45aa70) walk a circular child list forever (C01,
    /// 18:43 and 18:47, caught by the watchdog: "the game breaks the moment you try to move").
    /// </summary>
    static IntPtr AttachRoom()
    {
        // the MAIN room everywhere, as on the custom level: the freeze was never the target, it was
        // the body left in its build room's list too (now detached first, see the attach)
        var mr = MainRoom();
        return mr != IntPtr.Zero && U32(mr) == VT_ZROOM ? mr : IntPtr.Zero;
    }

    public static bool SpliceIntoMainRoom(IntPtr geom)
    {
        try
        {
            var room = AttachRoom();
            if (room == IntPtr.Zero || !Plausible(geom)) return false;
            var attach = Slot(room, SLOT_ROOM_ATTACH);
            if (attach == IntPtr.Zero) return false;
            uint oldParent = U32(geom + G_PARENT);
            W32(geom + G_PARENT, 0);
            ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, int, void>)attach)(room, geom, 1);
            if (U32(geom + G_PARENT) == 0 && oldParent != 0) W32(geom + G_PARENT, oldParent);
            return true;
        }
        catch { return false; }
    }

    static IntPtr Slot(IntPtr obj, int slot)
    {
        try
        {
            if (!Plausible(obj) || !Mem.Readable(obj, 4)) return IntPtr.Zero;
            var vt = (IntPtr)(*(uint*)obj);
            if (!Plausible(vt) || !Mem.Readable(vt + slot * 4, 4)) return IntPtr.Zero;
            var fn = (IntPtr)(*(uint*)(vt + slot * 4));
            return Plausible(fn) ? fn : IntPtr.Zero;
        }
        catch { return IntPtr.Zero; }
    }

    static uint U32(IntPtr at) => Mem.Readable(at, 4) ? *(uint*)at : 0;
    static void W32(IntPtr at, uint v) { if (Mem.Readable(at, 4)) *(uint*)at = v; }

    // ── step 1: build ────────────────────────────────────────────────────────────────────────

    static IntPtr _nameStr;

    /// <summary>
    /// Create the ZLNKOBJ, give it a mesh and an animation collection, then its skeleton.
    /// </summary>
    /// <remarks>
    /// ⚠ ALL IN ONE TICK. The engine must never see a half-built object.
    /// <para>
    /// ⚠ THE PRIM COMES FROM THE LIVE PLAYER'S GEOM, not from the constant 4779: that number is a
    /// LEVEL ASSET (the spare ninja body the custom level carries), so hardcoding it would make the
    /// body appear in that level only — useless for a server. The player's geom carries the right
    /// one in every level.
    /// </para>
    /// <para>
    /// ⚠ THE ANIMATION COLLECTION MUST MATCH THE SKELETON, and the PLAYER is the right source.
    /// Lending a tengu's collection gave a 48-bone database to a 57-bone ninja skeleton and every
    /// pose lookup returned null.
    /// </para>
    /// <para>
    /// ⚠ THE MESH IS WRITTEN TWICE, BEFORE AND AFTER ClassInit. Before, because the bone count is
    /// sized from it; again after, because the pre-ClassInit write does not survive slot 62 — and
    /// without the second write the body wears the wrong model forever.
    /// </para>
    /// </remarks>
    static bool Build(Clone c, uint wantPrim, out string why)
    {
        why = "";
        var room = PlayerRoom(out _);
        c.BuildRoom = room;
        if (room == IntPtr.Zero) { why = "no player room yet"; return false; }

        // the template: a live ZLNKOBJ if there is one, else the player, which shares the layout
        var template = PlayerBody();
        if (template == IntPtr.Zero) { why = "no live player"; return false; }
        var tGeom = GeomOf(template);
        if (tGeom == IntPtr.Zero) { why = "the player has no geom"; return false; }

        // ⚠ THEIR MODEL WHEN THEY HAVE SENT ONE. Falling back to the local player's keeps a body
        // appearing at all for a copy too old to send it.
        uint prim = wantPrim != 0 ? wantPrim : U32(tGeom + G_PRIM);
        if (prim == 0) { why = "no model to wear"; return false; }

        try
        {
            // the gate CreateGeom checks
            var gate = Mem.Va(GATE);
            if (Mem.Readable(gate, 1) && *(byte*)gate != 0)
                Mem.Patch(gate, 1, () => *(byte*)gate = 0);

            _nameStr = _nameStr != IntPtr.Zero ? _nameStr : Mem.AllocAnsi("P2Body");

            var create = (delegate* unmanaged[Thiscall]<IntPtr, IntPtr, uint, uint, IntPtr>)
                         Mem.Va(FN_CREATE_GEOM);
            var obj = create(room, _nameStr, TYPE_ZLNKOBJ, 1);
            if (!Plausible(obj)) { why = "CreateGeom returned null"; return false; }

            uint vt = U32(obj);
            var geom = GeomOf(obj);
            if (vt != VT_ZLNKOBJ || geom == IntPtr.Zero)
            {
                why = $"not a ZLNKOBJ with a geom (vt 0x{vt:x})";
                return false;
            }

            // 1. the mesh and 2. the animation metadata, BOTH before ClassInit
            W32(geom + G_PRIM, prim);
            // the collection that belongs to THIS model, if the local player has ever worn it
            uint coll = U32(template + O_ANIM_COLL), tn = U32(template + O_ANIM_TN);
            if (_collByPrim.TryGetValue(prim, out var known)) { coll = known.Coll; tn = known.Tn; }
            else if (prim != U32(tGeom + G_PRIM))
                Win32.Log($"p2: model {prim} is one this copy has never worn — using the player's "
                          + "animation collection, so its animations may not fit");
            W32(obj + O_ANIM_COLL, coll);
            W32(obj + O_ANIM_TN, tn);
            W32(obj + O_VARIANT, U32(template + O_VARIANT));
            // the tag the engine asserts on: byte +0x0e must read 5, so copy the whole dword
            W32(obj + O_TAG, U32(template + O_TAG));

            // 3. the skeleton
            var classInit = Slot(obj, SLOT_CLASS_INIT);
            if (classInit == IntPtr.Zero) { why = "no ClassInit slot"; return false; }
            ((delegate* unmanaged[Thiscall]<IntPtr, void>)classInit)(obj);

            // 4. the geom's render state from a real body
            foreach (int o in (int[])[0x3c, 0x40, 0x44, 0x48, 0x4c, 0x54])
                W32(geom + o, U32(tGeom + o));

            // and the mesh AGAIN — it does not survive ClassInit
            W32(geom + G_PRIM, prim);

            // the validator at 0x4fb1b0 returns true only while bit 0x400 is CLEAR
            uint ctl = U32(geom + G_CTRL);
            if ((ctl & CTRL_VALIDATOR_BAD) != 0) W32(geom + G_CTRL, ctl & ~CTRL_VALIDATOR_BAD);

            // position is ours; the CENTRE is LOCAL and comes from the template, or the cull
            // sphere lands at twice our coordinates and the body is culled from every angle
            MiniNinjas.Overlay.Console.GameApi.WorldPos(out var px, out var py, out var pz);
            if (Mem.Readable(geom + G_POS, 12))
            {
                var p = (float*)(geom + G_POS);
                p[0] = px; p[1] = py; p[2] = pz;
            }
            for (int i = 0; i < 3; i++) W32(geom + G_CEN + i * 4, U32(tGeom + G_CEN + i * 4));

            c.Obj = obj;
            c.Geom = geom;
            byte tag = Mem.Readable(obj + O_TAG + 2, 1) ? *(byte*)(obj + O_TAG + 2) : (byte)0;
            Win32.Log($"p2 build: 0x{(nint)obj:x} (ZLNKOBJ) in room 0x{(nint)room:x}, "
                      + $"bones 0x{U32(obj + O_BONE):x}, prim {U32(geom + G_PRIM)}, "
                      + $"tag +0x0e={tag} (must be 5), "
                      + $"validator={(((U32(geom + G_CTRL)) & CTRL_VALIDATOR_BAD) != 0 ? "FAILS" : "ok")}");
            return true;
        }
        catch (Exception e) { why = "build threw: " + e.Message; return false; }
    }

    // ── step 2: bind ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The fields a real body has that a fresh ZLNKOBJ does not.
    /// </summary>
    /// <remarks>
    /// ⚠ THE PLAYER'S m_pGameEntity IS LENT, AND IT HAS TO BE. I left this out once, reasoning
    /// that sharing the player's entity co-locates the body -- which the doc does say, and which is
    /// why the LOCAL test clone first appeared standing inside Hiro. But the entity is the body's
    /// TRANSFORM SOURCE: "a character's world transform comes from its entity, not its geom (the
    /// player's own geom carries m_vPos = 0,0,0)". Without one the body has no transform at all, so
    /// it is granted a draw entry, drawn, and visible nowhere -- exactly what the log showed
    /// (draw=56, built and correct, and nothing on screen).
    /// <para>
    /// Standing somewhere else is then SetMatPos's job (slot 31), which is how the doc resolves its
    /// own "requirement 1, positioning", and `p2 go` runs this step unconditionally -- net mode
    /// included.
    /// </para>
    /// </remarks>
    static void Bind(Clone c)
    {
        var don = PlayerBody();
        if (don == IntPtr.Zero) return;
        W32(c.Obj + O_ANIM_VAR_FLAGS, U32(don + O_ANIM_VAR_FLAGS));
        W32(c.Obj + O_VARIANT, U32(c.Obj + O_VARIANT));          // the part selector, re-read
        if (Mem.Readable(c.Obj + O_VISION, 1) && Mem.Readable(don + O_VISION, 1))
            *(byte*)(c.Obj + O_VISION) = *(byte*)(don + O_VISION);
        var dg = GeomOf(don);
        if (dg != IntPtr.Zero) W32(c.Geom + G_LIGHTS, U32(dg + G_LIGHTS));

        // the transform source -- see the note above
        // ⚠ NOT ON A SHIPPED LEVEL: "p2 me" (C02, 19:29) showed the PLAYER's own game position
        // moving by the BODY's movement -- both shifted ~400 in z in the same two seconds. Placing a
        // body that shares the player's m_pGameEntity pushes the player with it: "one player makes
        // both players move on both screens". The shipped levels (index <= 23) keep their own.
        // (shared on every level again: without it the body does not animate -- the push it caused
        // is undone around the body's step instead, see the step loop)
        W32(c.Obj + O_ENTITY, U32(don + O_ENTITY));
        // ⚠ SHIPPED LEVELS: LENT ONLY FOR OUR OWN STEP. Properly attached to the main room, the
        // ENGINE steps the body too, and with the player's entity that step walked the PLAYER
        // ("makes the other player move") and moved the body on top of our placement ("2x speed",
        // C02 20:0x). Kept here, written in around our slot-160 call, and empty otherwise.
        // (19:5x lend-only-during-our-step reverted: the drag came from the shared PARENT GROUP, not
        // the entity -- with its own group the body keeps the entity all the time, and animates
        // when the engine steps it)
        Win32.Log($"p2 bind: m_pGameEntity -> 0x{U32(c.Obj + O_ENTITY):x} (shared with the player), "
                  + $"animVarFlags 0x{U32(c.Obj + O_ANIM_VAR_FLAGS):x}, variant {U32(c.Obj + O_VARIANT)}");
    }

    /// <summary>
    /// A level the game ships (index 1..23). ⚠ EVERY VANILLA-ONLY FIX IS GATED ON THIS: the custom
    /// levels work with the original recipe, and changing it there broke jumping (the author, 19:4x).
    /// </summary>
    static bool Shipped => EnemyHp.LevelPublic is > 0 and <= 23;

    /// <summary>Shipped levels other than the known-good one: the drawn position is the truth for motion.</summary>
    public static bool MotionFromEntry => Shipped && !KnownGoodLevel;

    /// <summary>The level the ORIGINAL recipe is confirmed on: nothing new may change it there.</summary>
    static bool KnownGoodLevel => string.Equals(MpClient.ServerLevel.Trim(), "custom claude level server", StringComparison.OrdinalIgnoreCase);

    /// <summary>`p2 park`: keep the body put away (under the level) -- does it cause what we see?</summary>
    public static bool Parked;

    /// <summary>The grouped body's orientation switches (shipped levels), dialled live like the custom ones were.</summary>
    public static bool GroupSwap = YAW_SWAP, GroupFlip = YAW_FLIP;
    public static float GroupYawDeg = YAW_OFF_DEG;
    const int ENTITY_SNAPSHOT = 0x400;
    static int _entLogs;
    static bool _saidEngineSteps, _ourBodyStep;
    static int _pushLogs;

    static void OwnRoomRecord(Clone c)
    {
        try
        {
            ushort before = Mem.Readable(c.Geom + G_DYNPARENT, 2) ? *(ushort*)(c.Geom + G_DYNPARENT) : (ushort)0;
            var pg = GeomOf(PlayerBody());
            ushort his = pg != IntPtr.Zero && Mem.Readable(pg + G_DYNPARENT, 2) ? *(ushort*)(pg + G_DYNPARENT) : (ushort)0;
            if (before != 0 && before != his) return;              // it already has its own
            if (before == his && Mem.Readable(c.Geom + G_DYNPARENT, 2)) *(ushort*)(c.Geom + G_DYNPARENT) = 0;
            uint ctl = U32(c.Geom + G_CTRL);
            if ((ctl & 0x200c00) != 0) { Win32.Log($"p2: the body's control 0x{ctl:x} has 0x200c00 -- no own record"); return; }
            // ⚠ FILED AS A MOVING OBJECT, NOT AS SCENERY (2026-11-23, the frozen-model ROOT): 0x430340 ends in
            // 0x42fbc0(geom, room), which files the geom in one of the room's pool-range lists by its ctl --
            // 0x40040000 set -> [room+0x120] (the per-frame list), neither -> [room+0x118]/[+0x11c], the STATIC
            // lists ZRenderEntryRoom bakes once (ctor 0x474be0 -> 0x474250). With only 0x40000000 cleared the
            // body was filed as scenery: every effect spawned in the room re-made the room's entry, baked the
            // body where it stood, and the room drew that copy until the next spawn. The player's geom is a
            // proxy (0x40000000) and lands in +0x120. 0x430340 int3s on 0x40000000, so the body carries
            // 0x40000 across the call instead -- the other bit 0x42fbc0 reads as "moving".
            W32(c.Geom + G_CTRL, (ctl & ~0x40000000u) | 0x40000u);
            ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, void>)Mem.Va(0x430340))(c.Geom, c.BuildRoom);
            W32(c.Geom + G_CTRL, ctl);
            ushort mine = *(ushort*)(c.Geom + G_DYNPARENT);
            Win32.Log($"p2: the body has its OWN room-list record {mine} (the player's is {his}), in build room 0x{(nint)c.BuildRoom:x}");
        }
        catch (Exception e) { Win32.Log("p2: own room-list record failed: " + e.Message); }
    }

    static bool OwnDynamicEntry(Clone c, IntPtr room)
    {
        try
        {
            if (!Mem.Readable(room + 0x69, 1) || *(byte*)(room + 0x69) == 0)
            {
                Win32.Log($"p2: room 0x{(nint)room:x} is not a moving-object container -- borrowing the player's entry instead");
                return false;
            }
            var add = Slot(room, 115);
            if (add == IntPtr.Zero || (uint)(nint)add != (uint)(nint)Mem.Va(0x510f10)) { Win32.Log("p2: AddDynamicGeom is not the known function -- borrowing"); return false; }
            uint ctl = U32(c.Geom + G_CTRL);
            W32(c.Geom + G_CTRL, ctl & ~0x40000000u);
            var node = ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, IntPtr>)add)(room, c.Geom);
            if (Plausible(node))
                ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, void>)Mem.Va(0x42dd00))(c.Geom, node);
            W32(c.Geom + G_CTRL, ctl);
            ushort mine = Mem.Readable(c.Geom + G_DYNPARENT, 2) ? *(ushort*)(c.Geom + G_DYNPARENT) : (ushort)0;
            var pg = GeomOf(PlayerBody());
            ushort his = pg != IntPtr.Zero && Mem.Readable(pg + G_DYNPARENT, 2) ? *(ushort*)(pg + G_DYNPARENT) : (ushort)0;
            Win32.Log($"p2: the body has its OWN moving-object entry: node 0x{(nint)node:x}, number {mine} (the player's is {his})");
            return Plausible(node) && mine != 0 && mine != his;
        }
        catch (Exception e) { Win32.Log("p2: own moving-object entry failed: " + e.Message); return false; }
    }

    /// <summary>"id -> entry" for a geom's draw slot, for the status line.</summary>
    static string DrawOf(IntPtr g)
    {
        try
        {
            if (g == IntPtr.Zero || !Mem.Readable(g + G_DRAW, 2)) return "-";
            ushort id = *(ushort*)(g + G_DRAW);
            var slot = _renderer + ENTRY_TABLE + id * 4;
            uint e = id != 0 && Mem.Readable(slot, 4) ? *(uint*)slot : 0;
            return $"{id}->0x{e:x}";
        }
        catch { return "?"; }
    }

    const uint TYPE_ZGROUP = 0x100001;
    static IntPtr _groupName;

    /// <summary>
    /// The engine's own shape for a drawn body: the body geom carries ctl 0x40000000 and its +0x5a
    /// is NOT a room record but "my rooms live on POOL GEOM [+0x5a - 1]" (0x42f460 / 0x430270:
    /// [[[0x883ff8]+0xc]+0xc] + idx*0x70 - 0x70), which is the body's parent GROUP geom (0x40000,
    /// its own room record at +0x5a). Point ours the same way at OUR group.
    /// </summary>
    /// <remarks>
    /// ⚠ C01 21:16: the body kept 0x40000000 with a ROOM RECORD (77) in +0x5a, so the engine took
    /// pool geom 76 -- "CloneGroup_Effects/Impacts.zip/Warlord_B", no 0x40000 -- as the body's room
    /// owner and asserted (int3 0x42e779 in 0x42e770). On C02 record 49 just happened to land on a
    /// harmless pool geom. Done only when the PLAYER's own body is linked to its group exactly so.
    /// </remarks>
    static IntPtr PlayerGroupArea(IntPtr pgrp)
    {
        try
        {
            if (!Plausible(pgrp)) return IntPtr.Zero;
            var o = ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr>)Mem.Va(0x42f120))(pgrp);
            return Plausible(o) ? ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr>)Mem.Va(0x4fa530))(o) : IntPtr.Zero;
        }
        catch { return IntPtr.Zero; }
    }

    /// <summary>
    /// The body out of <paramref name="room"/>'s scenery range lists ([+0x118], [+0x11c]), with the geom manager's
    /// own set calls -- contains 0x45be00(set, geom), remove 0x45bdd0(set, first, last) -> new set -- exactly as
    /// the engine's unfile (0x430038..0x430067) does, then the renderer told the room changed (vt+0x128 of
    /// [[0x863810]+0x96c] with the room's geom, as ZROOM attach/detach 0x50bcf0/0x50bca0 do) so its baked
    /// list is re-made without it. Returns how many lists it was taken out of.
    /// </summary>
    static int UnfileFromScenery(IntPtr room, IntPtr geom)
    {
        if (!Plausible(room) || !Mem.Readable(room, 0x124) || U32(room) != VT_ZROOM || !Plausible(geom)) return 0;
        var mgr = (IntPtr)U32(Mem.Va(0x883ff8));
        if (!Plausible(mgr)) return 0;
        var contains = (delegate* unmanaged[Thiscall]<IntPtr, uint, IntPtr, byte>)Mem.Va(0x45be00);
        var remove = (delegate* unmanaged[Thiscall]<IntPtr, uint, IntPtr, IntPtr, uint>)Mem.Va(0x45bdd0);
        int n = 0;
        foreach (int off in new[] { 0x118, 0x11c })
        {
            uint set = U32(room + off);
            if (set == 0 || contains(mgr, set, geom) == 0) continue;
            W32(room + off, remove(mgr, set, geom, geom));
            n++;
        }
        if (n > 0)
        {
            try
            {
                var rend = (IntPtr)U32((IntPtr)U32(Mem.Va(0x863810)) + 0x96c);
                var rg = ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr>)Mem.Va(0x4fa210))(room);
                if (Plausible(rend) && Plausible(rg))
                    ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, void>)(IntPtr)U32((IntPtr)U32(rend) + 0x128))(rend, rg);
            }
            catch { }
        }
        return n;
    }

    static void LinkRoomsThroughGroup(Clone c, IntPtr gGeom, IntPtr room)
    {
        try
        {
            var lookup = (delegate* unmanaged[Thiscall]<IntPtr, IntPtr>)Mem.Va(0x42f460);
            var pg = GeomOf(PlayerBody());
            var pgrp = pg != IntPtr.Zero ? (IntPtr)U32(pg + G_PARENT) : IntPtr.Zero;
            var pRooms = pg != IntPtr.Zero ? lookup(pg) : IntPtr.Zero;
            uint bctl = U32(c.Geom + G_CTRL);
            Win32.Log($"p2 rooms: the player's geom keeps its rooms on 0x{(nint)pRooms:x} (its group geom is 0x{(nint)pgrp:x}{(pRooms == pgrp && pRooms != IntPtr.Zero ? ", the same" : ", NOT the same")}); our body ctl 0x{bctl:x}");
            if ((bctl & 0x40000000) == 0) return;                 // a plain geom: its own record is right
            if (pRooms == IntPtr.Zero || pRooms != pgrp) return;  // not the shape we know: leave it
            var mgr = (IntPtr)U32(Mem.Va(0x883ff8));
            if (!Plausible(mgr)) return;
            var t = (IntPtr)U32(mgr + 0xc);
            var pool = Plausible(t) ? (IntPtr)U32(t + 0xc) : IntPtr.Zero;
            if (!Plausible(pool)) return;
            long d = (long)(nint)gGeom - (long)(nint)pool;
            if (d < 0 || d % 0x70 != 0 || d / 0x70 + 1 > 0xffff) { Win32.Log($"p2 rooms: our group geom 0x{(nint)gGeom:x} is not in the geom pool 0x{(nint)pool:x} -- left as it was"); return; }
            ushort idx = (ushort)(d / 0x70 + 1);
            // the group owns the room list: give it its own record in the room the group lives in
            uint gctl = U32(gGeom + G_CTRL);
            if ((gctl & 0x40000000) != 0 || (gctl & 0x200c00) != 0) { Win32.Log($"p2 rooms: our group's ctl 0x{gctl:x} cannot own rooms -- left as it was"); return; }
            // ⚠ THROUGH THE ENGINE, NOT A MEMORY WRITE (2026-11-23, the frozen model's root): 0x430b70(geom, set,
            // clear) is the engine's own control-flag change; turning 0x40000 on through it runs the activation
            // (room lists, the moving-object node +0x64, notifications). Written by hand, the group only LOOKED
            // active: no +0x64 node, so the renderer kept a cached item for it like static scenery, refreshed
            // only when something rebuilt that area -- a spark spawn -- the model freezing and snapping.
            // ⚠ AND ITS LOW BYTE FIRST (14:25: activated, but +0x64 stayed 0): the activation creates the
            // moving-object node only when byte [geom+0x3c] != 0 (0x430f78) -- the player's group has 0x82,
            // ours 0. The node goes into the area 0x4fa530(0x42f120(geom)) through its slot 115 AddDynamicGeom,
            // which int3s unless that area is a moving-object container (+0x69) -- so that is checked first.
            if ((gctl & 0x40000) == 0)
            {
                uint low = U32(pgrp + G_CTRL) & 0xff;
                IntPtr owner = ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr>)Mem.Va(0x42f120))(gGeom);
                IntPtr area = Plausible(owner) ? ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr>)Mem.Va(0x4fa530))(owner) : IntPtr.Zero;
                bool container = Plausible(area) && Mem.Readable(area + 0x69, 1) && *(byte*)(area + 0x69) != 0;
                if (low != 0 && container && (gctl & 0xff) == 0)
                    ((delegate* unmanaged[Thiscall]<IntPtr, uint, uint, void>)Mem.Va(0x430b70))(gGeom, low, 0);
                Win32.Log($"p2 rooms: our group's area 0x{(nint)area:x} ({(Plausible(area) && Mem.Readable(area, 4) ? Rtti.Name(U32(area)) : "-")}) is "
                          + $"{(container ? "a moving-object container" : "NOT a moving-object container")}; low byte 0x{low:x} {(low != 0 && container ? "set" : "not set")}; "
                          + $"the player's group: parent 0x{U32(pgrp + G_PARENT):x}, area 0x{(nint)PlayerGroupArea(pgrp):x}, ours: parent 0x{U32(gGeom + G_PARENT):x}");
                ((delegate* unmanaged[Thiscall]<IntPtr, uint, uint, void>)Mem.Va(0x430b70))(gGeom, 0x40000, 0);
            }
            // ⚠ AND THE REST OF THE PLAYER'S GROUP'S BITS, THE ENGINE'S WAY (14:32: group moving, body at zero
            // -> the body got NO draw entry at all, never visited). The player's group has 0x0b144082, ours was
            // 0x01140082: missing 0x08000000, 0x02000000, 0x4000 (0x4000 is also what the room fit 0x430850
            // requires -- our refits were skipping). Copied by hand earlier they "worked" without the node;
            // now set through 0x430b70 on top of the real activation.
            {
                uint want = U32(pgrp + G_CTRL) & 0x0a004000u;
                uint missing = want & ~U32(gGeom + G_CTRL);
                if (missing != 0) ((delegate* unmanaged[Thiscall]<IntPtr, uint, uint, void>)Mem.Va(0x430b70))(gGeom, missing, 0);
            }
            Win32.Log($"p2 rooms: our group activated through the engine: ctl 0x{gctl:x} -> 0x{U32(gGeom + G_CTRL):x}, room record {*(ushort*)(gGeom + G_DYNPARENT)}, "
                      + $"moving-object node +0x64 = 0x{U32(gGeom + 0x64):x} (the player's group: 0x{U32((IntPtr)U32(GeomOf(PlayerBody()) + G_PARENT) + 0x64):x})");
            gctl = U32(gGeom + G_CTRL) & ~0x40000u;   // (the fallback below restores the pre-link word)
            if (*(ushort*)(gGeom + G_DYNPARENT) == 0)
                ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, void>)Mem.Va(0x430340))(gGeom, room);
            ushort grec = *(ushort*)(gGeom + G_DYNPARENT);
            if (grec == 0) { W32(gGeom + G_CTRL, gctl); Win32.Log("p2 rooms: our group got no room record -- left as it was"); return; }
            JoinPlayerRooms(gGeom, true);
            ushort old = *(ushort*)(c.Geom + G_DYNPARENT);
            *(ushort*)(c.Geom + G_DYNPARENT) = idx;
            var check = lookup(c.Geom);
            Win32.Log($"p2 rooms: the body now keeps its rooms on OUR group geom (pool #{idx}, room record {grec}; was {old}) -- lookup gives 0x{(nint)check:x}{(check == gGeom ? " ✓" : " ✗")}");
            if (check != gGeom) *(ushort*)(c.Geom + G_DYNPARENT) = old;
        }
        catch (Exception e) { Win32.Log("p2 rooms: " + e.Message); }
    }

    /// <summary>
    /// Our group joins every room the PLAYER's group is in (its record: rooms +0..+0x14, count
    /// byte +0x18), through the engine's 0x430340. Returns the "ours / player's" room lists.
    /// </summary>
    /// <remarks>
    /// ⚠ C01 is streamed rooms: a group only in the main room was never drawn (shadow + dust, no
    /// body). Run at the build and on every status tick, so a body keeps up as the rooms change.
    /// </remarks>
    static string JoinPlayerRooms(IntPtr gGeom, bool log, bool join = true)
    {
        try
        {
            if (gGeom == IntPtr.Zero || !Mem.Readable(gGeom, 0x70)) return "";
            ushort grec = *(ushort*)(gGeom + G_DYNPARENT);
            var pg = GeomOf(PlayerBody());
            var pgrp = pg != IntPtr.Zero ? (IntPtr)U32(pg + G_PARENT) : IntPtr.Zero;
            if (!Plausible(pgrp) || !Mem.Readable(pgrp, 0x70) || grec == 0) return "";
            ushort prec = *(ushort*)(pgrp + G_DYNPARENT);
            var pr = RoomRecord(prec);
            var or = RoomRecord(grec);
            if (pr == IntPtr.Zero || or == IntPtr.Zero) { if (log) Win32.Log($"p2 rooms: room records not readable (player's {prec}, ours {grec})"); return ""; }
            var sb = new System.Text.StringBuilder();
            int added = 0;
            int pn = Math.Min(6, (int)*(byte*)(pr + 0x18));
            for (int k = 0; k < pn; k++)
            {
                var r = (IntPtr)U32(pr + k * 4);
                sb.Append($" 0x{(nint)r:x}");
                if (!Plausible(r)) continue;
                bool have = false;
                int on = Math.Min(6, (int)*(byte*)(or + 0x18));
                if (on >= 6) break;
                for (int j = 0; j < on; j++) if (U32(or + j * 4) == (uint)(nint)r) have = true;
                if (!have && join) { ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, void>)Mem.Va(0x430340))(gGeom, r); added++; }
            }
            var ours = new System.Text.StringBuilder();
            int n2 = Math.Min(6, (int)*(byte*)(or + 0x18));
            for (int j = 0; j < n2; j++) ours.Append($" 0x{U32(or + j * 4):x}");
            string txt = $"ours (record {grec}) in{ours}; player's group (record {prec}) in{sb}{(added > 0 ? $" -- joined {added}" : "")}";
            if (log || added > 0) Win32.Log("p2 rooms: " + txt);
            return txt;
        }
        catch (Exception e) { Win32.Log("p2 rooms (join): " + e.Message); return ""; }
    }

    /// <summary>
    /// The body gets its OWN light list. ZBaseGeom +0x54 is m_bFreezeLightList (low 24 bits = the
    /// light-list id); the body was built with the PLAYER's (0x10ed on both), so two geoms used one
    /// slot of the light-user lists (CListUser) and their bookkeeping asserted at 0x45e00a -- the
    /// C01 freezes a few seconds after a window switch (22:16, 22:26, 22:29). The engine's own reset
    /// (0x430efc): clear the id, set ctl 0x1000000, and the light system hands it a list of its own.
    /// </summary>
    /// <summary>Item copies are made where the PEER is (their drawn position when sent), not by our player.</summary>
    static void SetItemSpawn(Peer peer)
    {
        float x = peer.X, y = peer.Y, z = peer.Z;
        if (peer.HasEntry && float.IsFinite(peer.EntryX) && MathF.Abs(peer.EntryX - peer.X) < 3000f
            && MathF.Abs(peer.EntryZ - peer.Z) < 3000f) { x = peer.EntryX; y = peer.EntryY; z = peer.EntryZ; }
        bool ok = float.IsFinite(x) && float.IsFinite(y) && float.IsFinite(z) && (x != 0 || y != 0 || z != 0)
                  && MathF.Abs(x) < 500000f && MathF.Abs(y) < 500000f && MathF.Abs(z) < 500000f;
        P2Items.SpawnSet = ok;
        if (ok) { P2Items.SpawnX = x; P2Items.SpawnY = y; P2Items.SpawnZ = z; }
    }

    /// <summary>`p2 noswitchfx`: no switch effect / switch-in animation on the other player's body.</summary>
    public static bool NoSwitchFx;
    static readonly Dictionary<int, long> _switchedAt = [];
    static readonly Dictionary<int, uint> _segAtSwitch = [];
    static IntPtr _switchAnimName, _switchFxName, _bufA, _bufB;
    static int _switchLogs;

    /// <summary>
    /// The new ninja's own switch-in animation on the body, as ZFFPlayer::TriggerChangeCharacter
    /// (0x5c9f75) finds it: 0x5295d0(obj, "/KujiMagic/KujiKamiDisruptor") -- each ninja's collection
    /// has its own -- played as a one-shot through slot 101, held like a segment.
    /// </summary>
    static void PlaySwitchIn(Clone c, Peer peer, long now)
    {
        try
        {
            _switchAnimName = _switchAnimName != IntPtr.Zero ? _switchAnimName : Mem.AllocAnsi("/KujiMagic/KujiKamiDisruptor");
            var hs = ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, IntPtr>)Mem.Va(0x5295d0))(c.Obj, _switchAnimName);
            var act = Slot(c.Obj, SLOT_ACTIVATE_ANIM);
            if (!Plausible(hs) || act == IntPtr.Zero)
            {
                if (_switchLogs++ < 4) Win32.Log($"p2: no switch-in animation for player {peer.Pid}'s body (header 0x{(nint)hs:x})");
                return;
            }
            ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, int, IntPtr>)act)(c.Obj, hs, 3);
            c.HeldClip = hs;
            c.ClipAt = now;
            c.ClipIsSegment = true;
            c.ClipMs = 0;
            c.SegBusyUntil = now + 200;
            c.SegHoldUntil = now + 1500;    // their locomotion must not cut it short
            c.SegHoldKey = peer.ClipKey;
            Win32.Log($"p2: player {peer.Pid}'s body (model {c.WornPrim}) plays its switch-in animation (header 0x{(nint)hs:x})");
        }
        catch (Exception e) { Win32.Log("p2 switch-in: " + e.Message); }
    }

    /// <summary>
    /// The switch's sparkle and smoke at a body, exactly as ZNinjaChangeCharacter fires it: the
    /// level's "ChangeCharacter" effect (resource manager [[0x863810]+0xa8]+0x1180, 0x422dc0 ->
    /// ref, 0x4f8f60 -> object), moved to the ninja (vt+0x84 with 0x4f94d0's transform), switched
    /// on (vt+0x58) and sent "Activate" (message from [[0x863810]+0xa8] vt+0x54, delivered vt+0xf0).
    /// </summary>
    static void SwitchEffectAt(IntPtr obj)
    {
        try
        {
            if (!Plausible(obj) || !Mem.Readable(obj, 4)) return;
            var gm = (IntPtr)U32(Mem.Va(0x863810));
            if (!Plausible(gm)) return;
            var w = (IntPtr)U32(gm + 0xa8);
            if (!Plausible(w)) return;
            _switchFxName = _switchFxName != IntPtr.Zero ? _switchFxName : Mem.AllocAnsi("ChangeCharacter");
            if (_bufA == IntPtr.Zero) { _bufA = Mem.Alloc(0x80); _bufB = Mem.Alloc(0x80); }
            uint refv = 0;
            ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, uint*, IntPtr>)Mem.Va(0x422dc0))(w + 0x1180, _switchFxName, &refv);
            if (refv == 0) { if (_switchLogs++ < 4) Win32.Log("p2: this level has no ChangeCharacter effect"); return; }
            var fx = ((delegate* unmanaged[Cdecl]<uint, IntPtr>)Mem.Va(0x4f8f60))(refv);
            if (!Plausible(fx) || !Mem.Readable(fx, 4)) return;
            // where the body is: the same getter the task reads the player with
            ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, IntPtr, void>)Mem.Va(0x4f94d0))(obj, _bufA, _bufB);
            var vt = (IntPtr)U32(fx);
            ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, IntPtr, void>)(IntPtr)U32(vt + 0x84))(fx, _bufA, _bufB);
            ((delegate* unmanaged[Thiscall]<IntPtr, void>)(IntPtr)U32(vt + 0x58))(fx);
            var wvt = (IntPtr)U32(w);
            var msg = ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, int, IntPtr, int, int, int, IntPtr>)(IntPtr)U32(wvt + 0x54))
                      (w, Mem.Va(0x7761b8), 0, Mem.Va(0x790d9c), 0x1f56, 0, 0);
            ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, void>)(IntPtr)U32(vt + 0xf0))(fx, msg);
            if (_switchLogs++ < 4) Win32.Log($"p2: fired the switch effect (ChangeCharacter 0x{(nint)fx:x}) at the other player's body");
        }
        catch (Exception e) { Win32.Log("p2 switch fx: " + e.Message); }
    }

    static void OwnLightList(Clone c)
    {
        try
        {
            var pg = GeomOf(PlayerBody());
            if (pg == IntPtr.Zero || !Mem.Readable(c.Geom + 0x54, 4)) return;
            uint mine = U32(c.Geom + 0x54), his = U32(pg + 0x54);
            if ((mine & 0xffffff) == 0 || (mine & 0xffffff) != (his & 0xffffff)) return;
            // ⚠ CLEARED, NOT FLAGGED (2026-11-23 09:03): the engine never handed out a list for the
            // ctl 0x1000000 "needs a light list" request (+0x54 stayed 0 for good), and a body left
            // flagged was only redrawn in place when a nearby light change (a hit spark) made the
            // engine look at it -- the model frozen until the next wall hit. No list = no sharing.
            W32(c.Geom + 0x54, mine & 0xff000000);
            Win32.Log($"p2: the body shared the player's light list 0x{his & 0xffffff:x} -- cleared (no list of its own, no rebuild flag)");
        }
        catch (Exception e) { Win32.Log("p2: own light list: " + e.Message); }
    }

    /// <summary>
    /// A light list of the body's OWN, from the engine's light manager -- what lights it (game thread).
    /// </summary>
    /// <remarks>
    /// ⚠ the author: "the other player is missing being affected by lighting". The body had no list (+0x54 low 24
    /// bits 0): it shared the player's once (list asserts 0x45e00a), and flagging ctl 0x1000000 never got
    /// one handed out. The engine ALLOCATES it in its activation (0x430b70 -> 0x430e57..0x430e91): with a
    /// model (+0x68), 0x425b00(geom) or 0x42e4d0(geom) true and the light manager [[0x863810]+0xa8]+0x52f8
    /// present, an EMPTY id (it int3s otherwise) gets mgr->vt+0x28(geom) into the low 24 bits, and ctl
    /// 0x1000000. The same call, the same checks, here. (Freed by mgr->vt+0x2c at deactivation; a body is
    /// parked, never destroyed, so its list lives as long as it does, and the scene teardown takes it.)
    /// </remarks>
    static void GiveOwnLightList(Clone c)
    {
        try
        {
            var g = c.Geom;
            if (g == IntPtr.Zero || !Mem.Readable(g, 0x70)) return;
            if ((U32(g + 0x54) & 0xffffff) != 0 || U32(g + G_PRIM) == 0) return;
            var lm = (IntPtr)U32((IntPtr)U32((IntPtr)U32(Mem.Va(0x863810)) + 0xa8) + 0x52f8);
            if (!Plausible(lm) || !Mem.Readable(lm, 4)) return;
            bool a = ((delegate* unmanaged[Thiscall]<IntPtr, byte>)Mem.Va(0x425b00))(g) != 0;
            bool b = !a && ((delegate* unmanaged[Thiscall]<IntPtr, byte>)Mem.Va(0x42e4d0))(g) != 0;
            if (!a && !b) { if (!c.SaidNoLight) { c.SaidNoLight = true; Win32.Log("p2 light: the engine's light gate says no for the body -- left unlit"); } return; }
            var alloc = (IntPtr)U32((IntPtr)U32(lm) + 0x28);
            if (!Plausible(alloc)) return;
            uint id = ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, uint>)alloc)(lm, g);
            if ((id & 0xffffff) == 0) { if (!c.SaidNoLight) { c.SaidNoLight = true; Win32.Log("p2 light: the light manager handed out no list"); } return; }
            uint v = U32(g + 0x54);
            W32(g + 0x54, v ^ ((v ^ id) & 0xffffff));
            W32(g + G_CTRL, U32(g + G_CTRL) | 0x1000000);
            if (c.LightLists++ < 10) Win32.Log($"p2 light: the body got a light list of its own (0x{id & 0xffffff:x}) from the light manager");
        }
        catch (Exception e) { Win32.Log("p2 light: " + e.Message); }
    }

    static bool MakeOwnGroup(Clone c, IntPtr room)
    {
        try
        {
            _groupName = _groupName != IntPtr.Zero ? _groupName : Mem.AllocAnsi("P2Group");
            var create = (delegate* unmanaged[Thiscall]<IntPtr, IntPtr, uint, uint, IntPtr>)Mem.Va(FN_CREATE_GEOM);
            // ⚠ UNDER THE PLAYER'S GROUP'S PARENT, NOT THE MAIN ROOM (2026-11-23, RE): a group made in the main
            // room is a STATIC child of it -- when the area's cached (static) draw lists are rebuilt (a spark
            // spawning there) our body went into them like scenery, and the frame builder then used that
            // cached item (heap) instead of a fresh one (stack): the model frozen until the next rebuild.
            // The player's group hangs under a different node (its parent is not the room root); ours goes
            // there too.
            var where = room;
            try
            {
                var pgeo = GeomOf(PlayerBody());
                var pgrpGeo = pgeo != IntPtr.Zero ? (IntPtr)U32(pgeo + G_PARENT) : IntPtr.Zero;
                var parGeo = Plausible(pgrpGeo) ? (IntPtr)U32(pgrpGeo + G_PARENT) : IntPtr.Zero;
                var parObj = Plausible(parGeo) ? (IntPtr)U32(parGeo + G_RESOURCE) : IntPtr.Zero;
                string pcls = Plausible(parObj) && Mem.Readable(parObj, 4) ? Rtti.Name(U32(parObj)) : "-";
                bool usable = Plausible(parObj) && (pcls.Contains("GROUP") || pcls.Contains("TreeGroup") || pcls.Contains("ROOM"));
                Win32.Log($"p2: the player's group hangs under 0x{(nint)parGeo:x} owned by 0x{(nint)parObj:x} ({pcls}); the main room is 0x{(nint)room:x} -- "
                          + (UnderPlayerParent && usable && parObj != room ? "our group goes there too" : "our group stays in the main room"));
                if (UnderPlayerParent && usable) where = parObj;
            }
            catch { }
            var grp = create(where, _groupName, TYPE_ZGROUP, 1);
            if (!Plausible(grp) || !Mem.Readable(grp, 4)) { Win32.Log("p2: the body's own group could not be created"); return false; }
            string cls = Rtti.Name(U32(grp));
            var gGeom = GeomOf(grp);
            var atFn = (IntPtr)U32((IntPtr)U32(grp) + 93 * 4);
            if (!cls.Contains("GROUP") || gGeom == IntPtr.Zero || (uint)(nint)atFn != (uint)(nint)Mem.Va(0x4fd270))
            {
                Win32.Log($"p2: the body's group is a '{cls}' (attach 0x{(nint)atFn:x}) -- not using it");
                return false;
            }
            // the group at the body's spot, the body at zero inside it
            uint oldParent = U32(c.Geom + G_PARENT);
            W32(c.Geom + G_PARENT, 0);
            ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, byte, void>)atFn)(grp, c.Geom, 1);
            if (U32(c.Geom + G_PARENT) == 0 && oldParent != 0) W32(c.Geom + G_PARENT, oldParent);
            c.Group = grp;
            // ⚠ THE GROUND LINK MUST NOT MOVE IT. Every body step ends by moving its parent group to
            // the body's feet (vt+0x84 = slot 33); we move the group every frame too, and the two
            // fought -- "the other player keeps flipping up and down". The group gets a PRIVATE copy
            // of its vtable (the RTTI word in front kept, so it is still a ZGROUP to every check)
            // with slot 33 a `ret 8`: only our Place moves it.
            try
            {
                const int SLOTS = 200;
                var vt0 = (IntPtr)U32(grp);
                if (_stubRet8 == IntPtr.Zero)
                {
                    _stubRet8 = Mem.Alloc(16);
                    var b = (byte*)_stubRet8; b[0] = 0xC2; b[1] = 0x08; b[2] = 0x00;
                    Mem.MakeExecutable(_stubRet8, 16);
                }
                if (Mem.Readable(vt0 - 4, (SLOTS + 1) * 4))
                {
                    var mem = Mem.Alloc((SLOTS + 1) * 4);
                    Buffer.MemoryCopy((void*)(vt0 - 4), (void*)mem, (SLOTS + 1) * 4, (SLOTS + 1) * 4);
                    var nvt = mem + 4;
                    *(uint*)(nvt + 33 * 4) = (uint)(nint)_stubRet8;
                    *(uint*)grp = (uint)(nint)nvt;
                    Win32.Log($"p2: the body's group ignores the ground link now (private vtable 0x{(nint)nvt:x}, slot 33 -> ret 8; still '{Rtti.Name((uint)(nint)nvt)}')");
                }
            }
            catch { }
            // ⚠ GIVE IT THE PLAYER'S GROUP'S SIZE AND FLAGS. A fresh group has no bounds (centre
            // +0x30, size +0x40, radius +0x4c all 0 against the player's group's radius ~109) and a
            // bare control word (0x01100000 vs 0x0b144082) -- and the body under it drew "halfway
            // see-through", then "even more see-through" (C02 20:36).
            try
            {
                var pg0 = GeomOf(PlayerBody());
                var pgrp0 = pg0 != IntPtr.Zero ? (IntPtr)U32(pg0 + G_PARENT) : IntPtr.Zero;
                if (Plausible(pgrp0) && Mem.Readable(pgrp0 + 0x30, 0x20) && Mem.Readable(gGeom + 0x30, 0x20))
                {
                    // centre (+0x30..+0x38) and size/radius (+0x40..+0x4c) -- NOT the control word at +0x3c:
                    // copying it made the group LOOK like an active moving object without the engine ever
                    // activating it (no moving-object node +0x64). Flags go through 0x430b70 (LinkRooms...).
                    Buffer.MemoryCopy((void*)(pgrp0 + 0x30), (void*)(gGeom + 0x30), 0xc, 0xc);
                    Buffer.MemoryCopy((void*)(pgrp0 + 0x40), (void*)(gGeom + 0x40), 0x10, 0x10);
                    // (NOT its control word: copying 0x0b144082 made the body flip up and down, 20:3x)
                    for (int k = 0; k < 3; k++) c.GroupCen[k] = ((float*)(gGeom + 0x30))[k];
                    Win32.Log($"p2: the body's group got the player's group's bounds (radius {*(float*)(gGeom + 0x4c):0.#})");
                }
            }
            catch { }
            // ⚠ "halfway see-through": the bare group next to the player's OWN group, field by field
            try
            {
                var pgeom = GeomOf(PlayerBody());
                var pgrp = pgeom != IntPtr.Zero ? (IntPtr)U32(pgeom + G_PARENT) : IntPtr.Zero;
                if (Plausible(pgrp) && Mem.Readable(pgrp, 0x70) && Mem.Readable(gGeom, 0x70))
                {
                    var sbc = new System.Text.StringBuilder("p2 group compare: player's group geom | ours\n");
                    for (int o = 0; o < 0x70; o += 4)
                    {
                        uint a1 = U32(pgrp + o), b1 = U32(gGeom + o);
                        sbc.Append($"   +0x{o:x2} 0x{a1:x8} | 0x{b1:x8}{(a1 != b1 ? "   <-" : "")}\n");
                    }
                    var pown = (IntPtr)U32(pgrp + G_RESOURCE);
                    sbc.Append($"   player's group owner 0x{(nint)pown:x} ({(Plausible(pown) && Mem.Readable(pown, 4) ? Rtti.Name(U32(pown)) : "-")}); ours 0x{(nint)grp:x} ({cls})");
                    Win32.Log(sbc.ToString());
                }
            }
            catch { }
            LinkRoomsThroughGroup(c, gGeom, room);
            OwnLightList(c);
            Win32.Log($"p2: the body has its OWN parent group 0x{(nint)grp:x} ({cls}, geom 0x{(nint)gGeom:x}); body parent now 0x{U32(c.Geom + G_PARENT):x} (group geom 0x{(nint)gGeom:x})");
            return true;
        }
        catch (Exception e) { Win32.Log("p2: own group failed: " + e.Message); return false; }
    }

    static readonly float[] _ident = [1, 0, 0, 0, 1, 0, 0, 0, 1];
    static readonly float[] _invM = new float[9];
    static readonly float[] _invP = new float[3];
    static bool _saidRoot;

    /// <summary>
    /// Keep the body's group at the INVERSE of whatever it hangs under, so group * parent is the
    /// identity and the body's position means world space -- as directly under the root on the
    /// custom level. ⚠ The root of a shipped level is not neutral: the player's own group carries a
    /// mirrored basis that cancels it, and a plain group left the body "in the wrong position while
    /// its shadow and fx are right" (C02 20:5x). The parent is orthonormal, so its inverse is its
    /// transpose, and the position -(M^T t).
    /// </summary>
    /// <summary>World position -> the space under the root (the body's group is plain).</summary>
    static bool ToRootSpace(Clone c, ref float x, ref float y, ref float z)
    {
        try
        {
            var gGeom = GeomOf(c.Group);
            if (gGeom == IntPtr.Zero) return false;
            var par = (IntPtr)U32(gGeom + G_PARENT);
            if (!Plausible(par) || !Mem.Readable(par, 0x30)) return false;
            var m = (float*)par;
            var t = (float*)(par + G_POS);
            // the group plain, once
            if (!c.GroupPlain)
            {
                var gfn = Slot(c.Group, SLOT_SET_MAT_POS);
                if (gfn != IntPtr.Zero)
                    fixed (float* im = _ident, iz = _zero)
                        ((delegate* unmanaged[Thiscall]<IntPtr, float*, float*, void>)gfn)(c.Group, im, iz);
                c.GroupPlain = true;
                Win32.Log($"p2: the body's group hangs under 0x{(nint)par:x}: mat [{m[0]:0.##} {m[1]:0.##} {m[2]:0.##} / {m[3]:0.##} {m[4]:0.##} {m[5]:0.##} / {m[6]:0.##} {m[7]:0.##} {m[8]:0.##}] "
                          + $"pos {t[0]:0.#},{t[1]:0.#},{t[2]:0.#} -- positions go through it, the facing is the custom level's");
            }
            // local = M^T (world - t): M is orthonormal
            float wx = x - t[0], wy = y - t[1], wz = z - t[2];
            x = m[0] * wx + m[3] * wy + m[6] * wz;
            y = m[1] * wx + m[4] * wy + m[7] * wz;
            z = m[2] * wx + m[5] * wy + m[8] * wz;
            return true;
        }
        catch { return false; }
    }

    /// <remarks>
    /// ⚠ AT THE BODY'S SPOT, NOT AT THE ORIGIN (C01 21:32). The engine files a moving geom under
    /// rooms by ITS position; our group sat at world 0,0,0 (the body carried the whole transform),
    /// so every move re-filed it under the room holding the origin -- not drawn from the village,
    /// only the shadow and dust showing. The group's world rotation stays identity (the facing
    /// maths is untouched); its world position is the body's, and the body sits at zero in it.
    /// </remarks>
    /// <summary>
    /// Let the ENGINE re-file the group under the rooms its bounds are in: 0x430850, thiscall(geom),
    /// the moving-geom room fit (world centre -> room query [0x8fd934] vt+0x24 -> AdjustRoomList
    /// 0x4306c0, which adds AND removes). Run when the body has moved, at most ~4 times a second.
    /// </summary>
    /// <remarks>
    /// ⚠ C01 22:20: walking into a new area (room ...f08) left one copy's group filed under the
    /// start rooms -> not drawn there (body entry stale at 0,0,0). Adding rooms by hand (0x430340)
    /// piled duplicates into the rooms' lists instead (22:16 freeze); this adds and removes properly.
    /// </remarks>
    static void RefitRooms(Clone c, float x, float y, float z)
    {
        try
        {
            long now = Environment.TickCount64;
            float d = MathF.Abs(x - c.FitX) + MathF.Abs(y - c.FitY) + MathF.Abs(z - c.FitZ);
            if (now - c.FitAt < 250 || (c.FitAt != 0 && d < 30f)) return;
            var gGeom = GeomOf(c.Group);
            if (gGeom == IntPtr.Zero) return;
            uint ctl = U32(gGeom + G_CTRL);
            if ((ctl & 0x4000) == 0 || (ctl & 0x200c00) != 0 || *(ushort*)(gGeom + G_DYNPARENT) == 0) return;
            c.FitAt = now; c.FitX = x; c.FitY = y; c.FitZ = z;
            c.FitPending = true;                // run on the GAME thread (the player's step), not here
        }
        catch { }
    }

    /// <summary>On the game thread (the player's step): the room fits Place asked for.</summary>
    static void RunPendingRefits()
    {
        try
        {
            lock (_gate)
                foreach (var c in _clones.Values)
                {
                    // ⚠ THE ROOT OF THE FROZEN MODEL (2026-11-23, RE): what the renderer draws is a cached
                    // VOLUME per geom (ZViewSpace collects them from each ZROOM's draw-geom lists); a moving
                    // object's cached world matrix is refreshed only through ZTreeGroup::MoveDynamicGeom
                    // (area slot 116, 0x511020), which the engine reaches through its "geom moved" notice
                    // 0x431250(geom): area = 0x4fa530(0x42f120(geom)) -> MoveDynamicGeom(geom), then the room
                    // fit 0x430850 when ctl has 0x4000. The player's GROUP is moved by the engine every frame,
                    // so the player's model is always fresh. Ours never moved through the engine -- the body
                    // moved inside a still group -- so its cached matrix changed only when the area's lists
                    // were rebuilt (a spark spawning there): the freeze, and the snap on the next hit. So the
                    // group gets that same notice every game frame. Guards: its node, active, low byte, and
                    // not 0x200000 (0x431250 int3s on it).
                    // the body must never sit in a room's SCENERY lists (see RefileAsMoving): checked every
                    // second against the rooms it can be in, taken out with the engine's set calls
                    if (c.Warm == 0 && c.Geom != IntPtr.Zero && Environment.TickCount64 - c.SceneryCheckAt > 1000)
                    {
                        c.SceneryCheckAt = Environment.TickCount64;
                        int taken = 0;
                        foreach (var rm in new[] { AttachRoom(), c.BuildRoom, PlayerRoomPublicSafe() }.Distinct())
                            taken += UnfileFromScenery(rm, c.Geom);
                        if (taken > 0 && c.SceneryUnfiles++ < 20)
                            Win32.Log($"p2 scenery: the body was in {taken} scenery list(s) of its rooms -- taken out (#{c.SceneryUnfiles})");
                        // ⚠ AND FILED AS MOVING IN EVERY ROOM IT IS IN NOW (2026-11-24, C07 "one of the players went
                        // invisible"): the body was filed into a room's moving-object list ([room+0x120]) once, for the
                        // room it was built in. Walking into another room moves its GROUP's room record, but nothing
                        // files the BODY into the new room's list -- it stayed drawn only while its old draw entry lived;
                        // a window switch freed the entry and no room the camera walks listed the body, so nothing
                        // ever asked for a new one. 0x42fbc0(geom, 0) is the engine's filing: a proxy goes into +0x120
                        // of every room of its (group's) record, skipping a room that already has it -- so repeating
                        // it is harmless. (Never while it carries a hide bit: 0x42fbc0 bails on 0x202e00 anyway.)
                        uint bctl = U32(c.Geom + G_CTRL);
                        if ((bctl & 0x40000000) != 0 && (bctl & 0x202e00) == 0)
                            ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, void>)Mem.Va(0x42fbc0))(c.Geom, IntPtr.Zero);
                        // ⚠ THE FRAME BUILDER'S "ALREADY HANDLED" MARK, STUCK (2026-11-24, the invisible body for real):
                        // 0x470430 sets ctl 0x10000000 on every geom it draws (0x4704f0) and clears it on all of them at
                        // the end of the build (0x47059a); a geom that already carries it is SKIPPED as a duplicate --
                        // before it is ever given a draw entry. A window switch left it set on the body (ctl 0x5a.../
                        // 0x7b... against a healthy 0x4a.../0x6a...), so every build skipped it: no entry, renderer never
                        // asked, invisible for good. No entry AND the mark on two checks a second apart = not a build in
                        // flight: clear it, the plain write the builder itself uses.
                        GiveOwnLightList(c);
                        bool noEntry = Mem.Readable(c.Geom + G_DRAW, 2) && *(ushort*)(c.Geom + G_DRAW) == 0;
                        if (noEntry && (bctl & 0x10000000) != 0)
                        {
                            if (c.MarkStuck)
                            {
                                W32(c.Geom + G_CTRL, U32(c.Geom + G_CTRL) & ~0x10000000u);
                                c.MarkStuck = false;
                                if (c.MarkClears++ < 20) Win32.Log($"p2: the body 0x{(nint)c.Obj:x} had the frame builder's 'handled' mark stuck with no draw entry (ctl 0x{bctl:x}) -- cleared, so it is drawn again");
                            }
                            else c.MarkStuck = true;
                        }
                        else c.MarkStuck = false;
                    }
                    if (c.Group != IntPtr.Zero && c.Warm == 0 && UseMoveNotice)
                    {
                        var gg = GeomOf(c.Group);
                        uint gc = gg != IntPtr.Zero && Mem.Readable(gg, 0x70) ? U32(gg + G_CTRL) : 0u;
                        if (gg != IntPtr.Zero && U32(gg + 0x64) != 0 && (gc & 0x40000) != 0 && (gc & 0xff) != 0 && (gc & 0x200000) == 0)
                        {
                            ((delegate* unmanaged[Thiscall]<IntPtr, void>)Mem.Va(0x431250))(gg);
                            c.FitPending = false;               // the notice includes the room fit
                            if (c.Notices++ == 0) Win32.Log("p2: the body's group now gets the engine's \"geom moved\" notice every frame (0x431250)");
                        }
                    }
                    if (c.DropEntryPending)
                    {
                        // ⚠ CUT THE OLD ENTRY'S BACK-POINTER FIRST: the keep-or-free pass frees the now unused
                        // entry next frame and, through +0xa4, would clear the body's NEW id. Then clear the
                        // body's id; the frame builder (this thread) assigns a fresh entry with the new variant.
                        c.DropEntryPending = false;
                        var oe = EntryOf(c.Geom);
                        if (oe != IntPtr.Zero) W32(oe + ENTRY_GEOM, 0);
                        if (Mem.Readable(c.Geom + G_DRAW, 2)) *(ushort*)(c.Geom + G_DRAW) = 0;
                        uint ct2 = U32(c.Geom + G_CTRL);
                        if ((ct2 & CTRL_HAS_ENTRY) != 0) W32(c.Geom + G_CTRL, ct2 & ~CTRL_HAS_ENTRY);
                        if (c.GotItems) P2Items.Reattach(c.Obj, "the variant change");
                    }
                    if (c.RelinkPending)
                    {
                        c.RelinkPending = false;
                        try
                        {
                            var gvt = (IntPtr)U32(c.Group);
                            var det = (IntPtr)U32(gvt + 94 * 4);
                            var att = (IntPtr)U32(gvt + 93 * 4);
                            if ((uint)(nint)det == (uint)(nint)Mem.Va(0x4fd550) && (uint)(nint)att == (uint)(nint)Mem.Va(0x4fd270) && BodyLive(c))
                            {
                                uint oldParent = U32(c.Geom + G_PARENT);
                                ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, byte, void>)det)(c.Group, c.Geom, 1);
                                W32(c.Geom + G_PARENT, 0);
                                ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, byte, void>)att)(c.Group, c.Geom, 1);
                                if (U32(c.Geom + G_PARENT) == 0 && oldParent != 0) W32(c.Geom + G_PARENT, oldParent);
                                if (c.Relinks++ < 12) Win32.Log($"p2: re-hooked a body into its group (its drawn spot had stopped following; parent 0x{oldParent:x} -> 0x{U32(c.Geom + G_PARENT):x})");
                            }
                        }
                        catch (Exception e) { Win32.Log("p2 relink: " + e.Message); }
                    }
                    if (!c.FitPending) continue;
                    c.FitPending = false;
                    var gGeom = GeomOf(c.Group);
                    if (gGeom == IntPtr.Zero || !Mem.Readable(gGeom, 0x70)) continue;
                    uint ctl = U32(gGeom + G_CTRL);
                    if ((ctl & 0x4000) == 0 || (ctl & 0x200c00) != 0 || *(ushort*)(gGeom + G_DYNPARENT) == 0) continue;
                    ((delegate* unmanaged[Thiscall]<IntPtr, void>)Mem.Va(0x430850))(gGeom);
                    if (c.Fits++ < 2)
                        Win32.Log($"p2 rooms: the engine re-filed the body's group -> {JoinPlayerRooms(gGeom, false, join: false)}");
                }
        }
        catch { }
    }

    /// <summary>`p2 grouppos`: the GROUP carries their position (default) or the body does (the old way).</summary>
    public static bool GroupCarriesPos = false;

    /// <summary>`p2 movenotice`: the group gets the engine's "geom moved" notice every frame (default on).</summary>
    public static bool UseMoveNotice = true;

    /// <summary>`p2 underplayer`: make the body's group under the player's group's parent (default) or the main room.</summary>
    public static bool UnderPlayerParent = true;   // the GROUP-moves way left the body invisible (14:3x); off until understood

    /// <summary>The group's bounds centre back to its own small offset (the group itself now sits at their spot).</summary>
    static void RestoreGroupCentre(Clone c)
    {
        try
        {
            var gGeom = GeomOf(c.Group);
            if (gGeom == IntPtr.Zero || !Mem.Readable(gGeom + 0x30, 12)) return;
            var f = (float*)(gGeom + 0x30);
            f[0] = c.GroupCen[0]; f[1] = c.GroupCen[1]; f[2] = c.GroupCen[2];
        }
        catch { }
    }

    static void CentreGroupAt(Clone c, float x, float y, float z)
    {
        try
        {
            var gGeom = GeomOf(c.Group);
            if (gGeom == IntPtr.Zero || !Mem.Readable(gGeom + 0x30, 12)) return;
            var f = (float*)(gGeom + 0x30);
            // the player's group's own centre offset (small, from the copied bounds) on top
            f[0] = x + c.GroupCen[0]; f[1] = y + c.GroupCen[1]; f[2] = z + c.GroupCen[2];
        }
        catch { }
    }

    static void CancelRoot(Clone c, float wx = 0f, float wy = 0f, float wz = 0f)
    {
        try
        {
            var gGeom = GeomOf(c.Group);
            if (gGeom == IntPtr.Zero) return;
            var par = (IntPtr)U32(gGeom + G_PARENT);
            if (!Plausible(par) || !Mem.Readable(par, 0x30)) return;
            var m = (float*)par;
            var t = (float*)(par + G_POS);
            for (int r = 0; r < 3; r++) for (int k = 0; k < 3; k++) _invM[r * 3 + k] = m[k * 3 + r];
            float px = wx - t[0], py = wy - t[1], pz = wz - t[2];
            for (int r = 0; r < 3; r++) _invP[r] = _invM[r * 3] * px + _invM[r * 3 + 1] * py + _invM[r * 3 + 2] * pz;
            if (!_saidRoot)
            {
                _saidRoot = true;
                Win32.Log($"p2: the body's group hangs under 0x{(nint)par:x}: mat [{m[0]:0.##} {m[1]:0.##} {m[2]:0.##} / {m[3]:0.##} {m[4]:0.##} {m[5]:0.##} / {m[6]:0.##} {m[7]:0.##} {m[8]:0.##}] "
                          + $"pos {t[0]:0.#},{t[1]:0.#},{t[2]:0.#} -- the group cancels it");
            }
            var gfn = Slot(c.Group, SLOT_SET_MAT_POS);
            if (gfn == IntPtr.Zero) return;
            fixed (float* im = _invM, ip = _invP)
                ((delegate* unmanaged[Thiscall]<IntPtr, float*, float*, void>)gfn)(c.Group, im, ip);
        }
        catch { }
    }
    static readonly float[] _zero = [0, 0, 0];
    static readonly float[] _gpos = new float[3];
    static IntPtr _stubRet8;

    static bool _compared;

    /// <summary>
    /// Once per run on a vanilla level: our body next to the PLAYER, field by field -- the method
    /// the custom-level work learned the hard way ("compare the live object against a known-good
    /// one FIRST"). The player is the known-good one; whatever differs is the answer.
    /// </summary>
    static void CompareWithPlayer(Clone c)
    {
        if (_compared) return;
        _compared = true;
        try
        {
            var pb = PlayerBody();
            var pg = GeomOf(pb);
            if (pg == IntPtr.Zero || c.Geom == IntPtr.Zero) return;
            var sb = new System.Text.StringBuilder();
            sb.Append("p2 compare (vanilla): geom field  player | body\n");
            for (int o = 0; o < 0x70; o += 4)
            {
                uint a = U32(pg + o), b = U32(c.Geom + o);
                sb.Append($"   +0x{o:x2} 0x{a:x8} | 0x{b:x8}{(a != b ? "   <-" : "")}\n");
            }
            // their parents, one level up, and what kind of object each is
            foreach (var (lab, g) in (ReadOnlySpan<(string, IntPtr)>)[("player", pg), ("body", c.Geom)])
            {
                var par = (IntPtr)U32(g + G_PARENT);
                var own = (IntPtr)U32(g + G_RESOURCE);
                string Cls(IntPtr x) => Plausible(x) && Mem.Readable(x, 4) && U32(x) > 0x700000 && U32(x) < 0x900000 ? Rtti.Name(U32(x)) : "-";
                sb.Append($"   {lab}: parent 0x{(nint)par:x} ({Cls(par)}), parent's parent 0x{U32(par + G_PARENT):x}, owner 0x{(nint)own:x} ({Cls(own)})\n");
            }
            sb.Append($"   room call: player's 0x{(nint)PlayerRoom(out var ix):x} (index {ix}); object fields +0x50 entity player 0x{U32(pb + O_ENTITY):x} body 0x{U32(c.Obj + O_ENTITY):x}\n");
            // ⚠ THE DRAW SIDE: C02 20:14 had BOTH copies' own ninjas drawn ~600 units from their game
            // position -- does the body share the player's render entry?
            foreach (var (lab, g) in (ReadOnlySpan<(string, IntPtr)>)[("player", pg), ("body", c.Geom)])
            {
                ushort id = Mem.Readable(g + G_DRAW, 2) ? *(ushort*)(g + G_DRAW) : (ushort)0;
                var slot = _renderer + ENTRY_TABLE + id * 4;
                var entry = id != 0 && Mem.Readable(slot, 4) ? (IntPtr)(*(uint*)slot) : IntPtr.Zero;
                string ep = Plausible(entry) && Mem.Readable(entry + ENTRY_POS, 12)
                    ? $"{((float*)(entry + ENTRY_POS))[0]:0},{((float*)(entry + ENTRY_POS))[1]:0},{((float*)(entry + ENTRY_POS))[2]:0}" : "-";
                sb.Append($"   {lab}: draw id {id}, entry 0x{(nint)entry:x} (back to geom 0x{(Plausible(entry) ? U32(entry + ENTRY_GEOM) : 0):x}), drawn at {ep}\n");
            }
            Win32.Log(sb.ToString());
        }
        catch { }
    }

    // ── step 3: dynparent (BEFORE live) ──────────────────────────────────────────────────────

    static bool DynParent(Clone c)
    {
        var room = PlayerRoom(out var idx);
        if (room == IntPtr.Zero || idx == 0) return false;
        if (!Mem.Readable(c.Geom + G_DYNPARENT, 2)) return false;
        // ⚠ NOT ON A VANILLA LEVEL: there the number indexes the engine's MOVING-OBJECT records
        // (0x430270: [[0x883ff8]+0xc]+0xc, 0x70 apart), not a room list. A body that borrows the
        // player's claims to sit in the player's record without being linked into it, and the
        // engine's walk of that record (0x45aa70) went round forever the first time anyone moved.
        // The body stays separate: the engine's own attach registers it instead.
        // ⚠ SHIPPED LEVELS: ITS OWN MOVING-OBJECT ENTRY, not the player's. There +0x5a is the
        // geom's node in the room's moving-object tree, and the engine moves a body through it
        // (ZROOM::MoveDynamicGeom, slot 116 = 0x511020 -- in every freeze and assert trace). A
        // body carrying the PLAYER's node moved the player: pushed, then sinking (C02 20:04). The
        // engine's own route: ZTreeGroup::AddDynamicGeom (slot 115, 0x510f10, needs the room's
        // m_bDynamicContainer +0x69) then ZBaseGeom::SetDynamicParent(node) (0x42dd00, int3 if the
        // geom has 0x40000000 -- cleared across the two calls, put back after).
        // shipped levels: NO borrow -- the body gets its OWN room-list record in the attach step
        if (Shipped && !KnownGoodLevel) return true;
        *(ushort*)(c.Geom + G_DYNPARENT) = idx;
        return true;
    }

    // ── step 4: live ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Copy a control word from a geom the engine really draws.
    /// </summary>
    /// <remarks>
    /// A drawn geom carries 0x40000000 and 0x1000 (the latter means "holds a draw entry" —
    /// ReleaseDrawEntry clears exactly that bit). ⚠ And a word with bit 0x400 is refused: the
    /// engine's validator asserts on it.
    /// </remarks>
    static bool Live(Clone c)
    {
        var pg = GeomOf(PlayerBody());
        if (pg == IntPtr.Zero) return false;
        uint want = U32(pg + G_CTRL);
        if ((want & CTRL_DRAWN) == 0) return false;
        if ((want & CTRL_VALIDATOR_BAD) != 0) return false;
        W32(c.Geom + G_CTRL, want);
        return true;
    }

    // ── steps 5 and 6: draw, and the room draw-list splice ───────────────────────────────────

    /// <summary>
    /// Ask the engine's own assigner for a draw entry, then splice the geom into the room's
    /// dynamic draw list.
    /// </summary>
    /// <remarks>
    /// ⚠ BEING IN A ROOM AND BEING IN ITS DRAW LIST ARE DIFFERENT THINGS, and the second is what
    /// makes the body appear. The only route to it is ZROOM::AttachGeom's worker, which early-outs
    /// unless the geom's room differs from the target — hence nulling m_pParent across the call and
    /// restoring it if the call did not set one itself.
    /// <para>
    /// ⚠ AND IT IS RE-DONE, because the engine REVOKES the entry. This is also the per-frame
    /// repair, which is why it refuses a geom with no owner at +0x60 (no factory can classify one)
    /// and no mesh or no volume (that is what the renderer died on).
    /// </para>
    /// </remarks>
    /// <summary>
    /// Only the engine's assigner, for a geom that hangs off a body (the cloth copy): the same
    /// checks DrawAndAttach makes, and no room splice. Returns the draw id, 0 when refused.
    /// </summary>
    public static ushort GrantDrawEntry(IntPtr geom, out string why)
    {
        why = "";
        if (_renderer == IntPtr.Zero || _drawArg2 == IntPtr.Zero) { why = "the assigner has not been seen yet"; return 0; }
        if (U32(geom + G_RESOURCE) == 0) { why = "no owner at +0x60"; return 0; }
        if (U32(geom + G_PRIM) == 0 || U32(geom + G_RADIUS) == 0) { why = "no mesh or no volume"; return 0; }
        var assign = (delegate* unmanaged[Thiscall]<IntPtr, IntPtr, IntPtr, IntPtr>)Mem.Va(FN_DRAW_ASSIGN);
        var entry = assign(_renderer, geom, _drawArg2);
        if (!Plausible(entry)) { why = "no factory recognised the geom"; return 0; }
        return Mem.Readable(geom + G_DRAW, 2) ? *(ushort*)(geom + G_DRAW) : (ushort)0;
    }

    /// <summary>
    /// The engine's ReleaseDrawEntry (0x46e8a0, thiscall renderer, geom, 1): frees the id-table slot,
    /// returns the id, clears geom +0x58 / ctl 0x1000 and destroys the entry object.
    /// </summary>
    /// <remarks>
    /// ⚠ Only for a geom that got an entry and was NEVER spliced into a room's draw list -- the JS
    /// found that releasing a spliced body leaves the renderer's own list (0x472520) holding the
    /// dead entry, an access violation one frame later at 0x47184d.
    /// </remarks>
    public static bool ReleaseDrawEntry(IntPtr geom)
    {
        if (_renderer == IntPtr.Zero || !Mem.Readable(geom + G_DRAW, 2) || *(ushort*)(geom + G_DRAW) == 0) return false;
        ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, int, void>)Mem.Va(0x46e8a0))(_renderer, geom, 1);
        return true;
    }

    static bool DrawAndAttach(Clone c, out string why)
    {
        why = "";
        if (_renderer == IntPtr.Zero || _drawArg2 == IntPtr.Zero)
        {
            why = "the assigner has not been seen yet (it runs while a level loads)";
            return false;
        }
        if (U32(c.Geom + G_RESOURCE) == 0) { why = "no owner at +0x60 — no factory can classify it"; return false; }
        if (U32(c.Geom + G_PRIM) == 0 || U32(c.Geom + G_RADIUS) == 0)
        {
            why = "no mesh or no volume — the renderer dies on that";
            return false;
        }

        try
        {
            var assign = (delegate* unmanaged[Thiscall]<IntPtr, IntPtr, IntPtr, IntPtr>)
                         Mem.Va(FN_DRAW_ASSIGN);
            var entry = assign(_renderer, c.Geom, _drawArg2);
            if (!Plausible(entry)) { why = "no factory recognised the geom"; return false; }

            // ⚠ THE MAIN ROOM, NOT THE PLAYER'S -- see MainRoom(). This is the whole of
            // "the body is built, drawn, positioned, animated and invisible".
            // ⚠ NO ATTACH ON A VANILLA LEVEL: attaching to the main room (18:47) AND to the build
            // room (18:49, link 0x29492949 = a self-referential list) both froze C01 the moment
            // anyone moved -- the watchdog had ebp = that very room while its child walk spun. The
            // body is already IN its build room from the duplicate; on the one-room custom levels
            // the main-room attach is what made it draw, so it stays there.
            // ⚠ NO ATTACH ON A VANILLA LEVEL (the 18:53 setup: visible, moving, no freeze). Every
            // attach tried there froze C01 the moment anyone moved; see AttachRoom.
            // (vanilla too, now that the attach is done once and the old room is left properly)
            var room = AttachRoom();
            CompareWithPlayer(c);      // every level: the custom one is the reference to diff against
            if (room != IntPtr.Zero)
            {
                var attach = Slot(room, SLOT_ROOM_ATTACH);
                // ⚠ ONCE, AND OUT OF THE OLD ROOM FIRST. The watchdog named the freeze (C02, 19:14):
                // the main room's child walk stuck on "P2Body". The body is created INSIDE the
                // player's room, and this attach cleared its parent so the attach would not
                // early-out -- which also skipped the engine's own removal from that room, so the
                // body sat in BOTH rooms' lists and the main room's walk ran into the other chain.
                // And this repair runs again and again: every repeat inserted it once more. So the
                // body is detached from its build room by the engine (ZROOM::DetachGeom, slot 94)
                // and attached here exactly once; after that, only its parent is kept right.
                // ⚠ DECIDED BY THE ROOMS, NOT BY THE LEVEL: "custom claude level" (a custom level)
                // froze in the same main-room walk as C02 (19:50) -- it has more than one room too.
                // Only a body built OUTSIDE the main room needs the detach-and-attach-once.
                // ⚠ EXCEPT THE LEVEL THAT IS KNOWN TO WORK: on "custom claude level server" the
                // build room is not the main room either (0x...6a0 vs 0x...028) and the original
                // repeat-attach never froze there -- The author confirmed it -- so it keeps exactly that.
                bool twoRooms = c.BuildRoom != IntPtr.Zero && c.BuildRoom != room && !KnownGoodLevel;
                // shipped levels: the body is a moving object of its build room now -- no main-room
                // attach (that is what put it in two lists) and no detach
                // shipped levels: first give the body its OWN room-list record -- the engine's own
                // "add geom to room" 0x430340(geom, room): allocates a record when +0x5a is 0
                // (0x45ba40 + SetDynamicParent), adds the room, tells it (slot 130), 0x42fbc0. It
                // int3s on ctl 0x40000000, cleared across the call. With that, the detach and the
                // main-room attach below edit the BODY's record, not the player's (which is what
                // pushed and sank the player), and the attach no longer crashes on an empty number.
                if (Shipped && !KnownGoodLevel && !c.Attached && c.BuildRoom != IntPtr.Zero)
                    OwnRoomRecord(c);
                bool already = twoRooms && c.Attached && c.RoomParent != 0 && U32(c.Geom + G_PARENT) == c.RoomParent;
                if (already) attach = IntPtr.Zero;
                else if (twoRooms && c.Attached && c.RoomParent != 0)
                {
                    // the device reset revoked it and the parent was lost: put the parent back, no re-insert
                    W32(c.Geom + G_PARENT, c.RoomParent);
                    attach = IntPtr.Zero;
                }
                if (twoRooms && attach != IntPtr.Zero)
                {
                    var detach = Slot(c.BuildRoom, SLOT_ROOM_DETACH);
                    if (detach != IntPtr.Zero)
                    {
                        // ⚠ WITHOUT THE BORROWED ROOM NUMBER: the body carries the PLAYER's
                        // m_iDynamicParentNr (+0x5a, "which rooms this geom is in"), and the detach
                        // took the player out of those rooms -- the local ninja fell through the
                        // floor and the other copy saw it drop (C02 19:18: y -9728 -> -11727).
                        // Cleared across the call, put back after.
                        // (19:21: clearing the number instead CRASHED both copies inside the detach,
                        // 0x4fd550 -> 0x42fe80 -> 0x42dcc0: the room-list code needs a real record.)
                        // So the number stays, and the PLAYER's record it points at -- a 28-byte
                        // ZBaseGeomRoomList at [[0x883ff8]+0x2c] + (n-1)*28 -- is saved before the
                        // detach and written back after: the body leaves the room, the player's
                        // room membership is exactly what it was.
                        // ⚠ AND NOT WITH THE PLAYER'S MOVING-OBJECT ID: a body built from the player
                        // as its template carries the player's geom +0x64 (m_pDynId), and the detach
                        // (0x4fd550: `cmp [geom+0x64],0` at 0x4fd577) removes THAT moving object -- the
                        // player's. C02 19:40: that copy's ninja froze sideways and fell through the
                        // level (y 1123 -> -502) while its drawn self wandered off. The body's own
                        // +0x64 is cleared when it is the player's, so the detach skips that step.
                        var pgd = GeomOf(PlayerBody());
                        uint myDyn = U32(c.Geom + 0x64);
                        if (pgd != IntPtr.Zero && myDyn != 0 && myDyn == U32(pgd + 0x64))
                        {
                            W32(c.Geom + 0x64, 0);
                            Win32.Log($"p2 attach: the body carried the PLAYER's moving-object id 0x{myDyn:x} -- cleared before the detach");
                        }
                        ushort borrowed = Mem.Readable(c.Geom + G_DYNPARENT, 2) ? *(ushort*)(c.Geom + G_DYNPARENT) : (ushort)0;
                        // only the PLAYER's record needs protecting; a record of the body's own is
                        // meant to be edited by the detach
                        var pgr = GeomOf(PlayerBody());
                        ushort hisNr = pgr != IntPtr.Zero && Mem.Readable(pgr + G_DYNPARENT, 2) ? *(ushort*)(pgr + G_DYNPARENT) : (ushort)0;
                        var rec = borrowed == hisNr ? RoomRecord(borrowed) : IntPtr.Zero;
                        var saved = stackalloc byte[IDX_STRIDE];
                        if (rec != IntPtr.Zero) Buffer.MemoryCopy((void*)rec, saved, IDX_STRIDE, IDX_STRIDE);
                        ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, int, void>)detach)(c.BuildRoom, c.Geom, 1);
                        bool changed = false;
                        if (rec != IntPtr.Zero)
                        {
                            for (int k = 0; k < IDX_STRIDE; k++) if (((byte*)rec)[k] != saved[k]) { changed = true; break; }
                            Buffer.MemoryCopy(saved, (void*)rec, IDX_STRIDE, IDX_STRIDE);
                        }
                        Win32.Log($"p2 attach: detached the body from its build room 0x{(nint)c.BuildRoom:x} first; the player's room record {borrowed} "
                                  + (borrowed != hisNr ? "is the body's own" : rec == IntPtr.Zero ? "could not be found (NOT protected)" : changed ? "was changed by it and is restored" : "was untouched")
                                  + $" (parent now 0x{U32(c.Geom + G_PARENT):x})");
                    }
                }
                // ⚠ SHIPPED LEVELS: THE BODY GETS ITS OWN PARENT GROUP. The animation step's ground
                // link (0x528844) moves 0x4fa1a0(body) = the body's PARENT GROUP to the body's feet
                // (vt+0x84). Attached to the main room's root, that parent was the group the PLAYER
                // sits under too -- so the player was dragged toward the body, parked or not ("drags
                // toward a fixed position", C02 20:2x), and the body moved twice ("2x speed"). The
                // player has a group of its own; so does the body now: created in the main room as the
                // game creates one (0x4fcba0 "CutSeqDestGroup", type 0x100001), the body attached into
                // it (ZGROUP::AttachGeom 0x4fd270), and Place moves the GROUP, the body at zero in it.
                if (attach != IntPtr.Zero && Shipped && !KnownGoodLevel && MakeOwnGroup(c, room))
                {
                    c.Attached = true;
                    c.RoomParent = U32(c.Geom + G_PARENT);
                    attach = IntPtr.Zero;
                }
                if (attach != IntPtr.Zero)
                {
                    c.Attached = true;
                    uint oldParent = U32(c.Geom + G_PARENT);
                    W32(c.Geom + G_PARENT, 0);
                    ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, int, void>)attach)(room, c.Geom, 1);
                    uint nowParent = U32(c.Geom + G_PARENT);
                    if (nowParent != 0) c.RoomParent = nowParent;
                    // ⚠ NEVER LEAVE IT 0. The resolution-change crash (dump 29912): the device reset
                    // revokes the entries, this repair runs with the parent ALREADY 0, the old test
                    // (`oldParent != 0`) restored nothing, and the engine's rebuild read [parent+0x3c]
                    // at 0x476ced. Fall back to the parent the first attach gave it.
                    else if (oldParent != 0) W32(c.Geom + G_PARENT, oldParent);
                    else if (c.RoomParent != 0) W32(c.Geom + G_PARENT, c.RoomParent);
                    if (!c.SaidAttach)
                    {
                        c.SaidAttach = true;
                        // the link word tells a real splice (0x10fa -> 0x2824) from a
                        // self-referential one (0x2a992a99), which is a draw list of one
                        Win32.Log($"p2 attach: {(RoomFromEngine ? "the player's (vanilla) room" : "main room")} 0x{(nint)room:x}, parent 0x{oldParent:x} -> "
                                  + $"0x{nowParent:x}{(nowParent != oldParent ? " (SET BY THE ATTACH)" : "")}, "
                                  + $"link=0x{U32(c.Geom + 0x5c):x}, draw={(Mem.Readable(c.Geom + G_DRAW, 2) ? *(ushort*)(c.Geom + G_DRAW) : 0)}");
                    }
                }
            }
            return true;
        }
        catch (Exception e) { why = "draw threw: " + e.Message; return false; }
    }

    // ── placement ────────────────────────────────────────────────────────────────────────────

    static readonly float[] _mat = new float[9];
    static readonly float[] _pos = new float[3];

    /// <summary>
    /// Put the body at a point, facing a heading, with SetMatPos (slot 31).
    /// </summary>
    /// <remarks>
    /// ⚠ THE AXIS SWAP IS NOT COSMETIC. The engine's own transform for a character has
    /// determinant -1; without carrying that swap the body renders INSIDE-OUT, which reads as a
    /// half-transparent body rather than as a mirroring bug. The defaults here are the ones
    /// measured live: swap on, flip off, yaw offset 180 degrees.
    /// </remarks>
    static bool Place(Clone c, float x, float y, float z, float heading, float[]? basis = null)
    {
        var fn = Slot(c.Obj, SLOT_SET_MAT_POS);
        if (fn == IntPtr.Zero) return false;
        bool flip = YAW_FLIP, swap = YAW_SWAP;
        float yawOff = YAW_OFF_DEG;
        // shipped levels: the GROUP is what is placed; the body stays at zero inside it
        // ⚠ EXACTLY AS ON THE CUSTOM LEVEL: the body gets its whole position and facing itself.
        // Splitting it (facing on the body, position on the group) flipped the body upside down
        // (C02 20:4x) -- the jump code and the rest place the body as if it sat at the root. The
        // group stays put at identity / zero, and cannot be moved by the ground link (slot 33 stub).
        var target = c.Obj;
        // ⚠ AS ON THE CUSTOM LEVEL, WHERE THE BODY HANGS STRAIGHT UNDER THE ROOT: the facing
        // calibration (YAW_FLIP / YAW_OFF) was made under the root's own basis -- on C02 that root
        // swaps x and z ([0 0 1 / 0 1 0 / 1 0 0]) and cancelling it turned the body to face the
        // opposite way (C02 20:5x). So the group stays plain, the facing is the custom level's, and
        // only the POSITION is taken into the root's space, so it still lands where they are.
        // (21:0x: keeping the root's x<->z swap made the body's world transform MIRRORED -- drawn
        // inside out, INVISIBLE, only its shadow and dust showing. With the root cancelled the body
        // was solid and in place, only turned the other way: so cancel it, and turn half a circle.)
        if (c.Group != IntPtr.Zero)
        {
            // ⚠ THE BODY KEEPS ITS WORLD POSITION: the renderer's entry takes the BODY's own local
            // transform (C01 21:39: body at zero in a group at the right spot was DRAWN AT 0,0,0).
            // The group stays at the origin (root cancelled), and only its BOUNDS CENTRE (+0x30,
            // local) goes to the body's spot -- the rooms are filed from the group, and at the
            // origin it was filed under the origin's room (C01 21:32: shadow only).
            if (GroupCarriesPos)
            {
                // ⚠ THE GROUP MOVES, LIKE THE PLAYER'S (2026-11-23 14:2x): with its moving-object node made
                // by the engine (+0x64), the engine learns of a move only when the GROUP moves (SetMatPos);
                // a still group with a moving body inside left the cached world matrix stale -- the model
                // frozen until a spark rebuilt the area. The group goes to their spot (rotation still
                // cancelling the root), the body sits at zero inside it with the facing only. A parked
                // body stays where its group is and drops below the level locally (no far-off group).
                if (y > PARK_Y + 1f)
                {
                    CancelRoot(c, x, y, z);
                    RestoreGroupCentre(c);
                    RefitRooms(c, x, y, z);
                    x = 0f; y = 0f; z = 0f;
                }
                else { x = 0f; y = PARK_Y; z = 0f; }
            }
            else
            {
            CancelRoot(c);
            // ⚠ NOT WHEN PARKING (C01 22:21): a parked body is at y -100000, and its group's bounds
            // sent there fell outside the rooms' grid -- the list assert (0x45e00a) on a ninja
            // change. A parked group keeps its last centre and rooms.
            if (y > PARK_Y + 1f)
            {
                CentreGroupAt(c, x, y, z);
                RefitRooms(c, x, y, z);
            }
            }
            // ⚠ THE DOCUMENTED WAY: the custom level's orientation was DIALLED LIVE with three
            // switches (coop_second_player.md "Final orientation defaults": swap on, mirror off, yaw
            // 180), and the doc warns that changing one means re-dialling the other two. A grouped
            // body (shipped levels) has its own three, starting at the custom values:
            // `p2 swap`, `p2 mirror`, `p2 yaw <deg>`.
            flip = GroupFlip;
            swap = GroupSwap;
            yawOff = GroupYawDeg;
        }
        try
        {
            // ⚠ THEIR RENDERER'S OWN BASIS, VERBATIM, WHEN THEY SEND IT — no yaw offset and no
            // axis swap, because it already carries both (its determinant is -1). This is what
            // stops the body flipping at the end of a hit.
            if (basis is not null)
            {
                fixed (float* bp = basis, pp2 = _pos)
                {
                    pp2[0] = x; pp2[1] = y; pp2[2] = z;
                    ((delegate* unmanaged[Thiscall]<IntPtr, float*, float*, void>)fn)(target, bp, pp2);
                }
                return true;
            }

            float h = float.IsFinite(heading) ? heading : 0f;
            float dx = MathF.Sin(h), dz = MathF.Cos(h);

            float ya = yawOff * MathF.PI / 180f;
            float ca = MathF.Cos(ya), sa = MathF.Sin(ya);
            float rdx = dx * ca - dz * sa;
            float rdz = dx * sa + dz * ca;

            var m = _mat;
            if (flip)
            {
                m[0] = rdz; m[1] = 0; m[2] = -rdx;
                m[3] = 0; m[4] = 1; m[5] = 0;
                m[6] = rdx; m[7] = 0; m[8] = rdz;
            }
            else
            {
                m[0] = rdz; m[1] = 0; m[2] = rdx;
                m[3] = 0; m[4] = 1; m[5] = 0;
                m[6] = -rdx; m[7] = 0; m[8] = rdz;
            }
            if (swap)
            {
                (m[0], m[2]) = (m[2], m[0]);
                (m[3], m[5]) = (m[5], m[3]);
                (m[6], m[8]) = (m[8], m[6]);
            }

            fixed (float* mp = _mat, pp = _pos)
            {
                pp[0] = x; pp[1] = y; pp[2] = z;
                ((delegate* unmanaged[Thiscall]<IntPtr, float*, float*, void>)fn)(target, mp, pp);
            }
            return true;
        }
        catch { return false; }
    }

    // ── animation ────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Mirror the player's clip onto the body, and advance it.
    /// </summary>
    /// <remarks>
    /// ⚠ SLOT 101 TO START A CLIP, SLOT 160 TO ADVANCE IT, AND NOTHING ELSE. Slots 100 and 104
    /// both crash natively on our body — 104 sets the frame of an ALREADY ACTIVE clip, which is why
    /// the JS only uses it behind an "it already holds this clip" test, and this port does not use
    /// it at all.
    /// <para>
    /// ⚠ RE-TRIGGER ON A CHANGE OF CLIP. The clips are one-shots, so a body that is only started
    /// once animates for a few seconds and then freezes.
    /// </para>
    /// </remarks>
    static void Animate(Clone c, Peer peer, long now)
    {
        try
        {
            // their blend frame, tracked FIRST so the early returns below never leave it stale
            bool wrapped = peer.HasFrame && peer.Frame < c.FrameWas - 0.01f;
            bool advancing = peer.HasFrame && MathF.Abs(peer.Frame - c.FrameWas) > 0.001f;
            if (peer.HasFrame) { c.FrameWas = peer.Frame; c.SawFrame = true; }
            if (advancing || c.FrameMovedAt == 0) c.FrameMovedAt = now;
            // ⚠ "their blend goes silent while they swing" -- and while they HOLD a power: Kunoichi's
            // start segment (15 frames) is followed by ~5 s of nothing until the release segments.
            bool blendSilent = c.SawFrame && (!peer.HasFrame || now - c.FrameMovedAt > 250);

            // ⚠ AN ATTACK FIRST, AND IT OUTRANKS LOCOMOTION. "a segment is an event, and their
            // blend goes silent while they swing -- so the clip they report stays the walk they
            // were in and must not cancel the swing."
            if (peer.SegSeq != 0 && peer.SegSeq != c.SegSeqSeen)
            {
                c.SegSeqSeen = peer.SegSeq;
                if (_segLogged < 40)
                {
                    _segLogged++;
                    Win32.Log($"p2 seg: seq {peer.SegSeq} key 0x{peer.SegKey:x} frames {peer.SegFrames}"
                              + $"@{peer.SegRate} their clip 0x{peer.ClipKey:x}"
                              + $"{(now < c.SegBusyUntil ? " [busy]" : "")}"
                              + $"{(peer.SegKey == c.SegKeyLast && now - c.SegAt < 300 ? " [same key]" : "")}");
                }

                // the rest of one swing's chain is absorbed; a real second swing comes later
                bool sameKeyRepeating = peer.SegKey != 0 && peer.SegKey == c.SegKeyLast
                                        && now - c.SegAt < 300;
                bool absorbed = now < c.SegBusyUntil || sameKeyRepeating;

                // ⚠ A SLIDING WINDOW FOR A SEGMENT THAT KEEPS ARRIVING -- a deliberate deviation
                // from the JS, whose 300 ms window is FIXED (it returns before updating the time).
                // Holding the throw button re-issues the aim segment continuously, so a fixed window
                // replays it every 300 ms: the body loops the throw while the player is still
                // aiming. Refreshing the time on each repeat of the SAME key means a held aim plays
                // once, and the release -- a different key -- still plays the throw.
                if (sameKeyRepeating) c.SegAt = now;
                if (!absorbed)
                {
                    c.SegKeyLast = peer.SegKey;
                    c.SegAt = now;
                    var hs = ResolveClip(peer.SegKey, peer.SegFrames, peer.SegRate,
                                         peer.SegDataOff, peer.SegIndex, peer.AnchorKey);
                    if (hs == IntPtr.Zero) _segMiss++;
                    else
                    {
                        var sact = Slot(c.Obj, SLOT_ACTIVATE_ANIM);
                        if (sact != IntPtr.Zero)
                        {
                            // ⚠ SLOT 101, NEVER SLOT 100 ON OUR BODY: both 100 and 104 crash a
                            // hand-built one. The segment's header goes through the activation
                            // path already proven on it.
                            ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, int, IntPtr>)sact)(c.Obj, hs, 3);
                            c.HeldClip = hs;
                            c.ClipAt = now;
                            c.ClipIsSegment = true;      // a one-shot: never kept alive
                            c.ClipMs = 0;
                            // ⚠ HALF THE CLIP, CAPPED AT 200ms. The chain alternates headers, so a
                            // key match alone let the second segment of one swing restart the clip
                            // and read as another hit; at 80% of the length it instead swallowed
                            // the strike that follows a draw-sword segment.
                            long dur = peer.SegFrames > 0 && peer.SegRate > 0
                                       ? (long)MathF.Round(peer.SegFrames / (float)peer.SegRate * 500f)
                                       : 0;
                            c.SegBusyUntil = now + Math.Max(120, Math.Min(200, dur));

                            // ⚠ A SECOND, LONGER TIMER, and the two are not the same thing. The
                            // one above absorbs the rest of this swing's chain of segments; this
                            // one stops their LOCOMOTION clip reasserting itself and cancelling the
                            // swing. Suppressing locomotion for only the absorb window is exactly
                            // "the hitting animation works half way then cuts".
                            c.SegHoldUntil = now + 700;
                            c.SegHoldKey = peer.ClipKey;
                            _segPlayed++;
                            return;
                        }
                    }
                }
            }

            // ⚠ WHILE A SEGMENT OWNS THE BODY, THEIR LOCOMOTION MUST NOT CANCEL IT — and the hold
            // is released the moment their clip really changes, so a swing that ends early does
            // not leave the body stuck in it.
            if (c.SegHoldUntil != 0)
            {
                if (now < c.SegHoldUntil && peer.ClipKey == c.SegHoldKey) return;   // the swing keeps playing
                // ⚠ A HELD POWER OUTLASTS THE 700 ms WINDOW. While their blend is still silent they
                // are still in the segment's pose (Suzume / Kunoichi holding the button); handing
                // the body back to their locomotion clip there was the "bugged" power animation.
                // ⚠ NOT WHILE THEY WALK (2026-11-23 C01): there the player is never BLENDED (clips are
                // started), so "their blend is silent" was true after every swing and the body stayed
                // frozen in the last segment's pose until their next one -- "the model stops moving
                // until the other player hits the wall again". A held power is held standing still.
                // ⚠ AND NOT ONCE THEIR CLIP HAS MOVED ON (08:21): standing at the wall after a hit, their
                // ninja is back in idle -- the clip they report changes -- while their blend stays
                // "silent" on C01. A held power keeps reporting the same clip, so it still holds.
                if (c.ClipIsSegment && blendSilent && peer.Speed < 3f && peer.ClipKey == c.SegHoldKey)
                {
                    if (!c.SaidHold) { c.SaidHold = true; Win32.Log($"p2: player {peer.Pid} is holding a segment pose (their blend is silent) -- keeping it"); }
                    return;
                }
                c.SegHoldUntil = 0;
                c.SaidHold = false;
            }

            // ⚠ THEIR CLIP, NOT MINE. The blend hook watches the LOCAL player, so using
            // _playerClip here is what made the other player copy my animations. Their snapshot
            // carries a portable key; only when they send nothing at all does the local clip stand
            // in, which keeps a body posed rather than frozen against an older copy.
            var clip = ResolveClip(peer.ClipKey, peer.ClipFrames, peer.ClipRate,
                                   peer.ClipDataOff, peer.ClipIndex, peer.AnchorKey);
            if (clip == IntPtr.Zero)
            {
                if (peer.ClipKey != 0) _clipMiss++;

                // ⚠ A JUMP IS IDENTIFIABLE WITHOUT RESOLVING IT: if they are off the ground — their
                // entry position above their navmesh position, the same measure that carries a jump
                // over the wire — play the jump clip this copy has seen its own player use, matched
                // to their sword state. Only while airborne, and as a ONE-SHOT so the keep-alive
                // does not re-trigger it.
                bool airborne = peer.HasEntry && peer.EntryY - peer.Y > 25f;
                if (airborne)
                {
                    uint jb = peer.SwordBone is 31u or 34u ? peer.SwordBone : 34u;
                    var jh = JumpClipFor(jb);
                    if (jh != IntPtr.Zero && jh != c.HeldClip)
                    {
                        var jact = Slot(c.Obj, SLOT_ACTIVATE_ANIM);
                        if (jact != IntPtr.Zero)
                        {
                            ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, int, IntPtr>)jact)(c.Obj, jh, 3);
                            c.HeldClip = jh;
                            c.ClipAt = now;
                            c.ClipIsSegment = true;      // a one-shot: never kept alive
                            c.ClipMs = 0;
                            _jumpPlayed++;
                            return;
                        }
                    }
                    if (jh == IntPtr.Zero && !_saidNoJump)
                    {
                        _saidNoJump = true;
                        Win32.Log("p2: a peer is airborne and their clip will not resolve, and this "
                                  + "copy has not seen its own jump yet — jump once and it is learned");
                    }
                }
                // ⚠ ONLY AS A FIRST POSE: falling back to OUR clip every frame is what made the
                // other player copy the author's moves on C01 ("the first player started copying the moves
                // of the player"). Once the body holds a clip of theirs, it keeps it.
                if (!_saidUnresolved)
                {
                    _saidUnresolved = true;
                    Win32.Log($"p2: player {peer.Pid}'s clip does not resolve here: key 0x{peer.ClipKey:x} frames {peer.ClipFrames} rate {peer.ClipRate} "
                              + $"data 0x{peer.ClipDataOff:x} index {peer.ClipIndex} anchor 0x{peer.AnchorKey:x}; {_keyOf.Count} clips keyed here");
                }
                if (Shipped && c.HeldClip != IntPtr.Zero) return;
                clip = _playerClip;
            }
            else if (peer.ClipKey != 0) _clipHit++;

            // ⚠ A FRAME THAT WENT BACKWARDS MEANS THEIR CLIP WRAPPED, and that is exactly when
            // ours should start again. No duration is involved, so there is nothing to get wrong:
            // estimating from frames/rate is what produced both the flash (restarting early) and
            // the stop-then-replay (sitting in a finished pose).
            // (wrapped / advancing were read at the top of this method)

            // ⚠ A WRAP CAN BE MISSED. Holding Suzume's / Kunoichi's power keeps ONE clip for a long
            // time, and a loop whose length lines up with the snapshot rate shows no backwards frame
            // between two snapshots -- so nothing ever restarted ours and it froze in its last pose
            // while they kept going ("the animation stops right after holding for a while"). If their
            // frame is still moving and ours has run half again its own length, it wrapped unseen.
            if (!wrapped && advancing && !c.ClipIsSegment && c.HeldClip != IntPtr.Zero && c.ClipMs > 0
                && now - c.ClipAt > c.ClipMs * 3 / 2)
            {
                wrapped = true;
                if (_missedWraps++ < 20)
                    Win32.Log($"p2: player {peer.Pid}'s clip 0x{peer.ClipKey:x} wrapped without a backwards frame "
                              + $"(frame {peer.Frame:0.0}, ours ran {now - c.ClipAt} ms of {c.ClipMs}) -- restarted it");
            }

            var act = Slot(c.Obj, SLOT_ACTIVATE_ANIM);
            if (clip != IntPtr.Zero && (clip != c.HeldClip || wrapped) && act != IntPtr.Zero)
            {
                ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, int, IntPtr>)act)(c.Obj, clip, 3);
                c.HeldClip = clip;
                c.ClipAt = now;
                c.IdleRetries = 0;              // a new clip may settle once more on its own
                c.ClipIsSegment = false;        // locomotion: this one may be kept alive
                // its own length, which is how long before it has to be re-triggered
                try
                {
                    ushort fr = *(ushort*)(clip + CLIP_FRAMES), rt = *(ushort*)(clip + CLIP_RATE);
                    c.ClipMs = (fr > 0 && rt > 0) ? (long)MathF.Round(fr / (float)rt * 1000f) : 0;
                }
                catch { c.ClipMs = 0; }
            }
            else if (!peer.HasFrame && c.HeldClip != IntPtr.Zero && !c.ClipIsSegment && c.ClipMs > 0
                     && now - c.ClipAt > c.ClipMs * 3 / 2 && act != IntPtr.Zero)
            {
                // ⚠ A LOCOMOTION CLIP IS A ONE-SHOT, so it has to be re-triggered or the body
                // ends in a pose — which is "their animation randomly stops". A wrap can fall
                // between two snapshots, so the clip's own length is the clock.
                //
                // ⚠ ONLY WHILE THEY ARE MOVING. When they stop, their idle clip may not resolve
                // here (unkeyed, or ambiguous by length), nothing replaces the run, and this
                // would restart the run cycle for ever: the body running on the spot. Their speed
                // is exactly 0 the moment they stop, so that is the right thing to ask.
                // ⚠ ONLY WHILE THE HELD CLIP IS STILL THE ONE THEY REPORT. The JS gates this on
                // movement because a STALE held clip re-triggered for ever is the body running on
                // the spot. The real test is staleness, not speed: with the directory walked their
                // idle resolves, and an idle one-shot that is never re-triggered ends in a frozen
                // pose -- which is the animation stopping when they stand still for a while.
                var theirs = ResolveClip(peer.ClipKey, peer.ClipFrames, peer.ClipRate,
                                         peer.ClipDataOff, peer.ClipIndex, peer.AnchorKey);
                // ⚠ ONCE, WHILE THEY ARE STANDING. Re-activating an idle clip every time its
                // length elapses restarts it visibly -- which is the flicker after they have been
                // idle a while. A one-shot needs only ONE more activation to settle into its pose.
                // ⚠ RESTARTING A CLIP THAT HAS NOT FINISHED IS THE FLASH. The threshold is
                // frames/rate, and if the engine's real playback is slower than that we cut the
                // clip mid-way. Waiting half again as long makes a re-trigger LATE -- a brief hold
                // rather than a visible cut -- and repeats stay allowed so a one-shot can never
                // end in a frozen pose.
                bool stillTheirs = theirs != IntPtr.Zero && theirs == c.HeldClip;
                if (peer.Speed > 0f || stillTheirs)
                {
                    ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, int, IntPtr>)act)(c.Obj, c.HeldClip, 3);
                    c.ClipAt = now;
                    _clipKept++;
                }
            }
        }
        catch { }
    }

    // ── the blob shadow ───────────────────────────────────────────────────────────────────────
    //
    // ⚠ A SHADOW IS A REQUEST MADE EVERY FRAME. The player's update ends (0x5c50f0..0x5c5130) with
    //   blob = { pos[3] (its foot point, ray-cast to the ground), radius = [player+0x10df8]
    //            m_fCurrentBlobShadowRadius, k = [0x7679b4], geom = 0x4fa210(player) = [player+4] }
    //   if radius > 0: 0x5a4830(0x463b60() + 0x346d4, &blob)
    // and 0x5a4830 is a plain append (<= 64 entries of 24 bytes, count at +0x600) -- nothing is
    // allocated, so there is nothing to free. The radius is per ninja: learned from the local player
    // per model and shared with the other copy through p2_blob.txt.
    const uint FN_RENDERER = 0x463b60, FN_ADD_BLOB = 0x5a4830, K_BLOB = 0x7679b4;
    const int RENDERER_BLOBS = 0x346d4, PLAYER_BLOB_RADIUS = 0x10df8;
    static readonly Dictionary<uint, float> _blobByPrim = [];
    static long _blobFileAt;
    static bool _saidBlob;

    static string BlobPath => Path.Combine(Path.GetDirectoryName(Environment.ProcessPath) ?? ".", "p2_blob.txt");

    static void AddBlobShadows()
    {
        try
        {
            var pl = MiniNinjas.Overlay.Console.GameApi.Player();
            var pg = GeomOf(PlayerBody());
            if (pl != IntPtr.Zero && pg != IntPtr.Zero && Mem.Readable(pl + PLAYER_BLOB_RADIUS, 4))
            {
                uint prim = U32(pg + G_PRIM);
                float r = *(float*)(pl + PLAYER_BLOB_RADIUS);
                if (prim != 0 && float.IsFinite(r) && r > 1f && r < 1000f
                    && (!_blobByPrim.TryGetValue(prim, out var had) || MathF.Abs(had - r) > 0.5f))
                {
                    _blobByPrim[prim] = r;
                    SaveBlobs();
                }
            }

            List<Clone> live;
            lock (_gate) live = [.. _clones.Values];
            if (live.Count == 0) return;
            long now = Environment.TickCount64;
            if (now - _blobFileAt > 5000) { _blobFileAt = now; LoadBlobs(); }

            var renderer = ((delegate* unmanaged[Cdecl]<IntPtr>)Mem.Va(FN_RENDERER))();
            if (!Plausible(renderer)) return;
            var add = (delegate* unmanaged[Thiscall]<IntPtr, float*, void>)Mem.Va(FN_ADD_BLOB);
            float k = *(float*)Mem.Va(K_BLOB);
            var blob = stackalloc float[6];
            foreach (var c in live)
            {
                if (!c.ShadowOn || c.Warm > 0 || !BodyLive(c) || !Plausible(c.Geom)) continue;
                if (!_blobByPrim.TryGetValue(c.WornPrim, out var radius))
                {
                    // a ninja no copy has played yet: the local one's size, until it is learned
                    uint mine = pg != IntPtr.Zero ? U32(pg + G_PRIM) : 0;
                    if (!_blobByPrim.TryGetValue(mine, out radius)) continue;
                }
                blob[0] = c.ShX; blob[1] = c.ShY; blob[2] = c.ShZ;
                // ⚠ SHIPPED LEVELS: ON THE GROUND UNDER THE BODY, as the game does it for the player.
                // peer.Y (their navmesh height) sat hundreds of units off the drawn body on C02, so the
                // shadow was buried or floating in places -- "stops displaying at some spots".
                if (c.Group != IntPtr.Zero && GroundBelow(c.SmX, c.SmY + 60f, c.SmZ, out var gy)) blob[1] = gy;
                blob[3] = radius; blob[4] = k;
                // ⚠ SHIPPED LEVELS: THE PLAYER'S GEOM FOR THE ROOM LOOKUP. The shadow "stops displaying at
                // some spots" on C02 (21:0x): our body is registered only in the main room and the
                // engine never moves it between rooms, so wherever the level counts as another room
                // the shadow was culled. The player's own geom is always in the visible room.
                *(uint*)(blob + 5) = (uint)(nint)(c.Group != IntPtr.Zero && pg != IntPtr.Zero ? pg : c.Geom);
                add(renderer + RENDERER_BLOBS, blob);
                if (!_saidBlob)
                {
                    _saidBlob = true;
                    Win32.Log($"p2: blob shadow under the remote body: radius {radius:0.#} (model {c.WornPrim}), "
                              + $"at {c.ShX:0},{c.ShY:0},{c.ShZ:0}; known radii {string.Join(", ", _blobByPrim.Select(kv => $"{kv.Key}={kv.Value:0.#}"))}");
                }
            }
        }
        catch { }
    }

    /// <summary>Where a peer's body is drawn, for its foot dust — only while it is visibly placed.</summary>
    static (bool, float, float, float) DustBodyAt(int pid)
    {
        Clone? c;
        lock (_gate) _clones.TryGetValue(pid, out c);
        if (c == null || !c.ShadowOn || c.Warm > 0 || !BodyLive(c)) return (false, 0, 0, 0);
        return (true, c.SmX, c.SmY, c.SmZ);
    }

    static int _rayLog;

    /// <summary>
    /// The ground under a point: the same ray the game casts for the player's own shadow
    /// (0x5c5059..0x5c50ec) and for foot dust -- a query block initialised by 0x423f90, start at +0,
    /// direction (0, [0x77e880], 0) at +0xc, +0x24 = 1, then the world's collision object
    /// [[[0x863810]+0xa8]+0x98] vt+0x194(&q, 0, 0x20, -1, 1, 0, -1); the hit point is at +0x18.
    /// </summary>
    static bool GroundBelow(float x, float y, float z, out float gy)
    {
        gy = y;
        try
        {
            var gm = (IntPtr)U32(Mem.Va(0x863810));
            if (!Plausible(gm)) return false;
            var a8 = (IntPtr)U32(gm + 0xa8);
            var col = Plausible(a8) ? (IntPtr)U32(a8 + 0x98) : IntPtr.Zero;
            if (!Plausible(col) || !Mem.Readable(col, 4)) return false;
            var fn = (IntPtr)U32((IntPtr)U32(col) + 0x194);
            if (!Plausible(fn)) return false;
            var q = stackalloc byte[0x100];
            new Span<byte>(q, 0x100).Clear();
            ((delegate* unmanaged[Thiscall]<IntPtr, void>)Mem.Va(0x423f90))((IntPtr)q);
            var f = (float*)q;
            f[0] = x; f[1] = y; f[2] = z;
            f[3] = 0f; f[4] = *(float*)Mem.Va(0x77e880); f[5] = 0f;
            f[9] = 1f;                       // +0x24
            *(uint*)(q + 0x3c) = 0;
            q[0x64] = 0;
            byte hit = ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, int, int, int, int, int, int, byte>)fn)
                       (col, (IntPtr)q, 0, 0x20, -1, 1, 0, -1);
            if (hit == 0) return false;
            float hy = f[7];                 // +0x1c: the hit point's y
            if (!float.IsFinite(hy) || MathF.Abs(hy - y) > 2000f) return false;
            gy = hy;
            if (_rayLog++ < 2) Win32.Log($"p2: ground under the remote body at {x:0},{y:0},{z:0} is y {hy:0}");
            return true;
        }
        catch { return false; }
    }

    static void SaveBlobs()
    {
        try
        {
            LoadBlobs();      // keep what the other copy learned
            File.WriteAllLines(BlobPath, _blobByPrim.Select(kv => $"{kv.Key}|{kv.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)}"));
        }
        catch { }
    }

    static void LoadBlobs()
    {
        try
        {
            if (!File.Exists(BlobPath)) return;
            foreach (var line in File.ReadAllLines(BlobPath))
            {
                var p = line.Split('|');
                if (p.Length == 2 && uint.TryParse(p[0], out var prim)
                    && float.TryParse(p[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var r)
                    && !_blobByPrim.ContainsKey(prim))
                    _blobByPrim[prim] = r;
            }
        }
        catch { }
    }

    static long _lastFrameAt, _nextFallbackStep;
    static int _missedWraps, _parentFixes;

    /// <summary>
    /// Advance every body's animation by one engine step.
    /// </summary>
    /// <remarks>
    /// ⚠ ONE CALL PER PRESENTED FRAME. This is the whole of the animation's speed: the engine
    /// advances the body by one step per call, so calling it per EndScene runs the body fast and
    /// rate-limiting it runs the body slow.
    /// <para>
    /// ⚠ AND IT IS CALLED FROM THE DRAWING PATH, SO IT CAN BE STARVED. A windowed copy whose
    /// render target never matches presents no frame as far as the overlay can tell, and a body
    /// that is never advanced is frozen. So <see cref="Tick"/> falls back to a clock when no frame
    /// has arrived for a while: slower than the real thing, and far better than frozen.
    /// </para>
    /// </remarks>
    public static void Advance()
    {
        if (_shutdown) return;
        _lastFrameAt = Environment.TickCount64;
        Step();
    }

    /// <summary>
    /// The presented frame (render thread). Steps the bodies only when the player's step is NOT hooked.
    /// </summary>
    /// <remarks>
    /// ⚠ NOT FROM THE RENDER THREAD (2026-12-09): Step calls slot 160 on our bodies and rewrites their
    /// parent -- engine state the game thread is updating at the same moment. With the player's step
    /// hooked, OnPlayerStep already calls Advance once per game frame, on the right thread.
    /// </remarks>
    public static void OnPresent()
    {
        if (_stepHooked) return;
        Advance();
    }

    static void Step()
    {
        try
        {
            if (_shutdown) return;
            lock (_gate)
            {
                // ⚠ A BODY WITH A DRAW ENTRY MUST HAVE A PARENT -- the engine's rebuild after a
                // resolution change reads [m_pParent+0x3c] (0x476ced) for every entry, parked
                // bodies included.
                foreach (var c in _clones.Values.Concat(_parked))
                {
                    if (c.RoomParent == 0 || !BodyLive(c) || !Plausible(c.Geom)) continue;
                    if (U32(c.Geom + G_PARENT) != 0) continue;
                    W32(c.Geom + G_PARENT, c.RoomParent);
                    if (_parentFixes++ < 10)
                        Win32.Log($"p2: body 0x{(nint)c.Obj:x} had lost its parent -- put back 0x{c.RoomParent:x} "
                                  + "(the resolution-change crash at 0x476ced read through it)");
                }
            }
            lock (_gate)
                foreach (var c in _clones.Values)
                {
                    // ⚠ LIVENESS BEFORE EVERY VIRTUAL. Without this, quitting walks freed bodies
                    // and calls slot 160 on them, which is the freeze on quit.
                    if (!BodyLive(c)) continue;
                    var upd = Slot(c.Obj, SLOT_UPD_ANIM);
                    if (upd == IntPtr.Zero) continue;
                    // ⚠ NOT TWICE: in its own group the ENGINE steps the body every frame too, and our
                    // step on top played its animation at double speed (C02 20:5x)
                    // ⚠ UNLESS ITS DRAWN POSITION IS STALE (2026-11-23 08:44): the engine kept "stepping"
                    // the body without refreshing where it is drawn (fixed draw id, drawn 125-241 units
                    // off on both copies), and skipping ours left nothing to refresh it. Our step is what
                    // drove these bodies before the engine stepped them.
                    // (tried 2026-11-23: also stepping a stale body ourselves -- it only doubled its
                    // animation speed; the engine WAS stepping it, the drawn position still froze)
                    if (Environment.TickCount64 - c.EngineStepAt < 250) continue;
                    c.OurSteps++;
                    if (c.Entity != 0) W32(c.Obj + O_ENTITY, c.Entity);
                    _ourBodyStep = true;
                    try { ((delegate* unmanaged[Thiscall]<IntPtr, float, void>)upd)(c.Obj, -1.0f); }
                    finally { _ourBodyStep = false; }
                    if (c.Entity != 0) W32(c.Obj + O_ENTITY, 0);
                }
        }
        catch { }
    }

    // ── the tick ─────────────────────────────────────────────────────────────────────────────


    const long SETTLE_MS = 4000;

    /// <summary>
    /// Frames after a build during which the body is NOT driven to the peer's position.
    /// </summary>
    /// <remarks>
    /// ⚠ P2_NET_PLACE_WARM, and it exists because of an assert: "THE FIRST FRAMES BELONG TO THE
    /// LOCAL FOLLOW. A body built this same tick is still being wired up, and teleporting it across
    /// the level is what asserted." So for this many frames it is placed at the LOCAL player, and
    /// only then handed to the remote position — which is also why the first real placement snaps
    /// rather than easing in from where it was built.
    /// </remarks>
    /// ⚠ 45 -> 2 (2026-11-20, "a lil gap before they show"): since the warm-up is HIDDEN at
    /// PARK_Y, every new body already jumps ~100000 units on its first frame, across dozens of
    /// ninja changes, with no assert -- so the long window bought nothing but ~0.75 s of an
    /// invisible player. Two frames still keep the build's own tick off their position.
    const int PLACE_WARM = 2;

    /// <summary>
    /// Where a body waits when nobody is driving it.
    /// </summary>
    /// <remarks>
    /// ⚠ A VALID BASIS, FAR BELOW THE LEVEL — NOT "unplaced". "a body that is simply not placed
    /// asserts at 0x435131", so a clone that has been handed back is driven here every frame
    /// instead of being left alone.
    /// </remarks>
    const float PARK_Y = -100000f;

    /// <summary>
    /// The easing gain, and the frame time it is defined at.
    /// </summary>
    /// <remarks>
    /// ⚠ THE SOURCE IS STEPPED, SO THE BODY MUST BE EASED TOWARD IT. Snapshots arrive at the
    /// server's tick (20 Hz by default, and the session carries its own), and placing the body on
    /// the newest one every frame is what "very choppy" is. The gain is rescaled by the REAL frame
    /// time, so the motion is the same at 60fps as at 150.
    /// <para>
    /// Lower is smoother but leaves the body further behind while it moves; the JS note says for a
    /// server it wants to be as high as the incoming update rate allows.
    /// </para>
    /// <para>
    /// ⚠ AND A TELEPORT IS NEVER EASED ACROSS. Past SMOOTH_SNAP units of total change it is taken
    /// as a jump and the body is put there, or a respawn becomes a long glide through the level.
    /// </para>
    /// </remarks>
    const float SMOOTH_GAIN = 0.2f;
    const float SMOOTH_REF_MS = 6.5f;
    const float SMOOTH_SNAP = 300f;
    static IntPtr _lastPlayerBody;
    static long _playerSeenAt;

    /// <summary>
    /// Is the level really up and settled?
    /// </summary>
    /// <remarks>
    /// ⚠ BUILDING TOO EARLY IS A WASTED BODY AT BEST. This is the JS's p2LevelReady: the player
    /// object must exist, be the SAME one as last tick (a different pointer means a new level), have
    /// a transform holder (a null one is what the mover calls "still loading"), report a real
    /// position, and have done so for four seconds. The level builds its rooms and its draw lists in
    /// that window.
    /// </remarks>
    static bool LevelReady()
    {
        var pb = PlayerBody();
        if (pb == IntPtr.Zero) { _playerSeenAt = 0; return false; }
        if (pb != _lastPlayerBody) { _lastPlayerBody = pb; _playerSeenAt = 0; return false; }
        if (!MiniNinjas.Overlay.Console.GameApi.WorldPos(out var x, out var y, out var z))
        { _playerSeenAt = 0; return false; }
        if (x == 0 && y == 0 && z == 0) { _playerSeenAt = 0; return false; }
        if (_playerSeenAt == 0) { _playerSeenAt = Environment.TickCount64; return false; }
        return Environment.TickCount64 - _playerSeenAt > SETTLE_MS;
    }

    static long _nextTick, _toldNoAssigner;

    /// <summary>Bodies being built on the game thread, by player: not in _clones until whole.</summary>
    static readonly Dictionary<int, Clone> _building = [];

    /// <summary>
    /// Build <paramref name="c"/> for <paramref name="peer"/> on the GAME thread (the player's step), in one
    /// pass: build, bind, dynparent, live, draw + attach, the hidden first placement, and their items.
    /// </summary>
    /// <remarks>
    /// ⚠ NEVER ON THE RENDER THREAD (2026-12-09, C07): Tick runs inside EndScene, while the game thread
    /// runs its own frame -- object updates, room filing, the camera's collectors, the draw-entry builder
    /// -- at the same time. Built from there, our body sat half wired for a moment (ctl 0x40000000 with
    /// its temporary room record 239 in +0x5a, before LinkRoomsThroughGroup points it at its group), and
    /// the game thread's 0x431920 took pool geom #239 for its room owner: int3 0x42e779, then int3
    /// 0x45deec when the record changed under it (CrashGuard named our body in both). The same race is the
    /// 0x42e770 ECX=0 / 0x476ced crashes of the same day and the 2026-11-24 C07 join crash. C07 is where it
    /// shows: our group hangs under the player's own (moving) group there, which the game thread walks
    /// every frame; on C08 it hangs off the static main room. The engine builds its own objects on the
    /// game thread, and RunPendingRefits already does room and group calls from this same hook.
    /// </remarks>
    static void QueueBuild(Clone c, Peer peer)
    {
        c.BuildQueued = true;
        OnGameThread(() =>
        {
            bool built = false;
            try
            {
                lock (_gate)
                    if (!_building.TryGetValue(peer.Pid, out var p) || p != c) return;   // dropped meanwhile (left, teardown)
                if (_shutdown || _torn || !LevelReady()) { c.BuildQueued = false; return; }
                built = BuildNow(c, peer);
            }
            catch (Exception e) { Win32.Log("p2 build (game thread): " + e.Message); }
            bool orphan = false;
            lock (_gate)
            {
                bool still = _building.TryGetValue(peer.Pid, out var p) && p == c;
                if (built && still) { _building.Remove(peer.Pid); _clones[peer.Pid] = c; }
                else if (built) orphan = true;                // its player went while it was being built
                else c.BuildQueued = false;                   // the next frame tries again
            }
            if (orphan) Retire(c);
        });
    }

    /// <summary>The build pass itself (game thread). True once there is a body object, as before.</summary>
    static bool BuildNow(Clone c, Peer peer)
    {
        long now = Environment.TickCount64;
        if (!Build(c, peer.Prim, out var bwhy))
        {
            if (!c.Said) { c.Said = true; Win32.Log("p2: cannot build a body — " + bwhy); }
            return c.Obj != IntPtr.Zero;
        }
        c.Said = false;
        c.WornPrim = peer.Prim != 0 ? peer.Prim : U32(c.Geom + G_PRIM);
        c.WornVariant = U32(c.Obj + O_VARIANT);
        c.WornVarFlags = U32(c.Obj + O_ANIM_VAR_FLAGS);
        c.Warm = PLACE_WARM;        // see PLACE_WARM: the first frames are not theirs
        c.PlacedOnce = false;
        Bind(c);
        if (!DynParent(c)) Win32.Log("p2: no room-list index to borrow");
        if (!Live(c)) Win32.Log("p2: found no drawn geom to copy a control word from");
        if (!DrawAndAttach(c, out var dwhy))
            Win32.Log("p2: the body has no draw entry — " + dwhy);
        else
        {
            Win32.Log($"p2: player {peer.Pid} ({peer.Name}) has a body: 0x{(nint)c.Obj:x}, "
                      + $"draw={(Mem.Readable(c.Geom + G_DRAW, 2) ? *(ushort*)(c.Geom + G_DRAW) : 0)} (built on the game thread)");
            // ⚠ THE JS's ORDER: build, bind, dynparent, live, draw, attach, follow,
            // giveown -- ONE pass. Its log has giveown in the same millisecond as
            // "build: COMPLETE", and that is the run where the cloth and head tie show.
            // "follow" here is the hidden placement the JS gives an unplaced body.
            Place(c, 0f, PARK_Y, 0f, peer.Heading);
            c.GotItems = true;
            c.ItemsAt = now;
            c.ItemsGen = P2Items.FoundGen;
            SetItemSpawn(peer);
            int gn = P2Items.Give(c.Obj, c.WornPrim, peer.SwordBone);
            P2Items.SpawnSet = false;
            Win32.Log($"p2: player {peer.Pid} given {gn} item(s) of their own, in the build's pass");
        }
        return true;
    }

    /// <summary>
    /// The frame tick from the renderer (EndScene, RENDER thread): does nothing once the player's step is
    /// hooked -- the tick then runs from <see cref="OnPlayerStep"/>, on the game thread.
    /// </summary>
    /// <remarks>
    /// ⚠ NO RENDER-THREAD FALLBACK while the hook is in. A copy whose player is not being stepped (a
    /// cutscene) leaves the bodies where they are for that time, which is harmless; ticking them from
    /// here is the crash below. Logged once a level, so a body that "stops" can be told apart.
    /// </remarks>
    public static void Tick()
    {
        if (_stepHooked)
        {
            long now0 = Environment.TickCount64;
            if (_on && !_shutdown && MpClient.Running && _playerStepAt != 0 && now0 - _playerStepAt > 3000
                && now0 - _toldNoStep > 60000)
            {
                _toldNoStep = now0;
                Win32.Log("p2: the player has not been stepped for 3 s -- the bodies wait for it (they are "
                          + "only ever updated on the game thread)");
            }
            return;
        }
        TickCore();
    }

    static long _toldNoStep;

    /// <summary>
    /// One body per remote player: built if it has none, then animated and placed.
    /// </summary>
    /// <remarks>
    /// ⚠ ON THE GAME THREAD ONLY (2026-12-09, C07 "one game crashed after playing a while"): this ran from
    /// EndScene, on the render thread, while the game thread ran its own frame. Every Place is a SetMatPos,
    /// and a move files the geom in the engine's moved-objects list (0x45a8d0: set ctl 0x23000000, append,
    /// count++) -- which the game thread empties every frame (0x45a930: clear 0x20000000 on each, refile,
    /// count = 0). Two threads on one plain counter: our append landed on a count the game thread was
    /// zeroing, the list kept entries it had already processed (bit cleared), and the next frame's pass
    /// hit int3 0x45a963 on our body (it had just been taken back from parked and moved). The same goes
    /// for every read-modify-write of the body's ctl, the clip activations (slot 101) on a body the engine
    /// is stepping, the draw-entry grants and the item attaches. The player's step is where the build
    /// already runs (QueueBuild), so the whole tick goes there.
    /// </remarks>
    static void TickCore()
    {
        if (!_on || _shutdown || !MpClient.Running) return;
        var now = Environment.TickCount64;

        // ⚠ NO RATE GATE. The caller is the presented frame, and the animation is advanced by one
        // engine call per pass — so throttling this throttles the body's animation. There used to
        // be a 16 ms gate here and it was the slow motion.

        try
        {
            if (_torn)
            {
                // ⚠ AFTER A TEARDOWN, NOTHING UNTIL THE PLAYER IS A NEW ONE. A half-deleted scene
                // can still hand back the old player pointer, and building into it is the crash.
                var pbNow = PlayerBody();
                if (pbNow != IntPtr.Zero && pbNow == _tornPlayer) return;
                _torn = false;
            }
            if (!LevelReady()) return;                    // no level, or it is still settling
            LearnCollection();                            // model -> collection, as she changes ninja
            LearnJumpClip();                              // and what its jump looks like
            WalkClips();                                  // and key the clips nobody here has played
            P2Items.SampleSwordBone();                    // and where our sword really is (asked, not heard)
            P2Items.WatchCloth();                         // read-only: what the engine does to the cloth

            var peers = MpClient.Peers();
            lock (_gate)
                foreach (var pid in _clones.Keys.ToList())
                    if (!peers.Any(p => p.Pid == pid)) { Retire(_clones[pid]); _clones.Remove(pid); }
            lock (_gate)
                foreach (var pid in _building.Keys.ToList())
                    if (!peers.Any(p => p.Pid == pid)) _building.Remove(pid);   // the job sees it gone and builds nothing

            // ⚠ OUR OWN NINJA CHANGED (C01 22:50:41): every body here was built from, and still
            // borrows, the old ninja (game entity, light list, animation collection). The other
            // player's body was then never redrawn -- its draw entry froze at one spot (draw id 39)
            // while its position moved on -- and switching on was what broke the game. Rebuild them
            // from the new ninja, and never take back a body parked under the old one.
            if (Shipped && !KnownGoodLevel)
            {
                var myGeom = GeomOf(PlayerBody());
                uint myPrim = myGeom != IntPtr.Zero && Mem.Readable(myGeom + G_PRIM, 4) ? U32(myGeom + G_PRIM) : 0u;
                if (myPrim != 0)
                {
                    if (_myPrim != 0 && myPrim != _myPrim)
                    {
                        // ⚠ NOT A REBUILD (22:56): building new bodies on every one of our switches ran
                        // the engine's geom pool out (assert 0x42dab1) and built them before our new
                        // ninja was set up. The draw entry is dropped and re-granted instead -- the
                        // hat change's repair, which allocates nothing -- here and for parked bodies
                        // when they are taken back.
                        int n = 0;
                        lock (_gate)
                        {
                            // ⚠ DEBOUNCED (2026-11-23 07:50): a re-grant on each of several switches half a
                            // second apart left the body with an entry that was never filled (drawn at
                            // 0,0,0). One re-grant, 300 ms after the LAST switch.
                            long at = Environment.TickCount64 + 300;
                            // (not for grouped bodies: the frozen model after our switch was the same lost
                            // live-list entry -- see the draw-entry repair -- and re-granting made it worse)
                            foreach (var cc in _clones.Values) if (cc.Group == IntPtr.Zero) { cc.Regrant = true; cc.RegrantAt = at; n++; }
                            foreach (var pc in _parked) if (pc.Group == IntPtr.Zero) { pc.Regrant = true; pc.RegrantAt = at; }
                        }
                        Win32.Log($"p2: OUR ninja changed ({_myPrim} -> {myPrim}) -- {n} body(ies) get a fresh draw entry");
                        _ourSwitchAt = Environment.TickCount64;
                        try
                        {
                            _switchAnimName = _switchAnimName != IntPtr.Zero ? _switchAnimName : Mem.AllocAnsi("/KujiMagic/KujiKamiDisruptor");
                            _ourKujiHdr = ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, IntPtr>)Mem.Va(0x5295d0))(PlayerBody(), _switchAnimName);
                            Win32.Log($"p2 switchclips: our new ninja's KujiKamiDisruptor = 0x{(nint)_ourKujiHdr:x}");
                        }
                        catch { }
                    }
                    _myPrim = myPrim;
                }
            }

            foreach (var peer in peers)
            {
                if (!peer.HasPos) continue;
                if (peer.X == 0 && peer.Y == 0 && peer.Z == 0) continue;
                if (!float.IsFinite(peer.X) || !float.IsFinite(peer.Y) || !float.IsFinite(peer.Z)) continue;

                Clone? c, pend = null;
                lock (_gate)
                {
                    _clones.TryGetValue(peer.Pid, out c);
                    if (c is null) _building.TryGetValue(peer.Pid, out pend);
                }
                if (c is null && pend is null)
                {
                    c = TakeParked(peer.Prim);
                    // ⚠ A BODY MADE BECAUSE THEY SWITCHED counts segments from where the OLD body was,
                    // so their switch-in (sent right after the switch) plays and nothing older replays
                    bool fromSwitch;
                    uint segWas;
                    lock (_gate) fromSwitch = _segAtSwitch.Remove(peer.Pid, out segWas);
                    if (c is not null)
                    {
                        lock (_gate) _clones[peer.Pid] = c;
                        // ⚠ THEIR LAST ONE-SHOT IS NOT NEWS (2026-11-23): with the counter reset, a body
                        // taken back replayed whatever segment that player last did -- "the animation
                        // they play when they switch is the last one they did with that ninja".
                        c.SegSeqSeen = fromSwitch ? segWas : peer.SegSeq;
                        Win32.Log($"p2: player {peer.Pid} is model {peer.Prim} again -- took back its parked "
                                  + $"body 0x{(nint)c.Obj:x} (no build, no warm-up)");
                    }
                    else
                    {
                        pend = new Clone();
                        if (fromSwitch) pend.SegSeqSeen = segWas;
                        lock (_gate) _building[peer.Pid] = pend;
                    }
                }

                // ⚠ A NEW BODY IS BUILT ON THE GAME THREAD (see QueueBuild) and is not touched here
                // until it is whole -- it joins _clones only then.
                if (pend is not null)
                {
                    if (pend.BuildQueued) continue;
                    if (_renderer == IntPtr.Zero)
                    {
                        if (now - _toldNoAssigner > 10000)
                        {
                            _toldNoAssigner = now;
                            Win32.Log("p2: the draw assigner has not been seen yet — it runs while a "
                                      + "level loads, so a body cannot be granted a draw entry yet");
                        }
                        continue;
                    }
                    QueueBuild(pend, peer);
                    continue;
                }
                if (c is null || c.Obj == IntPtr.Zero) continue;

                // ⚠ AND IT MUST STILL BE THERE. A body freed under us (a level teardown, quitting)
                // is dropped rather than called into.
                if (!BodyLive(c))
                {
                    Win32.Log($"p2: player {peer.Pid}'s body is gone — dropping it");
                    P2Items.Forget(c.Obj);
                    lock (_gate) _clones.Remove(peer.Pid);
                    continue;
                }

                // ⚠ A CHANGED MODEL IS A REBUILD, NOT A WRITE. "the body must wear the model
                // before it is first drawn, which is the one thing that has reliably worked" — a
                // prim written to a geom already being drawn leaves the old mesh on the new
                // skeleton. So the body is retired and the next frame builds their ninja.
                if (peer.Prim != 0 && c.WornPrim != 0 && peer.Prim != c.WornPrim && c.Warm == 0)
                {
                    Win32.Log($"p2: player {peer.Pid} changed ninja ({c.WornPrim} -> {peer.Prim}) "
                              + "— rebuilding their body");
                    // the sparkle + smoke where they stand, as their own switch shows it
                    if (!NoSwitchFx) SwitchEffectAt(c.Obj);
                    lock (_gate) { _switchedAt[peer.Pid] = now; _segAtSwitch[peer.Pid] = c.SegSeqSeen; }
                    Retire(c);
                    lock (_gate) _clones.Remove(peer.Pid);
                    continue;
                }

                // ⚠ OUR NINJA CHANGED (C01 22:50:41): the body was never redrawn after it -- its draw
                // entry froze at one spot (fixed draw id) while its position moved on. Re-register it
                // with the renderer exactly as a hat change does.
                // ⚠ SELF-REPAIR: placed, but its draw entry never gets a position (0,0,0) for 1.5 s --
                // the renderer has it on the books and does not draw it. Re-register, at most every 3 s.
                // ⚠ DRAWN SOMEWHERE ELSE THAN PLACED (2026-11-23 08:24, C01): after a wall hit the body's
                // one-shot ended, nothing re-activated their (unchanged) clip, and the engine stopped
                // updating the drawn position -- the model stood at the wall for 34 s while its
                // shadow and dust walked on. First kick the animation (the next frame re-activates
                // their clip); if that does not free it, re-register with the renderer.
                // ⚠ THE DRAWN-POSITION FREEZE, FOUND (2026-11-23 13:53, hardware watchpoint): the frame's
                // draw-list builder 0x470430 writes an entry's transform (0x471ba0, the store at 0x471c04)
                // only while bit 0x1 of entry +0xc is CLEAR, then sets it; the renderer clears it again
                // per frame through the entry's vt slot 7 (0x471f60, and 0xde8e) -- over its own lists,
                // which our body's entry drops off when an effect is spawned nearby (a wall-hit spark).
                // The bit then stays set and the model is drawn where it was. Clear just that bit after
                // every frame: the builder still lists the entry either way, it only rewrites the spot.
                // ⚠ NOT BY CLEARING THAT BIT (14:00): it is also the "used this frame" mark -- cleared, the
                // renderer took the entry for unused and destroyed it while still in use (assert in the
                // ZRenderEntry destructor 0x472554), both copies. Instead do what the writer 0x471ba0 does:
                // the entry keeps TWO transform buffers (+0x10 and +0x40, 12 floats each: 3x3 then position,
                // index [0x8dad08]); copy the body's own transform (geom +0x00..+0x2c, world on these levels)
                // into BOTH, and set 0x100 ("changed"). Only while it is stale -- a healthy entry is left
                // alone. (Writing one buffer's position, 09:1x, gave two half-transparent models.)
                if (false && c.Warm == 0 && c.PlacedOnce && !Parked && Mem.Readable(c.Geom, 0x30))   // OFF: a workaround; the cause was the cross-thread assigner (see the repair)
                {
                    var fe = EntryOf(c.Geom);
                    if (fe != IntPtr.Zero && Mem.Readable(fe + 0x10, 0x60))
                    {
                        // ⚠ EVERY FRAME, NOT ONCE IT IS 20 UNITS OFF (14:1x): waiting for a gap made the model drift
                        // and snap -- the flicker after a wall hit. On a healthy frame the engine has written the
                        // same values, so this changes nothing; "changed" (0x100) only when something differed.
                        var gsrc = (float*)c.Geom;
                        bool changed = false;
                        for (int b = 0; b < 2; b++)
                        {
                            var bp = (float*)(fe + 0x10 + b * 0x30);
                            for (int k = 0; k < 12; k++)
                                if (bp[k] != gsrc[k]) { bp[k] = gsrc[k]; changed = true; }
                        }
                        if (changed)
                        {
                            *(ushort*)(fe + 0xc) |= 0x100;
                            if (c.EntryFixes++ < 3) Win32.Log($"p2: player {peer.Pid}'s draw entry is kept on the body's transform (both buffers, every frame)");
                        }
                    }
                }
                if (Shipped && !KnownGoodLevel && c.Warm == 0 && Mem.Readable(c.Geom + 0x54, 4)
                    && (U32(c.Geom + 0x54) & 0xffffff) == 0 && (U32(c.Geom + G_CTRL) & 0x1000000) != 0)
                    W32(c.Geom + G_CTRL, U32(c.Geom + G_CTRL) & ~0x1000000u);   // see OwnLightList
                if (!c.Regrant && c.Warm == 0 && c.PlacedOnce && !Parked && EntryPos(c.Geom, out var ex0, out _, out var ez0)
                    && Mem.Readable(c.Geom + G_POS, 12))
                {
                    var gp0 = (float*)(c.Geom + G_POS);
                    float off = MathF.Abs(ex0 - gp0[0]) + MathF.Abs(ez0 - gp0[2]);
                    // ⚠ THE DRAW ENTRY CARRIES THE MODEL'S WORLD TRANSFORM (a skinned draw has none of its
                    // own: rotation at +0x10, position at +0x34). After wall hits it went stale while the
                    // body's own transform stayed right (2026-11-23, five attempts at the cause). So: keep
                    // it right ourselves. Rotation only once the entry has been seen to EQUAL the geom's
                    // matrix while healthy; position always.
                    try
                    {
                        var ent = EntryOf(c.Geom);
                        if (ent != IntPtr.Zero)
                        {
                            var em = (float*)(ent + ENTRY_MAT);
                            var gm = (float*)c.Geom;
                            if (off < 5f && c.MatChecks < 40)
                            {
                                bool same = true;
                                for (int k = 0; k < 9; k++) if (MathF.Abs(em[k] - gm[k]) > 0.01f) same = false;
                                c.MatChecks++;
                                if (same) c.MatSame++;
                                if (c.MatChecks == 40) Win32.Log($"p2: the draw entry's rotation equals the body's matrix in {c.MatSame}/40 healthy frames");
                            }
                            if (off > 20f && WriteStaleEntry)   // OFF: it split the model in two and jittered (09:1x)
                            {
                                var ep = (float*)(ent + ENTRY_POS);
                                ep[0] = gp0[0]; ep[1] = gp0[1]; ep[2] = gp0[2];
                                if (c.MatChecks >= 40 && c.MatSame >= 36) for (int k = 0; k < 9; k++) em[k] = gm[k];
                                if (!c.SaidEntryFix) { c.SaidEntryFix = true; Win32.Log($"p2: player {peer.Pid}'s draw entry was {off:0} units stale -- writing the body's position into it (rotation too: {(c.MatChecks >= 40 && c.MatSame >= 36 ? "yes" : "no")})"); }
                            }
                        }
                    }
                    catch { }
                    if (off < 60f) { c.StuckSince = 0; c.Kicks = 0; if (c.HealthySince == 0) c.HealthySince = now; }
                    else { c.HealthySince = 0; if (c.StuckSince == 0) c.StuckSince = now; }
                    // (the entry watchpoint found the writer, 13:53; it must never be armed again on an entry WE
                    // write: our own write tripped it inside .NET code and the runtime failed fast, 14:04)
                    // ⚠ RE-HOOK IT (2026-11-23 13:4x): an effect spawned near it (even the game's OWN wall-hit
                    // sparks) drops our hand-built body out of what the renderer refreshes; the next spawn
                    // brings it back. Detach + re-attach it to its group (the engine's own calls), on the
                    // game thread, at most once a second.
                    // (re-hooking was tried 2026-11-23 13:49: it ran and changed nothing -- off)
                    if (false && c.Group != IntPtr.Zero && c.StuckSince != 0 && now - c.StuckSince > 300 && now - c.RelinkAt > 1000)
                    {
                        c.RelinkAt = now;
                        c.RelinkPending = true;
                    }
                    else if (now - c.StuckSince > 2000 && now - c.KickAt > 10000)
                    {
                        // ⚠ LOG ONLY (2026-11-23 08:41): an OFF-SCREEN body is not redrawn either, so this
                        // fired constantly and the re-registering made the body glitch. The real stuck
                        // was the weapon impact replay (0x675370), which is gone.
                        c.KickAt = now;
                        if (_kickLogs++ < 10) Win32.Log($"p2: player {peer.Pid}'s body has been drawn {off:0} units from where it is placed for 2 s (off-screen, or stuck)");
                    }
                }
                if (!c.Regrant && c.Warm == 0 && c.PlacedOnce && !Parked)
                {
                    bool blank = EntryBlank(c.Geom);
                    if (!blank) c.BlankSince = 0;
                    else if (c.BlankSince == 0) c.BlankSince = now;
                    else if (now - c.BlankSince > 1500 && now - c.RepairAt > 10000)
                    {
                        // log only, for the same reason (an undrawn off-screen body looks the same)
                        c.RepairAt = now; c.BlankSince = 0;
                        if (_kickLogs++ < 10) Win32.Log($"p2: player {peer.Pid}'s body has had no drawn position for 1.5 s (draw {(Mem.Readable(c.Geom + G_DRAW, 2) ? *(ushort*)(c.Geom + G_DRAW) : 0)}, ctl 0x{U32(c.Geom + G_CTRL):x}) -- off-screen, or not drawn");
                    }
                }
                if (c.Regrant && c.Warm == 0 && now >= c.RegrantAt)
                {
                    c.Regrant = false;
                    if (Mem.Readable(c.Geom + G_DRAW, 2)) *(ushort*)(c.Geom + G_DRAW) = 0;
                    uint rt = U32(c.Geom + G_CTRL);
                    if ((rt & CTRL_HAS_ENTRY) != 0) W32(c.Geom + G_CTRL, rt & ~CTRL_HAS_ENTRY);
                    c.SaidAttach = false;
                    DrawAndAttach(c, out _);
                    if (c.GotItems) P2Items.Reattach(c.Obj, "our ninja change");
                    Win32.Log($"p2: player {peer.Pid}'s body re-registered with the renderer after OUR ninja change (draw {(Mem.Readable(c.Geom + G_DRAW, 2) ? *(ushort*)(c.Geom + G_DRAW) : 0)})");
                }

                // ⚠ THE HAT IS A MODEL VARIANT. Writing it is not enough: the variant is read when
                // the draw entry's data is built, so the entry has to be dropped and re-granted or
                // nothing changes until something takes the body out of view and back.
                if (peer.Variant != 0 && peer.Variant != c.WornVariant && c.Warm == 0)
                {
                    c.WornVariant = peer.Variant;
                    c.WornVarFlags = peer.VarFlags;
                    W32(c.Obj + O_VARIANT, peer.Variant);
                    if (peer.VarFlags != 0) W32(c.Obj + O_ANIM_VAR_FLAGS, peer.VarFlags);
                    if (c.Group != IntPtr.Zero)
                    {
                        // grouped body: on the GAME thread, without the assigner (see the repair below)
                        c.DropEntryPending = true;
                    }
                    else
                    {
                    // drop it: the assigner hands back the EXISTING entry unless the id is cleared
                    if (Mem.Readable(c.Geom + G_DRAW, 2)) *(ushort*)(c.Geom + G_DRAW) = 0;
                    uint ct = U32(c.Geom + G_CTRL);
                    if ((ct & CTRL_HAS_ENTRY) != 0) W32(c.Geom + G_CTRL, ct & ~CTRL_HAS_ENTRY);
                    c.SaidAttach = false;
                    DrawAndAttach(c, out _);
                    }
                    // ⚠ THE RE-GRANT ORPHANED THE ITEMS. Without this the cloth and head tie are
                    // un-attached by the very change that makes the hat appear.
                    if (c.GotItems) P2Items.Reattach(c.Obj, "the variant change");
                    Win32.Log($"p2: player {peer.Pid} variant -> {peer.Variant}"
                              + (peer.Variant == 2 ? " (the hat-wearing variant)" : "")
                              + $", flags 0x{peer.VarFlags:x} — draw entry re-granted");
                }

                // ⚠ THE ENGINE REVOKES THE DRAW ENTRY. Re-granting it is a per-frame repair, not
                // a one-off, and only when it really is zero so nothing is registered twice.
                // ⚠ NOT FOR A GROUPED BODY (2026-11-23, the ROOT of the frozen model): this ran on the RENDER
                // thread (EndScene) and called the assigner, which appends to the renderer's live-entry list
                // (renderer+0x54cec/+0x54cf0) while the GAME thread's frame builder (0x470430) and the
                // per-frame keep-or-free pass (0x4711c0) change that same list. Two threads, no lock: an
                // entry could fall out of the list -- never reset again (vt slot 7), so its "updated" bit
                // stayed set and the model was drawn where it was. A wall hit spawns a burst of effect
                // entries, which is why hits set it off. The builder hands out an entry itself when it
                // finds a geom without one, on its own thread -- so a grouped body needs no repair at all.
                if (c.Group == IntPtr.Zero && Mem.Readable(c.Geom + G_DRAW, 2) && *(ushort*)(c.Geom + G_DRAW) == 0)
                {
                    DrawAndAttach(c, out _);
                    // the repair rebuilds the entry's draw data too, so the items go with it
                    if (c.GotItems) P2Items.Reattach(c.Obj, "a draw-entry repair");
                }

                // ⚠ THE WARM-UP. A body built moments ago is still being wired up and teleporting
                // it across the level asserts, so it is placed at the LOCAL player until the
                // window closes, and only then takes their position — the first time with a snap,
                // never easing in from where it was built.
                // ⚠ STEP FIRST, THEN PLACE. Slot 160 is UpdateAnimationsAndGroundLink and the
                // ground link snaps the body down, so placing first lets it be re-grounded every
                // frame — which is why a mirrored jump plays its clip and never leaves the ground.
                Animate(c, peer, now);

                bool placed;
                if (c.Warm > 0)
                {
                    c.Warm--;
                    // ⚠ HIDDEN, as the JS does it ("place(hidden)": a valid basis at y=-100000 for
                    // an owned body not yet placed). At the local player it flashed there on every
                    // ninja change before jumping to the real spot.
                    placed = Place(c, 0f, PARK_Y, 0f, peer.Heading);
                    c.ShadowOn = false;         // hidden: no shadow
                    c.HasSmooth = false;        // the ease starts when they take it over
                    if (c.Warm == 0)
                        Win32.Log($"p2: player {peer.Pid} settled — taking their position now");
                }
                else
                {
                    if (!c.PlacedOnce)
                    {
                        c.PlacedOnce = true;
                        c.HasSmooth = false;        // snap to them; never ease in from the build spot
                        // ⚠ A BODY THAT APPEARS BECAUSE THEY SWITCHED plays the new ninja's switch-in
                        bool switched;
                        lock (_gate) switched = _switchedAt.Remove(peer.Pid, out var swAt) && now - swAt < 3000;
                        // (their switch-in clip arrives as a SEGMENT now -- see OnPlayAnim; the body
                        // starts from the old body's segment count so exactly that one plays)
                        _ = switched;
                        Win32.Log($"p2: showing player {peer.Pid}'s body at their position "
                                  + $"({peer.X:0},{peer.Y:0},{peer.Z:0}) for the first time");
                    }
                    // ⚠ THEIR RENDER ENTRY WHEN THEY SEND IT, because the position in `p` is the
                    // navmesh node and does not move for root motion — a remote jump arrives
                    // flattened without this. Trusted only when it agrees with the navmesh
                    // position to within 600 units, since a stale entry reads as a wild position.
                    float tx = peer.X, ty = peer.Y, tz = peer.Z;
                    // ⚠ SHIPPED LEVELS (grouped body): the navmesh holder sits FAR from the drawn
                    // ninja on C01 (z pinned at 21584 vs ~21900 drawn, x 500+ off): the 600 gate
                    // flipped between the two -- "lags around". There the entry is trusted to 3000.
                    float gate = c.Group != IntPtr.Zero ? 3000f : 600f;
                    if (peer.HasEntry
                        && MathF.Abs(peer.EntryX - peer.X) < gate
                        && MathF.Abs(peer.EntryY - peer.Y) < gate
                        && MathF.Abs(peer.EntryZ - peer.Z) < gate)
                    {
                        tx = peer.EntryX; ty = peer.EntryY; tz = peer.EntryZ;
                    }
                    Smooth(c, tx, ty, tz, now);
                    // ⚠ THE PEER'S BASIS IS NOT APPLIED. The JS uses the render-entry 3x3 only
                    // for the LOCAL clone -- `p2FaceSrc === 'entry' && p2NetPid === null` -- and
                    // applying it to a peer-driven body made the body invisible while every status
                    // field still read perfectly (draw, placed, geomPos all fine). A peer is
                    // oriented from its heading, and the flip-on-hit is fixed in the heading.
                    // It is still sent and parsed, and reported below, so this is one flag away if
                    // it turns out to be sound.
                    // `p2 park`: the test switch -- the body put away under the level and left there
                    placed = Parked ? Place(c, 0f, PARK_Y, 0f, peer.Heading)
                                    : Place(c, c.SmX, c.SmY, c.SmZ, EaseYaw(c, peer.Heading));
                    // the blob shadow's point: under the drawn body, on THEIR ground (peer.Y is the
                    // navmesh height; SmY carries a jump) -- see AddBlobShadows
                    c.ShX = c.SmX; c.ShY = peer.Y; c.ShZ = c.SmZ; c.ShadowOn = placed;
                    if (peer.HasMat && !_saidMat)
                    {
                        _saidMat = true;
                        Win32.Log($"p2: their basis arrives as [{string.Join(", ", peer.Mat.Select(v => v.ToString("0.00")))}]"
                                  + " (received, not applied)");
                    }
                }
                // ⚠ AFTER THE WARM-UP, NOT DURING IT. A body still being wired up is exactly
                // what the duplicate-and-attach path must not be run against, and the items need
                // the body's attach table to exist.
                if (c.Warm == 0 && !c.GotItems)
                {
                    c.GotItems = true;      // one pass per body, pass or fail
                    c.ItemsAt = now;
                    c.ItemsGen = P2Items.FoundGen;
                    SetItemSpawn(peer);
                    int n = P2Items.Give(c.Obj, c.WornPrim, peer.SwordBone);
                    P2Items.SpawnSet = false;
                    Win32.Log($"p2: player {peer.Pid} given {n} item(s) of their own");
                }
                // ⚠ ITEMS FOUND LATER (2026-12-09): the memory search for an item this copy never captured
                // runs in the background now (it froze the game ~3 s per ninja switch on the game thread), so
                // a body can be given its items in a second pass. Give only adds what the body lacks.
                else if (c.Warm == 0 && c.GotItems && c.ItemsGen != P2Items.FoundGen)
                {
                    c.ItemsGen = P2Items.FoundGen;
                    SetItemSpawn(peer);
                    int n = P2Items.Give(c.Obj, c.WornPrim, peer.SwordBone);
                    P2Items.SpawnSet = false;
                    if (n > 0) Win32.Log($"p2: player {peer.Pid} given {n} more item(s) -- found by the background search");
                }

                // ⚠ AFTER A SETTLE. The JS gives the body "some life before touching it", then
                // 600 ms: the first frames after the give pass are still wiring the attach up and
                // moving the sword in that window fights it.
                // ⚠ THE MOMENT `wb` CHANGES, EVEN MID-ANIMATION. The engine re-attaches the
                // sword at the frame the hand reaches it -- part-way through the draw/sheathe
                // segment -- and from then on the sword rides the hand bone, which is what makes
                // it look like it MOVES. This used to wait for the segment to end ("not while a
                // segment owns the body"), and that wait was the teleport the author saw: the hand did the
                // whole motion empty and the sword jumped at the end. The segment and `wb` arrive
                // with the same latency, so applying `wb` on arrival keeps them in step.
                _lastPeerWb = peer.SwordBone;
                if (c.Warm == 0 && c.GotItems && peer.SwordBone != 0
                    && c.ItemsAt != 0 && now - c.ItemsAt > 600)
                    P2Items.SyncSword(c.Obj, peer.SwordBone);

                // and the instance word every frame, or the cloth and head tie never draw
                P2Items.CompareCloth();

                Status(c, peer.Pid, placed, now, peer.Speed);
                c.X = peer.X; c.Y = peer.Y; c.Z = peer.Z; c.Heading = peer.Heading;
            }

            // ⚠ THE FALLBACK. If the drawing path has not reported a frame recently, nothing is
            // advancing the bodies, so this does it on a clock. It is the difference between a
            // body that animates slowly and one that is frozen.
            if (now - _lastFrameAt > 250 && now >= _nextFallbackStep)
            {
                _nextFallbackStep = now + 16;
                Step();
                if (now - _toldFallback > 10000)
                {
                    _toldFallback = now;
                    Win32.Log("p2: the engine is not stepping the player — advancing the bodies on "
                              + "a clock instead (their animation will look slow)");
                }
            }
        }
        catch (Exception e) { Win32.Log("p2: " + Where(e)); }
    }

    static long _toldFallback;

    /// <summary>
    /// Ease the body toward where the snapshot says the player is.
    /// </summary>
    /// <remarks>
    /// ⚠ FRAMERATE-INDEPENDENT. The gain is defined at <see cref="SMOOTH_REF_MS"/> and raised to
    /// the real frame time, so a machine running at 150fps and one at 60 move the body the same
    /// way. A hitch is clamped to 100 ms so it cannot produce a wild gain.
    /// </remarks>
    /// <summary>
    /// Ease the body's facing toward the heading the snapshot carries.
    /// </summary>
    /// <remarks>
    /// ⚠ EASED, NOT APPLIED. "their heading arrives 20 times a second" and the body is drawn far
    /// oftener than that, so applying each one directly steps the facing however good the sender
    /// is. The gain is the JS's 0.35, and the delta is taken the short way round the circle or a
    /// turn past north spins the body the long way.
    /// </remarks>
    const float YAW_GAIN = 0.35f;

    static float EaseYaw(Clone c, float want)
    {
        if (!float.IsFinite(want)) return c.Yaw;
        if (!c.HasYaw) { c.Yaw = want; c.HasYaw = true; return c.Yaw; }
        float d = want - c.Yaw;
        while (d > MathF.PI) d -= MathF.PI * 2f;
        while (d < -MathF.PI) d += MathF.PI * 2f;
        c.Yaw += d * YAW_GAIN;
        return c.Yaw;
    }

    static void Smooth(Clone c, float tx, float ty, float tz, long now)
    {
        if (SMOOTH_GAIN <= 0f || !c.HasSmooth)
        {
            c.SmX = tx; c.SmY = ty; c.SmZ = tz;
            c.HasSmooth = true;
            c.SmAt = now;
            return;
        }

        float dt = c.SmAt != 0 ? now - c.SmAt : SMOOTH_REF_MS;
        c.SmAt = now;
        if (!(dt > 1f)) dt = 1f;
        if (dt > 100f) dt = 100f;

        // ⚠ A TELEPORT IS PUT THERE, NOT GLIDED TO. Total change, as the JS measures it.
        float moved = MathF.Abs(tx - c.SmX) + MathF.Abs(ty - c.SmY) + MathF.Abs(tz - c.SmZ);
        if (moved > SMOOTH_SNAP)
        {
            c.SmX = tx; c.SmY = ty; c.SmZ = tz;
            c.Snaps++;
            return;
        }

        float g = 1f - MathF.Pow(1f - SMOOTH_GAIN, dt / SMOOTH_REF_MS);
        c.SmX += (tx - c.SmX) * g;
        c.SmY += (ty - c.SmY) * g;
        c.SmZ += (tz - c.SmZ) * g;
    }

    static long _clipHit, _clipMiss, _clipKept, _jumpPlayed, _segPlayed, _segMiss;
    static uint _lastPeerWb;
    static int _segLogged;
    static bool _saidNoJump;
    static bool _saidMat;

    static long _nextStatus;

    /// <summary>
    /// What the body actually is, every couple of seconds.
    /// </summary>
    /// <remarks>
    /// ⚠ THE LOG IS THE ONLY WAY TO SEE THIS. "It is invisible" and "it is three rooms away" are
    /// the same report from outside the game, and the console cannot be typed into at the window
    /// size the server copies run at. geomPos is expected to read 0,0,0 for a skinned body -- the
    /// transform lives on the entity -- so the useful fields are draw, ctrl, entity and whether
    /// SetMatPos was found and called.
    /// </remarks>
    static int _kickLogs;
    static readonly bool WriteStaleEntry = false;
    static nint _watch0, _watch1;
    static volatile int _watchHits0, _watchHits1;

    /// <summary>DIAG: is the geom's entry in the renderer's LIVE list (+0x54cec count, +0x54cf0 entries), and its flags.</summary>
    static string LiveListState(IntPtr g)
    {
        try
        {
            var e = EntryOf(g);
            if (e == IntPtr.Zero) return "no entry";
            int n = *(int*)(_renderer + 0x54cec);
            bool found = false;
            if (n > 0 && n <= 0x8000)
                for (int i = 0; i < n; i++) if (*(uint*)(_renderer + 0x54cf0 + i * 4) == (uint)(nint)e) { found = true; break; }
            return $"live list {(found ? "HAS it" : "LACKS it")} ({n} live), entry flags 0x{*(ushort*)(e + 0xc):x}, use byte {*(byte*)(e + 7)}";
        }
        catch { return "?"; }
    }

    /// <summary>DIAG: every draw entry in the renderer's table whose back-pointer is this geom ("id@x,z ...").</summary>
    static string EntriesFor(IntPtr g)
    {
        try
        {
            if (_renderer == IntPtr.Zero || g == IntPtr.Zero) return "-";
            var sb = new System.Text.StringBuilder();
            int n = 0;
            ushort cur = Mem.Readable(g + G_DRAW, 2) ? *(ushort*)(g + G_DRAW) : (ushort)0;
            for (int id = 1; id < 4096; id++)
            {
                var slot = _renderer + ENTRY_TABLE + id * 4;
                if (!Mem.Readable(slot, 4)) break;
                var e = (IntPtr)(*(uint*)slot);
                if (!Plausible(e) || !Mem.Readable(e + ENTRY_GEOM, 4) || *(uint*)(e + ENTRY_GEOM) != (uint)(nint)g) continue;
                n++;
                var f = (float*)(e + ENTRY_POS);
                sb.Append($" {id}{(id == cur ? "*" : "")}@{f[0]:0},{f[2]:0}");
            }
            return $"{n}:{sb}";
        }
        catch { return "?"; }
    }

    /// <summary>Where the renderer draws a geom (its own draw entry), if it has one.</summary>
    static bool EntryPos(IntPtr g, out float x, out float y, out float z)
    {
        x = y = z = 0;
        try
        {
            if (g == IntPtr.Zero || !Mem.Readable(g + G_DRAW, 2)) return false;
            ushort id = *(ushort*)(g + G_DRAW);
            if (id == 0) return false;
            var slot = _renderer + ENTRY_TABLE + id * 4;
            var entry = Mem.Readable(slot, 4) ? (IntPtr)(*(uint*)slot) : IntPtr.Zero;
            if (!Plausible(entry) || !Mem.Readable(entry + ENTRY_POS, 12) || U32(entry + ENTRY_GEOM) != (uint)(nint)g) return false;
            var f = (float*)(entry + ENTRY_POS);
            if (f[0] == 0f && f[1] == 0f && f[2] == 0f) return false;     // blank: the other repair owns it
            x = f[0]; y = f[1]; z = f[2];
            return float.IsFinite(x) && float.IsFinite(z);
        }
        catch { return false; }
    }

    /// <summary>The geom's draw entry exists but carries no position (0,0,0) -- or it has none at all.</summary>
    static bool EntryBlank(IntPtr g)
    {
        try
        {
            if (g == IntPtr.Zero || !Mem.Readable(g + G_DRAW, 2)) return false;
            ushort id = *(ushort*)(g + G_DRAW);
            if (id == 0) return false;                      // being re-granted: the repair path owns it
            var slot = _renderer + ENTRY_TABLE + id * 4;
            var entry = Mem.Readable(slot, 4) ? (IntPtr)(*(uint*)slot) : IntPtr.Zero;
            if (!Plausible(entry) || !Mem.Readable(entry + ENTRY_POS, 12)) return false;
            if (U32(entry + ENTRY_GEOM) != (uint)(nint)g) return false;
            var f = (float*)(entry + ENTRY_POS);
            return f[0] == 0f && f[1] == 0f && f[2] == 0f;
        }
        catch { return false; }
    }

    /// <summary>Where the renderer has a geom: its draw entry's position.</summary>
    static string EntryPosOf(IntPtr g)
    {
        try
        {
            if (g == IntPtr.Zero || !Mem.Readable(g + G_DRAW, 2)) return "-";
            ushort id = *(ushort*)(g + G_DRAW);
            var slot = _renderer + ENTRY_TABLE + id * 4;
            var entry = id != 0 && Mem.Readable(slot, 4) ? (IntPtr)(*(uint*)slot) : IntPtr.Zero;
            if (!Plausible(entry) || !Mem.Readable(entry + ENTRY_POS, 12)) return $"(id {id}, no entry)";
            var f = (float*)(entry + ENTRY_POS);
            return $"{f[0]:0},{f[1]:0},{f[2]:0} (id {id}, entry geom 0x{U32(entry + ENTRY_GEOM):x}{(U32(entry + ENTRY_GEOM) == (uint)(nint)g ? " = it" : " NOT it")})";
        }
        catch { return "?"; }
    }

    /// <summary>
    /// Once a body has settled on a shipped level: our GROUP next to the player's group, and our
    /// BODY next to the player's geom, field by field -- the live state, not the build-time one.
    /// </summary>
    static void LateCompare(Clone c)
    {
        // DIAG (2026-11-23): 0x476810 collects a group's children into a CACHED item block unless the child's
        // owner class (owner vt+0x30, masked) matches the class at [0x98a840] (skipped) -- the player's model
        // is never collected, ours is (the stale duplicate). What do the classes read as?
        try
        {
            uint Cls(IntPtr o) => Plausible(o) && Mem.Readable(o, 4) ? ((delegate* unmanaged[Thiscall]<IntPtr, uint>)(IntPtr)U32((IntPtr)U32(o) + 0x30))(o) : 0u;
            var pbo = PlayerBody();
            uint pc = Cls(pbo), bc = Cls(c.Obj);
            uint g1 = U32(Mem.Va(0x98a840)), m1 = U32(Mem.Va(0x98a844));
            uint g2 = U32(Mem.Va(0x9937d8)), m2 = U32(Mem.Va(0x9937dc));
            uint g3 = U32(Mem.Va(0x98aa80)), m3 = U32(Mem.Va(0x98aa84));
            uint g4 = U32(Mem.Va(0x9c4430)), m4 = U32(Mem.Va(0x9c4434));
            string M(uint v) => $"{((v & m1) == g1 ? "SKIP" : "-")}/{((v & m2) == g2 ? "B" : "-")}/{((v & m3) == g3 ? "C" : "-")}/{((v & m4) == g4 ? "D" : "-")}";
            Win32.Log($"p2 class: player owner {Rtti.Name(U32(pbo))} id 0x{pc:x} [{M(pc)}]; body owner {Rtti.Name(U32(c.Obj))} id 0x{bc:x} [{M(bc)}]; "
                      + $"skip 0x{g1:x}&0x{m1:x}, B 0x{g2:x}&0x{m2:x}, C 0x{g3:x}&0x{m3:x}, D 0x{g4:x}&0x{m4:x}");
        }
        catch (Exception e) { Win32.Log("p2 class: " + e.Message); }
        try
        {
            var pg = GeomOf(PlayerBody());
            var pgrp = pg != IntPtr.Zero ? (IntPtr)U32(pg + G_PARENT) : IntPtr.Zero;
            var gg = GeomOf(c.Group);
            var sb = new System.Text.StringBuilder("p2 late compare (settled body)\n");
            foreach (var (lab, a, b) in (ReadOnlySpan<(string, IntPtr, IntPtr)>)[("group: player's | ours", pgrp, gg), ("geom: player | body", pg, c.Geom)])
            {
                if (!Plausible(a) || !Plausible(b) || !Mem.Readable(a, 0x70) || !Mem.Readable(b, 0x70)) continue;
                sb.Append($"  {lab}  (0x{(nint)a:x} | 0x{(nint)b:x})\n");
                for (int o = 0; o < 0x70; o += 4)
                {
                    uint x = U32(a + o), y = U32(b + o);
                    sb.Append($"   +0x{o:x2} 0x{x:x8} | 0x{y:x8}{(x != y ? "   <-" : "")}\n");
                }
            }
            // the rooms the player's group is in: moving-object containers?
            if (Plausible(pgrp))
            {
                var pr = RoomRecord(*(ushort*)(pgrp + G_DYNPARENT));
                if (pr != IntPtr.Zero)
                    for (int k = 0; k < Math.Min(6, (int)*(byte*)(pr + 0x18)); k++)
                    {
                        var r = (IntPtr)U32(pr + k * 4);
                        if (Plausible(r) && Mem.Readable(r + 0x69, 1))
                            sb.Append($"  player's room 0x{(nint)r:x}: {Rtti.Name(U32(r))}, moving-object container {*(byte*)(r + 0x69)}\n");
                    }
            }
            Win32.Log(sb.ToString());
        }
        catch (Exception e) { Win32.Log("p2 late compare: " + e.Message); }
    }

    static void Status(Clone c, int pid, bool placed, long now, float peerSpeed = 0f)
    {
        if (now < _nextStatus) return;
        _nextStatus = now + 2000;
        try
        {
            // ⚠ IS OUR OWN NINJA BEING DRAGGED? The author, C02 19:25: "one player makes both players move
            // on both screens, their position is not synced" -- one copy kept sending the same spot.
            // The game position (what is sent) next to where the renderer draws our ninja, and the
            // body: a drawn position that follows the BODY means the shared m_pGameEntity drags us.
            if (MiniNinjas.Overlay.Console.GameApi.WorldPos(out var mx, out var my, out var mz) && MyEntryPos(out var ex, out var ey, out var ez))
                Win32.Log($"p2 me: game position {mx:0},{my:0},{mz:0}  drawn at {ex:0},{ey:0},{ez:0}  "
                          + $"(the body is at {c.SmX:0},{c.SmY:0},{c.SmZ:0}; entity shared {(U32(c.Obj + O_ENTITY) == U32(PlayerBody() + O_ENTITY) ? "YES" : "no")}; "
                          + $"draw ids player {DrawOf(GeomOf(PlayerBody()))} body {DrawOf(c.Geom)})");
            if (c.Group != IntPtr.Zero && Shipped && !KnownGoodLevel)
            {
                // ⚠ LOOK, DO NOT JOIN (C01 22:16): with the bounds centre on the body the engine files the
                // group itself (room ...f08), and re-adding the player's room every 2 s put the group
                // in that room's moving-object list again and again -- both copies then asserted in
                // the list code (0x45e00a, CListUser, from the tree at 0x4cdec2) on a window switch.
                var rooms = JoinPlayerRooms(GeomOf(c.Group), false, join: false);
                if (rooms.Length > 0) Win32.Log($"p2 rooms (player {pid}): {rooms}");
                Win32.Log($"p2 drawn: player at {EntryPosOf(GeomOf(PlayerBody()))}, body at {EntryPosOf(c.Geom)} (want {c.SmX:0},{c.SmY:0},{c.SmZ:0})");
                {
                    // DIAG (2026-11-23 08:4x: the model stops following after a window switch)
                    int hits = 0;
                    if (_watch0 == (nint)c.Geom) { hits = _watchHits0; _watchHits0 = 0; }
                    else if (_watch1 == (nint)c.Geom) { hits = _watchHits1; _watchHits1 = 0; }
                    else if (_watch0 == 0 || (_watch1 != 0 && _watch0 != (nint)c.Geom && pid % 2 == 1)) { _watch0 = c.Geom; _watchHits0 = 0; }
                    else { _watch1 = c.Geom; _watchHits1 = 0; }
                    uint bctl = U32(c.Geom + G_CTRL);
                    Win32.Log($"p2 diag (player {pid}): renderer asked for its entry {hits}x, engine stepped it {c.EngineSteps}x, we stepped it {c.OurSteps}x in 2 s; "
                              + $"draw id {(Mem.Readable(c.Geom + G_DRAW, 2) ? *(ushort*)(c.Geom + G_DRAW) : 0)}, ctl 0x{bctl:x} (has entry {((bctl & CTRL_HAS_ENTRY) != 0 ? "yes" : "no")}), "
                              + $"drawn-vs-placed stuck {(c.StuckSince != 0 ? (now - c.StuckSince) + " ms" : "no")}; "
                              + $"light list (+0x54) body 0x{U32(c.Geom + 0x54):x} player 0x{U32(GeomOf(PlayerBody()) + 0x54):x}; "
                              + $"entries pointing at the body: {EntriesFor(c.Geom)}; {LiveListState(c.Geom)}");
                    c.EngineSteps = 0; c.OurSteps = 0;
                }
                if (c.Warm == 0 && ++c.LateTicks == 3) LateCompare(c);
            }
            ushort draw = Mem.Readable(c.Geom + G_DRAW, 2) ? *(ushort*)(c.Geom + G_DRAW) : (ushort)0;
            float gx = 0, gy = 0, gz = 0;
            if (Mem.Readable(c.Geom + G_POS, 12))
            {
                var p = (float*)(c.Geom + G_POS);
                gx = p[0]; gy = p[1]; gz = p[2];
            }
            Win32.Log($"p2 status: player {pid} body 0x{(nint)c.Obj:x} target={c.X:0},{c.Y:0},{c.Z:0} "
                      + $"geomPos={gx:0},{gy:0},{gz:0} draw={draw} ctrl=0x{U32(c.Geom + G_CTRL):x} "
                      + $"dynParent={(Mem.Readable(c.Geom + G_DYNPARENT, 2) ? *(ushort*)(c.Geom + G_DYNPARENT) : 0)} "
                      + $"entity=0x{U32(c.Obj + O_ENTITY):x} prim={U32(c.Geom + G_PRIM)} "
                      + $"setMatPos={(Slot(c.Obj, SLOT_SET_MAT_POS) != IntPtr.Zero ? "found" : "MISSING")}"
                      + $" placed={placed} clip=0x{(nint)c.HeldClip:x} clipsSeen={_clipSeen}"
                      + $" warm={c.Warm} smoothSnaps={c.Snaps} tickHz={MpClient.TickHz}"
                      + $" theirClips={_clipHit}/{_clipHit + _clipMiss} dir={_keyOf.Count}"
                      + $" kept={_clipKept} clipMs={c.ClipMs} speed={peerSpeed:0.0}"
                      + $" worn={c.WornPrim}/v{c.WornVariant} knownModels={_collByPrim.Count}"
                      + $" jumpClips={_jumpClip.Count} jumpsPlayed={_jumpPlayed}"
                      + $" walk={(_walkDone ? "done" : "running")}/{_walkProbes}"
                      + $" segs={_segPlayed}/{_segPlayed + _segMiss}"
                      + $" wb={_lastPeerWb}/{P2Items.BodySwordBone(c.Obj)}");
        }
        catch { }
    }

    /// <summary>Take a body out of the draw list when its player has gone.</summary>
    static void Retire(Clone c)
    {
        try
        {
            if (c.Geom == IntPtr.Zero || c.Obj == IntPtr.Zero) return;
            // ⚠ PARKED, NOT LEFT UNPLACED. "a body that is simply not placed asserts at
            // 0x435131", so it is driven to a valid basis far below the level and keeps its
            // draw entry — it is then already built and already warm if someone takes it.
            // ⚠ THE DUPLICATES ARE NOT REMADE. Re-duplicating on every ninja change exhausts the
            // engine's pool — "after a handful, p2 build and slot 78/79 both began asserting" —
            // so they are kept and re-attached to the next body instead.
            P2Items.Release(c.Obj);
            Place(c, 0f, PARK_Y, 0f, 0f);
            lock (_gate) _parked.Add(c);              // the teardown still has to retire it
            Win32.Log($"p2: parked the body at 0x{(nint)c.Obj:x} below the level — its player left");
        }
        catch { }
    }

    static readonly List<Clone> _parked = [];
    static uint _myPrim;
    static long _ourSwitchAt;
    static IntPtr _ourKujiHdr;                // our own ninja's model, to notice OUR switches

    /// <summary>
    /// A parked body already wearing <paramref name="prim"/>, made ready to drive again; or null.
    /// </summary>
    /// <remarks>
    /// ⚠ THE GEOM POOL IS FINITE AND A PARKED BODY IS NEVER FREED. Building a new body on every
    /// ninja change ran it dry after ~50 changes (int3 at 0x42dab1, the allocator's null check).
    /// Reusing one body per model bounds it, and its items are still attached to it.
    /// </remarks>
    static Clone? TakeParked(uint prim)
    {
        if (prim == 0) return null;
        Clone? c = null;
        lock (_gate)
        {
            for (int i = 0; i < _parked.Count; i++)
            {
                if (_parked[i].WornPrim != prim || !BodyLive(_parked[i])) continue;
                c = _parked[i];
                _parked.RemoveAt(i);
                break;
            }
        }
        if (c is null) return null;
        // what was about the last player it showed: none of it carries over
        c.Warm = 0;
        c.PlacedOnce = false;
        c.HasSmooth = false;
        c.HasYaw = false;
        c.HeldClip = IntPtr.Zero;
        c.ClipMs = c.ClipAt = 0;
        c.IdleRetries = 0;
        c.FrameWas = 0;
        c.ClipIsSegment = false;
        c.SegSeqSeen = c.SegKeyLast = c.SegHoldKey = 0;
        c.SegAt = c.SegBusyUntil = c.SegHoldUntil = 0;
        c.FrameMovedAt = 0; c.SawFrame = c.SaidHold = false;
        c.ShadowOn = false;
        c.SaidAttach = false;
        P2Items.Reclaim(c.Obj);
        c.GotItems = true;                  // it still carries its own
        c.ItemsAt = Environment.TickCount64;
        return c;
    }
    const uint FN_SCENE_TEARDOWN = 0x454500;
    static bool _torn;
    static IntPtr _tornPlayer;

    /// <summary>
    /// The engine is about to delete the scene (quit, or a level change): retire every body first.
    /// </summary>
    /// <remarks>
    /// ⚠ 0x454500 is a ZEngineDataBase virtual (one vtable reference, no direct calls) whose first
    /// act is <c>if ([this+0x98]) delete it</c> -- +0x98 is the MAIN ROOM our bodies are attached
    /// to. Both copies died inside it on quit at 18:06 (double free 0x437e56 / read of a freed
    /// member 0x476ced), with bodies and their item duplicates still registered. At its ENTRY the
    /// level is whole, so this does what the JS's p2RetireClone does -- out of the draw path
    /// (+0x58 = 0, clear 0x1000) -- for live AND parked bodies, detaches their items, and drops
    /// every pointer. Nothing is rebuilt until the player body changes or goes away.
    /// </remarks>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnSceneTeardown(Regs* r)
    {
        try
        {
            // the samurai about to be freed: no actor pointer of theirs may outlive the scene
            SamuraiOrders.OnSceneTeardown();
            List<Clone> all;
            lock (_gate) { all = [.. _clones.Values, .. _parked]; }
            // FIRST, while every room is whole: none of our moving objects may be left in a room's filed-geom set
            var ours = new List<IntPtr>();
            foreach (var c in all) { ours.Add(c.Geom); ours.Add(GeomOf(c.Group)); }
            ours.AddRange(P2Items.AllGeoms());
            UnfileFromRoomSets(ours);
            P2Items.ForgetClothData();       // the cloth data blocks we allocated must not be freed by the game
            int items = P2Items.DetachAll(VT_ZLNKOBJ);
            int bodies = 0;
            foreach (var c in all)
            {
                try
                {
                    if (!BodyLive(c) || !Plausible(c.Geom)) continue;
                    if (Mem.Readable(c.Geom + G_DRAW, 2)) *(ushort*)(c.Geom + G_DRAW) = 0;
                    uint ctl = U32(c.Geom + G_CTRL);
                    if ((ctl & CTRL_HAS_ENTRY) != 0) W32(c.Geom + G_CTRL, ctl & ~CTRL_HAS_ENTRY);
                    // ⚠ AND ITS ANIMATION COLLECTION: the level's collection is freed before our
                    // body, and deleting the body then checked that dead handle (0x529960 ->
                    // 0x450a90 int3, under the teardown 0x454512) -- the quit / level-change freeze
                    // (C02 19:57, custom 19:56). An empty +0x88 is skipped (the `je` at 0x529a23).
                    W32(c.Obj + O_ANIM_COLL, 0);
                    bodies++;
                }
                catch { }
            }
            _torn = true;
            _tornPlayer = PlayerBody();
            lock (_gate) _parked.Clear();
            LevelChanged();
            _lastPlayerBody = IntPtr.Zero; _playerSeenAt = 0;
            if (all.Count > 0 || items > 0)
                Win32.Log($"p2: the scene is being deleted -- retired {bodies} body(ies) and detached "
                          + $"{items} item(s) first");
        }
        catch { }
    }

    const uint ROOM_TABLE_COUNT = 0x993430, ROOM_TABLE = 0x993434;   // every ZROOM registers here (ctor 0x50bfa0), at most 0x80
    const int SLOT_ROOM_UNFILE = 131;                                  // ZROOM vt+0x20c = 0x50bb00: take a geom out of [room+0x10c]
    const uint FN_ROOM_UNFILE = 0x50bb00;

    /// <summary>
    /// Take each of OUR moving objects (ctl 0x40000000) out of every room's filed-geom set [room+0x10c],
    /// the engine's own way: ZROOM slot 131 (0x50bb00), a plain "remove if there". At the scene teardown's
    /// entry, while every room is whole.
    /// </summary>
    /// <remarks>
    /// ⚠ THE C12 LEVEL-CHANGE CRASH (2026-12-08 23:06 and an earlier 23:20, both copies, int3 at 0x43042d).
    /// A room's teardown (0x50c160 -> 0x50bb50) unfiles every geom in its [+0x10c] set through 0x430420,
    /// which int3s on a moving object -- a proxy's +0x5a is its dynamic parent, not a room record, so the
    /// engine never files one there. OUR body is: OwnRoomRecord files it into its build room with
    /// 0x40000000 cleared across 0x430340 (that is what puts it in the set), and LinkRoomsThroughGroup then
    /// makes its +0x5a the GROUP's pool index -- so nothing ever takes it out again. The build room is
    /// deleted at the level change: on C12 Snow Canyon that is the room with the body in it (C07 happened
    /// not to be). Removing it from the set is all the room's own walk would have done before the int3.
    /// </remarks>
    static int UnfileFromRoomSets(List<IntPtr> geoms)
    {
        int n = 0;
        try
        {
            var proxies = geoms.Where(g => Plausible(g) && Mem.Readable(g + G_CTRL, 4) && (U32(g + G_CTRL) & 0x40000000) != 0)
                               .Distinct().ToList();
            var cntAt = Mem.Va(ROOM_TABLE_COUNT);
            int count = proxies.Count > 0 && Mem.Readable(cntAt, 4) ? *(int*)cntAt : 0;
            if (count <= 0 || count > 0x80) return 0;
            var unfile = Mem.Va(FN_ROOM_UNFILE);
            for (int i = 0; i < count; i++)
            {
                try
                {
                    var room = (IntPtr)U32(Mem.Va(ROOM_TABLE) + i * 4);
                    if (Slot(room, SLOT_ROOM_UNFILE) != unfile || !Mem.Readable(room + 0x10c, 4)) continue;   // a ZROOM (or kin)
                    var set = (IntPtr)U32(room + 0x10c);
                    if (!Plausible(set) || !Mem.Readable(set, 4)) continue;
                    var has = (IntPtr)U32((IntPtr)U32(set) + 0x2c);                                          // the set's "contains"
                    if (!Plausible(has)) continue;
                    foreach (var g in proxies)
                    {
                        if (((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, byte>)has)(set, g) == 0) continue;
                        ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, void>)unfile)(room, g);
                        n++;
                        Win32.Log($"p2: teardown -- our moving geom 0x{(nint)g:x} was filed in room 0x{(nint)room:x}'s geom set (its delete would int3 at 0x43042d) -- taken out");
                    }
                }
                catch { }
            }
        }
        catch (Exception e) { Win32.Log("p2: teardown room sweep: " + e.Message); }
        return n;
    }

    /// <summary>A new level: every pointer we held belonged to the old one.</summary>
    public static void LevelChanged()
    {
        lock (_gate) { _clones.Clear(); _building.Clear(); _keyOf.Clear(); _byLen.Clear(); }
        _playerClip = IntPtr.Zero;
        _blendAt = 0; _startedClip = IntPtr.Zero;      // the started-clip fallback re-decides per level
        _anchorKey = 0; _anchorAddr = IntPtr.Zero; _anchorOff = uint.MaxValue;
        _jumpClip.Clear();
        ResetWalk();
        P2Items.LevelChanged();
    }

    public static string Describe()
    {
        int n;
        lock (_gate) n = _clones.Count;
        return $"p2: assigner seen {_assignerSeen}x (renderer "
             + (_renderer != IntPtr.Zero ? $"0x{(nint)_renderer:x}" : "NOT captured")
             + $"), player clips seen {_clipSeen}x, {n} body(ies)";
    }

    static string Where(Exception e)
    {
        var at = (e.StackTrace ?? "").Split('\n');
        return e.GetType().Name + ": " + e.Message + (at.Length > 0 ? "  " + at[0].Trim() : "");
    }
}
