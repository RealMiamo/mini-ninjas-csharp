using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay.Console;

/// <summary>
/// Every time slow-down and time stop in the game, in one place: the inventory wheel, Hiro's time
/// warp, scroll powers, and anything else that bends game speed.
/// </summary>
/// <remarks>
/// ⚠ NOT A SWITCH OF ITS OWN. It follows <c>slowdown off</c>, because that is how the author wants it:
/// "i just want it too be 1 command whitch is slowdown off". <see cref="Slowdown.Set"/> calls
/// <see cref="Apply"/>, and <c>slowdown show</c> prints <see cref="ShowSeen"/>.
/// <para>
/// ⚠ ONE SETTER BEHIND ALL OF THEM, and it is named. The prototype PDB says Hiro's special is a
/// <c>ZNinjaKujiMagicTimeWarp</c> and that what it drives is
/// <c>ZSysInterface::Set_TimeMultiplier</c> — a plain member, not a virtual, so it could not be
/// found by vtable slot. But struct layouts carry over from the prototype, and ZSysInterface's is:
/// </para>
/// <code>
///   +0xB14  m_fTimeMultiplier_override   float
///   +0xB18  m_fTimeMultiplier            float
///   +0xB1C  m_iTimeMultiplier_Locked     uchar
/// </code>
/// <para>
/// so the retail code was found by those offsets alone, and every match lined up with the
/// prototype's order:
/// </para>
/// <code>
///   0x43df40  Set_TimeMultiplier   float __thiscall(float): push ecx / cmp byte [ecx+0xB1C],0 /
///                                  fld [ecx+0xB18] (old value, returned) / jne skip /
///                                  fld [esp+8] / fstp [ecx+0xB18] / ... / ret 4
///   0x43df70  Get_TimeMultiplier   fld [ecx+0xB18]; ret         (the one unique match)
///   0x43df80  Reset_..._Lock       mov byte [ecx+0xB1C],0; ret
///   ctor      ...                  mov [0x863810], esi          ← the SINGLETON is [0x863810]
/// </code>
/// <para>
/// 50 places in the exe call the setter — around the player code (the inventory wheel, the time
/// warp), around the magic and ability code, a handful elsewhere — plus the per-frame override
/// easer at 0x44c900, which also applies its value through the setter. So hooking this one function
/// removes every slow-down at its source and names who asked.
/// </para>
/// <para>
/// ⚠ THE ARGUMENT IS REWRITTEN, NOTHING ELSE. A request below 1.0 has its one float argument set
/// to 1.0 before the function runs — the same trick the camera FOV fix uses. The lock test, the
/// store and the return of the old value are the engine's own. The Frida console had to HUNT for
/// the value by behaviour and records that a wrong heap guess killed the game; nothing is guessed.
/// </para>
/// </remarks>
internal static unsafe class TimeScale
{
    const uint FN_SET_TIME_MULTIPLIER = 0x43df40;
    const uint SYS_INTERFACE = 0x863810;
    const int O_MULTIPLIER = 0xB18;
    const int O_OVERRIDE = 0xB14;
    const int O_LOCKED = 0xB1C;

    // ⚠ THE INVENTORY DOES NOT SLOW TIME, IT PAUSES THE SCENE. Every inventory caller of the
    // setter asks for x1 and then calls ZEngineDataBase::PauseScene(bool) right after it, in
    // open/close pairs (pause 1 on open, 0 on close). `slowdown off` typed WITH the inventory open
    // worked only because Slowdown.Resume clears the paused byte by hand; the next open paused it
    // again, because these callers never go through the menu's PauseEngine getter.
    const uint FN_PAUSE_SCENE = 0x4540a0;
    // 0x66ff8e..0x6701ae: inventory open/close pairs; 0x6710ea/0x6711fb/0x6712b2: the
    // "InventoryInfoBox" popups; 0x671b95: the AncientScroll picture popup. All in this range.
    const uint UI_PAUSE_FROM = 0x66ff00, UI_PAUSE_TO = 0x672000;
    static bool _pauseOn;
    static readonly HashSet<uint> _pauseSeen = [];

    static bool _remove;
    static bool _on;

    sealed class Caller
    {
        public uint Site;
        public float Last, Lowest = float.MaxValue;
        public long Count, Neutralised;
        public int SlowLogged;
    }

    static readonly object _gate = new();
    static readonly Dictionary<uint, Caller> _seen = [];

    public static void Install()
    {
        try
        {
            _on = CtxHook.Attach(Mem.Va(FN_SET_TIME_MULTIPLIER),
                                 (IntPtr)(delegate* unmanaged[Cdecl]<Regs*, void>)&OnSet);
            Win32.Log(_on
                ? $"time: watching Set_TimeMultiplier (0x{FN_SET_TIME_MULTIPLIER:x}) — every slow-down "
                  + "and time stop goes through it; `slowdown off` takes them out"
                : "time: could not hook Set_TimeMultiplier — slow-downs are untouched");
        }
        catch (Exception e) { Win32.Log("time: " + e.Message); }

        try
        {
            _pauseOn = CtxHook.Attach(Mem.Va(FN_PAUSE_SCENE),
                                      (IntPtr)(delegate* unmanaged[Cdecl]<Regs*, void>)&OnPause);
            Win32.Log(_pauseOn
                ? $"time: watching PauseScene (0x{FN_PAUSE_SCENE:x}) — the inventory and scroll "
                  + "popups pause the scene through it; `slowdown off` takes those out"
                : "time: could not hook PauseScene — the inventory still stops the world");
        }
        catch (Exception e) { Win32.Log("time: pause hook " + e.Message); }
    }

