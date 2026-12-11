using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MiniNinjas.Mods;

namespace MiniNinjas.Launcher;

/// <summary>
/// The "Custom levels" button in the game's own main menu, and the pages behind it.
/// </summary>
/// <remarks>
/// The game's menus are XML inside <c>Scenes/frontend.zip</c>, so a button is added by rewriting
/// that archive. Levels themselves are delivered as whole files into
/// <c>Scenes/Locations/&lt;CODE&gt;/</c> by the mod pipeline; this is only how you reach them.
/// <para>
/// ⚠ THE SHIPPED MENU IS NEVER EDITED IN PLACE. A pristine copy is kept once as
/// <c>frontend.zip.ORIG</c> and every patch is built from THAT, which makes this idempotent and
/// makes "off" mean the file the game came with. Patching a patched file is how you end up with two
/// buttons, or a panel grown twice.
/// </para>
/// <para>
/// ⚠ AND THE .ORIG MAY ITSELF BE A PATCHED FILE. It is taken the first time this runs, which can be
/// after something else already injected a menu — so it is cleaned once, in place, before use.
/// This is exactly what went wrong here: the Python launcher had patched this game folder, the C#
/// launcher never touched the menu, and a stale "custom claude level" entry stayed in the game for
/// a mod that was not enabled and whose files this launcher had never installed.
/// </para>
/// </remarks>
internal static class CustomLevelsMenu
{
    const string MenuXml = "menu/frontend.xml";


    const string MenuMark = "<!-- Magic Mod Launcher: custom levels -->";
    const string FrameNote = "<!-- MML:frame ";
    const string Manifest = "custom_levels_menu.json";
    const int RowH = 32;                 // one menu row, measured off the shipped panels

    static string ZipPath(string game) => Path.Combine(game, "Scenes", "frontend.zip");
    static string OrigPath(string game) => ZipPath(game) + ".ORIG";
    static string ManifestPath(string game) => Path.Combine(game, Manifest);

    public sealed record Level(string Code, string Name);
    public sealed record ModLevels(string Mod, List<Level> Levels);

