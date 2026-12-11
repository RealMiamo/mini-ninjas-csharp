using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay.Mp;

/// <summary>
/// Survives the two C07 crashes that hit in the frame a remote player's body was (re)built, and
/// says exactly which object caused each one. Any other crash inside the game gets a full report
/// (registers named, ours or not) before the game goes down as it always did.
/// </summary>
/// <remarks>
/// <para>
/// 2026-12-09, C07 night castle, three crashes in one session, each in the frame right after
/// P2Body built the other player's body and its item copies (3 of 7 builds on C07; none on C08):
/// </para>
/// <para>
/// A -- AV at 0x42e770 with ECX = 0 (twice). 0x42e770 is the engine's "room record of this geom"
/// lookup. Its callers hand it NULL themselves when a moving object (ctl 0x40000000) has no room
/// index (+0x5a == 0): 0x430270 does `xor ecx,ecx` (0x4302aa), 0x4313c0/0x431920 pass 0x42f460's 0.
/// Every caller already handles a 0 answer (falls back to the main room), so answering 0 is the
/// engine's own "no room" path. The same goes for 0x42e770's int3 asserts (0x42e779 "not a room
/// owner" -- the 2026-11-24 C07 join crash; 0x42e784; 0x42e79a) -- they are answered 0 too.
/// </para>
/// <para>
/// B -- AV at 0x476ced, `mov eax,[ecx+0x3c]` with ECX = [character geom+0x50] (its parent) bad.
/// 0x476b10 collects a room's moving-object ranges for the camera; for a character it reads the
/// parent's flags to find its room. Resumed at 0x476cf0 with EAX = 0 = "the parent is no room
/// owner", the branch it takes for most characters anyway.
/// </para>
/// <para>
/// ⚠ A GUARD IS NOT THE FIX: each recovery logs the geom in every register with OUR name for it
/// (P2Body.WhoseGeom), so the next crash names the object that was half set up.
/// </para>
/// </remarks>
internal static unsafe class CrashGuard
{
    [DllImport("kernel32.dll")] static extern IntPtr AddVectoredExceptionHandler(uint first, IntPtr handler);

    const uint EXC_AV = 0xC0000005, EXC_BREAK = 0x80000003;
    const int C_EDI = 156, C_ESI = 160, C_EBX = 164, C_EDX = 168, C_ECX = 172, C_EAX = 176, C_EBP = 180, C_EIP = 184, C_ESP = 196;

    static bool _installed;
    static int _roomFixes, _parentFixes, _otherReports;
    static readonly HashSet<uint> _reportedEips = [];

    public static int RoomFixes => _roomFixes;
    public static int ParentFixes => _parentFixes;

    public static void Install()
    {
        try
        {
            if (_installed) return;
            // the exact retail bytes, or nothing is guarded
            if (!Bytes(0x42e770, 0xF7, 0x41, 0x3C) || !Bytes(0x476ced, 0x8B, 0x41, 0x3C) || !Bytes(0x476cf0, 0xA9, 0x00, 0x00, 0x04, 0x00))
            {
                Win32.Log("crash guard: the game's code is not the one it was written for -- NOT installed");
                return;
            }
            var filter = NativeFilter((IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int>)&OnException);
            if (filter == IntPtr.Zero) { Win32.Log("crash guard: could not make its native filter -- NOT installed"); return; }
            AddVectoredExceptionHandler(1, filter);
            _installed = true;
            Win32.Log("crash guard: on -- a room lookup handed no room (0x42e770) and a character with a bad parent (0x476ced) are survived and reported; any other crash in the game is reported before it goes down");
        }
        catch (Exception e) { Win32.Log("crash guard: " + e.Message); }
    }

