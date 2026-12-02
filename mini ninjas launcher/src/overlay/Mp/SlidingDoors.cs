using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay.Mp;

/// <summary>
/// Sliding doors (and every other ONE-SHOT animated prop) move for everyone: the server keeps, per level and
/// in order, which animations any copy started, and each copy starts the same ones the game's own way.
/// </summary>
/// <remarks>
/// ⚠ WHAT A SLIDING DOOR IS (C01's PC04_C01_DojoSlidingDoors, dumped from the level): the group gets
/// 'OpenDoors', its RelayMessageList sends 'AITrigger' to MatPosAnimProxy_Open, and that ZMatPosAnimProxy
/// plays frames 10..20 of the ZMatPosAnim on Door_L_Attach / Door_R_Attach ('CloseDoors' -> the _Close
/// proxy, frames 0..10). The save shrine's doors are a ZMatPosAnim started by 'Activate' from
/// Activator_DoorsOpen. So two starts cover them:
/// <list type="bullet">
/// <item>ZMatPosAnimProxy::Command (vt 0x7a60bc slot 26, 0x686850): msg == AITrigger ([0x9e7864]) ->
/// 0x6865e0 plays its frame range on its anims by DIRECT calls (no Command echo). Needs anims (+0x30).</item>
/// <item>ZMatPosAnim::Command (vt 0x78127c slot 26, 0x54e3a0): msg == its own m_msgActivate (+0x54) ->
/// 0x54db80 starts it.</item>
/// </list>
/// Only NON-LOOPING ones are shared (m_bLoop: anim +0x97, proxy +0x144) -- flags, water wheels and the like
/// loop and are left alone. Replay = the same Command with the same message, so sound, path blockers and
/// timing are the engine's. The SERVER ORDERS the firings (a sequence number per level, a re-fire moves
/// to the end), so open -> close -> open ends the same everywhere.
/// <para>Who is who: kind (0 anim, 1 proxy) + the owner object's geom id (+0x24 -> +4 -> 0x45be30), with
/// the model id as a guard -- the breakables' rule. Controllers are collected at Init (slot 13: anim
/// 0x54e110, proxy 0x686200), on any Command and on any frame update (anim 0x54e6c0, proxy 0x686520).</para>
/// </remarks>
internal static unsafe class SlidingDoors
{
    const uint VT_ANIM = 0x78127c, VT_PROXY = 0x7a60bc,
               ANIM_CMD = 0x54e3a0, ANIM_INIT = 0x54e110, ANIM_FRAME = 0x54e6c0,
               PROXY_CMD = 0x686850, PROXY_INIT = 0x686200, PROXY_FRAME = 0x686520,
               MSG_AITRIGGER = 0x9e7864,
               VT_SQUAD = 0x7acfe4, SQUAD_CMD = 0x69eee0, SQUAD_INIT2 = 0x69f720, SQUAD_FRAME = 0x69f070, MSG_SQUAD_TRIGGER = 0x9e87bc, CUR_LEVEL = 0x9deb1c, GEOM_TABLE = 0x883ff8, FN_GEOM_ID = 0x45be30;
    const int C_OBJ = 0x24, OBJ_GEOM = 0x4, GEOM_PRIM = 0x68,
              ANIM_MSG = 0x54, ANIM_LOOP = 0x97, PROXY_COUNT = 0x30, PROXY_LOOP = 0x144,
              SQUAD_SCRIPT = 0x30, SCRIPT_WAITING = 0xd4;
    const long SETTLE_MS = 3000, LOCAL_GRACE_MS = 6000;

    readonly record struct Key(byte Kind, uint Id);

    static readonly object _gate = new();
    static readonly Dictionary<Key, IntPtr> _ctrls = [];
    static readonly List<(byte Kind, uint Id, uint Prim, uint Msg)> _outbox = [];
    static readonly Dictionary<Key, (uint Prim, uint Msg, long Seq)> _server = [];
    static readonly Dictionary<Key, long> _applied = [];          // the server seq this copy is at, per key
    static readonly Dictionary<Key, long> _firedHere = [];        // started here, not yet seen back from the server
    static readonly HashSet<Key> _missing = [];
    static int _serverLvl = int.MinValue, _lvl = int.MinValue;
    static long _levelAt, _askedAt;
    static int _sent, _replayed, _refused, _logs;
    static bool _installed, _inReplay;

