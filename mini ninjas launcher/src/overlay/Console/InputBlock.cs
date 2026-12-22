using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay.Console;

/// <summary>
/// Takes the keyboard and mouse away from the game while the console is open.
/// </summary>
/// <remarks>
/// ⚠ THE GAME READS INPUT TWO WAYS AND BOTH HAVE TO GO. It polls Win32
/// <c>GetAsyncKeyState</c>/<c>GetKeyState</c> and it reads DirectInput — <c>GetDeviceState</c>
/// (vtable 9) and buffered <c>GetDeviceData</c> (vtable 10) on IDirectInputDevice8. Blocking only
/// one leaves the player still walking while typing. The JS console's header says the same.
/// <para>
/// ⚠ OUR OWN KEY READS MUST STILL WORK. The console polls the same API it is suppressing, so it
/// goes through <see cref="RealAsyncKeyState"/> — the trampoline — which is the unhooked original.
/// </para>
/// <para>
/// ⚠ RELEASE WHAT WAS HELD. A key held as the console opens (W, say) is never seen going up by
/// the game, so it walks forever. Synthetic key-ups are injected on open.
/// </para>
/// </remarks>
internal static unsafe class InputBlock
{
    static IntPtr _origAsync, _origKeyState, _origKeyboardState;
    static readonly List<IntPtr> _diDevices = [];
    static IntPtr _origDiState, _origDiData;
    public static bool Installed { get; private set; }

    public static short RealAsyncKeyState(int vk) =>
        _origAsync == IntPtr.Zero
            ? GetAsyncKeyStateRaw(vk)
            : ((delegate* unmanaged[Stdcall]<int, short>)_origAsync)(vk);

