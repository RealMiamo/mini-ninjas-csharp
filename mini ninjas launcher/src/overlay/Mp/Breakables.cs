using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay.Mp;

/// <summary>
/// Barrels, vases, tents -- anything with a ZShotActivate -- break for EVERYONE: the server keeps,
/// per level, what any copy broke, and each copy breaks the same object the game's own way.
/// </summary>
/// <remarks>
/// ⚠ DETECT where the break commits: ZShotActivate::Command (vt 0x7818bc slot 26, 0x5527b0) runs
/// every hit message (ProjectileHit, ExplosionSplash, Collision, TriggerShotActivate) through one
/// damage sum; when the remaining strength (+0x4c) reaches 0 it sets +0x40 = 1 at 0x552a00 and sends
/// the "broken" messages through its owner object (+0x24, the Whole). Hooked at 0x552a12, where the
/// x87 stack is empty again (an fld1 is pending at 0x552a00). ebx = the controller there.
/// <para>
/// ⚠ REPLAY like a save load: ZSaveStateCtrl re-breaks a saved object with 0x4fa030(owner; msg,
/// 0, 0) and msg = TriggerShotActivate ([0x9c7c78]); Command turns that into strength + 1, so the
/// remains, the effect, the sound and the loot chest all happen as in a real break. Nothing of the
/// object is written by hand.
/// </para>
/// <para>
/// ⚠ WHO IS WHO: the Whole's base geom id (0x45be30 on the geom table = pool index + 1), as the
/// shared samurai health uses; the model id (geom +0x68) travels with it and a mismatch is refused.
/// Back: 0x45c0f0(table, id) = the geom, its +0x60 = the object.
/// </para>
/// </remarks>
internal static unsafe class Breakables
{
    const uint HOOK_AT = 0x552a12, CUR_LEVEL = 0x9deb1c, GEOM_TABLE = 0x883ff8, FN_GEOM_ID = 0x45be30,
               FN_GEOM_OF = 0x45c0f0, FN_SEND = 0x4fa030, MSG_TRIGGER = 0x9c7c78, VT_SHOT = 0x7818bc;
    const int CTRL_OWNER = 0x24, CTRL_BROKEN = 0x40, OBJ_GEOM = 0x4, GEOM_OWNER = 0x60, GEOM_PRIM = 0x68;
    const long SETTLE_MS = 3000;                   // a fresh level's objects get to initialise first

    static readonly object _gate = new();
    static readonly List<(uint Id, uint Prim)> _outbox = [];               // broken here, not sent yet
    static readonly Dictionary<uint, uint> _server = [];                   // the server's set for _serverLvl
    static readonly HashSet<uint> _done = [];                              // broken in this copy (either way)
    static readonly HashSet<uint> _replaying = [];                         // ours: not reported back
    static int _serverLvl = int.MinValue, _lvl = int.MinValue;
    static long _levelAt, _askedAt;
    static int _reported, _replayed, _refused, _logs;
    static bool _installed;

    static bool Plausible(IntPtr p) => (nint)p > 0x10000 && (nint)p < 0x7ff00000;
    static uint U32(IntPtr a) => Mem.Readable(a, 4) ? *(uint*)a : 0u;
    static int Level() => Mem.Readable(Mem.Va(CUR_LEVEL), 4) ? *(int*)Mem.Va(CUR_LEVEL) : -1;

    public static void Install()
    {
        if (_installed) return;
        _installed = true;
        try
        {
            bool ok = CtxHook.Attach(Mem.Va(HOOK_AT), (IntPtr)(delegate* unmanaged[Cdecl]<Regs*, void>)&OnBreak);
            Win32.Log(ok ? "breakables: watching breaks (ZShotActivate 0x552a12) -- shared through the server"
                         : "breakables: could NOT hook 0x552a12 -- breaks stay local");
        }
        catch (Exception e) { Win32.Log("breakables: " + e.Message); }
    }

    /// <summary>A ZShotActivate just broke in this copy: note its object for the server.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnBreak(Regs* r)
    {
        try
        {
            var ctrl = (IntPtr)r->Ebx;
            if (!Plausible(ctrl) || !Mem.Readable(ctrl, CTRL_BROKEN + 1)) return;
            if (U32(ctrl) != VT_SHOT && !Rtti.Name(U32(ctrl)).Contains("ShotActivate")) return;
            var obj = (IntPtr)U32(ctrl + CTRL_OWNER);
            if (!Identify(obj, out uint id, out uint prim)) return;
            lock (_gate)
            {
                _done.Add(id);
                if (_replaying.Remove(id)) return;                     // the server's, coming back
                if (_server.ContainsKey(id) && _serverLvl == Level()) return;
                _outbox.Add((id, prim));
            }
        }
        catch { }
    }

