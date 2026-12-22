using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MiniNinjas.Overlay.Console;
using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay.Mp;

/// <summary>
/// Hits are the SERVER's: what our player lands on a samurai is told to it ("ehit": what kind of hit,
/// from where, how much health it took), the server takes the health off and tells every other copy
/// ("ehits"), and they play the SAME hit.
/// </summary>
/// <remarks>
/// <para>
/// Until 2026-12-16 only the HEALTH was shared, and the damage was replayed straight into the samurai's
/// script (<see cref="EnemyHp"/>). That script only keeps the health. The hit itself is in
/// <c>ZFFActor::OnDamageInfo</c> (slot 395, 0x5ab4d0), which, before it calls the script:
/// </para>
/// <code>
///   picks the reaction by the hit's type (info+8) and sends it to the script:
///     1 / others  ScriptTriggerImpact        6, 8, 0x15  knock back / mega knock back
///     7  ScriptTriggerBlock (or knock back)  0x18 knock back        0xb  ScriptTriggerActorStun
///     0xd Sneeze   0xe Caltrops   0x10 Blinded   0x11 Vulnerable    0x19 Freeze
///   starts the red flash   ActivateDamageFlash(1, 0, 0), slot 88 -- if damage > 0 and script+0xc2
///   sends ScriptDamageInfo (0x5ab80b on) -- the health, 0x6e0cf0
/// </code>
/// <para>
/// So a samurai fought by the other player's copy took our damage without flinching or turning red,
/// and a stun, a sneeze or caltrops (no damage at all) never reached it.
/// </para>
/// <para>
/// ⚠ WHO PLAYS WHAT: the copy that RUNS the samurai (and any copy, for one nobody runs for it: a boss)
/// plays the whole hit. A copy that only SHOWS it plays the flash and the health: the reaction's
/// animation reaches it as that copy's clip ("sanim"), and playing it here too would start it twice.
/// </para>
/// <para>
/// ⚠ An old server does not know "ehit" (its "ehps" has no "hits"): then everything is as it was.
/// </para>
/// </remarks>
internal static unsafe class EnemyHits
{
    const uint VT_ZFFACTOR = 0x78adf4;
    /// <summary>In OnDamageInfo, after the reaction and the flash, before the script: esi = the hit, ebp = the samurai.</summary>
    const uint AT_HIT = 0x5ab80b, FN_ON_DAMAGE_INFO = 0x5ab4d0, FN_REF_TO_OBJ = 0x4f8f60, FN_GET_REF = 0x4f8f40;
    const int SLOT_ON_DAMAGE_INFO = 395, GEOM = 0x4;
    const int INFO_SIZE = 0x40, INFO_TYPE = 0x8, INFO_WEAPON = 0xc, INFO_DIR = 0x1c, INFO_DAMAGE = 0x28, INFO_SCALE = 0x2c;

    struct Landed { public IntPtr A; public int Type; public float Dx, Dy, Dz, Before; }
    sealed class Told { public uint Id; public double[] Row = []; public long At; public int Tries; }
    struct Heard { public int By; public uint Id, Prim; public int Type; public float Dx, Dy, Dz, Drop, Hp; }

    static readonly IntPtr _buf = Marshal.AllocHGlobal(INFO_SIZE);
    // game thread only
    static readonly List<Landed> _landed = [];
    static readonly Dictionary<long, Told> _told = [];
    static readonly Dictionary<(IntPtr, int), long> _noDamageAt = [];
    /// <summary>
    /// ⚠ NOT FROM 1: a game started again keeps its place on the server, which still knows the numbers it
    /// had -- its first hits would be "already counted". From the clock, every start goes on higher.
    /// </summary>
    static long _n = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    static bool _playing;
    // shared with the network thread
    static readonly object _gate = new();
    static readonly List<Heard> _heard = [];
    static readonly List<long> _answered = [];
    static readonly HashSet<(int, long)> _had = [];
    static volatile bool _on;
    static int _sent, _played, _shown, _lost, _others, _log, _otherLog;

    /// <summary>This session's server takes hits.</summary>
    public static bool On => _on && MpClient.InSession;
    /// <summary>A hit from the server is being played right now: not one to report.</summary>
    public static bool Playing => _playing;

    public static void Install()
    {
        bool ok = CtxHook.Attach(Mem.Va(AT_HIT), (IntPtr)(delegate* unmanaged[Cdecl]<Regs*, void>)&OnHit);
        Win32.Log(ok ? $"enemy hits: our hits on samurai go to the server (watching 0x{AT_HIT:x} in OnDamageInfo)"
                     : "enemy hits: could NOT watch the game's hits -- only the health is shared");
        _hooked = ok;
    }
    static bool _hooked;

    static bool Plausible(IntPtr p) => (nint)p > 0x10000 && (nint)p < 0x7ff00000;