    /// <summary>
    /// The handler Windows calls: plain x86 that passes on everything except an access violation or
    /// int3 INSIDE THE GAME'S CODE, and only those reach the C# handler (a tail jump, same stack).
    /// </summary>
    /// <remarks>
    /// ⚠ NEVER LET WINDOWS CALL C# FOR EVERY EXCEPTION (2026-12-09 16:11, fail-fast 0xc0000602 in
    /// RhpReversePInvokeAttachOrTrapThread2, one player, no body built): a vectored handler runs for
    /// EVERY first-chance fault, including a null read inside our own C# that the runtime turns into a
    /// caught NullReferenceException. That thread is still in managed (cooperative) mode, and
    /// NativeAOT kills the process on a reverse P/Invoke from there. A fault in the game's code is
    /// always in preemptive mode (our calls into the engine go through a P/Invoke transition).
    /// </remarks>
    static IntPtr NativeFilter(IntPtr managed)
    {
        var stub = Mem.Alloc(64);
        if (stub == IntPtr.Zero) return IntPtr.Zero;
        uint lo = (uint)(nint)Mem.Va(0x401000), hi = (uint)(nint)Mem.Va(0x760000);
        var p = (byte*)stub;
        int i = 0;
        void B(params byte[] b) { foreach (var x in b) p[i++] = x; }
        void D(uint v) { *(uint*)(p + i) = v; i += 4; }
        B(0x8B, 0x44, 0x24, 0x04);                 //  0 mov eax,[esp+4]   EXCEPTION_POINTERS*
        B(0x8B, 0x00);                             //  4 mov eax,[eax]     EXCEPTION_RECORD*
        B(0x8B, 0x08);                             //  6 mov ecx,[eax]     code
        B(0x81, 0xF9); D(EXC_AV);                  //  8 cmp ecx,0xC0000005
        B(0x74, 0x08);                             // 14 je  24
        B(0x81, 0xF9); D(EXC_BREAK);               // 16 cmp ecx,0x80000003
        B(0x75, 0x18);                             // 22 jne 48 (pass)
        B(0x8B, 0x48, 0x0C);                       // 24 mov ecx,[eax+0xc] ExceptionAddress
        B(0x81, 0xF9); D(lo);                      // 27 cmp ecx,lo
        B(0x72, 0x0D);                             // 33 jb  48
        B(0x81, 0xF9); D(hi);                      // 35 cmp ecx,hi
        B(0x73, 0x05);                             // 41 jae 48
        B(0xE9); D((uint)((nint)managed - ((nint)stub + i + 4)));   // 43 jmp the C# handler
        B(0x33, 0xC0);                             // 48 xor eax,eax       EXCEPTION_CONTINUE_SEARCH
        B(0xC2, 0x04, 0x00);                       // 50 ret 4
        return i == 53 && Mem.MakeExecutable(stub, i) ? stub : IntPtr.Zero;
    }

    static bool Bytes(uint va, params byte[] want)
    {
        var p = (byte*)Mem.Va(va);
        if (!Mem.Readable((IntPtr)p, want.Length)) return false;
        for (int i = 0; i < want.Length; i++) if (p[i] != want[i]) return false;
        return true;
    }

    // ⚠ the return sites that test 0x42e770's answer for 0 before using it (read 2026-12-09)
    static readonly uint[] SafeReturns = [0x4302b1, 0x4314c7, 0x42f6b9, 0x42f817];
    const uint RET_NEEDS_EBX0 = 0x4319cc;           // `cmp ecx,ebx; jz fallback` -- safe only with ebx == 0

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int OnException(IntPtr pointers)
    {
        try
        {
            var rec = *(byte**)pointers;
            var ctx = *(byte**)(pointers + 4);
            uint code = *(uint*)rec;
            if (code != EXC_AV && code != EXC_BREAK) return 0;
            uint at = *(uint*)(rec + 12);
            uint lo = (uint)(nint)Mem.Va(0x401000), hi = (uint)(nint)Mem.Va(0x760000);
            if (at < lo || at >= hi) return 0;                      // not the game's code (ours, the runtime's)
            uint live(uint va) => (uint)(nint)Mem.Va(va);   // a static address, where it is in this process
            uint eip = *(uint*)(ctx + C_EIP), esp = *(uint*)(ctx + C_ESP), ecx = *(uint*)(ctx + C_ECX);
            uint addr = code == EXC_AV && *(uint*)(rec + 16) >= 2 ? *(uint*)(rec + 24) : 0;

            // A: the room lookup given no room owner -- answer "no room" like the engine does for +0x5a == 0
            bool roomAv = code == EXC_AV && at == live(0x42e770) && ecx < 0x10000;
            bool roomAssert = code == EXC_BREAK && (at == live(0x42e779) || at == live(0x42e784) || at == live(0x42e79a));
            if ((roomAv || roomAssert) && Mem.Readable((IntPtr)esp, 4))
            {
                uint ret = *(uint*)esp;
                bool safe = false;
                foreach (var s in SafeReturns) if (ret == live(s)) safe = true;
                if (ret == live(RET_NEEDS_EBX0) && *(uint*)(ctx + C_EBX) == 0) safe = true;
                if (safe)
                {
                    int n = ++_roomFixes;
                    if (n <= 8 || n % 500 == 0)
                        Report($"crash guard: SURVIVED #{n} -- the game's room lookup (0x42e770) was handed "
                               + (roomAv ? "NO geom (a moving object with no room index)" : $"a geom that is no room owner (assert 0x{at - lo + 0x401000:x})")
                               + $"; answered 'no room' (the engine's own fallback: the main room). Returning to 0x{ret - lo + 0x401000:x}.", ctx, esp + 4);
                    *(uint*)(ctx + C_EAX) = 0;
                    *(uint*)(ctx + C_EIP) = ret;
                    *(uint*)(ctx + C_ESP) = esp + 4;
                    return -1;                                      // EXCEPTION_CONTINUE_EXECUTION
                }
            }

            // B: a character whose parent pointer is bad -- treat the parent as "no room owner"
            if (code == EXC_AV && at == live(0x476ced) && (ecx < 0x10000 || addr == ecx + 0x3c))
            {
                int n = ++_parentFixes;
                if (n <= 8 || n % 500 == 0)
                    Report($"crash guard: SURVIVED #{n} -- the camera's room collector (0x476ced) met a character whose parent (+0x50) is 0x{ecx:x} "
                           + "(not readable); treated it as no room owner and went on.", ctx, esp);
                *(uint*)(ctx + C_EAX) = 0;
                *(uint*)(ctx + C_EIP) = live(0x476cf0);
                return -1;
            }

            // anything else in the game's code: say everything, then let it crash as it always did
            // (an exception the game catches itself also lands here first -- hence "if")
            if (_otherReports < 6 && _reportedEips.Add(eip))
            {
                _otherReports++;
                Report($"crash guard: {(code == EXC_AV ? "ACCESS VIOLATION" : "ASSERT (int3)")} in the game at 0x{at - lo + 0x401000:x}"
                       + (code == EXC_AV ? $" ({(*(uint*)(rec + 20) == 1 ? "writing" : "reading")} 0x{addr:x})" : "")
                       + " -- if the game goes down now, this is why. NOT survived.", ctx, esp);
            }
            return 0;
        }
        catch { return 0; }
    }

