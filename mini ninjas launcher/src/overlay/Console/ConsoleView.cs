namespace MiniNinjas.Overlay.Console;

/// <summary>
/// Draws the console, laid out to match the JS one it replaces.
/// </summary>
/// <remarks>
/// ⚠ TEXT ONLY — THERE IS NO PANEL BACKGROUND. The JS console draws nothing but ID3DXFont calls,
/// and the first C# version invented a filled panel drawn through ID3DXSprite with a scaling
/// SetTransform. That was wrong twice over: it did not look like the original, and it is the
/// prime suspect for two crashes that happened while the console was open. Drawing only text uses
/// exactly the path that has been stable all along — DrawTextW saves and restores device state
/// internally, so there is nothing to corrupt.
/// <para>
/// The input line is syntax-coloured the same way: a known command blue, an unknown one red,
/// numbers green, recognised sub-words yellow.
/// </para>
/// </remarks>
internal static class ConsoleView
{
    const uint ColHeader = 0xFF8AB4F8;   // "MN DEV TERMINAL"
    const uint ColLine = 0xFFC8C8C8;
    const uint ColSel = 0xFFFFE08A;      // a selected row, drawn bright
    const uint ColDim = 0xFF6A6A6E;
    const uint ColText = 0xFFE8E8E8;
    const uint ColCmdOk = 0xFF8AB4F8;
    const uint ColCmdBad = 0xFFF08A8A;
    const uint ColNumber = 0xFF9AE68A;
    const uint ColSub = 0xFFFFE08A;

