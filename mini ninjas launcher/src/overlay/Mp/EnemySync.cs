using System.Text;
using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay.Mp;

/// <summary>
/// ONE copy runs the samurai: the HOST (the lowest player number in the session). Every other copy
/// shows the host's samurai -- where they are, which way they face, which animation they play.
/// </summary>
/// <remarks>
/// The author chose this (2026-11-22): "One host runs all AI". Step 1 of three: (1) the samurai look the
/// same for everyone, (2) hits from the other copies reach the host (EnemyHp already does that
/// through the samurai script's own damage handler), (3) the host's samurai can TARGET a remote
/// player, split evenly between the players in range.
/// <para>
/// HOST: ~10 Hz "es" {lvl, e:[id, prim, x, y, z, fx, fz, clipKey, frame, rate, ...]} -- the actor's
/// cached position (ZFFActor +0x458), its geom's forward row (+0x18/+0x20 of the 3x3 at geom +0),
/// and the clip/frame its last SetBoneFrameBlend (0x525400) was given. The server relays it.
/// </para>
/// <para>
/// OTHER COPIES: the samurai's script is QUIETED (the MpBodies recipe: can-attack +0x13c off, the
/// perception switches 0x8c..0xcc and both sight ranges zero) so it never fights here on its own;
/// it WALKS to the host's spot through its own MoveToPosition (slot 338, own locomotion), and is
/// SNAPPED (MoveToMatPos, slot 144) when far off; and at its blend call the clip and frame are
/// REPLACED by the host's, resolved by content key through a samurai clip directory (keys from
/// every samurai clip this copy sees, plus a walk of the array around the first one).
/// </para>
/// </remarks>
internal static unsafe class EnemySync
{
    const uint VT_ZFFACTOR = 0x78adf4, FN_SCRIPT_DAMAGE = 0x6e0cf0, FN_CALC_CEN_SIZE = 0x50cf10;
    const int ACTOR_POS = 0x458, GEOM = 4;
    const int SLOT_MOVE_TO_POSITION = 338, SLOT_MOVE_TO_MAT_POS = 144, SLOT_SCRIPT_DAMAGE = 38;
    const int SCRIPT_CAN_ATTACK = 0x13c, MODS_FROM = 0x8c, MODS_TO = 0xcc, MODS_SIGHT_A = 0x98, MODS_SIGHT_B = 0xa0;
    const float SNAP_GAP = 350f, WALK_GAP = 35f;
    const long HOST_STALE_MS = 1500, SEND_MS = 100, INTERP_DELAY_MS = 100;

    const bool Enabled = false;

    static bool Plausible(IntPtr p) => (nint)p > 0x10000 && (nint)p < 0x7ff00000;

    // ── what each actor last played (both roles) ────────────────────────────────────────────
    sealed class Played { public IntPtr Clip; public float Frame; }
    static readonly Dictionary<IntPtr, Played> _played = [];

    // ── the samurai clip directory ──────────────────────────────────────────────────────────
    static readonly Dictionary<uint, IntPtr> _clipOf = [];
    static IntPtr _walkSeed, _walkLo, _walkHi;
    static int _walkMissLo, _walkMissHi, _walkProbes;
    static bool _walkDone;

    // ── the host's picture, on the other copies ─────────────────────────────────────────────
    struct HostRow
    {
        public uint Prim; public float X, Y, Z, Fx, Fz; public uint Key; public float Frame, Rate; public long At;
        public bool HasPrev; public float PX, PY, PZ, PH; public long PAt;
    }

    const int ANIMAL_SCRIPT = 0x744;    // ZFFActor m_pAnimalScript: set once a samurai is freed into an animal
    internal static bool IsAnimal(IntPtr a) => Mem.Readable(a + ANIMAL_SCRIPT, 4) && *(uint*)(a + ANIMAL_SCRIPT) != 0;

    static bool Sane(float v) => float.IsFinite(v) && MathF.Abs(v) < 500000f;
    static readonly object _gate = new();
    static readonly Dictionary<uint, HostRow> _host = [];
    static int _hostLvl = int.MinValue;

    sealed class Mirror
    {
        public IntPtr Clip; public float Frame, Rate; public ushort Frames; public long At; public bool Quieted; public long SnapAt;
        public IntPtr Script; public byte[]? Saved; public byte SavedAttack;
    }

