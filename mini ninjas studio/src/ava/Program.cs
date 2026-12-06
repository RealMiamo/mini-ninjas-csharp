using Avalonia;

namespace MiniNinjas.Studio.Ava;

static class Program
{
    /// <summary>
    /// <c>--models</c>: open on the Models view and show the first mesh of the first archive.
    /// </summary>
    /// <remarks>
    /// So the viewport can be checked by rendering the window (PrintWindow) with no mouse -- the same
    /// reason the launcher has <c>--tab</c>.
    /// </remarks>
    public static bool StartModels;

    /// <summary>
    /// <c>--browse-all</c>: open on Models and show EVERY mesh of every archive in turn, then quit,
    /// writing how many were shown into studio_errors.log -- the stress test for "it keeps crashing
    /// when I browse models" (2026-11-30).
    /// </summary>
    public static bool BrowseAll;

    /// <summary><c>--target &lt;key&gt;</c> / <c>--reskin &lt;slot&gt; &lt;image&gt;</c>: open Models on a target, with a slot reskinned (render checks).</summary>
    public static string? StartTarget, ReskinSlot, ReskinImage;

    /// <summary><c>--import-model &lt;obj&gt;</c> onto the start target; <c>--export-mod &lt;zip&gt;</c> then opens Mod Builder and writes the mod.</summary>
    public static string? ImportModel, ExportMod;

    /// <summary><c>--level</c>: open on the Level Editor with a throwaway level of a few pieces (render checks).</summary>
    public static bool StartLevel;

    /// <summary><c>--editor</c>: open on the Level Editor as it starts for anyone (empty). <c>--save-project &lt;file&gt;</c>: after <c>--mnstudio</c>, save the project there.</summary>
    public static bool StartEditor;

    /// <summary>Any switch's value (<c>--name value</c>), or null. For the render checks.</summary>
    public static string? Arg(string name) { var a = Environment.GetCommandLineArgs(); int i = Array.IndexOf(a, name); return i >= 0 && i + 1 < a.Length ? a[i + 1] : null; }
    public static bool Has(string name) => Environment.GetCommandLineArgs().Contains(name);
    public static string? SaveProjectTo;

    /// <summary><c>--mnstudio &lt;file&gt;</c>: open on the Level Editor and import that Python project (checks).</summary>
    public static string? ImportFile;

