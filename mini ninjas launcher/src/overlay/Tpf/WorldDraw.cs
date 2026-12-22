using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay.Tpf;

/// <summary>
/// Models of our own standing in the game's world: the snow pile (Console/SnowPile), and the puff a snowball leaves.
/// </summary>
/// <remarks>
/// The game is not told about them. Each one lies on a piece of ground, and is drawn right after the game draws that
/// piece, so that everything the game has ready at that moment is right for it too: the picture it draws into, the depth,
/// the camera, the fog. Only the model, its picture and its small shader are ours (Assets/snow.bin).
/// <list type="bullet">
/// <item><b>Where things are.</b> A draw knows "this piece -> the screen" (the shader's m44ModelViewProj). "This piece ->
///   the world" is handed to 0x471a70 (ZRenderContext::SetObjectToWorldMatrix) just before each one; with both, anything
///   in the world can be put on the screen. How the 12 numbers are laid out is checked against the draws themselves
///   (<see cref="Settle"/>): with the right reading, every draw agrees about where the camera is.</item>
/// <item><b>The ground.</b> <see cref="FindGround"/> looks for a moment at what is drawn, reads the pieces near the spot
///   out of the game's buffers, and <see cref="Under"/> finds the triangle under it.</item>
/// <item><b>Light.</b> The game works out the light of every point of the ground itself and hands it over as colors beside
///   the points (a2vStandardHQ in its StandardCommon.fx: COLOR0 light, COLOR1 its direction, COLOR2 ambient). The three
///   points under the model are read, so it is as dark at night, or in the shade, as the ground is.</item>
/// <item><b>The level's own shaders</b> (12-21, the author: "the snowball and snowpile needs too be affected by the levels shaders"):
///   the model is written the way the ground piece writes its points (native/look.cpp) and drawn with the game's shaders,
///   right after each draw of that piece: whatever the level does to the piece (light, the shade of its lightmap, lanterns,
///   shadows, fog, night) it does to the model. The ball the same with the bomb it stands for. Where that can't be, the
///   model's own small shader as before (<see cref="GameLook"/> off, or a way of writing points look.cpp does not know).</item>
/// <item><b>Far away</b> (12-21, the author: lag far from a pile): not drawn beyond <see cref="FarAway"/>, and its ground is looked
///   for again only near the player, less often each time (it was every 2 s, 25,000 draws each time, as long as the level ran).</item>
/// </list>
/// ⚠ NOTHING IS HOOKED BEFORE THE FIRST USE: a game where nobody asks for a snow pile is drawn as it always was.
/// ⚠ All of it runs on the device's thread (EndScene and the draws).
/// </remarks>
internal static unsafe class WorldDraw
{
    // IDirect3DDevice9
    const int CREATE_TEXTURE = 23, CREATE_VB = 26, CREATE_IB = 27, GET_RT = 38, SET_RS = 57, GET_RS = 58;
    const int GET_TEX = 64, SET_TEX = 65, GET_SS = 68, SET_SS = 69, DIP = 82, CREATE_DECL = 86, SET_DECL = 87, GET_DECL = 88;
    const int CREATE_VS = 91, SET_VS = 92, GET_VS = 93, SET_VSC = 94, GET_VSC = 95, SET_STREAM = 100, GET_STREAM = 101;
    const int SET_INDICES = 104, GET_INDICES = 105, CREATE_PS = 106, SET_PS = 107, GET_PS = 108, SET_PSC = 109, GET_PSC = 110;
    // IUnknown; the shaders; IDirect3DVertexDeclaration9; IDirect3DSurface9; IDirect3DTexture9
    const int RELEASE = 2, SHADER_FUNCTION = 4, DECL_GET = 4, SURFACE_DESC = 12, TEX_LOCK = 19, TEX_UNLOCK = 20;
    const uint RS_Z = 7, RS_ZWRITE = 14, RS_ALPHATEST = 15, RS_SRCBLEND = 19, RS_CULL = 22, RS_ZFUNC = 23, RS_BLEND = 27, RS_FOG = 28,
               RS_FOGCOLOR = 34, RS_COLORWRITE = 168;
    const int TRIANGLE_LIST = 4, MANAGED = 1, INDEX16 = 101, DXT1 = 0x31545844;
    const int U_POSITION = 0, U_WEIGHT = 1, U_BONES = 2, U_COLOR = 10;

    const uint FN_OBJECT_TO_WORLD = 0x471a70;       // ZRenderContext::SetObjectToWorldMatrix(this, ZMatrix*), ret 4

    /// <summary>snow.bin: models 0..3 are the pile with that many balls left, then the ball itself.</summary>
    internal const int Snowball = 4;

    // ── what is carried along ───────────────────────────────────────────────────────────────

    sealed class Model
    {
        public byte[] Points = [], Numbers = [], Picture = [];
        public int Count, Triangles, Size;
        public IntPtr Vb, Ib, Tex;
    }

    static Model[] _models = [];
    static byte[] _vsCode = [], _psCode = [];
    static IntPtr _dev, _vs, _ps, _decl;
    static bool _broken;

    static bool Unpack()
    {
        if (_models.Length > 0) return true;
        try
        {
            using var s = typeof(WorldDraw).Assembly.GetManifestResourceStream("snow.bin");
            if (s is null) { Win32.Log("world: snow.bin is not in the overlay"); return false; }
            using var r = new BinaryReader(s);
            if (r.ReadUInt32() != 0x314f4e53) return false;        // "SNO1"
            _vsCode = r.ReadBytes(r.ReadInt32());
            _psCode = r.ReadBytes(r.ReadInt32());
            var all = new Model[r.ReadInt32()];
            for (int i = 0; i < all.Length; i++)
            {
                var m = all[i] = new Model { Count = r.ReadInt32() };
                int numbers = r.ReadInt32();
                m.Triangles = numbers / 3;
                m.Points = r.ReadBytes(m.Count * 32);
                m.Numbers = r.ReadBytes(numbers * 2);
                m.Size = r.ReadInt32();
                m.Picture = r.ReadBytes(r.ReadInt32());
            }
            _models = all;
            return true;
        }
        catch (Exception e) { Win32.Log("world: snow.bin: " + e.Message); return false; }
    }

    // ── what stands in the world ────────────────────────────────────────────────────────────

    /// <summary>Something of ours in the world.</summary>
    internal sealed class Thing
    {
        public int Model;
        public F3 At, X, Y, Z;                 // where, and its own axes
        public Host? On;                            // the piece of ground it is drawn with
        internal long Seen, LightAt;
        internal bool Drawn, Lit;
        internal F3 Ambient, Light, LightDir;  // (the direction: in the world)
        // drawn by the level's shaders: the model written as its ground writes points; made again now and then (the light)
        internal IntPtr Look;
        internal int LookModel = -1;
        internal Host? LookOn;
        internal long LookAt, SeenSince, NextSearch;
        internal bool LookFailed, LookTold, Far;
        internal int Wait = 2000;
        // Pieces under it found later, while its own was not drawn: it is drawn with one of those only while its own is not
        // (12-21, the author: "snowpile sometimes disapears": the camera had turned away, so its piece was not drawn, and the one
        // found then, which the game draws only now and then, had taken its place for good)
        internal readonly List<Host> Also = [];
        internal int OnScene = -9, AlsoScene = -9;
        internal Host? AlsoBy, By;                  // (By: the piece it was drawn with last)
    }

    /// <summary>One draw of the game's: a piece of ground, and the triangle of it under a thing.</summary>
    internal sealed class Host
    {
        internal nint Vb, Ib;
        internal int Base;
        internal uint Min, Num, Start, Tris;
        internal float[] W = [];
        internal int A, B, C;
        internal F3 Part;                      // how much of each of its points
    }

    readonly record struct Key(nint Vb, nint Ib, uint Off, uint Stride, int Base, uint Min, uint Num, uint Start, uint Tris);

    /// <summary>How bright our things are, over what the ground gets (1 = as made).</summary>
    public static float Brightness = 1f;

    /// <summary>Drawn by the level's own shaders (false: by their own small one, as before 12-21).</summary>
    public static bool GameLook = true;
    /// <summary>Further from the eye than this (cm), a thing of ours is not drawn, as small things far away are not.</summary>
    public const float FarAway = 10000;
    /// <summary>Its ground is looked for again only when the player is nearer than this (cm).</summary>
    const float SearchNear = 3000;
    /// <summary>Snow lets light through: of the light from the side, this much comes from all around too.</summary>
    const float Lift = 0.25f;
    /// <summary>
    /// The snow's own color when the game's shaders draw it: its picture is whiter than the game's own snow (Snow_Basic_01:
    /// half its points under 0.69 bright, ours under 0.95), so in the game's light it would be a white without a shape.
    /// </summary>
    const float SnowColor = 0.75f;
    /// <summary>
    /// The snowball, drawn by the game's shaders for its bombs: those have no light from all around in a level that gives
    /// none (C01 by day: 0), so its far side was black and the rest dim (the author 2026-12-21: "snowballs are very dark", and
    /// after 0.4 of it from all around: "way dark"). The light on a bomb is weak (C01: 0.31 0.36 0.39) and a ball turns half
    /// of itself away from it, where the pile lies facing up into it. Snow sends light on everywhere: of the light from the
    /// side, <see cref="BallSide"/> stays from the side and <see cref="BallAround"/> comes from all around too. In C01's
    /// light: the far side 0.42 bright, the near side 0.85.
    /// </summary>
    /// (12-21 17:15 at 0.9 / 0.7 / 0.7: "looks good most of the time. sometime a little bright other times a little too dark":
    /// the light on a bomb is the game's own for each place, and a lit or shaded side is seen. So a little less between its
    /// sides, and the places evened out: see <see cref="SnowLight"/>.)
    /// (12-21 17:40 at 0.9 and evened to 0.35: "still a little dark i want it too be as bright as the snowpile": a third more,
    /// 1.0 and evened to 0.5. In C01 by day the lit side is then white, as the pile's top is, the other side 0.65.)
    const float BallColor = 1.0f, BallSide = 0.6f, BallAround = 0.75f;
    /// <summary>The light on a bomb that is as bright as snow should be (C01 by day: 0.44 0.43 0.33, nothing all around: a little under it).</summary>
    const float EvenTo = 0.5f;

    static readonly List<Thing> _things = [];
    public static void Add(Thing t) { t.Seen = Environment.TickCount64; _things.Add(t); }
    public static void Remove(Thing t) { _things.Remove(t); Drop(ref t.Look); }
    public static void Clear()
    {
        foreach (var t in _things) Drop(ref t.Look);
        _things.Clear(); _search = null; _boxes.Clear(); _shaders.Clear(); _isBall.Clear(); DropBallLooks();
    }
    /// <summary>Made again with the light as it is now (after the brightness was changed).</summary>
    public static void Refresh() { foreach (var t in _things) t.LookAt = 0; DropBallLooks(); }

