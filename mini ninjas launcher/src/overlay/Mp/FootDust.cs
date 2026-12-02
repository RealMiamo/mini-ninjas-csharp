using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay.Mp;

/// <summary>
/// The puff of dust under a running ninja's feet, for the remote body.
/// </summary>
/// <remarks>
/// ⚠ THE EVENT TRAVELS, NOT A GUESS FROM SPEED. The engine decides a footfall from the animation
/// (ZFFPlayer slot 205, 0x5d3d60, then the shared emitter 0x51ca30(float strength, int bone)).
/// Each copy watches ITS OWN player's call to 0x51ca30, works out the foot's world point the same
/// way the emitter does (slot 178 bone position, then 0x4f9430 to world), and sends it as an offset
/// from its render position. The other copy replays the emitter's tail at the remote body: the
/// PLAYER's dust template (+0x144) -> 0x502170 -> 0x4f8f60 -> particle object vt+0x164.
/// <para>
/// vt+0x164 is thiscall(aux, pos*, vel*, count, roomByte, 0, colour 0x7f7f7f, -1f, -1f), every
/// value transcribed from 0x51cb4e..0x51cba6. Velocity = ((r-.5)*200, 5, (r-.5)*200).
/// </para>
/// </remarks>
internal static unsafe class FootDust
{
    const uint FN_EMIT = 0x51ca30, FN_TMPL = 0x502170, FN_REF = 0x4f8f60, FN_ROOM = 0x4fa220,
               FN_TO_WORLD = 0x4f9430, GAME_FLAGS = 0x86382c;
    const uint K_SPREAD = 0x7738d0, K_UP = 0x76bc6c, K_SIZE = 0x7672fc, K_COUNT = 0x767c68;
    const int P_TEMPLATE = 0x144, SLOT_BONEPOS = 0x2c8, VT_SPAWN = 0x164, ROOM_BYTE = 0x160;
    const int KEEP = 6;
    const long KEEP_MS = 1000;

    struct Ev { public uint Seq; public float Dx, Dy, Dz, S; public long At; }

    static readonly object _gate = new();
    static readonly List<Ev> _mine = [];
    static uint _seq;
    static readonly Dictionary<int, uint> _seen = [];
    static readonly Random _rng = new();
    static int _sentLog, _playLog;

    public static void Install()
    {
        try
        {
            bool ok = CtxHook.Attach(Mem.Va(FN_EMIT), (IntPtr)(delegate* unmanaged[Cdecl]<Regs*, void>)&OnEmit);
            Win32.Log(ok ? "p2: watching our own foot dust (0x51ca30) — the other copy replays it"
                         : "p2: could NOT watch the foot dust — the remote body stays dust-free");
        }
        catch (Exception e) { Win32.Log("p2 dust: " + e.Message); }
    }

    static bool Plausible(IntPtr p) => (nint)p > 0x10000 && (nint)p < 0x7ff00000;

    /// <summary>Our own player just kicked up dust: remember where, relative to our body.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnEmit(Regs* r)
    {
        try
        {
            var self = (IntPtr)r->Ecx;
            var pb = P2Body.PlayerBodyPublic();
            if (pb == IntPtr.Zero || self != pb) return;
            float strength = CtxHook.ArgF(r, 1);
            int bone = *(int*)CtxHook.Arg(r, 2);
            if (!float.IsFinite(strength) || strength <= 0f) return;

            var pos = stackalloc float[3];
            pos[0] = pos[1] = pos[2] = 0f;
            if (bone >= 0)
            {
                var vt = *(IntPtr**)self;
                ((delegate* unmanaged[Thiscall]<IntPtr, int, float*, void>)vt[SLOT_BONEPOS / 4])(self, bone, pos);
            }
            ((delegate* unmanaged[Thiscall]<IntPtr, float*, void>)Mem.Va(FN_TO_WORLD))(self, pos);
            if (!float.IsFinite(pos[0]) || !float.IsFinite(pos[1]) || !float.IsFinite(pos[2])) return;
            if (!P2Body.MyEntryPos(out var ex, out var ey, out var ez)) return;
            float dx = pos[0] - ex, dy = pos[1] - ey, dz = pos[2] - ez;
            if (MathF.Abs(dx) > 300f || MathF.Abs(dy) > 300f || MathF.Abs(dz) > 300f) return;

            long now = Environment.TickCount64;
            lock (_gate)
            {
                _mine.Add(new Ev { Seq = ++_seq, Dx = dx, Dy = dy, Dz = dz, S = strength, At = now });
                while (_mine.Count > KEEP) _mine.RemoveAt(0);
            }
            if (_sentLog < 3)
            {
                _sentLog++;
                Win32.Log($"p2 dust: our foot dust, bone {bone}, strength {strength:0.###}, offset {dx:0},{dy:0},{dz:0}");
            }
        }
        catch { }
    }

