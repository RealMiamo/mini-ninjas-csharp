using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay.Mp;

/// <summary>
/// Puts a FOLLOWED samurai (one another copy runs) where its authority copy has it -- from INSIDE
/// the engine's own move, not over it.
/// </summary>
/// <remarks>
/// ⚠ WHY (the author 2026-12-08: "right now they teleport around"). While a samurai walks, its position
/// belongs to its PATHFINDER (PF4::ZPathFollowerImp at actor +0x4fc): every frame
/// ZActor::UpdatePosition (slot 376, 0x518320) asks the pathfinder where it is now (its vt+0x44)
/// and writes that through ZActor::SetRootTMParent (slot 317, 0x516850). Our placing from the
/// player's step was simply written over each frame, so the samurai was drawn at two places by
/// turns, and the "learned placing offset" ran away to its 300-unit cap chasing the difference
/// (23:21: 253.9, -277.2, 189.2, -233.6 -- a samurai standing still learned 0).
/// <para>
/// So slot 317 of the samurai's vtable (ZFFActor, 0x78adf4) is pointed at a stub: for an actor in
/// this table it swaps the two pointer arguments -- (const float* rot3x3, const float* pos), pushed
/// by all 30 virtual call sites in the exe -- for ours, keeps what the engine asked for (its
/// pathfinder's spot, to measure drift), then runs the real function. The engine's own update moves
/// it, in the engine's own phase, to our spot; its walk keeps running, so the walk/run cycle plays.
/// An inline hook is not possible: 0x516850 opens with a relative CALL that Detour will not move.
/// </para>
/// <para>
/// ⚠ GAME THREAD ONLY: the table is written by SamuraiOrders.PlaceFrame (the player's step) and
/// read by the stub (each samurai's step), both on the game's thread. A level change or scene
/// teardown CLEARS it before the actors go -- a stale actor pointer reused by a new actor would
/// otherwise be moved to an old spot.
/// </para>
/// </remarks>
internal static unsafe class SamuraiPlace
{
    public const uint VT_ZFFACTOR = 0x78adf4, FN_SET_ROOT_TM = 0x516850;
    const int SLOT_SET_ROOT_TM = 317;
    const int MAX = 64, STRIDE = 96;
    // one entry: actor, on, our 3x3 + position, hits, the engine's own wish + its count
    const int O_ACTOR = 0, O_ON = 4, O_MAT = 8, O_POS = 44, O_HITS = 56, O_ENG = 60, O_ENG_N = 72;

    static byte* _t;
    static int _n;
    static IntPtr _stub;
    static bool _installed;
    static readonly HashSet<nint> _patched = [], _refused = [];
    static int _logs;

    public static bool Ready => _stub != IntPtr.Zero && _t != null;

    public static void Install()
    {
        if (_installed) return;
        _installed = true;
        try
        {
            _t = (byte*)Mem.Alloc(MAX * STRIDE);
            if (_t == null) { Win32.Log("samurai place: no memory for the table"); return; }
            _stub = BuildStub(Mem.Va(FN_SET_ROOT_TM));
            if (_stub == IntPtr.Zero) { Win32.Log("samurai place: could not build the stub"); return; }
            bool ok = PatchVtable(Mem.Va(VT_ZFFACTOR));
            Win32.Log(ok ? "samurai place: ZFFActor slot 317 (SetRootTMParent) goes through our stub -- followed samurai are placed inside their own update"
                         : "samurai place: could NOT take ZFFActor slot 317 -- followed samurai fall back to placing from outside");
            InstallPushGate();
        }
        catch (Exception e) { Win32.Log("samurai place: " + e.Message); }
    }

