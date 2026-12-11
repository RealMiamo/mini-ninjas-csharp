using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MiniNinjas.Mods;

namespace MiniNinjas.Studio.IO;

/// <summary>
/// BUILD & PLAY: a level of the project made into a real level file, put where the game finds it,
/// and the game started with its console -- so `load &lt;name&gt;` opens it.
/// </summary>
/// <remarks>
/// (the author 2026-11-30: "we need button too open the game with the level installed so i can open up the
/// ingame console too load the level"; she chose to PORT the Python builder rather than call it.)
/// A port of level_editor.create_scene / rebuild_scene, in stages. STAGE 1, here:
/// <list type="bullet">
/// <item>the level is the Python editor's TEMPLATE scene (<c>Scenes/Locations/TES/test_level.zip</c>,
/// already emptied, with its flat 50 × 50 m ground) cloned under a free 3-character folder code: the
/// archive names "Locations/TES/" hundreds of times inside binary blobs at fixed offsets, so the code
/// MUST be the same length and is replaced byte-for-byte (create_scene);</item>
/// <item>the player start is written into the PRP: the 3-float position at the template's recorded
/// instruction, and its facing in the 9-float rotation just before it (set_spawn / _write_yaw),
/// standing on the ground (spawn_snap, 8 cm up).</item>
/// </list>
/// NOT YET (later stages): the sculpted terrain mesh and its collision, the navmesh, props,
/// enemies, water, grass, trigger zones, hiding the template's sky. The build log says so.
/// </remarks>
static class LevelBuild
{
    public const string BaseCode = "TES", BaseStem = "test_level";
    const int SpawnIdxDefault = 145185;

    /// <summary>The template level: the launcher's game copy first (that is what it plays), then the game folder.</summary>
    public static string? FindBase(string gameDir) =>
        Path.Combine(gameDir, "Scenes", "Locations", BaseCode, BaseStem + ".zip") is var p && File.Exists(p) ? p : null;

    /// <summary>Where Build &amp; Play puts levels and starts the game: the C# launcher's own game copy, else the game folder.</summary>
    public static string? PlayDir(string appDir, string gamePath)
    {
        var mods = ModExport.FindLauncherMods(appDir);
        if (mods is not null)
        {
            var modded = Path.Combine(Path.GetDirectoryName(mods)!, "ModdedGame");
            if (File.Exists(Path.Combine(modded, "ninja.exe"))) return modded;
        }
        return File.Exists(Path.Combine(gamePath, "ninja.exe")) ? gamePath : null;
    }

    /// <summary>
    /// The game as INSTALLED, for building from: when <paramref name="gamePath"/> is the launcher's
    /// ModdedGame copy (mods already compiled into its levels), the install it mirrors -- the
    /// launcher's config.json beside it names it. Else <paramref name="gamePath"/> itself.
    /// </summary>
    /// <remarks>
    /// ⚠ A level is built from the player's game by the launcher too (LevelMod): both must start from
    /// the same untouched files, or a level Build &amp; Play showed is not the level a mod plays.
    /// </remarks>
    public static string PristineGame(string gamePath)
    {
        try
        {
            var full = Path.GetFullPath(gamePath).TrimEnd(Path.DirectorySeparatorChar, '/');
            if (string.Equals(Path.GetFileName(full), "ModdedGame", StringComparison.OrdinalIgnoreCase)
                && Path.Combine(Path.GetDirectoryName(full)!, "config.json") is var cfg && File.Exists(cfg)
                && JsonNode.Parse(File.ReadAllText(cfg))?["game_path"]?.ToString() is { Length: > 0 } g
                && File.Exists(Path.Combine(g, "ninja.exe")))
                return g;
        }
        catch { }
        return gamePath;
    }

    /// <summary>The launcher's tools (mninject + overlay), beside its mods folder.</summary>
    public static string? LauncherTools(string appDir)
    {
        var mods = ModExport.FindLauncherMods(appDir);
        if (mods is null) return null;
        var t = Path.Combine(Path.GetDirectoryName(mods)!, "tools");
        return File.Exists(Path.Combine(t, "mninject.exe")) && File.Exists(Path.Combine(t, "MiniNinjasOverlay.dll"))
            && File.Exists(Path.Combine(t, "mn_dinput8.dll")) ? t : null;
    }

