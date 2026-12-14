using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay.Tpf;

/// <summary>
/// Texmod-style live texture replacement: hash what the game uploads, swap what matches.
/// </summary>
/// <remarks>
/// Fully reactive, with no per-game hash database. A .tpf names the hashes it targets; every
/// texture the game creates is hashed once, the first time it is unlocked, and a match is encoded
/// to that texture's own live size and format and written in. This is how Texmod itself works.
/// <para>
/// ⚠ ONLY FIXED D3D9 VTABLE SLOTS ARE USED - CreateTexture 23, LockRect 19, UnlockRect 20. They are
/// the same in every D3D9 game, so nothing here depends on a ninja.exe address.
/// </para>
/// <para>
/// ⚠ HASH EACH TEXTURE AT MOST ONCE. A static texture re-locked every frame would otherwise re-pay
/// the CRC-32 for the whole level.
/// </para>
/// <para>
/// ⚠ AND CLEAR THAT FLAG IN CreateTexture. A level change frees textures and the driver is free to
/// hand a freed texture's address to a new, unrelated one - so without clearing, a NEW texture at a
/// REUSED address inherits the old one's "already hashed" mark and is skipped forever. This was a
/// real, reproduced bug in the Frida version: it worked on one level and silently failed on the
/// next.
/// </para>
/// <para>
/// ⚠ THE REPLACEMENT IS WRITTEN INSIDE THE GAME'S OWN UNLOCK, on entry, while the lock is still
/// valid. The Frida version could not do this - its answer arrived by message from another process,
/// long after the texture's one and only natural lock had closed, so it had to re-Lock the texture
/// later and could only legally do so from EndScene (locking off the device thread on a device not
/// created D3DCREATE_MULTITHREADED is undefined behaviour, and was the cause of "works sometimes,
/// depends what else is enabled"). In-process there is no message and no other thread: this detour
/// already runs on the device thread inside the lock, so the whole queue, the re-lock and the race
/// disappear.
/// </para>
/// </remarks>
internal static unsafe class TextureSwap
{
    const int VT_CREATE_TEXTURE = 23;
    const int VT_LOCK_RECT = 19, VT_UNLOCK_RECT = 20;

    sealed class Info
    {
        public int W, H, Fmt, Pool;
        public IntPtr Bits;
        public int Pitch, Level = -1;
        public bool Hashed;
    }

    static readonly Dictionary<IntPtr, Info> _tex = [];
    static readonly Dictionary<uint, TpfFile.Entry> _targets = [];
    static readonly Dictionary<(uint Hash, int Bytes), byte[]?> _ready = [];
    static readonly object _gate = new();

    static IntPtr _origCreate, _origLock, _origUnlock;
    static bool _texVtHooked;

    public static bool Installed { get; private set; }
    public static int Targets { get { lock (_gate) return _targets.Count; } }
    public static int Swapped { get; private set; }
    public static int Hashed { get; private set; }