    // ⚠ let go of only on the device's thread (Tick): these may be asked for from any thread
    static readonly List<IntPtr> _toFree = [];
    static void Drop(ref IntPtr look) { if (look != IntPtr.Zero) lock (_toFree) _toFree.Add(look); look = IntPtr.Zero; }

    /// <summary>Is there any snowball about? (Which of the cherry bombs are: <see cref="Console.SnowPile.IsSnow"/>.)</summary>
    public static bool BombsAreSnow;

    // ── coming in ───────────────────────────────────────────────────────────────────────────

    static bool _wanted, _hooked;
    static IntPtr _origDip;
    static float* _now;                             // piece -> world, of the draw that comes next
    static long _matrices;
    static int _matrixThread, _drawThread;

    /// <summary>Turn it on (the first use). What is needed is made at the next EndScene.</summary>
    public static bool Want()
    {
        if (!Unpack()) return false;
        _wanted = true;
        return true;
    }

    public static bool Failed => _broken || (_hooked && _origDip == IntPtr.Zero);

    /// <summary>Every EndScene, on the device's thread.</summary>
    public static void Tick(IntPtr dev)
    {
        if (!_wanted || dev == IntPtr.Zero) return;
        if (dev != _dev) Make(dev);
        if (!_hooked) Hook(dev);
        if (_dropBallLooks)
        {
            _dropBallLooks = false;
            foreach (var k in _ballLooks.Values) Native.LookFree(k);
            _ballLooks.Clear();
            foreach (var k in _floatLooks.Values) if (k != IntPtr.Zero) Native.LookFree(k);
            _floatLooks.Clear();
            _floatPieces.Clear();
            _floatKnown.Clear();
        }
        lock (_toFree) { foreach (var k in _toFree) Native.LookFree(k); _toFree.Clear(); }
        _scene++;
        if (_puffs) { _puffs = false; if (Native.Puffs > 0) _puffs = true; }        // (in this order: one may be added right now)
        if (_learn && _reading < 0 && _search is null && !Failed) { _learn = false; Begin(new Search { Near = _learnAt, Start = Environment.TickCount64 }); }
        if (Failed) { if (_search is { } s) End(s, "it can't be shown in this game (overlay.log says why)"); return; }
        TickSearch();
        TickFloating();
    }

