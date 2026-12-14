using System.Runtime.InteropServices;

namespace MiniNinjas.Overlay.Console;

/// <summary>
/// The in-game console: scrollback, an input line, and a command table.
/// </summary>
/// <remarks>
/// The C# replacement for dev_console.js. Drawn inside the game's frame through the same
/// EndScene hook the achievement popup uses, so it works in exclusive fullscreen.
/// <para>
/// ⚠ KEYS ARE POLLED, NOT HOOKED. GetAsyncKeyState on the render thread is what the JS console
/// does too: the game owns the message loop and its DirectInput grabs the keyboard, so a WM_CHAR
/// hook sees nothing while it has focus. Polling means handling key-repeat ourselves, which is
/// what <see cref="_held"/> is for.
/// </para>
/// </remarks>
internal static class DevConsole
{
    public static bool Open { get; private set; }

    const int MaxLines = 400;
    static readonly List<string> _lines = [];
    static readonly List<string> _history = [];
    static readonly object _gate = new();
    static string _input = "";
    static int _historyAt = -1;
    static int _scroll;

    static readonly Dictionary<int, long> _held = [];
    static readonly Dictionary<int, long> _repeat = [];
    static long _lastPoll;

    /// <summary>Lines logged on this thread go here too while <see cref="Captured"/> runs.</summary>
    [ThreadStatic] static List<string>? _capture;

    /// <summary>
    /// Run <paramref name="run"/> and return every line it logged on this thread: a mod's command (ModApi)
    /// gets back what the command printed. Lines a <c>wait</c> put off come later and are not in it.
    /// </summary>
    public static List<string> Captured(Action run)
    {
        var prev = _capture;
        var mine = new List<string>();
        _capture = mine;
        try { run(); }
        finally { _capture = prev; }
        return mine;
    }

    public static void Log(string s)
    {
        if (_capture is { } cap) cap.AddRange(s.Split('\n'));
        lock (_gate)
        {
            foreach (var part in s.Split('\n')) _lines.Add(part);
            // ⚠ A SELECTION IS A PAIR OF INDICES, so trimming the front of the buffer moves what
            // it points at. Without this shift, a selection made before a chatty command would
            // quietly come to mean different lines than the ones highlighted.
            while (_lines.Count > MaxLines) _lines.RemoveAt(0);
            _scroll = 0;
        }
    }

    /// <summary>What Ctrl+C takes when nothing is selected, until the next command. Null = all of the output.</summary>
    static string? _toCopy;

    /// <summary>Log an answer that is wanted by itself: Ctrl+C copies just this, not everything above it.</summary>
    public static void LogToCopy(string s) { Log(s); _toCopy = s; }

    // ── mouse, fed by InputBlock from the DirectInput deltas it is suppressing ──────────
    public static int VX { get; private set; }
    public static int VY { get; private set; }

    public static void MouseMove(int dx, int dy)
    {
        VX = Math.Clamp(VX + dx, 0, Math.Max(1, Renderer.ScreenW));
        VY = Math.Clamp(VY + dy, 0, Math.Max(1, Renderer.ScreenH));
    }

    /// <summary>The left button, from the DirectInput state the overlay is suppressing.</summary>
    public static bool MouseHeld { get; private set; }