    public static void Draw()
    {
        int sw = Renderer.ScreenW, sh = Renderer.ScreenH;
        int panelH = Math.Max(160, sh * 40 / 100);
        int top = sh - panelH;
        int lh = Math.Max(16, sh / 60);
        int cw = Renderer.CharW;

        int y = top + 10;
        Renderer.DrawLine("MN DEV TERMINAL", 24, y, ColHeader);
        y += lh + 4;

        // ⚠ WRAPPED, NOT CLIPPED. A long line — `help`, a `world` listing, the engine diagnosis —
        // used to run off the right edge and the rest of it was simply unreadable. Wrapping happens
        // here, at draw time, rather than in the log: the width depends on the resolution and on
        // the font's measured character width, neither of which the writer of a line can know.
        var lines = DevConsole.Lines;
        int cols = Math.Max(20, (sw - 48) / Math.Max(1, cw));
        var rows = new List<(string Text, int Line)>();
        for (int i = 0; i < lines.Length; i++)
            foreach (var piece in Wrap(lines[i], cols))
                rows.Add((piece, i));

        int maxLines = Math.Max(1, (panelH - 60) / lh);
        int start = Math.Max(0, rows.Count - maxLines - DevConsole.Scroll);

        // what the mouse and the copy need: the exact text drawn on each row, and where it sits
        int shown = Math.Max(0, Math.Min(maxLines, rows.Count - start));
        _rowTop = y;
        _rowHeight = lh;
        _rowX = TextX;
        _rowCharW = Math.Max(1, cw);
        _rowText = new string[shown];
        _rowLines = new int[shown];

        var (a, bb) = DevConsole.SelectionSpan();
        for (int i = start; i < rows.Count && i - start < maxLines; i++, y += lh)
        {
            var (text, line) = rows[i];
            int r = i - start;
            _rowText[r] = text;
            _rowLines[r] = line;

            // ⚠ THE HIGHLIGHT IS THREE TEXT DRAWS, NOT A FILLED RECT. This file's own history says
            // drawing anything but text is the prime suspect for two crashes with the console open,
            // so a character-level selection is shown by drawing the selected run in a different
            // colour. The font is monospace and its width is measured, so column N always lands on
            // the same pixel as the character drawn there.
            var (c0, c1) = SelectedRange(r, a, bb, text.Length);
            if (c1 <= c0)
            {
                Renderer.DrawLine(text, TextX, y, ColLine);
            }
            else
            {
                if (c0 > 0) Renderer.DrawLine(text[..c0], TextX, y, ColLine);
                Renderer.DrawLine(text[c0..c1], TextX + c0 * _rowCharW, y, ColSel);
                if (c1 < text.Length)
                    Renderer.DrawLine(text[c1..], TextX + c1 * _rowCharW, y, ColLine);
                Renderer.DrawLine("│", 12, y, ColSel);
            }
        }

        if (DevConsole.Scroll > 0)
            Renderer.DrawLine($"-- scrolled {DevConsole.Scroll} --", sw - 200, top + 10, ColDim);

        // ── the input line, coloured token by token ─────────────────────────────────────────
        int iy = sh - lh - 12;
        int px = 24;
        Renderer.DrawLine("]", px, iy, ColDim);
        px += 2 * cw;

        var toks = DevConsole.Input.Split(' ');
        bool cmdOk = toks.Length > 0 && Commands.Exists(toks[0]);
        var subs = toks.Length > 0 ? Commands.SubNames(toks[0]) : [];
        for (int i = 0; i < toks.Length; i++)
        {
            var t = toks[i];
            uint col = ColText;
            if (i == 0) col = cmdOk ? ColCmdOk : (t.Length > 0 ? ColCmdBad : ColText);
            else if (cmdOk && IsNumber(t)) col = ColNumber;
            else if (cmdOk && i == 1 && subs.Any(s => string.Equals(s, t, StringComparison.OrdinalIgnoreCase)))
                col = ColSub;
            else if (cmdOk && i == 2 && Commands.ThirdNames(toks[0], toks[1])
                                            .Any(s => string.Equals(s, t, StringComparison.OrdinalIgnoreCase)))
                col = ColSub;
            else if (cmdOk && i >= 1 && toks[0].Equals("scroll", StringComparison.OrdinalIgnoreCase)
                     && subs.Any(s => string.Equals(s, t, StringComparison.OrdinalIgnoreCase)))
                col = ColSub;
            if (t.Length > 0) Renderer.DrawLine(t, px, iy, col);
            px += (t.Length + 1) * cw;
        }
        if (Environment.TickCount64 / 500 % 2 == 0)
            Renderer.DrawLine("_", px - cw, iy, ColText);

        // ⚠ SUGGESTIONS GO ABOVE THE INPUT, not inline after it. Up to eight, the selected one
        // marked and highlighted, exactly as the JS console draws them.
        var (_, _, list) = DevConsole.CompletionCtx();
        if (DevConsole.Input.Length > 0 && list.Length > 0)
        {
            int maxShow = Math.Min(list.Length, 8);
            int sel = DevConsole.CompIndex % list.Length;
            for (int si = 0; si < maxShow; si++)
            {
                int yy = iy - lh * (maxShow - si);
                bool isSel = si == sel;
                Renderer.DrawLine((isSel ? "\u25ba " : "   ") + list[si], 40, yy,
                                  isSel ? 0xFFFFE08A : 0xFF9AA0A6);
            }
            Renderer.DrawLine("\u2191\u2193 Tab", sw - 120, iy - lh, ColDim);
        }

        // the console's own pointer, since the game's is suppressed while this is open
        Renderer.DrawLine("\u25ba", DevConsole.VX, DevConsole.VY, 0xFFFFFFFF);
    }

    /// <summary>Where the output text starts, and where a row's column 0 is.</summary>
    const int TextX = 24;

    // ── the layout the mouse reads back, written every frame by Draw ────────────────────────
    static string[] _rowText = [];
    static int[] _rowLines = [];
    static int _rowTop, _rowHeight = 16, _rowX = TextX, _rowCharW = 9;

    /// <summary>How many rows are on screen right now.</summary>
    public static int RowCount => _rowText.Length;

    /// <summary>The text drawn on a row, or "" when there is no such row.</summary>
    public static string RowText(int row) =>
        row >= 0 && row < _rowText.Length ? _rowText[row] ?? "" : "";

    /// <summary>
    /// The row and column under a screen point, clamped into the output.
    /// </summary>
    /// <remarks>
    /// Hit-testing lives here because this is what laid the rows out: wrapping means a row on
    /// screen is not a line in the log, and only Draw knows the mapping, the pixel origin and the
    /// measured character width.
    /// <para>
    /// ⚠ IT CLAMPS INSTEAD OF FAILING, so dragging past the last row or off the right edge
    /// extends the selection to the end rather than dropping it — which is what dragging does
    /// everywhere else, and the alternative is a selection that silently stops following the mouse.
    /// </para>
    /// </remarks>
    public static (int Row, int Col) HitTest(int x, int y)
    {
        if (_rowText.Length == 0 || _rowHeight <= 0) return (-1, 0);
        int row = (y - _rowTop) / _rowHeight;
        if (y < _rowTop) row = 0;
        row = Math.Clamp(row, 0, _rowText.Length - 1);
        int col = (x - _rowX + _rowCharW / 2) / _rowCharW;     // nearest boundary, like a caret
        col = Math.Clamp(col, 0, RowText(row).Length);
        return (row, col);
    }

