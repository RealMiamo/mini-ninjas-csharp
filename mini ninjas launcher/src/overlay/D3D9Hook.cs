using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay;

/// <summary>
/// Gets the overlay into the game's own frame, by the same chain the Frida console used:
/// <c>Direct3DCreate9</c> → <c>CreateDevice</c> → <c>EndScene</c>.
/// </summary>
/// <remarks>
/// ⚠ TWO EARLIER ATTEMPTS FAILED, BOTH INSTRUCTIVE.
/// <list type="number">
/// <item>Patching a THROWAWAY device's vtable drew nothing: this build of d3d9.dll gives every
/// device its own heap-allocated vtable (the throwaway's came back at 0x15d0d85c — the heap, not
/// inside d3d9.dll), so the game's device never saw the patch.</item>
/// <item>Sweeping memory for any vtable holding EndScene's address crashed the game: the
/// validation read ran one slot past the end of a region and faulted.</item>
/// </list>
/// Neither is needed. ninja.exe STATICALLY imports d3d9.dll, so with the process created suspended
/// the loader has already filled the import table before one game instruction runs — a single
/// pointer write to the <c>Direct3DCreate9</c> slot catches creation with no race, no scanning and
/// no instruction patching. After that each object hands us the next: the IDirect3D9 gives the
/// real device, and that device's OWN vtable is the one we patch.
/// </remarks>
internal static unsafe class D3D9Hook
{
    const int VT_RESET = 16, VT_PRESENT = 17, VT_ENDSCENE = 42;
    const int VT_CREATEDEVICE = 16;         // on IDirect3D9

    static IntPtr _origCreate9, _origCreateDevice, _origEndScene, _origReset, _origPresent;
    static IntPtr _device, _myEndScene, _myPresent;
    static int _repatch;
    public static bool Installed { get; private set; }

    /// <summary>Has the game created its device yet? Until then the two below mean nothing.</summary>
    public static bool DeviceMade { get; private set; }

    /// <summary>Is the game running in a window? Read from the device's own creation parameters.</summary>
    public static bool Windowed { get; private set; }

    /// <summary>The window the device draws to, which is the game's own.</summary>
    public static IntPtr GameWindow { get; private set; }

    /// <summary>Patch ninja.exe's import of Direct3DCreate9. Must run before the game does.</summary>
    public static bool Install()
    {
        Win32.Log("hook: patching the Direct3DCreate9 import");
        var slot = FindIatSlot("d3d9.dll", "Direct3DCreate9");
        if (slot == null) { Win32.Log("hook: no Direct3DCreate9 import found"); return false; }
        _origCreate9 = *slot;
        delegate* unmanaged[Stdcall]<uint, IntPtr> mine = &Create9Detour;
        if (!Write(slot, (IntPtr)mine)) { Win32.Log("hook: could not write the IAT slot"); return false; }
        Installed = true;
        Win32.Log($"hook: IAT patched (real Direct3DCreate9 = 0x{_origCreate9:x}) — waiting for the device");
        return true;
    }

    static bool Write(IntPtr* slot, IntPtr value)
    {
        if (!Win32.VirtualProtect((IntPtr)slot, (UIntPtr)sizeof(IntPtr), Win32.PAGE_EXECUTE_READWRITE, out var old))
            return false;
        *slot = value;
        Win32.VirtualProtect((IntPtr)slot, (UIntPtr)sizeof(IntPtr), old, out _);
        return true;
    }

    /// <summary>Patch one slot of a COM object's own vtable, returning the original.</summary>
    static IntPtr HookVTable(IntPtr obj, int index, IntPtr detour)
    {
        var vt = *(IntPtr**)obj;
        var orig = vt[index];
        Write(vt + index, detour);
        return orig;
    }