    static readonly System.Text.RegularExpressions.Regex Shipped = new("^C\\d\\d$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>A free folder code S01..S99 (never a shipped Cnn), or the one this level already had.</summary>
    public static string CodeFor(string playDir, string level, Dictionary<string, string> staged)
    {
        if (staged.TryGetValue(level, out var had)) return had;
        var root = Path.Combine(playDir, "Scenes", "Locations");
        var used = Directory.Exists(root) ? Directory.GetDirectories(root).Select(d => Path.GetFileName(d).ToUpperInvariant()).ToHashSet() : [];
        used.UnionWith(staged.Values);
        for (int n = 1; n < 100; n++)
        {
            var c = $"S{n:00}";
            if (!used.Contains(c) && !Shipped.IsMatch(c)) return c;
        }
        throw new InvalidOperationException("no free level folder code left (S01–S99 are all taken)");
    }

    /// <summary>A level name the game can load: what the console's `load` takes.</summary>
    public static string FileName(string level)
    {
        var bad = Path.GetInvalidFileNameChars();
        var s = new string([.. level.Trim().Select(c => bad.Contains(c) ? '_' : c)]);
        if (s.Count(char.IsLetterOrDigit) < 3) throw new InvalidOperationException($"'{level}': a level name needs at least 3 letters or digits");
        return s;
    }

    /// <summary>
    /// Build one level: the template cloned to <paramref name="outZip"/> under <paramref name="code"/>,
    /// with the spawn written. Returns the build log.
    /// </summary>
    public static List<string> Build(string baseZip, string outZip, string code, string stem, JsonObject level, int spawnIdx,
                                     string assetsDir, Dictionary<string, PlaceAsset.Source> shipped)
    {
        var steps = new List<string>();
        var oldDir = Encoding.ASCII.GetBytes($"Locations/{BaseCode}/");
        var newDir = Encoding.ASCII.GetBytes($"Locations/{code}/");
        if (oldDir.Length != newDir.Length) throw new InvalidOperationException("folder codes must be 3 characters");
        string oldEntry = $"Scenes/Locations/{BaseCode}/{BaseStem}", newEntry = $"Scenes/Locations/{code}/{stem}";
        Directory.CreateDirectory(Path.GetDirectoryName(outZip)!);

        // the template, in memory, under the level's own folder code (create_scene)
        var lv = LevelFile.Read(baseZip);
        int replaced = 0;
        foreach (var n in lv.Order.ToList())
        {
            var data = lv.Blobs[n];
            replaced += ReplaceAll(data, oldDir, newDir);
            var name = n.StartsWith(oldEntry, StringComparison.Ordinal) ? newEntry + n[oldEntry.Length..] : n;
            if (name != n) { lv.Blobs.Remove(n); lv.Blobs[name] = data; lv.Order[lv.Order.IndexOf(n)] = name; }
        }
        steps.Add($"level copied from the template as {code}/{stem} ({replaced} folder references rewritten)");

        // the sky dome off (until a level can choose a backdrop, none reads better than a grey one)
        if (RoomPasses.HideBackdrop(lv) is var bd && bd > 0) steps.Add("backdrop hidden");

        // the terrain (rebuild_scene's terrain step): EVERY level gets the grid terrain -- sculpted,
        // or flat at its base plane when it never was -- because the template's box has no collision
        // record of its own and crashed on load about every other time
        var have = TemplateTerrain(baseZip);
        var want = level["terrain"] as JsonObject;
        double[]? builtHeights = null; int builtCells = 0; double tw = 0, td = 0; double[] tpos = []; int builtPrim = 0;
        if (level.ContainsKey("terrain") && want is null && have is not null)
        {
            DeleteTerrain(lv, have.Value.Prim, have.Value.Pos);
            steps.Add("terrain removed");
        }
        else if (want is not null && have is not null)
        {
            var h = have.Value;
            // the template terrain's own group, read before the terrain moves onto the band hosts:
            // the grass must ride a scatter entity of it (a group is culled as a unit)
            int? terrainGroup = null;
            {
                var ins0 = lv.ParsedPrp().Ins; var objs0 = SceneGraph.Walk(ins0);
                foreach (var b in Bounds.Blocks(ins0))
                    if (b.Prim == h.Prim && SceneGraph.OwnerObject(objs0, b.PrimIdx) is { } tr) { terrainGroup = tr.Parent; break; }
            }
            tw = PyStudio.N(want["w"], h.W); td = PyStudio.N(want["d"], h.D);
            int cells = (int)PyStudio.N(want["cells"], TerrainPass.Cells);
            double[]? hs = (want["heights"] as JsonArray)?.Select(x => PyStudio.N(x)).ToArray();
            double hh;
            if (hs is null || hs.Length != (cells + 1) * (cells + 1))
            {
                // a NEW terrain starts flat at its own base plane, height ZERO (the Python rule)
                cells = Math.Max(cells, TerrainPass.CellsFor(tw, td));
                hh = 0; hs = Enumerable.Repeat(0.0, (cells + 1) * (cells + 1)).ToArray();
            }
            else hh = PyStudio.N(want["h"], h.H);
            // the size the editor gave it (le_resize_terrain); the grid is built at that footprint
            if (!(tw > 0 && tw <= 200000)) tw = h.W;
            if (!(td > 0 && td <= 200000)) td = h.D;
            // where it stands: the document's centre (expanding on one side moves it), else the template's
            double[] at = want["pos"] is JsonArray { Count: 3 } wpos && wpos.All(v => double.IsFinite(PyStudio.N(v)))
                ? [PyStudio.N(wpos[0]), PyStudio.N(wpos[1]), PyStudio.N(wpos[2])] : h.Pos;
            tpos = at;
            steps.AddRange(TerrainPass.Install(lv, h.Prim, at, tw, td, hh, hs, cells, out builtPrim, out var usedHs, out var usedCells, want, shipped));
            if (usedCells != cells && !steps.Any(x => x.Contains("solid hosts carry"))) steps.Add($"⚠ the level can carry a {usedCells}×{usedCells} grid, not {cells}×{cells} — the shape was resampled to fit");
            hs = usedHs; cells = usedCells;
            builtHeights = hs; builtCells = cells;
            // GRASS (scatter.install_grass): the game's own scatter fields grown on the painted cells
            if (want["grass"] is JsonArray { Count: > 0 } grass && grass.OfType<JsonObject>().Any(g => (g["cells"] as JsonArray)?.Count > 0))
            {
                try { steps.AddRange(GrassPass.Install(lv, grass, builtPrim, at, tw, td, hs, cells, shipped, Path.Combine(assetsDir, "ground_palette", "grass_catalogue.json"), terrainGroup)); }
                catch (Exception e) { steps.Add("⚠ grass failed: " + e.Message); }
            }
            // how far the level is DRAWN: its room grown round the terrain, then the template's swim
            // volumes and inside-bounds out of the way (bounds.set_bounds, water.install_water)
            double margin = want["bounds_margin"] is { } bm ? PyStudio.N(bm) : 4000.0;
            if (margin <= 0) steps.Add("bounds: left as the base level has them");
            else steps.Add(RoomPasses.SetBounds(lv, at, tw, td, hs.Max(), margin, want["bounds_height"] is { } bh && PyStudio.N(bh) > 0 ? PyStudio.N(bh) : 8000.0));
            steps.Add(RoomPasses.NoWater(lv));
        }

        // the player start, ON the ground under it (spawn_snap, 8 up)
        var spawn = level["spawn"]?.DeepClone() as JsonObject;
        if (spawn?["pos"] is JsonArray { Count: 3 } sp && builtHeights is not null
            && TerrainPass.HeightAt(builtHeights, builtCells, tw, td, tpos, PyStudio.N(sp[0]), PyStudio.N(sp[2])) is { } g)
            spawn["pos"] = new JsonArray(Math.Round(PyStudio.N(sp[0]), 2), Math.Round(g + 8.0, 2), Math.Round(PyStudio.N(sp[2]), 2));
        if (spawn is not null) WriteSpawn(lv.ParsedPrp(), spawn, spawnIdx, steps);
        else steps.Add("⚠ no spawn point — the player starts where the template puts him");

        // PROPS (asset_library.place_asset): each a real prop of the level -- its meshes and
        // materials carried in from the level it ships in, an entity of the level repointed at it,
        // its collision taken over or appended, turned exactly as the editor draws it
        // ⚠ a TENT is a breakable, not a prop (the Python editor's "Tent (breakable)", the author
        // 2026-12-02: "we need too make the tents breakiable"): any library X_Whole with an
        // X_Remains is built on one of the template's breakable groups, its meshes and sound swapped in
        var pairs = Breakables.Pairs(assetsDir).ToDictionary(p => p.WholeAsset);
        // ⚠ a SAMURAI's body placed from the props list is an enemy, not a prop (a skinned body
        // can't stand still as a prop -- it crashed the game): built as one of the template's own
        // dormant samurai, switched on where it stands (the author 2026-12-02: "we are also missing the samurais")
        var enemyOf = new Dictionary<string, string?>();
        string? EnemyKind(JsonObject x)
        {
            if (x["enemy"]?.ToString() is { Length: > 0 } ek) return ek;
            var id = x["entity"]?.ToString() ?? "";
            if (id.Length == 0) return null;
            if (!enemyOf.TryGetValue(id, out var k)) enemyOf[id] = k = Enemies.KindOfAsset(assetsDir, id);
            return k;
        }
        var props = (level["items"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(x => (x["entity"]?.ToString() ?? "").Length > 0 && (x["breakable"]?.ToString() ?? "").Length == 0
                        && !pairs.ContainsKey(x["entity"]!.ToString()) && EnemyKind(x) is null).ToList();
        if (props.Count > 0)
        {
            if (builtPrim == 0) steps.Add($"⚠ {props.Count} prop(s) NOT built: the level has no terrain to host them next to");
            else
            {
                var survey = new PlaceAsset.Survey { Rows = TerrainPass.FreeHosts(lv, builtPrim, tpos), TerrainPrim = builtPrim };
                var used = new HashSet<int>();
                Func<double, double, double?> ground = (x, z) => builtHeights is null ? null : TerrainPass.HeightAt(builtHeights, builtCells, tw, td, tpos, x, z);
                int ok = 0;
                foreach (var x in props)
                {
                    try
                    {
                        if (x["bw"] is not JsonArray { Count: 9 } bw || x["bs"] is not JsonArray { Count: 3 } bs) { steps.Add($"⚠ {x["label"]}: not shown in the editor this session, so its placement is unknown — open the level once, then build"); continue; }
                        double[] world = [.. bw.Select(v => PyStudio.N(v))], stand = [.. bs.Select(v => PyStudio.N(v))];
                        steps.Add(PlaceAsset.Place(lv, assetsDir, x["entity"]!.ToString(), stand, world, shipped, survey, tpos, used, ground, stand));
                        ok++;
                    }
                    catch (Exception e) { steps.Add($"⚠ {x["label"]}: NOT built — {e.Message}"); }
                }
                steps.Insert(steps.Count - Math.Min(steps.Count, props.Count), $"{ok} of {props.Count} prop{(props.Count == 1 ? "" : "s")} built:");
                // props the level had no collision slot for: carried by the ground band under them
                try { steps.AddRange(SharedGround.Apply(lv)); }
                catch (Exception e) { steps.Add("⚠ sharing the ground's collision failed: " + e.Message); }
            }
        }

        // breakables: each claims one of the template's own groups of its kind (apply_breakables),
        // standing ON the ground that was built (prop_follow_ground: the editor's unsculpted ground
        // is drawn at the slab's top, the built one at its base)
        var brk = new List<Breakables.Wanted>();
        foreach (var x in (level["items"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if ((x["breakable"]?.ToString() ?? "").Length == 0 || x["pos"] is not JsonArray { Count: 3 } bp) continue;
            double bx = PyStudio.N(bp[0]), by = PyStudio.N(bp[1]), bz = PyStudio.N(bp[2]);
            if (builtHeights is not null && TerrainPass.HeightAt(builtHeights, builtCells, tw, td, tpos, bx, bz) is { } gy && by - gy <= 220 + 40) by = gy;
            brk.Add(new Breakables.Wanted(x["breakable"]!.ToString(), [bx, by, bz], PyStudio.N(x["rot_y"]), Breakables.LootOf(x["loot"])));
        }
        foreach (var x in (level["items"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if ((x["breakable"]?.ToString() ?? "").Length > 0 || !pairs.TryGetValue(x["entity"]?.ToString() ?? "", out var pair)) continue;
            if (x["bw"] is not JsonArray { Count: 9 } bw || x["bs"] is not JsonArray { Count: 3 } bs) { steps.Add($"⚠ {x["label"]}: not shown in the editor this session, so its placement is unknown — open the level once, then build"); continue; }
            double[] m = [.. bw.Select(v => PyStudio.N(v))];
            double yaw = Math.Atan2(m[2], m[0]) * 180 / Math.PI;
            var loot = x["loot"] is JsonObject ? Breakables.LootOf(x["loot"]) : new Dictionary<string, int> { ["Coins"] = 3 };   // a shipped tent drops 3 coins
            // ON THE BUILT GROUND, as the vases and barrels above: the editor stands it on its ground,
            // drawn at the slab's TOP, the built one is at its base (the author 2026-12-07: "its floating a bit
            // above the ground")
            double ty = PyStudio.N(bs[1]);
            if (builtHeights is not null && TerrainPass.HeightAt(builtHeights, builtCells, tw, td, tpos, PyStudio.N(bs[0]), PyStudio.N(bs[2])) is { } tgy && ty - tgy <= 220 + 40) ty = tgy;
            brk.Add(new Breakables.Wanted("pair:" + pair.WholeAsset, [PyStudio.N(bs[0]), ty, PyStudio.N(bs[2])], yaw, loot, pair));
        }
        steps.AddRange(Breakables.Apply(lv, brk, assetsDir, shipped, builtPrim));

        // the navmesh: the template's was compiled for its own ground, so a samurai on ours walked the
        // old village heights through the air (install_terrain_navmesh) -- built LAST of the ground
        // work, with every solid prop and tent cut out of it, so enemies walk round them
        if (builtHeights is not null)
        {
            try { steps.Add(Pf4.Install(lv, tw, td, tpos, builtHeights, builtCells, lv.Footprints)); }
            catch (Exception e) { steps.Add("⚠ navmesh failed: " + e.Message); }
        }

        // enemies: each one of the template's own dormant samurai, on the ground where it was put
        var foes = new List<Enemies.Wanted>();
        foreach (var x in (level["items"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if ((x["breakable"]?.ToString() ?? "").Length > 0 || EnemyKind(x) is not { } kind) continue;
            double[] p; double yaw = PyStudio.N(x["rot_y"]);
            if (x["bs"] is JsonArray { Count: 3 } bs) p = [PyStudio.N(bs[0]), PyStudio.N(bs[1]), PyStudio.N(bs[2])];
            else if (x["pos"] is JsonArray { Count: 3 } xp) p = [PyStudio.N(xp[0]), PyStudio.N(xp[1]), PyStudio.N(xp[2])];
            else continue;
            if (x["bw"] is JsonArray { Count: 9 } bw) yaw = Math.Atan2(PyStudio.N(bw[2]), PyStudio.N(bw[0])) * 180 / Math.PI;
            if (builtHeights is not null && TerrainPass.HeightAt(builtHeights, builtCells, tw, td, tpos, p[0], p[2]) is { } gy && Math.Abs(p[1] - gy) <= 260) p[1] = gy;
            foes.Add(new Enemies.Wanted(kind, p, yaw));
        }
        try { steps.AddRange(Enemies.Apply(lv, foes)); }
        catch (Exception e) { steps.Add("⚠ enemies failed: " + e.Message); }

        lv.Write(outZip);
        return steps;
    }

    /// <summary>The template's own terrain, from its sidecar: prim, centre, size.</summary>
    /// <summary>The biggest terrain grid (cells a side) the template can build with every cell walkable, or null.</summary>
    public static int? SolidCells(string baseZip)
    {
        if (TemplateTerrain(baseZip) is not { } t) return null;
        return TerrainPass.SolidCells(LevelFile.Read(baseZip), t.Prim, t.Pos);
    }

    static (int Prim, double[] Pos, double W, double H, double D)? TemplateTerrain(string baseZip)
    {
        try
        {
            if (JsonNode.Parse(File.ReadAllText(baseZip + ".editor.json"))?["terrain"] is JsonObject t && t["pos"] is JsonArray { Count: 3 } p)
                return ((int)PyStudio.N(t["prim"]), [PyStudio.N(p[0]), PyStudio.N(p[1]), PyStudio.N(p[2])], PyStudio.N(t["w"], 5000), PyStudio.N(t["h"], 40), PyStudio.N(t["d"], 5000));
        }
        catch { }
        return (14219, [-11542.3, 2105.1, 1054.37], 5000, 40, 5000);
    }

    /// <summary>delete_terrain: its PrimId cleared (0 = no mesh, and no collision); the record stays.</summary>
    static void DeleteTerrain(LevelFile lv, int prim, double[] pos)
    {
        var ins = lv.ParsedPrp().Ins;
        foreach (var (p, i, pid) in Bounds.Blocks(ins))
        {
            if (pid != prim) continue;
            if (Enumerable.Range(0, 3).Max(k => Math.Abs(ins[p[k]].F - pos[k])) <= 2.0) { ins[i].Num = 0; return; }
        }
        throw new InvalidOperationException("could not find the terrain in the level file");
    }

    /// <summary>Every occurrence of <paramref name="a"/> in place by <paramref name="b"/> (same length, so no offset moves).</summary>
    static int ReplaceAll(byte[] data, byte[] a, byte[] b)
    {
        int n = 0;
        var span = data.AsSpan();
        int at = 0;
        while (at <= data.Length - a.Length)
        {
            int k = span[at..].IndexOf(a);
            if (k < 0) break;
            b.CopyTo(span[(at + k)..]);
            at += k + a.Length;
            n++;
        }
        return n;
    }

    /// <summary>set_spawn: the position at the recorded instruction, the facing in the rotation before it.</summary>
    static void WriteSpawn(PrpFile prp, JsonObject spawn, int idx, List<string> steps)
    {
        var ins = prp.Ins;
        bool Looks(int k) => k >= 0 && k + 3 < ins.Count && ins[k].Op == PrpOp.Array && Enumerable.Range(1, 3).All(n => ins[k + n].Op == PrpOp.Float32);
        if (!Looks(idx)) { steps.Add($"⚠ spawn NOT written: instruction {idx} is not a position in this template"); return; }
        if (spawn["pos"] is JsonArray { Count: 3 } p)
            for (int n = 0; n < 3; n++) ins[idx + 1 + n].Num = (float)PyStudio.N(p[n]);
        // the rotation: a 9-float Array ending just before the position
        int j = idx - 1, k = j - 1, cnt = 0;
        if (j > 0 && ins[j].Op == PrpOp.EndArray)
        {
            while (k > 0 && ins[k].Op == PrpOp.Float32) { cnt++; k--; }
            if (cnt == 9 && ins[k].Op == PrpOp.Array)
            {
                double a = PyStudio.N(spawn["yaw"]) * Math.PI / 180, c = Math.Cos(a), s = Math.Sin(a);
                double[] m = [c, 0, s, 0, 1, 0, s, 0, -c];
                for (int n = 0; n < 9; n++) ins[k + 1 + n].Num = (float)m[n];
            }
            else steps.Add("⚠ the spawn's facing could not be written (no rotation before it)");
        }
        var at = spawn["pos"] as JsonArray;
        steps.Add($"spawn at {Math.Round(PyStudio.N(at?[0]))}, {Math.Round(PyStudio.N(at?[1]))}, {Math.Round(PyStudio.N(at?[2]))}, facing {Math.Round(PyStudio.N(spawn["yaw"]))}°");
    }

    /// <summary>The template's recorded spawn instruction (its sidecar), else the known one.</summary>
    public static int TemplateSpawnIdx(string baseZip)
    {
        try
        {
            var side = baseZip + ".editor.json";
            if (File.Exists(side) && JsonNode.Parse(File.ReadAllText(side))?["spawn"]?["idx"] is JsonValue v && v.TryGetValue<int>(out int i)) return i;
        }
        catch { }
        return SpawnIdxDefault;
    }

    /// <summary>The template's sound banks beside the level (hard-linked: same volume, no disk; else copied).</summary>
    public static void LinkSounds(string baseZip, string outZip)
    {
        foreach (var ext in new[] { ".WAV", ".WHD" })
        {
            var src = Path.ChangeExtension(baseZip, ext);
            if (!File.Exists(src)) continue;
            var dst = Path.ChangeExtension(outZip, ext);
            if (File.Exists(dst)) File.Delete(dst);
            if (!CreateHardLink(dst, src, IntPtr.Zero)) File.Copy(src, dst);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateHardLink(string newFile, string existingFile, IntPtr security);

    /// <summary>
    /// Start the game with the overlay (console, fast input) the way the C# launcher does: mninject
    /// places the launcher's dinput8 proxy beside ninja.exe and starts it (no injection; Defender).
    /// </summary>
    public static void StartGame(string playDir, string tools)
    {
        var psi = new ProcessStartInfo(Path.Combine(tools, "mninject.exe")) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = playDir };
        foreach (var a in new[] { "--spawn", Path.Combine(tools, "MiniNinjasOverlay.dll"), "-", Path.Combine(playDir, "ninja.exe"), "--resume-delay", "2500" })
            psi.ArgumentList.Add(a);
        Process.Start(psi);
    }

    /// <summary>Is a copy of the game running from this folder?</summary>
    public static bool GameRunning(string playDir)
    {
        foreach (var p in Process.GetProcessesByName("ninja"))
        {
            try { if (string.Equals(Path.GetDirectoryName(p.MainModule?.FileName), Path.GetFullPath(playDir).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return true; }
            catch { return true; }                  // cannot tell: assume it is ours
            finally { p.Dispose(); }
        }
        return false;
    }
}
