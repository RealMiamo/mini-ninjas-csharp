using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay.Console;

/// <summary>
/// Takes the game's slowdowns out: the ESC menu freezing the world, and the game stopping dead
/// when its window is not the one in front.
/// </summary>
/// <remarks>
/// Both of these were found and fixed for the session server, where a paused or sleeping copy is
/// simply wrong — the other players keep playing. They are collected here as one switch because
/// that is how they are wanted: `disable slowdown` is one thing to a person, not two.
/// <para>
/// ⚠ THE MENU PAUSE IS NOT CODE, IT IS AN ATTRIBUTE — and this is the runtime half of a fix whose
/// other half edits files. Every level zip carries its own <c>menu/pausemenu.xml</c> whose top
/// window reads
/// </para>
/// <code>
///   &lt;Window Name="PauseMenu" ... PauseEngine="True" PauseAllSound="True"&gt;
/// </code>
/// <para>
/// and <c>Tools/mp_no_pause.py</c> rewrites both to <c>False</c> before the game starts: the menu
/// still opens, draws and takes input, and the world carries on behind it. That needs a file write
/// per level and only applies to levels it was run over. What follows does the same thing from
/// inside the running game, for every level, instantly, and reversibly.
/// </para>
/// <para>
/// HOW THE ENGINE READS THAT ATTRIBUTE (all addresses verified in the shipped exe, not guessed):
/// </para>
/// <code>
///   0x57a120  ZBaseWindow::&lt;read own xml attributes&gt;   push 0 / push "PauseEngine"
///                                                      lea eax,[esi+0xc2] / call &lt;read bool&gt;
///             so  m_bPauseEngine = +0xc2,  m_bPauseSound = +0xc4,  m_bPauseMusic = +0xc5
///
///   0x7880d4  ZBaseWindow's vtable (RTTI: .?AVZBaseWindow@@) — the ONLY one in the image, so
///             every window in the game is this class and these three getters are the whole story
///   0x57a740  GetPauseEngine   mov al,[ecx+0xc2]; ret     (vtable slot 18, +0x48)
///   0x57a760  GetPauseSound    mov al,[ecx+0xc4]; ret     (slot 20, +0x50)
///   0x57a770  GetPauseMusic    mov al,[ecx+0xc5]; ret     (slot 21, +0x54)
///
///   0x57516c  the one place that asks:  mov eax,[ebp]; mov edx,[eax+0x48]; mov ecx,ebp; call edx
///             then  mov ecx,[0x863810]; mov ecx,[ecx+0xa8]; push al; call 0x4540a0
///   0x4540a0  ZEngineDataBase::PauseScene(bool):  mov [ecx+0xd0],al  then pauses every sound
/// </code>
/// <para>
/// So three getters are patched to <c>xor al,al; ret</c> and the window that opens is told its
/// attributes are false. That is exactly what the file edit achieves, by the same route the engine
/// itself takes — nothing is forced, no branch is rewritten, and restoring seven bytes each puts
/// the game back to stock.
/// </para>
/// <para>
/// ⚠ IT IS DELIBERATELY ALL WINDOWS, NOT JUST THE PAUSE MENU. The file-level fix leaves
/// <c>PauseMenuLevelCompleted</c> paused on purpose — a finished level should stop. A getter cannot
/// tell which window is asking, so with this on, the level-complete screen has the world running
/// behind it too. That is the price of an instant, every-level switch, and it is why this is a
/// switch rather than something always on.
/// </para>
/// <para>
/// ⚠ ALREADY INSIDE THE MENU WHEN YOU TYPE IT: the pause flag was set when the menu opened and
/// nothing re-reads it, so the flag is cleared by hand as well (<see cref="Resume"/>). The sounds
/// the engine paused with it stay paused until the menu is closed and opened again — unpausing
/// those means calling back into the sound manager, which is not worth a crash for one silent
/// second.
/// </para>
/// </remarks>
internal static unsafe class Slowdown
{
    // ── the window's own attribute getters ──────────────────────────────────────────────────
    const uint GET_PAUSE_ENGINE = 0x57a740;     // mov al,[ecx+0xc2]; ret
    const uint GET_PAUSE_SOUND = 0x57a760;      // mov al,[ecx+0xc4]; ret
    const uint GET_PAUSE_MUSIC = 0x57a770;      // mov al,[ecx+0xc5]; ret

