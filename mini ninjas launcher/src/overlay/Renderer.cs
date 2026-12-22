using System.Runtime.InteropServices;

namespace MiniNinjas.Overlay;

/// <summary>Draws the popup inside the game's frame with ID3DXFont, the way the console does.</summary>
/// <remarks>
/// ⚠ THE FONT BELONGS TO THE DEVICE. It is created lazily on the render thread from the device the
/// detour hands us — never up front — because the device does not exist when the dll is injected,
/// and a font made against a different device draws nothing.
/// </remarks>
internal static unsafe class Renderer
{
    const int DT_NOCLIP = 0x100;
    const int HoldMs = 5000, FadeMs = 260;

    // ⚠ THREE FONTS, NOT ONE MONOSPACE FACE. The Frida console used Consolas because its overlay
    // is a terminal; this popup is the launcher's toast and wants Segoe UI at the toast's own
    // sizes and weights, or it reads as a different design.
    static IntPtr _font;            // title: the one the rest of the code keys "is the font ready" on
    static IntPtr _drawText;
    static IntPtr _fontLabel, _drawLabel;
    static IntPtr _fontDesc, _drawDesc;
    // ⚠ THE CONSOLE WANTS A MONOSPACE FACE. It is a terminal - columns have to line up, and
    // the popup's Segoe UI made every listing ragged. The popup keeps Segoe UI; this is Consolas.
    static IntPtr _fontMono, _drawMono;
    static int _monoW = 9, _monoH = 18;
    static int _charH = 18;
    static int _w, _h;
    public static int Width => _w;
    public static int Height => _h;
    static bool _tried, _sized;
    static int _skips;

    public static int ScreenW => _w;
    public static int ScreenH => _h;
    public static bool FontReady => _font != IntPtr.Zero;
    public static long Frames => _frames;
    public static int LineHeight => _monoH + 2;

    /// <summary>Draw a line of console text. Public so the console does not need the font itself.</summary>
    public static void DrawLine(string s, int x, int y, uint colour) =>
        Text(_fontMono != IntPtr.Zero ? _fontMono : _fontDesc,
             _fontMono != IntPtr.Zero ? _drawMono : _drawDesc, s, x, y, colour);

    public static int CharW => _monoW;
    static IntPtr _backBuffer;          // the surface the window actually presents
    static readonly Dictionary<IntPtr, bool> _rtKnown = [];
    static int _probe;
    static long _frames, _lastBeat;

    /// <summary>Count frames and say so now and then: the one way to know the detour still fires.</summary>
    public static void Beat()
    {
        _frames++;
        var now = Environment.TickCount64;
        // ⚠ A DIAGNOSTIC, NOT A LOG. Every 3s was right while hunting the hook (it is what showed
        // "beat: 1 EndScene calls" and exposed the vtable being stolen); left in, it writes a line
        // a second forever. First few, then once a minute.
        if (now - _lastBeat < (_frames < 400 ? 3000 : 60000)) return;
        _lastBeat = now;
        Win32.Log($"beat: {_frames} EndScene calls, font={( _font != IntPtr.Zero)}, live={_live.Count}");
    }

    /// <summary>A new device means the old font is worthless.</summary>
    /// <summary>
    /// ⚠ THE SHADER HOOKS NEED A DEVICE, so they go in here rather than at load. They also must
    /// go in BEFORE the level's shaders are created, or their constant tables are never recorded
    /// and every slider silently resolves to nothing.
    /// </summary>
    static void InstallShading(IntPtr device)
    {
        try { Shading.ShaderConstants.Install(device); Shading.ShadingPanel.Load(); } catch { }
    }

    public static void DeviceChanged()
    {
        _font = _fontLabel = _fontDesc = _fontMono = IntPtr.Zero;
        _drawText = _drawLabel = _drawDesc = _drawMono = IntPtr.Zero;
        _tried = false; _sized = false;
        _backBuffer = IntPtr.Zero; _rtKnown.Clear();
        Panel.DeviceChanged();
        Win32.Log("draw: device changed, font + sprite will be rebuilt");
    }
    static readonly bool _marker =
        File.Exists(Path.Combine(AppContext.BaseDirectory, "OVERLAY_MARKER"));

    sealed class Item { public string Name = ""; public string Title = ""; public string Desc = ""; public long T0; }
    static readonly List<Item> _live = [];
    static readonly object _gate = new();