    /// <summary>Stop showing someone else's samurai: give it back its own AI exactly as it was.</summary>
    static void Unmirror(IntPtr a, string? why)
    {
        if (!_mirror.Remove(a, out var m)) return;
        try
        {
            if (m.Saved != null && m.Script != IntPtr.Zero && EnemyHp.ScriptOfPublic(a) == m.Script
                && Mem.Readable(m.Script + MODS_FROM, SCRIPT_CAN_ATTACK + 1 - MODS_FROM))
            {
                for (int o = MODS_FROM; o < MODS_TO; o++) *(byte*)(m.Script + o) = m.Saved[o - MODS_FROM];
                *(byte*)(m.Script + SCRIPT_CAN_ATTACK) = m.SavedAttack;
            }
            if (why != null && _handLogs++ < 10) Win32.Log($"enemy sync: samurai 0x{(nint)a:x} runs its own AI here again -- {why}");
        }
        catch { }
    }
    static int _handLogs;
    static readonly Dictionary<IntPtr, Mirror> _mirror = [];

    static long _nextSend;
    static int _lvl = int.MinValue;
    static int _snaps, _walks, _clipHits, _clipMiss, _sentRows, _logs;

    /// <summary>A body's blend call (0x525400): note what samurai play, and on a mirror, replace it.</summary>
    public static void OnBlend(Regs* r, IntPtr self)
    {
        try
        {
            if (!Plausible(self) || *(uint*)self != VT_ZFFACTOR) return;
            var clipAt = CtxHook.Arg(r, 1);
            var clip = *(IntPtr*)clipAt;
            float frame = *(float*)CtxHook.Arg(r, 2);

            // the server's samurai brain: this samurai is shown as its authority copy plays it
            if (_shown.TryGetValue(self, out var sh) && sh.Clip != IntPtr.Zero
                && Environment.TickCount64 - sh.At < HOST_STALE_MS)
            {
                // 110 ms behind, as the samurai's position is (SamuraiOrders.PlaceFrame)
                float f = sh.Frame + ((Environment.TickCount64 - sh.At) / 1000f - 0.11f) * sh.Rate;
                if (sh.Frames > 1) { f %= sh.Frames; if (f < 0) f += sh.Frames; }
                if (!float.IsFinite(f) || f < 0) f = 0;
                *(IntPtr*)clipAt = sh.Clip;
                *(float*)CtxHook.Arg(r, 2) = f;
                _shownBlends++;
                return;
            }

            if (_mirror.TryGetValue(self, out var m) && m.Clip != IntPtr.Zero
                && Environment.TickCount64 - m.At < HOST_STALE_MS)
            {
                // the host's clip, its frame carried forward by the time since it was sent
                float f = m.Frame + (Environment.TickCount64 - m.At) / 1000f * m.Rate;
                if (m.Frames > 1) f %= m.Frames;
                *(IntPtr*)clipAt = m.Clip;
                *(float*)CtxHook.Arg(r, 2) = f;
                return;
            }

            if (!_played.TryGetValue(self, out var p)) _played[self] = p = new Played();
            p.Clip = clip; p.Frame = frame;
            if (P2Body.IsClipPublic(clip))
            {
                uint k = P2Body.ClipKeyPublic(clip);
                if (k != 0) _clipOf.TryAdd(k, clip);
                if (_walkSeed == IntPtr.Zero) _walkSeed = _walkLo = _walkHi = clip;
            }
        }
        catch { }
    }

    // ── the server's samurai brain (SamuraiOrders): show an authority copy's clip ─────────────
    sealed class Shown
    {
        public IntPtr Clip; public ushort Frames; public float Frame, Rate; public long At;
        public long SampleAt, PendingAt; public float SampleFrame; public uint Key, PendingKey;
    }
    static readonly Dictionary<IntPtr, Shown> _shown = [];
    static int _shownBlends, _shownMiss;