    // ── where the parse site proves each offset, so the getters are checked against the exe ──
    //
    // ⚠ THE SITE IS SEARCHED FOR, NOT WRITTEN DOWN. Three hand-read addresses were each one byte
    // early — the `push 0` that carries the attribute's default sits in front of the `push
    // <name>`, and reading them off a hex dump put the site on that 0 instead. The result was
    // "0x57a162 does not push an attribute name", which is the check doing its job and the
    // constant being wrong. Nothing is gained by writing an address down that the exe can be asked
    // for: the attribute NAMES are the stable thing, so the push of each name is found inside the
    // one function that reads them and the field offset is taken from the instruction after it.
    const uint PARSE_FN = 0x57a120;             // ZBaseWindow::<read own xml attributes>
    const uint PARSE_FN_END = 0x57a400;         // comfortably past the last attribute it reads

    const uint S_PAUSE_ENGINE = 0x788048;       // "PauseEngine"
    const uint S_PAUSE_SOUND = 0x78802c;        // "PauseAllSound"
    const uint S_PAUSE_MUSIC = 0x788020;        // "PauseMusic"

    // ── the engine's pause flag, for the menu that is already open ──────────────────────────
    const uint ENGINE_SINGLETON = 0x863810;     // -> engine; its +0xa8 is what PauseScene is called on
    const int ENGINE_DB = 0xa8;
    const int SCENE_PAUSED = 0xd0;              // the byte ZEngineDataBase::PauseScene writes

    const string KEY = "slowdown_removed";

    /// <summary>
    /// One attribute getter: where it is, which attribute it answers, and where that name lives.
    /// </summary>
    /// <remarks>
    /// <paramref name="Expect"/> is what the field offset was when this was worked out; it is a
    /// cross-check against the offset read out of the exe, never the source of it.
    /// </remarks>
    sealed record Getter(uint Fn, uint NameVa, string Attribute, byte Expect);

    static readonly Getter[] _getters =
    [
        new(GET_PAUSE_ENGINE, S_PAUSE_ENGINE, "PauseEngine",   0xc2),
        new(GET_PAUSE_SOUND,  S_PAUSE_SOUND,  "PauseAllSound", 0xc4),
        new(GET_PAUSE_MUSIC,  S_PAUSE_MUSIC,  "PauseMusic",    0xc5),
    ];

    /// <summary>The field offset each getter reads, taken from the exe by <see cref="Verify"/>.</summary>
    static readonly byte[] _field = new byte[3];

    static readonly byte[] Stub = [0x32, 0xc0, 0xc3];       // xor al,al ; ret

    static bool _removed;
    static string _lastProblem = "";

    /// <summary>Are the slowdowns currently out?</summary>
    public static bool Removed => _removed;

    /// <summary>
    /// Take the slowdowns out, or put them back. -> true when the state is what was asked for.
    /// </summary>
    public static bool Set(bool remove, Action<string>? say = null)
    {
        void Say(string s) { say?.Invoke(s); Win32.Log("slowdown: " + s); }

        if (!PatchGetters(remove, Say)) return false;
        _removed = remove;
        if (remove) Resume();

        // ⚠ AND THE TIME SLOW-DOWNS, IN THE SAME SWITCH. The author: "i just want it too be 1 command
        // whitch is slowdown off". The inventory wheel, Hiro's time warp and every power that bends
        // time all go through Set_TimeMultiplier; TimeScale takes them out at that setter.
        TimeScale.Apply(remove);
        UserSave.Set(KEY, remove ? "true" : "false");

        // the second slowdown: a copy that is not in front stops dead. Only offered in a window —
        // see BackgroundPlay for why a fullscreen device is left alone.
        if (remove)
        {
            if (BackgroundPlay.Enable(out var why)) Say("the game now keeps running when you click away");
            else Say("not focused-play: " + why);
        }
        else if (BackgroundPlay.Disable()) Say("the game stops again when it is not in front");

        return true;
    }

    /// <summary>What `show slowdown` prints.</summary>
    public static void Show()
    {
        var where = _removed ? "REMOVED" : "on (the game's own behaviour)";
        DevConsole.Log($"slowdown = {where}");
        DevConsole.Log(_removed
            ? "  the ESC menu no longer freezes the world (all menus, every level)"
            : "  the ESC menu pauses the world, as the game ships");
        DevConsole.Log("  clicking away: " + (BackgroundPlay.On
            ? "the game keeps playing"
            : "the game stops" + (BackgroundPlay.Reason.Length > 0 ? $"  ({BackgroundPlay.Reason})" : "")));
        DevConsole.Log(_removed
            ? "  time slow-downs (inventory wheel, time warp, powers) are taken out"
            : "  time slows and stops as the game ships (inventory wheel, time warp, powers)");
        TimeScale.ShowSeen();
        if (!_removed && _lastProblem.Length > 0) DevConsole.Log("  last problem: " + _lastProblem);
        DevConsole.Log("  `disable slowdown` takes them out, `enable slowdown` puts them back");
    }