    /// <summary>A hit has been worked out, its reaction started; the samurai's health is not touched yet.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnHit(Regs* r)
    {
        try
        {
            if (_playing || !On) return;
            var a = (IntPtr)r->Ebp; var info = (IntPtr)r->Esi;
            if (!Plausible(a) || !Plausible(info) || *(uint*)a != VT_ZFFACTOR || !Mem.Readable(info, INFO_SIZE)) return;
            uint refr = *(uint*)info;
            var by = refr == 0 ? IntPtr.Zero : ((delegate* unmanaged[Cdecl]<uint, IntPtr>)Mem.Va(FN_REF_TO_OBJ))(refr);
            var pb = P2Body.PlayerBodyPublic();
            int type = *(int*)(info + INFO_TYPE);
            if (pb == IntPtr.Zero || by != pb && by != (IntPtr)(*(uint*)(pb + GEOM)))
            {
                // not our player's (or not said to be): its damage still goes out as before, as health
                _others++;
                if (_otherLog++ < 12)
                    Win32.Log($"enemy hits: a samurai was hit by something else here: type {type}, damage {*(float*)(info + INFO_DAMAGE):0.#}, by 0x{(nint)by:x} {(Plausible(by) && Mem.Readable(by, 4) ? Rtti.Name(*(uint*)by) : "(nobody)")}");
                return;
            }
            var d = (float*)(info + INFO_DIR);
            if (_landed.Count < 64)
                _landed.Add(new Landed { A = a, Type = type, Dx = Sane(d[0]), Dy = Sane(d[1]), Dz = Sane(d[2]), Before = EnemyHp.HpPublic(a) });
        }
        catch { }
    }
    static float Sane(float v) => float.IsFinite(v) && MathF.Abs(v) < 1000f ? v : 0f;

    /// <summary>A new level (or a respawn): other samurai, other ids.</summary>
    public static void Reset()
    {
        _landed.Clear(); _told.Clear(); _noDamageAt.Clear();
        lock (_gate) { _heard.Clear(); _answered.Clear(); _had.Clear(); }
    }

    /// <summary>Is a hit of ours on this samurai still on its way to the server?</summary>
    public static bool Waiting(uint id)
    {
        foreach (var t in _told.Values) if (t.Id == id) return true;
        return false;
    }

    // ── from the network thread ────────────────────────────────────────────────────────────────

    public static void ServerTakesHits(bool yes) => _on = yes && _hooked;

    /// <summary>"ehits": [by, n, id, prim, type, dx, dy, dz, drop, hp, ...] -- ours = the answer, others' = hits to play.</summary>
    public static void FromServer(double[] h)
    {
        lock (_gate)
            for (int i = 0; i + 9 < h.Length; i += 10)
            {
                int by = (int)h[i]; long n = (long)h[i + 1];
                var t = new Heard
                {
                    By = by, Id = (uint)h[i + 2], Prim = (uint)h[i + 3], Type = (int)h[i + 4],
                    Dx = (float)h[i + 5], Dy = (float)h[i + 6], Dz = (float)h[i + 7], Drop = (float)h[i + 8], Hp = (float)h[i + 9],
                };
                if (by == MpClient.Pid) { _answered.Add(n); if (t.Hp >= 0f && _heard.Count < 200) _heard.Add(t); continue; }
                if (_had.Count > 4000) _had.Clear();
                if (t.Hp >= 0f && _had.Add((by, n)) && _heard.Count < 200) _heard.Add(t);
            }
    }

    // ── on the player's engine step ─────────────────────────────────────────────────────────────