    /// <summary>The game is about to pause (1) or unpause (0) the whole scene.</summary>
    /// <remarks>
    /// Only a PAUSE from the inventory/scroll UI range is turned into an unpause. Other callers
    /// (dialogs, the window manager, loading) are logged once and left alone: what they are is
    /// not proven, and a load that cannot pause is a worse bug than a menu that does.
    /// </remarks>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnPause(Regs* r)
    {
        try
        {
            byte* arg = (byte*)CtxHook.Arg(r, 1);
            uint site = *(uint*)(r->EspAtSave + 4) - 5;
            bool ui = site >= UI_PAUSE_FROM && site < UI_PAUSE_TO;
            bool take = _remove && ui && *arg != 0;
            lock (_gate)
                if (_pauseSeen.Add(site * 2 + (*arg != 0 ? 1u : 0u)))
                    Win32.Log($"time: 0x{site:x} pauses the scene ({*arg})"
                              + (take ? " — taken out (inventory/scroll UI)" : ui ? "" : " — not UI, left alone"));
            if (take) *arg = 0;
        }
        catch { }
    }

    /// <summary>
    /// The game is about to set its time multiplier.
    /// </summary>
    /// <remarks>
    /// ⚠ IT MUST NOT THROW AND MUST STAY SMALL: it is entered from a hand-written stub on the game's
    /// own thread. The return address is the caller (EspAtSave + 4, since the stub's pushfd sits
    /// four bytes below the entry esp), and argument 1 is the requested multiplier.
    /// </remarks>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnSet(Regs* r)
    {
        try
        {
            float want = CtxHook.ArgF(r, 1);
            uint site = *(uint*)(r->EspAtSave + 4) - 5;     // the call instruction itself
            bool neutralise = _remove && float.IsFinite(want) && want < 1.0f;
            lock (_gate)
            {
                if (!_seen.TryGetValue(site, out var c)) _seen[site] = c = new Caller { Site = site };
                c.Last = want;
                if (want < c.Lowest) c.Lowest = want;
                c.Count++;
                if (neutralise) c.Neutralised++;
                // ⚠ ALSO THE FIRST SLOW REQUEST, not only the first call: every caller seen last
                // run opened with x1, so a log of first calls showed nothing slowing at all.
                bool firstSlow = want < 1.0f && c.Lowest == want && c.SlowLogged++ == 0;
                if (c.Count == 1 || firstSlow)
                    Win32.Log($"time: 0x{site:x} asks for x{want:0.###}"
                              + (neutralise ? " — taken out (set to x1)" : ""));
            }
            if (neutralise) CtxHook.SetArgF(r, 1, 1.0f);
        }
        catch { }
    }

    /// <summary>Called by Slowdown.Set: take the slow-downs out (true) or give them back.</summary>
    public static void Apply(bool remove)
    {
        _remove = remove;
        // ⚠ AND PUT THE CLOCK BACK RIGHT NOW. Turning this on while the inventory is open would
        // otherwise leave the world frozen until the next request -- the multiplier already sits at
        // the value the wheel set. Not if the engine has locked it: that is its own decision.
        if (!remove) return;
        try
        {
            var sys = (IntPtr)(*(uint*)Mem.Va(SYS_INTERFACE));
            if ((nint)sys > 0x10000 && Mem.Readable(sys + O_MULTIPLIER, 8)
                && *(byte*)(sys + O_LOCKED) == 0)
            {
                float* m = (float*)(sys + O_MULTIPLIER);
                if (*m < 1.0f) *m = 1.0f;
            }
        }
        catch { }
    }

    /// <summary>The lines `slowdown show` prints: the live clock and what has bent time.</summary>
    public static void ShowSeen()
    {
        if (!_on) { DevConsole.Log("  (the time hook is NOT installed)"); return; }
        try
        {
            var sys = (IntPtr)(*(uint*)Mem.Va(SYS_INTERFACE));
            if ((nint)sys > 0x10000 && Mem.Readable(sys + O_OVERRIDE, 12))
                DevConsole.Log($"  game speed now x{*(float*)(sys + O_MULTIPLIER):0.###}"
                               + $" (override x{*(float*)(sys + O_OVERRIDE):0.###}"
                               + $", locked {*(byte*)(sys + O_LOCKED)})");
        }
        catch { }

        List<Caller> list;
        lock (_gate) list = [.. _seen.Values.OrderBy(c => c.Site)];
        if (list.Count == 0) { DevConsole.Log("  nothing has changed game speed yet this session"); return; }
        DevConsole.Log($"  {list.Count} place(s) in the game have asked to change its speed:");
        foreach (var c in list)
            DevConsole.Log($"    0x{c.Site:x}  lowest x{c.Lowest:0.###}  last x{c.Last:0.###}"
                           + $"  {c.Count} time(s){(c.Neutralised > 0 ? $", {c.Neutralised} taken out" : "")}");
    }
}
