using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay.Console;

/// <summary>
/// The shipped game writes a captain's back-pointer through a squad it may not have.
/// </summary>
/// <remarks>
/// Loading a custom level died with an ACCESS VIOLATION writing to <c>0x000000E0</c>, every time,
/// and the dump pointed into the game's own code:
/// <code>
///   0x6f64d0  ZCaptain script, slot 2
///             mov ecx, [esi+0xd0]        ; ecx = m_pSquad — NOTHING CHECKS THIS
///             call 0x69e2e0
///   0x69e2e0  mov eax, [ebp+8]
///             mov [ecx+0xE0], eax        ; squad->captain = this, through a null squad
/// </code>
/// A level that has a captain but no squad — which a custom level made in Mod Studio generally
/// does — therefore writes to address 0xE0 and takes the game down. It is the same shape of bug
/// as the one <see cref="CaptainFix"/> repairs a few bytes away: the shipped code assumes
/// something a hand-made level does not provide.
/// <para>
/// ⚠ THE GUARD GOES IN THE CALLEE, because the caller has no room for one. The whole function is
/// sixteen bytes and is rewritten as fifteen: the argument is read without a frame, and
/// <c>jecxz</c> — two bytes, where test+jz would be four — skips the write when there is no
/// squad. A captain in a level with no squad simply does not register itself, which is what the
/// level means.
/// </para>
/// </remarks>
internal static unsafe class SquadBackPointer
{
    const uint FN = 0x69e2e0;

    /// <summary>What the function must look like, or this build is not the one I read.</summary>
    static readonly byte[] Expected =
    [
        0x55,                                     // push ebp
        0x8b, 0xec,                               // mov ebp, esp
        0x8b, 0x45, 0x08,                         // mov eax, [ebp+8]
        0x89, 0x81, 0xe0, 0x00, 0x00, 0x00,       // mov [ecx+0xE0], eax
        0x5d,                                     // pop ebp
        0xc2, 0x04, 0x00,                         // ret 4
    ];

    static readonly byte[] Guarded =
    [
        0x8b, 0x44, 0x24, 0x04,                   // mov eax, [esp+4]      (the argument)
        0xe3, 0x06,                               // jecxz +6              (no squad: skip)
        0x89, 0x81, 0xe0, 0x00, 0x00, 0x00,       // mov [ecx+0xE0], eax
        0xc2, 0x04, 0x00,                         // ret 4
        0x90,                                     // nop, to fill the sixteenth byte
    ];

    /// <summary>
    /// Part two: the same pointer, read unchecked a few bytes along.
    /// </summary>
    /// <remarks>
    /// ⚠ PATCHING ONLY THE WRITE MOVES THE CRASH ONE CALL ALONG — 0x6f63cb reads
    /// <c>[eax+0x90]</c> through the same pointer, and its loop at 0x6f6406 does it again. There
    /// is no room to test inline, so the load is redirected into two stretches of function
    /// padding and the function returns 0 when the actor is gone. These are the Python
    /// launcher's own bytes, which is the version that worked.
    /// </remarks>
    static readonly (uint Va, byte[][] Accept, byte[] Now)[] PartTwo =
    [
        // ⚠ THIS INSTRUCTION HAS THREE LEGITIMATE SHAPES. Vanilla carries the broken
        // displacement 0x90909090; CaptainFix rewrites it to read m_pSquad at +0xd0; and the
        // redirect may already be in place from a previous run or from the file patch. All three
        // are accepted and all three end up redirected, because the cave does the read properly
        // AND tests it, which neither of the others does.
        (0x6f63c5,
         [[0x8b, 0x87, 0x90, 0x90, 0x90, 0x90],               // vanilla, broken displacement
          [0x8b, 0x87, 0xd0, 0x00, 0x00, 0x00],               // after CaptainFix
          [0xeb, 0x5b, 0x90, 0x90, 0x90, 0x90]],              // already redirected
         [0xeb, 0x5b, 0x90, 0x90, 0x90, 0x90]),               // jmp 0x6f6422

        // ⚠ THE CAVES MAY ALREADY HOLD THE FIX. The Python launcher wrote them into ninja.exe as
        // part of its `nullfix`, and nothing puts them back — so padding and the finished cave
        // are both normal, and anything else means this is not the build I read.
        (0x6f63b5,
         [[0xcc, 0xcc, 0xcc, 0xcc, 0xcc, 0xcc],
          [0x5f, 0x5e, 0x5b, 0x33, 0xc0, 0xc3]],
         [0x5f, 0x5e, 0x5b, 0x33, 0xc0, 0xc3]),               // pop edi,esi,ebx; xor eax,eax; ret

        (0x6f6422,
         [[0xcc, 0xcc, 0xcc, 0xcc, 0xcc, 0xcc, 0xcc,
           0xcc, 0xcc, 0xcc, 0xcc, 0xcc, 0xcc, 0xcc],
          [0x8b, 0x87, 0xd0, 0x00, 0x00, 0x00, 0x85, 0xc0,
           0x74, 0x02, 0xeb, 0x9d, 0xeb, 0x85]],
         [0x8b, 0x87, 0xd0, 0x00, 0x00, 0x00,                 // mov eax,[edi+0xD0]
          0x85, 0xc0,                                         // test eax,eax
          0x74, 0x02,                                         // jz  0x6f642e
          0xeb, 0x9d,                                         // jmp 0x6f63cb  (carry on)
          0xeb, 0x85]),                                       // jmp 0x6f63b5  (return 0)
    ];

