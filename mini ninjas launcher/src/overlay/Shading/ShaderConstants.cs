using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay.Shading;

/// <summary>
/// Overriding named shader constants at draw time, which is what every shading slider writes to.
/// </summary>
/// <remarks>
/// ⚠ EVERYTHING HERE IS KEYED BY HLSL NAME, NEVER BY REGISTER. The same register means different
/// things in different shader variants: <c>c192</c> is <c>v4BonesLights</c> in one skinned-character
/// shader and <c>m44ModelViewProj</c> in another, so writing it blind corrupts the transform and
/// stretches the geometry on the variant it does not belong to. Each shader embeds a CTAB
/// (D3DXSHADER_CONSTANTTABLE) listing its constants' original names and registers, so a name is
/// resolved per-shader from that shader's own table and a write is clamped to that constant's span.
/// <para>
/// ⚠ THE ENGINE CACHES CONSTANTS - IT DOES NOT RE-UPLOAD THEM EVERY FRAME. So merely ceasing to
/// write an override leaves OUR value in the register and the change looks permanent ("off does
/// nothing"). Originals are captured before the first write and played back for a few hundred draws
/// when a slider returns to its default.
/// </para>
/// <para>
/// ⚠ A SCALE PARAM MUST NOT COMPOUND. Scale sliders multiply what the game put in the register, and
/// the write is not undone after the draw - so a naive re-read next frame would see our own scaled
/// value and scale it again, growing exponentially. <see cref="_seen"/> remembers what was last
/// written per register: if the register still holds that, the game has not touched it and the
/// ORIGINAL base is scaled again; if it differs, the game wrote a fresh value and that becomes the
/// new base.
/// </para>
/// </remarks>
internal static unsafe class ShaderConstants
{
    // IDirect3DDevice9 vtable slots
    const int VT_DIP = 82, VT_CREATE_VS = 91, VT_SET_VS = 92, VT_SET_VSC = 94;
    const int VT_GET_VSC = 95, VT_CREATE_PS = 106, VT_SET_PS = 107, VT_SET_PSC = 109;
    const int VT_GET_PSC = 110;

    /// <summary>One override: what to write, and how.</summary>
    public sealed class Ov
    {
        public string Name = "";
        public float Value;
        public bool Scale, Rgb, WOnly, YOnly, Any, World, All4;
        public string? Requires;
    }

    static readonly Dictionary<string, Ov> _ovr = new(StringComparer.Ordinal);
    static readonly object _gate = new();

    // handle -> (name -> register, count)
    static readonly Dictionary<IntPtr, Dictionary<string, (int Reg, int Count)>> _vs = [];
    static readonly Dictionary<IntPtr, Dictionary<string, (int Reg, int Count)>> _ps = [];
    static IntPtr _curVs, _curPs;

    // scale bookkeeping: key = (isPs, register)
    static readonly Dictionary<(bool Ps, int Reg), (float[] Wrote, float[] Base)> _seen = [];

    // originals, and the replay that puts them back
    static readonly Dictionary<(bool Ps, int Reg), float[]> _orig = [];
    static readonly Dictionary<(bool Ps, int Reg), (float[] V, int Frames)> _restore = [];

    static IntPtr _origCreateVs, _origCreatePs, _origSetVs, _origSetPs, _origDip;
    static IntPtr _setVsc, _setPsc, _getVsc, _getPsc;

    public static bool Installed { get; private set; }
    public static int Writes, HitShaders, VsTables, PsTables;

    public static void Install(IntPtr device)
    {
        if (Installed || device == IntPtr.Zero) return;
        try
        {
            var vt = *(IntPtr**)device;
            _setVsc = vt[VT_SET_VSC];
            _setPsc = vt[VT_SET_PSC];
            _getVsc = vt[VT_GET_VSC];
            _getPsc = vt[VT_GET_PSC];

            // ⚠ FUNCTION DETOURS, NOT VTABLE SLOTS. d3d9 swaps the device vtable on device loss, so
            // a slot patch silently disappears - the lesson the Reset hook taught the hard way.
            _origCreateVs = Detour.Install(vt[VT_CREATE_VS],
                (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)&CreateVsDetour);
            _origCreatePs = Detour.Install(vt[VT_CREATE_PS],
                (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)&CreatePsDetour);
            _origSetVs = Detour.Install(vt[VT_SET_VS],
                (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)&SetVsDetour);
            _origSetPs = Detour.Install(vt[VT_SET_PS],
                (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)&SetPsDetour);
            // (in front of the live Inventory's, when that is there: Detour.Chain)
            _origDip = Detour.Chain(vt[VT_DIP],
                (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint, int, uint, uint, uint, uint, int>)&DipDetour);

            Installed = _origDip != IntPtr.Zero;
            Win32.Log($"shading: hooks createVS={_origCreateVs != IntPtr.Zero} createPS={_origCreatePs != IntPtr.Zero} " +
                      $"setVS={_origSetVs != IntPtr.Zero} setPS={_origSetPs != IntPtr.Zero} dip={_origDip != IntPtr.Zero}");
        }
        catch (Exception e) { Win32.Log("shading: install threw " + e.Message); }
    }