    /// <summary>What this samurai's last blend played here: its clip's content key, frame and rate.</summary>
    public static bool PlayedOf(IntPtr a, out uint key, out float frame, out float rate)
    {
        key = 0; frame = 0; rate = 0;
        if (!_played.TryGetValue(a, out var p) || !P2Body.IsClipPublic(p.Clip)) return false;
        key = P2Body.ClipKeyPublic(p.Clip);
        frame = p.Frame;
        rate = *(ushort*)(p.Clip + P2Body.ClipRateOff);
        if (!float.IsFinite(frame) || !float.IsFinite(rate)) { key = 0; return false; }
        return key != 0;
    }

    /// <summary>
    /// Play the authority's clip on this samurai, at its frame, carried on between its samples.
    /// </summary>
    /// <remarks>
    /// ⚠ EASED, NOT SNAPPED (the author 2026-11-24: "their animation is going fast or jittering"): the first
    /// version set the frame to each sample's, ten times a second, and carried it on at the clip
    /// header's rate. Whenever the real playback rate differed from the header's (the game scales
    /// it), every sample jumped the pose back or forward. Now: the rate is MEASURED from consecutive
    /// samples of the same clip, and the shown frame is pulled a third of the way to each sample.
    /// A new clip is taken only once two samples in a row agree on it (a samurai's blends can
    /// alternate between clips, and showing each one was a flicker).
    /// </remarks>
    public static void Show(IntPtr a, uint key, float frame, float rate, long at)
    {
        if (key == 0 || !_clipOf.TryGetValue(key, out var clip) || !P2Body.IsClipPublic(clip))
        {
            if (key != 0) _shownMiss++;
            _shown.Remove(a);
            return;
        }
        if (!float.IsFinite(frame) || frame < 0) frame = 0;
        if (!float.IsFinite(rate) || rate < 0) rate = 0;
        long now = Environment.TickCount64;
        if (!_shown.TryGetValue(a, out var sh)) _shown[a] = sh = new Shown();
        if (sh.SampleAt == at && sh.Key == key) return;                  // the same sample again
        ushort frames = *(ushort*)(clip + P2Body.ClipFramesOff);

        if (sh.Key == key && sh.Clip == clip && sh.SampleAt != 0)
        {
            sh.PendingKey = 0;
            float cur = sh.Frame + (now - sh.At) / 1000f * sh.Rate;
            float dt = (at - sh.SampleAt) / 1000f, df = frame - sh.SampleFrame;
            if (frames > 1 && df < -frames / 2f) df += frames;          // it looped
            if (dt > 0.03f && df >= 0)
            {
                float obs = df / dt;
                if (obs <= rate * 3f + 5f) sh.Rate = sh.Rate * 0.5f + obs * 0.5f;
            }
            float err = frame - cur;
            if (frames > 1)
            {
                err %= frames;
                if (err > frames / 2f) err -= frames;
                if (err < -frames / 2f) err += frames;
            }
            // far off (a restart of the clip, a long gap): take it; else ease a third of the way
            float next = MathF.Abs(err) > Math.Max(6f, sh.Rate * 0.5f) ? frame : cur + err * 0.35f;
            if (frames > 1) { next %= frames; if (next < 0) next += frames; }
            sh.Frame = next; sh.At = now;
        }
        else if (sh.Clip == IntPtr.Zero || (sh.PendingKey == key && sh.PendingAt != at) || now - sh.At > HOST_STALE_MS)
        {
            // a new clip, in two samples in a row (or nothing shown yet): start it where the authority is
            sh.Clip = clip; sh.Key = key; sh.Frames = frames; sh.PendingKey = 0;
            sh.Frame = frame; sh.Rate = rate; sh.At = now;
        }
        else
        {
            sh.PendingKey = key; sh.PendingAt = at;     // once more and it is taken; the current clip plays on
            return;
        }
        sh.SampleAt = at; sh.SampleFrame = frame;
    }

    /// <summary>A samurai clip header by its content key (the directory walked at level start).</summary>
    public static IntPtr ClipOf(uint key) => key != 0 && _clipOf.TryGetValue(key, out var c) && P2Body.IsClipPublic(c) ? c : IntPtr.Zero;

    /// <summary>This samurai plays its own clips again.</summary>
    public static void StopShow(IntPtr a) => _shown.Remove(a);

    public static string ShownStatus() => $"{_shown.Count} shown with their authority's clip (blends replaced {_shownBlends}, clips not found {_shownMiss}, clips known {_clipOf.Count})";