    public static void Install()
    {
        try
        {
            var fn = Mem.Va(FN);
            if (!Mem.Readable(fn, Expected.Length))
            {
                Win32.Log("squad back-pointer: 0x69e2e0 is not readable, skipped");
                return;
            }

            var p = (byte*)fn;
            for (int i = 0; i < Expected.Length; i++)
                if (p[i] != Expected[i])
                {
                    // ⚠ NEVER PATCH BYTES I HAVE NOT READ. A different build would be corrupted
                    // by writing this blind, and a captain crash is better than that.
                    Win32.Log($"squad back-pointer: 0x69e2e0 is not what it was ({Dump(fn)}) — NOT patching");
                    return;
                }

            bool ok = Mem.Patch(fn, Guarded.Length, () =>
            {
                for (int i = 0; i < Guarded.Length; i++) p[i] = Guarded[i];
            });
            Win32.Log(ok
                ? "squad back-pointer: part 1 installed (no write through a missing actor)"
                : "squad back-pointer: could not write the guard");
            if (ok) InstallPartTwo();
        }
        catch (Exception e) { Win32.Log("squad back-pointer: " + e.Message); }
    }

    /// <summary>The redirect and its two caves, each checked before it is written.</summary>
    static void InstallPartTwo()
    {
        foreach (var (va, accept, now) in PartTwo)
        {
            var at = Mem.Va(va);
            if (!Mem.Readable(at, now.Length))
            {
                Win32.Log($"squad back-pointer: 0x{va:x} is not readable — part 2 not installed");
                return;
            }
            var p = (byte*)at;
            bool known = false;
            foreach (var shape in accept)
            {
                bool same = true;
                for (int i = 0; i < shape.Length && same; i++) same = p[i] == shape[i];
                if (same) { known = true; break; }
            }
            if (!known)
            {
                // ⚠ ALL OR NOTHING. Half of this is worse than none of it: the redirect without
                // its cave jumps into padding. If any piece is unfamiliar, nothing is written.
                Win32.Log($"squad back-pointer: 0x{va:x} is not a shape I know — part 2 not installed");
                return;
            }
        }

        foreach (var (va, _, now) in PartTwo)
        {
            var at = Mem.Va(va);
            var p = (byte*)at;
            Mem.Patch(at, now.Length, () => { for (int i = 0; i < now.Length; i++) p[i] = now[i]; });
        }
        Win32.Log("squad back-pointer: part 2 installed (the unchecked read returns 0 instead)");
    }

    static string Dump(IntPtr at)
    {
        var p = (byte*)at;
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < Expected.Length; i++) sb.Append(p[i].ToString("x2")).Append(' ');
        return sb.ToString().TrimEnd();
    }
}