    /// <summary>Load every .tpf given, and hook the device if anything wants replacing.</summary>
    public static void Install(IntPtr device, IEnumerable<string> tpfPaths)
    {
        try
        {
            lock (_gate)
            {
                foreach (var p in tpfPaths)
                    foreach (var kv in TpfFile.Read(p))
                        _targets[kv.Key] = kv.Value;
            }
            if (Targets == 0 && !CrosshairSwap.On && !LiveDraw.On) { Win32.Log("tpf: no replacements to apply"); return; }
            if (Installed || device == IntPtr.Zero) return;

            var vt = *(IntPtr**)device;
            _origCreate = Detour.Install(vt[VT_CREATE_TEXTURE],
                (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint, uint, uint, uint, uint, uint, IntPtr*, IntPtr*, int>)
                &CreateTextureDetour);
            Installed = _origCreate != IntPtr.Zero;
            Win32.Log($"tpf: {Targets} target hash(es), CreateTexture hooked={Installed}");
        }
        catch (Exception e) { Win32.Log("tpf: install threw " + e.Message); }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int CreateTextureDetour(IntPtr dev, uint w, uint h, uint levels, uint usage,
                                   uint fmt, uint pool, IntPtr* outTex, IntPtr* shared)
    {
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, uint, uint, uint, uint, IntPtr*, IntPtr*, int>)
                  _origCreate)(dev, w, h, levels, usage, fmt, pool, outTex, shared);
        try
        {
            if (hr >= 0 && outTex != null && *outTex != IntPtr.Zero)
            {
                var t = *outTex;
                lock (_gate)
                {
                    // a genuinely new object, even at a reused address - so the mark goes too
                    _tex[t] = new Info { W = (int)w, H = (int)h, Fmt = (int)fmt, Pool = (int)pool };
                }
                HookTextureVTable(t);
            }
        }
        catch { }
        return hr;
    }

    /// <summary>
    /// Hook LockRect/UnlockRect once.
    /// </summary>
    /// <remarks>
    /// Every IDirect3DTexture9 of a kind shares one vtable, and these are detours on the FUNCTIONS,
    /// so doing this for the first texture covers every texture the game ever creates.
    /// </remarks>
    static void HookTextureVTable(IntPtr tex)
    {
        if (_texVtHooked) return;
        try
        {
            var vt = *(IntPtr**)tex;
            _origLock = Detour.Install(vt[VT_LOCK_RECT],
                (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, uint, int>)&LockDetour);
            _origUnlock = Detour.Install(vt[VT_UNLOCK_RECT],
                (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint, int>)&UnlockDetour);
            _texVtHooked = _origLock != IntPtr.Zero && _origUnlock != IntPtr.Zero;
            Win32.Log($"tpf: LockRect hooked={_origLock != IntPtr.Zero} UnlockRect hooked={_origUnlock != IntPtr.Zero}");
        }
        catch (Exception e) { Win32.Log("tpf: texture vtable " + e.Message); }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int LockDetour(IntPtr self, uint level, IntPtr locked, IntPtr rect, uint flags)
    {
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, uint, int>)_origLock)
                 (self, level, locked, rect, flags);
        try
        {
            if (hr >= 0 && locked != IntPtr.Zero)
            {
                lock (_gate)
                {
                    if (_tex.TryGetValue(self, out var i))
                    {
                        // D3DLOCKED_RECT { INT Pitch; void* pBits; }
                        i.Pitch = *(int*)locked;
                        i.Bits = *(IntPtr*)((nint)locked + IntPtr.Size);
                        i.Level = (int)level;
                    }
                }
            }
        }
        catch { }
        return hr;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int UnlockDetour(IntPtr self, uint level)
    {
        try { MaybeSwap(self); } catch { }
        return ((delegate* unmanaged[Stdcall]<IntPtr, uint, int>)_origUnlock)(self, level);
    }

    static void MaybeSwap(IntPtr self)
    {
        Info i;
        lock (_gate)
        {
            if (!_tex.TryGetValue(self, out var found)) return;
            i = found;
            if (i.Level != 0 || i.Hashed || i.Bits == IntPtr.Zero || i.Pitch <= 0) return;
            i.Hashed = true;
        }

        // the crosshair (CrosshairSwap): with no texture packs on, the only picture worth looking through
        bool cross = CrosshairSwap.Could(i.W, i.H, i.Fmt);
        // and the pictures the Inventory can change while the game runs (LiveDraw)
        bool live = LiveDraw.On && (i.Fmt is Encode.DXT1 or Encode.DXT5);
        if (!cross && Targets == 0 && !live) return;

        bool dxt = i.Fmt is Encode.DXT1 or Encode.DXT3 or Encode.DXT5;
        // ⚠ A COMPRESSED "ROW" IS FOUR PIXEL ROWS OF BLOCKS, so the byte count is the pitch times
        // the number of BLOCK rows - using the pixel height would hash four times too much and
        // never match.
        int rows = dxt ? Math.Max(1, (i.H + 3) / 4) : i.H;
        long n = (long)i.Pitch * rows;
        if (n <= 0 || n > 64 * 1024 * 1024) return;
        int nbytes = (int)n;
        live = live && LiveDraw.Could(nbytes, i.Fmt);
        if (!cross && Targets == 0 && !live) return;

        if (!Mem.Readable(i.Bits, Math.Min(nbytes, 4096))) return;
        uint hash = Crc32.TexmodHash(new ReadOnlySpan<byte>((void*)i.Bits, nbytes));
        Hashed++;

        TpfFile.Entry? want;
        lock (_gate) _targets.TryGetValue(hash, out want);
        if (want is not null) Replace(i, want, hash, dxt, nbytes);
        // (after a texture pack's: the pack's is what it goes back to)
        if (cross && CrosshairSwap.Is(hash)) CrosshairSwap.Found(self, i.Pool, i.Bits, i.Pitch);
        if (live && LiveDraw.Watches(hash)) LiveDraw.Found(self, i.Pool, i.W, i.H, i.Fmt, hash);
    }

    static void Replace(Info i, TpfFile.Entry want, uint hash, bool dxt, int nbytes)
    {
        // ⚠ CACHE BY HASH AND SIZE TOGETHER. The same texture content can legitimately appear at
        // different dimensions on different levels, and a replacement encoded for one size must not
        // be reused for the other.
        byte[]? bytes;
        var key = (hash, nbytes);
        lock (_gate)
        {
            if (!_ready.TryGetValue(key, out bytes))
            {
                bytes = Build(want, i, dxt, nbytes);
                _ready[key] = bytes;                 // null is cached too: do not retry every lock
                Win32.Log(bytes is null
                    ? $"tpf: 0x{hash:x8} matched {want.FileName} but could not be encoded for {i.W}x{i.H} fmt {i.Fmt}"
                    : $"tpf: 0x{hash:x8} -> {want.FileName} ({i.W}x{i.H}, {bytes.Length} bytes)");
            }
        }
        if (bytes is null) return;

        Write(i, bytes, dxt, nbytes);
        Swapped++;
    }

    static byte[]? Build(TpfFile.Entry e, Info i, bool dxt, int nbytes)
    {
        var bgra = Png.Decode(e.Data, out int sw, out int sh);
        if (bgra is null)
        {
            Win32.Log($"tpf: {e.FileName} is not a PNG this build can read");
            return null;
        }
        bgra = Encode.Resize(bgra, sw, sh, i.W, i.H);

        if (dxt)
            return i.Fmt == Encode.DXT1 ? Encode.Dxt1(bgra, i.W, i.H) : Encode.Dxt5(bgra, i.W, i.H);

        if (!Encode.IsRaw(i.Fmt)) return null;
        var raw = Encode.Raw(bgra, i.W, i.H, i.Pitch, i.Fmt);
        return raw is not null && raw.Length == nbytes ? raw : raw;
    }

    /// <summary>
    /// Copy the encoded bytes into the live lock.
    /// </summary>
    /// <remarks>
    /// ⚠ ROW BY ROW, AT THE DRIVER'S PITCH. The reported pitch may carry alignment padding beyond
    /// the tightly packed width, so a single block copy would shear the image. For compressed
    /// formats a row here is one row of 4x4 blocks.
    /// </remarks>
    static void Write(Info i, byte[] bytes, bool dxt, int nbytes)
    {
        int rowBytes, rows;
        if (dxt)
        {
            int bw = Math.Max(1, (i.W + 3) / 4);
            rowBytes = bw * (i.Fmt == Encode.DXT1 ? 8 : 16);
            rows = Math.Max(1, (i.H + 3) / 4);
        }
        else
        {
            rows = i.H;
            rowBytes = bytes.Length / Math.Max(1, rows);
        }

        if (rowBytes <= 0 || rowBytes > i.Pitch) return;        // would overrun the lock
        if ((long)rowBytes * rows > bytes.Length) return;

        fixed (byte* src = bytes)
            for (int y = 0; y < rows; y++)
                Buffer.MemoryCopy(src + y * rowBytes, (byte*)i.Bits + (long)y * i.Pitch,
                                  i.Pitch, rowBytes);
    }

    public static string Status() =>
        !Installed
            ? $"{Targets} target(s) loaded, not hooked"
            : $"{Targets} target(s), {Hashed} texture(s) hashed, {Swapped} swap(s) applied";
}
