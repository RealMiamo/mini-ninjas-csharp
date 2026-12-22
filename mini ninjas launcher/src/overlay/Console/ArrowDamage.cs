using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay.Console;

/// <summary>
/// `headshot <%>` / `bodyshot <%>` -- the player's arrows do different damage to the head and body.
/// </summary>
/// <remarks>
/// The game has no head shots for normal enemies: its bone hit-zones (ZSpecialHitLocation) are placed
/// in one scene only (C07_BossChamber). So the overlay decides, at the moment of the hit.
/// <para>
/// ⚠ THE ARROW PATH, read from retail: ZFFActor::OnProjectileHit (vtable slot 396, 0x5a8660,
/// <c>ret 4</c>, arg = SHitInfo*) builds an SDamageInfo ON ITS OWN STACK at <c>entry esp - 0x38</c>
/// (sub esp,0x40 + four pushes, struct at esp+0x18), puts the damage at <c>+0x28</c>
/// (weapon->GetDamage, bow-tuning overrides for the special shots, x2 for a stealth shot), and
/// calls <c>target->OnDamageInfo(&amp;info)</c> (slot 395, 0x5ab4d0). SHitInfo: +0 the collision
/// record (two vec3s at +0xc and +0x18), +8 the weapon ref, +0xc the SHOOTER ref (0x4f8f60 resolves).
/// So the damage hook acts only when its argument IS that exact struct -- melee and every other
/// damage are never touched -- and only when the shooter is the player and the weapon is a bow.
/// </para>
/// <para>
/// HEAD OR BODY: the hit point's height above the target's ground point (ZFFActor +0x458
/// m_LastShootIntoGroundPosition) against its head height (+0x1a8 m_fHeadHeight): within
/// <see cref="_zone"/> units of the head height or above it counts as the head.
/// </para>
/// </remarks>
static unsafe class ArrowDamage
{
    const uint VT_ACTOR = 0x78adf4;
    const int SLOT_DAMAGE_INFO = 395, SLOT_PROJECTILE_HIT = 396;
    const uint FN_RESOLVE = 0x4f8f60;
    const int INFO_FROM_ENTRY = 0x38, INFO_DAMAGE = 0x28;
    const int A_GROUND = 0x458, A_HEAD = 0x1a8;
    const uint FN_DISPATCH = 0x5a87e0;        // in OnProjectileHit: esi = SHitInfo*, damage at [esp+0x40], target [esp+0x14]
    const int H_AIMED = 0x18, H_SPECIAL2 = 0x19;   // the special-shot flags (bow tuning +0x290 / +0x294)