    static bool Identify(IntPtr obj, out uint id, out uint prim)
    {
        id = 0; prim = 0;
        if (!Plausible(obj) || !Mem.Readable(obj, OBJ_GEOM + 4)) return false;
        var g = (IntPtr)U32(obj + OBJ_GEOM);
        var tbl = (IntPtr)U32(Mem.Va(GEOM_TABLE));
        if (!Plausible(g) || !Plausible(tbl) || !Mem.Readable(g, 0x70)) return false;
        id = ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, uint>)Mem.Va(FN_GEOM_ID))(tbl, g);
        prim = U32(g + GEOM_PRIM);
        return id != 0;
    }

    /// <summary>The server's set for a level (network thread).</summary>
    public static void FromServer(int lvl, float[] vals)
    {
        lock (_gate)
        {
            if (lvl != _serverLvl) { _server.Clear(); _serverLvl = lvl; }
            for (int i = 0; i + 1 < vals.Length; i += 2)
            {
                if (!float.IsFinite(vals[i]) || !float.IsFinite(vals[i + 1])) continue;
                _server[(uint)vals[i]] = (uint)vals[i + 1];
            }
        }
    }

    /// <summary>On the game thread (the player's step): send ours, break the server's.</summary>
    public static void Tick()
    {
        if (!MpClient.InSession) return;
        long now = Environment.TickCount64;
        int lvl = Level();
        if (lvl != _lvl)
        {
            _lvl = lvl; _levelAt = now; _askedAt = 0;
            lock (_gate) { _done.Clear(); _replaying.Clear(); _outbox.Clear(); }
        }
        if (lvl < 0) return;
        // arrived: ask for what is already broken here (and again now and then, until it answers)
        if (_serverLvl != lvl && now - _askedAt > 2000) { _askedAt = now; MpClient.AskBreaks(lvl); }

        List<(uint Id, uint Prim)>? send = null;
        lock (_gate)
            if (_outbox.Count > 0) { send = [.. _outbox]; _outbox.Clear(); }
        if (send is not null)
        {
            MpClient.SendBreaks(lvl, send);
            _reported += send.Count;
            if (_logs++ < 20) Win32.Log($"breakables: broke {send.Count} here -- sent (ids {string.Join(",", send.Select(s => s.Id))})");
        }

        if (now - _levelAt < SETTLE_MS) return;
        List<(uint Id, uint Prim)> todo = [];
        lock (_gate)
        {
            if (_serverLvl != lvl) return;
            foreach (var (id, prim) in _server)
                if (!_done.Contains(id)) todo.Add((id, prim));
        }
        foreach (var (id, prim) in todo) Replay(id, prim);
    }

    static void Replay(uint id, uint prim)
    {
        lock (_gate) _done.Add(id);                                    // once, whatever happens
        try
        {
            var tbl = (IntPtr)U32(Mem.Va(GEOM_TABLE));
            if (!Plausible(tbl)) return;
            var g = ((delegate* unmanaged[Thiscall]<IntPtr, uint, IntPtr>)Mem.Va(FN_GEOM_OF))(tbl, id);
            if (!Plausible(g) || !Mem.Readable(g, 0x70)) { Refuse(id, "no geom with that id here"); return; }
            if (U32(g + GEOM_PRIM) != prim) { Refuse(id, $"model {U32(g + GEOM_PRIM)} here, {prim} on the server"); return; }
            var obj = (IntPtr)U32(g + GEOM_OWNER);
            if (!Plausible(obj) || !Mem.Readable(obj, OBJ_GEOM + 4) || U32(obj + OBJ_GEOM) != (uint)(nint)g) { Refuse(id, "no object on that geom"); return; }
            uint msg = U32(Mem.Va(MSG_TRIGGER)) & 0xffff;
            if (msg == 0) { Refuse(id, "TriggerShotActivate is not registered"); return; }
            lock (_gate) _replaying.Add(id);
            ((delegate* unmanaged[Thiscall]<IntPtr, uint, IntPtr, IntPtr, void>)Mem.Va(FN_SEND))(obj, msg, IntPtr.Zero, IntPtr.Zero);
            _replayed++;
            if (_logs++ < 20) Win32.Log($"breakables: broke {FxProbe.Describe(g)} (id {id}) -- the server says it is broken");
        }
        catch (Exception e) { Refuse(id, e.Message); }
    }

    static void Refuse(uint id, string why)
    {
        _refused++;
        if (_logs++ < 20) Win32.Log($"breakables: id {id} not broken here -- {why}");
    }

    public static string Status()
    {
        lock (_gate)
            return $"breakables: level {_lvl}, server knows {(_serverLvl == _lvl ? _server.Count.ToString() : "nothing yet")}; "
                 + $"broken here {_done.Count}; sent {_reported}, replayed {_replayed}, refused {_refused}";
    }
}
