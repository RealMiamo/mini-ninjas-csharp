using System.Runtime.InteropServices;
using MiniNinjas.Mods;
using MiniNinjas.Overlay;
using MiniNinjas.Overlay.Tpf;

/// <summary>
/// <c>hooktest draw</c>: LiveDraw on a real Direct3D 9 device, in a window that is never shown. A cloth of 56 points and 48
/// triangles (Hiro's head ribbon has these) that moves every frame is taken away and brought back, by its triangle list.
/// </summary>
static unsafe class DrawTests
{
    [DllImport("d3d9.dll")] static extern IntPtr Direct3DCreate9(uint sdk);

    [StructLayout(LayoutKind.Sequential)]
    struct Present
    {
        public uint W, H, Format, Count, Samples, Quality, Swap; public IntPtr Window; public int Windowed, AutoDepth; public uint DepthFormat, Flags, Hz, Interval;
    }

    const int Size = 64, Stride = 40, Points = 56;
    static int _fail;
    static void Is(bool ok, string what) { if (!ok) _fail++; Console.WriteLine($"  {(ok ? "ok  " : "FAIL")} {what}"); }
    static IntPtr Fn(IntPtr o, int slot) => (*(IntPtr**)o)[slot];

    public static int Run()
    {
        Console.WriteLine("== the live ribbon, on a Direct3D 9 device nobody sees ==");
        var d3d = Direct3DCreate9(32);
        var pp = new Present { W = Size, H = Size, Format = 22, Count = 1, Swap = 1, Windowed = 1 };
        IntPtr made = IntPtr.Zero;
        var win = Win32.CreateWindowExW(0, "STATIC", "hooktest", 0x80000000 /* WS_POPUP, not shown */, 0, 0, Size, Size, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        pp.Window = win;
        int hr = d3d == IntPtr.Zero ? -1 : ((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, IntPtr, uint, Present*, IntPtr*, int>)Fn(d3d, 16))(d3d, 0, 1, win, 0x20 | 0x2, &pp, &made);
        var dev = made;
        if (hr < 0 || dev == IntPtr.Zero) { Console.WriteLine($"no device here (0x{(uint)hr:x8})"); return 1; }

        // the ribbon's own triangles: two strips of 14 points, then their backs
        var idx = new List<ushort>();
        foreach (int s in (int[])[0, 14, 28, 42])
            for (int i = 0; i + 3 < 14; i += 2) foreach (int k in (int[])[i, i + 1, i + 2, i + 1, i + 3, i + 2]) idx.Add((ushort)(s + k));
        var shown = idx.ToArray();
        var gone = shown.Select((x, i) => shown[i / 3 * 3]).ToArray();
        var other = shown.Reverse().ToArray();                 // another model with as many triangles
        IntPtr Ib(ushort[] t)
        {
            IntPtr b; ((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, uint, uint, IntPtr*, IntPtr, int>)Fn(dev, 27))(dev, (uint)t.Length * 2, 8, 101, 1, &b, IntPtr.Zero);
            void* p; ((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, void**, uint, int>)Fn(b, 11))(b, 0, 0, &p, 0);
            t.CopyTo(new Span<ushort>(p, t.Length)); ((delegate* unmanaged[Stdcall]<IntPtr, int>)Fn(b, 12))(b); return b;
        }
        IntPtr cloth; ((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, uint, uint, IntPtr*, IntPtr, int>)Fn(dev, 26))(dev, Points * Stride, 0x200 | 8, 0, 0, &cloth, IntPtr.Zero);
        var vb = cloth;

        var file = Path.Combine(AppContext.BaseDirectory, LiveLooksFile.Name);
        int gen = 0;
        void Write(params LiveLooksFile.Mesh[] m) { var d = new LiveLooksFile.Data { Gen = ++gen }; d.Meshes.AddRange(m); File.WriteAllBytes(file, LiveLooksFile.Write(d)); File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddSeconds(gen)); }
        void Taken() { for (int i = 0; i < 60; i++) { LiveDraw.Tick(dev); if (LiveDraw.Status().StartsWith($"#{gen}:")) return; Thread.Sleep(50); } Is(false, "the overlay reads the new file"); }
        ulong Key(ushort[] t) => LiveLooksFile.IndexKey(MemoryMarshal.AsBytes(t.AsSpan()), t.Length);
        LiveLooksFile.Mesh Cloth(ushort[] was, ushort[] now) => new(0, Key(was), Points, was.Length, Stride, [], now);

        // one frame: the cloth moves its points, the game draws it; (how many pixels it covers, where its left edge is)
        (int Covered, int Left) Frame(IntPtr ib, int x)
        {
            void* p; ((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, void**, uint, int>)Fn(vb, 11))(vb, 0, 0, &p, 0x2000);
            for (int i = 0; i < Points; i++)
            {
                var f = (float*)((byte*)p + i * Stride); int at = i % 28;
                f[0] = x + at / 14 * 16 + at % 2 * 10; f[1] = 4 + at % 14 / 2 * 8; f[2] = 0.5f; f[3] = 1; *(uint*)(f + 4) = 0xffffffff;
            }
            ((delegate* unmanaged[Stdcall]<IntPtr, int>)Fn(vb, 12))(vb);
            ((delegate* unmanaged[Stdcall]<IntPtr, uint, void*, uint, uint, float, uint, int>)Fn(dev, 43))(dev, 0, null, 1, 0xff000000, 1, 0);
            ((delegate* unmanaged[Stdcall]<IntPtr, int>)Fn(dev, 41))(dev);
            ((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, int>)Fn(dev, 57))(dev, 22, 1);       // both sides
            ((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, int>)Fn(dev, 57))(dev, 137, 0);      // no lighting
            ((delegate* unmanaged[Stdcall]<IntPtr, uint, int>)Fn(dev, 89))(dev, 0x044);             // XYZRHW, DIFFUSE
            ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, uint, uint, int>)Fn(dev, 100))(dev, 0, vb, 0, Stride);
            ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)Fn(dev, 104))(dev, ib);
            int r = ((delegate* unmanaged[Stdcall]<IntPtr, int, int, uint, uint, uint, uint, int>)Fn(dev, 82))(dev, 4, 0, 0, Points, 0, 48);
            IntPtr after; ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Fn(dev, 105))(dev, &after);
            if (r < 0 || after != ib) Is(false, "the draw goes through and the game's triangle list is back in place");
            if (after != IntPtr.Zero) ((delegate* unmanaged[Stdcall]<IntPtr, uint>)Fn(after, 2))(after);
            ((delegate* unmanaged[Stdcall]<IntPtr, int>)Fn(dev, 42))(dev);
            IntPtr back, mem; ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)Fn(dev, 38))(dev, 0, &back);
            ((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, uint, uint, IntPtr*, IntPtr, int>)Fn(dev, 36))(dev, Size, Size, 22, 2, &mem, IntPtr.Zero);
            ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, int>)Fn(dev, 32))(dev, back, mem);
            var lr = stackalloc IntPtr[2]; ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, IntPtr, uint, int>)Fn(mem, 13))(mem, lr, IntPtr.Zero, 0x10);
            int n = 0, left = Size;
            for (int y = 0; y < Size; y++) for (int q = 0; q < Size; q++) if ((((uint*)((byte*)lr[1] + y * (int)lr[0]))[q] & 0xffffff) != 0) { n++; left = Math.Min(left, q); }
            ((delegate* unmanaged[Stdcall]<IntPtr, int>)Fn(mem, 14))(mem);
            ((delegate* unmanaged[Stdcall]<IntPtr, uint>)Fn(mem, 2))(mem); ((delegate* unmanaged[Stdcall]<IntPtr, uint>)Fn(back, 2))(back);
            return (n, left);
        }

        IntPtr ibShown = Ib(shown), ibGone = Ib(gone), ibOther = Ib(other);
        Write();
        LiveDraw.Start(dev);
        var plain = Frame(ibShown, 4);
        Is(plain.Covered > 300, $"the ribbon is drawn ({plain.Covered} pixels)");
        Is(Frame(ibGone, 4).Covered == 0, "its list with nothing in it draws nothing (what a Launch does)");

        Write(Cloth(shown, [])); Taken();
        Is(Frame(ibShown, 4).Covered == 0 && Frame(ibShown, 20).Covered == 0, "taken off in the running game: gone, wherever it moves");
        Is(Frame(ibOther, 4).Covered == plain.Covered, "another model with as many triangles stays");

        Write(); Taken();
        Is(Frame(ibShown, 4) == plain, "put on again: as it was");

        Write(Cloth(gone, shown)); Taken();
        var a = Frame(ibGone, 4); var b = Frame(ibGone, 20);
        Is(a == plain, $"started without it, put on in the running game: drawn ({a.Covered} pixels)");
        Is(b.Covered == plain.Covered && b.Left == plain.Left + 16, $"and it moves with the game's points ({plain.Left} -> {b.Left})");
        for (int i = 0; i < 300; i++) Frame(ibGone, 4 + i % 16);
        Is(Frame(ibGone, 4) == plain, "still right after 300 frames");
        Console.WriteLine("  " + LiveDraw.Status());
        File.Delete(file);
        Console.WriteLine(_fail == 0 ? "ALL PASS" : $"{_fail} FAILURE(S)");
        return _fail;
    }
}
