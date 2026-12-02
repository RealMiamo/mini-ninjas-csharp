using System.Runtime.InteropServices;

namespace MiniNinjas.Overlay;

/// <summary>
/// The popup's artwork: the gradient panel and the achievement icons, drawn with ID3DXSprite.
/// </summary>
/// <remarks>
/// ⚠ THE OVERLAY WAS TEXT-ONLY BEFORE THIS. The panel was rows of block characters and there was
/// no icon at all, because ID3DXFont is all the Frida console ever used. A sprite plus two
/// textures gets the real design — the same dark-blue gradient and 64px artwork as the launcher's
/// own toast.
/// <para>
/// ⚠ EVERYTHING HERE IS DEVICE-OWNED. The sprite and both textures must be released before a
/// Reset and rebuilt after, exactly like the font; a surviving reference makes Reset fail and the
/// game dies.
/// </para>
/// </remarks>
internal static unsafe class Panel
{
    public const int W = 380, H = 92, Pad = 10, Icon = 64, Gap = 13;

    static IntPtr _sprite, _panelTex, _shineTex;
    static readonly Dictionary<string, IntPtr> _icons = [];
    static IntPtr _d3dx;
    static bool _failed;

    // ID3DXSprite: 8 Begin, 9 Draw, 11 End, 12 OnLostDevice, 13 OnResetDevice
    const int SP_BEGIN = 8, SP_DRAW = 9, SP_END = 11, SP_LOST = 12, SP_RESET = 13;
    const uint ALPHABLEND = 0x10;

    static IntPtr D3dx()
    {
        if (_d3dx != IntPtr.Zero) return _d3dx;
        foreach (var n in new[] { "d3dx9_43.dll", "d3dx9_42.dll", "d3dx9_41.dll", "d3dx9_40.dll",
                                  "d3dx9_39.dll", "d3dx9_38.dll", "d3dx9_37.dll", "d3dx9_34.dll" })
        {
            var h = Win32.LoadLibraryW(n);
            if (h != IntPtr.Zero && Win32.GetProcAddress(h, "D3DXCreateSprite") != IntPtr.Zero)
            { _d3dx = h; break; }
        }
        return _d3dx;
    }

    public static bool Ensure(IntPtr device)
    {
        if (_failed) return false;
        if (_sprite != IntPtr.Zero && _panelTex != IntPtr.Zero) return true;
        try
        {
            var dx = D3dx();
            if (dx == IntPtr.Zero) { _failed = true; Win32.Log("panel: no d3dx9 with D3DXCreateSprite"); return false; }

            if (_sprite == IntPtr.Zero)
            {
                var create = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Win32.GetProcAddress(dx, "D3DXCreateSprite");
                IntPtr sp;
                int hr = create(device, &sp);
                if (hr < 0) { _failed = true; Win32.Log($"panel: D3DXCreateSprite hr=0x{hr:x8}"); return false; }
                _sprite = sp;
            }
            if (_panelTex == IntPtr.Zero) _panelTex = MakePanel(device, dx);
            if (_shineTex == IntPtr.Zero) _shineTex = MakeShine(device, dx);
            Win32.Log($"panel: sprite=0x{_sprite:x} panel=0x{_panelTex:x}");
            return _panelTex != IntPtr.Zero;
        }
        catch (Exception e) { _failed = true; Win32.Log("panel: " + e.Message); return false; }
    }

    /// <summary>The gradient panel, generated once: #2a475e → #1b2838 with a blue-tinted border.</summary>
    static IntPtr MakePanel(IntPtr device, IntPtr dx)
    {
        var createTex = (delegate* unmanaged[Stdcall]<IntPtr, uint, uint, uint, uint, uint, uint, IntPtr*, int>)
                        Win32.GetProcAddress(dx, "D3DXCreateTexture");
        IntPtr tex;
        // D3DFMT_A8R8G8B8 = 21, D3DPOOL_MANAGED = 1
        if (createTex(device, W, H, 1, 0, 21, 1, &tex) < 0) { Win32.Log("panel: CreateTexture failed"); return IntPtr.Zero; }

        var vt = *(IntPtr**)tex;
        var lockRect = (delegate* unmanaged[Stdcall]<IntPtr, uint, LOCKED_RECT*, IntPtr, uint, int>)vt[19];
        var unlock = (delegate* unmanaged[Stdcall]<IntPtr, uint, int>)vt[20];
        LOCKED_RECT lr;
        if (lockRect(tex, 0, &lr, IntPtr.Zero, 0) < 0) { Win32.Log("panel: LockRect failed"); return tex; }
        for (int y = 0; y < H; y++)
        {
            var row = (uint*)((byte*)lr.pBits + y * lr.Pitch);
            for (int x = 0; x < W; x++)
            {
                // the same 135° gradient the launcher's toast uses
                double t = Math.Min(1.0, (x / (double)W * 0.6) + (y / (double)H * 0.6));
                int r = (int)(0x2a + (0x1b - 0x2a) * t);
                int g = (int)(0x47 + (0x28 - 0x47) * t);
                int b = (int)(0x5e + (0x38 - 0x5e) * t);
                uint c = 0xF2000000u | (uint)(r << 16) | (uint)(g << 8) | (uint)b;
                bool edge = x == 0 || y == 0 || x == W - 1 || y == H - 1;
                row[x] = edge ? 0xFF3C6E8Fu : c;
            }
        }
        unlock(tex, 0);
        return tex;
    }