    // ── the chain ────────────────────────────────────────────────────────────────────────────
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static IntPtr Create9Detour(uint sdk)
    {
        var d3d = ((delegate* unmanaged[Stdcall]<uint, IntPtr>)_origCreate9)(sdk);
        try
        {
            if (d3d != IntPtr.Zero && _origCreateDevice == IntPtr.Zero)
            {
                delegate* unmanaged[Stdcall]<IntPtr, uint, uint, IntPtr, uint, IntPtr, IntPtr*, int> mine = &CreateDeviceDetour;
                _origCreateDevice = HookVTable(d3d, VT_CREATEDEVICE, (IntPtr)mine);
                Win32.Log($"hook: IDirect3D9 = 0x{d3d:x}, CreateDevice hooked");
            }
        }
        catch { }
        return d3d;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int CreateDeviceDetour(IntPtr self, uint adapter, uint devType, IntPtr focus,
                                  uint behaviour, IntPtr pp, IntPtr* ppDev)
    {
        var orig = (delegate* unmanaged[Stdcall]<IntPtr, uint, uint, IntPtr, uint, IntPtr, IntPtr*, int>)_origCreateDevice;
        if (Options.ForceWindowed) ForceWindow(pp, "CreateDevice");
        int hr = orig(self, adapter, devType, focus, behaviour, pp, ppDev);
        try
        {
            Win32.Log($"hook: CreateDevice hr=0x{hr:x8} dev=0x{(ppDev != null ? *ppDev : IntPtr.Zero):x} " +
                      $"devType={devType} behaviour=0x{behaviour:x}");

            // ⚠ WHERE THE GAME DRAWS AND WHETHER IT IS A WINDOW, kept for the parts of the overlay
            // that act on the window itself. D3DPRESENT_PARAMETERS: hDeviceWindow at +0x1c,
            // Windowed at +0x20. The focus window is the fallback, because hDeviceWindow is allowed
            // to be null and then the focus window is what the device uses.
            if (hr >= 0 && pp != IntPtr.Zero && Mem.Readable(pp, 0x24))
            {
                var devWnd = *(IntPtr*)(pp + 0x1c);
                Windowed = *(int*)(pp + 0x20) != 0;
                GameWindow = devWnd != IntPtr.Zero ? devWnd : focus;
                DeviceMade = true;
                Win32.Log($"hook: device is {(Windowed ? "windowed" : "fullscreen")}, window 0x{GameWindow:x}");
                // the device is windowed; now make the WINDOW one too
                ShapeWindow("CreateDevice");
            }
            if (hr >= 0 && ppDev != null && *ppDev != IntPtr.Zero)
            {
                var dev = *ppDev;
                delegate* unmanaged[Stdcall]<IntPtr, int> es = &EndSceneDetour;
                delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int> rs = &ResetDetour;
                delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, int> pr = &PresentDetour;
                // ⚠ HOOK EVERY DEVICE, not just the first. A game can make a throwaway device
                // before the real one; hooking only the first leaves us attached to a dead object
                // and the detour simply stops being called.
                var realEnd = (*(IntPtr**)dev)[VT_ENDSCENE];
                LogPrologue(realEnd);

                // ⚠ PREFER THE INLINE HOOK. A vtable slot does NOT stay patched — d3d9 swaps the
                // device's vtable and the popup blinks out until a keepalive notices. Detouring
                // the FUNCTION is what the Frida console does and nothing can undo it. Only done
                // when the prologue is two position-independent instructions, so no instruction
                // ever has to be relocated; otherwise fall back to the slot plus keepalive.
                // ⚠ DO NOT INLINE-HOOK EndScene WHILE THE FRIDA CONSOLE EXISTS. Both would patch
                // the same bytes in d3d9!EndScene — Frida's Interceptor and our 5-byte JMP — and
                // whichever lands second leaves the other's trampoline pointing at rewritten code.
                // Measured: with the vtable slot both worked side by side (same backbuffer in both
                // logs); with the inline detour the console stopped working. The slot does not
                // stay patched, hence the keepalive; that is the price of coexisting. TryInlineHook
                // stays for the day the console is C# too and nothing else is hooking d3d9.
                if (false && TryInlineHook(realEnd, (IntPtr)es))
                {
                    _endSceneInline = true;   // and so the keepalive must leave its slot alone
                    Win32.Log("hook: EndScene inline-detoured — no keepalive needed");
                }
                else
                {
                    var prevEnd = HookVTable(dev, VT_ENDSCENE, (IntPtr)es);
                    if (prevEnd != (IntPtr)es) _origEndScene = prevEnd;
                    _myEndScene = (IntPtr)es;
                    StartKeepalive();
                    Win32.Log("hook: EndScene via vtable slot + keepalive (prologue not patchable)");
                }
                // ⚠ RESET MUST BE HOOKED ON THE FUNCTION, NOT THE SLOT - THIS IS THE
                // MINIMISE-AND-RESTORE CRASH. d3d9 swaps the device's vtable when the device is
                // LOST, which is exactly the moment Reset matters: the slot patch disappears, the
                // real Reset runs with our font and sprite still holding device resources, it
                // fails with D3DERR_INVALIDCALL, and the game's own code asserts - an int3, which
                // is why the crash record said ninja.exe and 0x80000003 rather than our DLL.
                // The keepalive cannot save this: it re-asserts the slot every 4ms, but a single
                // Reset in that window is the one that kills the process.
                // A function detour cannot be undone by a vtable swap, so prefer it; the slot plus
                // a keepalive entry stays as the fallback when the prologue is not movable.
                // ⚠ PRESENT IS THE ONLY HONEST FRAME SIGNAL. EndScene runs several times a frame
                // and "is this the target the window presents" cannot be decided reliably in a
                // windowed, resized copy — which left the second player's animation being advanced
                // by a fallback clock, i.e. in slow motion. Present is once per frame by
                // definition. Slot + keepalive, like EndScene, because d3d9 swaps the vtable.
                var realPresent = (*(IntPtr**)dev)[VT_PRESENT];
                if (realPresent != (IntPtr)pr)
                {
                    var prevPresent = HookVTable(dev, VT_PRESENT, (IntPtr)pr);
                    if (prevPresent != (IntPtr)pr) _origPresent = prevPresent;
                    _myPresent = (IntPtr)pr;
                    StartKeepalive();
                    Win32.Log("hook: Present via vtable slot + keepalive — the frame signal");
                }

                _myReset = (IntPtr)rs;
                var realReset = (*(IntPtr**)dev)[VT_RESET];
                var resetTramp = realReset == (IntPtr)rs ? IntPtr.Zero
                                                         : Hooking.Detour.Install(realReset, (IntPtr)rs);
                if (resetTramp != IntPtr.Zero)
                {
                    _origReset = resetTramp;
                    _resetInline = true;
                    Win32.Log("hook: Reset inline-detoured — survives the vtable swap on device loss");
                }
                else
                {
                    var prevReset = HookVTable(dev, VT_RESET, (IntPtr)rs);
                    if (prevReset != (IntPtr)rs) _origReset = prevReset;
                    Win32.Log("hook: Reset via vtable slot + keepalive (prologue not patchable)");
                    StartKeepalive();
                }
                // a recreated device replaces the old one; the keepalive must follow it
                if (_device != dev && _device != IntPtr.Zero) Win32.Log("hook: device replaced");
                _device = dev;
                Renderer.DeviceChanged();
                // ⚠ TEXTURE HOOKS GO IN AT DEVICE CREATION, not at the first frame. Only textures
                // created AFTER CreateTexture is hooked are ever tracked, and a level's textures
                // are loaded long before the overlay first draws - hooking later would miss them
                // all and the replacements would silently never appear.
                InstallTextureSwap(dev);
                Win32.Log($"hook: device = 0x{dev:x}, EndScene + Reset hooked — overlay is live");
            }
        }
        catch { }
        return hr;
    }

    /// <summary>
    /// ⚠ THE FONT MUST LET GO ACROSS A RESET. D3D refuses to reset while a resource is still held
    /// and the game dies — the console carries the same warning. Release before, restore after.
    /// </summary>
    /// <summary>
    /// One frame has been presented: advance the second player's animation by one step.
    /// </summary>
    /// <remarks>
    /// ⚠ STDCALL WITH `this` FIRST. Present is a COM method, and on x86 STDMETHODCALLTYPE is
    /// __stdcall with the this pointer pushed as the first parameter — declaring it thiscall shifts
    /// every argument and the stack is cleaned up by the wrong amount.
    /// <para>
    /// Nothing is drawn here. This exists purely as the once-per-frame clock that the body's
    /// animation step needs, because EndScene runs several times a frame.
    /// </para>
    /// </remarks>
    /// <summary>
    /// The game's window has gone: it is quitting, so stop all engine-side work.
    /// </summary>
    /// <remarks>
    /// ⚠ THE EARLIEST SIGNAL WE CAN TRUST. Quitting frees the objects our per-frame work calls
    /// into, and the first visible sign from inside the process is that the device's window stops
    /// being a window. Checked on the frame signal, which costs one IsWindow call a frame.
    /// </remarks>
    static void NoteShutdownIfWindowGone(IntPtr hwnd)
    {
        try
        {
            if (hwnd == IntPtr.Zero || Win32.IsWindow(hwnd)) return;
            Mp.P2Body.Shutdown();
        }
        catch { }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int PresentDetour(IntPtr dev, IntPtr src, IntPtr dst, IntPtr hwnd, IntPtr dirty)
    {
        try { Mp.P2Body.OnPresent(); } catch { }   // steps the bodies only when the player's step is not hooked
        if (_origPresent == IntPtr.Zero) return 0;
        return ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, int>)_origPresent)
               (dev, src, dst, hwnd, dirty);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int ResetDetour(IntPtr device, IntPtr pp)
    {
        // ⚠ GUARD AGAINST RE-ENTRY WHATEVER THE CAUSE. The recursion above was one way in;
        // a device that resets every frame while minimised is another. Either way, releasing and
        // rebuilding fonts thousands of times per second is not something to survive by luck.
        // ⚠ RE-ENTRY PASSES THROUGH, IT DOES NOT RETURN SUCCESS. Reporting D3D_OK for a reset
        // that never ran would tell the game its device is usable when it is not, which trades one
        // crash for a stranger one. Skip only our own resource handling.
        if (_inReset)
            return _origReset != IntPtr.Zero
                ? ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)_origReset)(device, pp)
                : 0;
        // ⚠ RESET IS HOW A GAME GOES FULLSCREEN AFTER CREATION, so the rule has to be applied
        // here too; enforcing it only at creation makes it last until the first mode change.
        if (Options.ForceWindowed) { ForceWindow(pp, "Reset"); ShapeWindow("Reset"); }
        _inReset = true;
        try
        {
            try { Renderer.OnLostDevice(); } catch { }
            int hr = _origReset != IntPtr.Zero
                ? ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)_origReset)(device, pp)
                : 0;
            // ⚠ ONLY REBUILD ON SUCCESS. Creating a font against a device that just refused to
            // reset either fails or yields something unusable, and then the next Reset has a live
            // resource to trip over again - the failure feeds itself.
            if (hr >= 0) { try { Renderer.OnResetDevice(); } catch { } }
            else Win32.Log($"hook: Reset FAILED hr=0x{(uint)hr:x8} — resources left released");
            return hr;
        }
        finally { _inReset = false; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int EndSceneDetour(IntPtr device)
    {
        // ⚠ NOTHING HERE MAY THROW. This is the game's render thread inside its own frame; an
        // exception escaping a native callback takes the process down with no message.
        // ⚠ ON ENDSCENE, NOT PRESENT. This engine presents through the swap chain, so the Present
        // detour is installed and never called -- a shutdown check there would never fire.
        try { NoteShutdownIfWindowGone(GameWindow); } catch { }
        try { Tpf.CrosshairSwap.Tick(); } catch { }
        try { Tpf.LiveDraw.Tick(device); } catch { }
        try { Tpf.WorldDraw.Tick(device); Console.SnowPile.Tick(); Console.FlaskItems.Tick(device); Console.PotionInHand.Tick(); } catch { }     // (nothing before the first `snowpile`)
        try { Renderer.Beat(); Renderer.Draw(device); } catch { }
        return ((delegate* unmanaged[Stdcall]<IntPtr, int>)_origEndScene)(device);
    }

    /// <summary>
    /// Put the EndScene patch back if something has taken it out.
    /// </summary>
    /// <remarks>
    /// ⚠ A VTABLE SLOT DOES NOT STAY PATCHED. Measured: the detour fired exactly ONCE and never
    /// again — one EndScene call in sixteen seconds of rendering — because d3d9 swaps the device's
    /// vtable pointer (or rewrites the slot) after creation. The Frida console never hit this
    /// because it hooks the FUNCTION inside d3d9.dll, which nothing can undo. Short of writing an
    /// inline detour with instruction relocation, the honest fix is to keep checking: this costs
    /// one pointer read every 200 ms and only ever writes a slot that is not already ours.
    /// </remarks>
    /// <summary>
    /// ⚠ THE GAP IS VISIBLE. Re-checking the slot every 200 ms from the watcher thread left the
    /// popup blinking out for a fifth of a second whenever d3d9 swapped the vtable. A dedicated
    /// loop at a few milliseconds keeps the hole well under one frame. The real answer is an
    /// inline detour on the function (what Frida does), which cannot be undone at all.
    /// </summary>
    static void StartKeepalive()
    {
        if (_keepAlive) return;
        _keepAlive = true;
        new Thread(() =>
        {
            while (true) { try { Keepalive(); } catch { } Thread.Sleep(4); }
        })
        { IsBackground = true, Name = "mn-overlay-keepalive" }.Start();
    }
    static bool _keepAlive;

    /// <summary>
    /// Detour the function itself: copy its first instructions to a trampoline, then jump from
    /// its start to ours.
    /// </summary>
    /// <remarks>
    /// ⚠ ONLY FOR A PROLOGUE WE HAVE READ AND UNDERSTOOD. Measured here as
    /// <c>6a 14</c> (push imm8) + <c>b8 imm32</c> (mov eax, imm32) = 7 bytes, both position
    /// independent, so they can be copied elsewhere and still mean the same thing. Blindly
    /// stealing five bytes would cut an instruction in half and kill the game, which is exactly
    /// the risk that made the vtable route look attractive in the first place.
    /// </remarks>
    static bool TryInlineHook(IntPtr fn, IntPtr detour)
    {
        try
        {
            var b = (byte*)fn;
            if (b[0] != 0x6a || b[2] != 0xb8) return false;      // not the shape we verified
            const int steal = 7;

            var tramp = Win32.VirtualAlloc(IntPtr.Zero, (UIntPtr)(steal + 5),
                                           Win32.MEM_COMMIT | Win32.MEM_RESERVE,
                                           Win32.PAGE_EXECUTE_READWRITE);
            if (tramp == IntPtr.Zero) return false;
            var t = (byte*)tramp;
            for (int i = 0; i < steal; i++) t[i] = b[i];
            t[steal] = 0xE9;                                      // jmp back to fn+steal
            *(int*)(t + steal + 1) = (int)((nint)fn + steal - ((nint)tramp + steal + 5));

            if (!Win32.VirtualProtect(fn, (UIntPtr)steal, Win32.PAGE_EXECUTE_READWRITE, out var old))
                return false;
            b[0] = 0xE9;                                          // jmp to our detour
            *(int*)(b + 1) = (int)((nint)detour - ((nint)fn + 5));
            for (int i = 5; i < steal; i++) b[i] = 0x90;          // keep the boundary clean
            Win32.VirtualProtect(fn, (UIntPtr)steal, old, out _);

            _origEndScene = tramp;                                // calls the real code, then fn+7
            return true;
        }
        catch { return false; }
    }

    /// <summary>Log EndScene's first bytes — the prologue decides whether an inline hook is safe.</summary>
    static void LogPrologue(IntPtr fn)
    {
        try
        {
            var b = (byte*)fn;
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < 16; i++) sb.Append(b[i].ToString("x2")).Append(' ');
            Win32.Log($"hook: EndScene prologue = {sb}");
        }
        catch { }
    }

    /// <summary>Load the enabled .tpf list the launcher left for us, and hook the device.</summary>
    static void InstallTextureSwap(IntPtr dev)
    {
        try
        {
            // the reader logs through an injected hook so it can also compile into the launcher
            Tpf.TpfFile.Log ??= Win32.Log;
            var list = Path.Combine(AppContext.BaseDirectory, "overlay_tpf.txt");
            var paths = !File.Exists(list) ? [] : File.ReadAllLines(list)
                            .Select(l => l.Trim())
                            .Where(l => l.Length > 0 && File.Exists(l))
                            .ToList();
            Tpf.CrosshairSwap.Start();
            // the Inventory, changed while the game runs (its models drawn, its pictures painted, nothing reloaded)
            Tpf.LiveDraw.Start(dev);
            if (paths.Count == 0 && !Tpf.CrosshairSwap.On && !Tpf.LiveDraw.On) return;
            Win32.Log($"tpf: {paths.Count} enabled .tpf mod(s)");
            Tpf.TextureSwap.Install(dev, paths);
        }
        catch (Exception e) { Win32.Log("tpf: " + e.Message); }
    }

    static IntPtr _myReset;

    /// <summary>
    /// Whether each hook is on the function rather than a vtable slot.
    /// </summary>
    /// <remarks>
    /// A function detour and the keepalive are mutually exclusive: the keepalive exists only to
    /// put a slot back, and re-asserting a slot whose function is detoured makes the detour call
    /// itself. See the note in <see cref="Keepalive"/>.
    /// </remarks>
    static bool _resetInline, _endSceneInline;
    static bool _inReset;

    public static void Keepalive()
    {
        if (_device == IntPtr.Zero) return;
        // ⚠ THE DEVICE CAN BE GONE. Minimising a fullscreen game loses the device and the game
        // may release and recreate it on restore - this loop polls the pointer every 4ms forever,
        // so a dangling one means reading freed memory, which terminates the process with no
        // message. That is the crash on minimise-and-restore. Check before dereferencing.
        if (!Hooking.Mem.Readable(_device, 4)) return;
        try
        {
            var vt = *(IntPtr**)_device;
            if (!Hooking.Mem.Readable((IntPtr)vt, (VT_ENDSCENE + 1) * sizeof(IntPtr))) return;

            // ⚠ NEVER RE-ASSERT A SLOT WHOSE FUNCTION IS ALREADY DETOURED. This block used to
            // run unconditionally and it is what crashed the game on minimise: with Reset hooked on
            // the FUNCTION, the slot still holds that function's address, so the keepalive saw
            // "replaced", wrote our stub into the slot, and - fatally - took the address it found
            // as the original. That address begins with our own 5-byte JMP, so _origReset pointed
            // straight back at ResetDetour and it called itself until the stack ran out: 49,344
            // "released for Reset" lines inside two milliseconds, then the process was gone.
            //
            // A function detour needs no keepalive by definition - it cannot be undone by a vtable
            // swap, which is the whole reason for preferring it. So when it is in place, leave the
            // slot alone entirely.
            if (!_resetInline && _myReset != IntPtr.Zero && vt[VT_RESET] != _myReset)
            {
                var hadReset = vt[VT_RESET];
                // and even here, only trust an address that is not one of our own stubs
                if (hadReset != IntPtr.Zero && hadReset != _myReset) _origReset = hadReset;
                Write(vt + VT_RESET, _myReset);
                if (_repatch < 5) Win32.Log($"hook: Reset slot had been replaced (vtable 0x{(nint)vt:x}) — patched again");
            }

            // the same rule for EndScene, so turning its inline hook back on cannot repeat this
            if (_endSceneInline) return;
            if (_myPresent != IntPtr.Zero && vt[VT_PRESENT] != _myPresent)
            {
                var hadPresent = vt[VT_PRESENT];
                if (hadPresent != _myPresent && hadPresent != IntPtr.Zero) _origPresent = hadPresent;
                Write(vt + VT_PRESENT, _myPresent);
            }

            if (_myEndScene == IntPtr.Zero || vt[VT_ENDSCENE] == _myEndScene) return;
            var found = vt[VT_ENDSCENE];
            if (found != IntPtr.Zero && found != _myEndScene) _origEndScene = found;
            Write(vt + VT_ENDSCENE, _myEndScene);
            if (_repatch < 5)
            {
                _repatch++;
                Win32.Log($"hook: EndScene slot had been replaced (vtable 0x{(nint)vt:x}) — patched again");
            }
        }
        catch { }
    }

    // ── windowed, when more than one copy has to share the screen ───────────────────────────
    /// <summary>
    /// Turn a fullscreen device request into a windowed one, in the struct, before d3d9 sees it.
    /// </summary>
    /// <remarks>
    /// ⚠ TWO FULLSCREEN DEVICES CANNOT SHARE A DISPLAY. The second copy's CreateDevice fails and
    /// the game puts up a "Direct3D" message box — which is what "only one of them works" was.
    /// main.ini's <c>Window</c> keyword is honoured when the game is started by hand but has
    /// repeatedly been ignored when it is started by a worker, so the rule is applied to the
    /// device and not to a config file.
    /// <para>
    /// A request that is already windowed is left exactly as it is. A windowed device must not
    /// name a refresh rate, and a fullscreen-sized back buffer is brought down so two windows fit
    /// on one screen.
    /// </para>
    /// <para>
    /// D3DPRESENT_PARAMETERS: +0x00 BackBufferWidth, +0x04 BackBufferHeight, +0x1c hDeviceWindow,
    /// +0x20 Windowed, +0x30 FullScreen_RefreshRateInHz.
    /// </para>
    /// </remarks>
    const int WINDOW_W = 1280, WINDOW_H = 720;

    static void ForceWindow(IntPtr pp, string where)
    {
        try
        {
            if (pp == IntPtr.Zero || !Mem.Readable(pp, 0x38)) return;
            if (*(int*)(pp + 0x20) != 0) return;                   // already a window
            uint w = *(uint*)pp, h = *(uint*)(pp + 4);
            *(int*)(pp + 0x20) = 1;
            *(uint*)(pp + 0x30) = 0;
            // ⚠ A SIZE THE ENGINE ACCEPTS, NOT ONE THAT FITS. Measured with two copies:
            // 1280x720 kept both alive, 960x540 killed one during device setup and 940x530
            // killed both before the draw thread started - the engine validates the mode. This
            // is only the fallback: when main.ini asks for a window, the engine has already
            // chosen the size and this never runs.
            if (w == 0 || w > WINDOW_W || h > WINDOW_H)
            {
                *(uint*)pp = WINDOW_W;
                *(uint*)(pp + 4) = WINDOW_H;
            }
            Win32.Log($"windowed: {where} asked for fullscreen {w}x{h} — forced to a window " +
                      $"{*(uint*)pp}x{*(uint*)(pp + 4)} (several copies cannot share a screen)");
        }
        catch (Exception e) { Win32.Log("windowed: " + e.Message); }
    }

    /// <summary>Where on screen this copy's window goes, for a window of w x h.</summary>
    /// <remarks>
    /// ⚠ PLACE, DO NOT RESIZE. The size belongs to the engine: it draws its movies, its menus
    /// and its HUD for the resolution it believes it is running at, so a window we size ourselves
    /// makes a 1080p-laid-out Bink play zoomed into a smaller frame. Two 1280x720 windows do not
    /// fit side by side on a 1920x1080 screen, so the copies are cascaded instead - which is what
    /// the old worker did, for the same reason.
    /// </remarks>
    static (int X, int Y) Place(int w, int h)
    {
        int sw = GetSystemMetrics(SM_CXSCREEN), sh = GetSystemMetrics(SM_CYSCREEN);
        if (sw <= 0 || sh <= 0) return (40, 40);

        int n = Math.Clamp(Options.TileCount, 1, 4);
        int slot = Math.Clamp(Options.TileSlot, 0, n - 1);
        if (n == 1) return (Math.Max(0, (sw - w) / 2), Math.Max(0, (sh - h) / 2));

        // side by side when they genuinely fit, cascaded when they do not
        if (w * n + 8 * (n + 1) <= sw)
        {
            int gap = (sw - w * n) / (n + 1);
            return (gap + slot * (w + gap), Math.Max(0, (sh - h) / 2));
        }
        int roomX = Math.Max(0, sw - w - 16), roomY = Math.Max(0, sh - h - 48);
        return (8 + roomX * slot / (n - 1), 8 + roomY * slot / (n - 1));
    }

    /// <summary>
    /// Make the game's own window look and sit like a window.
    /// </summary>
    /// <remarks>
    /// ⚠ A WINDOWED DEVICE DOES NOT MAKE A WINDOWED WINDOW. The game creates its window for
    /// fullscreen - borderless and the size of the screen - before CreateDevice is ever called,
    /// so forcing the device windowed leaves two copies both covering the whole screen, one on
    /// top of the other. That was "the copies open fullscreen": the device was windowed all
    /// along and the log said so.
    /// <para>
    /// The border is put back, the CLIENT area is made the size of the back buffer (AdjustWindowRect
    /// adds the frame on top, or the picture would be squeezed), and the window is moved into this
    /// copy's share of the screen.
    /// </para>
    /// </remarks>
    static void ShapeWindow(string where)
    {
        try
        {
            var hwnd = GameWindow;
            if (hwnd == IntPtr.Zero || !Options.ForceWindowed) return;

            // the client area the engine actually asked for - never a size of our own
            if (!GetClientRect(hwnd, out var cur)) return;
            int w = cur.Right - cur.Left, h = cur.Bottom - cur.Top;
            if (w < 200 || h < 150) { w = WINDOW_W; h = WINDOW_H; }
            var (x, y) = Place(w, h);
            int style = GetWindowLong(hwnd, GWL_STYLE);
            int want = (style & ~(WS_POPUP | WS_MAXIMIZE)) | WS_OVERLAPPEDWINDOW | WS_VISIBLE;
            if (want != style) SetWindowLong(hwnd, GWL_STYLE, want);

            var r = new RECT { Left = 0, Top = 0, Right = w, Bottom = h };
            if (!AdjustWindowRect(ref r, want, false)) { r.Right = w; r.Bottom = h; r.Left = r.Top = 0; }

            SetWindowPos(hwnd, IntPtr.Zero, x, y, r.Right - r.Left, r.Bottom - r.Top,
                         SWP_NOZORDER | SWP_FRAMECHANGED | SWP_SHOWWINDOW);

            // a dark title bar, so the frame we just gave it does not sit on the game as a white
            // band. 20 is the attribute current Windows uses; 19 was its number before 20H1, and
            // an older build simply ignores the one it does not know.
            int dark = 1;
            DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
            DwmSetWindowAttribute(hwnd, 19, ref dark, sizeof(int));
            Win32.Log($"windowed: {where} placed the window at {x},{y} " +
                      $"{w}x{h} (copy {Options.TileSlot + 1} of {Options.TileCount})");
        }
        catch (Exception e) { Win32.Log("windowed: window not shaped: " + e.Message); }
    }

    const int GWL_STYLE = -16, SM_CXSCREEN = 0, SM_CYSCREEN = 1;
    const int WS_POPUP = unchecked((int)0x80000000), WS_MAXIMIZE = 0x01000000,
              WS_VISIBLE = 0x10000000, WS_OVERLAPPEDWINDOW = 0x00CF0000;
    const uint SWP_NOZORDER = 0x0004, SWP_FRAMECHANGED = 0x0020, SWP_SHOWWINDOW = 0x0040;

    struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr hwnd, out RECT r);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr hwnd, int index, int value);
    [DllImport("user32.dll")] static extern bool AdjustWindowRect(ref RECT r, int style, bool menu);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hwnd, IntPtr after,
                                                             int x, int y, int cx, int cy, uint flags);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr,
                                                                     ref int value, int size);

    // ── import table ─────────────────────────────────────────────────────────────────────────
    /// <remarks>
    /// ⚠ ONE WALKER, IN <see cref="Mem.IatSlot"/>. The second-instance patch needs the same thing
    /// for three kernel32 imports, and two copies of a PE-header walk is one too many.
    /// </remarks>
    static IntPtr* FindIatSlot(string dll, string func)
    {
        var slot = Mem.IatSlot(dll, func);
        if (slot == null) Win32.Log($"iat: {dll}!{func} not in the import table");
        return slot;
    }
}
