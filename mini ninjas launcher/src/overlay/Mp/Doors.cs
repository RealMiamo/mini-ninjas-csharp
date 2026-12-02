using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay.Mp;

/// <summary>
/// Doors open for EVERYONE, the same way: the server keeps, per level, which doors any copy opened
/// and the push that opened them, and each copy opens the same door with the same push.
/// </summary>
/// <remarks>
/// ⚠ ONE MESSAGE IS A WHOLE OPENING. ZDoorController (vt 0x7a7064; proto layout == retail, 96 bytes)
/// Command (slot 26, 0x68cae0) on message 0x806 with data = a float[3] FORCE: if m_bValidDoor (+0x3c)
/// and closed (m_bDoorOpen +0x3d == 0) it sets open, stores the force in m_vOpeningForce (+0x48),
/// derives the swing m_bOpenIn (+0x3e) from the force against the door's own axis (0x4f94d0), writes
/// both to the save table (keys +0x40 / +0x44) and starts the swing (0x68c300). So (door, force) is
/// everything -- open state AND which way -- and replaying the same message reproduces both.
/// Doors never close in play (only a checkpoint load resets one: CheckPointLoad -> 0x68c4c0).
/// <para>
/// Who is who: the door's base object (+0x24) -> its geom id (0x45be30 = pool index + 1), with the
/// model id as a guard -- the breakables' and shared samurai's rule. Controllers are collected as the
/// level sets them up (PostInit2, slot 16, 0x68bfe0) and on any frame update (slot 25, 0x68c210).
/// </para>
/// </remarks>
internal static unsafe class Doors
{
    const uint FN_COMMAND = 0x68cae0, AT_POSTINIT2 = 0x68bfe9, FN_FRAMEUPDATE = 0x68c210, VT_DOOR = 0x7a7064,
               CUR_LEVEL = 0x9deb1c, GEOM_TABLE = 0x883ff8, FN_GEOM_ID = 0x45be30;
    const ushort MSG_OPEN = 0x806;
    const int C_OBJ = 0x24, C_VALID = 0x3c, C_OPEN = 0x3d, C_OPEN_IN = 0x3e, OBJ_GEOM = 0x4, GEOM_PRIM = 0x68;
    const long SETTLE_MS = 3000;

    static readonly object _gate = new();
    static readonly Dictionary<uint, IntPtr> _ctrls = [];                            // door id -> controller (this level)
    static readonly List<(uint Id, uint Prim, float X, float Y, float Z)> _outbox = [];
    static readonly Dictionary<uint, (uint Prim, float X, float Y, float Z)> _server = [];
    static readonly HashSet<uint> _done = [], _replaying = [], _missing = [];
    static int _serverLvl = int.MinValue, _lvl = int.MinValue;
    static long _levelAt, _askedAt;
    static int _sent, _replayed, _refused, _logs;
    static bool _installed;
    static IntPtr _force;

    static bool Plausible(IntPtr p) => (nint)p > 0x10000 && (nint)p < 0x7ff00000;
    static uint U32(IntPtr a) => Mem.Readable(a, 4) ? *(uint*)a : 0u;
    static int Level() => Mem.Readable(Mem.Va(CUR_LEVEL), 4) ? *(int*)Mem.Va(CUR_LEVEL) : -1;

    public static void Install()
    {
        if (_installed) return;
        _installed = true;
        try
        {
            bool a = CtxHook.Attach(Mem.Va(FN_COMMAND), (IntPtr)(delegate* unmanaged[Cdecl]<Regs*, void>)&OnCommand);
            // ⚠ NOT AT ITS ENTRY (2026-11-24): PostInit2 0x68bfe0 calls 0x67a090 within its first 9 bytes and a
            // hook cannot move a call -- it refused, so a closed door was never known on the other copy and
            // the replay skipped it. 0x68bfe9 (push 0 / lea ecx,[eax+0x12b8]) has no call; esi = the controller.
            bool b = CtxHook.Attach(Mem.Va(AT_POSTINIT2), (IntPtr)(delegate* unmanaged[Cdecl]<Regs*, void>)&OnSeenEsi);
            bool c = CtxHook.Attach(Mem.Va(FN_FRAMEUPDATE), (IntPtr)(delegate* unmanaged[Cdecl]<Regs*, void>)&OnSeen);
            Win32.Log(a ? $"doors: watching door openings (ZDoorController 0x68cae0) -- shared through the server; collecting doors {(b && c ? "ok" : $"PARTLY (set-up {b}, frame update {c})")}"
                        : "doors: could NOT hook 0x68cae0 -- doors stay local");
        }
        catch (Exception e) { Win32.Log("doors: " + e.Message); }
    }

