using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay.Console;

/// <summary>
/// Keeps the game running when its window is not the one in front.
/// </summary>
/// <remarks>
/// Measured while building the session server: the focused copy runs at ~98% of a core and an
/// unfocused one drops to 0.4% — the game stops dead when it is deactivated. That makes two
/// windows useless for co-op, and single player it means alt-tabbing freezes the world.
/// <para>
/// The decision is driven by the ordinary Windows messages, so the window procedure is subclassed
/// and the four deactivations are turned into <c>WM_NULL</c> on the way in. The game never learns
/// it lost focus; everything else reaches it untouched, and a copy that IS focused behaves exactly
/// as before.
/// </para>
/// <para>
/// ⚠ SUBCLASSING, NOT AN INLINE HOOK. The Frida version hooked the procedure's code because that
/// is what Frida does; from inside the process the window procedure is a pointer Windows will swap
/// for us, so <c>SetWindowLongW(GWL_WNDPROC)</c> does the same job with nothing patched and an
/// exact undo. It also catches both routes a focus change arrives by: the message pump AND the
/// <c>SendMessage</c> that goes straight to the procedure, which is the one the pump never sees.
/// </para>
/// <para>
/// ⚠ WINDOWED ONLY, ON PURPOSE. A fullscreen D3D9 device owns the display: swallowing its
/// deactivation tells the game to keep presenting to a screen the user has just alt-tabbed away
/// from, and what happens then is the driver's business, not ours. The device's own
/// <c>Windowed</c> flag is read at creation (<see cref="D3D9Hook.Windowed"/>) and in fullscreen
/// this politely declines and says why — the menu-pause half of `disable slowdown`, which is the
/// half that matters single player, is not affected.
/// </para>
/// <para>
/// ⚠ THE CURSOR HAS TO BE GATED TOO, because it is one object for the whole desktop. The game
/// clips the cursor into its own window and re-centres it every frame; a copy that keeps running
/// in the background therefore drags the cursor out of the window the person is actually playing,
/// and with two copies up they fight over it half a second at a time. So while this copy is not
/// the one in front, its <c>ClipCursor</c>, <c>SetCursorPos</c> and <c>SetForegroundWindow</c> are
/// answered with success and not performed — through ninja.exe's own import slots, so nothing else
/// in the process is affected.
/// </para>
/// <para>
/// ⚠ THE FIRST CLIP AFTER LOSING FOCUS IS TURNED INTO A RELEASE, not skipped. Skipping leaves the
/// clip the game set while it WAS in front, so the cursor stays trapped in a window nobody is
/// using — which is what alt-tabbing out of a clipped game feels like. One release at the moment
/// focus is lost fixes that, and costs the other copy nothing because the copy in front re-clips
/// every frame anyway.
/// </para>
/// </remarks>
internal static unsafe class BackgroundPlay
{
    const int GWL_WNDPROC = -4;
    const uint WM_NULL = 0x0000, WM_ACTIVATE = 0x0006, WM_KILLFOCUS = 0x0008,
               WM_ACTIVATEAPP = 0x001C, WM_NCACTIVATE = 0x0086;

    static IntPtr _hwnd, _orig;
    static IntPtr _found;

    /// <summary>Is the game currently told to keep playing in the background?</summary>
    public static bool On => _orig != IntPtr.Zero;

    /// <summary>Why it is not on, when it is not.</summary>
    public static string Reason { get; private set; } = "";

    static bool _wanted;
    static int _tries;

    /// <summary>
    /// Try again from the frame tick, because the window does not exist when this is first asked
    /// for.
    /// </summary>
    /// <remarks>
    /// ⚠ MEASURED: the hooks go in while the process is still suspended and the game creates its
    /// device 2.7 seconds later, so the first attempt has no window to subclass and logged "the
    /// game window was not found yet" — a switch that reported itself on and did nothing. The
    /// frame tick only runs once a device exists, so by definition the window is there by then;
    /// the attempt count is a backstop so a genuinely impossible case does not retry forever.
    /// </remarks>
    public static void Retry()
    {
        if (!_wanted || On || _tries > 120) return;
        _tries++;
        if (Enable(out var why)) Win32.Log("background play: on (window ready)");
        else if (_tries == 120) Win32.Log("background play: giving up — " + why);
    }

    public static bool Enable(out string why)
    {
        why = "";
        _wanted = true;
        if (On) return true;

        if (D3D9Hook.DeviceMade && !D3D9Hook.Windowed)
        {
            // ⚠ A PERMANENT NO, so it is not retried: the device is fullscreen for this run.
            _wanted = false;
            why = Reason = "the game is fullscreen; this part needs a window (the menu pause is still removed)";
            return false;
        }

        var w = GameWindow();
        if (w == IntPtr.Zero) { why = Reason = "the game window was not found yet, try again in a second"; return false; }

        delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, IntPtr> mine = &Proc;
        var prev = SetWindowLongW(w, GWL_WNDPROC, (IntPtr)mine);
        if (prev == IntPtr.Zero)
        {
            why = Reason = "Windows refused to replace the window procedure";
            return false;
        }
        _hwnd = w;
        _orig = prev;
        Reason = "";
        Win32.Log($"background play: window 0x{w:x} subclassed (was 0x{prev:x})");
        GateCursor();
        return true;
    }