    /// <summary>The damage, right before OnProjectileHit sends it: scale it here.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnDispatch(Regs* r)
    {
        try
        {
            // (no early return when nothing is set: `show` reports the game's own damage too)
            var esp = (IntPtr)(r->EspAtSave + 4);        // esp at the hooked instruction
            var h = (IntPtr)r->Esi;
            if ((nint)h < 0x10000 || !Mem.Readable(h, 0x1c) || !Mem.Readable(esp, 0x44)) return;
            var target = *(IntPtr*)(esp + 0x14);
            var dmgAt = esp + 0x40;
            var pl = GameApi.Player();
            if (pl == IntPtr.Zero || Resolve(*(uint*)(h + 0xc)) != pl) return;   // only the player's shots
            string weapon = NameOf(Resolve(*(uint*)(h + 8)));
            bool aimed = *(byte*)(h + H_AIMED) != 0, special2 = *(byte*)(h + H_SPECIAL2) != 0;
            float before = *(float*)dmgAt;
            if (!float.IsFinite(before)) return;
            string what;
            if (weapon.Contains("pipe", StringComparison.OrdinalIgnoreCase))
            {
                if (_dart is not null) *(float*)dmgAt = _dart.Value;            // an AMOUNT (the author), not a %
                what = "dart";
                _lastDart = before;
            }
            else if (weapon.Contains("bow", StringComparison.OrdinalIgnoreCase))
            {
                // ⚠ AIMED SHOTS ONLY (the author): a quick shot keeps the game's damage
                if (!aimed) { what = "bow, not aimed - unchanged"; }
                else
                {
                    // ⚠ THE GAME'S OWN ANSWER (the author: "I just want the head itself to register a headshot").
                    // The collision record carries the BODY PART the arrow struck: OnProjectileHit reads
                    // `movzx edx, byte [COLI+0x28]` and hands it to target->GetBoneNrFromId (slot 132,
                    // 0x524f80; -1 = no such bone), and copies [COLI+0x28] into the damage info. It is a
                    // BoneId -- the game-wide numbering in which 7 = HEAD (6 neck, 3..5 spine, 2 pelvis).
                    // No sphere, no sizing: a head shot is a hit whose part is the head.
                    var coli = *(IntPtr*)h;
                    int part = (nint)coli > 0x10000 && Mem.Readable(coli + 0x28, 1) ? *(byte*)(coli + 0x28) : -1;
                    bool isHead = part == BONE_HEAD;
                    // ⚠ THE HELMET (the author: "every samurai has a helmet; helmet shots count as body shots").
                    // A helmet hit DOES land on the samurai, but the game files it under a body part --
                    // "spine 1" nearly every time. So: anything struck ABOVE the head joint (the game's own
                    // head bone, which sits at the skull base) is the head -- nothing of the body is up
                    // there except the head and the helmet. Arm and hand parts never count: a raised arm
                    // can be up there too.
                    float above = float.NaN;
                    bool helmet = false;
                    if (!isHead && !IsLimb(part) && (nint)coli > 0x10000 && Mem.Readable(coli + 0x18, 0xc)
                        && HeadPos(target, out _, out var hy, out _))
                    {
                        above = *(float*)(coli + 0x1c) - hy;
                        helmet = above >= 0f;
                        isHead = helmet;
                    }
                    float? mul = isHead ? _head : _body;
                    if (mul is not null) *(float*)dmgAt = mul.Value;                  // an AMOUNT, not a %
                    string where = float.IsFinite(above) ? $", {above:0} {(above >= 0 ? "above" : "below")} the head joint" : "";
                    string kind = helmet ? "HEAD (helmet)" : isHead ? "HEAD" : "body";
                    what = $"{kind} shot - the game says it hit {PartName(part)} (BoneId {part}){where}";
                    _last = $"{kind} ({PartName(part)}{where})"; _lastNormal = before;
                    if (_debug)
                        DevConsole.Log($"aimed hit: {PartName(part)}{where}  -> {kind}  (damage {before:0.#} -> {*(float*)dmgAt:0.#})");
                }
            }
            else what = "";
            // the Flask of Strength (a built-in mod, native/flask.cpp): every shot of the player's does more while it works
            float strength = Native.FlaskStrength(pl);
            if (strength != 1f && float.IsFinite(*(float*)dmgAt))
            {
                *(float*)dmgAt *= strength;
                what = (what.Length == 0 ? weapon : what) + $", x{strength:0.##} (Flask of Strength)";
            }
            if (what.Length == 0) return;
            if (_dispatchLines < 40)
            {
                _dispatchLines++;
                Win32.Log($"headshot: {weapon} {what} - aimed flag {(aimed ? 1 : 0)} / second flag {(special2 ? 1 : 0)}, "
                          + $"damage {before:0.#} -> {*(float*)dmgAt:0.#}");
            }
        }
        catch { }
    }
    static int _dispatchLines;
    // ── what a HELMET hit is: a read-only look at the arrow's own impact ─────────────────────
    // ZProjectile::ShotImpact (projectile vtable slot 38; ZProjectileArrow 0x7a38fc -> 0x550ec0,
    // arg COLI*): hitObj = resolve(COLI+0x3c); builds the SHitInfo (aimed/stealth from the arrow's
    // +0x5c/+0x5d); receiver = 0x54f380(hitObj); if any, sends it the projectile-hit message (0x9c7b70)
    // -- which is OnProjectileHit on a samurai. A helmet hit never reached OnProjectileHit in game, so
    // log what the arrow struck: COLI+0x3c and COLI+0x68 (compared against each other right after),
    // with their names and classes, and the body-part byte.
    const uint FN_SHOT_IMPACT = 0x550ec0;
    const int PRJ_OWNER_IS_PLAYER = 0x30, PRJ_SNIPER = 0x5c;
    static int _impactLines;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnShotImpact(Regs* r)
    {
        try
        {
            if (_impactLines >= 40) return;
            var prj = (IntPtr)r->Ecx;
            if (!Mem.Readable(prj + PRJ_SNIPER, 2) || *(byte*)(prj + PRJ_OWNER_IS_PLAYER) == 0) return;
            var coli = *(IntPtr*)CtxHook.Arg(r, 1);
            if ((nint)coli < 0x10000 || !Mem.Readable(coli, 0x6c)) return;
            string Desc(uint rf)
            {
                var o = Resolve(rf);
                if ((nint)o < 0x10000 || !Mem.Readable(o, 4)) return $"ref 0x{rf:x} -> none";
                return $"0x{(nint)o:x} {Rtti.Name(*(uint*)o)} \"{NameOf(o)}\"";
            }
            _impactLines++;
            Win32.Log($"headshot: arrow impact (aimed {*(byte*)(prj + PRJ_SNIPER)}): struck {Desc(*(uint*)(coli + 0x3c))}; "
                      + $"COLI+0x68 {Desc(*(uint*)(coli + 0x68))}; part {PartName(*(byte*)(coli + 0x28))}");
        }
        catch { }
    }

