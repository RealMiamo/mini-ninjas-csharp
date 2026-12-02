namespace MiniNinjas.Overlay.Hooking;

/// <summary>
/// A length-only x86-32 instruction decoder.
/// </summary>
/// <remarks>
/// ⚠ THIS IS WHAT GATES THE WHOLE C# CONSOLE. Detouring a function means copying its first
/// instructions somewhere else, and that is only safe when you know where each one ends. The D3D9
/// EndScene hook got away without this because its prologue happened to be <c>push imm8</c> +
/// <c>mov eax, imm32</c>; the console hooks 65 arbitrary game functions and they will not all be
/// so friendly. Cutting an instruction in half kills the process instantly.
/// <para>
/// Length only — no operands, no mnemonics — because that is all a detour needs, and it keeps the
/// table small enough to check by hand.
/// </para>
/// </remarks>
internal static unsafe class Ldasm
{
    // Per one-byte opcode: does it carry a ModRM byte?
    static readonly bool[] HasModRM = Build(
        "00-03,08-0B,10-13,18-1B,20-23,28-2B,30-33,38-3B,62,63,69,6B,80-8F,C0,C1,C4-C7," +
        "D0-D3,D8-DF,F6,F7,FE,FF,84-8F");

    // Immediate size that follows (after any ModRM/SIB/displacement).
    static readonly int[] Imm = BuildImm();

    static bool[] Build(string spec)
    {
        var t = new bool[256];
        foreach (var part in spec.Split(','))
        {
            if (part.Contains('-'))
            {
                var ab = part.Split('-');
                for (int i = Convert.ToInt32(ab[0], 16); i <= Convert.ToInt32(ab[1], 16); i++) t[i] = true;
            }
            else t[Convert.ToInt32(part, 16)] = true;
        }
        return t;
    }

    static int[] BuildImm()
    {
        var t = new int[256];
        void Set(int lo, int hi, int n) { for (int i = lo; i <= hi; i++) t[i] = n; }

        // group arithmetic with imm8 / imm32
        foreach (var b in new[] { 0x04, 0x0C, 0x14, 0x1C, 0x24, 0x2C, 0x34, 0x3C, 0x6A, 0xA8, 0xEB }) t[b] = 1;
        foreach (var b in new[] { 0x05, 0x0D, 0x15, 0x1D, 0x25, 0x2D, 0x35, 0x3D, 0x68, 0xA9, 0xE8, 0xE9 }) t[b] = 4;
        Set(0x70, 0x7F, 1);              // jcc rel8
        Set(0xB0, 0xB7, 1);              // mov r8, imm8
        Set(0xB8, 0xBF, 4);              // mov r32, imm32
        t[0x80] = 1; t[0x83] = 1;        // grp1 Eb,Ib / Ev,Ib
        t[0x81] = 4;                     // grp1 Ev,Iz
        t[0x6B] = 1; t[0x69] = 4;        // imul Ib / Iz
        t[0xC0] = 1; t[0xC1] = 1;        // shift grp, Ib
        t[0xC2] = 2;                     // ret imm16
        t[0xC6] = 1; t[0xC7] = 4;        // mov Eb,Ib / Ev,Iz
        t[0xCD] = 1;                     // int imm8
        t[0xA0] = 4; t[0xA1] = 4; t[0xA2] = 4; t[0xA3] = 4;   // moffs
        t[0xE4] = 1; t[0xE5] = 1; t[0xE6] = 1; t[0xE7] = 1;   // in/out imm8
        t[0xC8] = 3;                     // enter iw, ib
        t[0x9A] = 6; t[0xEA] = 6;        // far ptr16:32
        return t;
    }

    /// <summary>Length in bytes of the instruction at <paramref name="p"/>, or 0 if unknown.</summary>
    public static int Length(byte* p)
    {
        int n = 0;
        bool opsize = false, addrsize = false;

        // legacy prefixes
        while (true)
        {
            byte b = p[n];
            if (b == 0x66) { opsize = true; n++; continue; }
            if (b == 0x67) { addrsize = true; n++; continue; }
            if (b is 0xF0 or 0xF2 or 0xF3 or 0x2E or 0x36 or 0x3E or 0x26 or 0x64 or 0x65) { n++; continue; }
            break;
        }

        byte op = p[n++];
        bool modrm;
        int imm;

        if (op == 0x0F)
        {
            byte op2 = p[n++];
            // 0F 80-8F are jcc rel32; 0F 00-FF mostly carry ModRM
            if (op2 >= 0x80 && op2 <= 0x8F) { modrm = false; imm = opsize ? 2 : 4; }
            else if (op2 >= 0xA4 && op2 <= 0xAC && (op2 & 1) == 0) { modrm = true; imm = 1; }   // shld/shrd ib
            else if (op2 == 0xBA) { modrm = true; imm = 1; }                                   // bt grp, ib
            else if (op2 == 0x70 || op2 == 0xC2 || op2 == 0xC6) { modrm = true; imm = 1; }
            else { modrm = true; imm = 0; }
        }
        else
        {
            modrm = HasModRM[op];
            imm = Imm[op];
            if (opsize && imm == 4) imm = 2;                       // 66 shrinks the immediate
            if (op is 0xF6 or 0xF7)                                 // grp3: /0 and /1 take an immediate
            {
                byte reg = (byte)((p[n] >> 3) & 7);
                if (reg <= 1) imm = op == 0xF6 ? 1 : (opsize ? 2 : 4);
            }
        }

        if (modrm)
        {
            byte m = p[n++];
            int mod = m >> 6, rm = m & 7;
            if (!addrsize)
            {
                if (mod != 3 && rm == 4) n++;                      // SIB
                if (mod == 1) n += 1;
                else if (mod == 2) n += 4;
                else if (mod == 0 && rm == 5) n += 4;              // disp32
                else if (mod == 0 && rm == 4 && (p[n - 1] & 7) == 5) n += 4;  // SIB with no base
            }
            else
            {
                if (mod == 1) n += 1;
                else if (mod == 2) n += 2;
                else if (mod == 0 && rm == 6) n += 2;
            }
        }

        n += imm;
        return n > 0 && n <= 16 ? n : 0;
    }

    /// <summary>
    /// Bytes to copy so that at least <paramref name="want"/> are taken without splitting one.
    /// </summary>
    /// <remarks>
    /// Returns 0 when an instruction cannot be decoded, or when a relative jump or call sits in
    /// the way — ⚠ those cannot simply be MOVED, their target is relative to where they were.
    /// Refusing is the only safe answer; the caller then leaves that function alone.
    /// </remarks>
    public static int SafeSteal(byte* p, int want)
    {
        int n = 0;
        while (n < want)
        {
            byte op = p[n];
            // relative control flow would have to be rewritten, not relocated
            if (op == 0xE8 || op == 0xE9 || op == 0xEB || (op >= 0x70 && op <= 0x7F)) return 0;
            if (op == 0x0F && p[n + 1] >= 0x80 && p[n + 1] <= 0x8F) return 0;
            int len = Length(p + n);
            if (len == 0) return 0;
            n += len;
        }
        return n;
    }
}