    /// <summary>Every frame: tell the server of our hits, play the others'.</summary>
    /// <param name="ident">The samurai's id and model in this level, or id 0.</param>
    /// <param name="find">The samurai with this id here, or null.</param>
    public static void Tick(int lvl, int ep, Func<IntPtr, (uint Id, uint Prim)> ident, Func<uint, uint, IntPtr> find)
    {
        if (!On) { _landed.Clear(); _told.Clear(); return; }
        long now = Environment.TickCount64;

        List<double>? send = null;
        for (int i = 0; i < _landed.Count; i++)
        {
            var l = _landed[i];
            var (id, prim) = ident(l.A);
            if (id == 0) continue;
            // what it took: up to the next hit on the same samurai this frame, else to its health now
            float after = float.NaN;
            for (int k = i + 1; k < _landed.Count; k++) if (_landed[k].A == l.A) { after = _landed[k].Before; break; }
            if (float.IsNaN(after)) after = EnemyHp.TakeHit(l.A);
            float drop = MathF.Max(0f, l.Before - after);
            if (!float.IsFinite(drop) || !float.IsFinite(l.Before)) continue;
            if (drop < 0.01f)
            {
                // ⚠ a beam (sun ray) hits every frame without damage: one of a kind is enough
                var key = (l.A, l.Type);
                if (_noDamageAt.TryGetValue(key, out long at) && now - at < 400) continue;
                _noDamageAt[key] = now;
                if (_noDamageAt.Count > 300) _noDamageAt.Clear();
            }
            var t = new Told { Id = id, At = now, Row = [++_n, id, prim, l.Type, l.Dx, l.Dy, l.Dz, drop, l.Before] };
            _told[_n] = t;
            (send ??= []).AddRange(t.Row);
            _sent++;
            if (_log++ < 20) Win32.Log($"enemy hits: we hit samurai {id}: type {l.Type}, {l.Before:0.#} -> {after:0.#} (to the server)");
        }
        _landed.Clear();

        List<Heard>? heard = null;
        lock (_gate)
        {
            foreach (var n in _answered) _told.Remove(n);
            _answered.Clear();
            if (_heard.Count > 0) { heard = new(_heard); _heard.Clear(); }
        }
        // ⚠ A DATAGRAM CAN BE LOST: told again until it is answered (the server counts it once)
        foreach (var (n, t) in _told.ToList())
        {
            if (now - t.At < 250) continue;
            if (t.Tries++ >= 8) { _told.Remove(n); _lost++; continue; }       // EnemyHp reports the health instead
            t.At = now;
            (send ??= []).AddRange(t.Row);
        }
        if (send != null) MpClient.SendEnemyHits(lvl, ep, send);

        if (heard == null) return;
        foreach (var t in heard)
        {
            EnemyHp.ServerSaid(t.Id, t.Prim, t.Hp);
            if (t.By == MpClient.Pid) continue;
            var a = find(t.Id, t.Prim);
            if (a == IntPtr.Zero) continue;
            try { Play(a, t); } catch { _playing = false; }
        }
    }

    /// <summary>Another player's hit, on our copy of the samurai.</summary>
    static void Play(IntPtr a, Heard t)
    {
        if (EnemyHp.IsDeadPublic(a) || EnemyHp.HiddenPublic(a)) return;
        float hp = EnemyHp.HpPublic(a);
        if (!float.IsFinite(hp) || hp <= 0f) return;
        float target = MathF.Min(hp, t.Hp), dmg = hp - target;
        bool shownOnly = SamuraiOrders.ShownFromAnother(a);
        bool whole = !shownOnly && Whole(a, t, dmg);
        if (!whole) EnemyHp.HitHere(a, dmg, t.Type);
        float after = EnemyHp.Settle(a, target);
        if (whole) _played++; else _shown++;
        if (_log++ < 40)
            Win32.Log($"enemy hits: player {t.By} hit samurai {t.Id}: type {t.Type}, {hp:0.#} -> {after:0.#} (server: {t.Hp:0.#}) -- "
                      + (whole ? "the whole hit played here" : shownOnly ? "shown only (its own copy plays the reaction)" : "flash and health only"));
    }

    /// <summary>The whole hit, through the game's own OnDamageInfo: reaction, flash, then the script's health.</summary>
    static bool Whole(IntPtr a, Heard t, float dmg)
    {
        // only a soldier with its script (OnDamageInfo stops the game on an actor without one)
        if (EnemyHp.ScriptOfPublic(a) == IntPtr.Zero || t.Type is < 0 or > 0x40) return false;
        var fn = (IntPtr)(*(uint*)((IntPtr)(*(uint*)a) + SLOT_ON_DAMAGE_INFO * 4));
        if (fn != Mem.Va(FN_ON_DAMAGE_INFO)) return false;
        var pb = P2Body.PlayerBodyPublic();
        if (pb == IntPtr.Zero) return false;
        new Span<byte>((void*)_buf, INFO_SIZE).Clear();
        // ⚠ OUR player as the attacker, as the replay always had it: a ref means something only in its own
        // copy, and a block wants an attacker to turn to
        *(uint*)_buf = ((delegate* unmanaged[Thiscall]<IntPtr, uint>)Mem.Va(FN_GET_REF))(pb);
        *(int*)(_buf + INFO_TYPE) = t.Type;
        *(uint*)(_buf + INFO_WEAPON) = 0;                    // the type already says it (0 = read from the weapon)
        var d = (float*)(_buf + INFO_DIR);
        d[0] = t.Dx; d[1] = t.Dy; d[2] = t.Dz;
        *(float*)(_buf + INFO_DAMAGE) = dmg;
        *(float*)(_buf + INFO_SCALE) = 1f;
        _playing = true;
        EnemyHp.Replaying = true;
        try { ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, void>)fn)(a, _buf); }
        finally { _playing = false; EnemyHp.Replaying = false; }
        return true;
    }

    public static string Status() =>
        $"enemy hits: {(On ? "the server takes them" : _on ? "not in a session" : "this server only shares the health")}; ours sent {_sent} (waiting {_told.Count}, never answered {_lost}), "
        + $"the others' played whole {_played}, shown {_shown}; hits here by something else {_others}";
}