    /// <summary>The game-wide BoneId names (ninja.pdb, BoneId::&lt;unnamed-tag&gt;).</summary>
    static readonly string[] Parts =
    [
        "nothing", "ground", "pelvis", "spine", "spine 1", "spine 2", "neck", "HEAD", "ponytail",
        "left thigh", "left calf", "left foot", "left toe", "right thigh", "right calf", "right foot", "right toe",
        "left clavicle", "left upper arm", "left forearm", "left hand", "left finger", "right clavicle",
        "right upper arm", "right forearm", "right hand", "right finger", "right finger 0-1", "right finger 0-2",
        "right finger 0-3", "right finger 0-4", "right hand attacher", "left hand attacher", "free attacher",
        "back attacher", "aim bone", "weapon ring", "camera bone",
    ];
    static string PartName(int p) => p >= 0 && p < Parts.Length ? Parts[p] : $"part {p}";

    static float _size = 30f;                 // the head hitbox radius around the head bone
    static float _offset = 0f;                // the head JOINT itself: the helmet test is "above it"

    /// <summary>Arm and hand parts (BoneId 17..32): never a helmet, even when raised above the head.</summary>
    static bool IsLimb(int p) => p is >= 17 and <= 32;
    static int _headLogs;
    const int SLOT_IK_BONE_POS = 178, BONE_HEAD = 7;
    const uint FN_IK_BONE_POS = 0x51b2f0;

    // ── `hitbox on`: draw every enemy's head hitbox ──────────────────────────────────────────
    // ⚠ THE CAMERA'S VIEW-PROJECTION, from the game's own rigid-prop WVP uploader: at 0x4b9749
    // `mov esi,[esp+0x10]; mov ecx,0x10; add esi,0x3e8; rep movsd` copies the camera object's 4x4 VP
    // (at +0x3e8), then D3DXMatrixMultiply(out, world, VP) -- row vectors, clip = [x y z 1] * VP.
    // The hook only records the camera pointer (it runs per rigid draw).
    const uint FN_VP_COPY = 0x4b9749;
    const int CAM_VP = 0x3e8;
    static volatile IntPtr _cam;
    static bool _show, _camHooked;
    static IntPtr _redActor;
    static long _redUntil;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnVpCopy(Regs* r)
    {
        try { _cam = *(IntPtr*)(r->EspAtSave + 4 + 0x10); } catch { }
    }

    public static void RunHitbox(string[] a)
    {
        var w = a.Length > 1 ? a[1].ToLowerInvariant() : "on";
        _show = w is not ("off" or "hide" or "0");
        if (_show && !_camHooked)
        {
            _camHooked = true;
            bool ok = CtxHook.Attach(Mem.Va(FN_VP_COPY), (IntPtr)(delegate* unmanaged[Cdecl]<Regs*, void>)&OnVpCopy);
            Win32.Log($"hitbox: camera view-projection watch {(ok ? "on" : "FAILED")} (0x{FN_VP_COPY:x})");
        }
        DevConsole.Log(_show ? $"hitbox ON - a ring of radius {_size:0} around every enemy's head (`headshot size` changes it); red = just headshot"
                             : "hitbox off");
    }

    static bool Project(float* vp, float x, float y, float z, out float sx, out float sy)
    {
        sx = sy = 0;
        float cx = x * vp[0] + y * vp[4] + z * vp[8] + vp[12];
        float cy = x * vp[1] + y * vp[5] + z * vp[9] + vp[13];
        float cw = x * vp[3] + y * vp[7] + z * vp[11] + vp[15];
        if (!(cw > 0.01f) || !float.IsFinite(cx) || !float.IsFinite(cy)) return false;
        float w = Renderer.Width, h = Renderer.Height;
        sx = (cx / cw * 0.5f + 0.5f) * w;
        sy = (0.5f - cy / cw * 0.5f) * h;
        return sx > -200 && sx < w + 200 && sy > -200 && sy < h + 200;
    }