    public static void Install()
    {
        if (Installed) return;
        var user32 = Mem.Export("user32.dll", "GetAsyncKeyState");
        var ks = Mem.Export("user32.dll", "GetKeyState");
        var kbs = Mem.Export("user32.dll", "GetKeyboardState");

        delegate* unmanaged[Stdcall]<int, short> a = &AsyncDetour;
        delegate* unmanaged[Stdcall]<int, short> k = &KeyStateDetour;
        if (user32 != IntPtr.Zero) _origAsync = Detour.Install(user32, (IntPtr)a);
        if (ks != IntPtr.Zero) _origKeyState = Detour.Install(ks, (IntPtr)k);
        delegate* unmanaged[Stdcall]<IntPtr, int> kb = &KeyboardStateDetour;
        if (kbs != IntPtr.Zero) _origKeyboardState = Detour.Install(kbs, (IntPtr)kb);

        HookDirectInput();
        Installed = _origAsync != IntPtr.Zero || _origKeyState != IntPtr.Zero;
        Win32.Log($"input: async={_origAsync != IntPtr.Zero} keystate={_origKeyState != IntPtr.Zero} " + $"kbstate={_origKeyboardState != IntPtr.Zero} " +
                  $"dinput devices={_diDevices.Count}");
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static short AsyncDetour(int vk)
    {
        if (DevConsole.Open || (vk == 0x20 && SnowPile.HoldSpace)) return 0;
        return ((delegate* unmanaged[Stdcall]<int, short>)_origAsync)(vk);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static short KeyStateDetour(int vk)
    {
        if (DevConsole.Open || (vk == 0x20 && SnowPile.HoldSpace)) return 0;
        return ((delegate* unmanaged[Stdcall]<int, short>)_origKeyState)(vk);
    }

    /// <summary>
    /// ⚠ THE WHOLE KEY ARRAY, NOT JUST ONE KEY. The game also reads movement through
    /// GetKeyboardState, which hands back all 256 keys at once - leaving that unhooked is why a
    /// key held as the console opened (W) kept the player walking: every other route said "up"
    /// and this one still said "down".
    /// </summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int KeyboardStateDetour(IntPtr buf)
    {
        int ok = ((delegate* unmanaged[Stdcall]<IntPtr, int>)_origKeyboardState)(buf);
        if (DevConsole.Open && ok != 0 && buf != IntPtr.Zero)
            try { new Span<byte>((void*)buf, 256).Clear(); } catch { }
        else if (SnowPile.HoldSpace && ok != 0 && buf != IntPtr.Zero) ((byte*)buf)[0x20] = 0;
        return ok;
    }


    // ── the 40-second startup: HID device names ──────────────────────────────────────────────

    /// <summary>
    /// Stop the game's DirectInput scan asking every HID device for its NAME.
    /// </summary>
    /// <remarks>
    /// ⚠ THIS IS THE ~40s BLACK WINDOW AT LAUNCH. The game enumerates input devices at startup and
    /// asks each for its product and manufacturer strings; some keyboards take about five seconds
    /// PER HID collection to answer, so a single Corsair keyboard turned a 3-second start into 41.
    /// Measured here as 41s -> 3.6s.
    /// <para>
    /// ⚠ THE STUB IS SCOPED TO THE ENUMERATION, NOT PERMANENT. Those two functions are perfectly
    /// legitimate outside the scan, so a blanket stub would be lying to anything that asked later.
    /// EnumDevices (IDirectInput8 vtable 4) raises a depth counter and the stubs only answer FALSE
    /// while it is up - a counter rather than a flag because the scan nests.
    /// </para>
    /// <para>
    /// ⚠ ONE DETOUR PER FUNCTION. A single shared detour cannot tell which of the two it was
    /// entered through, so outside the scan it would call the wrong original - returning the
    /// manufacturer where the product name was asked for.
    /// </para>
    /// <para>
    /// This was previously only available through the Python worker, and only when the Frida console
    /// was loaded too, which is why it quietly stopped applying once the console moved to C#.
    /// </para>
    /// </remarks>
    static IntPtr _origProduct, _origManufacturer, _origEnum;
    static int _inEnum;

    static void InstallFastInput(IntPtr di8)
    {
        try
        {
            // hid.dll is often not mapped yet at this point, so ask for it by name
            if (Mem.Export("hid.dll", "HidD_GetProductString") == IntPtr.Zero)
                Win32.LoadLibraryW("hid.dll");

            var prod = Mem.Export("hid.dll", "HidD_GetProductString");
            var manu = Mem.Export("hid.dll", "HidD_GetManufacturerString");
            delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, byte> pd = &ProductDetour;
            delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, byte> md = &ManufacturerDetour;
            if (prod != IntPtr.Zero && _origProduct == IntPtr.Zero)
                _origProduct = Detour.Install(prod, (IntPtr)pd);
            if (manu != IntPtr.Zero && _origManufacturer == IntPtr.Zero)
                _origManufacturer = Detour.Install(manu, (IntPtr)md);

            // IDirectInput8: vtable 4 = EnumDevices(dwDevType, lpCallback, pvRef, dwFlags)
            if (di8 != IntPtr.Zero && _origEnum == IntPtr.Zero)
            {
                var vt = *(IntPtr**)di8;
                delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, uint, int> ed = &EnumDevicesDetour;
                _origEnum = Detour.Install(vt[4], (IntPtr)ed);
            }

            Win32.Log($"input: fast-input product={_origProduct != IntPtr.Zero} " +
                      $"manufacturer={_origManufacturer != IntPtr.Zero} enum={_origEnum != IntPtr.Zero}");
        }
        catch (Exception e) { Win32.Log("input: fast-input " + e.Message); }
    }

    /// <summary>FALSE means "no name available", which every caller of these already handles.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static byte ProductDetour(IntPtr dev, IntPtr buf, uint len)
    {
        if (_inEnum > 0 || _origProduct == IntPtr.Zero) return 0;
        return ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, byte>)_origProduct)(dev, buf, len);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static byte ManufacturerDetour(IntPtr dev, IntPtr buf, uint len)
    {
        if (_inEnum > 0 || _origManufacturer == IntPtr.Zero) return 0;
        return ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, byte>)_origManufacturer)(dev, buf, len);
    }

    /// <summary>
    /// Raise the "a scan is running" count for the duration of the game's device enumeration.
    /// </summary>
    /// <remarks>
    /// ⚠ STDCALL WITH `self` AS THE FIRST STACK ARGUMENT, NOT THISCALL. This is what every COM
    /// method is on x86 — STDMETHODCALLTYPE is __stdcall, and the this pointer is pushed as the
    /// first parameter. Declaring it thiscall expects `this` in ECX and shifts every other argument
    /// down a slot, so the callback pointer and flags are read from the wrong places and the stack
    /// is cleaned up by the wrong amount: the game died during startup, immediately after
    /// DirectInput came up and before it ever reached D3D device creation. Every other COM detour
    /// in this overlay is stdcall for the same reason.
    /// </remarks>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int EnumDevicesDetour(IntPtr self, uint devType, IntPtr cb, IntPtr pvRef, uint flags)
    {
        _inEnum++;
        try
        {
            return ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, uint, int>)_origEnum)
                   (self, devType, cb, pvRef, flags);
        }
        finally { if (--_inEnum < 0) _inEnum = 0; }
    }

    // ── releasing the keys that were held when the console opened ────────────────────────────

    /// <summary>
    /// DirectInput scancodes for the keys whose held state is released when the console opens:
    /// W A S D, space, left shift, left control, and the four arrows.
    /// </summary>
    /// <remarks>
    /// ⚠ THESE ARE DIK SCANCODES, NOT VIRTUAL-KEY CODES. The buffered keyboard reports by scancode,
    /// so a VK here would release the wrong keys or none at all.
    /// </remarks>
    static readonly uint[] MoveKeys =
    [
        0x11, // W
        0x1E, // A
        0x1F, // S
        0x20, // D
        0x39, // space
        0x2A, // left shift
        0x1D, // left control
        0xC8, // up
        0xCB, // left
        0xCD, // right
        0xD0, // down
    ];

    static IntPtr _kbdDevice;
    static IntPtr _mouseDevice;     // GUID_SysMouse's: its wheel can turn the inventory's pages (InventoryPages)
    static int _kbdFlush;

    /// <summary>
    /// Tell the game every movement key has been let go. Called as the console opens.
    /// </summary>
    /// <remarks>
    /// ⚠ SUPPRESSING READS IS NOT ENOUGH, AND THIS IS WHY W KEPT YOU WALKING. The game does not
    /// re-read whether W is down each frame and act on it - it keeps its own held-key state and
    /// updates it from BUFFERED DirectInput EVENTS. So zeroing GetKeyboardState and returning 0
    /// from GetAsyncKeyState tells it nothing: it never asked. It is still holding the key-down it
    /// was given before the console opened, and it waits for a key-UP that will never arrive,
    /// because the console is now swallowing the real one.
    /// <para>
    /// The answer is to MANUFACTURE the key-ups: for the next few reads of the buffered keyboard,
    /// hand back a batch of release events instead of an empty buffer. Several reads rather than
    /// one, because the game may poll more than once per frame and the first batch can be consumed
    /// somewhere that does not act on it.
    /// </para>
    /// <para>
    /// ⚠ synthetic Win32 key-ups via keybd_event CANNOT fix this - they go to the foreground window
    /// through a path the game is not reading, and they leak to whatever else is listening. That
    /// was the first attempt here and it is why the bug survived it.
    /// </para>
    /// </remarks>
    public static void FlushHeldKeys() => _kbdFlush = 6;

    /// <summary>
    /// Should this copy be reading the keyboard and mouse at all?
    /// </summary>
    /// <remarks>
    /// ⚠ A SHARED KEYBOARD REACHES EVERY COPY AT ONCE. DirectInput normally stops a
    /// FOREGROUND device being read while its window is not the active one - but it learns about
    /// that from the window messages that background play deliberately swallows, so with the
    /// keyboard no longer held exclusively both copies read the same keys and both ninjas walk.
    /// The author: "right now it makes me move both at the same time".
    /// <para>
    /// So the gate is made here instead, from the real foreground window: only the copy you are
    /// looking at reads input, while everything else about it keeps running.
    /// </para>
    /// </remarks>
    static bool NotMine()
    {
        try
        {
            if (!Options.ForceWindowed && Options.TileCount <= 1) return false;
            var mine = D3D9Hook.GameWindow;
            if (mine == IntPtr.Zero) return false;
            var fg = GetForegroundWindow();
            return fg != IntPtr.Zero && fg != mine;
        }
        catch { return false; }
    }

    /// <summary>Input is being held back: the console is open, or this copy is not in front.</summary>
    static bool Muted
    {
        get
        {
            bool away = NotMine();
            // ⚠ RELEASE WHAT WAS HELD AT THE MOMENT OF LEAVING. Suppressing reads alone leaves
            // the key that was down still down in the game's own state - the stuck-W problem - so
            // the same key-up batch the console uses is sent as focus goes.
            if (away != _wasAway)
            {
                _wasAway = away;
                if (away) FlushHeldKeys();
                Win32.Log(away ? "input: not the window in front — keys and mouse held back"
                               : "input: in front again — reading keys and mouse");
            }
            return DevConsole.Open || away;
        }
    }
    static bool _wasAway;

    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();

    // ── DirectInput ──────────────────────────────────────────────────────────────────────────
    static void HookDirectInput()
    {
        try
        {
            // ⚠ THE "dinput8.dll" IN THE GAME IS OUR PROXY when the launcher started it (it is how
            // the overlay gets in -- see src/proxy). Detour the REAL DirectInput8Create it forwards
            // to, which it hands over through MnRealModule, not the proxy's tiny stub.
            var create = IntPtr.Zero;
            var real = Mem.Export("dinput8.dll", "MnRealModule");
            if (real != IntPtr.Zero)
            {
                var mod = ((delegate* unmanaged[Stdcall]<IntPtr>)real)();
                if (mod != IntPtr.Zero) create = Mem.ProcAddress(mod, "DirectInput8Create");
            }
            if (create == IntPtr.Zero) create = Mem.Export("dinput8.dll", "DirectInput8Create");
            if (create == IntPtr.Zero) { Win32.Log("input: dinput8 not loaded"); return; }
            delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr*, IntPtr, int> d = &Di8CreateDetour;
            _origDi8Create = Detour.Install(create, (IntPtr)d);
            if (_origDi8Create == IntPtr.Zero) Win32.Log("input: DirectInput8Create prologue refused");
        }
        catch (Exception e) { Win32.Log("input: " + e.Message); }
    }

    static IntPtr _origDi8Create, _origDiCreateDevice, _origDiCoop;

    /// <summary>
    /// Let the Windows key work, and let the keyboard be shared, when the game is in a window.
    /// </summary>
    /// <remarks>
    /// ⚠ THE WINDOWS KEY IS SWITCHED OFF BY A FLAG, NOT BY A KEYBOARD HOOK. The game asks
    /// DirectInput for the keyboard with DISCL_NOWINKEY (0x10), and usually exclusively (0x1),
    /// which is how a fullscreen game stops you falling out of it by accident. In a window that
    /// is simply a trap: the author, with two copies up - "i need too be able too click windows button
    /// too go out of the window". So in windowed mode the NOWINKEY flag is dropped and an
    /// exclusive request becomes a shared one. ninja.exe imports no SetWindowsHookEx, so this
    /// flag is the only thing that was holding the key.
    /// <para>
    /// DISCL_EXCLUSIVE 0x1, DISCL_NONEXCLUSIVE 0x2, DISCL_FOREGROUND 0x4, DISCL_BACKGROUND 0x8,
    /// DISCL_NOWINKEY 0x10.
    /// </para>
    /// </remarks>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int DiCoopDetour(IntPtr self, IntPtr hwnd, uint flags)
    {
        uint asked = flags;
        try
        {
            if (Options.ForceWindowed || Options.TileCount > 1)
            {
                flags &= ~0x10u;                                   // the Windows key stays yours
                if ((flags & 0x1u) != 0) flags = (flags & ~0x1u) | 0x2u;   // share the keyboard
                if (asked != flags)
                    Win32.Log($"input: cooperative level 0x{asked:x} -> 0x{flags:x} " +
                              "(windowed: the Windows key and the keyboard stay yours)");
            }
        }
        catch { }
        return ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, int>)_origDiCoop)(self, hwnd, flags);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int Di8CreateDetour(IntPtr inst, uint ver, IntPtr riid, IntPtr* ppv, IntPtr outer)
    {
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr*, IntPtr, int>)_origDi8Create)
                 (inst, ver, riid, ppv, outer);
        try
        {
            if (hr >= 0 && ppv != null && *ppv != IntPtr.Zero && _origDiCreateDevice == IntPtr.Zero)
            {
                // IDirectInput8: 3 = CreateDevice
                InstallFastInput(*ppv);     // before the game's device scan runs
                var vt = *(IntPtr**)(*ppv);
                _origDiCreateDevice = vt[3];
                delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, IntPtr, int> cd = &DiCreateDeviceDetour;
                Mem.Patch((IntPtr)(vt + 3), sizeof(IntPtr), () => vt[3] = (IntPtr)cd);
                Win32.Log("input: IDirectInput8 CreateDevice hooked");
            }
        }
        catch { }
        return hr;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int DiCreateDeviceDetour(IntPtr self, IntPtr guid, IntPtr* device, IntPtr outer)
    {
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, IntPtr, int>)_origDiCreateDevice)
                 (self, guid, device, outer);
        try
        {
            if (hr >= 0 && device != null && *device != IntPtr.Zero)
            {
                var dev = *device;
                if (!_diDevices.Contains(dev))
                {
                    _diDevices.Add(dev);
                    // GUID_SysKeyboard is {6F1D2B61-...}: it differs from GUID_SysMouse only in
                    // its first byte (0x61 against 0x60), so that byte identifies the keyboard.
                    try
                    {
                        if (guid != IntPtr.Zero && *(byte*)guid == 0x61) _kbdDevice = dev;
                        else if (guid != IntPtr.Zero && *(uint*)guid == 0x6F1D2B60) _mouseDevice = dev;
                    }
                    catch { }
                    var vt = *(IntPtr**)dev;
                    if (_origDiState == IntPtr.Zero) _origDiState = vt[9];     // GetDeviceState
                    if (_origDiData == IntPtr.Zero) _origDiData = vt[10];      // GetDeviceData
                    if (_origDiCoop == IntPtr.Zero) _origDiCoop = vt[13];      // SetCooperativeLevel
                    delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, int> gs = &DiStateDetour;
                    delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, uint*, uint, int> gd = &DiDataDetour;
                    delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, int> cl = &DiCoopDetour;
                    Mem.Patch((IntPtr)(vt + 9), sizeof(IntPtr), () => vt[9] = (IntPtr)gs);
                    Mem.Patch((IntPtr)(vt + 10), sizeof(IntPtr), () => vt[10] = (IntPtr)gd);
                    Mem.Patch((IntPtr)(vt + 13), sizeof(IntPtr), () => vt[13] = (IntPtr)cl);
                    Win32.Log($"input: DirectInput device {_diDevices.Count} hooked");
                }
            }
        }
        catch { }
        return hr;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int DiStateDetour(IntPtr self, uint size, IntPtr data)
    {
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, int>)_origDiState)(self, size, data);
        if (Muted && hr >= 0 && data != IntPtr.Zero && size is > 0 and < 4096)
        {
            try
            {
                // ⚠ READ THE DELTAS BEFORE ZEROING THEM. This is the only place the mouse is
                // visible once the game is blocked, so the console's own cursor and wheel scrolling
                // are driven from here. DIMOUSESTATE: lX@0, lY@4, lZ@8 (wheel), buttons from 12.
                // Keyboard state is 256 bytes, so a small buffer is the mouse.
                if (size <= 20 && DevConsole.Open)
                {
                    var p = (int*)data;
                    if (size >= 8) DevConsole.MouseMove(p[0], p[1]);
                    if (size >= 12 && p[2] != 0) DevConsole.MouseWheel(p[2]);
                    // DIMOUSESTATE's buttons start at +12, one byte each, high bit = held. The
                    // panel's sliders are dragged with this, so it has to be read here too - this
                    // is the only place the mouse is visible once the game is blocked.
                    if (size >= 13) DevConsole.MouseButton((((byte*)data)[12] & 0x80) != 0);
                }
                new Span<byte>((void*)data, (int)size).Clear();
            }
            catch { }
        }
        // the wheel over a scroll of the inventory turns its page; the game does not see it (DIMOUSESTATE's lZ)
        else if (hr >= 0 && self == _mouseDevice && data != IntPtr.Zero && size is >= 12 and <= 20 && ((int*)data)[2] != 0
                 && InventoryPages.Wheel(((int*)data)[2], 1))
            ((int*)data)[2] = 0;
        // beside a snow pile Space takes a ball; the game would jump (the keyboard's 256 keys, by scancode)
        else if (SnowPile.HoldSpace && hr >= 0 && data != IntPtr.Zero && size == 256) ((byte*)data)[0x39] = 0;
        return hr;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int DiDataDetour(IntPtr self, uint objSize, IntPtr data, uint* count, uint flags)
    {
        // ⚠ READ THE CAPACITY BEFORE THE CALL. On the way in, *count is how many entries the
        // buffer can hold; on the way out it is how many events were written. Reading it afterwards
        // gives the event count and the release batch would be clamped to it - usually zero.
        uint capacity = count != null ? *count : 0;

        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, uint*, uint, int>)_origDiData)
                 (self, objSize, data, count, flags);
        bool muted = Muted;
        if (!muted && hr >= 0 && count != null && SnowPile.HoldSpace && self == _kbdDevice && data != IntPtr.Zero && objSize >= 16)
        {
            // (only the going down: a coming up without one does nothing, a missing one would leave it held)
            uint kept = 0;
            for (uint i = 0; i < *count; i++)
            {
                var o = (byte*)data + i * objSize;
                if (*(uint*)o == 0x39 && (*(uint*)(o + 4) & 0x80) != 0) continue;
                if (kept != i) System.Buffer.MemoryCopy(o, (byte*)data + kept * objSize, objSize, objSize);
                kept++;
            }
            *count = kept;
            return hr;
        }
        if (!muted && hr >= 0 && count != null && self == _mouseDevice && data != IntPtr.Zero && objSize >= 16)
        {
            // the wheel over a scroll of the inventory turns its page (DIMOFS_Z = 8); the game does not see it
            uint kept = 0;
            for (uint i = 0; i < *count; i++)
            {
                var o = (byte*)data + i * objSize;
                if (*(uint*)o == 8 && *(int*)(o + 4) != 0 && InventoryPages.Wheel(*(int*)(o + 4), 2)) continue;
                if (kept != i) System.Buffer.MemoryCopy(o, (byte*)data + kept * objSize, objSize, objSize);
                kept++;
            }
            *count = kept;
            return hr;
        }
        if (!muted || hr < 0 || count == null) return hr;

        if (self == _kbdDevice && _kbdFlush > 0 && data != IntPtr.Zero
            && capacity > 0 && objSize >= 16)
        {
            // DIDEVICEOBJECTDATA: dwOfs@0 (the scancode), dwData@4 (0 = released, 0x80 = pressed),
            // dwTimeStamp@8, dwSequence@12
            int n = Math.Min(MoveKeys.Length, (int)capacity);
            for (int i = 0; i < n; i++)
            {
                var o = (byte*)data + i * objSize;
                *(uint*)(o + 0) = MoveKeys[i];
                *(uint*)(o + 4) = 0;
                *(uint*)(o + 8) = 0;
                *(uint*)(o + 12) = (uint)(i + 1);
            }
            *count = (uint)n;
            _kbdFlush--;
            return hr;
        }

        *count = 0;                 // otherwise: report that no events arrived
        return hr;
    }

    /// <summary>
    /// Let go of anything held as the console opens, or the game keeps acting on it.
    /// </summary>
    /// <summary>Let the game have its input back, whatever state the console thinks it is in.</summary>
    public static void ForceRelease()
    {
        if (DevConsole.Open) DevConsole.ForceClose();
        ReleaseHeldKeys();
    }

    public static void ReleaseHeldKeys()
    {
        try
        {
            foreach (var vk in new[] { 'W', 'A', 'S', 'D', (char)0x10, (char)0x11, (char)0x20 })
                keybd_event((byte)vk, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
        }
        catch { }
    }

    const uint KEYEVENTF_KEYUP = 0x0002;

    [DllImport("user32.dll")]
    static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);

    [DllImport("user32.dll", EntryPoint = "GetAsyncKeyState")]
    static extern short GetAsyncKeyStateRaw(int vk);
}