    /// <summary>On the player's engine step.</summary>
    public static void Tick()
    {
        try
        {
            int lvl = EnemyHp.LevelPublic;
            if (lvl != _lvl)
            {
                _lvl = lvl;
                _played.Clear(); _mirror.Clear(); _shown.Clear();
                lock (_gate) { _host.Clear(); _hostLvl = lvl; }
                return;
            }
            Walk();
            // ⚠ OFF: moving the game's own samurai from outside crashed three times on the engine's
            // position assert 0x5110bc (16:27, 17:41, 17:45). The author chose a SERVER-side samurai brain
            // instead; until it exists every copy runs its own samurai, and health stays shared.
            if (!Enabled || !MpClient.InSession) { Release(); return; }

            // ⚠ NO PLAYER IS THE HOST: the SERVER decides who owns each samurai (the author, 2026-11-22:
            // "the server should be the host"). The owner's copy runs its real AI and sends it;
            // every other copy shows it. Until the server has said, the lowest player number owns.
            SendOwned(lvl);
            Follow();
            SendNear(lvl);
        }
        catch { }
    }

    // ── host ────────────────────────────────────────────────────────────────────────────────

    static void SendOwned(int lvl)
    {
        long now = Environment.TickCount64;
        if (now < _nextSend) return;
        _nextSend = now + SEND_MS;
        var rows = new List<double>();
        int me = MpClient.Pid;
        foreach (var (a, id, prim) in EnemyHp.Known())
        {
            if (OwnerOf(id) != me) continue;
            // ⚠ A FREED ANIMAL IS THE SAME ACTOR (its animal script at +0x744), and it must be shared
            // too: only a dead actor that did NOT become an animal is left out
            if (EnemyHp.IsDeadPublic(a) && !IsAnimal(a)) continue;
            if (!Mem.Readable(a + ACTOR_POS, 12)) continue;
            var pos = (float*)(a + ACTOR_POS);
            var g = (IntPtr)(*(uint*)(a + GEOM));
            float fx = 0, fz = 1;
            if (Plausible(g) && Mem.Readable(g, 0x24)) { fx = ((float*)g)[6]; fz = ((float*)g)[8]; }
            uint key = 0; float frame = 0, rate = 0;
            if (_played.TryGetValue(a, out var p) && P2Body.IsClipPublic(p.Clip))
            {
                key = P2Body.ClipKeyPublic(p.Clip);
                frame = p.Frame;
                rate = *(ushort*)(p.Clip + P2Body.ClipRateOff);
            }
            // ⚠ NEVER A NaN OR A HUGE POSITION: snapped into the other copy it trips the engine's own
            // assert (0x5110bc: |pos| >= 1e6 or NaN) -- the crash of 16:27
            if (!Sane(pos[0]) || !Sane(pos[1]) || !Sane(pos[2])) continue;
            if (!float.IsFinite(fx) || !float.IsFinite(fz) || fx * fx + fz * fz < 1e-6f) { fx = 0; fz = 1; }
            if (!float.IsFinite(frame) || !float.IsFinite(rate)) { key = 0; frame = 0; rate = 0; }
            rows.AddRange([id, prim, pos[0], pos[1], pos[2], fx, fz, key, frame, rate]);
        }
        if (rows.Count == 0) return;
        _sentRows += rows.Count / 10;
        MpClient.SendEnemyState(lvl, rows);
    }

    // ── the other copies ────────────────────────────────────────────────────────────────────

