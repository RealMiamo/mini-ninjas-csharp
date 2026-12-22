using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MiniNinjas.Mods;
using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay.Tpf;

/// <summary>
/// The Inventory changed while the game runs: the new models are drawn where the game draws the old ones, and the new
/// pictures painted into the ones the game has. Nothing is reloaded (the author 2026-12-13: "i dont want it too reload at all
/// i just want it too change the model live because i want too later on intergate inventory into the game itself").
/// </summary>
/// <remarks>
/// What to do comes from overlay_looks.bin beside the game (the launcher's LiveLooks; the format is
/// <see cref="LiveLooksFile"/>), looked at again every second.
/// <list type="bullet">
/// <item><b>Models.</b> The game draws every piece of a model with one DrawIndexedPrimitive, straight from the piece's
///   level-file data. A draw with as many triangles as a piece that changes is looked at once: the start of its
///   triangle list and of its points are read out of the game's buffers and compared (<see cref="LiveLooksFile.Mesh"/>).
///   When it is that piece, our own buffers are drawn instead, with everything else as the game set it (its bones,
///   its picture, its shaders) -- or nothing, when the piece is hidden.</item>
/// <item><b>Pictures.</b> Every picture the Inventory can change is held on to from the moment it loads
///   (<see cref="TextureSwap"/> hashes it, as for a texture pack), as <see cref="CrosshairSwap"/> does; when a new one is
///   wanted it is painted in, mip by mip, and the game's own put back when it is not.</item>
/// </list>
/// ⚠ The keys are of what the game LOADED: the files the last Launch made. Changing back is just another entry.
/// </remarks>
internal static unsafe class LiveDraw
{
    // IDirect3DDevice9
    const int VT_CREATE_VB = 26, VT_CREATE_IB = 27, VT_DIP = 82;
    const int VT_SET_STREAM = 100, VT_GET_STREAM = 101, VT_SET_INDICES = 104, VT_GET_INDICES = 105;
    // IUnknown; IDirect3DVertexBuffer9 / IDirect3DIndexBuffer9; IDirect3DTexture9
    const int VT_ADDREF = 1, VT_RELEASE = 2, VT_BUF_LOCK = 11, VT_BUF_UNLOCK = 12;
    const int VT_LEVELS = 13, VT_TEX_LOCK = 19, VT_TEX_UNLOCK = 20;
    const int TRIANGLE_LIST = 4, MANAGED = 1, INDEX16 = 101;
    const uint READONLY = 0x10, WRITEONLY = 8;

    static string FilePath => Path.Combine(AppContext.BaseDirectory, LiveLooksFile.Name);

    /// <summary>The launcher left the file: this game was started by a Launch that can change it live.</summary>
    public static bool On { get; private set; }

    sealed class Piece
    {
        public required LiveLooksFile.Mesh Mesh;
        public IntPtr Vb, Ib, Dev;          // ours, made at its first draw (on that device)
        public bool Failed, Said;
    }

    sealed class Table
    {
        public int Gen;
        public readonly Dictionary<uint, Piece[]> ByTriangles = [];
        public readonly Dictionary<uint, byte[]> Pictures = [];
        public HashSet<uint> Watch = [];
        public HashSet<int> Sizes = [];
        public int PieceCount => ByTriangles.Values.Sum(p => p.Length);
    }

    static volatile Table _table = new();
    static volatile Table? _incoming;
    static volatile bool _reading;
    static (DateTime, long) _stamp;
    static long _nextRead, _nextPaint, _nextForget;

    // ── which draw is which piece ──
    readonly record struct DrawKey(nint Vb, int VbGen, uint Off, uint Stride, int Base, nint Ib, int IbGen, uint Start, uint Triangles);
    static readonly Dictionary<DrawKey, Piece?> _seen = [];
    static readonly Dictionary<nint, int> _gen = [];        // a buffer made at an address: what was there before is not it
    static readonly object _gate = new();
    [ThreadStatic] static bool _inside;
    static int _missed;
    static bool _hooked, _forgetful;
    static IntPtr _origDip, _origCreateVb, _origCreateIb;
    public static int Swapped { get; private set; }

    // ── pictures ──
    sealed class Held
    {
        public IntPtr Tex;
        public uint Crc;
        public int W, H, Fmt, Levels;
        public long ReadyAt;
        public byte[]? Original;            // every level as the game had it, read before the first paint
        public byte[]? Shown;               // what is painted in now; null: the game's own
    }
    static readonly List<Held> _held = [];
    static readonly HashSet<uint> _toldPool = [];

