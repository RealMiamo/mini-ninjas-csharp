namespace MiniNinjas.Overlay.Console;

/// <summary>
/// Keys bound to commands: <c>bind</c>, <c>unbind</c>.
/// </summary>
/// <remarks>
/// A bind holds GROUPS separated by <c>,</c>. <c>bind k slowdown off , slowdown on</c> makes
/// two groups and each press runs the next one, so one key toggles. What is inside a group is an
/// ordinary command line - <c>;</c> chaining and <c>wait &lt;sec&gt;</c> are handled by
/// <see cref="DevConsole.Run"/>, the same code a typed line goes through, so a chain behaves
/// identically whether it was typed or bound.
/// <para>
/// A group marked <c>hold</c> repeats while the key is down at its <c>wait</c> rate, which is how
/// <c>bind pageup hold pov +5 ; wait 0.05</c> zooms smoothly instead of once per press.
/// </para>
/// <para>
/// ⚠ BOUND KEYS FIRE WHILE THE CONSOLE IS SHUT, which is the point of them, so they are polled
/// from the frame tick rather than the console's key handling - and deliberately NOT polled while
/// it is open, or typing a command would trigger binds letter by letter.
/// </para>
/// <para>
/// ⚠ THE POLL GOES THROUGH THE TRAMPOLINE. While the console is open the overlay suppresses
/// GetAsyncKeyState for the game, so reading it the ordinary way would always say "up".
/// </para>
/// </remarks>
internal static class Binds
{
    sealed class Group
    {
        public string Text = "";
        public bool Hold;
        public float Rate = 0.1f;            // the JS default: 0.1 s between repeats
    }

    sealed class Bind
    {
        public List<Group> Groups = [];
        public string Raw = "";               // as typed, which is what gets saved
        public int Next;                 // which group the next press runs
        public bool Down;
        public long NextRepeatMs;
    }

    static readonly Dictionary<int, Bind> _binds = [];

    public static int Count => _binds.Count;

    // ── key names, as the JS console spells them ─────────────────────────────────────────────
    static readonly Dictionary<string, int> _named = new(StringComparer.OrdinalIgnoreCase)
    {
        ["pageup"] = 0x21, ["pagedown"] = 0x22, ["end"] = 0x23, ["home"] = 0x24,
        ["left"] = 0x25, ["up"] = 0x26, ["right"] = 0x27, ["down"] = 0x28,
        ["insert"] = 0x2d, ["delete"] = 0x2e, ["space"] = 0x20, ["tab"] = 0x09,
        ["enter"] = 0x0d, ["backspace"] = 0x08, ["escape"] = 0x1b, ["esc"] = 0x1b,
        ["numlock"] = 0x90, ["plus"] = 0xbb, ["minus"] = 0xbd,
        ["comma"] = 0xbc, ["period"] = 0xbe, ["slash"] = 0xbf,
        ["semicolon"] = 0xba, ["lbracket"] = 0xdb, ["rbracket"] = 0xdd,
        // the JS console's own names for these
        ["del"] = 0x2e, ["numplus"] = 0x6b, ["numminus"] = 0x6d, ["nummul"] = 0x6a, ["numdiv"] = 0x6f,
        // the mouse's middle button and its side buttons (the left and right ones are the game's)
        ["mouse3"] = 0x04, ["mouse4"] = 0x05, ["mouse5"] = 0x06,
    };

    /// <summary>The JS console's RESERVED_VK: binding these would take the console's own keys.</summary>
    static readonly Dictionary<int, string> _reserved = new() { [0x43] = "c (opens the console)", [0x1b] = "esc (closes the console)" };