    /// <summary>From the network thread: the host's latest rows.</summary>
    public static void FromHost(int lvl, int from, double[]? e)
    {
        if (e == null) return;
        long now = Environment.TickCount64;
        lock (_gate)
        {
            if (lvl != _hostLvl) return;
            for (int i = 0; i + 9 < e.Length; i += 10)
            {
                float x = (float)e[i + 2], y = (float)e[i + 3], z = (float)e[i + 4];
                float fx = (float)e[i + 5], fz = (float)e[i + 6];
                if (!Sane(x) || !Sane(y) || !Sane(z)) continue;
                if (!float.IsFinite(fx) || !float.IsFinite(fz) || fx * fx + fz * fz < 1e-6f) { fx = 0; fz = 1; }
                uint id = (uint)e[i];
                if (OwnerOfLocked(id) != from) continue;      // only the samurai's owner moves it
                var row = new HostRow
                {
                    Prim = (uint)e[i + 1], X = x, Y = y, Z = z, Fx = fx, Fz = fz, Key = (uint)e[i + 7],
                    Frame = float.IsFinite((float)e[i + 8]) ? (float)e[i + 8] : 0f,
                    Rate = float.IsFinite((float)e[i + 9]) ? (float)e[i + 9] : 0f, At = now,
                };
                if (_host.TryGetValue(id, out var was) && now - was.At < 1000)
                {
                    row.HasPrev = true; row.PX = was.X; row.PY = was.Y; row.PZ = was.Z;
                    row.PH = MathF.Atan2(was.Fx, was.Fz); row.PAt = was.At;
                }
                _host[id] = row;
            }
        }
    }

    static void Follow()
    {
        Dictionary<uint, HostRow> host;
        lock (_gate) host = new(_host);
        long now = Environment.TickCount64;
        int me = MpClient.Pid;
        foreach (var (a, id, prim) in EnemyHp.Known())
        {
            if (OwnerOf(id) == me)
            {
                Unmirror(a, "it is ours now");
                if (Options.Brain) Wake(a);      // the brain's ninja is nowhere near most of them
                continue;
            }
            if (!host.TryGetValue(id, out var h) || now - h.At > HOST_STALE_MS || h.Prim != prim)
            {
                Unmirror(a, null);
                continue;
            }
            if (EnemyHp.IsDeadPublic(a) && !IsAnimal(a)) { Unmirror(a, null); continue; }
            if (!_mirror.TryGetValue(a, out var m)) _mirror[a] = m = new Mirror();

            if (!m.Quieted) m.Quieted = Quiet(a, m);
            Wake(a);

            // the animation: resolved here, applied at the blend call
            if (h.Key != 0 && _clipOf.TryGetValue(h.Key, out var clip) && P2Body.IsClipPublic(clip))
            {
                if (m.Clip != clip) _clipHits++;
                m.Clip = clip;
                m.Frames = *(ushort*)(clip + P2Body.ClipFramesOff);
            }
            else if (h.Key != 0) { m.Clip = IntPtr.Zero; _clipMiss++; }
            m.Frame = h.Frame; m.Rate = h.Rate; m.At = h.At;

            // ⚠ THE POSITION IS PLACED EVERY FRAME, 100 ms behind the host, between its last two
            // samples. Ordering the samurai to WALK there ten times a second restarted its own
            // pathing each time and fought the snaps -- the jitter the author saw.
            float tx = h.X, ty = h.Y, tz = h.Z, th = MathF.Atan2(h.Fx, h.Fz);
            if (h.HasPrev && h.At > h.PAt)
            {
                float t = Math.Clamp((now - INTERP_DELAY_MS - h.PAt) / (float)(h.At - h.PAt), 0f, 1f);
                tx = h.PX + (h.X - h.PX) * t;
                ty = h.PY + (h.Y - h.PY) * t;
                tz = h.PZ + (h.Z - h.PZ) * t;
                float dh = th - h.PH;
                while (dh > MathF.PI) dh -= 2f * MathF.PI;
                while (dh < -MathF.PI) dh += 2f * MathF.PI;
                th = h.PH + dh * t;
            }
            if (!Sane(tx) || !Sane(ty) || !Sane(tz) || !float.IsFinite(th)) continue;
            // ⚠ NOT IN ITS FIRST 3 SECONDS ON THE LEVEL, AND NEVER WHILE HIDDEN: both crashes
            // (16:27, 17:41) were the engine's position assert 0x5110bc in the joining copy, in the
            // very frame it first moved samurai that had just loaded -- the second one also hidden.
            if (now - EnemyHp.LevelAt < 3000 || EnemyHp.HiddenPublic(a)) continue;
            if (!Mem.Readable(a + ACTOR_POS, 12) || !Sane(*(float*)(a + ACTOR_POS)) || !Sane(*(float*)(a + ACTOR_POS + 8))) continue;
            if (Snap(a, tx, ty, tz, th)) _snaps++;
        }
        if (_logs < 3 && _mirror.Count > 0)
        {
            _logs++;
            Win32.Log($"enemy sync: showing {_mirror.Count} of the host's samurai; clips known {_clipOf.Count}, "
                      + $"resolved {_clipHits}, missed {_clipMiss}; snaps {_snaps}, walks {_walks}");
        }
    }

