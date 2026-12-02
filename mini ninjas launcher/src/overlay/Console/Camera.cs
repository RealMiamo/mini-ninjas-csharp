using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay.Console;

/// <summary>
/// Field of view, follow distance and the shoulder offset: <c>fov</c>, <c>pov</c>, <c>camera</c>.
/// </summary>
/// <remarks>
/// These are the first commands that need the engine's own registers rather than a plain address,
/// so they go through <see cref="CtxHook"/>.
/// <para>
/// FOV is held in radians on a config object and the engine rewrites it constantly, so one write
/// does not stick. It takes two hooks, which is what the JS console does too: one to find the live
/// field and re-assert the override, and one on <c>Camera::SetFOV</c> to overwrite the incoming
/// argument so the engine cannot put its own value back.
/// </para>
/// <para>
/// POV and the shoulder offset live on the active camera PROFILE, reached from the camera object
/// the hooked functions are called on. The profile is validated by a self-pointer
/// (<c>cam+0x540 == &amp;cam+0x4ac</c>) before anything is written - without that check these also
/// fire for cameras that are not the player's and the writes go somewhere unrelated.
/// </para>
/// <para>
/// ⚠ ENTRY-SIDE ONLY, WHICH IS WHY THIS IS LOAD-SAFE. Every hook here reads what already exists
/// and writes into it; none of them need the function's result, so nothing has to survive a level
/// change. The one place the JS console used an exit hook is noted on <see cref="FovProbe"/>.
/// </para>
/// </remarks>
internal static unsafe class Camera
{
    const uint FN_FOV_PROBE = 0x598b10;   // sets up the camera config; [ecx+0x24]+0x58 is the FOV
    const uint FN_SET_FOV = 0x4f7310;     // Camera::SetFOV(float radians)
    const uint FN_CAM_A = 0x62c710;       // two per-frame player-camera updates
    const uint FN_CAM_B = 0x62c3e0;

    const int PROF_PTR = 0x540, PROF_SELF = 0x4ac;
    const int PROF_DIST = 0x04, PROF_FOCAL_X = 0x14, PROF_FOCAL_Y = 0x18;

    // fov
    static float? _fovRad, _origFovRad;
    static float? _fovDeg;                // last applied, so `fov +5` can step from it
    static float* _fovField;

    // pov
    static float? _povDist, _povOrig;
    static bool _povRestore;

    // shoulder offset
    static float? _camX, _camY, _camZ, _camOX, _camOY, _camOZ;
    static bool _camRestore;

    public static bool Installed { get; private set; }

    public static void Install()
    {
        if (Installed) return;
        int ok = 0;
        if (CtxHook.Attach(Mem.Va(FN_FOV_PROBE), (IntPtr)(delegate* unmanaged[Cdecl]<Regs*, void>)&FovProbe)) ok++;
        if (CtxHook.Attach(Mem.Va(FN_SET_FOV), (IntPtr)(delegate* unmanaged[Cdecl]<Regs*, void>)&SetFovHook)) ok++;
        if (CtxHook.Attach(Mem.Va(FN_CAM_A), (IntPtr)(delegate* unmanaged[Cdecl]<Regs*, void>)&CamHook)) ok++;
        if (CtxHook.Attach(Mem.Va(FN_CAM_B), (IntPtr)(delegate* unmanaged[Cdecl]<Regs*, void>)&CamHook)) ok++;
        Installed = ok > 0;
        Win32.Log($"camera: {ok}/4 hooks installed");
    }

    /// <summary>
    /// Find the live FOV field and re-assert the override on it.
    /// </summary>
    /// <remarks>
    /// ⚠ READ ON THE WAY IN, NOT THE WAY OUT. The JS console hooks this function's RETURN, because
    /// by then the config pointer is certainly set up. <see cref="CtxHook"/> is entry-only, so this
    /// reads the config left by the previous call instead - the function runs every frame, so from
    /// the second frame on it is the same object. The cost is that the very first frame after a
    /// load is missed, which nobody can see; the gain is no return-address swapping.
    /// <para>
    /// The 0.1..3.0 range check is what proves the field really is an angle in radians and not a
    /// stale pointer or a half-initialised object.
    /// </para>
    /// </remarks>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void FovProbe(Regs* r)
    {
        try
        {
            var cfg = (nint)(*(uint*)((nint)r->Ecx + 0x24));
            if (cfg < 0x100000) return;
            var a = (float*)(cfg + 0x58);
            if (!Mem.Readable((IntPtr)a, 4)) return;
            float v = *a;
            if (v is <= 0.1f or >= 3.0f) return;
            _fovField = a;
            _origFovRad ??= v;
            if (_fovRad is not null) *a = _fovRad.Value;
        }
        catch { }
    }

    /// <summary>Overwrite the angle the engine is about to set with ours.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void SetFovHook(Regs* r)
    {
        if (_fovRad is null) return;
        try { CtxHook.SetArgF(r, 1, _fovRad.Value); } catch { }
    }