    // ── the cursor, which belongs to the desktop and not to us ──────────────────────────────
    static IntPtr _origClip, _origSetPos, _origForeground;
    static bool _released;

    /// <remarks>
    /// ⚠ THE IMPORT SLOTS STAY PATCHED FOR THE REST OF THE RUN, even when the switch is turned
    /// off again: the detours ask <see cref="InFront"/>, which is true whenever the game is the
    /// window in front, and they also return early when the switch is off. Putting a slot back
    /// while another thread is inside the call is a race with nothing to gain — a detour that
    /// forwards everything costs one comparison.
    /// </remarks>
    static void GateCursor()
    {
        if (_origClip != IntPtr.Zero) return;
        var clip = Mem.IatSlot("USER32.dll", "ClipCursor");
        var pos = Mem.IatSlot("USER32.dll", "SetCursorPos");
        var fore = Mem.IatSlot("USER32.dll", "SetForegroundWindow");
        if (clip != null)
        {
            _origClip = *clip;
            delegate* unmanaged[Stdcall]<IntPtr, int> mine = &ClipDetour;
            Mem.WritePtr(clip, (IntPtr)mine);
        }
        if (pos != null)
        {
            _origSetPos = *pos;
            delegate* unmanaged[Stdcall]<int, int, int> mine = &SetPosDetour;
            Mem.WritePtr(pos, (IntPtr)mine);
        }
        if (fore != null)
        {
            _origForeground = *fore;
            delegate* unmanaged[Stdcall]<IntPtr, int> mine = &ForegroundDetour;
            Mem.WritePtr(fore, (IntPtr)mine);
        }
        Win32.Log($"background play: cursor gated (clip={clip != null}, pos={pos != null}, fore={fore != null})");
        StartCursorWatch();
    }

    /// <summary>
    /// Let the cursor go when this copy is not the one being used, even if the game never asks.
    /// </summary>
    /// <remarks>
    /// ⚠ THE RELEASE-ON-FOCUS-LOSS RULE NEEDS THE GAME TO CALL ClipCursor. A copy that has
    /// stopped drawing - gone black, waiting on something - makes no more calls at all, so the
    /// clip it set while it was in front stays, and the mouse is trapped in a dead window with no
    /// way to reach the other copy. This thread is not the render thread, so it still runs when
    /// that one does not, and it only ever LETS GO: the copy in front re-clips every frame.
    /// </remarks>
    static void StartCursorWatch()
    {
        if (_watching || _origClip == IntPtr.Zero) return;
        _watching = true;
        new Thread(() =>
        {
            while (true)
            {
                try
                {
                    // a copy that is not in front must let go, and a WINDOWED copy must let go
                    // whatever it is doing — the watchdog is the only one left when the game has
                    // stopped calling anything at all
                    if ((!InFront() || InAWindow) && GetClipCursor(out var clip))
                    {
                        // tighter than the whole desktop means something is holding it
                        int vx = GetSystemMetrics(SM_XVIRTUALSCREEN), vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
                        int vw = GetSystemMetrics(SM_CXVIRTUALSCREEN), vh = GetSystemMetrics(SM_CYVIRTUALSCREEN);
                        bool held = clip.Left > vx || clip.Top > vy ||
                                    clip.Right < vx + vw || clip.Bottom < vy + vh;
                        if (held)
                        {
                            var orig = (delegate* unmanaged[Stdcall]<IntPtr, int>)_origClip;
                            orig(IntPtr.Zero);
                            Win32.Log("background play: the cursor was being held — let go");
                        }
                    }
                }
                catch { }
                Thread.Sleep(500);
            }
        })
        { IsBackground = true, Name = "mn-cursor-watch" }.Start();
    }
    static bool _watching;

    struct CLIPRECT { public int Left, Top, Right, Bottom; }
    const int SM_XVIRTUALSCREEN = 76, SM_YVIRTUALSCREEN = 77,
              SM_CXVIRTUALSCREEN = 78, SM_CYVIRTUALSCREEN = 79;

