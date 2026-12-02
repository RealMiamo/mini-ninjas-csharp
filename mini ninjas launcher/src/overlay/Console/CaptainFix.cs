using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay.Console;

/// <summary>
/// Repairs a crash in the SHIPPED GAME: one instruction in a Captain-script helper was compiled
/// with its member offset left as <c>0x90909090</c>. Four bytes are corrected to the offset the
/// same function uses everywhere else.
/// </summary>
/// <remarks>
/// Symptom: playing or warping into a level with captains (C06) dies with 0xc0000005 at
/// <c>0x6f63c5</c>, usually within seconds of the load but sometimes minutes into play. Eight
/// dumps, same instruction, a different valid object each time, and no frame of ours anywhere on
/// the stack. An A/B build with the shuriken command compiled out crashed identically, so nothing
/// of ours is involved.
/// <para>
/// How it is reached: <c>0x6d79e0</c> (a <c>ZGoalScript@CPPScript</c> method) runs when the byte
/// <c>[script+0xe1c]</c> is set, walks a list and calls <b>vtable slot 2</b> on each entry. For
/// <c>ZCaptain@CPPScript</c> (vtable <c>0x7bad6c</c> — which is what <c>edx</c> held at the crash)
/// slot 2 is <c>0x6f64d0</c>, and that calls this helper. Five other call sites reach it too, which
/// is why neutralising one of them fixed the level load and then crashed four minutes into play.
/// </para>
/// <para>
/// THE INTENDED INSTRUCTION IS KNOWN, not guessed:
/// </para>
/// <code>
///   0x6f63c0  mov eax,[edi+0x90909090]   ; the broken first load
///             mov ecx,[eax+0x90]         ; squad->m_ActorScripts  (vector begin)
///             lea esi,[eax+0x94]         ; squad->m_ActorScripts  (vector end)
///   ...
///   0x6f6400  mov eax,[edi+0xd0]         ; THE SAME LOAD, correct, later in the same loop
///             mov ecx,[eax+0x90]
/// </code>
/// <para>
/// The function reloads <c>[edi+0xd0]</c> on every iteration and only the first load is wrong.
/// <c>+0xd0</c> is <c>m_pSquad</c> and the target class <c>CPPScript::ZSquad</c> has
/// <c>m_ActorScripts</c> at <c>+0x90</c> — both from the prototype PDB, and the retail layout is
/// confirmed by <c>0x6f64d0</c> itself reading <c>[esi+0xd0]</c> (m_pSquad) and clearing
/// <c>[esi+0x1a4]</c> (m_bUpdateScaredStatus). A search of the whole exe finds exactly two
/// <c>mov eax,[edi+X]; mov ecx,[eax+0x90]</c> pairs: this one and the correct one.
/// </para>
/// <para>
/// ⚠ FOUR BYTES, NOT A STUB. An earlier version replaced the CALL at <c>0x6f64f3</c> with
/// <c>xor eax,eax</c> + NOPs. That was wrong twice: it only covered one of six call sites, and it
/// fed a made-up 0 to a caller that converts the result with <c>fild</c>. Correcting the
/// displacement restores what the code was written to do, for every caller at once.
/// </para>
/// <para>
/// ⚠ IF A CAPTAIN EVER HAS NO SQUAD this would fault at <c>0x6f63cb</c> instead
/// (<c>[null+0x90]</c>): the first load is not null-checked, though the reload inside the loop is.
/// That is the original code's own shape and cannot be fixed in four bytes — but the address is
/// diagnostic, so a crash there means exactly this and nothing else.
/// </para>
/// </remarks>
internal static unsafe class CaptainFix
{
    const uint BROKEN_FN = 0x6f63c0;        // the helper with the bad displacement
    const int DISP_AT = 7;                  // 53 56 57 8b f9 8b 87 <disp32>
    const uint SIBLING = 0x6f6400;          // the same load, done correctly
    const uint M_PSQUAD = 0xd0;             // CPPScript::ZCaptain::m_pSquad

    static readonly byte[] Prologue = [0x53, 0x56, 0x57, 0x8b, 0xf9, 0x8b, 0x87];
    static readonly byte[] Bad = [0x90, 0x90, 0x90, 0x90];
    static readonly byte[] Good = [0xd0, 0x00, 0x00, 0x00];

    public static bool Applied { get; private set; }

    public static void Install()
    {
        try
        {
            var fn = Mem.Va(BROKEN_FN);
            if (!Mem.Readable(fn, DISP_AT + 4 + 12))
            {
                Win32.Log("captain fix: 0x6f63c0 is not readable, skipped");
                return;
            }

            // ⚠ EVERY BYTE AROUND THE PATCH IS CHECKED FIRST. Writing four bytes into the middle
            // of an instruction, if this address ever means something else, would turn a crash we
            // understand into one we do not.
            for (int i = 0; i < Prologue.Length; i++)
                if (((byte*)fn)[i] != Prologue[i])
                {
                    Win32.Log($"captain fix: prologue at 0x6f63c0 is not what it was ({Dump(fn, 11)}) — NOT patching");
                    return;
                }

            var cur = new byte[4];
            for (int i = 0; i < 4; i++) cur[i] = ((byte*)fn)[DISP_AT + i];
            if (cur.SequenceEqual(Good)) { Applied = true; return; }        // already corrected
            if (!cur.SequenceEqual(Bad))
            {
                Win32.Log($"captain fix: displacement is 0x{BitConverter.ToUInt32(cur, 0):x8}, not the broken one — skipped");
                return;
            }

            // and that the following instruction really is the squad-vector read
            if (((byte*)fn)[11] != 0x8b || ((byte*)fn)[12] != 0x88 || ((byte*)fn)[13] != 0x90)
            {
                Win32.Log("captain fix: 0x6f63c0 does not read [eax+0x90] next — skipped");
                return;
            }

            // ⚠ AND THAT THE SIBLING LOAD STILL SAYS 0xd0. The offset being patched in is taken
            // from the game's own code, so it is verified in the game's own code, not trusted from
            // a note: if that ever reads differently, the assumption behind this fix is gone.
            var sib = Mem.Va(SIBLING);
            if (!Mem.Readable(sib, 6) || ((byte*)sib)[0] != 0x8b || ((byte*)sib)[1] != 0x87 ||
                ((byte*)sib)[2] != (byte)M_PSQUAD || ((byte*)sib)[3] != 0 ||
                ((byte*)sib)[4] != 0 || ((byte*)sib)[5] != 0)
            {
                Win32.Log("captain fix: the sibling load at 0x6f6400 is not mov eax,[edi+0xd0] — skipped");
                return;
            }

            bool ok = Mem.Patch(fn + DISP_AT, 4, () =>
            {
                for (int i = 0; i < 4; i++) ((byte*)fn)[DISP_AT + i] = Good[i];
            });
            Applied = ok;
            Win32.Log(ok
                ? "captain fix: installed (0x6f63c0 now reads m_pSquad at +0xd0, was +0x90909090)"
                : "captain fix: the write was refused");
        }
        catch (Exception e) { Win32.Log("captain fix: " + e.Message); }
    }

    static string Dump(IntPtr at, int n)
    {
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < n; i++) sb.Append(((byte*)at)[i].ToString("x2")).Append(' ');
        return sb.ToString().TrimEnd();
    }
}