    /// <summary>Per presented frame: the head hitbox of every live enemy, as a ring.</summary>
    public static void DrawHitboxes()
    {
        if (!_show) return;
        long now = Environment.TickCount64;
        var cam = _cam;
        var actors = SeenActors();
        int heads = 0, onScreen = 0;
        bool camOk = (nint)cam > 0x10000 && Mem.Readable(cam + CAM_VP, 64);
        if (now >= _hbStatusAt)
        {
            _hbStatusAt = now + 5000;
            Win32.Log($"hitbox: camera 0x{(nint)cam:x} ({(camOk ? "ok" : "not seen yet")}), {actors.Length} live enemies, "
                      + $"last frame {_hbHeads} head bone(s), {_hbOnScreen} on screen");
        }
        if (!camOk) return;
        var vp = stackalloc float[16];
        for (int i = 0; i < 16; i++) vp[i] = *(float*)(cam + CAM_VP + i * 4);
        foreach (var actor in actors)
        {
            if (!HeadPos(actor, out var hx, out var hy, out var hz)) continue;
            heads++;
            if (!Project(vp, hx, hy, hz, out var cx, out var cy)) continue;
            onScreen++;
            if (!Project(vp, hx, hy + _size, hz, out var ux, out var uy)) continue;
            float rpx = MathF.Max(3f, MathF.Sqrt((ux - cx) * (ux - cx) + (uy - cy) * (uy - cy)));
            if (rpx > 400f) continue;                          // right in the camera: skip
            uint col = actor == _redActor && now < _redUntil ? 0xFFFF3030 : 0xFFFFE040;
            int dots = Math.Clamp((int)(rpx * 0.6f), 10, 36);
            for (int k = 0; k < dots; k++)
            {
                double t = k * 2 * Math.PI / dots;
                int px = (int)(cx + Math.Cos(t) * rpx) - 4, py = (int)(cy + Math.Sin(t) * rpx) - 9;
                Renderer.DrawLine(".", px, py, col);
            }
            Renderer.DrawLine("+", (int)cx - 4, (int)cy - 9, col);
        }
        _hbHeads = heads; _hbOnScreen = onScreen;
    }
    static long _hbStatusAt;
    static int _hbHeads, _hbOnScreen;

    // ⚠ THE ENEMY LIST: MpBodies' level-build list is EMPTY in a normal game ("0 live enemies" in
    // the log -- it only collects for the multiplayer actor path). Every enemy body steps through
    // slot 160 each frame (P2Body's hook), so an actor seen there in the last half second is alive.
    static readonly Dictionary<IntPtr, long> _seen = [];
    static readonly object _seenGate = new();

    public static void SeeActor(IntPtr actor)
    {
        if (!_show) return;
        lock (_seenGate) _seen[actor] = Environment.TickCount64;
    }

    static IntPtr[] SeenActors()
    {
        long now = Environment.TickCount64;
        lock (_seenGate)
        {
            foreach (var k in _seen.Where(kv => now - kv.Value > 500).Select(kv => kv.Key).ToList()) _seen.Remove(k);
            return [.. _seen.Keys];
        }
    }

    /// <summary>The target's head bone in the world, through its own GetIKBonePos -- checked first.</summary>
    static bool HeadPos(IntPtr actor, out float x, out float y, out float z)
    {
        x = y = z = float.NaN;
        try
        {
            if ((nint)actor < 0x10000 || !Mem.Readable(actor, 4)) return false;
            var fn = *(uint*)((IntPtr)(*(uint*)actor) + SLOT_IK_BONE_POS * 4);
            if (fn != FN_IK_BONE_POS) return false;             // not the function read; do not call it
            var v = stackalloc float[4];
            ((delegate* unmanaged[Thiscall]<IntPtr, int, float*, void>)(IntPtr)fn)(actor, BONE_HEAD, v);
            if (!float.IsFinite(v[0]) || !float.IsFinite(v[1]) || !float.IsFinite(v[2])) return false;

            // ⚠ THE BONE IS IN THE CHARACTER'S LOCAL SPACE: in game every aimed hit measured ~24000
            // from it -- the distance to the world origin. A skinned body's object-to-world lives on
            // its render entry; transform by it. Which multiplication order is right is decided per
            // actor by plausibility: the one that puts the head about head-height above the actor's
            // own ground point (+0x458).
            var m = stackalloc float[9];
            var p = stackalloc float[3];
            var geom = (IntPtr)(*(uint*)(actor + 4));
            if (!Mp.P2Body.EntryTransform(geom, m, p)) return false;
            float rx = v[0] * m[0] + v[1] * m[3] + v[2] * m[6] + p[0];      // row vector: v*M + p
            float ry = v[0] * m[1] + v[1] * m[4] + v[2] * m[7] + p[1];
            float rz = v[0] * m[2] + v[1] * m[5] + v[2] * m[8] + p[2];
            float cx = m[0] * v[0] + m[1] * v[1] + m[2] * v[2] + p[0];      // column vector: M*v + p
            float cy = m[3] * v[0] + m[4] * v[1] + m[5] * v[2] + p[1];
            float cz = m[6] * v[0] + m[7] * v[1] + m[8] * v[2] + p[2];
            float g = Ground(actor), hh = Head(actor);
            float wantY = float.IsFinite(g) && float.IsFinite(hh) ? g + hh : p[1] + hh;
            bool row = MathF.Abs(ry - wantY) <= MathF.Abs(cy - wantY);
            x = row ? rx : cx; y = row ? ry : cy; z = row ? rz : cz;
            // ⚠ THE HEAD BONE SITS WHERE THE HEAD MEETS THE NECK (the author: "part of the neck counts as a
            // headshot"), so the hitbox centre is lifted to the middle of the head
            y += _offset;
            if (_headLogs < 6)
            {
                _headLogs++;
                Win32.Log($"headshot: head bone local ({v[0]:0.0},{v[1]:0.0},{v[2]:0.0}) entry pos ({p[0]:0},{p[1]:0},{p[2]:0}) "
                          + $"-> world {(row ? "row" : "column")} ({x:0},{y:0},{z:0}); ground {g:0} + head height {hh:0} = {wantY:0}");
            }
            return true;
        }
        catch { return false; }
    }
    static readonly bool DiagOnly = true;