    [DllImport("user32.dll")] static extern bool GetClipCursor(out CLIPRECT r);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);

    /// <summary>
    /// Is the game in a window rather than filling the screen?
    /// </summary>
    /// <remarks>
    /// Whoever decided it - main.ini, or the overlay forcing it for a second copy - the answer
    /// that matters is the device's, because that is what makes the cursor's confinement wrong.
    /// </remarks>
    static bool InAWindow
    {
        get
        {
            try { return D3D9Hook.DeviceMade && D3D9Hook.Windowed; }
            catch { return Options.ForceWindowed || Options.TileCount > 1; }
        }
    }

    /// <summary>Is this copy the window the person is actually using?</summary>
    static bool InFront()
    {
        try
        {
            if (!On) return true;                       // switch off: change nothing
            var mine = _hwnd != IntPtr.Zero ? _hwnd : D3D9Hook.GameWindow;
            if (mine == IntPtr.Zero) return true;       // before our window exists, change nothing
            var fg = GetForegroundWindow();
            return fg == IntPtr.Zero || fg == mine;
        }
        catch { return true; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int ClipDetour(IntPtr rect)
    {
        var orig = (delegate* unmanaged[Stdcall]<IntPtr, int>)_origClip;
        try
        {
            // ⚠ A WINDOWED COPY MUST NEVER TRAP THE MOUSE, even while it is the one in front.
            // The game clips the cursor into its own window every frame, which is right for
            // fullscreen and wrong here: with a window on a desktop it means you cannot reach
            // anything else without closing the game. The author: "i need too be able too click windows
            // button too go out of the window", and later "my mouse is stuck in the window".
            //
            // ⚠ ASK THE DEVICE, NOT THE OPTIONS. A copy is windowed whenever main.ini says so,
            // which is how the session server does it - and that copy was never given the
            // `windowed` switch, so keying off the switch left exactly that case trapping the
            // mouse. The device knows what it actually is.
            if (InAWindow)
            {
                if (_released) return 1;
                _released = true;
                Win32.Log("background play: windowed — the cursor is left free to leave the window");
                return orig(IntPtr.Zero);
            }

            if (!InFront())
            {
                if (_released) return 1;                 // already let go of it
                _released = true;
                return orig(IntPtr.Zero);                // release once, then leave it alone
            }
            _released = false;
        }
        catch { }
        return orig(rect);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int SetPosDetour(int x, int y)
    {
        // ⚠ THE RE-CENTRING IS WHAT PULLS THE POINTER BACK. The game puts the cursor back in the
        // middle of its window every frame; in a window that drags the pointer away the moment you
        // try to leave. The game reads the mouse through DirectInput, not through this call, so
        // looking around is unaffected.
        try { if (!InFront() || InAWindow) return 1; } catch { }
        return ((delegate* unmanaged[Stdcall]<int, int, int>)_origSetPos)(x, y);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int ForegroundDetour(IntPtr hwnd)
    {
        try { if (!InFront()) return 1; } catch { }
        return ((delegate* unmanaged[Stdcall]<IntPtr, int>)_origForeground)(hwnd);
    }

    public static bool Disable()
    {
        _wanted = false;
        if (!On) return false;
        SetWindowLongW(_hwnd, GWL_WNDPROC, _orig);
        Win32.Log("background play: window procedure put back");
        _orig = IntPtr.Zero;
        _hwnd = IntPtr.Zero;
        Reason = "";
        return true;
    }

    /// <remarks>
    /// ⚠ MUST NOT THROW AND MUST ALWAYS CHAIN. This runs for every message the game receives,
    /// including while it is still starting up: anything that escapes here, or any message that
    /// does not reach the original procedure, takes the window with it.
    /// </remarks>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static IntPtr Proc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            uint w = (uint)(nint)wParam;
            bool leaving = msg switch
            {
                WM_KILLFOCUS => true,
                WM_ACTIVATE => (w & 0xffff) == 0,
                WM_ACTIVATEAPP => w == 0,
                WM_NCACTIVATE => w == 0,
                _ => false,
            };
            if (leaving) msg = WM_NULL;
        }
        catch { }
        return CallWindowProcW(_orig, hwnd, msg, wParam, lParam);
    }

    /// <summary>The game's own window: the one the device was created on, else ours by pid.</summary>
    static IntPtr GameWindow()
    {
        if (D3D9Hook.GameWindow != IntPtr.Zero) return D3D9Hook.GameWindow;
        _found = IntPtr.Zero;
        try
        {
            delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int> cb = &OnWindow;
            EnumWindows((IntPtr)cb, IntPtr.Zero);
        }
        catch { }
        return _found;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int OnWindow(IntPtr hwnd, IntPtr _)
    {
        try
        {
            if (_found != IntPtr.Zero) return 0;
            GetWindowThreadProcessId(hwnd, out var pid);
            if (pid != Win32.GetCurrentProcessId() || !IsWindowVisible(hwnd)) return 1;
            // ⚠ skip a dialog: a message box is visible and ours, and subclassing it would do
            // nothing for the game and break the box.
            var cls = stackalloc char[64];
            int n = GetClassNameW(hwnd, cls, 64);
            if (n == 6 && cls[0] == '#' && cls[1] == '3' && cls[2] == '2' && cls[3] == '7') return 1;
            _found = hwnd;
            return 0;
        }
        catch { return 0; }
    }

    [DllImport("user32.dll")]
    static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", SetLastError = true)]
    static extern IntPtr SetWindowLongW(IntPtr hwnd, int index, IntPtr value);
    [DllImport("user32.dll")]
    static extern IntPtr CallWindowProcW(IntPtr prev, IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")]
    static extern int EnumWindows(IntPtr cb, IntPtr param);
    [DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")]
    static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetClassNameW(IntPtr hwnd, char* buf, int max);
}