    public static void MouseButton(bool down)
    {
        bool wasDown = MouseHeld;
        MouseHeld = down;
        // a drag is a held button plus movement, so the panel is told on every poll, not on edges
        try { Shading.ShadingPanel.Mouse(VX, VY, down); } catch { }

        // ⚠ THE PANEL OWNS THE MOUSE ONLY WHERE IT IS, not whenever it is open. This first read
        // `|| ShadingPanel.Open`, which disabled text selection completely: the panel restores
        // itself as open from the saved shading state, so it is open from the moment the game
        // starts for anyone who has used it.
        if (!Open || Shading.ShadingPanel.Covers(VX, VY)) return;
        try
        {
            if (down && !wasDown)
            {
                if (ConsoleView.OverOutput(VY))
                {
                    _selA = _selB = ConsoleView.HitTest(VX, VY);
                    _dragged = false;
                }
                else ClearSelection();            // a press off the text clears it
            }
            else if (down && _selA.Row >= 0)
            {
                var at = ConsoleView.HitTest(VX, VY);
                if (at != _selB) _dragged = true;
                _selB = at;                        // drag extends, character by character
            }
            else if (!down && wasDown && _selA.Row >= 0 && !_dragged)
            {
                // A CLICK WITH NO DRAG TAKES THE WHOLE ROW. Character selection makes a bare
                // click a zero-width selection, i.e. nothing - but clicking a line to grab it is
                // the thing people do first, and it worked before this got finer. So a press and
                // release without movement means "that row"; dragging means "exactly this".
                _selA = (_selA.Row, 0);
                _selB = (_selA.Row, ConsoleView.RowText(_selA.Row).Length);
            }
        }
        catch { }
    }

    // ── selecting output, so it can be copied out of the game ───────────────────────────────
    // ── selecting output, so it can be copied out of the game ───
    // ⚠ IN (ROW, COLUMN) OF WHAT IS DRAWN, not log-line indices. Selection used to be whole
    // log lines, which cannot express "this bit of that line" — and the rows on screen are
    // wrapped pieces of lines, so the screen is the only space in which a mouse position means
    // anything. The consequence is that a selection does not survive scrolling or new output:
    // it is a transient thing you make and copy straight away, which is how it gets used.
    static (int Row, int Col) _selA = (-1, 0), _selB = (-1, 0);
    static bool _dragged;

    /// <summary>The selected span in drawn (row, column) space; row -1 means nothing selected.</summary>
    public static ((int Row, int Col) A, (int Row, int Col) B) SelectionSpan() => (_selA, _selB);

    public static void ClearSelection() { _selA = _selB = (-1, 0); _dragged = false; }

    /// <summary>
    /// Copy the selection — or the whole buffer when nothing is selected — to the clipboard.
    /// </summary>
    /// <remarks>
    /// ⚠ COPYING ALL OF IT IS THE NO-SELECTION CASE ON PURPOSE. Ctrl+C with nothing selected would
    /// otherwise do nothing visible, and the reason to want output out of the game is almost always
    /// "paste me that error", which is the whole buffer. Dragging first narrows it.
    /// <para>
    /// The copy takes the RAW log lines, not the wrapped rows that were drawn: wrapping is a
    /// display decision, and pasting text broken at the window's width (with the continuation
    /// indents) would be worse than useless.
    /// </para>
    /// </remarks>
    public static void CopySelection()
    {
        string text, what;
        if (_selA.Row >= 0 && _selB.Row >= 0)
        {
            text = ConsoleView.SelectedText(_selA, _selB);
            what = text.Length <= 60
                ? "\"" + text.Replace("\r", "").Replace("\n", " ") + "\""
                : text.Length + " characters";
        }
        else if (_toCopy is { } only)
        {
            text = only;
            what = "\"" + only + "\"";
        }
        else
        {
            string[] lines = Lines;
            if (lines.Length == 0) { Log("nothing to copy"); return; }
            text = string.Join(Environment.NewLine, lines);
            what = $"all {lines.Length} lines";
        }
        if (string.IsNullOrEmpty(text)) { Log("nothing selected to copy"); return; }

        if (Win32.SetClipboardText(text)) Log("copied " + what);
        else Log("could not reach the clipboard — another program is holding it; try again");
    }

    public static void MouseWheel(int dz)
    {
        lock (_gate) _scroll = Math.Max(0, _scroll + (dz > 0 ? 3 : -3));
    }

    /// <summary>Shut without going through the key path.</summary>
    public static void ForceClose() { Open = false; }

    /// <summary>Open the console because something else asked — the menu's Servers button.</summary>
    public static void ForceOpen() { Open = true; }

    public static void Clear() { lock (_gate) { _lines.Clear(); _scroll = 0; } _toCopy = null; }

    public static string[] Lines { get { lock (_gate) return [.. _lines]; } }
    public static string Input => _input;
    public static int Scroll => _scroll;