    /// <summary>At device creation: the pictures to hold on to must be known before the level's load.</summary>
    public static void Start(IntPtr dev)
    {
        On = File.Exists(FilePath);
        if (!On) return;
        try
        {
            var fi = new FileInfo(FilePath);
            if (LiveLooksFile.Read(File.ReadAllBytes(FilePath)) is { } d)
            {
                _stamp = (fi.LastWriteTimeUtc, fi.Length);
                _table = Make(d);
            }
        }
        catch (Exception e) { Win32.Log("live: " + e.Message); }
        Hook(dev);
        var t = _table;
        Win32.Log($"live: on (#{t.Gen}: {t.PieceCount} model piece(s), {t.Pictures.Count} picture(s), {t.Watch.Count} picture(s) to hold on to)");
    }

    static Table Make(LiveLooksFile.Data d)
    {
        var t = new Table { Gen = d.Gen, Watch = d.Watch, Sizes = d.Sizes };
        foreach (var g in d.Meshes.Where(m => m.Numbers > 0 && m.Numbers % 3 == 0 && m.Stride > 0).GroupBy(m => (uint)(m.Numbers / 3)))
            t.ByTriangles[g.Key] = [.. g.Select(m => new Piece { Mesh = m })];
        foreach (var p in d.Pictures) t.Pictures[p.Crc] = p.Chain;
        return t;
    }

    // ── the hooks ───────────────────────────────────────────────────────────────────────────

    static void Hook(IntPtr dev)
    {
        if (_hooked || dev == IntPtr.Zero) return;
        _hooked = true;
        try
        {
            var vt = *(IntPtr**)dev;
            _origDip = HookFn(vt[VT_DIP], (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int, int, uint, uint, uint, uint, int>)&DipDetour, "DrawIndexedPrimitive");
            _origCreateVb = HookFn(vt[VT_CREATE_VB], (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint, uint, uint, uint, IntPtr*, IntPtr, int>)&CreateVbDetour, "CreateVertexBuffer");
            _origCreateIb = HookFn(vt[VT_CREATE_IB], (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint, uint, uint, uint, IntPtr*, IntPtr, int>)&CreateIbDetour, "CreateIndexBuffer");
            // without them a buffer made where another was is not noticed: forget what was seen every few seconds
            _forgetful = _origCreateVb == IntPtr.Zero || _origCreateIb == IntPtr.Zero;
        }
        catch (Exception e) { Win32.Log("live: hooks threw " + e.Message); }
    }