    static float? _head, _body;          // multipliers; null = leave the game's damage
    static float _zone = 55f;              // PERCENT of the target's head height at which the head starts
    static bool _debug;
    static bool _installed, _tried;

    // the projectile hit in progress (same thread, nested call)
    static IntPtr _expectInfo, _target;
    static float _hitY, _hitY2;
    static bool _fromPlayerBow, _fromPlayer, _fromPlayerDart;
    static float? _dart;                 // Suzume's darts, a multiplier; null = the game's damage
    static string _weapon = "";
    static int _logged, _diagLines;
    static IntPtr _watchTarget;
    static long _watchUntil;

    /// <summary>A Flask of Strength works: the player's shots are made more here too (the scaling point is this one's).</summary>
    public static void ForFlasks()
    {
        bool ok = Install();
        Win32.Log(ok ? "flask: the player's shots do more too while a Flask of Strength works" : "flask: the shots' damage could not be hooked: only blows do more");
    }

    static bool Install()
    {
        if (_installed) return true;
        if (_tried) return false;
        _tried = true;
        var vt = Mem.Va(VT_ACTOR);
        var hit = (IntPtr)(*(uint*)(vt + SLOT_PROJECTILE_HIT * 4));
        var dmg = (IntPtr)(*(uint*)(vt + SLOT_DAMAGE_INFO * 4));
        bool a = CtxHook.Attach(hit, (IntPtr)(delegate* unmanaged[Cdecl]<Regs*, void>)&OnProjectileHit);
        // ⚠ NOT HOOKED HERE ANY MORE: Mp.EnemyHp owns OnDamageInfo (it captures a real hit to replay
        // the other player's damage with its hit reaction), and two CtxHooks on one entry are not
        // safe. This one was diagnostic only (DiagOnly) -- the scaling is at the dispatch point.
        bool b = false;
        // ⚠ THE SCALING POINT: inside OnProjectileHit, the instruction before it dispatches the damage
        // (0x5a87e0: 8b 16 8b 42 28, a branch target itself). Matching OnDamageInfo's argument to
        // the struct never once succeeded in game, so the damage is scaled where it is built.
        bool c = CtxHook.Attach(Mem.Va(FN_DISPATCH), (IntPtr)(delegate* unmanaged[Cdecl]<Regs*, void>)&OnDispatch);
        CtxHook.Attach(Mem.Va(FN_SHOT_IMPACT), (IntPtr)(delegate* unmanaged[Cdecl]<Regs*, void>)&OnShotImpact);
        _installed = a && c;
        Win32.Log($"headshot: hooks OnProjectileHit 0x{(nint)hit:x} {a}, dispatch 0x{FN_DISPATCH:x} {c}, OnDamageInfo 0x{(nint)dmg:x} {b} (diagnostic only)");
        return _installed;
    }

    static IntPtr Resolve(uint r) =>
        r == 0 ? IntPtr.Zero : ((delegate* unmanaged[Cdecl]<uint, IntPtr>)Mem.Va(FN_RESOLVE))(r);