    /// <summary>Queue a popup. Called from the watcher thread, drawn on the render thread.</summary>
    public static void Show(string name, string title, string desc)
    {
        lock (_gate)
        {
            _live.Add(new Item { Name = name, Title = title, Desc = desc, T0 = Environment.TickCount64 });
            while (_live.Count > 3) _live.RemoveAt(0);
        }
        // ⚠ NOT FROM IN HERE. MCI refuses the file inside the game ("MCI refused the file"),
        // though the same call works in the launcher. The launcher plays it when it spots the
        // unlock — same speakers, and it works whether or not the overlay is up.
        Win32.Log($"popup: {title}");
    }

    /// <summary>Before a device Reset: the font must release its video memory or the reset fails.</summary>
    public static void OnLostDevice()
    {
        foreach (var f in new[] { _font, _fontLabel, _fontDesc, _fontMono })
            if (f != IntPtr.Zero)
                try { ((delegate* unmanaged[Stdcall]<IntPtr, int>)(*(IntPtr**)f)[16])(f); } catch { }
        Panel.OnLostDevice();
        Win32.Log("draw: font + sprite released for Reset");
    }

    /// <summary>After a Reset: restore it, and re-read the screen size in case it changed.</summary>
    public static void OnResetDevice()
    {
        foreach (var f in new[] { _font, _fontLabel, _fontDesc })
            if (f != IntPtr.Zero)
                try { ((delegate* unmanaged[Stdcall]<IntPtr, int>)(*(IntPtr**)f)[17])(f); } catch { }
        _sized = false;
        _backBuffer = IntPtr.Zero;      // a reset retires every surface we had judged
        _rtKnown.Clear();
        Panel.OnResetDevice();
        Win32.Log("draw: font + sprite restored after Reset");
    }

    /// <summary>
    /// Is the device usable right now? IDirect3DDevice9::TestCooperativeLevel is vtable 3.
    /// </summary>
    /// <remarks>
    /// ⚠ MINIMISING LOSES THE DEVICE. Between losing it and a successful Reset, every font and
    /// sprite resource is invalid - drawing with one is a crash, and that is what kept killing the
    /// game on minimise and restore. D3D_OK (0) is the only state in which anything may be drawn;
    /// D3DERR_DEVICELOST and D3DERR_DEVICENOTRESET both mean wait.
    /// </remarks>
    static bool DeviceReady(IntPtr device)
    {
        try
        {
            var tcl = (delegate* unmanaged[Stdcall]<IntPtr, int>)(*(IntPtr**)device)[3];
            return tcl(device) == 0;
        }
        catch { return false; }
    }