    /// <summary>Every register, named (ours or the game's), and the code addresses on the stack.</summary>
    static void Report(string head, byte* ctx, uint stackFrom)
    {
        try
        {
            var sb = new StringBuilder(head);
            foreach (var (nm, off) in (ReadOnlySpan<(string, int)>)[("eax", C_EAX), ("ebx", C_EBX), ("ecx", C_ECX), ("edx", C_EDX), ("esi", C_ESI), ("edi", C_EDI), ("ebp", C_EBP)])
                sb.Append($"\n   {nm} = {Describe(*(uint*)(ctx + off))}");
            uint lo = (uint)(nint)Mem.Va(0x401000), hi = (uint)(nint)Mem.Va(0x760000);
            sb.Append("\n   code on the stack (callers, roughly):");
            int found = 0;
            for (int i = 0; i < 400 && found < 14; i++)
            {
                var p = (IntPtr)(stackFrom + 4u * (uint)i);
                if (!Mem.Readable(p, 4)) break;
                uint w = *(uint*)p;
                if (w >= lo && w < hi) { sb.Append($" 0x{w - lo + 0x401000:x}"); found++; }
            }
            Win32.Log(sb.ToString());
        }
        catch { }
    }

    /// <summary>
    /// A value, named: a GEOM (inside the engine's geom pool) with its flags, parent, draw id, room
    /// index, owner class and whose it is; an object by its RTTI class; else the bare number.
    /// </summary>
    static string Describe(uint v)
    {
        try
        {
            if (v < 0x10000 || v >= 0x7ff00000 || !Mem.Readable((IntPtr)v, 4)) return $"0x{v:x}";
            uint lo = (uint)(nint)Mem.Va(0x401000), hi = (uint)(nint)Mem.Va(0x760000);
            if (v >= lo && v < hi) return $"0x{v - lo + 0x401000:x} (game code/data)";
            string ours = P2Body.WhoseGeom((IntPtr)v);
            string tag = ours.Length > 0 ? $"  <== {ours}" : "";
            // in the geom pool? [[[0x883ff8]+0xc]+0xc], 0x70 a slot
            uint mgr = Mem.Readable(Mem.Va(0x883ff8), 4) ? *(uint*)Mem.Va(0x883ff8) : 0;
            uint t = mgr != 0 && Mem.Readable((IntPtr)(mgr + 0xc), 4) ? *(uint*)(mgr + 0xc) : 0;
            uint pool = t != 0 && Mem.Readable((IntPtr)(t + 0xc), 4) ? *(uint*)(t + 0xc) : 0;
            if (pool != 0 && v >= pool && (v - pool) % 0x70 == 0 && (v - pool) / 0x70 < 0x10000 && Mem.Readable((IntPtr)v, 0x70))
            {
                uint own = *(uint*)(v + 0x60);
                string ownCls = own > 0x10000 && own < 0x7ff00000 && Mem.Readable((IntPtr)own, 4) && *(uint*)own >= lo && *(uint*)own < hi
                    ? Rtti.Name(*(uint*)own) : "";
                return $"0x{v:x} GEOM #{(v - pool) / 0x70 + 1} ctl 0x{*(uint*)(v + 0x3c):x} parent 0x{*(uint*)(v + 0x50):x} "
                       + $"draw {*(ushort*)(v + 0x58)} room-index {*(ushort*)(v + 0x5a)} owner 0x{own:x}{(ownCls.Length > 0 ? $" {ownCls}" : "")}{tag}";
            }
            uint w0 = *(uint*)v;
            string cls = w0 >= lo && w0 < hi ? Rtti.Name(w0) : "";
            return $"0x{v:x}{(cls.Length > 0 ? $" <{cls}>" : "")}{tag}";
        }
        catch { return $"0x{v:x}"; }
    }
}