    /// <summary>pushfd; pushad; push esp; call cb; add esp,4; popad; popfd; jmp original.</summary>
    static IntPtr BuildStub(IntPtr original)
    {
        var stub = Mem.Alloc(64);
        if (stub == IntPtr.Zero) return IntPtr.Zero;
        var p = (byte*)stub;
        int i = 0;
        p[i++] = 0x9c;
        p[i++] = 0x60;
        p[i++] = 0x54;
        p[i++] = 0xb8;
        *(uint*)(p + i) = (uint)(nint)(delegate* unmanaged[Cdecl]<Regs*, void>)&OnSetRootTm; i += 4;
        p[i++] = 0xff; p[i++] = 0xd0;
        p[i++] = 0x83; p[i++] = 0xc4; p[i++] = 0x04;
        p[i++] = 0x61;
        p[i++] = 0x9d;
        p[i++] = 0xe9;
        *(int*)(p + i) = (int)((nint)original - ((nint)stub + i + 4)); i += 4;
        return Mem.MakeExecutable(stub, i) ? stub : IntPtr.Zero;
    }

    /// <summary>Point slot 317 of this vtable at the stub, if it holds the ZActor function we read.</summary>
    static bool PatchVtable(IntPtr vt)
    {
        if (_patched.Contains(vt)) return true;
        if (_refused.Contains(vt)) return false;
        var slot = (IntPtr*)(vt + SLOT_SET_ROOT_TM * 4);
        if (!Mem.Readable((IntPtr)slot, 4)) { _refused.Add(vt); return false; }
        if (*slot == _stub) { _patched.Add(vt); return true; }
        if (*slot != Mem.Va(FN_SET_ROOT_TM))
        {
            _refused.Add(vt);
            Win32.Log($"samurai place: vtable 0x{(nint)vt:x} slot 317 is 0x{(nint)(*slot):x}, not SetRootTMParent -- left alone");
            return false;
        }
        if (!Mem.WritePtr(slot, _stub)) { _refused.Add(vt); return false; }
        _patched.Add(vt);
        return true;
    }

    /// <summary>Does this actor's SetRootTMParent go through the stub (patching its vtable if it can)?</summary>
    public static bool Covers(IntPtr a)
    {
        if (!Ready || !Mem.Readable(a, 4)) return false;
        var vt = *(IntPtr*)a;
        if (_patched.Contains(vt)) return true;
        bool ok = PatchVtable(vt);
        if (ok && _logs++ < 5) Win32.Log($"samurai place: also took slot 317 of vtable 0x{(nint)vt:x} ({Rtti.Name((uint)(nint)vt)})");
        return ok;
    }

    // ── the stub's side ──────────────────────────────────────────────────────────────────────

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnSetRootTm(Regs* r)
    {
        var t = _t;
        int n = _n;
        if (t == null || n <= 0) return;
        uint a = r->Ecx;
        for (int i = 0; i < n; i++)
        {
            byte* e = t + i * STRIDE;
            if (*(uint*)(e + O_ACTOR) != a) continue;
            if (*(int*)(e + O_ON) == 0) return;
            var mat = (IntPtr*)CtxHook.Arg(r, 1);
            var pos = (IntPtr*)CtxHook.Arg(r, 2);
            var eng = (float*)*pos;
            if ((nint)eng > 0x10000)
            {
                var keep = (float*)(e + O_ENG);
                keep[0] = eng[0]; keep[1] = eng[1]; keep[2] = eng[2];
                (*(int*)(e + O_ENG_N))++;
            }
            *mat = (IntPtr)(e + O_MAT);
            *pos = (IntPtr)(e + O_POS);
            (*(int*)(e + O_HITS))++;
            return;
        }
    }

    // ── a samurai SHOWN here cannot be shoved here ───────────────────────────────────────────────

    public const uint FN_PUSH_ACTOR = 0x5a8f60;
    static int _pushRefused;
    /// <summary>How many shoves of a samurai in the table were refused (for the log).</summary>
    public static int PushRefused => _pushRefused;

