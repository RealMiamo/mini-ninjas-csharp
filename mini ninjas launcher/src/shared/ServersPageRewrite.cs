using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;

namespace MiniNinjas.Launcher;

/// <summary>
/// Write the Servers page again, in place, from the sessions running right now.
/// </summary>
/// <remarks>
/// ⚠ WHOEVER STARTS THE GAME HAS TO DO THIS. The page is parsed once, when the frontend loads, so
/// a session that appeared after the page was written cannot show up in it — the player gets a
/// line saying to press Refresh instead. That is fine when they started a server while the game
/// was already open. It is NOT fine when the server window itself launched the copies: it knew
/// about the session all along, and the player never asked for anything to be refreshed. The author:
/// "when i launch 2 copies of the game in mini ninjas server it says 1 more server - pr instead
/// of showing the server and refresh button."
/// <para>
/// So this is called just before a copy is started, exactly where the window mode is set, and the
/// game then parses a page that already has the rows on it.
/// </para>
/// <para>
/// ⚠ ONLY THE SERVERS WINDOW IS TOUCHED. The rest of the menu — the Custom levels page, the mod
/// levels, the buttons on the main menu — belongs to whoever enabled those features, and is
/// copied through untouched. If there is no Servers page in there at all, the feature is off and
/// nothing is written.
/// </para>
/// </remarks>
public static class ServersPageRewrite
{
    const string MenuXml = "menu/frontend.xml";

    /// <summary>The sessions listed in the local registry, as the page's rows.</summary>
    /// <remarks>
    /// ⚠ READ, NOT ASKED. This runs before any game is up, so there is nobody to say hello to; a
    /// heartbeat older than half a minute is something that did not clean up after itself.
    /// </remarks>
    public static List<ServerRow> Running()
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

    /// <summary>
    /// Put the sessions that are up now into the game's Servers page.
    /// </summary>
    /// <returns>What happened, for the log — or an empty string when there was nothing to do.</returns>
    public static string Apply(string gameDir)
    {
        try
        {
            var zip = Path.Combine(gameDir, "Scenes", "frontend.zip");
            if (!File.Exists(zip)) return "";

            string? xml = null;
            var items = new List<ZipWrite.Item>();
            using (var z = ZipFile.OpenRead(zip))
                foreach (var e in z.Entries)
                {
                    using var ms = new MemoryStream();
                    using (var src = e.Open()) src.CopyTo(ms);
                    var data = ms.ToArray();
                    if (e.FullName == MenuXml) xml = Encoding.UTF8.GetString(data);
                    // ⚠ EACH ENTRY KEEPS ITS OWN COMPRESSION. Four entries of this archive are
                    // stored, the engine reads those straight out of the file, and deflating them
                    // is not survivable — which is why this goes through ZipWrite.
                    items.Add(new ZipWrite.Item(e.FullName, data, e.CompressedLength >= e.Length));
                }

            if (xml is null) return "";

            var start = xml.IndexOf("<Window Name=\"" + ServersPage.Window + "\"", StringComparison.Ordinal);
            if (start < 0) return "";                       // the Servers feature is off
            var end = xml.IndexOf("</Window>", start, StringComparison.Ordinal);
            if (end < 0) return "";
            end += "</Window>".Length;
            while (end < xml.Length && (xml[end] == '\r' || xml[end] == '\n')) end++;

            var rows = Running();
            if (rows.Count > ServersPage.MaxRows) rows = rows.GetRange(0, ServersPage.MaxRows);

            // ⚠ THE PAGE IS ALWAYS WRITTEN. It used to be skipped when the page already had the
            // same NUMBER of rows, which is not the same as having the right rows: a page with one
            // stale row and one server running counted as a match, so the old row — its session
            // id, its level, its wording — stayed exactly as it was. That is why a server could be
            // seen and not joined when the copies were started from here, and why text the
            // launcher no longer writes was still on the page. Writing it unconditionally costs
            // one pass over a 6 MB archive, once per launch.
            var was = ServersPage.RowsIn(xml);

            var rebuilt = xml[..start].TrimEnd(' ', '\t')
                        + ServersPage.Build(rows).TrimStart('\n')
                        + xml[end..];

            for (int i = 0; i < items.Count; i++)
                if (items[i].Name == MenuXml)
                    items[i] = new ZipWrite.Item(MenuXml, Encoding.UTF8.GetBytes(rebuilt), items[i].Stored);

            // ⚠ NO CHANGE AT ALL IS STILL WORTH SAYING NOTHING ABOUT. The page is written either
            // way; this only decides whether the window mentions it.
            if (rebuilt == xml) return "";

            ZipWrite.Write(zip, items);
            return $"the in-game Servers page now lists {rows.Count} server"
                 + (rows.Count == 1 ? "" : "s")
                 + (was.Count == rows.Count ? " (rewritten)" : "");
        }
        catch (Exception e)
        {
            // ⚠ NEVER STOP A LAUNCH OVER THIS. The page is a convenience; Refresh still works.
            return "could not write the in-game Servers page: " + e.Message;
        }
    }
}