    /// <summary>
    /// The custom levels physically installed in the game.
    /// </summary>
    /// <remarks>
    /// Anything under <c>Scenes/Locations</c> whose folder is not a shipped chapter (C01..C15) is a
    /// custom one. ⚠ Being installed is NOT the same as being offered: see <see cref="ForMods"/>.
    /// </remarks>
    public static List<Level> Installed(string game)
    {
        var outv = new List<Level>();
        var loc = Path.Combine(game, "Scenes", "Locations");
        if (!Directory.Exists(loc)) return outv;
        foreach (var dir in Directory.GetDirectories(loc).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
        {
            var code = Path.GetFileName(dir);
            if (Regex.IsMatch(code, @"^C\d\d$", RegexOptions.IgnoreCase)) continue;
            foreach (var f in Directory.GetFiles(dir, "*.zip").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                outv.Add(new Level(code, Path.GetFileNameWithoutExtension(f)));
        }
        return outv;
    }

    /// <summary>The page Mod Studio's Build &amp; Play levels are on, for the launch Build &amp; Play makes.</summary>
    public const string StudioPage = "Mod Studio (Build & Play)";

    /// <summary>
    /// The ENABLED mods that install levels, in each mod's own order -- and, only when Mod Studio's
    /// Build &amp; Play is starting the game, the levels it just built (<paramref name="studio"/>).
    /// </summary>
    /// <remarks>
    /// ⚠ MODS ONLY, AND ENABLED ONES ONLY. The page answers "which of my mods do I want to play",
    /// so a level sitting in the game folder that no enabled mod provides is deliberately not
    /// listed — that is the whole point, and listing it is the bug this fixes. The console's
    /// <c>load</c> still reaches anything else.
    /// <para>
    /// ⚠ NO "LEVELS IN YOUR GAME" PAGE ANY MORE. It listed every level no mod claims, which put old
    /// Build &amp; Play levels (and the Python tools' test levels the game folder still holds) in every
    /// launch. The author 2026-12-08: "the mod studio build and play levels are only supposed too show in the
    /// game when u click on build and play for them, they arent supposed too just be in the game". So
    /// Build &amp; Play passes its levels in for its own launch, and the launcher's Launch takes them
    /// out of the game (Studio.IO.PlayStage).
    /// </para>
    /// <para>
    /// ⚠ MATCH BY CODE FIRST. A mod names its level ("The Domain") and the game holds it as
    /// <c>Locations/&lt;code&gt;/&lt;stem&gt;.zip</c> — the stem can be sanitised on the way in, but
    /// the code is exact.
    /// </para>
    /// </remarks>
    public static List<ModLevels> ForMods(string game, IEnumerable<string> enabledPaths, IReadOnlyCollection<Level>? studio = null)
    {
        var have = Installed(game);
        var byCode = have.GroupBy(l => l.Code, StringComparer.OrdinalIgnoreCase)
                         .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var byName = have.GroupBy(l => l.Name, StringComparer.OrdinalIgnoreCase)
                         .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var outv = new List<ModLevels>();
        foreach (var p in enabledPaths.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            if (!p.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || !File.Exists(p)) continue;
            string modName = Path.GetFileNameWithoutExtension(p);
            var rows = new List<Level>();
            try
            {
                using var pkg = ModPackage.Open(p);
                var man = pkg.Manifest;
                if (!string.IsNullOrWhiteSpace(man?.name)) modName = man!.name!.Trim();
                foreach (var el in man?.changes?.levels ?? [])
                {
                    string? code = el.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String
                        ? c.GetString() : null;
                    string? name = el.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String
                        ? n.GetString() : null;
                    Level? hit = null;
                    if (code is not null && byCode.TryGetValue(code, out var byC)) hit = byC;
                    else if (name is not null && byName.TryGetValue(name, out var byN)) hit = byN;
                    if (hit is not null && !rows.Contains(hit)) rows.Add(hit);
                }
            }
            catch { }
            if (rows.Count > 0) outv.Add(new ModLevels(modName, rows));
        }

        // Build & Play's levels, FIRST (they are what is being tried), and only those that are
        // really there: a page entry with no file behind it takes the game down when picked
        var mine = (studio ?? []).Where(l => have.Any(h => string.Equals(h.Code, l.Code, StringComparison.OrdinalIgnoreCase)
                                                          && string.Equals(h.Name, l.Name, StringComparison.OrdinalIgnoreCase)))
                                 .ToList();
        if (mine.Count > 0) outv.Insert(0, new ModLevels(StudioPage, mine));

        return outv;
    }

    /// <summary>The sessions running on this machine, from the local registry.</summary>
    /// <remarks>
    /// ⚠ READ, NOT ASKED. The launcher is not the game: it writes the page BEFORE anything is
    /// running, so a hello here would only slow the launch. A session that has stopped shows on
    /// the page until Refresh, which asks properly from inside the game.
    /// </remarks>
    static List<ServerRow> RunningServers()
    {
        var outv = new List<ServerRow>();
        try
        {
            var b = Environment.GetEnvironmentVariable("LOCALAPPDATA")
                    ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var dir = Path.Combine(b, "MiniNinjasMP", "servers");
            if (!Directory.Exists(dir)) return outv;
            foreach (var f in Directory.GetFiles(dir, "*.json"))
            {
                try
                {
                    if (JsonNode.Parse(File.ReadAllText(f)) is not JsonObject o) continue;
                    // a file older than half a minute is something that did not clean up after itself
                    var beat = (o["beat"] as JsonValue)?.TryGetValue<double>(out var bv) == true ? bv : 0;
                    if (beat > 0 && DateTimeOffset.UtcNow.ToUnixTimeSeconds() - beat > 30) continue;
                    outv.Add(new ServerRow
                    {
                        Id = o["id"]?.ToString() ?? Path.GetFileNameWithoutExtension(f),
                        Name = o["name"]?.ToString() ?? "(no name)",
                        Level = o["level"]?.ToString() ?? "",
                        Players = (o["players"] as JsonValue)?.TryGetValue<int>(out var pv) == true ? pv : 0,
                        Max = (o["max"] as JsonValue)?.TryGetValue<int>(out var mv) == true ? mv : 0,
                    });
                }
                catch { }
            }
        }
        catch { }
        outv.Sort((x, y) => string.Compare(x.Name, y.Name, StringComparison.OrdinalIgnoreCase));
        return outv;
    }

    static string Esc(string? t) => (t ?? "")
        .Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

    /// <summary>One menu page in the game's own shape: title, a panel sized to fit, a vertical group.</summary>
    static string Page(string name, string title, List<string> entries)
    {
        int rows = entries.Count + 1;                        // + Back
        int h = Math.Max(96, rows * RowH + 24);
        var body = string.Join("\n", entries.Select(e => "      " + e));
        return $"""
          <Window Name="{name}" LocaleBasePath="" Template="WindowDefault">
            <GuiElement Type="TextBlock" Text="{title}" Link="False" Font="BigText" AlignH="Center" ColorSet="White" X="0" Y="80" Shadow="True"/>
            <GuiElement Type="Frame" Frame="MenuBackground" AlignH="Center" ColorSet="White" Priority="5" X="0" Y="120" W="520" H="{h}"/>
            <GuiElement Type="GUIGroup" AlignH="Center" Navigation="Vertical" Y="135">
        {body}
              <GuiElement Type="CloseWindow" Text="Back" Template="CenteredMenuTextEntry" />
            </GuiElement>
            <GuiElement Type="CloseWindow" Text="" ActivateButton="ZW_CANCEL" ReceiveAllInput="True" Link="False"/>
          </Window>

        """.Replace("\r\n", "\n");
    }

    /// <summary>The Custom levels page plus one page per mod, and the manifest the console reads.</summary>
    static (string Xml, List<object> Manifest) Pages(List<ModLevels> mods)
    {
        var menu = new List<string>();
        var pages = new StringBuilder();
        var manifest = new List<object>();

        for (int i = 0; i < mods.Count; i++)
        {
            var m = mods[i];
            var win = $"CustomLevelsMod{i}";
            menu.Add($"<GuiElement Type=\"OpenWindow\" Window=\"{win}\" Text=\"{Esc(m.Mod)}\" Template=\"CenteredMenuTextEntry\" />");
            var lv = new List<string>();
            foreach (var x in m.Levels)
            {
                // The entry carries the level's OWN name; the engine resolves it against the scene
                // table and the console points the free slot at it when the name is asked for, so
                // no shipped chapter is borrowed.
                lv.Add($"<GuiElement Type=\"LoadScene\" Scene=\"{Esc(x.Name)}\" Text=\"{Esc(x.Name)}\" Template=\"CenteredMenuTextEntry\" />");
                manifest.Add(new
                {
                    level = x.Name, code = x.Code, mod = m.Mod,
                    path = $"Locations\\{x.Code}\\{x.Name}.gms",
                });
            }
            pages.Append(Page(win, Esc(m.Mod), lv));
        }

        if (menu.Count == 0)
            menu.Add("<GuiElement Type=\"TextBlock\" Text=\"No mods with levels are enabled\" Link=\"False\""
                     + " Font=\"Text\" AlignH=\"Center\" ColorSet=\"White\" X=\"0\" Y=\"0\" Shadow=\"True\"/>");

        return ($"  {MenuMark}\n{Page("CustomLevelsMenu", "Custom levels", menu)}{pages}", manifest);
    }

    /// <summary>
    /// Remove anything a previous run injected, so the result is the XML as the game shipped it.
    /// </summary>
    /// <remarks>
    /// ⚠ THE SERVERS BUTTON GOES TOO, in both of its shapes: the Python launcher's OpenWindow
    /// page and this build's LoadScene signal. A button left behind when the overlay is not there
    /// to answer it is a dead entry.
    /// </remarks>
    public static string Strip(string xml)
    {
        xml = Regex.Replace(xml, @"\n[ \t]*<GuiElement Type=""OpenWindow"" Window=""CustomLevelsMenu""[^>]*/>", "");
        xml = Regex.Replace(xml, @"\n[ \t]*<GuiElement Type=""OpenWindow"" Window=""ServersMenu""[^>]*/>", "");
        xml = Regex.Replace(xml, @"\n[ \t]*<GuiElement Type=""OpenWindow"" Window=""LanMenu""[^>]*/>", "");
        xml = Regex.Replace(xml, @"[ \t]*<Window Name=""LanMenu"".*?</Window>\n", "", RegexOptions.Singleline);
        xml = Regex.Replace(xml, @"\n[ \t]*<GuiElement Type=""LoadScene"" Scene=""MP_Servers""[^>]*/>", "");
        xml = Regex.Replace(xml, @"[ \t]*<Window Name=""ServersMenu"".*?</Window>\n", "", RegexOptions.Singleline);
        xml = Regex.Replace(xml, @"[ \t]*<Window Name=""ServersMenu"".*?</Window>\n", "", RegexOptions.Singleline);
        // the idle demo's timer, back to the value recorded beside it
        xml = Regex.Replace(xml,
            @"(<GuiElement Type=""OpenWindowTimerProfileControlled""[^>]*?)Time=""\d+""([^>]*?/>)[ \t]*"
            + Regex.Escape(FrameNote) + @"TIME=""(\d+)"" -->",
            m => $"{m.Groups[1].Value}Time=\"{m.Groups[3].Value}\"{m.Groups[2].Value}");
        xml = Regex.Replace(xml, @"[ \t]*" + Regex.Escape(MenuMark) + @"\n", "");
        xml = Regex.Replace(xml, @"[ \t]*<Window Name=""CustomLevels[^""]*"".*?</Window>\n", "", RegexOptions.Singleline);
        // the group that was pushed down, back to where it was
        xml = Regex.Replace(xml,
            @"(<GuiElement Type=""GUIGroup""[^>]*?)Y=""-?\d+""([^>]*>)[ \t]*" + Regex.Escape(FrameNote) + @"GROUP Y=""(-?\d+)"" -->",
            m => $"{m.Groups[1].Value}Y=\"{m.Groups[3].Value}\"{m.Groups[2].Value}");
        // the panel that was grown, back to the size recorded beside it
        xml = Regex.Replace(xml,
            @"(<GuiElement Type=""Frame"" Frame=""MenuBackground""[^>]*?)Y=""-?\d+"" W=""(\d+)"" H=""\d+""([^>]*/>)[ \t]*"
            + Regex.Escape(FrameNote) + @"Y=""(-?\d+)"" H=""(\d+)"" -->",
            m => $"{m.Groups[1].Value}Y=\"{m.Groups[4].Value}\" W=\"{m.Groups[2].Value}\" H=\"{m.Groups[5].Value}\"{m.Groups[3].Value}");
        return xml;
    }

    static List<(string Name, byte[] Data, bool Stored)> ReadZip(string path)
    {
        var outv = new List<(string Name, byte[] Data, bool Stored)>();
        using var z = ZipFile.OpenRead(path);
        foreach (var e in z.Entries)
        {
            if (e.FullName.EndsWith('/')) continue;
            try
            {
                using var s = e.Open();
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                // the compression it was shipped with travels with it: see WriteZip
                outv.Add((e.FullName, ms.ToArray(), e.CompressedLength >= e.Length));
            }
            catch (InvalidDataException)
            {
                // ⚠ A WRONG CRC MUST NOT TAKE THE WHOLE MENU DOWN. A silent failure here is what
                // once left the game's menu patched while the page it opened was missing.
                outv.Add((e.FullName, [], false));
            }
        }
        return outv;
    }

    /// <summary>
    /// Write the archive back, each entry compressed the way it arrived.
    /// </summary>
    /// <remarks>
    /// ⚠ FOUR ENTRIES IN THE SHIPPED ARCHIVE ARE STORED, NOT DEFLATED — frontend.zgf, .sup, .smp
    /// and .sgd. Deflating them is accepted at first and then kills the game the next time it
    /// reaches for them: with a page of ours in the menu the game crashed about twenty seconds
    /// in, every time, as the frontend was loaded a second time, and the pristine archive never
    /// did — which made the page look guilty for days. The engine reads those entries straight
    /// out of the file, so they have to stay exactly as they are.
    /// </remarks>
    static void WriteZip(string path, List<(string Name, byte[] Data, bool Stored)> items, string xml)
    {
        ZipWrite.Write(path, items.Select(i => new ZipWrite.Item(
            i.Name, i.Name == MenuXml ? Encoding.UTF8.GetBytes(xml) : i.Data, i.Stored)));
    }

    /// <summary>
    /// Put the button in the game's menu, or take it out. Returns a short status line.
    /// </summary>
    /// <param name="servers">
    /// Add the Servers button, which is independent of the levels: it opens the overlay's live
    /// session list, so it is useful with no mods enabled at all.
    /// </param>
    /// <param name="studio">
    /// Mod Studio's Build &amp; Play levels, ONLY from Build &amp; Play itself: they get their own page
    /// for that launch. The launcher never passes any (see <see cref="ForMods"/>).
    /// </param>
    public static string Apply(string game, bool enable, IEnumerable<string> enabledPaths,
                               bool servers = true, IReadOnlyCollection<Level>? studio = null)
    // ⚠ `enable` is the Custom levels switch and `servers` is the Servers one: they are separate
    // because the two buttons have nothing to do with each other, and turning one off used to
    // take the other with it.
    {
        var zip = ZipPath(game);
        if (!File.Exists(zip)) return "";
        var orig = OrigPath(game);

        try
        {
            if (!File.Exists(orig)) File.Copy(zip, orig);

            // clean the pristine copy once, in case it was taken from an already-patched file
            var origItems = ReadZip(orig);
            var origXml = origItems.FirstOrDefault(i => i.Name == MenuXml).Data;
            if (origXml is { Length: > 0 })
            {
                var text = Encoding.UTF8.GetString(origXml);
                if (text.Contains(MenuMark) || text.Contains("Window=\"CustomLevelsMenu\""))
                {
                    WriteZip(orig, origItems, Strip(text));
                    origItems = ReadZip(orig);
                }
            }

            var mods = enable ? ForMods(game, enabledPaths, studio) : [];

            // ⚠ NOTHING ENABLED MEANS RESTORE, NOT "LEAVE IT". An empty page would still show the
            // button, and a stale patched menu would still list levels no enabled mod provides —
            // which is the state this game folder was found in.
            if (mods.Count == 0 && !servers)
            {
                try { File.Delete(ManifestPath(game)); } catch { }
                if (!File.ReadAllBytes(orig).AsSpan().SequenceEqual(File.ReadAllBytes(zip)))
                {
                    File.Copy(orig, zip, overwrite: true);
                    return "Custom levels button removed from the game menu";
                }
                return "";
            }

            var baseXml = origItems.FirstOrDefault(i => i.Name == MenuXml).Data;
            if (baseXml is null or { Length: 0 })
                return "the game menu XML is missing, so the button could not be added";

            var xml = Strip(Encoding.UTF8.GetString(baseXml));

            // the button goes straight after "Play game" (the ContinueGame entry): a GUIGroup lays
            // its children out in order, so everything below shifts down and the arrows pick it up
            var play = Regex.Match(xml, @"[ \t]*<GuiElement Type=""ContinueGame""[^>]*/>");
            if (!play.Success) return "the game menu has no Play game entry to sit under";

            // ⚠ NO Link="False". The shipped XML puts that on text LABELS and it makes an element
            // non-interactive — which is why the button could not be clicked.
            //
            // ⚠ THE SERVERS BUTTON IS A LoadScene, NOT AN OpenWindow. A menu page is XML parsed
            // once when the frontend loads, so a page listing the sessions would show whatever was
            // running at launch and never a server started afterwards — the author: "i turned on the
            // server but its not showing up in the server tab". LoadScene is the only menu element
            // that hands the overlay a string of our choosing: MenuHook recognises it, drops the
            // load, and opens the live page instead.
            var buttons = new List<string>();
            if (mods.Count > 0)
                buttons.Add("<GuiElement Type=\"OpenWindow\" Window=\"CustomLevelsMenu\""
                            + " Text=\"Custom levels\" Template=\"CenteredMenuTextEntry\" />");
            // LAN sits under Servers: the same page for the sessions on the other computers in the house
            if (servers) { buttons.Add(ServersPage.Button); buttons.Add(ServersPage.ButtonFor(ServersPage.Lan)); }

            var btn = string.Concat(buttons.Select(b => "\n      " + b));
            xml = xml[..play.Index] + play.Value + btn + xml[(play.Index + play.Length)..];

            // the panel is sized for the entries it ships with, so every extra one collided with
            // its bottom edge: one row taller per button, and the groups BELOW move down to match
            xml = GrowMenu(xml);

            // ⚠ NO PAGES WITHOUT LEVELS. With only the Servers button there is nothing to list,
            // and an empty CustomLevelsMenu window would be a page reachable from nowhere.
            string add = "";
            List<object> manifest = [];
            if (mods.Count > 0) (add, manifest) = Pages(mods);
            // the Servers page itself, listing whatever is running right now. It is rewritten
            // from inside the game when Refresh is pressed; this is the copy you start with.
            if (servers) add += ServersPage.Build(RunningServers());
            // ⚠ THE LAN PAGE STARTS EMPTY. Asking the network takes the better part of a second, which a
            // launch should not wait for; the overlay asks as the menu comes up, and an empty page with
            // something to show is written again then (ServersMenuPage).
            if (servers) add += ServersPage.Build([], ServersPage.Lan);
            if (add.Length > 0) xml = ReplaceFirst(xml, "</Windows>", add + "</Windows>");

            try
            {
                File.WriteAllText(ManifestPath(game),
                    JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch { }

            // ⚠ DO NOT REWRITE A 4.8 MB ZIP ON EVERY LAUNCH for a menu that is usually identical.
            var current = ReadZip(zip).FirstOrDefault(i => i.Name == MenuXml).Data;
            if (current is not null && Encoding.UTF8.GetString(current) == xml) return "";

            WriteZip(zip, origItems, xml);
            int n = mods.Sum(m => m.Levels.Count);
            // say what the menu actually got: with no level mods the only thing added is Servers
            return mods.Count > 0
                ? $"Game menu: {mods.Count} mod(s), {n} level(s)" + (servers ? ", and the Servers + LAN buttons" : "")
                : servers ? "Game menu: the Servers + LAN buttons" : "";
        }
        catch (Exception e) { return "custom levels menu: " + e.Message; }
    }

    /// <summary>Make the main menu's panel taller by <paramref name="rows"/> rows, reversibly.</summary>
    /// <summary>
    /// Make the main menu's panel fit the entries it now holds, and move what sits below it down.
    /// </summary>
    /// <remarks>
    /// ⚠ THE SHIPPED HEIGHT IS NOT A FIT. The frame is 220 high for what is normally seven
    /// entries, and a game with EnableCheats already shows eight — so growing it by one row per
    /// button added leaves the last entries hanging over the bottom edge, which is what "you
    /// forgot too fix the menus lenght so the extra buttons fit" was. The height is worked out
    /// from the entries that are actually in the group instead.
    /// <para>
    /// DOWNWARD ONLY: the logo sits above the panel, so the top edge must not move. The note
    /// beside each value records the original so Strip can put it back exactly.
    /// </para>
    /// </remarks>
    static string GrowMenu(string xml)
    {
        var gm = Regex.Match(xml, @"<Window Name=""GameMenu"".*?</Window>", RegexOptions.Singleline);
        if (!gm.Success) return xml;
        var block = gm.Value;

        // the entries the menu will actually show: the first vertical group's own children
        var group = Regex.Match(block, @"<GuiElement Type=""GUIGroup""[^>]*>(.*?)</GuiElement>",
                                RegexOptions.Singleline);
        int entries = group.Success
            ? Regex.Matches(group.Groups[1].Value, @"<GuiElement\b").Count
            : 0;
        if (entries == 0) return xml;

        int wanted = entries * RowH + 20;
        int delta = 0;

        block = Regex.Replace(block,
            @"(<GuiElement Type=""Frame"" Frame=""MenuBackground""[^>]*?)Y=""(-?\d+)"" W=""(\d+)"" H=""(\d+)""([^>]*/>)",
            m =>
            {
                int y = int.Parse(m.Groups[2].Value), h = int.Parse(m.Groups[4].Value);
                int nh = Math.Max(h, wanted);
                delta = Math.Max(delta, nh - h);
                return $"{m.Groups[1].Value}Y=\"{y}\" W=\"{m.Groups[3].Value}\" H=\"{nh}\""
                     + $"{m.Groups[5].Value}{FrameNote}Y=\"{y}\" H=\"{h}\" -->";
            }, RegexOptions.None);

        if (delta > 0)
        {
            // the buttons stay put; whatever sits BELOW them (the "Select" hint and the version
            // line, in their own groups after the button group) moves down by as much as the
            // panel grew, so the taller panel does not swallow them
            int seen = 0;
            block = Regex.Replace(block, @"(<GuiElement Type=""GUIGroup""[^>]*?)Y=""(-?\d+)""([^>]*>)",
                m =>
                {
                    if (++seen == 1) return m.Value;             // the button group: untouched
                    int y = int.Parse(m.Groups[2].Value);
                    return $"{m.Groups[1].Value}Y=\"{y + delta}\"{m.Groups[3].Value}{FrameNote}GROUP Y=\"{y}\" -->";
                });
        }

        return xml[..gm.Index] + block + xml[(gm.Index + gm.Length)..];
    }

    static string ReplaceFirst(string s, string find, string with)
    {
        int i = s.IndexOf(find, StringComparison.Ordinal);
        return i < 0 ? s : s[..i] + with + s[(i + find.Length)..];
    }
}