    /// <summary>Put back whatever was saved, at startup.</summary>
    public static void LoadSaved()
    {
        if (UserSave.Bool(KEY) == true) Set(true);
    }

    /// <summary>`reset slowdown` — back to the game's own behaviour.</summary>
    public static void Reset()
    {
        Set(false);
        DevConsole.Log("slowdown: back to the game's own behaviour");
    }

    // ── the patch ───────────────────────────────────────────────────────────────────────────
    /// <remarks>
    /// ⚠ ALL THREE OR NONE, IN TWO PHASES. Half-patched would leave the engine pausing the sound
    /// while the world runs — worse than either state and impossible to explain — so every getter
    /// is checked before any is written, and a write that is refused half way through puts back
    /// the ones that went in.
    /// </remarks>
    static bool PatchGetters(bool stub, Action<string> say)
    {
        foreach (var g in _getters)
            if (!Verify(g, out var problem))
            {
                _lastProblem = problem;
                say(problem + " — nothing was changed");
                return false;
            }

        var written = new List<Getter>();
        foreach (var g in _getters)
        {
            if (IsStubbed(g) == stub) continue;                 // already as asked
            if (!Write(g, stub))
            {
                foreach (var back in written) Write(back, !stub);
                _lastProblem = $"the write to 0x{g.Fn:x} was refused";
                say(_lastProblem + (written.Count > 0 ? ", put the others back" : ""));
                return false;
            }
            written.Add(g);
        }
        _lastProblem = "";
        say(stub
            ? "the menu no longer pauses the engine (3 window getters stubbed)"
            : "the menu pauses the engine again (3 window getters restored)");
        return true;
    }

    static bool IsStubbed(Getter g)
    {
        var p = (byte*)Mem.Va(g.Fn);
        return p[0] == Stub[0] && p[1] == Stub[1] && p[2] == Stub[2];
    }

    static bool Write(Getter g, bool stub)
    {
        var fn = Mem.Va(g.Fn);
        // ⚠ THE FIELD CAME FROM THE EXE, via Verify, which always runs first. Restoring from a
        // written-down offset is how a "put it back" turns into a different function.
        int index = Array.IndexOf(_getters, g);
        byte field = index >= 0 && _field[index] != 0 ? _field[index] : g.Expect;
        byte[] want = stub ? Stub : [0x8a, 0x81, field, 0x00, 0x00, 0x00, 0xc3];
        return Mem.Patch(fn, want.Length, () =>
        {
            for (int i = 0; i < want.Length; i++) ((byte*)fn)[i] = want[i];
        });
    }

    /// <summary>
    /// Prove this really is the getter for this attribute, in this exe, before touching it.
    /// </summary>
    /// <remarks>
    /// Two independent checks that have to agree: the getter reads <c>[ecx+field]</c> (or is
    /// already our stub), and the attribute-parse site a few hundred bytes away pushes that
    /// attribute's NAME and hands the reader <c>esi+field</c>. One of those could be a coincidence;
    /// both cannot.
    /// </remarks>
    static bool Verify(Getter g, out string problem)
    {
        problem = "";
        int index = Array.IndexOf(_getters, g);

        // 1. what the exe says this attribute's field is
        if (!FindAttribute(g, out byte field, out uint site, out problem)) return false;
        if (field != g.Expect)
        {
            // Not fatal on its own — the exe is the authority — but say it, because an offset that
            // moved means this is not the build this was worked out on and the getter check below
            // is then the only thing standing between us and a wrong patch.
            Win32.Log($"slowdown: \"{g.Attribute}\" is +0x{field:x} in this exe, expected +0x{g.Expect:x}");
        }

        // 2. the getter must read exactly that field (or already be our stub)
        var fn = Mem.Va(g.Fn);
        if (!Mem.Readable(fn, 8)) { problem = $"0x{g.Fn:x} is not readable"; return false; }
        var p = (byte*)fn;
        bool stock = p[0] == 0x8a && p[1] == 0x81 && p[2] == field && p[3] == 0 && p[4] == 0 && p[5] == 0 && p[6] == 0xc3;
        bool ours = p[0] == Stub[0] && p[1] == Stub[1] && p[2] == Stub[2];
        if (!stock && !ours)
        {
            problem = $"0x{g.Fn:x} is not `mov al,[ecx+0x{field:x}]; ret` ({Dump(fn, 7)})";
            return false;
        }

        if (index >= 0) _field[index] = field;
        Win32.Log($"slowdown: \"{g.Attribute}\" -> +0x{field:x}, getter 0x{g.Fn:x}, read at 0x{site:x}");
        return true;
    }

