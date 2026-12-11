using MiniNinjas.Launcher.Skins;
using MiniNinjas.Overlay.Console;
using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay.Tpf;

/// <summary>
/// The crosshairs made in the launcher: the game has ONE picture of a crosshair, whoever is aiming, and this
/// paints another into it whenever the ninja changes.
/// </summary>
/// <remarks>
/// The picture is "Userinterface/Crosshairs/Crosshair_Add_01", 128 x 128, the same in every level; it is known by
/// its hash as a texture pack would know it (<see cref="TextureSwap"/> finds it). What to paint comes out of
/// overlay_crosshair.txt next to the game ("hiro=lines=...", "futo=game"), which the launcher writes -- also while
/// the game runs, and it is looked at again every second.
/// </remarks>
internal static unsafe class CrosshairSwap
{
    const uint Picture = 0x1B36C861;
    const int Argb = 21, Managed = 1;                       // D3DFMT_A8R8G8B8, D3DPOOL_MANAGED
    const int VT_ADDREF = 1, VT_RELEASE = 2, VT_LOCK = 19, VT_UNLOCK = 20;
    const uint GAME_DATA = 0x86382c;
    const int NINJA_MODELS = 0xa8c;                         // ZFFGameData::m_aNinjaPrimMap: whose model is which ninja's (0x66c620)
    // ⚠ the game's own numbers (0x5c4a90 goes by the actors' names): Hiro is the LAST one
    static readonly (int At, string Who)[] Ninjas = [(13, "hiro"), (1, "futo"), (2, "kunoichi"), (3, "shun"), (4, "suzume"), (5, "tora")];

    sealed class Copy { public IntPtr Tex; public required byte[] Own; public string Shown = ""; }
    static readonly List<Copy> _copies = [];
    static readonly object _gate = new();
    static Dictionary<string, string> _use = [];
    static string _who = "", _said = "";
    static DateTime _stamp;
    static long _next, _nextRead;
    static (string Text, byte[] Bgra) _drawn = ("", []);

    static string FilePath => Path.Combine(AppContext.BaseDirectory, "overlay_crosshair.txt");

    /// <summary>The launcher left word about crosshairs.</summary>
    public static bool On { get; private set; }

    public static void Start()
    {
        On = File.Exists(FilePath);
        if (On) ReadFile();
    }

    /// <summary>Could this be the picture? (So that nothing else has to be looked through for it.)</summary>
    public static bool Could(int w, int h, int fmt) => On && w == Crosshair.Side && h == Crosshair.Side && fmt == Argb;

    public static bool Is(uint hash) => hash == Picture;

    static void ReadFile()
    {
        try
        {
            var stamp = File.GetLastWriteTimeUtc(FilePath);
            if (stamp == _stamp) return;
            var use = new Dictionary<string, string>();
            foreach (var line in File.ReadAllLines(FilePath))
                if (line.IndexOf('=') is var at && at > 0) use[line[..at].Trim()] = line[(at + 1)..].Trim();
            _use = use;
            _stamp = stamp;
        }
        catch { }          // being written this moment: next time
    }

    /// <summary>Which ninja is being played. An animal one of them has gone into is still that ninja.</summary>
    static string Who()
    {
        try
        {
            var player = GameApi.Player();
            if (player == IntPtr.Zero) return _who;
            var data = *(IntPtr*)Mem.Va(GAME_DATA);
            if (!Mem.Readable(data + NINJA_MODELS, 14 * 4) || !Mem.Readable(player + 4, 4)) return _who;
            var geom = *(IntPtr*)(player + 4);
            if (!Mem.Readable(geom + 0x68, 4)) return _who;
            uint model = *(uint*)(geom + 0x68);
            if (model != 0)
                foreach (var (at, who) in Ninjas)
                    if (*(uint*)(data + NINJA_MODELS + at * 4) == model) return _who = who;
        }
        catch { }
        return _who;
    }

    static string Wanted()
    {
        var use = _use;
        var who = Who();
        return use.TryGetValue(who, out var mine) ? mine : use.TryGetValue(Crosshair.Global, out var all) ? all : Crosshair.Game;
    }

