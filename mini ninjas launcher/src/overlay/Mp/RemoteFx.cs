using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay.Mp;

/// <summary>
/// One-shot EFFECTS our ninja fires, replayed by the other copies: the jump-slam explosion.
/// </summary>
/// <remarks>
/// ⚠ THE EVENT TRAVELS, AS WITH THE FOOT DUST. ZNinjaJumpSlamAttack::TriggerImpact (0x5ec200,
/// thiscall(task, a, b), its only caller 0x5ed754) fires the task's explosion object (+0xe4):
/// vt+0x84(a, b) -- the same transform pair the switch effect gets from 0x4f94d0 -- then vt+0x58,
/// then vt+0xf0(word [0x9dd654], 0, 0). The task's player is at +0xc. The explosion is a level
/// effect found by name in the task's constructor (0x5edc9b): "JumpSlamAttackExplosionFuto" for
/// Futo, "JumpSlamAttackExplosion" for the rest (fx probe, 2026-11-23).
/// <para>
/// The sender ships both 12-float arguments verbatim (same world on both copies), so which of them
/// is the matrix never has to be guessed; the receiver finds the effect by the same name and fires
/// it with exactly those values, on the game thread (the player's step), like FootDust.
/// </para>
/// </remarks>
internal static unsafe class RemoteFx
{
    const uint FN_SLAM_IMPACT = 0x5ec200, MSG_SLAM = 0x9dd654;
    const int T_PLAYER = 0xc, T_FX = 0xe4, N = 12, EV = 4 + 2 * N;
    const uint FN_WEAPON_IMPACT = 0x675370, FN_HARD_LANDING = 0x5ec160, MSG_CLOUD = 0x9dd660, MATFX_MGR = 0x8a8a70, FN_MATFX = 0x54ffa0;
    static readonly string[] Names = ["JumpSlamAttackExplosion", "JumpSlamAttackExplosionFuto"];
    const long KEEP_MS = 1500;

    struct Ev { public uint Seq; public int Kind; public uint P1, P2; public float[] A, B; public long At; }
    static readonly object _gate = new();
    static readonly List<Ev> _mine = [];
    static uint _seq;
    static readonly Dictionary<int, uint> _seen = [];
    static IntPtr[] _nameMem = new IntPtr[Names.Length];
    static IntPtr _bufA, _bufB;
    static int _logs;

    /// <summary>`p2 nofx`: no replayed effects (slam explosion).</summary>
    public static bool Off;

    /// <summary>
    /// `p2 wallfx`: replay their weapon hits on walls. OFF by default (2026-11-23): every way of
    /// spawning the hit effect (ZAllocMany, vt+0x13c) froze the other player's drawn body until the
    /// next hit -- the spawn re-links the level's draw lists and our hand-linked body drops out.
    /// </summary>
    public static bool WallFx = true;   // back on: the freeze was the entry's "updated" bit (see P2Body)

    public static void Install()
    {
        try
        {
            bool ok = CtxHook.Attach(Mem.Va(FN_SLAM_IMPACT), (IntPtr)(delegate* unmanaged[Cdecl]<Regs*, void>)&OnSlam);
            Win32.Log(ok ? "p2: watching our jump-slam explosion (0x5ec200) — the other copy replays it"
                         : "p2: could NOT watch the jump-slam explosion");
            bool ok2 = CtxHook.Attach(Mem.Va(FN_HARD_LANDING), (IntPtr)(delegate* unmanaged[Cdecl]<Regs*, void>)&OnCloud);
            bool ok3 = CtxHook.Attach(Mem.Va(FN_WEAPON_IMPACT), (IntPtr)(delegate* unmanaged[Cdecl]<Regs*, void>)&OnWeaponImpact);
            Win32.Log(ok3 ? "p2: watching our weapon's impact effects (0x675370)" : "p2: could NOT watch the weapon impact effects");
            Win32.Log(ok2 ? "p2: watching our slam's ground cloud (0x5ec160)" : "p2: could NOT watch the slam's ground cloud");
        }
        catch (Exception e) { Win32.Log("p2 fx: " + e.Message); }
    }

    static bool Plausible(IntPtr p) => (nint)p > 0x10000 && (nint)p < 0x7ff00000;