    /// <summary>The recent footfalls, for the position packet: "fd":[seq,dx,dy,dz,s,...].</summary>
    public static void AppendTo(StringBuilder sb)
    {
        lock (_gate)
        {
            long now = Environment.TickCount64;
            bool any = false;
            foreach (var e in _mine)
            {
                if (now - e.At > KEEP_MS) continue;
                sb.Append(any ? "," : ",\"fd\":[");
                any = true;
                sb.Append(e.Seq).Append(',').Append(Json.F(e.Dx)).Append(',').Append(Json.F(e.Dy))
                  .Append(',').Append(Json.F(e.Dz)).Append(',').Append(e.S.ToString("0.#####", System.Globalization.CultureInfo.InvariantCulture));
            }
            if (any) sb.Append(']');
        }
    }

    /// <summary>On the engine step: play every footfall a peer reported that we have not played.</summary>
    public static void Tick(List<Peer> peers, Func<int, (bool ok, float x, float y, float z)> bodyAt)
    {
        foreach (var p in peers)
        {
            var d = p.Dust;
            if (d == null || d.Length < 5) continue;
            uint newest = 0;
            for (int i = 0; i + 4 < d.Length; i += 5) newest = Math.Max(newest, (uint)d[i]);
            if (!_seen.TryGetValue(p.Pid, out var had) || newest < had)
            {
                _seen[p.Pid] = newest;        // first sight (or their copy restarted): no backlog
                continue;
            }
            if (newest == had) continue;
            var (ok, bx, by, bz) = bodyAt(p.Pid);
            if (ok)
                for (int i = 0; i + 4 < d.Length; i += 5)
                    if ((uint)d[i] > had)
                        Play(bx + d[i + 1], by + d[i + 2], bz + d[i + 3], d[i + 4]);
            _seen[p.Pid] = newest;
        }
    }

    /// <summary>`p2 nodust`: the test switch -- does replaying their dust drag our ninja?</summary>
    public static bool Off;

    static void Play(float x, float y, float z, float strength)
    {
        if (Off) return;
        try
        {
            var gf = (IntPtr)(*(uint*)Mem.Va(GAME_FLAGS));
            if (Plausible(gf) && *(byte*)(gf + 0xa20) != 0) return;     // the emitter's own gate
            var pl = P2Body.PlayerBodyPublic();
            if (!Plausible(pl) || !Mem.Readable(pl + P_TEMPLATE, 4)) return;
            var tmpl = (IntPtr)(*(uint*)(pl + P_TEMPLATE));
            if (!Plausible(tmpl)) return;

            uint refv = 0, aux = 0;
            ((delegate* unmanaged[Thiscall]<IntPtr, uint*, uint*, IntPtr>)Mem.Va(FN_TMPL))(tmpl, &refv, &aux);
            if (refv == 0) return;
            var em = ((delegate* unmanaged[Cdecl]<uint, IntPtr>)Mem.Va(FN_REF))(refv);
            if (!Plausible(em) || !Mem.Readable(em, 4)) return;

            var room = ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr>)Mem.Va(FN_ROOM))(pl);
            uint roomByte = Plausible(room) && Mem.Readable(room + ROOM_BYTE, 1) ? *(byte*)(room + ROOM_BYTE) : 0u;

            double spread = *(double*)Mem.Va(K_SPREAD);
            var pos = stackalloc float[3] { x, y, z };
            var vel = stackalloc float[3]
            {
                (float)((_rng.NextDouble() - 0.5) * spread),
                *(float*)Mem.Va(K_UP),
                (float)((_rng.NextDouble() - 0.5) * spread),
            };
            // ⚠ NOT A COUNT: the PDB calls this TIMETYPE (ZParticleController::CreateParticle), and
            // the float the caller passes (0x5a91a3) is OUR game clock [[0x863810]+0x48] / 1024. The
            // sender's clock is another process's; replaying it spawned the puff in its past or
            // future, which is the spray. Our own clock, now, exactly as the engine would.
            var gm = (IntPtr)(*(uint*)Mem.Va(0x863810));
            if (!Plausible(gm) || !Mem.Readable(gm + 0x48, 4)) return;
            float now = (float)(*(int*)(gm + 0x48) * *(double*)Mem.Va(0x767c60));
            int count = (int)(now * *(double*)Mem.Va(K_COUNT));
            float size = *(float*)Mem.Va(K_SIZE);

            var fn = (*(IntPtr**)em)[VT_SPAWN / 4];
            ((delegate* unmanaged[Thiscall]<IntPtr, uint, float*, float*, int, uint, uint, uint, float, float, void>)fn)
                (em, aux, pos, vel, count, roomByte, 0u, 0x7f7f7fu, size, size);
            if (_playLog < 3)
            {
                _playLog++;
                Win32.Log($"p2 dust: played their foot dust at {x:0},{y:0},{z:0} (strength {strength:0.###}, count {count})");
            }
        }
        catch { }
    }
}