    /// <summary>
    /// The sweeping white highlight, as one wide texture holding a single slanted band.
    /// </summary>
    /// <remarks>
    /// The band is animated by moving the SOURCE rectangle rather than the sprite, so it is
    /// clipped to the panel for free — the same effect as the prototype's
    /// `linear-gradient(105deg, transparent 32%, rgba(255,255,255,.17) 48%, transparent 64%)`
    /// translating across. The texture is three panels wide so the band can start and finish
    /// completely outside the visible window.
    /// </remarks>
    static IntPtr MakeShine(IntPtr device, IntPtr dx)
    {
        var createTex = (delegate* unmanaged[Stdcall]<IntPtr, uint, uint, uint, uint, uint, uint, IntPtr*, int>)
                        Win32.GetProcAddress(dx, "D3DXCreateTexture");
        IntPtr tex;
        const int SW = W * 3;
        if (createTex(device, SW, H, 1, 0, 21, 1, &tex) < 0) { Win32.Log("panel: shine texture failed"); return IntPtr.Zero; }
        var vt = *(IntPtr**)tex;
        var lockRect = (delegate* unmanaged[Stdcall]<IntPtr, uint, LOCKED_RECT*, IntPtr, uint, int>)vt[19];
        var unlock = (delegate* unmanaged[Stdcall]<IntPtr, uint, int>)vt[20];
        LOCKED_RECT lr;
        if (lockRect(tex, 0, &lr, IntPtr.Zero, 0) < 0) return tex;
        const double centre = 0.5, half = 0.055, peak = 0.30;
        for (int y = 0; y < H; y++)
        {
            var row = (uint*)((byte*)lr.pBits + y * lr.Pitch);
            for (int x = 0; x < SW; x++)
            {
                // slant it ~105 degrees, like the css gradient
                double u = (x + (H - y) * 0.27) / SW;
                double d = Math.Abs(u - centre) / half;
                double a = d >= 1 ? 0 : peak * (1 - d) * (1 - d);
                row[x] = ((uint)(a * 255) << 24) | 0x00FFFFFFu;
            }
        }
        unlock(tex, 0);
        return tex;
    }

    /// <summary>The achievement artwork, from the launcher's own icon folder, loaded once each.</summary>
    static IntPtr IconFor(IntPtr device, string name)
    {
        if (_icons.TryGetValue(name, out var t)) return t;
        IntPtr tex = IntPtr.Zero;
        try
        {
            var dx = D3dx();
            var load = (delegate* unmanaged[Stdcall]<IntPtr, char*, IntPtr*, int>)
                       Win32.GetProcAddress(dx, "D3DXCreateTextureFromFileW");
            if (load != null)
            {
                // the game runs from <launcher>/ModdedGame, so the icons sit one level up
                var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "achievements"));
                foreach (var ext in new[] { ".jpg", ".png", ".jpeg", ".webp" })
                {
                    var p = Path.Combine(root, name + ext);
                    if (!File.Exists(p)) continue;
                    fixed (char* wp = p)
                    {
                        IntPtr got;
                        if (load(device, wp, &got) >= 0) { tex = got; Win32.Log($"panel: icon {name}{ext}"); }
                    }
                    break;
                }
            }
        }
        catch (Exception e) { Win32.Log("panel: icon " + e.Message); }
        _icons[name] = tex;
        return tex;
    }

    /// <summary>Draw one popup's panel and icon. Text is drawn afterwards by the font.</summary>
    public static void Draw(IntPtr device, string name, int x, int y, long ageMs)
    {
        if (!Ensure(device)) return;
        var vt = *(IntPtr**)_sprite;
        var begin = (delegate* unmanaged[Stdcall]<IntPtr, uint, int>)vt[SP_BEGIN];
        var draw = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, float*, float*, uint, int>)vt[SP_DRAW];
        var end = (delegate* unmanaged[Stdcall]<IntPtr, int>)vt[SP_END];

        if (begin(_sprite, ALPHABLEND) < 0) return;
        try
        {
            var pos = stackalloc float[3];
            pos[0] = x; pos[1] = y; pos[2] = 0;
            draw(_sprite, _panelTex, IntPtr.Zero, null, pos, 0xFFFFFFFF);

            var icon = IconFor(device, name);
            if (icon != IntPtr.Zero)
            {
                pos[0] = x + Pad; pos[1] = y + (H - Icon) / 2f; pos[2] = 0;
                draw(_sprite, icon, IntPtr.Zero, null, pos, 0xFFFFFFFF);
            }

            // the highlight sweeps once, shortly after it lands, over panel AND icon
            const long delay = 160, dur = 850;
            if (_shineTex != IntPtr.Zero && ageMs >= delay && ageMs <= delay + dur)
            {
                double t = (ageMs - delay) / (double)dur;
                var src = stackalloc int[4];
                src[0] = (int)((1 - t) * 2 * W); src[1] = 0;
                src[2] = src[0] + W;             src[3] = H;
                pos[0] = x; pos[1] = y; pos[2] = 0;
                draw(_sprite, _shineTex, (IntPtr)src, null, pos, 0xFFFFFFFF);
            }
        }
        finally { end(_sprite); }
    }

    public static void OnLostDevice()
    {
        if (_sprite != IntPtr.Zero)
            try { ((delegate* unmanaged[Stdcall]<IntPtr, int>)(*(IntPtr**)_sprite)[SP_LOST])(_sprite); } catch { }
    }

    public static void OnResetDevice()
    {
        if (_sprite != IntPtr.Zero)
            try { ((delegate* unmanaged[Stdcall]<IntPtr, int>)(*(IntPtr**)_sprite)[SP_RESET])(_sprite); } catch { }
    }

    /// <summary>A new device invalidates every one of these.</summary>
    public static void DeviceChanged()
    {
        _sprite = IntPtr.Zero;
        _panelTex = IntPtr.Zero;
        _shineTex = IntPtr.Zero;
        _icons.Clear();
        _failed = false;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct LOCKED_RECT { public int Pitch; public IntPtr pBits; }
}