    /// <summary>A level effect object by name (0x422dc0 -> ref, 0x4f8f60 -> object), or zero.</summary>
    static IntPtr FindFx(int kind)
    {
        var gm = (IntPtr)(*(uint*)Mem.Va(0x863810));
        if (!Plausible(gm)) return IntPtr.Zero;
        var w = (IntPtr)(*(uint*)(gm + 0xa8));
        if (!Plausible(w)) return IntPtr.Zero;
        if (_nameMem[kind] == IntPtr.Zero) _nameMem[kind] = Mem.AllocAnsi(Names[kind]);
        uint refv = 0;
        ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, uint*, IntPtr>)Mem.Va(0x422dc0))(w + 0x1180, _nameMem[kind], &refv);
        if (refv == 0) return IntPtr.Zero;
        return ((delegate* unmanaged[Cdecl]<uint, IntPtr>)Mem.Va(0x4f8f60))(refv);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnSlam(Regs* r)
    {
        try
        {
            var task = (IntPtr)r->Ecx;
            if (!Plausible(task) || !Mem.Readable(task + T_FX, 4)) return;
            var pb = P2Body.PlayerBodyPublic();
            if (pb == IntPtr.Zero || (IntPtr)(*(uint*)(task + T_PLAYER)) != pb) return;
            var a = *(IntPtr*)CtxHook.Arg(r, 1);
            var b = *(IntPtr*)CtxHook.Arg(r, 2);
            if (!Plausible(a) || !Plausible(b) || !Mem.Readable(a, N * 4) || !Mem.Readable(b, N * 4)) return;
            var fx = (IntPtr)(*(uint*)(task + T_FX));
            int kind = fx != IntPtr.Zero && fx == FindFx(1) ? 1 : 0;
            var ev = new Ev { Seq = ++_seq, Kind = kind, A = new float[N], B = new float[N], At = Environment.TickCount64 };
            for (int i = 0; i < N; i++) { ev.A[i] = ((float*)a)[i]; ev.B[i] = ((float*)b)[i]; }
            lock (_gate) { _mine.Add(ev); while (_mine.Count > 4) _mine.RemoveAt(0); }
            if (_logs++ < 6) Win32.Log($"p2 fx: our jump slam ({Names[kind]}) a=[{ev.A[0]:0.##},{ev.A[1]:0.##},{ev.A[2]:0.##}..] b=[{ev.B[0]:0.#},{ev.B[1]:0.#},{ev.B[2]:0.#}..]; "
                                       + $"the engine fires 0x{(nint)fx:x} ({FxProbe.FxState(fx)}); msg {*(ushort*)Mem.Va(MSG_SLAM)}");
        }
        catch { }
    }

    /// <summary>For the position packet: "fx":[seq,kind,a0..a11,b0..b11, ...].</summary>
    public static void AppendTo(StringBuilder sb)
    {
        lock (_gate)
        {
            long now = Environment.TickCount64;
            bool any = false;
            foreach (var e in _mine)
            {
                if (now - e.At > KEEP_MS) continue;
                sb.Append(any ? "," : ",\"fx\":[");
                any = true;
                sb.Append(e.Seq).Append(',').Append(e.Kind).Append(',').Append(e.P1).Append(',').Append(e.P2);
                foreach (var v in e.A) sb.Append(',').Append(Json.F(v));
                foreach (var v in e.B) sb.Append(',').Append(Json.F(v));
            }
            if (any) sb.Append(']');
        }
    }

    /// <summary>
    /// A weapon hitting something: ZFFItemWeapon::TriggerImpactEffect = vtable 0x7a29d4 slot 165 =
    /// 0x675370, thiscall(weapon, material, float* pos, float* normal, ZGEOM* hit, uint extra). It
    /// picks a material effect (global entry, the weapon template's own entry) and spawns it in the
    /// ROOM of `hit` at pos/normal; an actor `hit` also gets an actor branch. Sent when the weapon is
    /// one of OUR player's own items; replayed on the peer body's weapon copy, with the body's own
    /// group geom as `hit` (a wall is a different pointer in each copy; the group is in the right
    /// room and is no actor, so only the surface effect plays).
    /// </summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnWeaponImpact(Regs* r)
    {
        try
        {
            var weapon = (IntPtr)r->Ecx;
            if (!Plausible(weapon) || !Mem.Readable(weapon, 4)) return;
            var g = (IntPtr)(*(uint*)(weapon + 0x04));     // O_GEOM: the item object's base geom (its name)
            string name = GeomName(Plausible(g) ? g : weapon);
            if (!P2Items.IsMine(name)) return;
            uint mat = *(uint*)CtxHook.Arg(r, 1);
            if (mat == 0) mat = 1;                          // as 0x675370 does
            var pos = *(IntPtr*)CtxHook.Arg(r, 2);
            var nrm = *(IntPtr*)CtxHook.Arg(r, 3);
            if (!Plausible(pos) || !Plausible(nrm) || !Mem.Readable(pos, 12) || !Mem.Readable(nrm, 12)) return;
            // the two table entries 0x675370 passes to 0x550010: the game's global hit effect
            // ([[0x86382c]+0x15b0], -1 = none) and the weapon template's own (vt+0x228 -> +0x174)
            var gf = (IntPtr)(*(uint*)Mem.Va(0x86382c));
            if (!Plausible(gf) || !Mem.Readable(gf + 0x15b0, 4)) return;
            int global = *(int*)(gf + 0x15b0);
            if (global == -1) return;
            var tmpl = ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr>)(IntPtr)(*(uint*)((IntPtr)(*(uint*)weapon) + 0x228)))(weapon);
            if (!Plausible(tmpl) || !Mem.Readable(tmpl + 0x174, 4)) return;
            uint wEntry = *(uint*)(tmpl + 0x174);
            var ev = new Ev { Seq = ++_seq, Kind = 3, P1 = mat, P2 = (uint)global, A = new float[N], B = new float[N], At = Environment.TickCount64 };
            for (int i = 0; i < 3; i++) { ev.A[i] = ((float*)pos)[i]; ev.A[3 + i] = ((float*)nrm)[i]; }
            ev.A[6] = wEntry;                              // a small table index: exact as a float
            lock (_gate) { _mine.Add(ev); while (_mine.Count > 4) _mine.RemoveAt(0); }
            if (_logs++ < 16) Win32.Log($"p2 fx: our {name} hit something (material {mat}, entries {global}/{wEntry}) at {ev.A[0]:0},{ev.A[1]:0},{ev.A[2]:0}");
        }
        catch { }
    }

    static string GeomName(IntPtr g)
    {
        try
        {
            uint np = *(uint*)(g + 0x6c);
            if (np < 0x10000 || np >= 0x7ff00000 || !Mem.Readable((IntPtr)np, 2)) return "";
            var b = (byte*)np; int n = 0;
            while (n < 48 && b[n] >= 0x20 && b[n] < 0x7f) n++;
            return n > 0 ? new string((sbyte*)b, 0, n) : "";
        }
        catch { return ""; }
    }

    /// <summary>A name in 12 floats, 3 ASCII characters each (exact: below 2^24).</summary>
    static void PackName(string name, float[] dst)
    {
        Array.Clear(dst);
        for (int k = 0; k < dst.Length; k++)
        {
            int v = 0;
            for (int j = 0; j < 3; j++)
            {
                int ci = k * 3 + j;
                int ch = ci < name.Length && name[ci] < 0x80 ? name[ci] : 0;
                v |= ch << (8 * j);
            }
            dst[k] = v;
        }
    }

    static string UnpackName(float[] d, int at)
    {
        var sb = new StringBuilder();
        for (int k = 0; k < N; k++)
        {
            int v = (int)d[at + k];
            for (int j = 0; j < 3; j++)
            {
                int ch = (v >> (8 * j)) & 0xff;
                if (ch == 0) return sb.ToString();
                sb.Append((char)ch);
            }
        }
        return sb.ToString();
    }

    static readonly Dictionary<string, IntPtr> _nameStr = [];

    /// <summary>A level object by name (0x422dc0 -> ref, 0x4f8f60 -> object), or zero.</summary>
    static IntPtr FindByName(string name)
    {
        if (name.Length == 0) return IntPtr.Zero;
        var gm = (IntPtr)(*(uint*)Mem.Va(0x863810));
        if (!Plausible(gm)) return IntPtr.Zero;
        var w = (IntPtr)(*(uint*)(gm + 0xa8));
        if (!Plausible(w)) return IntPtr.Zero;
        if (!_nameStr.TryGetValue(name, out var mem)) { mem = Mem.AllocAnsi(name); _nameStr[name] = mem; }
        uint refv = 0;
        ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, uint*, IntPtr>)Mem.Va(0x422dc0))(w + 0x1180, mem, &refv);
        if (refv == 0) return IntPtr.Zero;
        return ((delegate* unmanaged[Cdecl]<uint, IntPtr>)Mem.Va(0x4f8f60))(refv);
    }

    static IntPtr _impPos, _impNrm;

    /// <remarks>
    /// ⚠ NOT THROUGH 0x675370 (2026-11-23): calling the weapon's own impact function on the body's
    /// weapon copy froze the body where the hit was (drawn position stuck, `p2 nofx` cured it). The
    /// effect is fired like the slam cloud instead: the same table lookup 0x550010 makes, then the
    /// effect moved there (vt+0x84), switched on (vt+0x58), sent [0x9dd660] (vt+0xf0). Nothing of
    /// the body is touched.
    /// </remarks>
    static void FireImpact(int pid, uint mat, uint global, float[] d, int at)
    {
        try
        {
            uint wEntry = (uint)d[at + 6];
            var mgr = (IntPtr)(*(uint*)Mem.Va(MATFX_MGR));
            if (!Plausible(mgr) || !Mem.Readable(mgr + 8, 4)) return;
            var table = (IntPtr)(*(uint*)(mgr + 8));
            // 0x550010 int3s on a bad entry or type: check both first
            if (!Plausible(table) || !Mem.Readable(table, 4) || global >= *(uint*)table) return;
            var rec = table + (int)(global * 16) + 8;
            if (!Mem.Readable(rec, 4) || *(uint*)rec != 4) return;
            var refp = ((delegate* unmanaged[Thiscall]<IntPtr, int, uint, uint, uint, IntPtr>)Mem.Va(0x550010))(mgr, 4, mat, global, wEntry);
            if (!Plausible(refp) || !Mem.Readable(refp, 4) || *(uint*)refp == 0) return;
            var fx = ((delegate* unmanaged[Cdecl]<uint, IntPtr>)Mem.Va(0x4f8f60))(*(uint*)refp);
            if (!Plausible(fx) || !Mem.Readable(fx, 4)) { if (_logs++ < 16) Win32.Log($"p2 fx: no hit effect for material {mat} here"); return; }
            // ⚠ SPAWNED, NOT MOVED (2026-11-23 08:5x): 0x675370 never moves this object -- it is a
            // template; moving + activating it (the slam cloud's way) still froze the body after wall
            // hits. The game spawns a copy in the room of the hit: fx vt+0x13c(room, mat, pos, [0x78cb1c], 1),
            // with pos/mat taken into the room's space by 0x4f94a0(room, mat, pos). The room comes from
            // their body's group (0x4fa220 only READS it).
            // ⚠ OUR PLAYER'S ROOM, NOT THEIR GROUP'S (08:5x): spawning into the room our body's group is
            // filed in still froze the body (it moved only when the next hit reshuffled that room's
            // list -- the group joined it by hand). Our own player's room is the engine's own.
            var me = P2Body.PlayerBodyPublic();
            if (!Plausible(me) || !Mem.Readable(me + 4, 4) || !Plausible((IntPtr)(*(uint*)(me + 4)))) return;
            var room = ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr>)Mem.Va(0x4fa220))(me);
            if (!Plausible(room) || !Mem.Readable(room, 4)) return;
            if (_bufA == IntPtr.Zero) { _bufA = Mem.Alloc(0x40); _bufB = Mem.Alloc(0x40); }
            var m = (float*)_bufA;
            for (int i = 0; i < N; i++) m[i] = 0f;
            m[0] = 1f; m[4] = 1f; m[8] = 1f;                 // upright
            var p = (float*)_bufB;
            for (int i = 0; i < N; i++) p[i] = 0f;
            p[0] = d[at]; p[1] = d[at + 1]; p[2] = d[at + 2];
            ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, IntPtr, void>)Mem.Va(0x4f94a0))(room, _bufA, _bufB);
            var vt = (IntPtr)(*(uint*)fx);
            ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, int, IntPtr>)(IntPtr)(*(uint*)(vt + 0x13c)))
                (fx, room, _bufA, _bufB, Mem.Va(0x78cb1c), 1);
            if (_logs++ < 16) Win32.Log($"p2 fx: spawned their weapon hit (material {mat}, {Rtti.Name(*(uint*)fx)}) at {d[at]:0},{d[at + 1]:0},{d[at + 2]:0}");
        }
        catch (Exception e) { Win32.Log("p2 fx impact: " + e.Message); }
    }

    /// <summary>On the game thread: fire each effect a peer reported that we have not fired.</summary>
    public static void Tick(List<Peer> peers)
    {
        foreach (var p in peers)
        {
            var d = p.Fx;
            if (d == null || d.Length < EV) continue;
            uint newest = 0;
            for (int i = 0; i + EV <= d.Length; i += EV) newest = Math.Max(newest, (uint)d[i]);
            // ⚠ THE FIRST ONE FIRES TOO (2026-11-23): effects are only sent for 1.5 s, so there is no
            // backlog to skip -- treating first sight as a baseline (FootDust's rule) dropped the first
            // slam from each player. A restarted copy (counter went down) starts over the same way.
            if (!_seen.TryGetValue(p.Pid, out var had) || newest < had) had = 0;
            if (newest == had) continue;
            for (int i = 0; i + EV <= d.Length; i += EV)
                if ((uint)d[i] > had && !Off)
                {
                    if ((int)d[i + 1] == 3) { if (WallFx) FireImpact(p.Pid, (uint)d[i + 2], (uint)d[i + 3], d, i + 4); }
                    else Fire((int)d[i + 1], (uint)d[i + 2], (uint)d[i + 3], d, i + 4);
                }
            _seen[p.Pid] = newest;
        }
    }

    /// <summary>
    /// The slam's VISIBLE ground cloud: ZNinjaJumpSlamAttack's hard-landing effect 0x5ec160(task, a, b)
    /// (called at the end of TriggerImpact for ninja type 0xd). It takes a MATERIAL effect from the
    /// table [0x8a8a70]: 0x54ffa0(mgr, 4, material, [task+0xd0]) -> ref; material = the ground under
    /// the player ([player+0x468+0x150]) or, when 0, 8/1 by byte [task+0xe8]; then vt+0x84(a, b),
    /// vt+0x58, vt+0xf0(word [0x9dd660], 0, 0). "JumpSlamAttackExplosion" (fired before it) is an
    /// invisible ZBoxPrimitive -- the damage volume -- so replaying only that showed nothing (07:59).
    /// </summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnCloud(Regs* r)
    {
        try
        {
            var task = (IntPtr)r->Ecx;
            if (!Plausible(task) || !Mem.Readable(task + 0xe8, 4)) return;
            var pl = (IntPtr)(*(uint*)(task + T_PLAYER));
            var pb = P2Body.PlayerBodyPublic();
            if (pb == IntPtr.Zero || pl != pb || !Mem.Readable(pl + 0x468 + 0x150, 4)) return;
            uint mat = *(uint*)(pl + 0x468 + 0x150);
            if (mat == 0) mat = *(byte*)(task + 0xe8) != 0 ? 8u : 1u;
            uint entry = *(uint*)(task + 0xd0);
            var a = *(IntPtr*)CtxHook.Arg(r, 1);
            var b = *(IntPtr*)CtxHook.Arg(r, 2);
            if (!Plausible(a) || !Plausible(b) || !Mem.Readable(a, N * 4) || !Mem.Readable(b, N * 4)) return;
            var ev = new Ev { Seq = ++_seq, Kind = 2, P1 = mat, P2 = entry, A = new float[N], B = new float[N], At = Environment.TickCount64 };
            for (int i = 0; i < N; i++) { ev.A[i] = ((float*)a)[i]; ev.B[i] = ((float*)b)[i]; }
            lock (_gate) { _mine.Add(ev); while (_mine.Count > 4) _mine.RemoveAt(0); }
            if (_logs++ < 12) Win32.Log($"p2 fx: our slam's ground cloud (material {mat}, entry {entry}) at {ev.B[0]:0},{ev.B[1]:0},{ev.B[2]:0}");
        }
        catch { }
    }

    static void FireCloud(uint mat, uint entry, float[] d, int at)
    {
        try
        {
            var mgr = (IntPtr)(*(uint*)Mem.Va(MATFX_MGR));
            if (!Plausible(mgr) || !Mem.Readable(mgr + 8, 4)) return;
            var table = (IntPtr)(*(uint*)(mgr + 8));
            // the lookup int3s on a bad entry or type: check both first
            if (!Plausible(table) || !Mem.Readable(table, 4) || entry >= *(uint*)table) return;
            var rec = table + (int)(entry * 16) + 8;
            if (!Mem.Readable(rec, 4) || *(uint*)rec != 4) return;
            var refp = ((delegate* unmanaged[Thiscall]<IntPtr, int, uint, uint, IntPtr>)Mem.Va(FN_MATFX))(mgr, 4, mat, entry);
            if (!Plausible(refp) || !Mem.Readable(refp, 4)) return;
            var fx = ((delegate* unmanaged[Cdecl]<uint, IntPtr>)Mem.Va(0x4f8f60))(*(uint*)refp);
            if (!Plausible(fx) || !Mem.Readable(fx, 4)) { if (_logs++ < 12) Win32.Log($"p2 fx: no ground-cloud effect for material {mat} here"); return; }
            if (_bufA == IntPtr.Zero) { _bufA = Mem.Alloc(0x40); _bufB = Mem.Alloc(0x40); }
            for (int i = 0; i < N; i++) { ((float*)_bufA)[i] = d[at + i]; ((float*)_bufB)[i] = d[at + N + i]; }
            ushort msg = *(ushort*)Mem.Va(MSG_CLOUD);
            var vt = (IntPtr)(*(uint*)fx);
            ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, IntPtr, void>)(IntPtr)(*(uint*)(vt + 0x84)))(fx, _bufA, _bufB);
            ((delegate* unmanaged[Thiscall]<IntPtr, void>)(IntPtr)(*(uint*)(vt + 0x58)))(fx);
            if (msg != 0)
                ((delegate* unmanaged[Thiscall]<IntPtr, uint, int, int, void>)(IntPtr)(*(uint*)(vt + 0xf0)))(fx, msg, 0, 0);
            if (_logs++ < 12) Win32.Log($"p2 fx: replayed their slam's ground cloud (material {mat}, entry {entry}) at {d[at + N]:0},{d[at + N + 1]:0},{d[at + N + 2]:0}");
        }
        catch (Exception e) { Win32.Log("p2 fx cloud: " + e.Message); }
    }

    static void Fire(int kind, uint p1, uint p2, float[] d, int at)
    {
        try
        {
            if (kind == 2) { FireCloud(p1, p2, d, at); return; }
            if (kind < 0 || kind >= Names.Length) return;
            var fx = FindFx(kind);
            if (!Plausible(fx) || !Mem.Readable(fx, 4)) { if (_logs++ < 8) Win32.Log($"p2 fx: no {Names[kind]} effect on this level"); return; }
            if (_bufA == IntPtr.Zero) { _bufA = Mem.Alloc(0x40); _bufB = Mem.Alloc(0x40); }
            for (int i = 0; i < N; i++) { ((float*)_bufA)[i] = d[at + i]; ((float*)_bufB)[i] = d[at + N + i]; }
            ushort msg = *(ushort*)Mem.Va(MSG_SLAM);
            string before = FxProbe.FxState(fx);
            var vt = (IntPtr)(*(uint*)fx);
            ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, IntPtr, void>)(IntPtr)(*(uint*)(vt + 0x84)))(fx, _bufA, _bufB);
            ((delegate* unmanaged[Thiscall]<IntPtr, void>)(IntPtr)(*(uint*)(vt + 0x58)))(fx);
            if (msg != 0)
                ((delegate* unmanaged[Thiscall]<IntPtr, uint, int, int, void>)(IntPtr)(*(uint*)(vt + 0xf0)))(fx, msg, 0, 0);
            if (_logs++ < 12) Win32.Log($"p2 fx: replayed their jump slam ({Names[kind]}) at {d[at + N]:0},{d[at + N + 1]:0},{d[at + N + 2]:0}; "
                                        + $"fx 0x{(nint)fx:x} before ({before}) after ({FxProbe.FxState(fx)}); msg {msg}");
        }
        catch (Exception e) { Win32.Log("p2 fx fire: " + e.Message); }
    }
}