    public static int? KeyToVk(string name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        if (_named.TryGetValue(name, out var vk)) return vk;
        if (name.Length == 1)
        {
            char c = char.ToUpperInvariant(name[0]);
            if (c is >= 'A' and <= 'Z' or >= '0' and <= '9') return c;
        }
        if (name.Length is 2 or 3 && name[0] is 'f' or 'F' && int.TryParse(name[1..], out var fn)
            && fn is >= 1 and <= 24) return 0x6f + fn;          // F1 = 0x70
        if (name.Length > 3 && name.StartsWith("num", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(name[3..], out var np) && np is >= 0 and <= 9) return 0x60 + np;
        return null;
    }

    public static string VkToKey(int vk)
    {
        foreach (var kv in _named) if (kv.Value == vk) return kv.Key;
        if (vk is >= 'A' and <= 'Z' or >= '0' and <= '9') return ((char)vk).ToString().ToLowerInvariant();
        if (vk is >= 0x70 and <= 0x87) return "f" + (vk - 0x6f);
        if (vk is >= 0x60 and <= 0x69) return "num" + (vk - 0x60);
        return "vk" + vk;
    }

    /// <summary>Parse and store one bind. Returns whether it took, and what to print.</summary>
    public static (bool Ok, string Message) Register(string key, string rest)
    {
        var vk = KeyToVk(key);
        if (vk is null)
            return (false, $"unknown key '{key}'  (letters, digits, f1-f12, num0-num9, pageup, home, mouse3-mouse5, ...)");
        if (_reserved.TryGetValue(vk.Value, out var why)) return (false, "key reserved: " + why);

        var b = new Bind();
        foreach (var raw in rest.Split(','))
        {
            var text = raw.Trim();
            if (text.Length == 0) continue;
            var g = new Group();

            if (text.StartsWith("hold", StringComparison.OrdinalIgnoreCase)
                && (text.Length == 4 || text[4] == ' '))
            {
                g.Hold = true;
                text = text[4..].Trim();
            }

            // a `wait` inside a held group doubles as its repeat rate
            foreach (var step in text.Split(';'))
            {
                var t = step.Trim();
                if (t.StartsWith("wait ", StringComparison.OrdinalIgnoreCase)
                    && float.TryParse(t[5..].Trim(), System.Globalization.NumberStyles.Float,
                                      System.Globalization.CultureInfo.InvariantCulture, out var w))
                    g.Rate = Math.Max(0.03f, w);                 // the JS floor: 30 ms
            }

            // reject an unknown command now, while there is somewhere to report it
            foreach (var step in text.Split(';'))
            {
                var t = step.Trim();
                if (t.Length == 0 || t.StartsWith("wait ", StringComparison.OrdinalIgnoreCase)) continue;
                var name = t.Split(' ')[0];
                // (a mod's command counts: its mod connects after the saved binds are loaded)
                if (!Commands.Exists(name) && !Commands.IsModName(name)) return (false, $"unknown command '{name}' in bind");
            }

            g.Text = text;
            if (g.Text.Length > 0) b.Groups.Add(g);
        }
        if (b.Groups.Count == 0) return (false, "nothing to bind");

        b.Raw = rest.Trim();
        _binds[vk.Value] = b;
        Save();
        var how = b.Groups.Count > 1 ? $"{b.Groups.Count} groups, one per press" : "one group";
        return (true, $"bound {VkToKey(vk.Value)} → {rest.Trim()}   ({how})");
    }

    public static bool Unbind(string key)
    {
        var vk = KeyToVk(key);
        if (vk is null || !_binds.Remove(vk.Value)) return false;
        Save();
        return true;
    }

    public static void Clear() { _binds.Clear(); Save(); }

    /// <summary>
    /// Store the binds in the launcher's save file, in the shape the Python launcher wrote.
    /// </summary>
    /// <remarks>
    /// The JS console saved <c>{ "<key>": "<the command text>" }</c>, and that is exactly what
    /// <see cref="Register"/> takes back in - so a bind saved by either build loads in the other.
    /// </remarks>
    static void Save()
    {
        var sb = new System.Text.StringBuilder("{");
        bool first = true;
        foreach (var kv in _binds.OrderBy(k => VkToKey(k.Key)))
        {
            if (!first) sb.Append(',');
            first = false;
            sb.Append(' ').Append(UserSave.Quote(VkToKey(kv.Key))).Append(": ")
              .Append(UserSave.Quote(kv.Value.Raw));
        }
        sb.Append(first ? "}" : " }");
        UserSave.Set("binds", sb.ToString());
    }

    /// <summary>Re-register whatever the save file holds. Called once the console is up.</summary>
    public static void LoadSaved()
    {
        int n = 0;
        foreach (var kv in UserSave.Object("binds"))
        {
            // ⚠ GO THROUGH Register, so a saved bind is parsed and VALIDATED exactly as a typed
            // one is. A bind naming a command this build no longer has is then refused with a
            // reason, instead of sitting in the table and failing silently on every press.
            var (ok, msg) = Register(kv.Key, UserSave.Unquote(kv.Value));
            if (ok) n++;
            else Win32.Log($"binds: dropped '{kv.Key}' - {msg}");
        }
        if (n > 0) Win32.Log($"binds: restored {n}");
    }

    public static void List()
    {
        if (_binds.Count == 0)
        { DevConsole.Log("no binds  (bind <key> <cmd>[; <cmd>][, <cmd>...])"); return; }
        DevConsole.Log($"{_binds.Count} bind(s):");
        foreach (var kv in _binds.OrderBy(k => VkToKey(k.Key)))
        {
            var parts = kv.Value.Groups.Select(g => (g.Hold ? "hold " : "") + g.Text);
            DevConsole.Log($"  {VkToKey(kv.Key),-10} {string.Join(" , ", parts)}");
        }
    }

    /// <summary>Poll the bound keys and run what is due. Called every frame.</summary>
    public static void Tick()
    {
        if (_binds.Count == 0 || DevConsole.Open) return;   // typing is not pressing
        long now = Environment.TickCount64;

        foreach (var kv in _binds)
        {
            var b = kv.Value;
            bool down = (InputBlock.RealAsyncKeyState(kv.Key) & 0x8000) != 0;
            if (down && !b.Down)
            {
                b.Down = true;
                var g = b.Groups[b.Next % b.Groups.Count];
                b.Next++;
                DevConsole.Run(g.Text, echo: false);
                b.NextRepeatMs = now + (long)(g.Rate * 1000);
            }
            else if (down)
            {
                // only the group that was actually pressed repeats, and only if it asked to
                var g = b.Groups[(b.Next - 1 + b.Groups.Count) % b.Groups.Count];
                if (g.Hold && now >= b.NextRepeatMs)
                {
                    DevConsole.Run(g.Text, echo: false);
                    b.NextRepeatMs = now + (long)(g.Rate * 1000);
                }
            }
            else b.Down = false;
        }
    }
}
