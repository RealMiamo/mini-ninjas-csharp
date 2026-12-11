using System.Globalization;
using System.Runtime.InteropServices;
using System.Xml.Linq;

namespace MiniNinjas.Launcher;

/// <summary>
/// What Windows' own protection blocked of ours: Defender, controlled folders, Smart App Control.
/// </summary>
/// <remarks>
/// ⚠ WHY: when Defender stops the game, the launcher used to say NOTHING -- the button went back to
/// "Launch" and that was it, so a player (the author, on a laptop, 2026-12-09) could only report "it stops
/// working". Windows writes down exactly what it blocked and why; this only READS that record, on this
/// PC, to show it to the person in front of it. It changes no setting and sends nothing anywhere.
/// </remarks>
public static class WindowsBlocks
{
    public sealed record Block(DateTime When, string By, string What, string Where)
    {
        public override string ToString() =>
            $"{When:d MMM HH:mm:ss}  {By}" + (What.Length > 0 ? $": {What}" : "") + (Where.Length > 0 ? $"\n    {Where}" : "");
    }

    static readonly string[] OurFiles =
    [
        @"\ninja.exe", @"\dinput8.dll", "MiniNinjasOverlay.dll", "mn_dinput8.dll", "mninject.exe",
        "Mini Ninjas Magic Mod Launcher", @"\ModdedGame\",
    ];

    /// <summary>Is Windows Smart App Control on (enforcing)? It refuses unsigned files it does not know.</summary>
    public static bool SmartAppControlOn()
    {
        try
        {
            return OperatingSystem.IsWindows() && Microsoft.Win32.Registry.GetValue(
                @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\CI\Policy", "VerifiedAndReputablePolicyState", null) is 1;
        }
        catch { return false; }
    }

    /// <summary>Everything of ours Windows blocked since <paramref name="utc"/>, oldest first.</summary>
    public static List<Block> Since(DateTime utc, string appDir)
    {
        var found = new List<Block>();
        if (!OperatingSystem.IsWindows()) return found;
        bool Ours(string s) =>
            s.Contains(appDir, StringComparison.OrdinalIgnoreCase) ||
            OurFiles.Any(f => s.Contains(f, StringComparison.OrdinalIgnoreCase));

        // 1006/1116 found, 1007/1117 acted on, 1015 behaviour, 1121 a surface-reduction rule, 1123 a protected folder
        foreach (var (id, when, d) in Read("Microsoft-Windows-Windows Defender/Operational", [1006, 1007, 1015, 1116, 1117, 1121, 1123], utc))
        {
            string G(string k) => d.TryGetValue(k, out var v) ? v.Trim() : "";
            var where = Files(G("Path"));
            if (!Ours(where + "|" + G("Process Name"))) continue;
            var (by, what) = id switch
            {
                1121 => ("Windows Defender rule", G("ID")),
                1123 => ("Windows protected folders", "a file could not be written"),
                _ => ("Windows Defender", G("Threat Name")),
            };
            Add(new Block(when, by, what, where.Length > 0 ? where : G("Process Name")));
        }
        // 3077: refused by Smart App Control / App Control; 3033: refused for not being signed
        foreach (var (_, when, d) in Read("Microsoft-Windows-CodeIntegrity/Operational", [3033, 3077], utc))
        {
            var file = d.FirstOrDefault(k => k.Key.Replace(" ", "").Equals("FileName", StringComparison.OrdinalIgnoreCase)
                                          || k.Key.Equals("FileNameBuffer", StringComparison.OrdinalIgnoreCase)).Value ?? "";
            if (Ours(file)) Add(new Block(when, "Windows Smart App Control", "the file is not signed", file));
        }
        found.Sort((a, b) => a.When.CompareTo(b.When));
        return found;

        // the same thing found and then acted on is one entry, not two
        void Add(Block b)
        {
            if (!found.Any(x => x.By == b.By && x.What == b.What && x.Where == b.Where)) found.Add(b);
        }
    }

    /// <summary>"file:_C:\x\ninja.exe; process:_pid:1,ProcessStart:2" -> the files in it.</summary>
    static string Files(string path)
    {
        var files = path.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.IndexOf(":_", StringComparison.Ordinal) is int i and >= 0 ? (kind: p[..i], at: p[(i + 2)..]) : (kind: "file", at: p))
            .Where(p => p.kind is "file" or "containerfile" or "process" && !p.at.StartsWith("pid:", StringComparison.Ordinal))
            .Select(p => p.at).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return files.Count > 0 ? string.Join("\n    ", files) : "";
    }

    // ── Windows' event log (wevtapi) ────────────────────────────────────────────────────────

    static List<(int Id, DateTime When, Dictionary<string, string> Data)> Read(string channel, int[] ids, DateTime utc)
    {
        var outp = new List<(int, DateTime, Dictionary<string, string>)>();
        IntPtr q = IntPtr.Zero;
        try
        {
            var which = string.Join(" or ", ids.Select(i => "EventID=" + i));
            var since = utc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
            q = EvtQuery(IntPtr.Zero, channel, $"*[System[({which}) and TimeCreated[@SystemTime>='{since}']]]", 1 /* a channel */);
            if (q == IntPtr.Zero) return outp;
            var one = new IntPtr[1];
            while (outp.Count < 200 && EvtNext(q, 1, one, 2000, 0, out int got) && got == 1)
            {
                try
                {
                    if (Xml(one[0]) is not { } xml) continue;
                    var root = XDocument.Parse(xml).Root!;
                    XNamespace ns = root.Name.Namespace;
                    var sys = root.Element(ns + "System")!;
                    int id = int.Parse(sys.Element(ns + "EventID")!.Value, CultureInfo.InvariantCulture);
                    var when = DateTime.Parse(sys.Element(ns + "TimeCreated")!.Attribute("SystemTime")!.Value,
                        CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal).ToLocalTime();
                    var data = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var e in root.Descendants(ns + "Data"))
                        if (e.Attribute("Name")?.Value is { } n) data[n] = e.Value;
                    outp.Add((id, when, data));
                }
                catch { /* one odd record is not a reason to lose the rest */ }
                finally { EvtClose(one[0]); }
            }
        }
        catch { /* no such log, or not ours to read */ }
        finally { if (q != IntPtr.Zero) EvtClose(q); }
        return outp;
    }

    static string? Xml(IntPtr ev)
    {
        EvtRender(IntPtr.Zero, ev, 1 /* as xml */, 0, IntPtr.Zero, out int need, out _);
        if (need <= 0) return null;
        var buf = Marshal.AllocHGlobal(need);
        try { return EvtRender(IntPtr.Zero, ev, 1, need, buf, out _, out _) ? Marshal.PtrToStringUni(buf) : null; }
        finally { Marshal.FreeHGlobal(buf); }
    }

    [DllImport("wevtapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr EvtQuery(IntPtr session, string path, string query, int flags);
    [DllImport("wevtapi.dll", SetLastError = true)]
    static extern bool EvtNext(IntPtr results, int size, [Out] IntPtr[] events, int timeout, int flags, out int returned);
    [DllImport("wevtapi.dll", SetLastError = true)]
    static extern bool EvtRender(IntPtr context, IntPtr fragment, int flags, int size, IntPtr buffer, out int used, out int count);
    [DllImport("wevtapi.dll")]
    static extern bool EvtClose(IntPtr h);
}