    /// <summary>No longer a mirror (we became host, or left the session): drop the overrides.</summary>
    static void Release() { foreach (var a in _mirror.Keys.ToList()) Unmirror(a, null); }

    /// <summary>The MpBodies recipe, only on a soldier-shaped script (its damage slot is ZSoldier's).</summary>
    static bool Quiet(IntPtr a, Mirror m)
    {
        try
        {
            var sc = EnemyHp.ScriptOfPublic(a);
            if (sc == IntPtr.Zero) return false;
            var fn = (uint*)((IntPtr)(*(uint*)sc) + SLOT_SCRIPT_DAMAGE * 4);
            if (!Mem.Readable((IntPtr)fn, 4) || *fn != (uint)(nint)Mem.Va(FN_SCRIPT_DAMAGE)) return true;   // not a soldier: leave it
            if (!Mem.Readable(sc + MODS_FROM, SCRIPT_CAN_ATTACK + 1 - MODS_FROM)) return false;
            // what it was, so the AI can be handed back when this copy becomes its owner
            m.Script = sc;
            m.Saved = new byte[MODS_TO - MODS_FROM];
            for (int o = MODS_FROM; o < MODS_TO; o++) m.Saved[o - MODS_FROM] = *(byte*)(sc + o);
            m.SavedAttack = *(byte*)(sc + SCRIPT_CAN_ATTACK);
            *(byte*)(sc + SCRIPT_CAN_ATTACK) = 0;
            for (int o = MODS_FROM; o < MODS_TO; o++)
            {
                byte cur = *(byte*)(sc + o);
                if (cur is 0 or 1) *(byte*)(sc + o) = 0;
            }
            *(float*)(sc + MODS_SIGHT_A) = 0f;
            *(float*)(sc + MODS_SIGHT_B) = 0f;
            return true;
        }
        catch { return false; }
    }

    /// <summary>
    /// Keep a copied samurai awake far from OUR player: the engine culls ones it thinks nobody is
    /// near (script +0x45), so a samurai fighting the other player was invisible until you came
    /// close. The MpBodies Hold recipe writes the same byte.
    /// </summary>
    static void Wake(IntPtr a)
    {
        try
        {
            var sc = EnemyHp.ScriptOfPublic(a);
            if (sc == IntPtr.Zero || !Mem.Readable(sc + 0x45, 1)) return;
            var fn = (uint*)((IntPtr)(*(uint*)sc) + SLOT_SCRIPT_DAMAGE * 4);
            if (!Mem.Readable((IntPtr)fn, 4) || *fn != (uint)(nint)Mem.Va(FN_SCRIPT_DAMAGE)) return;
            *(byte*)(sc + 0x45) = 0;
        }
        catch { }
    }

    static IntPtr Slot(IntPtr a, int slot)
    {
        var fn = (IntPtr)(*(uint*)((IntPtr)(*(uint*)a) + slot * 4));
        return Plausible(fn) ? fn : IntPtr.Zero;
    }

    static void MoveTo(IntPtr a, float x, float y, float z, float heading)
    {
        var fn = Slot(a, SLOT_MOVE_TO_POSITION);
        if (fn == IntPtr.Zero) return;
        var pos = stackalloc float[3] { x, y, z };
        var dir = stackalloc float[3] { MathF.Sin(heading), 0f, MathF.Cos(heading) };
        try { ((delegate* unmanaged[Thiscall]<IntPtr, float*, float*, int>)fn)(a, pos, dir); } catch { }
    }

    static bool Snap(IntPtr a, float x, float y, float z, float heading)
    {
        var fn = Slot(a, SLOT_MOVE_TO_MAT_POS);
        if (fn == IntPtr.Zero) return false;
        var pos = stackalloc float[3] { x, y, z };
        var dir = stackalloc float[3] { MathF.Sin(heading), 0f, MathF.Cos(heading) };
        try
        {
            ((delegate* unmanaged[Thiscall]<IntPtr, float*, float*, void>)fn)(a, dir, pos);
            ((delegate* unmanaged[Thiscall]<IntPtr, void>)Mem.Va(FN_CALC_CEN_SIZE))(a);
            return true;
        }
        catch { return false; }
    }