    // ── the constant table inside a compiled shader ──────────────────────────────────────────

    /// <summary>
    /// Read a shader's CTAB: every constant's HLSL name and register.
    /// </summary>
    /// <remarks>
    /// The bytecode ends with the token <c>0x0000FFFF</c>, and the comment block before it holds a
    /// <c>CTAB</c> fourcc followed by D3DXSHADER_CONSTANTTABLE. Constant records are 20 bytes:
    /// name offset at +0, register index at +6, register count at +8, all relative to the table.
    /// <para>
    /// ⚠ WALK TO THE END TOKEN RATHER THAN GUESSING A LENGTH. The caller only has a pointer, and a
    /// fixed-size read past the end of the allocation would fault; this stops at the token and
    /// checks every page before touching it.
    /// </para>
    /// </remarks>
    static Dictionary<string, (int Reg, int Count)>? ParseCtab(IntPtr func)
    {
        try
        {
            if (func == IntPtr.Zero || !Mem.Readable(func, 8)) return null;
            var u8 = (byte*)func;

            // find the end token, bounded - a shader this big does not exist
            int end = -1;
            for (int n = 1; n < 16384; n++)
            {
                if (!Mem.Readable((IntPtr)(u8 + n * 4), 4)) break;
                if (*(uint*)(u8 + n * 4) == 0x0000FFFF) { end = n * 4; break; }
            }
            if (end < 16) return null;

            int at = -1;
            for (int i = 0; i < end - 4; i++)
                if (u8[i] == 0x43 && u8[i + 1] == 0x54 && u8[i + 2] == 0x41 && u8[i + 3] == 0x42)
                { at = i + 4; break; }                     // 'CTAB'
            if (at < 0) return null;

            uint count = *(uint*)(u8 + at + 12);
            uint cinfo = *(uint*)(u8 + at + 16);
            if (count is 0 or > 512) return null;

            var outv = new Dictionary<string, (int, int)>(StringComparer.Ordinal);
            for (uint k = 0; k < count; k++)
            {
                byte* rec = u8 + at + cinfo + k * 20;
                if (!Mem.Readable((IntPtr)rec, 20)) break;
                uint nameOff = *(uint*)rec;
                int reg = *(ushort*)(rec + 6);
                int cnt = *(ushort*)(rec + 8);
                byte* nm = u8 + at + nameOff;
                if (!Mem.Readable((IntPtr)nm, 1)) continue;
                var sb = new System.Text.StringBuilder(32);
                for (int p = 0; p < 64 && Mem.Readable((IntPtr)(nm + p), 1) && nm[p] != 0; p++)
                    sb.Append((char)nm[p]);
                if (sb.Length > 0) outv[sb.ToString()] = (reg, cnt);
            }
            return outv.Count > 0 ? outv : null;
        }
        catch { return null; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int CreateVsDetour(IntPtr dev, IntPtr func, IntPtr* outShader)
    {
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)_origCreateVs)(dev, func, outShader);
        try
        {
            if (hr >= 0 && outShader != null && *outShader != IntPtr.Zero)
            {
                var t = ParseCtab(func);
                if (t is not null) lock (_gate) { _vs[*outShader] = t; VsTables = _vs.Count; }
            }
        }
        catch { }
        return hr;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int CreatePsDetour(IntPtr dev, IntPtr func, IntPtr* outShader)
    {
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)_origCreatePs)(dev, func, outShader);
        try
        {
            if (hr >= 0 && outShader != null && *outShader != IntPtr.Zero)
            {
                var t = ParseCtab(func);
                if (t is not null) lock (_gate) { _ps[*outShader] = t; PsTables = _ps.Count; }
            }
        }
        catch { }
        return hr;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int SetVsDetour(IntPtr dev, IntPtr shader)
    {
        _curVs = shader;
        return ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)_origSetVs)(dev, shader);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int SetPsDetour(IntPtr dev, IntPtr shader)
    {
        _curPs = shader;
        return ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)_origSetPs)(dev, shader);
    }

    /// <summary>
    /// Write the overrides that this draw's shaders actually declare, then let the draw happen.
    /// </summary>
    /// <remarks>
    /// ⚠ IT HAS TO BE HERE, NOT ONCE PER FRAME. A constant is only meaningful for the shader that
    /// declares it, and which shader is bound changes from draw to draw - so the write happens
    /// inside the draw of a shader whose own table carries the name, and nowhere else.
    /// </remarks>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int DipDetour(IntPtr dev, uint type, int baseVertex, uint minVertex,
                         uint numVertices, uint startIndex, uint primCount)
    {
        try { Apply(dev); } catch { }
        return ((delegate* unmanaged[Stdcall]<IntPtr, uint, int, uint, uint, uint, uint, int>)_origDip)
               (dev, type, baseVertex, minVertex, numVertices, startIndex, primCount);
    }

    static void Apply(IntPtr dev)
    {
        Replay(dev);
        if (_ovr.Count == 0) return;

        Dictionary<string, (int Reg, int Count)>? vsT = null, psT = null;
        lock (_gate)
        {
            if (_curVs != IntPtr.Zero) _vs.TryGetValue(_curVs, out vsT);
            if (_curPs != IntPtr.Zero) _ps.TryGetValue(_curPs, out psT);
        }
        if (vsT is null && psT is null) return;

        Ov[] list;
        lock (_gate) list = [.. _ovr.Values];

        foreach (var o in list)
        {
            // a param can demand that the shader also declares something else, which is how one
            // constant drives two different sliders without them fighting
            if (o.Requires is not null
                && !(vsT?.ContainsKey(o.Requires) == true || psT?.ContainsKey(o.Requires) == true))
                continue;

            if (psT is not null && psT.TryGetValue(o.Name, out var pr)) WriteOne(dev, true, pr.Reg, o);
            if (vsT is not null && vsT.TryGetValue(o.Name, out var vr)) WriteOne(dev, false, vr.Reg, o);
        }
    }

    static void WriteOne(IntPtr dev, bool ps, int reg, Ov o)
    {
        var key = (ps, reg);
        var cur = Read(dev, ps, reg);
        if (cur is null) return;

        float[] want;
        if (o.Scale)
        {
            // ⚠ FIND THE BASE BEFORE SCALING, or the value compounds every frame - see the remarks.
            float[] bas;
            if (_seen.TryGetValue(key, out var s) && Same(s.Wrote, cur)) bas = s.Base;
            else bas = cur;

            want = (float[])bas.Clone();
            if (o.Rgb) { for (int i = 0; i < 3; i++) want[i] = bas[i] * o.Value; }
            else if (o.WOnly) want[3] = bas[3] * o.Value;
            else if (o.YOnly) want[1] = bas[1] * o.Value;
            else if (o.Any) { for (int i = 0; i < 4; i++) want[i] = bas[i] * o.Value; }
            else want[0] = bas[0] * o.Value;

            _seen[key] = (want, bas);
        }
        else
        {
            want = o.All4 ? [o.Value, o.Value, o.Value, o.Value] : [o.Value, cur[1], cur[2], cur[3]];
        }

        if (!_orig.ContainsKey(key)) _orig[key] = cur;    // before the first write, for `off`
        if (Same(want, cur)) return;
        if (Write(dev, ps, reg, want)) { Writes++; HitShaders++; }
    }

    static void Replay(IntPtr dev)
    {
        if (_restore.Count == 0) return;
        var done = new List<(bool, int)>();
        foreach (var kv in _restore)
        {
            Write(dev, kv.Key.Ps, kv.Key.Reg, kv.Value.V);
            int left = kv.Value.Frames - 1;
            if (left <= 0) done.Add(kv.Key);
            else _restore[kv.Key] = (kv.Value.V, left);
        }
        foreach (var k in done) _restore.Remove(k);
    }

    static bool Same(float[] a, float[] b)
    {
        for (int i = 0; i < 4; i++) if (MathF.Abs(a[i] - b[i]) > 1e-6f) return false;
        return true;
    }

    static float[]? Read(IntPtr dev, bool ps, int reg)
    {
        try
        {
            var fn = ps ? _getPsc : _getVsc;
            if (fn == IntPtr.Zero) return null;
            var buf = stackalloc float[4];
            int hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, float*, uint, int>)fn)(dev, (uint)reg, buf, 1);
            if (hr < 0) return null;
            return [buf[0], buf[1], buf[2], buf[3]];
        }
        catch { return null; }
    }

    static bool Write(IntPtr dev, bool ps, int reg, float[] v)
    {
        try
        {
            var fn = ps ? _setPsc : _setVsc;
            if (fn == IntPtr.Zero) return false;
            fixed (float* p = v)
                return ((delegate* unmanaged[Stdcall]<IntPtr, uint, float*, uint, int>)fn)(dev, (uint)reg, p, 1) >= 0;
        }
        catch { return false; }
    }

    // ── what the panel calls ─────────────────────────────────────────────────────────────────

    public static void Set(string key, Ov o) { lock (_gate) _ovr[key] = o; }

    /// <summary>
    /// Drop an override and schedule the game's own value to be played back.
    /// </summary>
    /// <remarks>
    /// ⚠ CLEARING IS NOT ENOUGH, because the engine caches constants and would keep OUR last value
    /// forever. The original is replayed for several hundred draws so the game's own writes win
    /// again - that is the difference between "off" working and "off does nothing".
    /// </remarks>
    public static void Clear(string key)
    {
        lock (_gate)
        {
            if (!_ovr.Remove(key)) return;
            foreach (var kv in _orig) _restore[kv.Key] = (kv.Value, 600);
            _orig.Clear();
            _seen.Clear();
        }
    }

    public static void ClearAll()
    {
        lock (_gate)
        {
            _ovr.Clear();
            foreach (var kv in _orig) _restore[kv.Key] = (kv.Value, 600);
            _orig.Clear();
            _seen.Clear();
        }
    }

    public static int Count { get { lock (_gate) return _ovr.Count; } }
}