    /// <summary>
    /// ZFFActor::PushActor (0x5a8f60) refuses to move a samurai in the table: a player walking into it
    /// is stopped where it is DRAWN, as by a samurai that cannot be pushed.
    /// </summary>
    /// <remarks>
    /// ⚠ WHY (the author 2026-12-09: "now the samurais dont have any collition"). A player walking into a
    /// samurai (ZFFPlayer::CheckPlayerActorCollision, slot 367, 0x5d7910) SHOVES a pushable one --
    /// PushActor moves its pathfinder (navmesh step, then SetActorWorldPosition) and returns how far --
    /// and is held back only by the part of the overlap the shove did not take. Here every shove
    /// "worked": its pathfinder moved, but the samurai is drawn where its authority has it (the slot 317
    /// stub), so nothing moved and the player walked straight through it. Refused, the shove gives 0
    /// and the whole overlap stops the player -- at the drawn samurai, since the test measures the
    /// drawn root (actor +4 -> 0x42f090 / 0x4f94d0). The copy that RUNS it still shoves it the game's
    /// way, and every other copy is shown that.
    /// <para>
    /// Inline hook, built with the trampoline first (Detour.Prepare / Commit): pushfd; pushad; push esp;
    /// call OnPush; add esp,4; test eax,eax; jnz refuse; popad; popfd; jmp trampoline.
    /// refuse: popad; popfd; fldz; ret 0xc -- PushActor's own "not pushed" exit (thiscall, 3 stack args).
    /// </para>
    /// </remarks>
    static void InstallPushGate()
    {
        try
        {
            var target = Mem.Va(FN_PUSH_ACTOR);
            var b = (byte*)target;
            // sub esp,0x44 / push esi / mov esi,ecx: the prologue read in Ghidra, or we stay out
            if (!Mem.Readable(target, 6) || b[0] != 0x83 || b[1] != 0xEC || b[2] != 0x44 || b[3] != 0x56 || b[4] != 0x8B || b[5] != 0xF1)
            {
                Win32.Log("samurai place: PushActor does not start the way we read it -- left alone (a samurai shown here can be walked through)");
                return;
            }
            var tramp = Detour.Prepare(target, out var pending);
            if (tramp == IntPtr.Zero) { Win32.Log("samurai place: could not hook PushActor"); return; }
            var stub = Mem.Alloc(64);
            if (stub == IntPtr.Zero) return;
            var p = (byte*)stub;
            int i = 0;
            p[i++] = 0x9c;                                   // pushfd
            p[i++] = 0x60;                                   // pushad
            p[i++] = 0x54;                                   // push esp
            p[i++] = 0xb8;                                   // mov eax, OnPush
            *(uint*)(p + i) = (uint)(nint)(delegate* unmanaged[Cdecl]<Regs*, int>)&OnPush; i += 4;
            p[i++] = 0xff; p[i++] = 0xd0;                    // call eax
            p[i++] = 0x83; p[i++] = 0xc4; p[i++] = 0x04;     // add esp,4
            p[i++] = 0x85; p[i++] = 0xc0;                    // test eax,eax
            p[i++] = 0x75; p[i++] = 0x07;                    // jnz refuse (past the next 7 bytes)
            p[i++] = 0x61;                                   // popad
            p[i++] = 0x9d;                                   // popfd
            p[i++] = 0xe9;                                   // jmp trampoline
            *(int*)(p + i) = (int)((nint)tramp - ((nint)stub + i + 4)); i += 4;
            p[i++] = 0x61;                                   // refuse: popad
            p[i++] = 0x9d;                                   // popfd
            p[i++] = 0xd9; p[i++] = 0xee;                    // fldz
            p[i++] = 0xc2; p[i++] = 0x0c; p[i++] = 0x00;     // ret 0xc
            if (!Mem.MakeExecutable(stub, i)) { Win32.Log("samurai place: PushActor stub not executable -- left alone"); return; }
            bool ok = Detour.Commit(pending, stub);
            Win32.Log(ok ? "samurai place: PushActor hooked -- a samurai shown here (another copy runs it) cannot be shoved here, so players bump into it"
                         : "samurai place: could NOT hook PushActor -- a samurai shown here can be walked through");
        }
        catch (Exception e) { Win32.Log("samurai place: push gate: " + e.Message); }
    }