    /// <summary>Apply the follow distance and shoulder offset to the player camera's profile.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void CamHook(Regs* r)
    {
        bool wantPov = _povDist is not null || _povRestore;
        bool wantCam = _camX is not null || _camY is not null || _camZ is not null || _camRestore;
        if (!wantPov && !wantCam) return;
        try
        {
            var cam = (nint)r->Ecx;
            if (!Mem.Readable((IntPtr)(cam + PROF_PTR), 4)) return;
            var prof = (nint)(*(uint*)(cam + PROF_PTR));
            if (prof != cam + PROF_SELF) return;        // not the player camera
            if (!Mem.Readable((IntPtr)prof, 0x20)) return;

            if (wantPov)
            {
                var d = (float*)(prof + PROF_DIST);
                if (_povDist is not null)
                {
                    _povOrig ??= *d;                    // remember the natural distance once
                    *d = _povDist.Value;
                }
                else if (_povRestore)
                {
                    if (_povOrig is not null) *d = _povOrig.Value;
                    _povRestore = false;
                }
            }

            if (wantCam)
            {
                var fx = (float*)(prof + PROF_FOCAL_X);
                var fy = (float*)(prof + PROF_FOCAL_Y);
                var fz = (float*)(prof + PROF_DIST);    // z shares the follow distance
                if (_camX is not null) { _camOX ??= *fx; *fx = _camX.Value; }
                if (_camY is not null) { _camOY ??= *fy; *fy = _camY.Value; }
                if (_camZ is not null) { _camOZ ??= *fz; *fz = _camZ.Value; }
                if (_camRestore)
                {
                    if (_camOX is not null) *fx = _camOX.Value;
                    if (_camOY is not null) *fy = _camOY.Value;
                    if (_camOZ is not null) *fz = _camOZ.Value;
                    _camOX = _camOY = _camOZ = null;
                    _camRestore = false;
                }
            }
        }
        catch { }
    }

    // ── what the commands call ───────────────────────────────────────────────────────────────
    public static float CurFovDeg() =>
        _fovDeg ?? (_origFovRad is not null ? _origFovRad.Value * 180f / MathF.PI : 60f);

    public static void SetFovDeg(float deg)
    {
        _fovDeg = deg;
        _fovRad = deg * MathF.PI / 180f;
        if (_fovField is not null) try { *_fovField = _fovRad.Value; } catch { }
        UserSave.Set("fov", UserSave.Fixed(deg));
    }

    public static void ResetFov()
    {
        _fovRad = null; _fovDeg = null;
        if (_fovField is not null && _origFovRad is not null)
            try { *_fovField = _origFovRad.Value; } catch { }
        UserSave.Set("fov", null);
    }

    public static float CurPov() => _povDist ?? _povOrig ?? 600f;
    public static void SetPov(float n)
    {
        _povDist = n;
        UserSave.Set("pov", UserSave.Fixed(n));
    }

    public static void ResetPov()
    {
        _povDist = null; _povRestore = true;
        UserSave.Set("pov", null);
    }

    public static void SetCam(char axis, float v)
    {
        if (axis == 'x') _camX = v; else if (axis == 'y') _camY = v; else _camZ = v;
        SaveCam();
    }

    public static void ResetCam()
    {
        _camX = _camY = _camZ = null;
        _camRestore = true;
        UserSave.Set("camera", null);
    }

    static void SaveCam()
    {
        // stored as the JS console stored it: an object with whichever axes are set
        string Ax(float? v) => v is null ? "null" : UserSave.Fixed(v.Value);
        UserSave.Set("camera", $"{{ \"x\": {Ax(_camX)}, \"y\": {Ax(_camY)}, \"z\": {Ax(_camZ)} }}");
    }

    /// <summary>
    /// Re-apply what the launcher's save file holds. Called once the hooks are in.
    /// </summary>
    /// <remarks>
    /// ⚠ SET THE FIELDS, DO NOT GO THROUGH THE SETTERS. A setter writes the value straight back
    /// to the save file, which at load time is pointless churn, and for `camera` would rewrite the
    /// object three times while it was still half-read.
    /// </remarks>
    public static void LoadSaved()
    {
        var fov = UserSave.Num("fov");
        if (fov is >= 5 and <= 170)
        {
            _fovDeg = fov;
            _fovRad = fov.Value * MathF.PI / 180f;
        }

        var pov = UserSave.Num("pov");
        if (pov is >= 50 and <= 5000) _povDist = pov;

        foreach (var kv in UserSave.Object("camera"))
        {
            if (!float.TryParse(kv.Value, System.Globalization.NumberStyles.Float,
                                System.Globalization.CultureInfo.InvariantCulture, out var v)) continue;
            if (kv.Key == "x") _camX = v;
            else if (kv.Key == "y") _camY = v;
            else if (kv.Key == "z") _camZ = v;
        }

        Win32.Log($"camera: restored fov={_fovDeg?.ToString() ?? "-"} pov={_povDist?.ToString() ?? "-"} " +
                  $"cam=({_camX?.ToString() ?? "-"},{_camY?.ToString() ?? "-"},{_camZ?.ToString() ?? "-"})");
    }

    public static string FovText() => $"fov = {Math.Round(CurFovDeg() * 10) / 10}{(_fovDeg is null ? "  (default)" : "")}";
    public static string PovText() => $"pov = {Math.Round(CurPov())}{(_povDist is null ? "  (default)" : "")}";

    public static string CamText() =>
        $"camera  x={(_camX is null ? "default" : _camX.ToString())}" +
        $"  y={(_camY is null ? "default" : _camY.ToString())}" +
        $"  z={(_camZ is null ? "default" : _camZ.ToString())}";
}