    public static void Draw(IntPtr device)
    {
        // ⚠ ENGINE WORK FIRST, ABOVE EVERY DRAWING CHECK. What is queued here -- a level
        // change, a checkpoint reload -- is performed from EndScene because it touches engine
        // state that is mid-frame elsewhere, and it uses no device at all. It used to run below
        // the font and render-target checks, which are about whether the OVERLAY can draw: in a
        // windowed, tiled copy the target check goes permanently false once the window has been
        // resized ("size=1276x716 want=1280x720 -> skip"), so nothing queued ever ran and a level
        // asked for from the Servers page never loaded. Fullscreen never reaches that state, which
        // is why this worked when the launcher started the game and not when the server window
        // did. The author: "still doesent load in the level ... when im using mini ninjas server ... still
        // works for launcher."
        Watchdog.Drew();
        Console.GameApi.RunPending();
        Mp.MpBodies.Tick();            // a body still has to be moved in a copy that cannot draw
        // ⚠ ABOVE EVERY DRAWING CHECK. Building, placing and smoothing the second player has
        // nothing to do with whether the OVERLAY can draw, and putting this below the
        // present-target check once meant the body never existed at all in a windowed copy.
        Mp.P2Body.Tick();
        // ⚠ QUEUED COMMANDS DO NOT NEED TO DRAW (2026-11-24): this ran below the present-target check,
        // which fails on every frame in a windowed second copy (its target is 958x1046, not the screen),
        // so a server level change was queued (`load c07_night_castle`) and NEVER ran. Same for any
        // command a server rule or a wait queued.
        Console.DevConsole.RunDeferred();
        Console.Screenshot.Expire();

        if (!DeviceReady(device)) return;
        // ⚠ THE FONT AND THE TARGET CHECK COME FIRST. They used to sit behind "is anything
        // queued?", which meant the font was only ever created on a frame that already had a
        // popup — and made "nothing is queued" indistinguishable from "the draw is invisible".
        if (!EnsureFont(device)) return;
        if (!IsPresentTarget(device)) return;
        // ⚠ BEFORE ANYTHING OF OURS IS DRAWN: the frame target holds the game's world and HUD now, and none of the
        // overlay. A screenshot taken here has no console in it without the console ever being hidden.
        try { Console.Screenshot.Take(device); } catch { }

        // A fixed marker, on every frame, while OVERLAY_MARKER exists beside the game. This is
        // the one thing that separates "drawing does not show" from "the popup is mispositioned".
        if (_marker) Text("OVERLAY OK", 20, 20, 0xFF00FF00);

        // (the second player's animation step is driven from Present, which is once per frame by
        //  definition — see D3D9Hook.PresentDetour. It is deliberately NOT done here: EndScene runs
        //  several times a frame and this path can be skipped entirely in a windowed copy.)

        Console.Tuning.Tick();          // stamina / damage-taken / health ceiling, per frame
        Console.Binds.Tick();           // bound keys fire whether the console is open or not
        Console.UserSave.Flush();       // debounced: a held bind must not write every frame
        Console.BackgroundPlay.Retry(); // its window does not exist yet when the hooks go in
        Console.DevConsole.Tick();
        Console.Speedrun.Tick();
        Console.Speedrun.Draw();        // under the console, so an open console covers it
        Console.SnowPile.Draw();
        Console.InventoryPages.Draw();  // "Items: page 1 of 2" while the inventory shows a scroll with pages
        if (Console.Screenshot.Note is { } shot) Text(shot, 20, _h - 48, 0xFFE6E6E6);
        bool console = Console.DevConsole.Open;
        if (console) Console.ConsoleView.Draw();
        // the panel belongs to the console: it is reachable only while the console has the input
        if (console) Shading.ShadingPanel.Draw();

        List<Item> live;
        lock (_gate)
        {
            var now = Environment.TickCount64;
            _live.RemoveAll(i => now - i.T0 > HoldMs);
            if (_live.Count == 0) return;
            live = [.. _live];
        }

        // ⚠ ONLY DRAW ON THE FRAME THE WINDOW PRESENTS. The game calls EndScene several times per
        // frame — shadow maps, glow buffers — and anything drawn while one of those is bound is
        // simply never seen. The sound played and nothing appeared for exactly this reason. The
        // console guards the same way (rtIsFrame): compare the current render target against the
        // cached back buffer and skip every other pass.
        // ⚠ NOT FLUSH TO THE BOTTOM EDGE. 16px looked right next to a desktop toast but sits
        // too low over a game - it crowds the HUD and reads as falling off the screen.
        int y = _h - 72;
        for (int k = live.Count - 1; k >= 0; k--)
        {
            var it = live[k];
            long age = Environment.TickCount64 - it.T0;
            // slide up as it lands, the same easing as the launcher's toast
            double t = Math.Min(1.0, age / (double)FadeMs);
            int slide = (int)((1 - (1 - (1 - t) * (1 - t))) * 18);

            int x = _w - Panel.W - 16;
            int top = y - Panel.H + slide;

            Panel.Draw(device, it.Name, x, top, age);

            int tx = x + Panel.Pad + Panel.Icon + Panel.Gap;
            Text(_fontLabel, _drawLabel, "Achievement Unlocked!", tx, top + 15, 0xFF66C0F4);
            Text(_font, _drawText, it.Title, tx, top + 32, 0xFFFFFFFF);
            if (it.Desc.Length > 0) Text(_fontDesc, _drawDesc, it.Desc, tx, top + 57, 0xFF8F98A0);

            y -= Panel.H + 10;
        }
    }