    // ── who owns which samurai: the SERVER's decision ───────────────────────────────────────
    static readonly Dictionary<uint, int> _owner = [];
    static int _ownerLvl = int.MinValue;
    static long _nextNear;
    const float NEAR_RANGE = 1500f;

    static int OwnerOf(uint id) { lock (_gate) return OwnerOfLocked(id); }
    static int OwnerOfLocked(uint id) =>
        _ownerLvl == _hostLvl && _owner.TryGetValue(id, out var p) ? p : MpClient.LowestPid;

    /// <summary>From the network thread: "eown" {lvl, o:[id, pid, ...]}.</summary>
    public static void FromServerOwners(int lvl, double[]? o)
    {
        if (o == null) return;
        lock (_gate)
        {
            if (lvl != _hostLvl) return;
            if (_ownerLvl != lvl) { _owner.Clear(); _ownerLvl = lvl; }
            for (int i = 0; i + 1 < o.Length; i += 2) _owner[(uint)o[i]] = (int)o[i + 1];
        }
    }

    /// <summary>Which samurai are near OUR ninja, twice a second, for the server's split.</summary>
    static void SendNear(int lvl)
    {
        long now = Environment.TickCount64;
        if (now < _nextNear) return;
        _nextNear = now + 500;
        if (!MiniNinjas.Overlay.Console.GameApi.WorldPos(out var px, out var py, out var pz)) return;
        var rows = new List<double>();
        foreach (var (a, id, _) in EnemyHp.Known())
        {
            if (EnemyHp.IsDeadPublic(a) || IsAnimal(a) || !Mem.Readable(a + ACTOR_POS, 12)) continue;
            var pos = (float*)(a + ACTOR_POS);
            float dx = pos[0] - px, dy = pos[1] - py, dz = pos[2] - pz;
            float d = MathF.Sqrt(dx * dx + dy * dy + dz * dz);
            // the server's samurai copy reports EVERY samurai: it owns them all in heavy mode
            if (float.IsFinite(d) && (d < NEAR_RANGE || Options.Brain)) rows.AddRange([id, MathF.Round(MathF.Min(d, 999999f))]);
        }
        MpClient.SendEnemyNear(lvl, rows);
    }

    /// <summary>Key the samurai clip array outward from the first samurai clip, a little per step.</summary>
    static void Walk()
    {
        if (_walkDone || _walkSeed == IntPtr.Zero) return;
        int stride = P2Body.ClipStride;
        for (int budget = 48; budget-- > 0;)
        {
            if (++_walkProbes > 20000 || (_walkMissLo > 400 && _walkMissHi > 400))
            {
                _walkDone = true;
                Win32.Log($"enemy sync: samurai clip directory: {_clipOf.Count} clips keyed ({_walkProbes} probes)");
                return;
            }
            if (_walkMissLo <= 400)
            {
                _walkLo -= stride;
                if (P2Body.IsClipPublic(_walkLo)) { uint k = P2Body.ClipKeyPublic(_walkLo); if (k != 0) _clipOf.TryAdd(k, _walkLo); _walkMissLo = 0; }
                else _walkMissLo++;
            }
            if (_walkMissHi <= 400)
            {
                _walkHi += stride;
                if (P2Body.IsClipPublic(_walkHi)) { uint k = P2Body.ClipKeyPublic(_walkHi); if (k != 0) _clipOf.TryAdd(k, _walkHi); _walkMissHi = 0; }
                else _walkMissHi++;
            }
        }
    }

    public static string Status() =>
        $"enemy sync: {EnemyHp.Known().Count(k => IsAnimal(k.A))} animal(s); {(MpClient.InSession ? $"I own {EnemyHp.Known().Count(k => OwnerOf(k.Id) == MpClient.Pid)}" : "no session")}; "
        + $"mirrors {_mirror.Count}, clips known {_clipOf.Count}, resolved {_clipHits}, missed {_clipMiss}, "
        + $"snaps {_snaps}, walks {_walks}, rows sent {_sentRows}";
}