    /// <summary>1 = refuse the shove (this actor is in the table and placed), 0 = the game's own.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static int OnPush(Regs* r)
    {
        var t = _t;
        int n = _n;
        if (t == null || n <= 0) return 0;
        uint a = r->Ecx;
        for (int i = 0; i < n; i++)
        {
            byte* e = t + i * STRIDE;
            if (*(uint*)(e + O_ACTOR) != a) continue;
            if (*(int*)(e + O_ON) == 0) return 0;
            _pushRefused++;
            return 1;
        }
        return 0;
    }

    // ── the table (game thread) ────────────────────────────────────────────────────────────────

    static byte* Find(IntPtr a)
    {
        if (_t == null) return null;
        for (int i = 0; i < _n; i++) { var e = _t + i * STRIDE; if (*(nint*)(e + O_ACTOR) == (nint)a) return e; }
        return null;
    }

    public static bool Has(IntPtr a) => Find(a) != null;

    /// <summary>Where this samurai is to be, from now on (until Remove).</summary>
    public static bool Set(IntPtr a, float* mat9, float x, float y, float z)
    {
        if (!Ready) return false;
        var e = Find(a);
        if (e == null)
        {
            if (_n >= MAX) return false;
            e = _t + _n * STRIDE;
            for (int k = 0; k < STRIDE; k++) e[k] = 0;
            *(nint*)(e + O_ACTOR) = (nint)a;
            _n++;
        }
        var m = (float*)(e + O_MAT);
        for (int k = 0; k < 9; k++) m[k] = mat9[k];
        var p = (float*)(e + O_POS);
        p[0] = x; p[1] = y; p[2] = z;
        *(int*)(e + O_ON) = 1;
        return true;
    }

    /// <summary>How often the engine's own update has placed it through us, and what it wanted the last time.</summary>
    public static bool Engine(IntPtr a, out int hits, out int engN, float* eng)
    {
        hits = engN = 0;
        var e = Find(a);
        if (e == null) return false;
        hits = *(int*)(e + O_HITS);
        engN = *(int*)(e + O_ENG_N);
        if (eng != null) { var k = (float*)(e + O_ENG); eng[0] = k[0]; eng[1] = k[1]; eng[2] = k[2]; }
        return true;
    }

    /// <summary>Our last spot and rotation for it.</summary>
    public static bool Target(IntPtr a, float* mat9, float* pos)
    {
        var e = Find(a);
        if (e == null || *(int*)(e + O_ON) == 0) return false;
        var m = (float*)(e + O_MAT);
        for (int k = 0; k < 9; k++) mat9[k] = m[k];
        var p = (float*)(e + O_POS);
        pos[0] = p[0]; pos[1] = p[1]; pos[2] = p[2];
        return true;
    }

    public static void Remove(IntPtr a)
    {
        if (_t == null) return;
        for (int i = 0; i < _n; i++)
        {
            var e = _t + i * STRIDE;
            if (*(nint*)(e + O_ACTOR) != (nint)a) continue;
            *(int*)(e + O_ON) = 0;
            int last = _n - 1;
            if (i != last)
            {
                // the moved entry's actor is written LAST, so a half-copied entry never matches
                var src = _t + last * STRIDE;
                *(nint*)(e + O_ACTOR) = 0;
                for (int k = 4; k < STRIDE; k++) e[k] = src[k];
                *(nint*)(e + O_ACTOR) = *(nint*)(src + O_ACTOR);
            }
            _n = last;
            return;
        }
    }

    /// <summary>Forget every samurai (level change, scene teardown, leaving the session).</summary>
    public static void Clear() => _n = 0;

    public static int Count => _n;
}