    /// <summary>The game is putting the picture in <paramref name="tex"/>, and has not let go of it yet.</summary>
    public static void Found(IntPtr tex, int pool, IntPtr bits, int pitch)
    {
        const int row = Crosshair.Side * 4;
        if (pitch < row || !Mem.Readable(bits, pitch * (Crosshair.Side - 1) + row)) return;
        var copy = new Copy { Tex = tex, Own = new byte[row * Crosshair.Side] };
        for (int y = 0; y < Crosshair.Side; y++) new ReadOnlySpan<byte>((byte*)bits + y * pitch, row).CopyTo(copy.Own.AsSpan(y * row));
        copy.Shown = Wanted();
        Paint(bits, pitch, copy.Own, copy.Shown);
        Win32.Log($"crosshair: the game's picture is here (pool {pool}); it shows {copy.Shown}");
        // ⚠ ONLY THE KIND THAT CAN BE WRITTEN TO AGAIN, and a hold on it, or the game may free it under us. (A
        // hold on the other kinds would make the device's Reset fail.)
        if (pool != Managed) return;
        ((delegate* unmanaged[Stdcall]<IntPtr, uint>)(*(IntPtr**)tex)[VT_ADDREF])(tex);
        lock (_gate) _copies.Add(copy);
    }

    /// <summary>Every frame, on the thread the game draws on.</summary>
    public static void Tick()
    {
        if (!On) return;
        long now = Environment.TickCount64;
        if (now < _next) return;
        _next = now + 100;
        if (now >= _nextRead) { _nextRead = now + 1000; ReadFile(); }
        var want = Wanted();
        if (_who + want != _said)
        {
            _said = _who + want;
            Win32.Log($"crosshair: {(_who.Length > 0 ? _who : "nobody yet")} -> {want}");
        }
        lock (_gate)
            for (int i = _copies.Count - 1; i >= 0; i--)
            {
                var c = _copies[i];
                var vt = *(IntPtr**)c.Tex;
                // the level it was for is gone: only we still have it
                ((delegate* unmanaged[Stdcall]<IntPtr, uint>)vt[VT_ADDREF])(c.Tex);
                if (((delegate* unmanaged[Stdcall]<IntPtr, uint>)vt[VT_RELEASE])(c.Tex) <= 1)
                {
                    _copies.RemoveAt(i);
                    ((delegate* unmanaged[Stdcall]<IntPtr, uint>)vt[VT_RELEASE])(c.Tex);
                    continue;
                }
                if (c.Shown == want) continue;
                c.Shown = want;                 // (tried once: what does not work now does not work in a moment)
                var locked = stackalloc IntPtr[2];          // D3DLOCKED_RECT { INT Pitch; void* pBits; }
                int hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, IntPtr, uint, int>)vt[VT_LOCK])(c.Tex, 0, locked, IntPtr.Zero, 0);
                if (hr < 0) { Win32.Log($"crosshair: the picture could not be changed (0x{(uint)hr:x8})"); continue; }
                Paint(locked[1], (int)locked[0], c.Own, want);
                ((delegate* unmanaged[Stdcall]<IntPtr, uint, int>)vt[VT_UNLOCK])(c.Tex, 0);
            }
    }

    static void Paint(IntPtr bits, int pitch, byte[] own, string want)
    {
        const int row = Crosshair.Side * 4;
        if (bits == IntPtr.Zero || pitch < row) return;
        byte[] px = own;
        if (Crosshair.Read(want) is { } look)
        {
            if (_drawn.Text != want)
            {
                var rgba = look.Draw();
                for (int i = 0; i + 3 < rgba.Length; i += 4) (rgba[i], rgba[i + 2]) = (rgba[i + 2], rgba[i]);      // the game's is blue first
                _drawn = (want, rgba);
            }
            px = _drawn.Bgra;
        }
        for (int y = 0; y < Crosshair.Side; y++) px.AsSpan(y * row, row).CopyTo(new Span<byte>((byte*)bits + y * pitch, row));
    }
}