    static bool Plausible(IntPtr p) => (nint)p > 0x10000 && (nint)p < 0x7ff00000;
    static uint U32(IntPtr a) => Mem.Readable(a, 4) ? *(uint*)a : 0u;
    static int Level() => Mem.Readable(Mem.Va(CUR_LEVEL), 4) ? *(int*)Mem.Va(CUR_LEVEL) : -1;

    public static void Install()
    {
        if (_installed) return;
        _installed = true;
        try
        {
            var seen = (IntPtr)(delegate* unmanaged[Cdecl]<Regs*, void>)&OnSeen;
            bool a = CtxHook.Attach(Mem.Va(ANIM_CMD), (IntPtr)(delegate* unmanaged[Cdecl]<Regs*, void>)&OnAnimCommand);
            bool b = CtxHook.Attach(Mem.Va(PROXY_CMD), (IntPtr)(delegate* unmanaged[Cdecl]<Regs*, void>)&OnProxyCommand);
            bool c = CtxHook.Attach(Mem.Va(ANIM_INIT), seen) & CtxHook.Attach(Mem.Va(PROXY_INIT), seen);
            bool d = CtxHook.Attach(Mem.Va(ANIM_FRAME), seen) & CtxHook.Attach(Mem.Va(PROXY_FRAME), seen);
            // ⚠ AND ENEMY SQUADS (the author: "the enemy showing doesn't update before the other player walks up"):
            // the training Tengus are squads woken by the tutorial's timers -- ZSquadScript::Command
            // (vt 0x7acfe4 slot 26, 0x69eee0) on AITrigger ([0x9e87bc]) activates a WAITING squad
            // (its script +0xd4) through 0x69e7b0, then forwards the message to the script.
            bool e = CtxHook.Attach(Mem.Va(SQUAD_CMD), (IntPtr)(delegate* unmanaged[Cdecl]<Regs*, void>)&OnSquadCommand);
            bool f = CtxHook.Attach(Mem.Va(SQUAD_INIT2), seen) & CtxHook.Attach(Mem.Va(SQUAD_FRAME), seen);
            Win32.Log($"sliding doors: watching one-shot animation starts -- anims {a}, proxies {b}, set-up {c}, frame updates {d}; squads {e} (collected {f})");
        }
        catch (Exception e) { Win32.Log("sliding doors: " + e.Message); }
    }