    static string NameOf(IntPtr obj)
    {
        try
        {
            if ((nint)obj < 0x10000 || !Mem.Readable(obj + 4, 4)) return "";
            var g = *(IntPtr*)(obj + 4);
            if ((nint)g < 0x10000 || !Mem.Readable(g + 0x6c, 4)) return "";
            var np = *(IntPtr*)(g + 0x6c);
            if ((nint)np < 0x10000 || !Mem.Readable(np, 1)) return "";
            return Marshal.PtrToStringAnsi(np) ?? "";
        }
        catch { return ""; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnProjectileHit(Regs* r)
    {
        try
        {
            _expectInfo = IntPtr.Zero;
            if (_head is null && _body is null && _dart is null && _logged >= 40) return;
            var entry = (IntPtr)(CtxHook.Arg(r, 0));            // where the return address sits
            var h = *(IntPtr*)CtxHook.Arg(r, 1);
            if ((nint)h < 0x10000 || !Mem.Readable(h, 0x1c)) return;
            _target = (IntPtr)r->Ecx;
            var shooter = Resolve(*(uint*)(h + 0xc));
            var weapon = Resolve(*(uint*)(h + 8));
            _weapon = NameOf(weapon);
            var pl = GameApi.Player();
            _fromPlayer = pl != IntPtr.Zero && shooter == pl;
            _fromPlayerBow = _fromPlayer && _weapon.Contains("bow", StringComparison.OrdinalIgnoreCase);
            // Suzume's jump-shot darts: her blowpipe (Blowpipe_Ninja_01, eNinjaBlowPipe 26)
            _fromPlayerDart = _fromPlayer && _weapon.Contains("pipe", StringComparison.OrdinalIgnoreCase);
            var coli = *(IntPtr*)h;
            _hitY = _hitY2 = float.NaN;
            if ((nint)coli > 0x10000 && Mem.Readable(coli + 0xc, 0x18))
            {
                _hitY = *(float*)(coli + 0x10);                  // y of the vec3 at +0xc
                _hitY2 = *(float*)(coli + 0x1c);                 // y of the vec3 at +0x18
            }
            _expectInfo = entry - INFO_FROM_ENTRY;
            if (_fromPlayer) { _watchTarget = _target; _watchUntil = Environment.TickCount64 + 2000; }
            if (_logged < 40)
            {
                _logged++;
                uint early = Mem.Readable(_target + 0x744, 4) ? *(uint*)(_target + 0x744) : 0xffffffff;
                Win32.Log($"headshot: projectile hit on 0x{(nint)_target:x} by 0x{(nint)shooter:x} (player 0x{(nint)pl:x}) "
                          + $"weapon \"{_weapon}\" hitY {_hitY:0.0}/{_hitY2:0.0} ground {Ground(_target):0.0} head {Head(_target):0.0} "
                          + $"[target+0x744]={early} (non-zero = returns at once) h+0x14={*(float*)(h + 0x14):0.###} "
                          + $"expect info 0x{(nint)_expectInfo:x}");
            }
        }
        catch { _expectInfo = IntPtr.Zero; }
    }

    static float Ground(IntPtr a) => Mem.Readable(a + A_GROUND, 12) ? *(float*)(a + A_GROUND + 4) : float.NaN;
    static float Head(IntPtr a) => Mem.Readable(a + A_HEAD, 4) ? *(float*)(a + A_HEAD) : float.NaN;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnDamageInfo(Regs* r)
    {
        try
        {
            var info = *(IntPtr*)CtxHook.Arg(r, 1);
            // ⚠ DIAGNOSTIC: no dart/arrow damage ever matched the struct OnProjectileHit builds. Log
            // every OnDamageInfo on a target the player's projectile just hit: WHO calls it (return
            // address) and the damage, so the scaling can go where the damage really arrives.
            if ((IntPtr)r->Ecx == _watchTarget && Environment.TickCount64 < _watchUntil && _diagLines < 40)
            {
                _diagLines++;
                uint ret = *(uint*)CtxHook.Arg(r, 0);
                string dm = Mem.Readable(info, 0x38) ? $"+0x28 {*(float*)(info + 0x28):0.###} +0x24 {*(float*)(info + 0x24):0.###} +0x2c {*(float*)(info + 0x2c):0.###}" : "unreadable";
                Win32.Log($"headshot: OnDamageInfo on 0x{(nint)r->Ecx:x} from 0x{ret:x}, info 0x{(nint)info:x} "
                          + $"(expected 0x{(nint)_expectInfo:x}) {dm}");
            }
            // ⚠ DIAGNOSTIC ONLY NOW: the scaling happens at the dispatch point (OnDispatch), and doing
            // it here as well would scale a matched hit twice.
            if (DiagOnly) return;
            if (_expectInfo == IntPtr.Zero) return;
            if (info != _expectInfo || (IntPtr)r->Ecx != _target) return;     // not that arrow's damage
            _expectInfo = IntPtr.Zero;
            if (_fromPlayerDart)
            {
                float d0 = *(float*)(info + INFO_DAMAGE);
                if (_dart is not null && float.IsFinite(d0)) *(float*)(info + INFO_DAMAGE) = _dart.Value;
                if (_logged < 30)
                {
                    _logged++;
                    Win32.Log($"dartdamage: dart hit, damage {d0:0.#} -> {*(float*)(info + INFO_DAMAGE):0.#}");
                }
                _lastDart = d0;
                return;
            }
            if (!_fromPlayerBow) return;
            float ground = Ground(_target), head = Head(_target);
            // the hit point: whichever vec3 of the collision record sits on the body's height range
            float rise = float.NaN;
            foreach (var y in (float[])[_hitY, _hitY2])
            {
                float d = y - ground;
                if (float.IsFinite(d) && d > -20f && d < head + 120f) { rise = d; break; }
            }
            bool isHead = float.IsFinite(rise) && float.IsFinite(head) && rise >= head - _zone;
            float? mul = isHead ? _head : _body;
            float before = *(float*)(info + INFO_DAMAGE);
            if (mul is not null && float.IsFinite(before)) *(float*)(info + INFO_DAMAGE) = mul.Value;
            if (_logged < 30)
            {
                _logged++;
                Win32.Log($"headshot: {(isHead ? "HEAD" : "body")} shot - hit {rise:0.0} above the feet, head at {head:0.0} "
                          + $"(zone {_zone}), damage {before:0.#} -> {*(float*)(info + INFO_DAMAGE):0.#}");
            }
            _last = isHead ? "head" : "body";
            _lastRise = rise; _lastHead = head;
        }
        catch { }
    }

    static string _last = "";
    static float _lastRise, _lastHead;

    public static void Run(string[] a, bool headCmd)
    {
        var w = a.Length > 1 ? a[1].Trim().TrimEnd('%').ToLowerInvariant() : "show";
        if (w is "show")
        {
            Install();
            DevConsole.Log($"headshot {Amt(_head)}, bodyshot {Amt(_body)} - a head shot is when the game says the arrow hit the HEAD"
                           + (float.IsFinite(_lastNormal) ? $"   (the game's own damage for your last aimed hit: {_lastNormal:0.#})" : "")
                           + (_last.Length > 0 ? $"   (last aimed hit: {_last})" : ""));
            DevConsole.Log("  for the player's AIMED arrows only (Shun's bow); quick shots keep the game's damage. `headshot 300` = 3x to the head.");
            return;
        }
        if (headCmd && w is "debug")
        {
            _debug = !(a.Length > 2 && a[2].ToLowerInvariant() is "off" or "0");
            if (_debug) Install();
            DevConsole.Log(_debug ? "headshot debug ON - every aimed hit is printed here with its height; `headshot debug off` stops it"
                                  : "headshot debug off");
            return;
        }
        if (w is "reset" or "off" or "default")
        {
            if (headCmd) _head = null; else _body = null;
            DevConsole.Log($"{(headCmd ? "headshot" : "bodyshot")} damage back to normal");
            return;
        }
        if (!float.TryParse(w, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var pct)
            || pct < 0 || pct > 10000)
        { DevConsole.Log($"usage: {(headCmd ? "headshot" : "bodyshot")} <damage> (an aimed arrow normally does 50) | reset | show" + (headCmd ? " | zone <%> | debug" : "")); return; }
        if (!Install()) { DevConsole.Log("headshot: could not hook the arrow damage (see the log)"); return; }
        if (headCmd) _head = pct; else _body = pct;
        DevConsole.Log($"{(headCmd ? "headshot" : "bodyshot")} = {pct:0.#} damage for your aimed arrows");
    }

    static string Amt(float? v) => v is null ? "the game's damage" : $"{v.Value:0.#} damage";

    static float _lastDart = float.NaN, _lastNormal = float.NaN;

    /// <summary>`dartdamage <%>` -- Suzume's darts (her blowpipe), through the same projectile path.</summary>
    public static void RunDart(string[] a)
    {
        var w = a.Length > 1 ? a[1].Trim().TrimEnd('%').ToLowerInvariant() : "show";
        if (w is "show")
        {
            // ⚠ WATCH EVEN WITH NOTHING SET (the author): `show` must tell the game's own dart damage
            Install();
            // ⚠ A NUMBER EVEN WHEN NOTHING IS SET AND NO DART FLEW YET (the author 12-21): the blowpipe is asked
            string own = GameDart() ?? (float.IsFinite(_lastDart) ? $"{_lastDart:0.#}" : "");
            if (_dart is not null)
                DevConsole.Log($"dartdamage = {_dart.Value:0.#} damage for Suzume's darts" + (own.Length > 0 ? $"   (the game's own: {own})" : ""));
            else if (own.Length > 0)
                DevConsole.Log($"dartdamage = {own} damage for Suzume's darts (the game's own)");
            else
                DevConsole.Log("dartdamage = the game's own damage (Suzume's blowpipe is not in this level, so it can't be asked;"
                               + " shoot a dart and run `dartdamage show` again)");
            return;
        }
        if (w is "reset" or "off" or "default") { _dart = null; DevConsole.Log("dart damage back to normal"); return; }
        if (!float.TryParse(w, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var pct)
            || pct < 0 || pct > 10000)
        { DevConsole.Log("usage: dartdamage <damage> | reset | show   (`dartdamage show` tells the game's own dart damage)"); return; }
        if (!Install()) { DevConsole.Log("dartdamage: could not hook the projectile damage (see the log)"); return; }
        _dart = pct;
        DevConsole.Log($"dartdamage = {pct:0.#} damage for Suzume's darts");
    }

    /// <summary>
    /// The game's own dart damage, asked of the level's blowpipe the way OnProjectileHit asks it, or null.
    /// </summary>
    /// <remarks>
    /// OnProjectileHit 0x5a8660: template = weapon-&gt;vt[0x228](); damage = template-&gt;vt[0x210](weapon, how far)
    /// (ZItemTemplateWeapon::CalcDamage, 0x51e660 in ZFFItemTemplateWeapon): the ammo's near damage up to the near
    /// range, its far damage past the far range, in between a blend; times the weapon's damage multiplier (+0xd0).
    /// Only reads. Darts get nothing else (the aimed/stealth changes after it are for the bow).
    /// </remarks>
    static string? GameDart()
    {
        try
        {
            var item = Level("Blowpipe_Ninja_01");
            if ((nint)item < 0x10000 || !Mem.Readable(item, 4) || Rtti.Name(*(uint*)item) != "ZFFItemWeapon") return null;
            var vt = *(IntPtr*)item;
            if (!Mem.Readable(vt + 0x228, 4)) return null;
            var tpl = ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr>)(*(IntPtr*)(vt + 0x228)))(item);
            if ((nint)tpl < 0x10000 || !Mem.Readable(tpl, 4) || !Rtti.Name(*(uint*)tpl).Contains("TemplateWeapon")) return null;
            var tvt = *(IntPtr*)tpl;
            if (!Mem.Readable(tvt + 0x210, 4)) return null;
            var calc = (delegate* unmanaged[Thiscall]<IntPtr, IntPtr, float, float>)(*(IntPtr*)(tvt + 0x210));
            float near = calc(tpl, item, 0f), far = calc(tpl, item, 1e9f);
            if (!float.IsFinite(near) || !float.IsFinite(far)) return null;
            return Math.Abs(near - far) < 0.05f ? $"{near:0.#}" : $"{near:0.#} up close, {far:0.#} far away";
        }
        catch { return null; }
    }

    static IntPtr _nameMem;
    static string _nameFor = "";

    /// <summary>A level object by name (0x422dc0 -> ref, 0x4f8f60 -> object), or zero. As Mp/RemoteFx.FindByName.</summary>
    static IntPtr Level(string name)
    {
        var gm = (IntPtr)(*(uint*)Mem.Va(0x863810));
        if ((nint)gm < 0x10000 || !Mem.Readable(gm + 0xa8, 4)) return IntPtr.Zero;
        var w = (IntPtr)(*(uint*)(gm + 0xa8));
        if ((nint)w < 0x10000 || !Mem.Readable(w + 0x1180, 4)) return IntPtr.Zero;
        if (_nameFor != name) { _nameMem = Mem.AllocAnsi(name); _nameFor = name; }
        uint refv = 0;
        ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, uint*, IntPtr>)Mem.Va(0x422dc0))(w + 0x1180, _nameMem, &refv);
        return refv == 0 ? IntPtr.Zero : Resolve(refv);
    }

    public static void Reset() { _head = null; _body = null; _zone = 55f; _size = 30f; _offset = 0f; }
    public static void ResetDart() { _dart = null; }
}