    static void Hook(IntPtr dev)
    {
        _hooked = true;
        try
        {
            _now = (float*)NativeMemory.AllocZeroed(64);
            // ⚠ only when it is the function we think it is: in another build this would be the middle of something
            var at = Mem.Va(FN_OBJECT_TO_WORLD);
            ReadOnlySpan<byte> first = [0x53, 0x8b, 0xd9, 0x56, 0x8b, 0x74, 0x24, 0x0c, 0x57, 0x8d, 0x93, 0x8c];
            if (!Mem.Readable(at, 12) || !new ReadOnlySpan<byte>((void*)at, 12).SequenceEqual(first))
            {
                Win32.Log("world: 0x471a70 is not the function that says where a piece stands; nothing can be drawn");
                _broken = true;
                return;
            }
            if (!CtxHook.Attach(at, (IntPtr)(delegate* unmanaged[Cdecl]<Regs*, void>)&ObjectToWorld))
            {
                Win32.Log("world: 0x471a70 could not be hooked");
                _broken = true;
                return;
            }
            _origDip = LiveDraw.HookFn((*(IntPtr**)dev)[DIP],
                (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int, int, uint, uint, uint, uint, int>)&DipDetour, "DrawIndexedPrimitive (world)");
            Win32.Log($"world: on ({_models.Length} models)");
        }
        catch (Exception e) { _broken = true; Win32.Log("world: " + e.Message); }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void ObjectToWorld(Regs* r)
    {
        var m = *(float**)CtxHook.Arg(r, 1);
        if (m == null) return;
        for (int i = 0; i < 12; i++) _now[i] = m[i];
        _floatNow = Native.FloatAt(m);
        // (or a piece of it caught before, near it: when it is not turned and grown otherwise than all else, 12-21 18:09)
        _floatNear = _floatNow == IntPtr.Zero && _floatSpotOk && _floatKnown.Count > 0 && (new F3(m[9], m[10], m[11]) - _floatSpot).Length() < 250;
        _floatLeft = 4;
        _matrices++;
        if (_matrixThread == 0) _matrixThread = Environment.CurrentManagedThreadId;
    }

    /// <summary>Our buffers, pictures and shaders, on this device (of the kind that lasts through a Reset).</summary>
    static void Make(IntPtr dev)
    {
        // (made on a device the game has let go of: left as they are, as LiveDraw does)
        _dev = dev;
        _boxes.Clear(); _shaders.Clear();
        _vs = _ps = _decl = IntPtr.Zero;
        lock (_toFree) _toFree.Clear();
        foreach (var t in _things) { t.Look = IntPtr.Zero; t.LookFailed = false; }
        _ballLooks.Clear(); _ballLookFailed = false;
        var vt = *(IntPtr**)dev;
        int hr;
        IntPtr o;
        fixed (byte* p = _vsCode) hr = ((delegate* unmanaged[Stdcall]<IntPtr, byte*, IntPtr*, int>)vt[CREATE_VS])(dev, p, &o);
        if (hr >= 0)
        {
            _vs = o;
            fixed (byte* p = _psCode) hr = ((delegate* unmanaged[Stdcall]<IntPtr, byte*, IntPtr*, int>)vt[CREATE_PS])(dev, p, &o);
        }
        if (hr >= 0)
        {
            _ps = o;
            // stream, offset, type + method, usage + which: position 3f, normal 3f, texcoord 2f, the end
            ReadOnlySpan<ushort> e = [0, 0, 2, 0, 0, 12, 2, 3, 0, 24, 1, 5, 0xff, 0, 17, 0];
            fixed (ushort* p = e) hr = ((delegate* unmanaged[Stdcall]<IntPtr, ushort*, IntPtr*, int>)vt[CREATE_DECL])(dev, p, &o);
            if (hr >= 0) _decl = o;
        }
        foreach (var m in _models)
        {
            m.Vb = m.Ib = m.Tex = IntPtr.Zero;
            if (hr >= 0) hr = Buffer(dev, CREATE_VB, 0, m.Points, out m.Vb);
            if (hr >= 0) hr = Buffer(dev, CREATE_IB, INDEX16, m.Numbers, out m.Ib);
            if (hr >= 0) hr = Picture(dev, m);
        }
        _broken = hr < 0;
        if (_broken) Win32.Log($"world: the models could not be made ready (0x{(uint)hr:x8})");
    }

    static int Buffer(IntPtr dev, int make, uint format, byte[] data, out IntPtr buf)
    {
        IntPtr o = IntPtr.Zero;
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, uint, uint, IntPtr*, IntPtr, int>)(*(IntPtr**)dev)[make])
                 (dev, (uint)data.Length, 8 /* write only */, format, MANAGED, &o, IntPtr.Zero);
        buf = o;
        return hr < 0 ? hr : LiveDraw.Fill(o, data) ? 0 : unchecked((int)0x80004005);
    }

    static int Picture(IntPtr dev, Model m)
    {
        int levels = 1 + System.Numerics.BitOperations.Log2((uint)m.Size);
        IntPtr tex;
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, uint, uint, uint, uint, IntPtr*, IntPtr, int>)(*(IntPtr**)dev)[CREATE_TEXTURE])
                 (dev, (uint)m.Size, (uint)m.Size, (uint)levels, 0, DXT1, MANAGED, &tex, IntPtr.Zero);
        if (hr < 0) return hr;
        var vt = *(IntPtr**)tex;
        var locked = stackalloc IntPtr[2];          // D3DLOCKED_RECT { INT Pitch; void* pBits; }
        for (int k = 0, at = 0; k < levels; k++)
        {
            int blocks = Math.Max(1, ((m.Size >> k) + 3) / 4), row = blocks * 8;
            hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, IntPtr, uint, int>)vt[TEX_LOCK])(tex, (uint)k, locked, IntPtr.Zero, 0);
            if (hr < 0) return hr;
            for (int y = 0; y < blocks; y++, at += row)
                m.Picture.AsSpan(at, row).CopyTo(new Span<byte>((byte*)locked[1] + (long)y * (int)locked[0], row));
            ((delegate* unmanaged[Stdcall]<IntPtr, uint, int>)vt[TEX_UNLOCK])(tex, (uint)k);
        }
        m.Tex = tex;
        return 0;
    }

    // ── the game's shaders: which number is where ───────────────────────────────────────────

    sealed class Shader
    {
        public int Mvp = -1, Eye = -1, Fog = -1, FogColor = -1, FogOn = -1, Tint = -1, Bones = -1, Picture = -1;
        public int Normal = -1, NormalDetail = -1, Specular = -1;                   // (stages of pictures, as Picture)
    }
    static readonly Dictionary<(nint At, uint Size), Shader> _shaders = [];

    /// <summary>What a shader calls its numbers, out of its own table (as ShaderConstants does; here with their kind).</summary>
    static Shader? Of(IntPtr shader)
    {
        if (shader == IntPtr.Zero) return null;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, byte*, uint*, int>)(*(IntPtr**)shader)[SHADER_FUNCTION];
        uint size = 0;
        if (fn(shader, null, &size) < 0 || size is < 16 or > 1 << 20) return null;
        // (an address used again for another shader is nearly always of another size, and all are forgotten at a search)
        if (_shaders.TryGetValue((shader, size), out var known)) return known;
        var s = new Shader();
        var d = new byte[size];
        fixed (byte* p = d) if (fn(shader, p, &size) < 0) return null;
        try
        {
            int at = d.AsSpan().IndexOf("CTAB"u8);
            if (at >= 0)
            {
                at += 4;
                int count = BitConverter.ToInt32(d, at + 12), info = BitConverter.ToInt32(d, at + 16);
                for (int k = 0; k < Math.Min(count, 512); k++)
                {
                    int rec = at + info + k * 20;
                    int name = at + BitConverter.ToInt32(d, rec), kind = BitConverter.ToUInt16(d, rec + 4), reg = BitConverter.ToUInt16(d, rec + 6);
                    int end = Array.IndexOf(d, (byte)0, name);
                    var n = System.Text.Encoding.ASCII.GetString(d, name, end - name);
                    if (kind == 3)
                    {
                        switch (n)
                        {
                            case "samplerDiffuse": s.Picture = reg; break;
                            case "samplerNormal": s.Normal = reg; break;
                            case "samplerNormalDetail": s.NormalDetail = reg; break;
                            case "samplerSpecularMask": s.Specular = reg; break;
                        }
                        continue;
                    }
                    if (kind != 2) continue;
                    switch (n)
                    {
                        case "m44ModelViewProj": s.Mvp = reg; break;
                        case "v4EyePosObject": s.Eye = reg; break;
                        case "vFogSettings": s.Fog = reg; break;
                        case "vFogColor": s.FogColor = reg; break;
                        case "FogEnabled": s.FogOn = reg; break;
                        case "v4DiffuseColor": s.Tint = reg; break;
                        case "v4BonesLights": s.Bones = reg; break;
                    }
                }
            }
        }
        catch { }
        _shaders[(shader, size)] = s;
        return s;
    }

    static void Let(IntPtr o) { if (o != IntPtr.Zero) ((delegate* unmanaged[Stdcall]<IntPtr, uint>)(*(IntPtr**)o)[RELEASE])(o); }

    static uint State(IntPtr dev, uint which)
    {
        uint v = 0;
        ((delegate* unmanaged[Stdcall]<IntPtr, uint, uint*, int>)(*(IntPtr**)dev)[GET_RS])(dev, which, &v);
        return v;
    }

    static F4 Number(IntPtr dev, bool pixel, int reg)
    {
        F4 v = default;
        ((delegate* unmanaged[Stdcall]<IntPtr, uint, float*, uint, int>)(*(IntPtr**)dev)[pixel ? GET_PSC : GET_VSC])(dev, (uint)reg, (float*)&v, 1);
        return v;
    }

    static F4 TintOf(IntPtr dev, Shader vs, Shader ps) =>
        ps.Tint >= 0 ? Number(dev, true, ps.Tint) : vs.Tint >= 0 ? Number(dev, false, vs.Tint) : default;

    /// <summary>The shaders of this draw, when it is the one that gives a piece its colors (not its shadow, depth or an extra light).</summary>
    static bool ColorPass(IntPtr dev, out Shader vs, out Shader ps)
    {
        vs = ps = null!;
        var vt = *(IntPtr**)dev;
        IntPtr v = IntPtr.Zero, p = IntPtr.Zero;
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)vt[GET_VS])(dev, &v);
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)vt[GET_PS])(dev, &p);
        var a = Of(v); var b = Of(p);
        Let(v); Let(p);
        if (a is null || b is null || a.Mvp < 0 || a.Fog < 0 || a.Eye < 0 || b.Picture < 0) return false;
        if (State(dev, RS_BLEND) != 0 && State(dev, RS_SRCBLEND) != 5) return false;       // added onto what is there
        if ((State(dev, RS_COLORWRITE) & 7) == 0) return false;
        vs = a; ps = b;
        return true;
    }

    // ── matrices ────────────────────────────────────────────────────────────────────────────

    /// <summary>The ways 9 numbers can be a turn: rows or columns, x first or z first.</summary>
    const int Readings = 4;
    static int _reading = -1;

    /// <summary>A point (x, y, z) of the piece stands at x*a + y*b + z*c + t.</summary>
    static void Axes(ReadOnlySpan<float> m, int reading, out F3 a, out F3 b, out F3 c, out F3 t)
    {
        t = new(m[9], m[10], m[11]);
        switch (reading)
        {
            // as the engine's own "point times matrix" has it (0x432f10): x goes with the last row
            default: a = new(m[6], m[7], m[8]); b = new(m[3], m[4], m[5]); c = new(m[0], m[1], m[2]); break;
            case 1: a = new(m[0], m[1], m[2]); b = new(m[3], m[4], m[5]); c = new(m[6], m[7], m[8]); break;
            case 2: a = new(m[2], m[5], m[8]); b = new(m[1], m[4], m[7]); c = new(m[0], m[3], m[6]); break;
            case 3: a = new(m[0], m[3], m[6]); b = new(m[1], m[4], m[7]); c = new(m[2], m[5], m[8]); break;
        }
    }

    /// <summary>And back: x = (p - t) . ia, and so on. False when it is squashed flat.</summary>
    static bool Back(F3 a, F3 b, F3 c, out F3 ia, out F3 ib, out F3 ic)
    {
        ia = F3.Cross(b, c); ib = F3.Cross(c, a); ic = F3.Cross(a, b);
        float det = F3.Dot(a, ia);
        if (MathF.Abs(det) < 1e-9f) return false;
        ia /= det; ib /= det; ic /= det;
        return true;
    }

    /// <summary>World -> screen, from one draw: what it does with its piece, and where that piece stands.</summary>
    static bool Camera(ReadOnlySpan<float> w, ReadOnlySpan<float> mvp, int reading, Span<F4> screen)
    {
        Axes(w, reading, out var a, out var b, out var c, out var t);
        if (!Back(a, b, c, out var ia, out var ib, out var ic)) return false;
        for (int i = 0; i < 4; i++)
        {
            var d = mvp[i * 4] * ia + mvp[i * 4 + 1] * ib + mvp[i * 4 + 2] * ic;
            screen[i] = new(d, mvp[i * 4 + 3] - F3.Dot(d, t));
        }
        return true;
    }

    // ── looking for the ground ──────────────────────────────────────────────────────────────

    sealed class Sample { public float[] W = [], Mvp = []; public int Scene; public nint Into; }
    sealed class Piece { public Key Key; public float[] W = []; public bool Lit; }
    readonly record struct Tri(F3 A, F3 B, F3 C, int I, int J, int K, Piece Of);

    /// <summary>One look around.</summary>
    internal sealed class Search
    {
        internal F3 Near;
        internal Thing? For;                        // a thing whose ground is not drawn any more
        internal long Start;
        internal int Draws, Pieces, Unreadable, Other;
        public bool Done, Ok;
        public string Why = "";
        /// <summary>The way the camera looks, along the ground.</summary>
        public F3 Ahead;
    }

    static Search? _search;
    static readonly List<Sample> _samples = [];
    static readonly List<Tri> _tris = [];
    static readonly HashSet<(Key, int)> _looked = [];
    static readonly Dictionary<Key, (F3 Lo, F3 Hi)> _boxes = [];
    static F4[]? _camera;
    static int _cameraArea, _scene, _toldAgain;
    static long _lastAgain;
    const float Reach = 260;

    /// <summary>Look at what is drawn around a spot for a moment; <see cref="Search.Done"/> says when it is over.</summary>
    public static Search FindGround(F3 near)
    {
        _boxes.Clear(); _shaders.Clear();
        return Begin(new Search { Near = near, Start = Environment.TickCount64 });
    }

    /// <summary>How many looks around there were (for the tests).</summary>
    internal static int Looks;

    static Search Begin(Search s)
    {
        Looks++;
        _search = s;
        _samples.Clear(); _tris.Clear(); _looked.Clear();
        _camera = null; _cameraArea = 0;
        return s;
    }

    static void TickSearch()
    {
        long now = Environment.TickCount64;
        if (_search is { } s)
        {
            if (_reading < 0)
            {
                // first: how the numbers are to be read, from the draws of one view
                if (_samples.Count < 12 && now - s.Start < 1500) return;
                Settle(s);
                _samples.Clear();
                s.Start = now;
                if (_reading < 0) End(s, "the game's draws could not be made sense of");
                return;
            }
            if (now - s.Start < 200 || (_tris.Count == 0 && now - s.Start < 900)) return;
            if (_camera is { } c)
            {
                // (what makes things small far away is how far they are along the way it looks)
                var f = new F3(c[3].X, 0, c[3].Z);
                if (f.Length() > 1e-4f) s.Ahead = F3.Normalize(f);
            }
            End(s, _tris.Count > 0 ? "" : "no ground is drawn here");
            return;
        }
        // A thing whose ground has not been drawn for a while: perhaps the game draws another version of it from here. Only
        // when the player is near it (far away its ground is simply not drawn, as the rest that is far), and less often each
        // time nothing new is found: a look costs (12-21: far from a pile it was every 2 s, as long as the level ran).
        if (now - _lastAgain < 1000) return;
        foreach (var t in _things)
            if (now - t.Seen > 500 && now >= t.NextSearch && PlayerNear(t.At, SearchNear))
            {
                _lastAgain = now;
                t.NextSearch = now + t.Wait;
                t.Wait = Math.Min(t.Wait * 2, 30000);
                Begin(new Search { Near = t.At, Start = now, For = t });
                return;
            }
    }

    static bool PlayerNear(F3 at, float within) =>
        Console.GameApi.WorldPos(out var x, out var y, out var z) && (new F3(x, y, z) - at).Length() < within;

    static void End(Search s, string why)
    {
        s.Done = true; s.Why = why; s.Ok = why.Length == 0;
        _search = null;
        if (s.For is null || (s.Ok && _toldAgain++ < 10))
            Win32.Log($"world: looked around {s.Near.X:0},{s.Near.Y:0},{s.Near.Z:0}{(s.For is null ? "" : " again")}: {s.Draws} draw(s), {s.Other} not for colors, " +
                      $"{s.Pieces} piece(s) near, {s.Unreadable} unreadable, {_tris.Count} triangle(s){(s.Ok ? "" : " -> " + why)}");
        if (s is { Ok: true, For: { } t } && Under(t.At, 60, 60, out var h, out _, out _) && !Same(t.On, h) && !t.Also.Exists(o => Same(o, h)))
        {
            t.Wait = 2000;                          // (something new: soon again, should that one go too)
            if (t.On is null) t.On = h;
            else { t.Also.Insert(0, h); if (t.Also.Count > 3) t.Also.RemoveAt(3); }
        }
    }

    static bool Same(Host? o, Host h) =>
        o is not null && o.Vb == h.Vb && o.Ib == h.Ib && o.Start == h.Start && o.Tris == h.Tris && o.Base == h.Base && o.W.AsSpan().SequenceEqual(h.W);

    static bool Is(Host? h, int baseVertex, uint min, uint num, uint start, uint tris) =>
        h is not null && h.Tris == tris && h.Start == start && h.Num == num && h.Base == baseVertex && h.Min == min;

    /// <summary>Which reading of the matrices do the draws agree on? With the right one they all have the same camera.</summary>
    static void Settle(Search s)
    {
        // the most draws into one picture in one scene: the game's own view
        var group = _samples.GroupBy(x => (x.Scene, x.Into)).OrderByDescending(g => g.Count()).FirstOrDefault()?.ToList();
        if (group is null || group.Count < 4)
        {
            Win32.Log($"world: only {_samples.Count} draw(s) to go by ({_matrices} matrices so far, {s.Draws} draws, {s.Other} not for colors)");
            return;
        }
        int best = 0; double bestShare = -1;
        var said = new List<string>();
        Span<F4> a = stackalloc F4[4], b = stackalloc F4[4];
        for (int r = 0; r < Readings; r++)
        {
            int most = 0;
            for (int i = 0; i < Math.Min(6, group.Count); i++)
            {
                if (!Camera(group[i].W, group[i].Mvp, r, a)) continue;
                int same = 0;
                foreach (var g in group) if (Camera(g.W, g.Mvp, r, b) && Alike(a, b)) same++;
                most = Math.Max(most, same);
            }
            double share = most / (double)group.Count;
            said.Add($"{share * 100:0}%");
            if (share > bestShare + 0.02) { bestShare = share; best = r; }
        }
        Win32.Log($"world: {group.Count} draws of one view agree: {string.Join(" / ", said)} -> reading {best} (threads {_matrixThread}/{_drawThread})");
        if (bestShare >= 0.4) _reading = best;
    }

    static bool Alike(ReadOnlySpan<F4> a, ReadOnlySpan<F4> b)
    {
        foreach (int i in (ReadOnlySpan<int>)[0, 1, 3])         // across, up, and how far
        {
            var p = V3(a[i]);
            float size = p.Length();
            if (size < 1e-6f || (p - V3(b[i])).Length() > size * 0.01f) return false;
            if (MathF.Abs(a[i].W - b[i].W) > size * 4) return false;      // 4 = centimetres in the world
        }
        return true;
    }

    /// <summary>A draw while we look around.</summary>
    static void Look(IntPtr dev, Search s, int baseVertex, uint min, uint num, uint start, uint tris)
    {
        if (_matrices == 0 || num < 3 || num > 65535) return;
        s.Draws++;
        var vt = *(IntPtr**)dev;
        var getV = (delegate* unmanaged[Stdcall]<IntPtr, uint, float*, uint, int>)vt[GET_VSC];
        if (_reading < 0)
        {
            if (_samples.Count >= 600 || !ColorPass(dev, out var v, out _)) { s.Other++; return; }
            var m = new float[16];
            fixed (float* p = m) getV(dev, (uint)v.Mvp, p, 4);
            _samples.Add(new Sample { W = new ReadOnlySpan<float>(_now, 12).ToArray(), Mvp = m, Scene = _scene, Into = Into(dev, out _) });
            return;
        }

        IntPtr vb = IntPtr.Zero, ib = IntPtr.Zero;
        uint off = 0, stride = 0;
        ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, uint*, uint*, int>)vt[GET_STREAM])(dev, 0, &vb, &off, &stride);
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)vt[GET_INDICES])(dev, &ib);
        try
        {
            if (vb == IntPtr.Zero || ib == IntPtr.Zero || stride < 24) return;
            var now = new ReadOnlySpan<float>(_now, 12);
            var key = new Key(vb, ib, off, stride, baseVertex, min, num, start, tris);
            var hash = new HashCode();
            for (int i = 0; i < 12; i++) hash.Add(now[i]);
            var once = (key, hash.ToHashCode());
            if (_looked.Contains(once)) return;

            Axes(now, _reading, out var a, out var b, out var c, out var t);
            if (_boxes.TryGetValue(key, out var box) && !Touches(box, a, b, c, t, s.Near)) return;     // known, and far away
            if (!ColorPass(dev, out var vs, out _)) { s.Other++; return; }
            _looked.Add(once);

            // the camera, for "in front of Hiro": that of the biggest picture that is drawn into
            Into(dev, out int area);
            if (area > _cameraArea)
            {
                var mvp = stackalloc float[16];
                getV(dev, (uint)vs.Mvp, mvp, 4);
                var cam = new F4[4];
                if (Camera(now, new ReadOnlySpan<float>(mvp, 16), _reading, cam)) { _camera = cam; _cameraArea = area; }
            }

            // ground stands still: no bones
            var layout = Layout(dev);
            if (layout.Any(e => e.Usage is U_WEIGHT or U_BONES)
                || !layout.Any(e => e is { Usage: U_POSITION, Which: 0, Stream: 0, Offset: 0, Type: 2 or 3 })) return;
            var raw = LiveDraw.Peek(vb, (uint)(off + (baseVertex + (long)min) * stride), num * stride);
            if (raw is null) { s.Unreadable++; return; }
            var pts = new F3[num];
            F3 lo = new(float.MaxValue), hi = new(float.MinValue);
            for (int i = 0; i < num; i++)
            {
                var p = MemoryMarshal.Read<F3>(raw.AsSpan((int)(i * stride)));
                pts[i] = p;
                lo = F3.Min(lo, p); hi = F3.Max(hi, p);
            }
            _boxes[key] = (lo, hi);
            if (!Touches((lo, hi), a, b, c, t, s.Near)) return;
            var ix = LiveDraw.Peek(ib, start * 2, tris * 6);
            if (ix is null) { s.Unreadable++; return; }
            s.Pieces++;
            for (int i = 0; i < num; i++) pts[i] = pts[i].X * a + pts[i].Y * b + pts[i].Z * c + t;
            var piece = new Piece { Key = key, W = now.ToArray(), Lit = layout.Any(e => e is { Usage: U_COLOR, Which: 2 }) };
            var n = MemoryMarshal.Cast<byte, ushort>(ix);
            for (int i = 0; i + 2 < n.Length; i += 3)
            {
                int i0 = n[i] - (int)min, i1 = n[i + 1] - (int)min, i2 = n[i + 2] - (int)min;
                if ((uint)i0 >= num || (uint)i1 >= num || (uint)i2 >= num) continue;
                F3 p0 = pts[i0], p1 = pts[i1], p2 = pts[i2];
                var tl = F3.Min(p0, F3.Min(p1, p2)); var th = F3.Max(p0, F3.Max(p1, p2));
                if (tl.X > s.Near.X + Reach || th.X < s.Near.X - Reach || tl.Z > s.Near.Z + Reach || th.Z < s.Near.Z - Reach) continue;
                var up = F3.Cross(p1 - p0, p2 - p0);
                if (MathF.Abs(up.Y) < up.Length() * 0.4f) continue;         // a wall
                if (_tris.Count < 60000) _tris.Add(new Tri(p0, p1, p2, n[i], n[i + 1], n[i + 2], piece));
            }
        }
        finally { Let(vb); Let(ib); }
    }

    static bool Touches((F3 Lo, F3 Hi) box, F3 a, F3 b, F3 c, F3 t, F3 near)
    {
        var mid = (box.Lo + box.Hi) / 2; var half = (box.Hi - box.Lo) / 2;
        var at = mid.X * a + mid.Y * b + mid.Z * c + t;
        var r = F3.Abs(a) * half.X + F3.Abs(b) * half.Y + F3.Abs(c) * half.Z + new F3(Reach, 400, Reach);
        var d = F3.Abs(near - at);
        return d.X <= r.X && d.Y <= r.Y && d.Z <= r.Z;
    }

    /// <summary>The picture that is drawn into, and how big it is.</summary>
    static nint Into(IntPtr dev, out int area)
    {
        area = 0;
        IntPtr rt = IntPtr.Zero;
        if (((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)(*(IntPtr**)dev)[GET_RT])(dev, 0, &rt) < 0 || rt == IntPtr.Zero) return 0;
        var d = stackalloc uint[8];                 // D3DSURFACE_DESC: ... Width, Height
        if (((delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)(*(IntPtr**)rt)[SURFACE_DESC])(rt, d) >= 0) area = (int)(d[6] * d[7]);
        Let(rt);
        return rt;
    }

    /// <summary>
    /// The ground under a spot, out of the last look around: the highest that is not more than
    /// <paramref name="up"/> over it or <paramref name="down"/> under it.
    /// </summary>
    public static bool Under(F3 p, float up, float down, out Host host, out F3 at, out F3 normal)
    {
        host = null!; at = p; normal = F3.Up;
        Tri? best = null; F3 part = default; float top = float.MinValue;
        foreach (var t in _tris)
        {
            float d = (t.B.Z - t.C.Z) * (t.A.X - t.C.X) + (t.C.X - t.B.X) * (t.A.Z - t.C.Z);
            if (MathF.Abs(d) < 1e-6f) continue;
            float u = ((t.B.Z - t.C.Z) * (p.X - t.C.X) + (t.C.X - t.B.X) * (p.Z - t.C.Z)) / d;
            float v = ((t.C.Z - t.A.Z) * (p.X - t.C.X) + (t.A.X - t.C.X) * (p.Z - t.C.Z)) / d;
            float w = 1 - u - v;
            if (u < -0.001f || v < -0.001f || w < -0.001f) continue;
            float y = u * t.A.Y + v * t.B.Y + w * t.C.Y;
            if (y > p.Y + up || y < p.Y - down) continue;
            // (of two that lie on each other, the one whose light we can read)
            if (best is { } had && (y < top - 1 || (y < top + 1 && (had.Of.Lit || !t.Of.Lit)))) continue;
            best = t; top = y; part = new(u, v, w);
        }
        if (best is not { } f) return false;
        at = p with { Y = top };
        normal = F3.Normalize(F3.Cross(f.B - f.A, f.C - f.A));
        if (normal.Y < 0) normal = -normal;
        var k = f.Of.Key;
        host = new Host
        {
            Vb = k.Vb, Ib = k.Ib, Base = k.Base, Min = k.Min, Num = k.Num, Start = k.Start, Tris = k.Tris, W = f.Of.W,
            A = f.I, B = f.J, C = f.K, Part = part,
        };
        return true;
    }

    // ── the light of the ground ─────────────────────────────────────────────────────────────

    readonly record struct Element(int Stream, int Offset, int Type, int Usage, int Which);

    /// <summary>How the points the game is drawing now are put together.</summary>
    static Element[] Layout(IntPtr dev)
    {
        IntPtr d = IntPtr.Zero;
        if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)(*(IntPtr**)dev)[GET_DECL])(dev, &d) < 0 || d == IntPtr.Zero) return [];
        var e = stackalloc byte[8 * 65];
        uint n = 65;
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, byte*, uint*, int>)(*(IntPtr**)d)[DECL_GET])(d, e, &n);
        Let(d);
        if (hr < 0) return [];
        var all = new List<Element>();
        for (int i = 0; i < Math.Min(n, 65u); i++)
        {
            var p = e + i * 8;
            if (*(ushort*)p == 0xff) break;
            all.Add(new(*(ushort*)p, *(ushort*)(p + 2), p[4], p[6], p[7]));
        }
        return [.. all];
    }

    /// <summary>One of the colors of one point.</summary>
    static F4? ColorOf(IntPtr dev, Element[] layout, int which, long vertex)
    {
        int at = Array.FindIndex(layout, x => x.Usage == U_COLOR && x.Which == which);
        if (at < 0) return null;
        var e = layout[at];
        IntPtr vb = IntPtr.Zero; uint off = 0, stride = 0;
        if (((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, uint*, uint*, int>)(*(IntPtr**)dev)[GET_STREAM])(dev, (uint)e.Stream, &vb, &off, &stride) < 0 || vb == IntPtr.Zero) return null;
        try
        {
            uint size = e.Type switch { 2 => 12, 3 => 16, 4 or 8 => 4, _ => 0 };
            if (size == 0 || LiveDraw.Peek(vb, (uint)(off + vertex * stride + e.Offset), size) is not { } b) return null;
            return e.Type switch
            {
                4 => new F4(b[2], b[1], b[0], b[3]) / 255,            // D3DCOLOR: blue first
                8 => new F4(b[0], b[1], b[2], b[3]) / 255,
                2 => new F4(MemoryMarshal.Read<F3>(b), 1),
                _ => MemoryMarshal.Read<F4>(b),
            };
        }
        finally { Let(vb); }
    }

    /// <summary>The light at the spot, as the game gives it to the ground in the draw that is being made.</summary>
    static void ReadLight(IntPtr dev, Thing t, Host h, int baseVertex, Shader vs, Shader ps)
    {
        t.LightAt = Environment.TickCount64 + 3000;
        var layout = Layout(dev);
        F4? Mix(int which) =>
            ColorOf(dev, layout, which, baseVertex + (long)h.A) is { } a && ColorOf(dev, layout, which, baseVertex + (long)h.B) is { } b
            && ColorOf(dev, layout, which, baseVertex + (long)h.C) is { } c ? a * h.Part.X + b * h.Part.Y + c * h.Part.Z : null;
        var light = Mix(0); var dir = Mix(1); var amb = Mix(2);
        // (when it cannot be read: an ordinary day)
        F3 l = new(0.45f), m = new(0.35f), d = F3.Normalize(new(0.4f, 1, 0.3f));
        bool ok = light is not null && amb is not null && dir is not null;
        if (ok)
        {
            l = V3(light!.Value); m = V3(amb!.Value);
            var o = V3(dir!.Value) * 2 - F3.One;
            Axes(h.W, Math.Max(0, _reading), out var a, out var b, out var c, out _);
            var w = o.X * a + o.Y * b + o.Z * c;
            if (w.Length() > 0.05f) d = F3.Normalize(w);
        }
        if (!t.Lit)
        {
            var tint = TintOf(dev, vs, ps);
            Win32.Log($"world: the light here: {(ok ? "" : "NOT READ, ")}light {Say(light)} from {Say(dir)}, ambient {Say(amb)}, the ground's own color {Say(Mix(3))}, tint {Say(tint)}; " +
                      $"layout {string.Join(' ', layout.Select(e => $"{e.Stream}+{e.Offset}:{e.Type}/{e.Usage}.{e.Which}"))}");
        }
        t.Lit = true;
        t.Ambient = m; t.Light = l; t.LightDir = d;
    }

    static F3 V3(F4 v) => new(v.X, v.Y, v.Z);
    static string Say(F4? v) => v is { } x ? $"({x.X:0.00} {x.Y:0.00} {x.Z:0.00} {x.W:0.00})" : "(none)";

    /// <summary>Light for snow: the ground's own color is in what the game gives it (green on grass), so most of the color is taken out.</summary>
    static F3 Snowy(F3 c)
    {
        float grey = F3.Dot(c, new(0.30f, 0.59f, 0.11f));
        return F3.Max(F3.Lerp(new(grey), c, 0.35f), F3.Zero) * Brightness;
    }

    // ── drawing ─────────────────────────────────────────────────────────────────────────────

    [ThreadStatic] static bool _inside;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int DipDetour(IntPtr dev, int type, int baseVertex, uint min, uint num, uint start, uint tris)
    {
        var orig = (delegate* unmanaged[Stdcall]<IntPtr, int, int, uint, uint, uint, uint, int>)_origDip;
        bool floats = (_floatNow != IntPtr.Zero || _floatNear) && _floatLeft > 0 && !_inside && dev == _dev && !_broken;
        if (!floats && (_inside || type != TRIANGLE_LIST || dev != _dev || _broken || (_things.Count == 0 && _search is null && !BombsAreSnow && !_puffs)))
            return orig(dev, type, baseVertex, min, num, start, tris);
        _inside = true;
        try
        {
            if (_drawThread == 0) _drawThread = Environment.CurrentManagedThreadId;
            if (floats)
            {
                // the thing the game floats above the player just now (native/float.cpp)
                _floatLeft--;
                bool mine = false;
                try
                {
                    mine = _floatNow != IntPtr.Zero ? Console.SnowballItem.IsOurs(_floatNow) && FloatBall(dev, type, baseVertex, min, num, tris, false)
                                                    : FloatBall(dev, type, baseVertex, min, num, tris, true);
                }
                catch { }
                if (mine) return 0;
                if (type != TRIANGLE_LIST) return orig(dev, type, baseVertex, min, num, start, tris);
            }
            bool ball = false;
            try { ball = BombsAreSnow && (tris == 48 && num is >= 30 and <= 40 || tris == HeldTris && num is >= 90 and <= 110) && Ball(dev, baseVertex, min, num, tris == HeldTris); } catch { }
            if (ball) return 0;
            int hr = orig(dev, type, baseVertex, min, num, start, tris);
            try
            {
                if (_search is { } s) Look(dev, s, baseVertex, min, num, start, tris);
                for (int i = 0; i < _things.Count; i++)
                {
                    var t = _things[i];
                    if (Is(t.On, baseVertex, min, num, start, tris)) OnGround(dev, t, t.On!, baseVertex);
                    for (int j = 0; j < t.Also.Count; j++)
                        if (Is(t.Also[j], baseVertex, min, num, start, tris)) OnGround(dev, t, t.Also[j], baseVertex);
                }
                if (_puffs) Puffs(dev);
            }
            catch (Exception e) { if (_toldDraw++ < 5) Win32.Log("world: " + e.Message); }
            return hr;
        }
        finally { _inside = false; }
    }
    static int _toldDraw;

    /// <summary>The game has just drawn a piece like the one this thing lies on. If it is that one, draw the thing.</summary>
    static void OnGround(IntPtr dev, Thing t, Host h, int baseVertex)
    {
        if (!new ReadOnlySpan<float>(_now, 12).SequenceEqual(h.W)) return;
        var vt = *(IntPtr**)dev;
        IntPtr vb = IntPtr.Zero, ib = IntPtr.Zero; uint off = 0, stride = 0;
        ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, uint*, uint*, int>)vt[GET_STREAM])(dev, 0, &vb, &off, &stride);
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)vt[GET_INDICES])(dev, &ib);
        Let(vb); Let(ib);
        if (vb != h.Vb || ib != h.Ib) return;
        if (h == t.On) t.OnScene = _scene;
        else
        {
            // one found later: only while its own is not drawn, and one of those at a time
            if (_scene - t.OnScene <= 1 || (t.AlsoScene == _scene && t.AlsoBy != h)) return;
            t.AlsoScene = _scene; t.AlsoBy = h;
        }
        // (any pass of the piece: its colors, its lanterns, its shadows, its depth for what is done to the picture after)
        bool color = ColorPass(dev, out var vs, out var ps);
        long now = Environment.TickCount64;

        Axes(h.W, Math.Max(0, _reading), out var a, out var b, out var c, out var o);
        if (!Back(a, b, c, out var ix, out var iy, out var iz)) return;
        var at = t.At - o;
        Span<F4> host =
        [
            new(F3.Dot(t.X, ix), F3.Dot(t.Y, ix), F3.Dot(t.Z, ix), F3.Dot(at, ix)),
            new(F3.Dot(t.X, iy), F3.Dot(t.Y, iy), F3.Dot(t.Z, iy), F3.Dot(at, iy)),
            new(F3.Dot(t.X, iz), F3.Dot(t.Y, iz), F3.Dot(t.Z, iz), F3.Dot(at, iz)),
        ];
        if (color)
        {
            // how far the eye is (all in the piece's own space)
            t.Far = (V3(Number(dev, false, vs.Eye)) - new F3(host[0].W, host[1].W, host[2].W)).Length() > FarAway;
            if (now - t.Seen > 500) t.SeenSince = now;
            if (now - t.SeenSince > 5000) t.Wait = 2000;            // (drawn all along: should it go, it is looked for soon)
            if (now >= t.LightAt && (!GameLook || !t.Lit)) ReadLight(dev, t, h, baseVertex, vs, ps);
        }
        if (t.Far) { if (color) t.Seen = now; return; }            // (its ground is there: nothing to look for)

        if (GameLook && !t.LookFailed)
        {
            if (color && (t.Look == IntPtr.Zero || t.LookModel != t.Model || t.LookOn != h || now >= t.LookAt))
            {
                Drop(ref t.Look);
                t.LookModel = t.Model; t.LookOn = h; t.LookAt = now + 3000;        // (the game's light may change)
                t.Look = Build(dev, _models[t.Model], host, h.A, h.B, h.C, h.Part, baseVertex, Brightness, Lift, SnowColor, out var why);
                if (t.Look == IntPtr.Zero) { t.LookFailed = true; Win32.Log("world: drawn with its own shader, not the level's: " + why); }
                else if (!t.LookTold) { t.LookTold = true; Win32.Log("world: drawn by the level's own shaders"); }
            }
            if (t.Look != IntPtr.Zero)
            {
                if (DrawLook(dev, t.Look, _models[t.Model].Tex) && color)
                {
                    if (!t.Drawn) { t.Drawn = true; Win32.Log("world: drawn for the first time"); }
                    t.Seen = now; t.By = h;
                }
                return;
            }
        }
        if (!color) return;
        if (now >= t.LightAt) ReadLight(dev, t, h, baseVertex, vs, ps);
        var dir = new F3(F3.Dot(t.LightDir, t.X), F3.Dot(t.LightDir, t.Y), F3.Dot(t.LightDir, t.Z));
        Draw(dev, _models[t.Model], host, vs, ps, Snowy(t.Ambient), Snowy(t.Light), dir);
        if (!t.Drawn) { t.Drawn = true; Win32.Log("world: drawn for the first time"); }
        t.Seen = now; t.By = h;
    }

    /// <summary>
    /// Our model written the way the piece being drawn now writes its points (native/look.cpp); what the model does not have
    /// is taken from points <paramref name="a"/>, <paramref name="b"/>, <paramref name="c"/> of the piece. 0: it can't be.
    /// </summary>
    static IntPtr Build(IntPtr dev, Model m, ReadOnlySpan<F4> host, int a, int b, int c, F3 part, int baseVertex, float bright, float lift, float color, out string why)
    {
        why = "";
        var vt = *(IntPtr**)dev;
        IntPtr d = IntPtr.Zero;
        if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)vt[GET_DECL])(dev, &d) < 0 || d == IntPtr.Zero) { why = "the piece has no layout"; return IntPtr.Zero; }
        var e = new byte[8 * 66];
        uint n = 65;
        int hr;
        fixed (byte* pe = e) hr = ((delegate* unmanaged[Stdcall]<IntPtr, byte*, uint*, int>)(*(IntPtr**)d)[DECL_GET])(d, pe, &n);
        Let(d);
        if (hr < 0 || n == 0 || n > 65) { why = "its layout could not be read"; return IntPtr.Zero; }

        // the piece's own three points, in every stream it reads
        var li = default(Native.LookIn);
        var blob = new List<byte>();
        Span<int> at = stackalloc int[24];
        at.Fill(-1);
        for (int i = 0; i < n; i++)
        {
            int s = BitConverter.ToUInt16(e, i * 8);
            if (s == 0xff) break;
            if (s >= 8) { why = "a stream past 8"; return IntPtr.Zero; }
            if (at[s * 3] >= 0) continue;
            IntPtr vb = IntPtr.Zero; uint off = 0, stride = 0;
            ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, uint*, uint*, int>)vt[GET_STREAM])(dev, (uint)s, &vb, &off, &stride);
            try
            {
                if (vb == IntPtr.Zero || stride == 0 || stride > 1024) { why = $"stream {s} is not there"; return IntPtr.Zero; }
                li.Strides[s] = stride;
                int k = 0;
                foreach (int v in (ReadOnlySpan<int>)[a, b, c])
                {
                    var p = LiveDraw.Peek(vb, (uint)(off + (baseVertex + (long)v) * stride), stride);
                    if (p is null) { why = $"stream {s} could not be read"; return IntPtr.Zero; }
                    at[s * 3 + k++] = blob.Count;
                    blob.AddRange(p);
                }
            }
            finally { Let(vb); }
        }
        var all = blob.ToArray();
        for (int i = 0; i < 3; i++) { li.Place[i * 4] = host[i].X; li.Place[i * 4 + 1] = host[i].Y; li.Place[i * 4 + 2] = host[i].Z; li.Place[i * 4 + 3] = host[i].W; }
        li.Part[0] = part.X; li.Part[1] = part.Y; li.Part[2] = part.Z;
        li.Count = m.Count; li.Triangles = m.Triangles; li.Bright = bright; li.Lift = lift; li.Color = color;
        fixed (byte* pts = m.Points) fixed (byte* nums = m.Numbers) fixed (byte* pe = e) fixed (byte* pb = all)
        {
            li.Points = (float*)pts; li.Numbers = (ushort*)nums; li.Elements = pe;
            for (int i = 0; i < 24; i++) li.From[i] = at[i] < 0 ? 0 : (int)(pb + at[i]);
            return Native.LookMake(dev, &li, out why);
        }
    }

    /// <summary>A model made by <see cref="Build"/>, drawn now with the game's shaders: in the place of their pictures, ours.</summary>
    /// <param name="snow">a snowball, lit by the game as a bomb (v4BonesLights): the light made <see cref="SnowLight"/></param>
    static bool DrawLook(IntPtr dev, IntPtr look, IntPtr picture, bool snow = false)
    {
        var vt = *(IntPtr**)dev;
        IntPtr v = IntPtr.Zero, p = IntPtr.Zero;
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)vt[GET_VS])(dev, &v);
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)vt[GET_PS])(dev, &p);
        var a = Of(v); var b = Of(p);
        Let(v); Let(p);
        var st = new Native.LookStages
        {
            Diffuse = b?.Picture ?? -1, Normal = b?.Normal ?? -1, NormalDetail = b?.NormalDetail ?? -1, Specular = b?.Specular ?? -1,
            VsTint = a?.Tint ?? -1, PsTint = b?.Tint ?? -1,
        };
        // the lights of a thing that moves are in the pixel shader (Standard20.fx AmbientHQ_MPS_PS20: [1], [3], [5] from the
        // side, [6] from all around): changed for this one draw only
        const int Lights = 7;
        var getP = (delegate* unmanaged[Stdcall]<IntPtr, uint, float*, uint, int>)vt[GET_PSC];
        var setP = (delegate* unmanaged[Stdcall]<IntPtr, uint, float*, uint, int>)vt[SET_PSC];
        float* was = stackalloc float[Lights * 4], now = stackalloc float[Lights * 4];
        bool changed = snow && b is { Bones: >= 0 } && getP(dev, (uint)b.Bones, was, Lights) >= 0;
        if (changed)
        {
            SnowLight(was, now);
            changed = setP(dev, (uint)b!.Bones, now, Lights) >= 0;
        }
        bool drawn = Native.LookDraw(dev, look, picture, &st, _origDip);
        if (changed) setP(dev, (uint)b!.Bones, was, Lights);
        return drawn;
    }

    /// <summary>Draw one of our models in the middle of the game's drawing, and leave everything as it was.</summary>
    /// <param name="host">the model -> the piece the game is drawing (3 rows)</param>
    static void Draw(IntPtr dev, Model m, ReadOnlySpan<F4> host, Shader vs, Shader ps, F3 ambient, F3 light, F3 dir)
    {
        var vt = *(IntPtr**)dev;
        var getV = (delegate* unmanaged[Stdcall]<IntPtr, uint, float*, uint, int>)vt[GET_VSC];
        var setV = (delegate* unmanaged[Stdcall]<IntPtr, uint, float*, uint, int>)vt[SET_VSC];
        var getP = (delegate* unmanaged[Stdcall]<IntPtr, uint, float*, uint, int>)vt[GET_PSC];
        var setP = (delegate* unmanaged[Stdcall]<IntPtr, uint, float*, uint, int>)vt[SET_PSC];
        var setRs = (delegate* unmanaged[Stdcall]<IntPtr, uint, uint, int>)vt[SET_RS];
        var getSs = (delegate* unmanaged[Stdcall]<IntPtr, uint, uint, uint*, int>)vt[GET_SS];
        var setSs = (delegate* unmanaged[Stdcall]<IntPtr, uint, uint, uint, int>)vt[SET_SS];

        // ── what the game told its own shaders: this piece -> the screen, the eye, the fog ──
        var mvp = stackalloc F4[4];
        if (getV(dev, (uint)vs.Mvp, (float*)mvp, 4) < 0) return;
        var v = stackalloc F4[9];
        for (int i = 0; i < 4; i++)
            v[i] = mvp[i].X * host[0] + mvp[i].Y * host[1] + mvp[i].Z * host[2] + new F4(0, 0, 0, mvp[i].W);
        for (int i = 0; i < 3; i++) v[4 + i] = host[i];
        v[7] = Number(dev, false, vs.Eye);
        v[8] = Number(dev, false, vs.Fog);
        var p = stackalloc F4[4];
        p[0] = new(ambient, 0); p[1] = new(light, 0); p[2] = new(dir, 0); p[3] = FogColor(dev, ps);

        // ── keep what is set ──
        IntPtr oldVs = IntPtr.Zero, oldPs = IntPtr.Zero, oldDecl = IntPtr.Zero, oldVb = IntPtr.Zero, oldIb = IntPtr.Zero, oldTex = IntPtr.Zero;
        uint oldOff = 0, oldStride = 0;
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)vt[GET_VS])(dev, &oldVs);
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)vt[GET_PS])(dev, &oldPs);
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)vt[GET_DECL])(dev, &oldDecl);
        ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, uint*, uint*, int>)vt[GET_STREAM])(dev, 0, &oldVb, &oldOff, &oldStride);
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)vt[GET_INDICES])(dev, &oldIb);
        ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)vt[GET_TEX])(dev, 0, &oldTex);
        var oldV = stackalloc float[9 * 4]; getV(dev, 0, oldV, 9);
        var oldP = stackalloc float[4 * 4]; getP(dev, 0, oldP, 4);
        // both sides, nothing mixed in, the fog in the shader, depth on
        ReadOnlySpan<uint> rs = [RS_CULL, RS_BLEND, RS_ALPHATEST, RS_FOG, RS_ZWRITE, RS_ZFUNC], rsOurs = [1, 0, 0, 0, 1, 4];
        // how the picture is read: repeated, smooth, with its smaller versions, as it is
        ReadOnlySpan<uint> ss = [1, 2, 5, 6, 7, 11], ssOurs = [1, 1, 2, 2, 2, 0];
        var oldRs = stackalloc uint[6]; var oldSs = stackalloc uint[6];
        for (int i = 0; i < 6; i++) { oldRs[i] = State(dev, rs[i]); getSs(dev, 0, ss[i], oldSs + i); }

        // ── ours ──
        for (int i = 0; i < 6; i++) { setRs(dev, rs[i], rsOurs[i]); setSs(dev, 0, ss[i], ssOurs[i]); }
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)vt[SET_VS])(dev, _vs);
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)vt[SET_PS])(dev, _ps);
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)vt[SET_DECL])(dev, _decl);
        ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, uint, uint, int>)vt[SET_STREAM])(dev, 0, m.Vb, 0, 32);
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)vt[SET_INDICES])(dev, m.Ib);
        ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, int>)vt[SET_TEX])(dev, 0, m.Tex);
        setV(dev, 0, (float*)v, 9);
        setP(dev, 0, (float*)p, 4);
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, int, int, uint, uint, uint, uint, int>)_origDip)
                 (dev, TRIANGLE_LIST, 0, 0, (uint)m.Count, 0, (uint)m.Triangles);
        if (hr < 0 && _toldDraw++ < 5) Win32.Log($"world: the draw was refused (0x{(uint)hr:x8})");

        // ── and back as the game had it ──
        setV(dev, 0, oldV, 9);
        setP(dev, 0, oldP, 4);
        ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, int>)vt[SET_TEX])(dev, 0, oldTex);
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)vt[SET_INDICES])(dev, oldIb);
        ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, uint, uint, int>)vt[SET_STREAM])(dev, 0, oldVb, oldOff, oldStride);
        if (oldDecl != IntPtr.Zero) ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)vt[SET_DECL])(dev, oldDecl);
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)vt[SET_PS])(dev, oldPs);
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)vt[SET_VS])(dev, oldVs);
        for (int i = 0; i < 6; i++) { setRs(dev, rs[i], oldRs[i]); setSs(dev, 0, ss[i], oldSs[i]); }
        Let(oldVs); Let(oldPs); Let(oldDecl); Let(oldVb); Let(oldIb); Let(oldTex);
    }

    // ── the puff of snow where a ball lands (drawn by native/puff.cpp) ───────────────────────

    static volatile bool _puffs, _learn;
    static F3 _learnAt;
    static F3 _ballAmbient = new(0.35f), _ballLight = new(0.45f), _ballLightFrom = F3.Up;     // the light on the last ball that was drawn
    static int _puffScene = -1, _puffsSeen;
    static long _puffSince;
    static readonly List<nint> _puffedInto = [];
    static readonly List<(nint Into, float[] W, F4[] Screen)> _views = [];

    /// <summary>A snowball is in the air: there will be something to draw when it lands.</summary>
    public static void GetReady(F3 near)
    {
        if (_reading >= 0 || !Want()) return;       // (normally known since the pile was placed)
        _learnAt = near;
        _learn = true;
    }

    public static void Puff(F3 at, F3 normal)
    {
        if (!Want() || Failed) return;
        if (!_puffs) { _puffSince = Environment.TickCount64; _puffsSeen = 0; }
        Native.Puff(at, normal);
        _puffs = true;
    }

    /// <summary>The game has just drawn something. Is it one to draw the puffs after? (Once for each picture it draws into.)</summary>
    /// <remarks>
    /// A puff lies on no piece of ground that is known, so "the world -> the screen" has to come from any piece; and there are
    /// draws whose numbers are not what they seem (grass, the sky). Two pieces in different places that say the same are right.
    /// </remarks>
    static void Puffs(IntPtr dev)
    {
        if (_reading < 0 || _matrices == 0) return;
        if (_puffScene != _scene) { _puffScene = _scene; _puffedInto.Clear(); _views.Clear(); }
        if (_views.Count >= 64) return;
        nint into = Into(dev, out _);
        if (_puffedInto.Contains(into) || State(dev, RS_Z) == 0 || State(dev, RS_BLEND) != 0) return;
        // (the sky may be drawn without depth, and first. Should this game draw everything that way: better late than never)
        if (State(dev, RS_ZWRITE) == 0 && (_puffsSeen > 0 || Environment.TickCount64 - _puffSince < 120)) return;
        if (!ColorPass(dev, out var vs, out var ps)) return;
        var w = new ReadOnlySpan<float>(_now, 12);
        var m = stackalloc float[16];
        ((delegate* unmanaged[Stdcall]<IntPtr, uint, float*, uint, int>)(*(IntPtr**)dev)[GET_VSC])(dev, (uint)vs.Mvp, m, 4);
        var screen = new F4[4];
        if (!Camera(w, new ReadOnlySpan<float>(m, 16), _reading, screen)) return;
        bool sure = false;
        foreach (var v in _views)
            if (v.Into == into && !w.SequenceEqual(v.W) && Alike(screen, v.Screen) && (V3(screen[2]) - V3(v.Screen[2])).Length() <= V3(screen[2]).Length() * 0.01f) { sure = true; break; }
        if (!sure) { _views.Add((into, w.ToArray(), screen)); return; }
        _puffedInto.Add(into);

        Axes(w, _reading, out var a, out var b, out var c, out var t);
        var eye = Number(dev, false, vs.Eye);
        var view = new Native.View
        {
            X = screen[0], Y = screen[1], Z = screen[2], W = screen[3],
            Eye = new(eye.X * a + eye.Y * b + eye.Z * c + t, 1),
            Fog = Number(dev, false, vs.Fog),
            FogColor = FogColor(dev, ps),
            Ambient = new(_ballAmbient, 0), Light = new(_ballLight, 0), LightFrom = new(_ballLightFrom, 0),       // (the ball's, SnowLight)
        };
        if (Native.DrawPuffs(dev, view) > 0 && _puffsSeen++ == 0 && _toldPuff++ < 3)
            Win32.Log($"world: a puff of snow drawn ({_views.Count} other piece(s) asked first)");
    }
    static int _toldPuff;

    /// <summary>The color of the fog for this draw; a = is there any.</summary>
    static F4 FogColor(IntPtr dev, Shader ps)
    {
        if (ps.FogColor >= 0) return new(V3(Number(dev, true, ps.FogColor)), ps.FogOn >= 0 ? Math.Clamp(Number(dev, true, ps.FogOn).X, 0, 1) : 1);
        if (State(dev, RS_FOG) == 0) return default;
        uint c = State(dev, RS_FOGCOLOR);
        return new(((c >> 16) & 255) / 255f, ((c >> 8) & 255) / 255f, (c & 255) / 255f, 1);
    }

    // ── the snowball ────────────────────────────────────────────────────────────────────────

    static readonly Dictionary<(nint Vb, uint At), bool> _isBall = [];
    /// <summary>The ball written the way each bomb model writes its points (drawn by the bomb's own shaders).</summary>
    static readonly Dictionary<(nint Vb, uint At, bool Held), IntPtr> _ballLooks = [];
    static bool _ballLookFailed, _ballLookTold;
    /// <summary>Another level: other things are at the same addresses.</summary>
    public static void ForgetBalls()
    {
        _isBall.Clear();
        DropBallLooks();
        if (_puffs) Native.ClearPuffs();
    }
    /// <summary>(Done at the next Tick, on the device's thread, where the balls are drawn.)</summary>
    static void DropBallLooks() => _dropBallLooks = true;
    static volatile bool _dropBallLooks;
    const int HeldTris = 117;

    // ── a snowball just picked up, which the game floats above the player a moment ──────────────────────────────────────
    // (12-21: it floated as a cherry bomb: the model of the item of a stack of snowballs, made from the cherry bomb's. In her
    // game none of the bomb models we know: so the draw of it is known by where it stands. native/float.cpp keeps where the
    // game puts it; ObjectToWorld asks for each thing placed.)

    static IntPtr _floatNow;                    // the floating thing, when the draws that come now are of it; or 0
    static int _floatLeft;                      // how many draws after its place can still be of it (its pieces)
    static readonly Dictionary<(nint Vb, uint At), (F3 Lo, F3 Hi, bool Ok)> _floatPieces = [];
    static readonly Dictionary<(nint Vb, uint At), IntPtr> _floatLooks = [];
    static (nint Vb, uint At) _floatMain;       // its biggest piece: drawn as the snowball; the others not at all
    static float _floatMainSize;
    static F3 _ballMid, _ballHalf;              // of the snowball model
    // its pieces caught by where they stood (in this level): known by their model near it from then on -- and by where they
    // hang off it, to the side and up, over how grown it is (it turns round the upright only). ⚠ NOT BY THE MODEL ALONE: the
    // cherry bomb's model is every cherry bomb's, and one lying a metre away turned into a snowball while it floated (drawtest)
    static readonly Dictionary<(nint Vb, uint At), (float Side, float Up)> _floatKnown = [];
    static bool _floatNear, _floatSpotOk;
    static F3 _floatSpot;                       // where the game puts it now
    static float _floatScale;                   // and how grown

    /// <summary>Where the draw that comes now stands from where the game puts the floating thing, at its full size.</summary>
    static (float Side, float Up) FloatOffset()
    {
        var d = new F3(_now[9], _now[10], _now[11]) - _floatSpot;
        return (MathF.Sqrt(d.X * d.X + d.Z * d.Z) / _floatScale, d.Y / _floatScale);
    }

    static bool SameOffset((float Side, float Up) a, (float Side, float Up) b)
    {
        float give = 4f + 0.05f * MathF.Max(MathF.Abs(a.Side) + MathF.Abs(a.Up), 0);
        return MathF.Abs(a.Side - b.Side) < give && MathF.Abs(a.Up - b.Up) < give;
    }
    // for the log, the first 3 floats of a game (12-21 17:39 the old look said "made as a snowball: never")
    static bool _floatOn, _floatLogged;
    static long _floatBegan;
    static int _floatBalls, _floatKnownBalls, _floatsTold;
    static IntPtr _floatItem;
    static readonly Dictionary<(int, uint, uint), string> _floatSeen = [];

    /// <summary>(every frame) Does the game float one of ours now? For the log; the draws are known by where they stand.</summary>
    static void TickFloating()
    {
        long now = Environment.TickCount64;
        var item = Console.SnowballItem.Floated();
        bool on = item != IntPtr.Zero;
        _floatSpotOk = on && Native.FloatWhere(item, out _floatSpot, out _floatScale) is >= 0 and < 500 && _floatScale > 0.02f;
        if (on && !_floatOn)
        {
            _floatBegan = now; _floatMain = default; _floatMainSize = 0; _floatItem = item; _floatLogged = false;
            if (_floatsTold < 3) { Native.FloatTold(out _, out _); _floatBalls = _floatKnownBalls = 0; lock (_floatSeen) _floatSeen.Clear(); }
        }
        _floatOn = on;
        if (_floatsTold >= 3 || _floatLogged || _floatBegan == 0 || (on && now - _floatBegan < 1500)) return;
        _floatLogged = true;
        _floatsTold++;
        int hits = Native.FloatTold(out float nearest, out var how);
        string seen;
        lock (_floatSeen) seen = _floatSeen.Count == 0 ? "" : " (" + string.Join(", ", _floatSeen.Values) + ")";
        string where = "";
        if (Native.FloatWhere(_floatItem, out var at) >= 0 && Console.GameApi.WorldPos(out var x, out var y, out var z))
            where = $"; the game put it {new F3(at.X - x, 0, at.Z - z).Length():0} to the side and {at.Y - y:0} up of the player";
        Win32.Log($"world: a snowball just picked up floated: {hits} draw(s) of it known by their place ({how.Put} just there, {how.Turned} turned " +
                  $"and grown the same, {how.Grown} grown the same), {_floatKnownBalls} by their model{seen}; {_floatBalls} drawn as a snowball" +
                  (hits == 0 ? $", the nearest draw {(nearest < 1e29f ? $"{nearest:0} cm" : "nowhere")} from there" : "") + where);
    }

    /// <summary>
    /// A draw of the thing the game floats, and that is a snowball: its biggest piece is drawn as a snowball, as big, and the
    /// others not at all (a stalk, a shine). False: drawn as it is (not a piece of a model that stands still, or too big).
    /// </summary>
    static bool FloatBall(IntPtr dev, int type, int baseVertex, uint min, uint num, uint tris, bool known)
    {
        var vt = *(IntPtr**)dev;
        IntPtr vb = IntPtr.Zero; uint off = 0, stride = 0;
        ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, uint*, uint*, int>)vt[GET_STREAM])(dev, 0, &vb, &off, &stride);
        Let(vb);
        if (vb == IntPtr.Zero || stride < 12 || num == 0) return false;
        uint at = (uint)(off + (baseVertex + (long)min) * stride);
        // (only a piece of it caught before, hanging off it where it did then)
        if (known && (!_floatKnown.TryGetValue((vb, at), out var hung) || !SameOffset(hung, FloatOffset()))) return false;
        if (!_floatPieces.TryGetValue((vb, at), out var p))
        {
            var layout = Layout(dev);
            bool still = !layout.Any(e => e.Usage is U_WEIGHT or U_BONES)
                         && layout.Any(e => e is { Usage: U_POSITION, Which: 0, Stream: 0, Offset: 0, Type: 2 or 3 });
            F3 lo = new(float.MaxValue), hi = new(float.MinValue);
            bool read = false;
            if (still && num <= 4096 && LiveDraw.Peek(vb, at, num * stride) is { } raw)
            {
                read = true;
                for (int i = 0; i < num; i++)
                {
                    var q = MemoryMarshal.Read<F3>(raw.AsSpan((int)(i * stride)));
                    lo = F3.Min(lo, q); hi = F3.Max(hi, q);
                }
            }
            if (!read) lo = hi = F3.Zero;
            float across = Widest(hi - lo);
            p = (lo, hi, read && across is > 0.5f and < 120 && ((lo + hi) / 2).Length() < 200);       // (a thing to pick up is small)
            if (_floatPieces.Count > 200) _floatPieces.Clear();
            _floatPieces[(vb, at)] = p;
        }
        lock (_floatSeen)
            if (_floatsTold < 3 && !_floatLogged && _floatSeen.Count < 12 && !_floatSeen.ContainsKey((type, tris, num)))
                _floatSeen[(type, tris, num)] = $"{tris} triangles/{num} points{(type == TRIANGLE_LIST ? "" : $" (kind {type})")}, " +
                                                $"{Widest(p.Hi - p.Lo):0.#} across{(p.Ok ? "" : ", left as it is")}";
        if (!p.Ok) return false;
        if (!known && _floatSpotOk && (_floatKnown.Count < 16 || _floatKnown.ContainsKey((vb, at)))) _floatKnown[(vb, at)] = FloatOffset();
        if (known) _floatKnownBalls++;
        float big = Widest(p.Hi - p.Lo);
        if (big > _floatMainSize + 0.01f) { _floatMainSize = big; _floatMain = (vb, at); }
        if (_floatMain != (vb, at)) return true;

        // as big as that piece, in its middle
        if (_ballHalf.X <= 0)
        {
            var m = _models[Snowball];
            F3 lo = new(float.MaxValue), hi = new(float.MinValue);
            for (int i = 0; i < m.Count; i++) { var q = MemoryMarshal.Read<F3>(m.Points.AsSpan(i * 32)); lo = F3.Min(lo, q); hi = F3.Max(hi, q); }
            _ballMid = (lo + hi) / 2; _ballHalf = F3.Max((hi - lo) / 2, new F3(1e-3f));
        }
        float k = big / 2 / Widest(_ballHalf);
        var mid = (p.Lo + p.Hi) / 2 - _ballMid * k;
        Span<F4> host = [new(k, 0, 0, mid.X), new(0, k, 0, mid.Y), new(0, 0, k, mid.Z)];
        bool color = ColorPass(dev, out var vs, out var ps);
        if (color) BallLight(dev, vs, ps, 2);
        if (GameLook && !_ballLookFailed)
        {
            if (!_floatLooks.TryGetValue((vb, at), out var look) && color)
            {
                look = Build(dev, _models[Snowball], host, (int)min, (int)min, (int)min, new F3(1, 0, 0), baseVertex, 1, 0, BallColor, out var why);
                if (look == IntPtr.Zero) Win32.Log("world: the floating snowball is drawn with its own shader, not the game's: " + why);
                _floatLooks[(vb, at)] = look;               // (none: not tried again)
            }
            if (look != IntPtr.Zero && DrawLook(dev, look, _models[Snowball].Tex, snow: true)) { if (color) _floatBalls++; return true; }
        }
        if (!color) return true;                            // (its shadow: none)
        var dir = _ballLightFrom;
        Axes(new ReadOnlySpan<float>(_now, 12), Math.Max(0, _reading), out var ax, out var ay, out var az, out _);
        if (Back(ax, ay, az, out var bx, out var by, out var bz)) dir = new F3(F3.Dot(dir, bx), F3.Dot(dir, by), F3.Dot(dir, bz));
        Draw(dev, _models[Snowball], host, vs, ps, _ballAmbient, _ballLight, dir.Length() > 0.05f ? F3.Normalize(dir) : F3.Up);
        _floatBalls++;
        return true;
    }

    static float Widest(F3 v) => MathF.Max(v.X, MathF.Max(v.Y, v.Z));
    static readonly bool[] _toldLight = new bool[3];
    static readonly string[] LightWhat = ["a bomb that flies", "a bomb in the hand", "the snowball just picked up, floating,"];

    /// <summary>
    /// The game's bomb, drawn as a snowball. Every level has two models for all its bombs: the one that flies (34 points, 48
    /// triangles, 9 across) and the one in the hand (96 points, 117 triangles, a ball 25 across with a fuse).
    /// </summary>
    /// <remarks>
    /// ⚠ The color says nothing: whatever is thrown flies in the grey-green of the SMOKE bomb (material Bomb_Smoke_01, 24
    /// levels looked at 2026-12-20). So only where it is tells what it is.
    /// </remarks>
    static bool Ball(IntPtr dev, int baseVertex, uint min, uint num, bool held)
    {
        var vt = *(IntPtr**)dev;
        IntPtr vb = IntPtr.Zero; uint off = 0, stride = 0;
        ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, uint*, uint*, int>)vt[GET_STREAM])(dev, 0, &vb, &off, &stride);
        Let(vb);
        if (vb == IntPtr.Zero || stride < 24) return false;
        uint at = (uint)(off + (baseVertex + (long)min) * stride);
        if (!_isBall.TryGetValue((vb, at), out bool isBall))
        {
            F3 lo = new(float.MaxValue), hi = new(float.MinValue);
            if (LiveDraw.Peek(vb, at, num * stride) is { } raw)
                for (int i = 0; i < num; i++)
                {
                    var p = MemoryMarshal.Read<F3>(raw.AsSpan((int)(i * stride)));
                    lo = F3.Min(lo, p); hi = F3.Max(hi, p);
                }
            isBall = held ? (lo - new F3(-4.8f, -11.8f, -12.5f)).Length() < 0.4f && (hi - new F3(24.7f, 13.6f, 17.5f)).Length() < 0.4f
                          : (lo - new F3(-4.6f, -4.9f, -4.4f)).Length() < 0.4f && (hi - new F3(4.6f, 5.5f, 4.4f)).Length() < 0.4f;
            if (_isBall.Count > 500) _isBall.Clear();
            _isBall[(vb, at)] = isBall;
        }
        if (!isBall) return false;
        if (!Console.SnowPile.IsSnow(new F3(_now[9], _now[10], _now[11]), held)) return false;   // a real bomb
        bool color = ColorPass(dev, out var vs, out var ps);
        // as big as in the pile. In the hand: where the bomb's round part is, only nearer, as that is bigger
        Span<F4> host = held ? [new(1, 0, 0, 8.6f), new(0, 1, 0, 0.8f), new(0, 0, 1, -0.3f)] : [new(1, 0, 0, 0), new(0, 1, 0, 0.3f), new(0, 0, 1, 0)];
        if (color) BallLight(dev, vs, ps, held ? 1 : 0);

        // drawn by the bomb's own shaders, in every pass the bomb gets (its light, the fog, its shadow)
        if (GameLook && !_ballLookFailed)
        {
            if (!_ballLooks.TryGetValue((vb, at, held), out var look) && color)
            {
                look = Build(dev, _models[Snowball], host, (int)min, (int)min, (int)min, new F3(1, 0, 0), baseVertex, 1, 0, BallColor, out var why);
                if (look == IntPtr.Zero) { _ballLookFailed = true; Win32.Log("world: the snowball is drawn with its own shader, not the game's: " + why); }
                else
                {
                    _ballLooks[(vb, at, held)] = look;
                    if (!_ballLookTold) { _ballLookTold = true; Win32.Log("world: the snowball is drawn by the game's own shaders for its bombs"); }
                }
            }
            if (look != IntPtr.Zero && DrawLook(dev, look, _models[Snowball].Tex, snow: true)) return true;
        }
        if (!color) return false;
        var dir = _ballLightFrom;
        Axes(new ReadOnlySpan<float>(_now, 12), Math.Max(0, _reading), out var ax, out var ay, out var az, out _);
        if (Back(ax, ay, az, out var bx, out var by, out var bz)) dir = new F3(F3.Dot(dir, bx), F3.Dot(dir, by), F3.Dot(dir, bz));
        Draw(dev, _models[Snowball], host, vs, ps, _ballAmbient, _ballLight, dir.Length() > 0.05f ? F3.Normalize(dir) : F3.Up);
        return true;
    }

    /// <summary>
    /// The light a snowball gets, and the puff it leaves the same (the author 12-21: "the hit fx dooesent quite line up with the
    /// lighting of the snowball between levels"). Of the game's light on a bomb (v4BonesLights, 7 x 4: [1], [3], [5] from
    /// the sides, [6] from all around): <see cref="BallSide"/> of it from the sides, <see cref="BallAround"/> of the first
    /// from all around too (snow sends light on everywhere); evened out between places, half of how much brighter or darker
    /// a place is than <see cref="EvenTo"/> (0.75 to 1.35 times: a night stays darker than a day); then `snowpile bright`.
    /// </summary>
    static void SnowLight(float* was, float* now)
    {
        float lum = Lum(was, 1) + Lum(was, 6) + 0.3f * (Lum(was, 3) + Lum(was, 5));
        float even = lum > 1e-4f ? Math.Clamp(MathF.Sqrt(EvenTo / lum), 0.75f, 1.35f) : 1.35f;
        for (int i = 0; i < 28; i++) now[i] = was[i];
        for (int c = 0; c < 3; c++)
        {
            foreach (int k in (ReadOnlySpan<int>)[1, 3, 5]) now[k * 4 + c] = was[k * 4 + c] * BallSide * even * Brightness;
            now[6 * 4 + c] = (was[6 * 4 + c] + BallAround * was[4 + c]) * even * Brightness;
        }
    }
    static float Lum(float* l, int k) => 0.30f * l[k * 4] + 0.59f * l[k * 4 + 1] + 0.11f * l[k * 4 + 2];

    /// <summary>The light on the ball, for the puff it leaves (and for its own shader).</summary>
    static void BallLight(IntPtr dev, Shader vs, Shader ps, int kind)
    {
        // its light: up to three from a side and one all around, as for everything that moves (v4BonesLights: direction,
        // color, three times, then the one all around)
        F3 amb = new(0.35f), light = new(0.45f), dir = F3.Up;
        float* raw = stackalloc float[28], snow = stackalloc float[28];
        for (int i = 0; i < 28; i++) raw[i] = 0;
        void Put(int k, F3 v) { raw[k * 4] = v.X; raw[k * 4 + 1] = v.Y; raw[k * 4 + 2] = v.Z; }
        if (vs.Bones >= 0 || ps.Bones >= 0)
        {
            F3 One(int k, bool pixelFirst)
            {
                bool pixel = pixelFirst ? ps.Bones >= 0 : vs.Bones < 0;
                return V3(Number(dev, pixel, (pixel ? ps.Bones : vs.Bones) + k));
            }
            dir = One(0, false); light = One(1, true);
            amb = One(6, true) + (One(3, true) + One(5, true)) * 0.3f;
            dir = dir.Length() > 0.05f ? F3.Normalize(dir) : F3.Up;
            foreach (int k in (ReadOnlySpan<int>)[1, 3, 5, 6]) Put(k, One(k, true));
        }
        else
        {
            if (_things.Count > 0 && _things[0].Lit) { amb = _things[0].Ambient; light = _things[0].Light; }
            Put(1, light); Put(6, amb);
        }
        // the puff (and the ball's own shader): the light the game's shaders give the ball
        SnowLight(raw, snow);
        F3 Got(int k) => new(snow[k * 4], snow[k * 4 + 1], snow[k * 4 + 2]);
        Axes(new ReadOnlySpan<float>(_now, 12), Math.Max(0, _reading), out var ax, out var ay, out var az, out _);
        _ballAmbient = (Got(6) + (Got(3) + Got(5)) * 0.3f) * BallColor; _ballLight = Got(1) * BallColor; _ballLightFrom = dir.X * ax + dir.Y * ay + dir.Z * az;
        if (!_toldLight[kind])
        {
            _toldLight[kind] = true;
            Win32.Log($"world: {LightWhat[kind]} drawn as a snowball (light {light.X:0.00} {light.Y:0.00} {light.Z:0.00}, all around {amb.X:0.00} {amb.Y:0.00} {amb.Z:0.00}" +
                      $"{(vs.Bones >= 0 || ps.Bones >= 0 ? "" : ", not the light of a thing that moves: the ground's")})");
        }
    }
}