    /// <summary>
    /// Find where the window reads this attribute, and which field it reads it into.
    /// </summary>
    /// <remarks>
    /// The shape, repeated once per attribute inside one function:
    /// <code>
    ///   6a 00                 push 0                  ; the default when the XML omits it
    ///   68 &lt;name&gt;             push "PauseEngine"
    ///   8d 86 &lt;disp32&gt;        lea eax,[esi+0xc2]      ; eax/ecx/edx — the register varies
    ///   57 50                 push edi / push the address
    ///   e8 &lt;rel32&gt;            call &lt;read a bool attribute&gt;
    /// </code>
    /// So the push of the NAME is searched for — the one thing that cannot drift without the
    /// attribute itself being renamed — and the field comes from the <c>lea</c> that follows it.
    /// </remarks>
    static bool FindAttribute(Getter g, out byte field, out uint site, out string problem)
    {
        field = 0;
        site = 0;
        problem = "";
        var name = Mem.Va(g.NameVa);
        if (!Mem.Readable(name, g.Attribute.Length + 1) || !IsText(name, g.Attribute))
        {
            problem = $"\"{g.Attribute}\" is not at 0x{g.NameVa:x} in this exe";
            return false;
        }

        var start = Mem.Va(PARSE_FN);
        int len = (int)(PARSE_FN_END - PARSE_FN);
        if (!Mem.Readable(start, len))
        {
            problem = $"the attribute reader at 0x{PARSE_FN:x} is not readable";
            return false;
        }

        var b = (byte*)start;
        uint want = (uint)name;
        for (int i = 0; i < len - 11; i++)
        {
            if (b[i] != 0x68 || *(uint*)(b + i + 1) != want) continue;     // push <the name>
            // lea reg,[esi+disp32] — mod=10, rm=6 (esi), any register
            if (b[i + 5] != 0x8d || (b[i + 6] & 0xc7) != 0x86) continue;
            uint disp = *(uint*)(b + i + 7);
            if (disp is 0 or > 0xffff) continue;
            field = (byte)disp;
            site = PARSE_FN + (uint)i;
            if (disp > 0xff)
            {
                problem = $"\"{g.Attribute}\" is read into +0x{disp:x}, which does not fit a byte patch";
                return false;
            }
            return true;
        }
        problem = $"nothing in 0x{PARSE_FN:x}..0x{PARSE_FN_END:x} reads \"{g.Attribute}\"";
        return false;
    }

    static bool IsText(IntPtr at, string s)
    {
        for (int i = 0; i < s.Length; i++) if (((byte*)at)[i] != (byte)s[i]) return false;
        return ((byte*)at)[s.Length] == 0;
    }

    /// <summary>
    /// Clear the engine's own paused flag, for a menu that is already open.
    /// </summary>
    /// <remarks>
    /// The byte is the one <c>ZEngineDataBase::PauseScene</c> writes, reached the way the game
    /// reaches it. Only ever written when it is actually set, and only ever to 0, so a wrong guess
    /// about the chain cannot do anything but nothing.
    /// </remarks>
    static void Resume()
    {
        try
        {
            var eng = Mem.Va(ENGINE_SINGLETON);
            if (!Mem.Readable(eng, 4)) return;
            var obj = *(IntPtr*)eng;
            if ((nint)obj <= 0x1000000 || !Mem.Readable(obj + ENGINE_DB, 4)) return;
            var db = *(IntPtr*)(obj + ENGINE_DB);
            if ((nint)db <= 0x1000000 || !Mem.Readable(db + SCENE_PAUSED, 1)) return;
            var flag = (byte*)(db + SCENE_PAUSED);
            if (*flag != 1) return;
            Mem.Patch((IntPtr)flag, 1, () => *flag = 0);
            Win32.Log("slowdown: the scene was paused, resumed it");
        }
        catch (Exception e) { Win32.Log("slowdown: resume " + e.Message); }
    }

    static string Dump(IntPtr at, int n)
    {
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < n; i++) sb.Append(((byte*)at)[i].ToString("x2")).Append(' ');
        return sb.ToString().TrimEnd();
    }
}