    static bool Identify(IntPtr ctrl, out uint id, out uint prim)
    {
        id = 0; prim = 0;
        var obj = (IntPtr)U32(ctrl + C_OBJ);
        if (!Plausible(obj) || !Mem.Readable(obj, OBJ_GEOM + 4)) return false;
        var g = (IntPtr)U32(obj + OBJ_GEOM);
        var tbl = (IntPtr)U32(Mem.Va(GEOM_TABLE));
        if (!Plausible(g) || !Plausible(tbl) || !Mem.Readable(g, 0x70)) return false;
        id = ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, uint>)Mem.Va(FN_GEOM_ID))(tbl, g);
        prim = U32(g + GEOM_PRIM);
        return id != 0;
    }

    static void Remember(IntPtr ctrl)
    {
        if (!Plausible(ctrl) || !Mem.Readable(ctrl, 0x60) || U32(ctrl) != VT_DOOR) return;
        if (!Identify(ctrl, out uint id, out _)) return;
        lock (_gate) _ctrls[id] = ctrl;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnSeen(Regs* r)
    {
        try { Remember((IntPtr)r->Ecx); } catch { }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnSeenEsi(Regs* r)
    {
        try { Remember((IntPtr)r->Esi); } catch { }
    }

    /// <summary>A door is told to open in this copy: note the door and the push for the server.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnCommand(Regs* r)
    {
        try
        {
            ushort msg = (ushort)(*(uint*)CtxHook.Arg(r, 1));
            if (msg != MSG_OPEN) return;
            var ctrl = (IntPtr)r->Ecx;
            if (!Plausible(ctrl) || !Mem.Readable(ctrl, 0x60) || U32(ctrl) != VT_DOOR) return;
            if (*(byte*)(ctrl + C_VALID) == 0 || *(byte*)(ctrl + C_OPEN) != 0) return;     // the engine ignores it too
            var data = *(IntPtr*)CtxHook.Arg(r, 2);
            if (!Plausible(data) || !Mem.Readable(data, 12)) return;
            if (!Identify(ctrl, out uint id, out uint prim)) return;
            var f = (float*)data;
            lock (_gate)
            {
                _ctrls[id] = ctrl;
                _done.Add(id);
                if (_replaying.Remove(id)) return;                                     // the server's, coming back
                _outbox.Add((id, prim, f[0], f[1], f[2]));
            }
        }
        catch { }
    }

    /// <summary>The server's doors for a level: [id, prim, fx, fy, fz, ...] (network thread).</summary>
    public static void FromServer(int lvl, double[] v)
    {
        lock (_gate)
        {
            if (lvl != _serverLvl) { _server.Clear(); _serverLvl = lvl; }
            for (int i = 0; i + 4 < v.Length; i += 5)
            {
                if (!double.IsFinite(v[i]) || !double.IsFinite(v[i + 2]) || !double.IsFinite(v[i + 3]) || !double.IsFinite(v[i + 4])) continue;
                _server[(uint)v[i]] = ((uint)v[i + 1], (float)v[i + 2], (float)v[i + 3], (float)v[i + 4]);
            }
        }
    }

    /// <summary>The player's engine step: send ours, open the server's.</summary>
    public static void Tick()
    {
        if (!MpClient.InSession) return;
        long now = Environment.TickCount64;
        int lvl = Level();
        if (lvl != _lvl)
        {
            _lvl = lvl; _levelAt = now; _askedAt = 0;
            lock (_gate) { _done.Clear(); _replaying.Clear(); _outbox.Clear(); _missing.Clear(); }
        }
        if (lvl < 0) return;
        if (_serverLvl != lvl && now - _askedAt > 2000) { _askedAt = now; MpClient.AskDoors(lvl); }

        List<(uint, uint, float, float, float)>? send = null;
        lock (_gate) if (_outbox.Count > 0) { send = [.. _outbox]; _outbox.Clear(); }
        if (send is not null)
        {
            MpClient.SendDoors(lvl, send);
            _sent += send.Count;
            if (_logs++ < 20) Win32.Log($"doors: opened {send.Count} here -- sent (ids {string.Join(",", send.Select(s => s.Item1))})");
        }

        if (now - _levelAt < SETTLE_MS) return;
        List<(uint Id, uint Prim, float X, float Y, float Z, IntPtr Ctrl)> todo = [];
        lock (_gate)
        {
            if (_serverLvl != lvl) return;
            foreach (var (id, d) in _server)
            {
                if (_done.Contains(id)) continue;
                if (_ctrls.TryGetValue(id, out var c)) todo.Add((id, d.Prim, d.X, d.Y, d.Z, c));
                else if (_missing.Add(id) && _logs++ < 20)
                    Win32.Log($"doors: the server says door {id} is open, but this copy knows no door with that id ({_ctrls.Count} known here)");
            }
        }
        foreach (var t in todo) Open(t.Id, t.Prim, t.X, t.Y, t.Z, t.Ctrl);
    }

    static void Open(uint id, uint prim, float x, float y, float z, IntPtr ctrl)
    {
        lock (_gate) _done.Add(id);
        try
        {
            if (!Plausible(ctrl) || !Mem.Readable(ctrl, 0x60) || U32(ctrl) != VT_DOOR) { Refuse(id, "its controller is gone"); return; }
            if (!Identify(ctrl, out uint nowId, out uint nowPrim) || nowId != id) { Refuse(id, "the controller now belongs to another door"); return; }
            if (nowPrim != prim) { Refuse(id, $"model {nowPrim} here, {prim} on the server"); return; }
            if (*(byte*)(ctrl + C_OPEN) != 0) return;                                  // already open here
            if (_force == IntPtr.Zero) _force = Mem.Alloc(16);
            var f = (float*)_force; f[0] = x; f[1] = y; f[2] = z;
            lock (_gate) _replaying.Add(id);
            ((delegate* unmanaged[Thiscall]<IntPtr, uint, IntPtr, int>)Mem.Va(FN_COMMAND))(ctrl, MSG_OPEN, _force);
            _replayed++;
            if (_logs++ < 20) Win32.Log($"doors: opened door {id} like the server says (force {x:0.##},{y:0.##},{z:0.##}, opens {(*(byte*)(ctrl + C_OPEN_IN) != 0 ? "in" : "out")})");
        }
        catch (Exception e) { Refuse(id, e.Message); }
    }

    static void Refuse(uint id, string why)
    {
        _refused++;
        if (_logs++ < 20) Win32.Log($"doors: door {id} not opened here -- {why}");
    }

    public static string Status()
    {
        lock (_gate)
            return $"doors: level {_lvl}, {_ctrls.Count} door(s) known here, server knows {(_serverLvl == _lvl ? _server.Count.ToString() : "nothing yet")} open; "
                 + $"sent {_sent}, replayed {_replayed}, refused {_refused}";
    }
}