    static bool EnsureFont(IntPtr device)
    {
        if (_font != IntPtr.Zero) { if (!_sized) Size(device); return true; }
        if (_tried) return false;
        _tried = true;
        try
        {
            // the back buffer tells us the screen size; the console does the same
            Size(device);
            var vt = *(IntPtr**)device;

            IntPtr d3dx = IntPtr.Zero;
            foreach (var n in new[] { "d3dx9_43.dll", "d3dx9_42.dll", "d3dx9_41.dll", "d3dx9_40.dll", "d3dx9_39.dll" })
            {
                d3dx = Win32.LoadLibraryW(n);
                if (d3dx != IntPtr.Zero && Win32.GetProcAddress(d3dx, "D3DXCreateFontW") != IntPtr.Zero) break;
                d3dx = IntPtr.Zero;
            }
            if (d3dx == IntPtr.Zero) { Win32.Log("draw: no d3dx9 with D3DXCreateFontW"); return false; }

            var createFont = (delegate* unmanaged[Stdcall]<IntPtr, int, uint, uint, uint, int, uint, uint, uint, uint, char*, IntPtr*, int>)
                             Win32.GetProcAddress(d3dx, "D3DXCreateFontW");

            // heights are the toast's point sizes turned into cell heights, scaled off the screen
            double k = _h / 1080.0;
            _font      = MakeFont(createFont, device, (int)(20 * k), 700);   // title   ~11pt bold
            _fontLabel = MakeFont(createFont, device, (int)(15 * k), 700);   // label   ~8.25pt bold
            _fontDesc  = MakeFont(createFont, device, (int)(15 * k), 400);   // desc    ~8.25pt
            _monoH = Math.Max(14, _h / 56);
            _fontMono  = MakeFontFace(createFont, device, _monoH, 400, "Consolas");
            if (_fontMono != IntPtr.Zero)
            {
                _drawMono = (*(IntPtr**)_fontMono)[15];
                // ⚠ ASK THE FONT, DO NOT GUESS. ID3DXFont::GetTextMetricsW (vtable 7) gives
                // TEXTMETRICW: tmHeight@0, tmAveCharWidth@20. Consolas is monospace so that IS the
                // glyph advance - and it has to be exact, or the caret, the syntax colouring and
                // mouse-to-column mapping all drift along the line.
                _monoW = Math.Max(5, _monoH / 2);
                try
                {
                    var tm = stackalloc int[16];
                    var gtm = (delegate* unmanaged[Stdcall]<IntPtr, int*, int>)(*(IntPtr**)_fontMono)[7];
                    if (gtm(_fontMono, tm) != 0)
                    {
                        if (tm[0] > 0) _monoH = tm[0];
                        if (tm[5] > 0) _monoW = tm[5];          // +20 bytes = index 5
                    }
                }
                catch { }
            }
            if (_font == IntPtr.Zero) { Win32.Log("draw: D3DXCreateFontW failed"); return false; }
            _drawText  = (*(IntPtr**)_font)[15];
            if (_fontLabel != IntPtr.Zero) _drawLabel = (*(IntPtr**)_fontLabel)[15];
            if (_fontDesc  != IntPtr.Zero) _drawDesc  = (*(IntPtr**)_fontDesc)[15];

            CacheBackBuffer(device);
            InstallShading(device);     // the shader-constant hooks, now that there is a device
            Win32.Log($"draw: font ready, screen {_w}x{_h}, charH {_charH}, " +
                      $"mono={(_fontMono != IntPtr.Zero ? $"Consolas {_monoH}px, charW {_monoW}" : "FAILED - falling back to Segoe UI")}");
            return true;
        }
        catch (Exception e) { Win32.Log("draw: font failed " + e.Message); return false; }
    }

    /// <summary>
    /// Remember the surface the window presents, and take the screen size from it. Slot 18 is
    /// GetBackBuffer; slot 12 on a surface is GetDesc.
    /// </summary>
    static void CacheBackBuffer(IntPtr device)
    {
        try
        {
            IntPtr surf;
            var get = (delegate* unmanaged[Stdcall]<IntPtr, uint, uint, uint, IntPtr*, int>)(*(IntPtr**)device)[18];
            if (get(device, 0, 0, 0 /* D3DBACKBUFFER_TYPE_MONO */, &surf) < 0 || surf == IntPtr.Zero) return;
            if (SurfaceSize(surf, out int w, out int h)) { _w = w; _h = h; _charH = Math.Max(14, _h / 56); }
            // ⚠ DO NOT HOLD THE REFERENCE. A surface still referenced makes Reset fail and the game
            // dies; only the pointer VALUE is wanted, and only as a fast path.
            Release(surf);
            _backBuffer = surf;
            _rtKnown.Clear();
            Win32.Log($"draw: back buffer = 0x{surf:x}, screen {_w}x{_h}");
        }
        catch { }
    }

    static bool SurfaceSize(IntPtr surf, out int w, out int h)
    {
        w = h = 0;
        try
        {
            var d = stackalloc uint[8];     // D3DSURFACE_DESC: ... Width @0x18, Height @0x1c
            var getDesc = (delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)(*(IntPtr**)surf)[12];
            if (getDesc(surf, d) != 0) return false;
            w = (int)d[6]; h = (int)d[7];
            return w > 0 && h > 0;
        }
        catch { return false; }
    }