    /// <summary>Called once per frame from the EndScene detour.</summary>
    public static void Tick()
    {
        var now = Environment.TickCount64;
        if (now - _lastPoll < 16) return;         // once a frame is plenty
        _lastPoll = now;

        // ⚠ EDGE-ONLY FOR TOGGLES. The repeating helper flipped the console open and shut on
        // every poll for as long as the key was down - the log showed five OPENs in thirty seconds
        // from one press. Repeat belongs on backspace, the arrows and typing, nowhere else.
        // ⚠ CTRL IS READ BEFORE ANYTHING ELSE. TypedChars walks vk 0x20..0x5A, so without this
        // Ctrl+C would ALSO type a "c" onto the command line — and the plain C key opens the
        // console, so Ctrl+C in-game would have opened it too.
        bool ctrl = (Raw(VK_CONTROL) & 0x8000) != 0;

        if (!ctrl && (Once(VK_OEM_3) || (!Open && Once('C')))) { Toggle(); return; }
        if (Once(VK_OEM_3)) { Toggle(); return; }
        if (!Open) return;

        if (ctrl && Once('C')) { CopySelection(); return; }
        if (ctrl && Once('A')) { SelectAll(); return; }
        if (ctrl && Once('V')) { Paste(); return; }

        // ⚠ THE PRESET NAME FIELD IS HANDLED FIRST, BEFORE ESCAPE AND ENTER. It has to be literally
        // first: with this below them, Enter reached Submit() — which returns straight away on an
        // empty command line — so naming a preset and pressing Enter did nothing at all, and Esc
        // closed the whole console instead of cancelling the field.
        if (Shading.ShadingPanel.EntryOpen)
        {
            if (Once(VK_RETURN)) { Shading.ShadingPanel.Key('\r'); return; }
            if (Once(VK_ESCAPE)) { Shading.ShadingPanel.Key((char)27); return; }
            if (Repeat(VK_BACK)) { Shading.ShadingPanel.Key('\b'); return; }
            foreach (var c in TypedChars()) Shading.ShadingPanel.Key(c);
            return;
        }

        // ⚠ ASK Once() ONCE. It is edge-triggered: the first call records the key as held and
        // every later call in the same press answers false, so testing it twice in one frame ate
        // the press and the console could not be closed at all.
        if (Once(VK_ESCAPE)) { Open = false; ClearSelection(); return; }
        if (Once(VK_RETURN)) { Submit(); return; }
        if (Once(VK_TAB)) { Complete(); return; }
        // ⚠ UP/DOWN BELONG TO THE SUGGESTION LIST WHILE IT IS SHOWING. Only when there is no
        // list do they walk the history - that is the order the JS console uses.
        // ⚠ THE PANEL ONLY TAKES THE ARROWS WHEN NOTHING IS BEING TYPED. Up and down belong to
        // the suggestion list and the history first; stealing them whenever the panel happened to
        // be open would break completing a command, which is the more common thing to be doing.
        // Left and right are the panel's regardless - the input line has no use for them.
        bool panel = Shading.ShadingPanel.Open;
        if (panel && _input.Length == 0)
        {
            if (Once(VK_UP)) { Shading.ShadingPanel.Key(VK_UP); return; }
            if (Once(VK_DOWN)) { Shading.ShadingPanel.Key(VK_DOWN); return; }
        }
        if (panel)
        {
            if (Repeat(VK_LEFT)) { Shading.ShadingPanel.Key(VK_LEFT); return; }
            if (Repeat(VK_RIGHT)) { Shading.ShadingPanel.Key(VK_RIGHT); return; }
        }
        if (Once(VK_UP)) { if (HasList) CompMove(-1); else Recall(+1); return; }
        if (Once(VK_DOWN)) { if (HasList) CompMove(+1); else Recall(-1); return; }
        if (Repeat(VK_BACK) && _input.Length > 0) { _input = _input[..^1]; return; }
        if (Repeat(VK_PRIOR)) { lock (_gate) _scroll = Math.Min(_scroll + 5, Math.Max(0, _lines.Count - 5)); return; }
        if (Repeat(VK_NEXT)) { lock (_gate) _scroll = Math.Max(0, _scroll - 5); return; }

        if (!ctrl) foreach (var c in TypedChars()) if (_input.Length < 120) _input += c;
    }