    /// <summary>Whether a screen y is inside the output area (not the input line or the header).</summary>
    public static bool OverOutput(int y) =>
        _rowText.Length > 0 && y >= _rowTop && y < _rowTop + _rowText.Length * _rowHeight;

    /// <summary>Which log line a row came from, or -1.</summary>
    public static int LineAtRow(int row) =>
        row >= 0 && row < _rowLines.Length ? _rowLines[row] : -1;

    /// <summary>
    /// The part of <paramref name="row"/> that falls inside the selection, as [c0, c1).
    /// </summary>
    static (int C0, int C1) SelectedRange(int row, (int Row, int Col) a, (int Row, int Col) b, int len)
    {
        if (a.Row < 0 || b.Row < 0) return (0, 0);
        // normalise so a is before b
        if (b.Row < a.Row || (b.Row == a.Row && b.Col < a.Col)) (a, b) = (b, a);
        if (row < a.Row || row > b.Row) return (0, 0);
        int c0 = row == a.Row ? a.Col : 0;
        int c1 = row == b.Row ? b.Col : len;
        return (Math.Clamp(c0, 0, len), Math.Clamp(c1, 0, len));
    }

    /// <summary>
    /// The selected text, assembled from what is actually on screen.
    /// </summary>
    /// <remarks>
    /// ⚠ THE CONTINUATION INDENT IS DROPPED. Wrapping indents a continued row by two spaces for
    /// readability; those spaces are padding this file added, never content, so pasting them back
    /// would be pasting the window's width into the text.
    /// </remarks>
    public static string SelectedText((int Row, int Col) a, (int Row, int Col) b)
    {
        if (a.Row < 0 || b.Row < 0) return "";
        if (b.Row < a.Row || (b.Row == a.Row && b.Col < a.Col)) (a, b) = (b, a);
        var sb = new System.Text.StringBuilder();
        for (int row = a.Row; row <= b.Row && row < _rowText.Length; row++)
        {
            var text = RowText(row);
            var (c0, c1) = SelectedRange(row, a, b, text.Length);
            if (c1 <= c0) continue;
            var piece = text[c0..c1];
            if (c0 == 0 && row > 0 && LineAtRow(row) == LineAtRow(row - 1) && piece.StartsWith("  "))
                piece = piece[2..];
            if (sb.Length > 0) sb.Append(row > a.Row && LineAtRow(row) == LineAtRow(row - 1)
                                        ? "" : Environment.NewLine);
            sb.Append(piece);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Break one line into pieces that fit <paramref name="cols"/> characters.
    /// </summary>
    /// <remarks>
    /// Breaks on a space when there is one in the last quarter of the piece, so words stay whole,
    /// and indents continuations by two spaces so a wrapped line reads as one entry rather than as
    /// two log lines. A word longer than the width is cut, because the alternative is losing it.
    /// </remarks>
    static IEnumerable<string> Wrap(string s, int cols)
    {
        if (string.IsNullOrEmpty(s)) { yield return ""; yield break; }
        if (s.Length <= cols) { yield return s; yield break; }

        int at = 0;
        bool first = true;
        while (at < s.Length)
        {
            int room = first ? cols : cols - 2;
            if (room < 8) room = 8;
            if (s.Length - at <= room)
            {
                yield return (first ? "" : "  ") + s[at..];
                break;
            }
            int take = room;
            int space = s.LastIndexOf(' ', at + take - 1, Math.Min(take, room / 4 + 1));
            if (space > at) take = space - at + 1;
            yield return (first ? "" : "  ") + s.Substring(at, take).TrimEnd();
            at += take;
            first = false;
        }
    }

    static bool IsNumber(string s)
    {
        if (s.Length == 0) return false;
        int i = s[0] == '-' ? 1 : 0;
        bool dot = false, digit = false;
        for (; i < s.Length; i++)
        {
            if (s[i] == '.') { if (dot) return false; dot = true; }
            else if (s[i] is >= '0' and <= '9') digit = true;
            else return false;
        }
        return digit;
    }
}
