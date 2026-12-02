namespace MiniNinjas.Studio;

static class Program
{
    /// <summary>
    /// Start the studio, or answer one API call headlessly.
    /// </summary>
    /// <remarks>
    /// ⚠ `--dump &lt;method&gt; &lt;file&gt;` EXISTS SO THE BACKEND IS TESTABLE WITHOUT THE WINDOW.
    /// This is a WinExe with no console, so the result is written to a file. Without it, anything
    /// the API computes can only be checked by eye — which is how the launcher ended up with
    /// several bugs that a one-line check would have caught.
    /// </remarks>
    [STAThread]
    static void Main(string[] args)
    {
        int d = Array.IndexOf(args, "--dump");
        if (d >= 0 && args.Length > d + 2)
        {
            var api = new Api();
            var mi = typeof(Api).GetMethod(args[d + 1],
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance
                | System.Reflection.BindingFlags.IgnoreCase);
            string text;
            if (mi is null) text = "{\"ok\":false,\"error\":\"no such method\"}";
            else
            {
                var ps = mi.GetParameters();
                var call = new object?[ps.Length];
                for (int i = 0; i < ps.Length; i++)
                    call[i] = args.Length > d + 3 + i ? args[d + 3 + i]
                            : ps[i].HasDefaultValue ? ps[i].DefaultValue : null;
                var result = mi.Invoke(api, call);
                text = System.Text.Json.JsonSerializer.Serialize(result,
                    new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
            }
            File.WriteAllText(args[d + 2], text);
            return;
        }

        // ⚠ `--import` RUNS THE IMPORT SYNCHRONOUSLY, which `--dump import_assets` cannot: that
        // starts a background copy and returns at once, so the process exits before anything is
        // copied. A copy worth a gigabyte needs to be verifiable from a script, not by watching a
        // progress bar.
        int im = Array.IndexOf(args, "--import");
        if (im >= 0)
        {
            var game = args.Length > im + 1 ? args[im + 1] : "";
            var api2 = new Api();
            if (game.Length > 0) api2.set_game_path(game);
            var settings = System.Text.Json.JsonSerializer.Serialize(api2.settings());
            using var doc = System.Text.Json.JsonDocument.Parse(settings);
            var gp = doc.RootElement.GetProperty("game_path").GetString() ?? "";
            var dir = doc.RootElement.GetProperty("assets_dir").GetString() ?? "";
            var log = new List<string>();
            IO.GameAssets.Import(gp, dir, p =>
            {
                if (p.Finished) log.Add(p.Error is null
                    ? $"done: {p.Done}/{p.Total} - {p.Current}" : "FAILED: " + p.Error);
            });
            var outFile = args.Length > im + 2 ? args[im + 2] : null;
            var text = string.Join(Environment.NewLine, log);
            if (outFile is not null) File.WriteAllText(outFile, text);
            return;
        }

        // ⚠ `--scan` INDEXES SYNCHRONOUSLY, for the same reason --import exists: scan_assets starts
        // a background pass and returns, so a --dump of it proves nothing. This is how the PRM
        // reader gets checked against the real game files instead of by looking at a list.
        // ⚠ `--census <zip> <prm> <out>` reports what the READER thinks is in one .prm. Comparing
        // that against an independent count is the only way to tell "this file has few meshes"
        // from "the classifier is eating them".
        int cs = Array.IndexOf(args, "--census");
        if (cs >= 0 && args.Length > cs + 2)
        {
            var zipPath = args[cs + 1];
            using var za = System.IO.Compression.ZipFile.OpenRead(zipPath);
            var entry = za.Entries.First(x => x.FullName.EndsWith(".prm", StringComparison.OrdinalIgnoreCase));
            using var st = entry.Open();
            using var mem = new MemoryStream();
            st.CopyTo(mem);
            var f = MiniNinjas.Mods.PrmFile.Parse(mem.ToArray());
            var lines = new List<string>();
            if (f is null) lines.Add("NOT A PRM");
            else
            {
                lines.Add($"chunks: {f.Chunks.Count}");
                foreach (var kv in f.Census().OrderByDescending(k => k.Value))
                    lines.Add($"  {kv.Key,-12} {kv.Value}");
                var meshes = f.Meshes();
                lines.Add($"meshes paired: {meshes.Count}");
                // how many vertex buffers found a partner, and why the rest did not
                int vbufs = 0, big = 0;
                foreach (var ch in f.Chunks)
                    if (ch.IsVertex) { vbufs++; if (ch.Count >= 16) big++; }
                lines.Add($"vertex buffers={vbufs} (>=16 verts: {big}) -> paired {meshes.Count}");
            }
            File.WriteAllText(args[cs + 2], string.Join(Environment.NewLine, lines));
            return;
        }

        int sc = Array.IndexOf(args, "--scan");
        if (sc >= 0)
        {
            var api3 = new Api();
            var lib = new IO.AssetLibrary(Path.Combine(Api.AppDir, "game assets"));
            lib.Scan();
            var lines = new List<string>
            {
                $"archives: {lib.Archives.Count}",
                $"meshes:   {lib.TotalMeshes}",
                "",
            };
            foreach (var a in lib.Archives.Where(a => a.Meshes > 0).Take(12))
                lines.Add($"  {a.Scene}/{a.Archive,-28} prm={a.Prms,-4} tex={a.Texs,-4} meshes={a.Meshes}");
            // and prove one can actually be read back as geometry
            var first = lib.Archives.FirstOrDefault(a => a.Meshes > 0);
            if (first is not null)
            {
                var ms = lib.Meshes(first.Scene, first.Archive);
                lines.Add("");
                lines.Add($"biggest in {first.Scene}/{first.Archive}:");
                foreach (var m in ms.Take(5))
                    lines.Add($"  {m.File,-46} verts={m.Verts,-6} tris={m.Tris}");
                var top = ms.FirstOrDefault();
                if (top is not null)
                {
                    var g = lib.Geometry(top.Scene, top.Archive, top.File, top.Vertex, top.Index);
                    lines.Add("");
                    lines.Add(g is null ? "GEOMETRY FAILED"
                        : $"geometry read back: {g.Value.Verts.Count} verts, {g.Value.Tris.Count / 3} tris");
                    if (g is not null && g.Value.Verts.Count > 0)
                    {
                        var v = g.Value.Verts;
                        float minX = v.Min(q => q.X), maxX = v.Max(q => q.X);
                        float minY = v.Min(q => q.Y), maxY = v.Max(q => q.Y);
                        float minZ = v.Min(q => q.Z), maxZ = v.Max(q => q.Z);
                        lines.Add($"bounds: x {minX:F1}..{maxX:F1}  y {minY:F1}..{maxY:F1}  z {minZ:F1}..{maxZ:F1}");
                    }
                }
            }
            var dest = args.Length > sc + 1 ? args[sc + 1] : null;
            if (dest is not null) File.WriteAllText(dest, string.Join(Environment.NewLine, lines));
            return;
        }

        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm(new Api()));
    }
}