    /// <summary>
    /// Paste the clipboard onto the command line.
    /// </summary>
    /// <remarks>
    /// ⚠ ONE LINE ONLY, AND PRINTABLE ONLY. The clipboard can hold anything — several lines,
    /// tabs, a whole file — while the command line is one line that Enter dispatches. Everything
    /// from the first line break on is dropped rather than silently joined into one unreadable
    /// command, and the length cap is the same 120 the typing path uses.
    /// </remarks>
    public static void Paste()
    {
        var text = Win32.GetClipboardText();
        if (string.IsNullOrEmpty(text)) { Log("nothing on the clipboard"); return; }

        int nl = text.IndexOfAny(NewlineChars);
        bool trimmed = nl >= 0;
        if (trimmed) text = text[..nl];

        var sb = new System.Text.StringBuilder();
        foreach (var c in text)
            if (c >= ' ' && c <= '~' && _input.Length + sb.Length < 120) sb.Append(c);
        if (sb.Length == 0) { Log("nothing on the clipboard that can be typed"); return; }

        _input += sb.ToString();
        if (trimmed) Log("pasted the first line (the rest had line breaks)");
    }

    static readonly char[] NewlineChars = ['\r', '\n'];

    /// <summary>Select the whole buffer, so Ctrl+A then Ctrl+C reads the way it does anywhere.</summary>
    public static void SelectAll()
    {
        int rows = ConsoleView.RowCount;
        if (rows == 0) return;
        _selA = (0, 0);
        _selB = (rows - 1, ConsoleView.RowText(rows - 1).Length);
        _dragged = true;
    }

    /// <summary>
    /// The printable characters pressed this tick.
    /// </summary>
    /// <remarks>
    /// Split out so the shading panel's preset-name field reads typing through exactly the same
    /// path as the command line — key repeat, shift handling and the OEM keys included. A second
    /// copy of this loop would drift from it.
    /// </remarks>
    static List<char> TypedChars()
    {
        var outv = new List<char>();
        bool shift = (Raw(VK_SHIFT) & 0x8000) != 0;
        for (int vk = 0x20; vk <= 0x5A; vk++)
        {
            if (vk == VK_OEM_3) continue;
            if (!Repeat(vk)) continue;
            char c = Translate(vk, shift);
            if (c != '\0') outv.Add(c);
        }
        foreach (var vk in new[] { VK_OEM_MINUS, VK_OEM_PLUS, VK_OEM_PERIOD, VK_OEM_COMMA, VK_OEM_2 })
        {
            if (!Repeat(vk)) continue;
            char c = Translate(vk, shift);
            if (c != '\0') outv.Add(c);
        }
        return outv;
    }

    static void Toggle()
    {
        Open = !Open;
        // ⚠ THE RELEASE GOES THROUGH DIRECTINPUT, NOT keybd_event. See FlushHeldKeys: the game
        // keeps its own held-key state from buffered DI events, so it has to be handed key-ups.
        if (Open) InputBlock.FlushHeldKeys();
        // ⚠ NO BANNER. The JS console opens to an empty buffer and says nothing about what
        // it is built from; announcing "C#" here is a difference the user would see every time.
        Win32.Log("console: " + (Open ? "OPEN" : "closed"));
    }

    /// <summary>
    /// Tab completion: the command on the first word, its sub-words after that.
    /// </summary>
    /// <remarks>
    /// Completes to the longest shared prefix rather than jumping to the first match, so a
    /// half-typed word never turns into the wrong command; the candidates are listed instead.
    /// </remarks>
    // ── completion, laid out the way the JS console does it ─────────────────────────────
    static int _compIdx;