    static void Release(IntPtr obj)
    {
        try { ((delegate* unmanaged[Stdcall]<IntPtr, uint>)(*(IntPtr**)obj)[2])(obj); } catch { }
    }

    /// <summary>
    /// Is the bound render target the one the player actually sees? Slot 38 is GetRenderTarget.
    /// </summary>
    /// <remarks>
    /// ⚠ POINTER EQUALITY ALONE IS NOT ENOUGH. Comparing against the surface GetBackBuffer
    /// returned holds in fullscreen and NOT in a window — the bound target rotates between
    /// surfaces — so the popup appeared for a split second and then never again. The console
    /// carries the same note. Fall back to the target's SIZE: a render target the size of the
    /// screen is the frame, and once one is recognised it is adopted so later frames take the
    /// cheap identity path. Judgements are cached per surface, and the cache is dropped on Reset.
    /// </remarks>
    static bool IsPresentTarget(IntPtr device)
    {
        if (_backBuffer == IntPtr.Zero) CacheBackBuffer(device);
        try
        {
            IntPtr rt;
            var get = (delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)(*(IntPtr**)device)[38];
            int grhr = get(device, 0, &rt);
            if (grhr < 0 || rt == IntPtr.Zero)
            {
                if (_probe < 12) { _probe++; Win32.Log($"probe: GetRenderTarget hr=0x{grhr:x8} rt=0x{rt:x}"); }
                return false;
            }
            bool ok;
            if (rt == _backBuffer) ok = true;
            else if (_rtKnown.TryGetValue(rt, out var known)) ok = known;
            else
            {
                bool got = SurfaceSize(rt, out int w, out int h);
                ok = got && w == _w && h == _h;
                _rtKnown[rt] = ok;
                // ⚠ ONE DIAGNOSTIC RUN. "Nothing drew at all" and "the check is wrong" look the
                // same from outside; this says exactly what EndScene had bound.
                if (_probe < 12)
                {
                    _probe++;
                    Win32.Log($"probe: rt=0x{rt:x} size={(got ? w + "x" + h : "?")} want={_w}x{_h} -> {(ok ? "FRAME" : "skip")}");
                }
                if (ok)
                {
                    _backBuffer = rt;        // adopt it; every later frame hits the fast path
                    Win32.Log($"draw: drawing on the {_w}x{_h} target the window presents (0x{rt:x})");
                }
            }
            Release(rt);                     // the GetRenderTarget AddRef, after we are done with it

            // ⚠ A RESIZED WINDOW MUST NOT BE A DEAD END. The size this compares against is read
            // once; after the window has been resized without a reset we have seen, nothing
            // matches it again and the overlay stops drawing for good. A long run of skips means
            // the measurement is stale, so it is taken again and the per-surface judgements
            // dropped. The judgements are what make this cheap, so this is deliberately rare.
            if (ok) _skips = 0;
            else if (++_skips > 600)
            {
                _skips = 0;
                // ⚠ RE-READ THE BACK BUFFER, NOT THE VIEWPORT. Size() reads the VIEWPORT, which is
                // the game's internal resolution and does NOT change when the window is resized,
                // so re-running it could only ever restore the stale number — which is what made
                // this permanent instead of self-healing. The back buffer's own descriptor is what
                // the render targets are sized like.
                _rtKnown.Clear();
                _backBuffer = IntPtr.Zero;
                _probe = 0;                  // and say what it finds this time
                CacheBackBuffer(device);
                Win32.Log($"draw: no target has matched for a while — the back buffer says {_w}x{_h}");
            }
            return ok;
        }
        catch { return false; }
    }

    /// <summary>Screen size from the viewport. IDirect3DDevice9 slot 48 is GetViewport.</summary>
    static void Size(IntPtr device)
    {
        try
        {
            var vp = stackalloc int[6];
            var getVp = (delegate* unmanaged[Stdcall]<IntPtr, int*, int>)(*(IntPtr**)device)[48];
            if (getVp(device, vp) >= 0 && vp[2] > 0 && vp[3] > 0) { _w = vp[2]; _h = vp[3]; }
        }
        catch { }
        if (_w <= 0 || _h <= 0) { _w = 1920; _h = 1080; }
        _charH = Math.Max(14, _h / 56);
        _sized = true;
    }

