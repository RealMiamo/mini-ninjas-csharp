using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay.Mp;

/// <summary>
/// RE PROBE (2026-11-24): how does a samurai start its animations? Watches every
/// ZActor::ActivateAnimSegment (vt slot 100, 0x516a80) -- ActivateAnim (slot 101, 0x526400) calls it
/// too -- for ZFFActors, and logs who started which clip with which arguments. Also logs a samurai's
/// locomotion fields (the prototype PDB's ZActor layout, which matches retail) on request.
/// </summary>
/// <remarks>
/// WHY: copying clips at SetBoneFrameBlend (0x525400) barely fired for samurai (0 / ~40 a second
/// against hundreds expected), so samurai animation does not go through it per frame. The prototype
/// signature: ActivateAnimSegment(Animation::Header* clip, int, float, float, float) -> ActiveAnimation*.
/// Locomotion (walk/run cycles) may instead be the actor's own LC fields: +0x474 m_LCDoLocomotion,
/// +0x475 m_LCLocomotionRunning, +0x4a0 m_LCMoveSetNr, +0x4a1 m_LCState, +0x4a4 m_LCMovePhase,
/// +0x4a8 m_LCAnimPhase, +0x4b8 m_LCSpeed, +0x500 m_LCMoveAnim, +0x504 m_LCTransitionAnim.
/// </remarks>
internal static unsafe class SamuraiAnimProbe
{
    const uint HOOK_AT = 0x516a80, VT_ZFFACTOR = 0x78adf4;
    static bool _installed;
    static int _logs, _calls;
    static readonly Dictionary<IntPtr, int> _perActor = [];
    static readonly object _gate = new();

    public static void Install()
    {
        if (_installed) return;
        _installed = true;
        try
        {
            bool ok = CtxHook.Attach(Mem.Va(HOOK_AT), (IntPtr)(delegate* unmanaged[Cdecl]<Regs*, void>)&OnActivate);
            Win32.Log(ok ? "anim probe: watching ZActor::ActivateAnimSegment (0x516a80) for samurai"
                         : "anim probe: could NOT hook 0x516a80");
        }
        catch (Exception e) { Win32.Log("anim probe: " + e.Message); }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnActivate(Regs* r)
    {
        try
        {
            var a = (IntPtr)r->Ecx;
            if ((nint)a < 0x10000 || !Mem.Readable(a, 4) || *(uint*)a != VT_ZFFACTOR) return;
            _calls++;
            lock (_gate) _perActor[a] = _perActor.GetValueOrDefault(a) + 1;
            var clip = *(IntPtr*)CtxHook.Arg(r, 1);
            int i2 = *(int*)CtxHook.Arg(r, 2);
            float f3 = *(float*)CtxHook.Arg(r, 3), f4 = *(float*)CtxHook.Arg(r, 4), f5 = *(float*)CtxHook.Arg(r, 5);
            uint key = P2Body.IsClipPublic(clip) ? P2Body.ClipKeyPublic(clip) : 0;
            // the authority's samurai: every clip it starts is started on the other copies too
            if (key != 0) SamuraiOrders.OnClipStart(a, key, i2, f3, f4, f5);
            if (_logs >= 40) return;
            uint ret = *(uint*)CtxHook.Arg(r, 0);
            uint id = 0;
            foreach (var (ka, kid, _) in EnemyHp.Known()) if (ka == a) { id = kid; break; }
            _logs++;
            Win32.Log($"anim probe: samurai {id} (0x{(nint)a:x}) starts clip 0x{(nint)clip:x} key {key:x8} "
                      + $"{(key != 0 ? $"({*(ushort*)(clip + P2Body.ClipFramesOff)} frames @ {*(ushort*)(clip + P2Body.ClipRateOff)})" : "(not a known clip shape)")} "
                      + $"args {i2}, {f3:0.###}, {f4:0.###}, {f5:0.###} -- from 0x{ret:x}; {Lc(a)}");
        }
        catch { }
    }

    /// <summary>The actor's locomotion fields, for a log line.</summary>
    public static string Lc(IntPtr a)
    {
        if (!Mem.Readable(a + 0x474, 0x94)) return "LC unreadable";
        var mv = *(IntPtr*)(a + 0x500);
        var tr = *(IntPtr*)(a + 0x504);
        string Clip(IntPtr c) => c == IntPtr.Zero ? "0" : P2Body.IsClipPublic(c) ? $"{P2Body.ClipKeyPublic(c):x8}" : $"0x{(nint)c:x}";
        return $"LC do {*(byte*)(a + 0x474)} running {*(byte*)(a + 0x475)} set {*(sbyte*)(a + 0x4a0)} state {*(sbyte*)(a + 0x4a1)} "
               + $"movePhase {*(float*)(a + 0x4a4):0.###} animPhase {*(float*)(a + 0x4a8):0.###} speed {*(float*)(a + 0x4b8):0.#} "
               + $"moveAnim {Clip(mv)} transition {Clip(tr)}";
    }

    public static int CallsFor(IntPtr a) { lock (_gate) return _perActor.GetValueOrDefault(a); }
    public static string Status() => $"anim probe: {_calls} samurai clip start(s) seen, {_perActor.Count} samurai";
}