    /// <summary>The word being typed, what precedes it, and everything it could become.</summary>
    public static (string Base, string Word, string[] List) CompletionCtx()
    {
        var input = _input;
        int sp = input.LastIndexOf(' ');
        string word = sp < 0 ? input : input[(sp + 1)..];
        string bas = sp < 0 ? "" : input[..(sp + 1)];
        var done = bas.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string first = done.Length > 0 ? done[0].ToLowerInvariant() : "";

        string[] cands =
            done.Length == 0 ? Commands.Names :
            done.Length == 1 ? Commands.SubNames(first) :
            first == "bind" ? Commands.Names :
            done.Length == 2 ? Commands.ThirdNames(first, done[1]) :
            done.Length == 3 && first == "player" ? Commands.ThirdNames("pos", done[2]) : [];

        var list = cands.Where(c => c.StartsWith(word, StringComparison.OrdinalIgnoreCase)).ToArray();
        return (bas, word, list);
    }

    public static bool HasList => _input.Length > 0 && CompletionCtx().List.Length > 0;
    public static int CompIndex => _compIdx;

    static void CompMove(int d)
    {
        var n = CompletionCtx().List.Length;
        if (n == 0) return;
        _compIdx = ((_compIdx + d) % n + n) % n;
    }

    static void Complete()
    {
        var (bas, _, list) = CompletionCtx();
        if (list.Length == 0) return;
        _input = bas + list[_compIdx % list.Length] + " ";
        _compIdx = 0;
    }

    static void Recall(int dir)
    {
        lock (_gate)
        {
            if (_history.Count == 0) return;
            _historyAt = Math.Clamp(_historyAt + dir, -1, _history.Count - 1);
            _input = _historyAt < 0 ? "" : _history[_history.Count - 1 - _historyAt];
        }
    }

    static void Submit()
    {
        var line = _input.Trim();
        _input = "";
        _historyAt = -1;
        if (line.Length == 0) return;
        lock (_gate) _history.Add(line);
        Run(line, echo: true);
    }

    // ── one path for every command line, however it arrived ─────────────────────────────────
    static readonly List<(long AtMs, string Cmd)> _deferred = [];

    /// <summary>
    /// Run a command line: several commands chained with <c>;</c>, and <c>wait &lt;sec&gt;</c>
    /// putting off everything after it.
    /// </summary>
    /// <remarks>
    /// Typed lines and bound keys come through here together, so a chain behaves the same whether
    /// it was typed or bound - which matters because a bind is usually written by typing it first.
    /// <para>
    /// ⚠ A BOUND COMMAND DOES NOT ECHO. Keys fire while the console is shut and some repeat
    /// every frame while held; echoing those would bury the scrollback under thousands of lines.
    /// What a command itself prints still shows, because that is a result, not an echo.
    /// </para>
    /// </remarks>
    public static void Run(string line, bool echo = true)
    {
        _toCopy = null;
        if (echo) Log("] " + line);
        // ⚠ THE SCROLLBACK IS NOT A LOG. If a command throws before printing, or the table is
        // empty, the console looks identical to one that simply ignored the key. This says which.
        Win32.Log("console: submit " + line);

        float delay = 0;
        foreach (var raw in line.Split(';'))
        {
            var step = raw.Trim();
            if (step.Length == 0) continue;
            if (step.StartsWith("wait ", StringComparison.OrdinalIgnoreCase)
                && float.TryParse(step[5..].Trim(), out var w))
            { delay += Math.Max(0, w); continue; }

            if (delay <= 0) Dispatch(step);
            else lock (_gate) _deferred.Add((Environment.TickCount64 + (long)(delay * 1000), step));
        }
    }

    /// <summary>
    /// Run a command line on the GAME thread, from any thread: the session's server rules arrive
    /// on the socket thread, and commands touch engine state, so they wait for the next frame.
    /// </summary>
    /// <remarks>
    /// Same <c>;</c> chaining and <c>wait &lt;sec&gt;</c> as <see cref="Run"/>, but EVERY step is
    /// deferred, even the first. Order is kept: steps due at the same moment run in the order
    /// they were added.
    /// </remarks>
    public static void Queue(string line, string why)
    {
        Log($"] {line}   ({why})");
        Win32.Log($"console: queued {line} ({why})");
        long now = Environment.TickCount64;
        float delay = 0;
        foreach (var raw in line.Split(';'))
        {
            var step = raw.Trim();
            if (step.Length == 0) continue;
            if (step.StartsWith("wait ", StringComparison.OrdinalIgnoreCase)
                && float.TryParse(step[5..].Trim(), out var w))
            { delay += Math.Max(0, w); continue; }
            lock (_gate) _deferred.Add((now + (long)(delay * 1000), step));
        }
    }