    /// <summary>One ID3DXFont at a given cell height and weight. Segoe UI, falling back to Arial.</summary>
    static IntPtr MakeFontFace(delegate* unmanaged[Stdcall]<IntPtr, int, uint, uint, uint, int, uint, uint, uint, uint, char*, IntPtr*, int> create,
                              IntPtr device, int height, uint weight, string face)
    {
        IntPtr f;
        fixed (char* p = face)
            if (create(device, Math.Max(10, height), 0, weight, 1, 0, 1, 0, 5, 0, p, &f) >= 0) return f;
        return IntPtr.Zero;
    }

    static IntPtr MakeFont(delegate* unmanaged[Stdcall]<IntPtr, int, uint, uint, uint, int, uint, uint, uint, uint, char*, IntPtr*, int> create,
                           IntPtr device, int height, uint weight)
    {
        foreach (var face in new[] { "Segoe UI", "Arial", "Consolas" })
        {
            IntPtr f;
            fixed (char* p = face)
            {
                // CLEARTYPE_QUALITY = 5, so the text matches the launcher rather than looking ragged
                if (create(device, Math.Max(10, height), 0, weight, 1, 0, 1, 0, 5, 0, p, &f) >= 0) return f;
            }
        }
        return IntPtr.Zero;
    }

    static void Text(IntPtr font, IntPtr fn, string s, int x, int y, uint colour)
    {
        if (fn == IntPtr.Zero) { Text(s, x, y, colour); return; }
        var rect = stackalloc int[4];
        var call = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, char*, int, int*, uint, uint, int>)fn;
        fixed (char* p = s)
        {
            rect[0] = x + 1; rect[1] = y + 1; rect[2] = x + 4000; rect[3] = y + 200;
            call(font, IntPtr.Zero, p, -1, rect, DT_NOCLIP, 0xC0000000);     // soft shadow
            rect[0] = x; rect[1] = y; rect[2] = x + 4000; rect[3] = y + 200;
            call(font, IntPtr.Zero, p, -1, rect, DT_NOCLIP, colour);
        }
    }

    /// <summary>A line in the middle of the screen's width, in the popup's big face.</summary>
    public static void Centered(string s, int y, uint colour)
    {
        if (_drawText == IntPtr.Zero) return;
        var rect = stackalloc int[4];
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, char*, int, int*, uint, uint, int>)_drawText;
        fixed (char* p = s)
            for (int k = 0; k < 2; k++)                     // a shadow, then the line
            {
                int d = k == 0 ? 2 : 0;
                rect[0] = d; rect[1] = y + d; rect[2] = _w + d; rect[3] = y + 200;
                fn(_font, IntPtr.Zero, p, -1, rect, DT_NOCLIP | 1 /* DT_CENTER */, k == 0 ? 0xD0000000 : colour);
            }
    }

    static void Text(string s, int x, int y, uint colour)
    {
        if (_drawText == IntPtr.Zero) return;
        var rect = stackalloc int[4];
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, char*, int, int*, uint, uint, int>)_drawText;
        fixed (char* p = s)
        {
            rect[0] = x + 1; rect[1] = y + 1; rect[2] = x + 4000; rect[3] = y + 200;
            fn(_font, IntPtr.Zero, p, -1, rect, DT_NOCLIP, 0xFF000000);     // shadow
            rect[0] = x; rect[1] = y; rect[2] = x + 4000; rect[3] = y + 200;
            fn(_font, IntPtr.Zero, p, -1, rect, DT_NOCLIP, colour);
        }
    }
}

/// <summary>The unlock sound, played through MCI from inside the game.</summary>
internal static class Sound
{
    static string? _file;
    static bool _open, _failed;

    public static void Configure(string? file) => _file = file;

    public static void Play()
    {
        if (_failed || string.IsNullOrEmpty(_file)) return;
        try
        {
            if (!_open)
            {
                if (Win32.mciSendStringW($"open \"{_file}\" type mpegvideo alias mnachv", IntPtr.Zero, 0, IntPtr.Zero) != 0
                 && Win32.mciSendStringW($"open \"{_file}\" alias mnachv", IntPtr.Zero, 0, IntPtr.Zero) != 0)
                { _failed = true; Win32.Log("sound: MCI refused the file"); return; }
                _open = true;
            }
            Win32.mciSendStringW("play mnachv from 0", IntPtr.Zero, 0, IntPtr.Zero);
        }
        catch { _failed = true; }
    }
}