    internal static IntPtr HookFn(IntPtr fn, IntPtr detour, string name)
    {
        // a function that is only a jump to the real one: the real one
        var f = fn;
        for (int hop = 0; hop < 4 && Mem.Readable(f, 8); hop++)
        {
            var b = (byte*)f;
            if (b[0] == 0xE9) f = (IntPtr)((nint)f + 5 + *(int*)(b + 1));
            else if (b[0] == 0xEB) f = (IntPtr)((nint)f + 2 + (sbyte)b[1]);
            else if (b[0] == 0xFF && b[1] == 0x25 && Mem.Readable(*(IntPtr*)(b + 2), 4)) f = **(IntPtr**)(b + 2);
            else break;
        }
        var orig = Detour.Chain(f, detour);
        var sb = new System.Text.StringBuilder();
        if (Mem.Readable(f, 8)) for (int i = 0; i < 8; i++) sb.Append(((byte*)f)[i].ToString("x2")).Append(' ');
        Win32.Log($"live: {name} {(orig != IntPtr.Zero ? "hooked" : "NOT hooked")} (0x{fn:x}{(f != fn ? $" -> 0x{f:x}" : "")}: {sb})");
        return orig;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int DipDetour(IntPtr dev, int type, int baseVertex, uint minVertex, uint numVertices, uint start, uint triangles)
    {
        var t = _table;
        if (type == TRIANGLE_LIST && !_inside && t.ByTriangles.Count > 0 && t.ByTriangles.TryGetValue(triangles, out var could))
        {
            _inside = true;
            try { if (Instead(dev, baseVertex, numVertices, start, triangles, could, out int hr)) return hr; }
            catch { }
            finally { _inside = false; }
        }
        return ((delegate* unmanaged[Stdcall]<IntPtr, int, int, uint, uint, uint, uint, int>)_origDip)
               (dev, type, baseVertex, minVertex, numVertices, start, triangles);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int CreateVbDetour(IntPtr dev, uint length, uint usage, uint fvf, uint pool, IntPtr* outp, IntPtr shared)
    {
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, uint, uint, IntPtr*, IntPtr, int>)_origCreateVb)
                 (dev, length, usage, fvf, pool, outp, shared);
        try { if (hr >= 0 && outp != null && *outp != IntPtr.Zero) Made(*outp); } catch { }
        return hr;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int CreateIbDetour(IntPtr dev, uint length, uint usage, uint fmt, uint pool, IntPtr* outp, IntPtr shared)
    {
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, uint, uint, IntPtr*, IntPtr, int>)_origCreateIb)
                 (dev, length, usage, fmt, pool, outp, shared);
        try { if (hr >= 0 && outp != null && *outp != IntPtr.Zero) Made(*outp); } catch { }
        return hr;
    }

    static void Made(IntPtr buf)
    {
        lock (_gate) _gen[buf] = _gen.GetValueOrDefault(buf) + 1;
    }

    // ── a draw ──────────────────────────────────────────────────────────────────────────────

    /// <summary>Draw our piece instead of the game's, when this draw is one that changes. False: the game's draw goes on.</summary>
    static bool Instead(IntPtr dev, int baseVertex, uint numVertices, uint start, uint triangles, Piece[] could, out int hr)
    {
        hr = 0;
        var vt = *(IntPtr**)dev;
        IntPtr vb = IntPtr.Zero, ib = IntPtr.Zero;
        uint off = 0, stride = 0;
        // (the Get calls hand out a hold on each: let go of them below)
        if (((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, uint*, uint*, int>)vt[VT_GET_STREAM])(dev, 0, &vb, &off, &stride) < 0 || vb == IntPtr.Zero)
            return false;
        try
        {
            if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)vt[VT_GET_INDICES])(dev, &ib) < 0 || ib == IntPtr.Zero) return false;
            var piece = Which(vb, off, stride, baseVertex, numVertices, ib, start, triangles, could);
            if (piece is null) return false;
            Swapped++;
            if (piece.Mesh.Hidden) return true;                 // drawn as nothing
            if (!Ready(dev, piece)) return false;
            var m = piece.Mesh;
            var setStream = (delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, uint, uint, int>)vt[VT_SET_STREAM];
            var setIndices = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)vt[VT_SET_INDICES];
            if (m.Moving)
            {
                // a cloth: the game's own points, where it has just moved them, with our triangles
                setIndices(dev, piece.Ib);
                hr = ((delegate* unmanaged[Stdcall]<IntPtr, int, int, uint, uint, uint, uint, int>)_origDip)
                     (dev, TRIANGLE_LIST, baseVertex, 0, (uint)m.Count, 0, (uint)(m.Indices.Length / 3));
                setIndices(dev, ib);
                return true;
            }
            setStream(dev, 0, piece.Vb, 0, (uint)m.Stride);
            setIndices(dev, piece.Ib);
            hr = ((delegate* unmanaged[Stdcall]<IntPtr, int, int, uint, uint, uint, uint, int>)_origDip)
                 (dev, TRIANGLE_LIST, 0, 0, (uint)(m.Vertices.Length / m.Stride), 0, (uint)(m.Indices.Length / 3));
            // and everything back as the game had it
            setStream(dev, 0, vb, off, stride);
            setIndices(dev, ib);
            return true;
        }
        finally
        {
            Release(vb);
            if (ib != IntPtr.Zero) Release(ib);
        }
    }

    static Piece? Which(IntPtr vb, uint off, uint stride, int baseVertex, uint numVertices, IntPtr ib, uint start, uint triangles, Piece[] could)
    {
        DrawKey key;
        lock (_gate)
        {
            key = new DrawKey(vb, _gen.GetValueOrDefault(vb), off, stride, baseVertex, ib, _gen.GetValueOrDefault(ib), start, triangles);
            if (_seen.TryGetValue(key, out var known)) return known;
        }
        Piece? found = null;
        // ⚠ keys are over ALL of a piece: Hiro's versions (different bone lists) begin alike
        int nIdx = (int)(triangles * 3);
        ulong ik = 0, vk = 0;
        var ibytes = Peek(ib, start * 2, (uint)nIdx * 2);
        if (ibytes is not null)
        {
            ik = LiveLooksFile.Fnv(ibytes);
            // ⚠ every level's copy of a piece has the same triangles (each is marked apart in its points): the points are
            // read once for each size there is, not once a copy
            long at = off + (long)baseVertex * stride;
            var read = new Dictionary<int, ulong>();
            foreach (var c in could.OrderBy(c => c.Mesh.Count == numVertices ? 0 : 1))
            {
                if (c.Mesh.IndexKey != ik || c.Mesh.Stride != stride) continue;
                int n = c.Mesh.Count;
                if (c.Mesh.Moving) { if (numVertices <= n) { found = c; break; } continue; }
                if (at < 0 || n <= 0) continue;
                if (!read.TryGetValue(n, out vk))
                    read[n] = vk = Peek(vb, (uint)at, (uint)(n * stride)) is { } vbytes ? LiveLooksFile.Fnv(vbytes) : 0;
                if (vk == 0 || vk != c.Mesh.VertexKey) continue;
                found = c;
                break;
            }
        }
        // (for when nothing is ever found: what the draws that could have been were)
        if (found is null && _missed < 40)
        {
            _missed++;
            Win32.Log($"live: a draw of {triangles} triangles is none of them: indices {(ibytes is null ? "unreadable" : $"{ik:x16}")}" +
                      $"{(vk != 0 ? $", points {vk:x16}" : "")} (stride {stride}, offset {off}, base {baseVertex}, start {start}); " +
                      $"wanted {string.Join(" / ", could.Select(c => $"{c.Mesh.IndexKey:x16}+{c.Mesh.VertexKey:x16} s{c.Mesh.Stride}"))}");
        }
        lock (_gate)
        {
            if (_seen.Count > 50000) _seen.Clear();
            _seen[key] = found;
        }
        if (found is { Said: false })
        {
            found.Said = true;
            var m = found.Mesh;
            Win32.Log($"live: found a piece that changes ({m.Count} points, {triangles} triangles; the draw says {numVertices} points) -> " +
                      (m.Hidden ? "hidden" : $"{(m.Moving ? "the game's" : m.Vertices.Length / m.Stride)} points, {m.Indices.Length / 3} triangles"));
        }
        return found;
    }

    /// <summary>Bytes of a vertex or index buffer, read without changing anything.</summary>
    internal static byte[]? Peek(IntPtr buf, uint at, uint size)
    {
        if (size == 0) return null;
        var vt = *(IntPtr**)buf;
        var lockFn = (delegate* unmanaged[Stdcall]<IntPtr, uint, uint, void**, uint, int>)vt[VT_BUF_LOCK];
        void* p = null;
        if (lockFn(buf, at, size, &p, READONLY) < 0 || p == null)
        {
            p = null;
            if (lockFn(buf, at, size, &p, 0) < 0 || p == null) return null;
        }
        try { return Mem.Readable((IntPtr)p, (int)size) ? new ReadOnlySpan<byte>(p, (int)size).ToArray() : null; }
        finally { ((delegate* unmanaged[Stdcall]<IntPtr, int>)vt[VT_BUF_UNLOCK])(buf); }
    }

    /// <summary>Our buffers for the piece, made the first time it is drawn (of the kind that lasts through a Reset).</summary>
    static bool Ready(IntPtr dev, Piece p)
    {
        if ((p.Vb != IntPtr.Zero || p.Mesh.Moving) && p.Ib != IntPtr.Zero && p.Dev == dev) return true;
        // made on a device the game has let go of: ⚠ left as they are (letting go of them could touch a device that is gone)
        p.Vb = p.Ib = IntPtr.Zero;
        if (p.Failed) return false;
        var m = p.Mesh;
        var vt = *(IntPtr**)dev;
        IntPtr vb = IntPtr.Zero, ib = IntPtr.Zero;
        int hr = m.Moving ? 0 : ((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, uint, uint, IntPtr*, IntPtr, int>)vt[VT_CREATE_VB])
                 (dev, (uint)m.Vertices.Length, WRITEONLY, 0, MANAGED, &vb, IntPtr.Zero);
        if (hr >= 0 && (vb != IntPtr.Zero || m.Moving))
            hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, uint, uint, IntPtr*, IntPtr, int>)vt[VT_CREATE_IB])
                 (dev, (uint)(m.Indices.Length * 2), WRITEONLY, INDEX16, MANAGED, &ib, IntPtr.Zero);
        if (hr < 0 || (vb == IntPtr.Zero && !m.Moving) || ib == IntPtr.Zero || (!m.Moving && !Fill(vb, m.Vertices)) || !Fill(ib, MemoryMarshal.AsBytes(m.Indices.AsSpan())))
        {
            Win32.Log($"live: the new piece could not be made (0x{(uint)hr:x8})");
            if (vb != IntPtr.Zero) Release(vb);
            if (ib != IntPtr.Zero) Release(ib);
            p.Failed = true;
            return false;
        }
        p.Vb = vb; p.Ib = ib; p.Dev = dev;
        return true;
    }

    internal static bool Fill(IntPtr buf, ReadOnlySpan<byte> data)
    {
        var vt = *(IntPtr**)buf;
        void* p = null;
        if (((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, void**, uint, int>)vt[VT_BUF_LOCK])(buf, 0, (uint)data.Length, &p, 0) < 0 || p == null)
            return false;
        data.CopyTo(new Span<byte>(p, data.Length));
        ((delegate* unmanaged[Stdcall]<IntPtr, int>)vt[VT_BUF_UNLOCK])(buf);
        return true;
    }

    static uint AddRef(IntPtr o) => ((delegate* unmanaged[Stdcall]<IntPtr, uint>)(*(IntPtr**)o)[VT_ADDREF])(o);
    static uint Release(IntPtr o) => ((delegate* unmanaged[Stdcall]<IntPtr, uint>)(*(IntPtr**)o)[VT_RELEASE])(o);

    // ── pictures ────────────────────────────────────────────────────────────────────────────

    /// <summary>Could a picture with a top mip this big be one to hold on to? (So that only those are hashed.)</summary>
    public static bool Could(int bytes, int fmt) => On && (fmt is Encode.DXT1 or Encode.DXT5) && _table.Sizes.Contains(bytes);

    public static bool Watches(uint crc) => _table.Watch.Contains(crc);

    /// <summary>The game is loading a picture the Inventory can change (inside its own unlock of the top mip).</summary>
    public static void Found(IntPtr tex, int pool, int w, int h, int fmt, uint crc)
    {
        // ⚠ ONLY THE KIND THAT CAN BE WRITTEN TO AGAIN (as the crosshair), and a hold on it, or the game may free it under us
        if (pool != MANAGED)
        {
            lock (_gate) if (!_toldPool.Add(crc)) return;
            Win32.Log($"live: picture 0x{crc:x8} is of a kind that cannot be changed later (pool {pool})");
            return;
        }
        AddRef(tex);
        int levels = (int)((delegate* unmanaged[Stdcall]<IntPtr, uint>)(*(IntPtr**)tex)[VT_LEVELS])(tex);
        // (the rest of its mips are still to come: painted a moment later)
        lock (_gate) _held.Add(new Held { Tex = tex, Crc = crc, W = w, H = h, Fmt = fmt, Levels = Math.Max(1, levels), ReadyAt = Environment.TickCount64 + 1500 });
    }

    // ── every frame (EndScene, the device's thread) ─────────────────────────────────────────

    public static void Tick(IntPtr dev)
    {
        if (!On) return;
        long now = Environment.TickCount64;
        if (now >= _nextRead) { _nextRead = now + 250; Look(); }
        if (_incoming is { } t) { _incoming = null; Use(t); }
        if (_forgetful && now >= _nextForget) { _nextForget = now + 5000; lock (_gate) _seen.Clear(); }
        if (now < _nextPaint) return;
        _nextPaint = now + 100;
        Paint(now);
    }

    /// <summary>Has the launcher written something new? (Read off the game's thread: it can be a few MB.)</summary>
    static void Look()
    {
        if (_reading) return;
        try
        {
            var fi = new FileInfo(FilePath);
            if (!fi.Exists) return;
            var stamp = (fi.LastWriteTimeUtc, fi.Length);
            if (stamp == _stamp) return;
            _reading = true;
            new Thread(() =>
            {
                try
                {
                    if (LiveLooksFile.Read(File.ReadAllBytes(FilePath)) is { } d) { _incoming = Make(d); _stamp = stamp; }
                }
                catch { }           // being written this moment: next time
                finally { _reading = false; }
            }) { IsBackground = true, Name = "live looks" }.Start();
        }
        catch { _reading = false; }
    }

    static void Use(Table t)
    {
        lock (_gate)
        {
            foreach (var p in _table.ByTriangles.Values.SelectMany(x => x))
            {
                if (p.Vb != IntPtr.Zero) Release(p.Vb);
                if (p.Ib != IntPtr.Zero) Release(p.Ib);
                p.Vb = p.Ib = IntPtr.Zero;
            }
            _seen.Clear();
            _table = t;
        }
        Win32.Log($"live #{t.Gen}: {t.PieceCount} model piece(s), {t.Pictures.Count} picture(s); holding {_held.Count} of the game's pictures");
    }

    static void Paint(long now)
    {
        var t = _table;
        lock (_gate)
            for (int i = _held.Count - 1; i >= 0; i--)
            {
                var h = _held[i];
                // the level it was for is gone: only we still have it
                AddRef(h.Tex);
                if (Release(h.Tex) <= 1) { _held.RemoveAt(i); Release(h.Tex); continue; }
                if (now < h.ReadyAt) continue;
                var want = t.Pictures.GetValueOrDefault(h.Crc);
                if (ReferenceEquals(want, h.Shown)) continue;
                h.Shown = want;                 // (tried once: what does not work now does not work in a moment)
                if (want is not null && h.Original is null) h.Original = ReadAll(h);
                var chain = want ?? h.Original;
                if (chain is null) continue;
                int levels = WriteAll(h, chain);
                Win32.Log($"live: picture 0x{h.Crc:x8} ({h.W}x{h.H}) {(want is null ? "back as the game had it" : "painted")}, {levels} mip(s)");
            }
    }

    static int LevelBytes(Held h, int k, out int rowBytes, out int rows)
    {
        int w = Math.Max(1, h.W >> k), hh = Math.Max(1, h.H >> k);
        rowBytes = Math.Max(1, (w + 3) / 4) * (h.Fmt == Encode.DXT1 ? 8 : 16);
        rows = Math.Max(1, (hh + 3) / 4);
        return rowBytes * rows;
    }

    static byte[]? ReadAll(Held h)
    {
        var outp = new List<byte>();
        var vt = *(IntPtr**)h.Tex;
        var locked = stackalloc IntPtr[2];          // D3DLOCKED_RECT { INT Pitch; void* pBits; }
        for (int k = 0; k < h.Levels; k++)
        {
            int size = LevelBytes(h, k, out int rowBytes, out int rows);
            if (((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, IntPtr, uint, int>)vt[VT_TEX_LOCK])(h.Tex, (uint)k, locked, IntPtr.Zero, READONLY) < 0)
                return k == 0 ? null : [.. outp];
            int pitch = (int)locked[0];
            var bits = (byte*)locked[1];
            if (bits != null && pitch >= rowBytes)
                for (int y = 0; y < rows; y++) outp.AddRange(new ReadOnlySpan<byte>(bits + (long)y * pitch, rowBytes));
            ((delegate* unmanaged[Stdcall]<IntPtr, uint, int>)vt[VT_TEX_UNLOCK])(h.Tex, (uint)k);
            if (bits == null || pitch < rowBytes) return k == 0 ? null : [.. outp];
        }
        return [.. outp];
    }

    /// <summary>The mips of <paramref name="chain"/>, one after another, into the picture's levels. How many went in.</summary>
    static int WriteAll(Held h, byte[] chain)
    {
        if (chain.Length < LevelBytes(h, 0, out _, out _))
        {
            Win32.Log($"live: picture 0x{h.Crc:x8} is {h.W}x{h.H} in the game, but the new one is smaller ({chain.Length} bytes)");
            return 0;
        }
        var vt = *(IntPtr**)h.Tex;
        var locked = stackalloc IntPtr[2];
        int at = 0, done = 0;
        for (int k = 0; k < h.Levels; k++)
        {
            int size = LevelBytes(h, k, out int rowBytes, out int rows);
            if (at + size > chain.Length) break;
            if (((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, IntPtr, uint, int>)vt[VT_TEX_LOCK])(h.Tex, (uint)k, locked, IntPtr.Zero, 0) < 0) break;
            int pitch = (int)locked[0];
            var bits = (byte*)locked[1];
            if (bits != null && pitch >= rowBytes)
            {
                for (int y = 0; y < rows; y++) chain.AsSpan(at + y * rowBytes, rowBytes).CopyTo(new Span<byte>(bits + (long)y * pitch, rowBytes));
                done++;
            }
            ((delegate* unmanaged[Stdcall]<IntPtr, uint, int>)vt[VT_TEX_UNLOCK])(h.Tex, (uint)k);
            at += size;
        }
        return done;
    }

    public static string Status()
    {
        var t = _table;
        return !On ? "off (not started by a Launch)" : $"#{t.Gen}: {t.PieceCount} model piece(s), {t.Pictures.Count} picture(s), {Swapped} draw(s) swapped, holding {_held.Count} picture(s)";
    }
}