    static void Dispatch(string step)
    {
        try
        {
            Commands.Run(step);
            Win32.Log("console: dispatched ok");
        }
        catch (Exception e)
        {
            Log("error: " + e.Message);
            Win32.Log("console: command threw: " + e);
        }
    }

    /// <summary>Run anything a <c>wait</c> put off. Called every frame.</summary>
    public static void RunDeferred()
    {
        long now = Environment.TickCount64;
        while (true)
        {
            string? due = null;
            lock (_gate)
            {
                for (int i = 0; i < _deferred.Count; i++)
                {
                    if (_deferred[i].AtMs > now) continue;
                    due = _deferred[i].Cmd;
                    _deferred.RemoveAt(i);
                    break;
                }
            }
            if (due is null) return;
            Dispatch(due);
        }
    }

    /// <summary>
    /// ⚠ READ THROUGH THE TRAMPOLINE. While the console is open GetAsyncKeyState is suppressed
    /// for the game, so asking it the normal way would return 0 and the console could not be
    /// typed in at all.
    /// </summary>
    static short Raw(int vk) => InputBlock.RealAsyncKeyState(vk);

    /// <summary>True once per press. For toggles and anything that must not repeat.</summary>
    static bool Once(int vk)
    {
        bool down = (Raw(vk) & 0x8000) != 0;
        if (!down) { _held.Remove(vk); return false; }
        if (_held.ContainsKey(vk)) return false;
        _held[vk] = Environment.TickCount64;
        return true;
    }

    /// <summary>True on press, then repeating after a hold. For backspace, arrows and typing.</summary>
    static bool Repeat(int vk)
    {
        bool down = (Raw(vk) & 0x8000) != 0;
        var now = Environment.TickCount64;
        if (!down) { _held.Remove(vk); _repeat.Remove(vk); return false; }
        if (!_held.TryGetValue(vk, out var since)) { _held[vk] = now; _repeat[vk] = now; return true; }
        if (now - since < 420) return false;
        if (_repeat.TryGetValue(vk, out var last) && now - last < 40) return false;
        _repeat[vk] = now;
        return true;
    }

    static char Translate(int vk, bool shift)
    {
        if (vk >= 'A' && vk <= 'Z') return shift ? (char)vk : char.ToLowerInvariant((char)vk);
        if (vk >= '0' && vk <= '9') return shift ? ")!\"#$%&'()"[vk - '0'] : (char)vk;
        return vk switch
        {
            0x20 => ' ',
            VK_OEM_MINUS => shift ? '_' : '-',
            VK_OEM_PLUS => shift ? '+' : '=',
            VK_OEM_PERIOD => shift ? '>' : '.',
            VK_OEM_COMMA => shift ? '<' : ',',
            VK_OEM_2 => shift ? '?' : '/',
            _ => '\0',
        };
    }

    const int VK_BACK = 0x08, VK_RETURN = 0x0D, VK_SHIFT = 0x10, VK_ESCAPE = 0x1B;
    const int VK_CONTROL = 0x11;
    const int VK_TAB = 0x09;
    const int VK_PRIOR = 0x21, VK_NEXT = 0x22, VK_UP = 0x26, VK_DOWN = 0x28;
    const int VK_LEFT = 0x25, VK_RIGHT = 0x27;
    const int VK_OEM_1 = 0xBA, VK_OEM_PLUS = 0xBB, VK_OEM_COMMA = 0xBC;
    const int VK_OEM_MINUS = 0xBD, VK_OEM_PERIOD = 0xBE, VK_OEM_2 = 0xBF, VK_OEM_3 = 0xC0;


}