    static byte KindOf(IntPtr ctrl)
    {
        uint vt = U32(ctrl);
        return vt == VT_ANIM ? (byte)0 : vt == VT_PROXY ? (byte)1 : vt == VT_SQUAD ? (byte)2 : (byte)255;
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
        if (!Plausible(ctrl) || !Mem.Readable(ctrl, 0xe0)) return;
        byte k = KindOf(ctrl);
        if (k == 255 || !Identify(ctrl, out uint id, out _)) return;
        lock (_gate) _ctrls[new Key(k, id)] = ctrl;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnSeen(Regs* r)
    {
        try { Remember((IntPtr)r->Ecx); } catch { }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnAnimCommand(Regs* r)
    {
        try
        {
            var ctrl = (IntPtr)r->Ecx;
            if (!Plausible(ctrl) || !Mem.Readable(ctrl, 0xe0) || U32(ctrl) != VT_ANIM) return;
            ushort msg = (ushort)(*(uint*)CtxHook.Arg(r, 1));
            if (msg == 0 || msg != *(ushort*)(ctrl + ANIM_MSG) || *(byte*)(ctrl + ANIM_LOOP) != 0) return;
            if (AlreadyThere(ctrl, 0)) { *(uint*)CtxHook.Arg(r, 1) = 0; return; }
            Note(ctrl, 0, msg);
        }
        catch { }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnProxyCommand(Regs* r)
    {
        try
        {
            var ctrl = (IntPtr)r->Ecx;
            if (!Plausible(ctrl) || !Mem.Readable(ctrl, 0x150) || U32(ctrl) != VT_PROXY) return;
            ushort msg = (ushort)(*(uint*)CtxHook.Arg(r, 1));
            uint trig = U32(Mem.Va(MSG_AITRIGGER)) & 0xffff;
            if (msg == 0 || msg != trig || U32(ctrl + PROXY_COUNT) == 0 || *(byte*)(ctrl + PROXY_LOOP) != 0) return;
            if (AlreadyThere(ctrl, 1)) { *(uint*)CtxHook.Arg(r, 1) = 0; return; }
            Note(ctrl, 1, msg);
        }
        catch { }
    }

    /// <summary>
    /// Is this start the door's CURRENT state already -- the latest the server has for this door, and played
    /// here? Then the local start is dropped (its message zeroed, which Command ignores).
    /// </summary>
    /// <remarks>
    /// ⚠ the author: "if i disconnect then reconnect then walk up to the slide door that i see is open it re-opens
    /// when i get close". The replay opened it, but the trigger in front of it is still armed in the copy
    /// that came back (in a normal game it fires once and is spent), so walking up fired 'OpenDoors' again
    /// and the proxy replayed the slide. "The same door" = the door half a proxy moves (its first target):
    /// the Open and Close proxies of one door share it, so open -> close -> open still works.
    /// </remarks>
    static bool AlreadyThere(IntPtr ctrl, byte kind)
    {
        if (_inReplay) return false;
        if (!Identify(ctrl, out uint id, out _)) return false;
        var me = new Key(kind, id);
        lock (_gate)
        {
            if (_serverLvl != _lvl || !_server.TryGetValue(me, out var mine)) return false;
            if (!_applied.TryGetValue(me, out var at) || at < mine.Seq) return false;     // not played here yet
            var door = DoorOf(ctrl, kind, id);
            foreach (var (k, s) in _server)
            {
                if (k == me || s.Seq <= mine.Seq) continue;
                if (_ctrls.TryGetValue(k, out var c) && DoorOf(c, k.Kind, k.Id) == door) return false;   // something newer on this door
            }
        }
        if (_logs++ < 30) Win32.Log($"sliding doors: {Kind(kind)} {id} is already in that state (the server's latest) -- the local re-start is dropped");
        return true;
    }

    /// <summary>The door a start belongs to: an anim is its own door; a proxy's door is the first anim it moves.</summary>
    static uint DoorOf(IntPtr ctrl, byte kind, uint id)
    {
        if (kind != 1) return id;
        try
        {
            if (U32(ctrl + PROXY_COUNT) == 0) return id;
            var anim = (IntPtr)U32(ctrl + PROXY_COUNT + 4);
            return Plausible(anim) && Mem.Readable(anim, 0x30) && Identify(anim, out uint aid, out _) ? aid : id;
        }
        catch { return id; }
    }

    /// <summary>Is this squad still waiting to be woken (its script +0xd4)?</summary>
    static bool SquadWaiting(IntPtr squad)
    {
        var sc = (IntPtr)U32(squad + SQUAD_SCRIPT);
        return Plausible(sc) && Mem.Readable(sc + SCRIPT_WAITING, 1) && *(byte*)(sc + SCRIPT_WAITING) != 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnSquadCommand(Regs* r)
    {
        try
        {
            var ctrl = (IntPtr)r->Ecx;
            if (!Plausible(ctrl) || !Mem.Readable(ctrl, 0xe0) || U32(ctrl) != VT_SQUAD) return;
            ushort msg = (ushort)(*(uint*)CtxHook.Arg(r, 1));
            uint trig = U32(Mem.Va(MSG_SQUAD_TRIGGER)) & 0xffff;
            if (msg == 0 || msg != trig || !SquadWaiting(ctrl)) return;        // only a WAKE-UP is shared
            Note(ctrl, 2, msg);
        }
        catch { }
    }

    static void Note(IntPtr ctrl, byte kind, uint msg)
    {
        if (!Identify(ctrl, out uint id, out uint prim)) return;
        var key = new Key(kind, id);
        lock (_gate)
        {
            _ctrls[key] = ctrl;
            if (_inReplay) return;                                  // the server's, being played here
            _firedHere[key] = Environment.TickCount64;
            _outbox.Add((kind, id, prim, msg));
        }
    }

    /// <summary>The server's ordered firings for a level: [kind, id, prim, msg, seq, ...] (network thread).</summary>
    public static void FromServer(int lvl, double[] v)
    {
        lock (_gate)
        {
            if (lvl != _serverLvl) { _server.Clear(); _serverLvl = lvl; }
            for (int i = 0; i + 4 < v.Length; i += 5)
            {
                if (!double.IsFinite(v[i]) || !double.IsFinite(v[i + 4])) continue;
                var key = new Key((byte)v[i], (uint)v[i + 1]);
                long seq = (long)v[i + 4];
                if (!_server.TryGetValue(key, out var had) || had.Seq < seq)
                    _server[key] = ((uint)v[i + 2], (uint)v[i + 3], seq);
            }
        }
    }

    /// <summary>The player's engine step: send ours, play the server's in order.</summary>
    public static void Tick()
    {
        if (!MpClient.InSession) return;
        long now = Environment.TickCount64;
        int lvl = Level();
        if (lvl != _lvl)
        {
            _lvl = lvl; _levelAt = now; _askedAt = 0;
            lock (_gate) { _applied.Clear(); _firedHere.Clear(); _outbox.Clear(); _missing.Clear(); }
        }
        if (lvl < 0) return;
        if (_serverLvl != lvl && now - _askedAt > 2000) { _askedAt = now; MpClient.AskAnims(lvl); }

        List<(byte, uint, uint, uint)>? send = null;
        lock (_gate) if (_outbox.Count > 0) { send = [.. _outbox]; _outbox.Clear(); }
        if (send is not null)
        {
            MpClient.SendAnims(lvl, send);
            _sent += send.Count;
            if (_logs++ < 30) Win32.Log($"sliding doors: started {send.Count} one-shot animation(s) here -- sent ({string.Join(",", send.Select(s => (Kind(s.Item1) + " ") + s.Item2))})");
        }

        if (now - _levelAt < SETTLE_MS) return;
        List<(Key Key, uint Prim, uint Msg, long Seq, IntPtr Ctrl)> todo = [];
        lock (_gate)
        {
            if (_serverLvl != lvl) return;
            foreach (var (key, s) in _server)
            {
                long at = _applied.TryGetValue(key, out var a0) ? a0 : 0;
                if (s.Seq <= at) continue;
                // our own start, coming back with its number: adopt it, nothing to play
                if (_firedHere.TryGetValue(key, out var t) && now - t < LOCAL_GRACE_MS) { _applied[key] = s.Seq; _firedHere.Remove(key); continue; }
                if (_ctrls.TryGetValue(key, out var c)) todo.Add((key, s.Prim, s.Msg, s.Seq, c));
                else if (_missing.Add(key) && _logs++ < 30)
                    Win32.Log($"sliding doors: the server says {Kind(key.Kind)} {key.Id} started, but this copy knows none with that id ({_ctrls.Count} known)");
            }
        }
        foreach (var t in todo.OrderBy(t => t.Seq)) Play(t.Key, t.Prim, t.Msg, t.Seq, t.Ctrl);
    }

    static void Play(Key key, uint prim, uint msg, long seq, IntPtr ctrl)
    {
        lock (_gate) _applied[key] = seq;                            // once, whatever happens
        try
        {
            if (!Plausible(ctrl) || !Mem.Readable(ctrl, 0xe0) || KindOf(ctrl) != key.Kind) { Refuse(key, "its controller is gone"); return; }
            if (!Identify(ctrl, out uint nowId, out uint nowPrim) || nowId != key.Id) { Refuse(key, "the controller now belongs to something else"); return; }
            if (nowPrim != prim) { Refuse(key, $"model {nowPrim} here, {prim} on the server"); return; }
            if (key.Kind == 2 && !SquadWaiting(ctrl)) return;               // already awake here
            uint fn = key.Kind == 2 ? SQUAD_CMD : key.Kind == 1 ? PROXY_CMD : ANIM_CMD;
            _inReplay = true;
            try { ((delegate* unmanaged[Thiscall]<IntPtr, uint, IntPtr, int>)Mem.Va(fn))(ctrl, msg, IntPtr.Zero); }
            finally { _inReplay = false; }
            _replayed++;
            if (_logs++ < 30) Win32.Log($"sliding doors: started {Kind(key.Kind)} {key.Id} like the server says (message 0x{msg:x}, #{seq})");
        }
        catch (Exception e) { Refuse(key, e.Message); }
    }

    static string Kind(byte k) => k switch { 0 => "anim", 1 => "proxy", 2 => "squad", _ => "?" };

    static void Refuse(Key key, string why)
    {
        _refused++;
        if (_logs++ < 30) Win32.Log($"sliding doors: {Kind(key.Kind)} {key.Id} not started here -- {why}");
    }

    public static string Status()
    {
        lock (_gate)
            return $"sliding doors: level {_lvl}, {_ctrls.Count} animation controller(s) known, server has {(_serverLvl == _lvl ? _server.Count.ToString() : "nothing yet")}; "
                 + $"sent {_sent}, replayed {_replayed}, refused {_refused}";
    }
}