    /// <summary>
    /// <c>--dump &lt;method&gt; &lt;out file&gt; [args...]</c>: call one backend method and write its
    /// answer, without opening a window -- the same tool the Edge build and the launcher have.
    /// </summary>
    static bool Dump(string[] args)
    {
        int d = Array.IndexOf(args, "--dump");
        if (d < 0 || args.Length <= d + 2) return false;
        var api = new Api();
        var mi = typeof(Api).GetMethod(args[d + 1],
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance
            | System.Reflection.BindingFlags.IgnoreCase);
        object? result;
        if (mi is null) result = new { ok = false, error = "no such method: " + args[d + 1] };
        else
        {
            var ps = mi.GetParameters();
            var call = new object?[ps.Length];
            for (int i = 0; i < ps.Length; i++)
                call[i] = args.Length > d + 3 + i
                    ? Convert.ChangeType(args[d + 3 + i], Nullable.GetUnderlyingType(ps[i].ParameterType) ?? ps[i].ParameterType)
                    : ps[i].HasDefaultValue ? ps[i].DefaultValue : null;
            result = mi.Invoke(api, call);
        }
        File.WriteAllText(args[d + 2], System.Text.Json.JsonSerializer.Serialize(result,
            new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        return true;
    }

    [STAThread]
    public static void Main(string[] args)
    {
        if (Dump(args)) return;
        if (args.Length >= 3 && args[0] == "--prp-check") { File.WriteAllText(args[2], PrpCheck(args[1])); return; }
        // --build-catalogue <game dir> <assets dir> [--thumbs]: the asset catalogue (and its pictures) built from the game
        if (args.Length >= 3 && args[0] == "--build-catalogue")
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var lines = new List<string> { MiniNinjas.Studio.IO.CatalogueBuild.Run(args[1], args[2], s => Console.WriteLine(s)) + $" ({sw.Elapsed.TotalSeconds:0}s)" };
            if (args.Contains("--thumbs")) { sw.Restart(); lines.Add($"pictures: {MiniNinjas.Studio.IO.CatalogueBuild.Thumbs(args[1], args[2])} ({sw.Elapsed.TotalSeconds:0}s)"); }
            File.WriteAllLines(Path.Combine(args[2], "catalogue_build.log"), lines);
            return;
        }
        // --build-subjects <game dir> <assets dir>: the ninjas (subjects.json) built from the game
        if (args.Length >= 3 && args[0] == "--build-subjects")
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            string line;
            try { line = MiniNinjas.Studio.IO.SubjectsBuild.Build(args[1], args[2], s => Console.WriteLine(s)) + $" ({sw.Elapsed.TotalSeconds:0.0}s)"; }
            catch (Exception e) { line = "FAILED: " + e; }
            File.WriteAllText(Path.Combine(args[2], "subjects_build.log"), line);
            return;
        }
        // --build-palette <game dir> <assets dir>: the ground textures and grasses built from the game
        if (args.Length >= 3 && args[0] == "--build-palette")
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            string line;
            try { line = MiniNinjas.Studio.IO.PaletteBuild.Build(args[1], args[2], s => Console.WriteLine(s)) + $" ({sw.Elapsed.TotalSeconds:0.0}s)"; }
            catch (Exception e) { line = "FAILED: " + e; }
            File.WriteAllText(Path.Combine(args[2], "palette_build.log"), line);
            return;
        }
        // --make-template-recipe <stock C02 zip> <hand-made template zip> <out json>: the level template's recipe
        if (args.Length >= 4 && args[0] == "--make-template-recipe")
        {
            string line;
            try
            {
                var rec = MiniNinjas.Studio.IO.LevelTemplate.MakeRecipe(args[1], args[2]);
                File.WriteAllText(args[3], rec.ToJsonString());
                line = $"ok: {new FileInfo(args[3]).Length:N0} bytes";
            }
            catch (Exception e) { line = "FAILED: " + e; }
            File.WriteAllText(args[3] + ".log", line);
            return;
        }
        // --make-template <game dir> <out dir> [<compare zip>]: the level template made from the game's C02
        if (args.Length >= 3 && args[0] == "--make-template")
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            string line;
            try
            {
                var zip = MiniNinjas.Studio.IO.LevelTemplate.Ensure(args[2], args[1], s => Console.WriteLine(s));
                line = $"ok: {zip} ({sw.Elapsed.TotalSeconds:0.0}s)";
                if (args.Length >= 4) line += "\ncompare: [" + MiniNinjas.Studio.IO.LevelTemplate.Compare(zip, args[3]) + "]";
            }
            catch (Exception e) { line = "FAILED: " + e; }
            File.WriteAllText(Path.Combine(args[2], "template.log"), line);
            return;
        }
        // --catalogue-import <game dir> <out assets dir> <catalogue.json> <id,id,...>: catalogue props imported into
        // a scratch library (compared against the Python import of the same props)
        if (args.Length >= 5 && args[0] == "--catalogue-import")
        {
            Directory.CreateDirectory(args[2]);
            File.Copy(args[3], Path.Combine(args[2], "catalogue.json"), true);
            var rows = MiniNinjas.Studio.IO.Catalogue.Load(args[2]);
            var levels = MiniNinjas.Studio.IO.PlaceAsset.ShippedLevels(args[1]);
            var log = new List<string> { $"{rows.Count} catalogue rows" };
            foreach (var id in args[4].Split(','))
            {
                try { log.Add(id + ": " + MiniNinjas.Studio.IO.Catalogue.Import(args[2], rows.First(r => r.Id == id), levels)); }
                catch (Exception e) { log.Add(id + ": FAILED " + e); }
            }
            File.WriteAllLines(Path.Combine(args[2], "import.log"), log);
            return;
        }
        // --update-test <zip> <out.json>: the studio's own updater, run by the INSTALLED exe on its own folder
        // (so it must move itself aside); --update-check <out.json>: what the GameBanana page offers
        if (args.Length >= 3 && args[0] == "--update-test")
        {
            try
            {
                MiniNinjas.Studio.IO.StudioUpdate.SeedSkeleton(Api.AppDir, Api.CurrentVersion);
                var plan = MiniNinjas.Studio.IO.StudioUpdate.MakePlan(Api.AppDir, args[1]);
                var res = MiniNinjas.Studio.IO.StudioUpdate.Apply(Api.AppDir, args[1]);
                File.WriteAllText(args[2], System.Text.Json.JsonSerializer.Serialize(new
                {
                    from = plan.From, to = plan.To, add = plan.Add, replace = plan.Replace, delete = plan.Delete,
                    refused = plan.Refused.Select(r => r.Path + ": " + r.Why), keep = plan.Keep,
                    written = res.Written, deleted = res.Deleted, retired = res.Retired, errors = res.Errors.Select(e => e.Path + ": " + e.Error), rejected = res.Rejected,
                    skeleton = MiniNinjas.Studio.IO.StudioUpdate.ReadSkeleton(Api.AppDir).Files, skeletonVersion = MiniNinjas.Studio.IO.StudioUpdate.ReadSkeleton(Api.AppDir).Version,
                }));
            }
            catch (Exception e) { File.WriteAllText(args[2], "FAILED: " + e); }
            return;
        }
        if (args.Length >= 2 && args[0] == "--update-check")
        {
            try
            {
                var r = MiniNinjas.Studio.IO.StudioUpdate.LatestAsync(MiniNinjas.Studio.IO.StudioUpdate.GameBananaPage).GetAwaiter().GetResult();
                File.WriteAllText(args[1], System.Text.Json.JsonSerializer.Serialize(new { current = Api.CurrentVersion, latest = r?.Version, file = r?.File, size = r?.Size, md5 = r?.Md5, newer = r is not null && MiniNinjas.Studio.IO.StudioUpdate.IsNewer(r.Version, Api.CurrentVersion), test_v19 = MiniNinjas.Studio.IO.StudioUpdate.VersionFromFilename("x_v19.zip"), test_newer_110_19 = MiniNinjas.Studio.IO.StudioUpdate.IsNewer("1.10", "1.9") }));
            }
            catch (Exception e) { File.WriteAllText(args[1], "FAILED: " + e); }
            return;
        }
        // --anim-test <C01 zip> <clipName substring> <frame> <out.json>: Hiro's "body" palette at that frame of
        // that clip, from the files (compared against scripts/python/anm_fk_export.py)
        if (args.Length >= 5 && args[0] == "--anim-test")
        {
            try
            {
                var anm = MiniNinjas.Studio.IO.AnmFile.FromZip(args[1]);
                byte[] prm;
                using (var z = System.IO.Compression.ZipFile.OpenRead(args[1]))
                { var e = z.Entries.First(x => x.FullName.EndsWith(".prm", StringComparison.OrdinalIgnoreCase)); using var st = e.Open(); using var ms = new MemoryStream(); st.CopyTo(ms); prm = ms.ToArray(); }
                var rig = new MiniNinjas.Studio.IO.HiroRig(prm);
                int ci = anm.Names.FindIndex(n => n.Contains(args[2]));
                var clip = anm.Decode(ci);
                double fr = double.Parse(args[3], System.Globalization.CultureInfo.InvariantCulture);
                var skin = rig.Skin(fr < 0 ? null : clip, Math.Max(0, fr));
                var body = rig.SlotMaps["body"];
                var pal = new List<double>();
                for (int slot = 0; slot < 54; slot++) { var m = body.TryGetValue(slot, out var b) ? skin[b] : [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0]; pal.AddRange(m.Select(x => (double)x)); }
                var cols = anm.Collections.ToDictionary(kv => kv.Key, kv => kv.Value.Count);
                File.WriteAllText(args[4], System.Text.Json.JsonSerializer.Serialize(new { clip = ci, name = clip.Name, maxf = clip.MaxFrame, fps = clip.Fps, tracks = clip.Tracks.Count, trackDump = clip.Tracks.Select(t => new { id = t.BoneId, nr = t.Rot.Length, np = t.Pos.Length, r0 = t.Rot.Length > 0 ? new[] { t.Rot[0].X, t.Rot[0].Y, t.Rot[0].Z, t.Rot[0].W } : null, rt = t.RotTimes, p0 = t.Pos.Length > 0 ? new[] { t.Pos[0].X, t.Pos[0].Y, t.Pos[0].Z } : null }).ToList(), toc = anm.Toc, dataBase = anm.DataBase, names = anm.Names.Count, collections = cols, pal }));
            }
            catch (Exception e) { File.WriteAllText(args[4], "FAILED: " + e); }
            return;
        }
        // --terrain-test <level.zip> <out.zip> <heights.json> <log>: the terrain pass alone, for comparing with Python's
        if (args.Length >= 5 && args[0] == "--terrain-test")
        {
            try
            {
                var lv = MiniNinjas.Studio.IO.LevelFile.Read(args[1]);
                var hs = System.Text.Json.JsonSerializer.Deserialize<double[]>(File.ReadAllText(args[3]));
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var steps = new List<string>();
                // --terrain-test ... --rooms: the whole rebuild order around the terrain
                bool rooms = args.Contains("--rooms");
                if (rooms) steps.Add("backdrop " + MiniNinjas.Studio.IO.RoomPasses.HideBackdrop(lv));
                // --look <terrain.json>: the terrain's dress (ground, tint, uv, paint layers, paths) as the editor saves it
                var lookObj = Array.IndexOf(args, "--look") is var li && li >= 0 && li + 1 < args.Length && args[li + 1] is { } lk ? System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(lk)) as System.Text.Json.Nodes.JsonObject : null;
                var lookLevels = lookObj is null ? null : MiniNinjas.Studio.IO.PlaceAsset.ShippedLevels(@"F:\SteamLibrary\steamapps\common\Mini Ninjas");
                // --size <cm> --cells <n>: a bigger grid than the Python comparison's 50 m / 32 (heights must then be (n+1)²)
                double tsize = Arg("--size") is { } sz ? double.Parse(sz, System.Globalization.CultureInfo.InvariantCulture) : 5000;
                int tcells = Arg("--cells") is { } cz ? int.Parse(cz) : 32;
                steps.AddRange(MiniNinjas.Studio.IO.TerrainPass.Install(lv, 14219, [-11542.3, 2105.1, 1054.37], tsize, tsize, 40, hs, tcells, out int builtPrim, out var usedH, out int usedN, lookObj, lookLevels));
                steps.Add($"grid built: {usedN}×{usedN} cells");
                // --grass <patches.json>: grass grown as scatter.install_grass does, right after the terrain
                if (Array.IndexOf(args, "--grass") is var gi && gi >= 0 && gi + 1 < args.Length && System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(args[gi + 1])) is System.Text.Json.Nodes.JsonArray gp)
                    steps.AddRange(MiniNinjas.Studio.IO.GrassPass.Install(lv, gp, builtPrim, [-11542.3, 2105.1, 1054.37], 5000, 5000, hs!, 32,
                        MiniNinjas.Studio.IO.PlaceAsset.ShippedLevels(@"F:\SteamLibrary\steamapps\common\Mini Ninjas"),
                        Path.Combine(Api.AppDir, "game assets", "ground_palette", "grass_catalogue.json")));
                // --brk: three barrels with loot, as breakables.apply_breakables gets them in the diff test
                if (args.Contains("--brk"))
                    steps.AddRange(MiniNinjas.Studio.IO.Breakables.Apply(lv, [
                        new("PC15_ALL_Barrel_Breakable_01", [-10500.0, 2105.1, 1200.0], 30, new() { ["Coins"] = 7, ["Honey"] = 2 }),
                        new("PC15_ALL_Barrel_Breakable_01", [-10300.0, 2105.1, 1400.0], 0, new() { ["MajorHealingPotion"] = 1 }),
                        new("PC15_ALL_Barrel_Breakable_01", [-10100.0, 2105.1, 1600.0], 90, new()),
                    ]));
                if (rooms)
                {
                    steps.Add(MiniNinjas.Studio.IO.RoomPasses.SetBounds(lv, [-11542.3, 2105.1, 1054.37], 5000, 5000, hs!.Max()));
                    steps.Add(MiniNinjas.Studio.IO.RoomPasses.NoWater(lv));
                }
                // --props-all: EVERY library prop placed once on a grid over the terrain -- which ones fail?
                if (args.Contains("--props-all"))
                {
                    var levels = MiniNinjas.Studio.IO.PlaceAsset.ShippedLevels(@"F:\SteamLibrary\steamapps\common\Mini Ninjas");
                    var survey = new MiniNinjas.Studio.IO.PlaceAsset.Survey { Rows = MiniNinjas.Studio.IO.TerrainPass.FreeHosts(lv, builtPrim, [-11542.3, 2105.1, 1054.37]), TerrainPrim = builtPrim };
                    var used = new HashSet<int>();
                    var assets = Path.Combine(Api.AppDir, "game assets");
                    int k = 0, ok = 0;
                    foreach (var dir in (args.Contains("--rev") ? Directory.GetDirectories(Path.Combine(assets, "entities")).OrderByDescending(d => d) : Directory.GetDirectories(Path.Combine(assets, "entities")).OrderBy(d => d)))
                    {
                        var id = Path.GetFileName(dir);
                        double x = -13800 + (k % 12) * 380, z = -1200 + (k / 12) * 380;
                        k++;
                        try
                        {
                            var line = MiniNinjas.Studio.IO.PlaceAsset.Place(lv, assets, id, [x, 2105.1, z], [1, 0, 0, 0, 1, 0, 0, 0, 1], levels, survey, [-11542.3, 2105.1, 1054.37], used, null, null);
                            steps.Add("OK  " + id + "  " + line); ok++;
                        }
                        catch (Exception e) { steps.Add("FAIL " + id + "  " + e.Message); }
                    }
                    steps.Add($"{ok} of {k} props placed");
                }
                // --props <spec.json>: [{asset, pos, world}] placed as place_asset does, after the rooms
                if (Program.Arg("--props") is { } spec)
                {
                    var levels = MiniNinjas.Studio.IO.PlaceAsset.ShippedLevels(@"F:\SteamLibrary\steamapps\common\Mini Ninjas");
                    var survey = new MiniNinjas.Studio.IO.PlaceAsset.Survey { Rows = MiniNinjas.Studio.IO.TerrainPass.FreeHosts(lv, builtPrim, [-11542.3, 2105.1, 1054.37]), TerrainPrim = builtPrim };
                    var used = new HashSet<int>();
                    foreach (var pr in System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(spec))!.AsArray())
                    {
                        var ps = pr!["pos"]!.AsArray().Select(x => (double)x!).ToArray();
                        var wm = pr["world"]!.AsArray().Select(x => (double)x!).ToArray();
                        steps.Add(MiniNinjas.Studio.IO.PlaceAsset.Place(lv, Path.Combine(Api.AppDir, "game assets"), pr["asset"]!.ToString(), ps, wm, levels, survey, [-11542.3, 2105.1, 1054.37], used, null, null));
                    }
                }
                lv.Write(args[2]);
                File.WriteAllText(args[4], string.Join(Environment.NewLine, steps) + Environment.NewLine + sw.ElapsedMilliseconds + " ms" + Environment.NewLine);
            }
            catch (Exception e) { File.WriteAllText(args[4], "FAILED: " + e); }
            return;
        }
        BrowseAll = args.Contains("--browse-all");
        StartModels = BrowseAll || args.Contains("--models");
        int it = Array.IndexOf(args, "--target");
        if (it >= 0 && args.Length > it + 1) StartTarget = args[it + 1];
        int ir = Array.IndexOf(args, "--reskin");
        if (ir >= 0 && args.Length > ir + 2) { ReskinSlot = args[ir + 1]; ReskinImage = args[ir + 2]; }
        int imm = Array.IndexOf(args, "--import-model");
        if (imm >= 0 && args.Length > imm + 1) ImportModel = args[imm + 1];
        int iex = Array.IndexOf(args, "--export-mod");
        if (iex >= 0 && args.Length > iex + 1) ExportMod = args[iex + 1];
        if (StartTarget is not null) StartModels = true;
        int im = Array.IndexOf(args, "--mnstudio");
        if (im >= 0 && args.Length > im + 1) ImportFile = args[im + 1];
        StartLevel = args.Contains("--level") || ImportFile is not null;
        StartEditor = args.Contains("--editor");
        int isp = Array.IndexOf(args, "--save-project");
        if (isp >= 0 && args.Length > isp + 1) SaveProjectTo = args[isp + 1];
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    /// <summary>--prp-check &lt;level.zip&gt; &lt;out.txt&gt;: the level's PRP read and written back -- identical?</summary>
    static string PrpCheck(string zip)
    {
        try
        {
            using var z = System.IO.Compression.ZipFile.OpenRead(zip);
            var e = z.Entries.First(x => x.FullName.EndsWith(".prp", StringComparison.OrdinalIgnoreCase));
            using var s = e.Open(); using var ms = new MemoryStream(); s.CopyTo(ms);
            var a = ms.ToArray();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var f = MiniNinjas.Mods.PrpFile.Parse(a);
            var parse = sw.ElapsedMilliseconds;
            var b = f.Write();
            int first = -1;
            for (int i = 0; i < Math.Min(a.Length, b.Length); i++) if (a[i] != b[i]) { first = i; break; }
            return $"{e.FullName}: {a.Length} bytes, {f.Defs.Count} defs, {f.Ins.Count} instructions, parsed in {parse} ms\n" +
                   $"written {b.Length} bytes, identical: {a.AsSpan().SequenceEqual(b)}, first difference at {first}\n";
        }
        catch (Exception x) { return "FAILED: " + x; }
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();
}
