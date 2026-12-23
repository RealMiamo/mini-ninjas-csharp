using Avalonia;
using AR = MiniNinjas.Studio.IO.AutoRig;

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

    /// <summary>
    /// <c>--unmirror-test &lt;game dir&gt; &lt;assets dir&gt; &lt;out dir&gt;</c>: every ninja's body cut down the middle as Mod Studio shows it
    /// non-mirrored (each triangle on its side's half?), Hiro's as an FBX, and a test mod written with Hiro and Futo non-mirrored.
    /// </summary>
    static void UnmirrorTest(string game, string assets, string outDir, List<string> said)
    {
        Directory.CreateDirectory(outDir);
        foreach (var t in MiniNinjas.Studio.IO.PyStudio.Targets.Where(t => t.Key.EndsWith("body", StringComparison.Ordinal)))
        {
            var parts = MiniNinjas.Studio.IO.PyStudio.TargetParts(assets, t);
            if (parts is null) { said.Add(t.Key + ": not read"); continue; }
            int left = 0, right = 0, bad = 0, doubled = 0, stiff = 0, cut = 0;
            var img = new MiniNinjas.Mods.Rgba(512, 512);
            foreach (var p0 in parts.Where(p => MiniNinjas.Mods.Unmirror.WhoOf(p.Group) is not null && p.Uv is not null))
            {
                bool st = p0.Part >= 0 && MiniNinjas.Studio.IO.UnmirrorParts.Stiff(p0.Part);
                var p = MiniNinjas.Studio.IO.UnmirrorParts.Cut(p0, st);
                cut++; if (st) stiff++;
                doubled += p.Pos.Length / 3 - p0.Pos.Length / 3;
                for (int k = 0; k + 2 < p.Idx.Length; k += 3)
                {
                    int a = p.Idx[k], b = p.Idx[k + 1], c = p.Idx[k + 2];
                    bool r = (p.Pos[a * 3] + p.Pos[b * 3] + p.Pos[c * 3]) / 3 < 0;
                    float va = p.Uv![a * 2 + 1], vb = p.Uv[b * 2 + 1], vc = p.Uv[c * 2 + 1];
                    bool ok = st || !r ? va <= 0.501f && vb <= 0.501f && vc <= 0.501f : va >= 0.499f && vb >= 0.499f && vc >= 0.499f;
                    if (r && !st) right++; else left++;
                    if (!ok) bad++;
                    foreach (int v in new[] { a, b, c })
                    {
                        int x = Math.Clamp((int)(p.Uv[v * 2] * 511), 0, 511), y = Math.Clamp((int)(p.Uv[v * 2 + 1] * 511), 0, 511), q = (y * 512 + x) * 4;
                        img.Pixels[q] = (byte)(r && !st ? 255 : 40); img.Pixels[q + 1] = (byte)(st ? 200 : 40); img.Pixels[q + 2] = (byte)(r && !st ? 40 : 255); img.Pixels[q + 3] = 255;
                    }
                }
            }
            said.Add($"{t.Key}: {cut} part(s) cut ({stiff} stiff, on top), {left} triangles on the top, {right} on the bottom, {doubled} point(s) doubled, {bad} on the wrong half");
            File.WriteAllBytes(Path.Combine(outDir, t.Key + "_uv.png"), MiniNinjas.Mods.Png.Encode(img));
        }
        // Hiro's body as an FBX, cut and wearing a sheet
        var levels = MiniNinjas.Studio.IO.GameModels.Levels(game, assets);
        var hb = MiniNinjas.Studio.IO.PyStudio.Targets.First(t => t.Key == "hirobody");
        var game0 = MiniNinjas.Studio.IO.PyStudio.TargetParts(assets, hb)!.First(p => p.Group == "Hiro" && p.Png is not null).Png!;
        var sheet = MiniNinjas.Mods.Unmirror.Sheet(MiniNinjas.Mods.Png.Decode(game0));
        // their right (the bottom) tinted red, so a look at it shows which side is which
        for (int i = sheet.Pixels.Length / 2; i < sheet.Pixels.Length; i += 4) { sheet.Pixels[i] = (byte)Math.Min(255, sheet.Pixels[i] + 120); sheet.Pixels[i + 1] /= 2; sheet.Pixels[i + 2] /= 2; }
        var sheetPng = MiniNinjas.Mods.Png.Encode(sheet);
        File.WriteAllBytes(Path.Combine(outDir, "hiro_sheet.png"), sheetPng);
        var m = MiniNinjas.Studio.IO.GameModels.Target(assets, levels, hb, new Dictionary<string, byte[]> { ["Hiro"] = sheetPng }, new HashSet<string> { "Hiro" })
                ?? throw new InvalidOperationException("hirobody: not read");
        foreach (var p in m.Parts)
        {
            int n = p.Pos.Length / 3;
            bool sane = p.Nrm.Length == n * 3 && (p.Uv is null || p.Uv.Length == n * 2) && (p.Bones is null || p.Bones.Length == n * 4) && (p.Weights is null || p.Weights.Length == n * 4)
                        && p.Idx.All(i => i >= 0 && i < n);
            said.Add($"fbx part {p.Name}: {n} points, {p.Idx.Length / 3} tris, lists agree {sane}");
        }
        MiniNinjas.Studio.IO.FbxFile.Write(m, Path.Combine(outDir, "hirobody_unmirrored.fbx"), Path.Combine(outDir, "textures"));
        // the mod
        var zip = Path.Combine(outDir, "unmirror_test_mod.zip");
        var what = MiniNinjas.Studio.IO.ModExport.Write(zip, "unmirror test", "1.0", "test", "", new Dictionary<string, byte[]> { ["Hiro"] = sheetPng }, [], unmirror: ["hiro", "futo"]);
        using var z = System.IO.Compression.ZipFile.OpenRead(zip);
        using var r0 = new StreamReader(z.GetEntry("mod.json")!.Open());
        var mj = System.Text.Json.Nodes.JsonNode.Parse(r0.ReadToEnd())!;
        said.Add($"mod: {what}; min_launcher {mj["min_launcher"]}; unmirror {mj["changes"]?["unmirror"]?.ToJsonString()}; textures {mj["changes"]?["textures"]?.ToJsonString()}");
    }

    static void BodyTest(string game, string assets, string outDir, List<string> said)
    {
        var levels = MiniNinjas.Studio.IO.GameModels.Levels(game, assets);
        MiniNinjas.Studio.IO.ModelData Of(string key) => MiniNinjas.Studio.IO.GameModels.Target(assets, levels, MiniNinjas.Studio.IO.PyStudio.Targets.First(t => t.Key == key))
                                                         ?? throw new InvalidOperationException(key + ": not read");
        var hiro = Of("hirobody");
        said.Add($"hirobody: {hiro.Parts.Count} parts ({string.Join(", ", hiro.Parts.Select(p => $"{p.Name}/{p.Texture} {p.Pos.Length / 3}"))}), {hiro.Bones.Length} bones");
        var suz = Of("suzumebody");
        said.Add($"suzumebody: {suz.Parts.Count} parts ({string.Join(", ", suz.Parts.Select(p => $"{p.Name}/{p.Texture} {p.Pos.Length / 3}"))})");
        var fbx = Path.Combine(outDir, "hirobody.fbx");
        MiniNinjas.Studio.IO.FbxFile.Write(hiro, fbx, Path.Combine(outDir, "textures"));
        MiniNinjas.Studio.IO.FbxFile.Write(suz, Path.Combine(outDir, "suzumebody.fbx"), Path.Combine(outDir, "textures"));
        var m = MiniNinjas.Studio.IO.FbxRead.Read(fbx);
        said.Add($"read back: {m.Pos.Length / 3} points, {m.Idx.Length / 3} tris, {m.Materials.Count} materials ({string.Join(", ", m.Materials.Select(x => x.Name + (x.Picture is null ? "" : $" {x.Picture.Length}B")))}), {m.Bones.Count} bones, weights {(m.VertBones is null ? "none" : "yes")}, {m.Unweighted} unweighted");
        var placed = MiniNinjas.Studio.IO.HiroBody.FromFbx(m, hiro.Bones);
        said.Add($"placed: {placed.Matched} bones matched, off {placed.Off:0.000}, own weights {(placed.Bones is not null)}, not his [{string.Join(",", placed.NotHis)}]");
        // the points against his own: each read-back point's nearest of the game's
        var src = MiniNinjas.Studio.IO.HiroBody.Source(hiro);
        var all = hiro.Parts.SelectMany(p => Enumerable.Range(0, p.Pos.Length / 3).Select(i => new System.Numerics.Vector3(p.Pos[i * 3], p.Pos[i * 3 + 1], p.Pos[i * 3 + 2]))).ToArray();
        double far = 0, sum = 0; int n = placed.Pos.Length / 3;
        for (int i = 0; i < n; i++)
        {
            var q = new System.Numerics.Vector3(placed.Pos[i * 3], placed.Pos[i * 3 + 1], placed.Pos[i * 3 + 2]);
            float d = all.Min(a => System.Numerics.Vector3.Distance(a, q)); far = Math.Max(far, d); sum += d;
        }
        said.Add($"points vs his: mean {sum / n:0.0000}, worst {far:0.0000}");
        var bones = placed.Bones ?? new int[n * 4]; var w = placed.Weights ?? new float[n * 4];
        // his body's weights for the same points (what a model without its own gets), against its own
        var cb = new int[n * 4]; var cw = new float[n * 4];
        MiniNinjas.Studio.IO.HiroBody.CopyWeights(placed.Pos, cb, cw, src, onlyEmpty: false);
        int same = 0; for (int i = 0; i < n; i++) if (cb[i * 4] == bones[i * 4]) same++;
        said.Add($"copied weights: strongest bone the same as its own for {same} of {n}");
        MiniNinjas.Studio.IO.HiroBody.CopyWeights(placed.Pos, bones, w, src, onlyEmpty: true);
        var (uv, pic) = MiniNinjas.Studio.IO.HiroBody.OnePicture(m, b => { try { return MiniNinjas.Mods.Png.Decode(b); } catch { return null; } });
        said.Add($"picture: {(pic is null ? "none" : $"{pic.Width}x{pic.Height}")}, uv {(uv is null ? "none" : "yes")}");
        var his = hiro.Parts.First(p => p.Texture == "Hiro" && p.Png is not null).Png!;
        var skin = MiniNinjas.Studio.IO.HiroBody.Skin(placed.Pos, m.Idx, uv, pic, bones, w, hiro.Bones, MiniNinjas.Mods.Png.Decode(his), true, false, out var note);
        var bytes = skin.Bytes();
        var back = MiniNinjas.Mods.CharacterSkin.Load(bytes);
        said.Add($"skin: {bytes.Length} bytes, {back.Points.Length / 52} points, {back.Triangles.Length / 3} tris, sheet {back.Picture.Width}x{back.Picture.Height}, fine {back.Fine}, keep [{string.Join(",", back.Keep)}] {note}");
        File.WriteAllBytes(Path.Combine(outDir, "hiro.skin"), bytes);
        File.WriteAllBytes(Path.Combine(outDir, "hiro_sheet.png"), MiniNinjas.Mods.Png.Encode(back.Picture));
        foreach (var lv in new[] { "C01_NinjaVillage_Main", "C09_BossFight_Main" })
        {
            if (!levels.TryGetValue(lv, out var zip)) { said.Add(lv + ": not found"); continue; }
            var g = MiniNinjas.Studio.IO.GameLevel.Open(zip);
            var log = new List<string>();
            var edits = MiniNinjas.Mods.CharacterSwap.Patch(g.Prm, g.Mat, back, log.Add);
            said.Add($"{lv}: {edits.Length} chunks changed ({edits.Count(e => e.Data.Length > 0 && e.Data.All(x => x == 0))} emptied)" + string.Concat(log.Take(12).Select(x => Environment.NewLine + "  " + x)));
        }
        try { AutoRigTest(hiro, Of, outDir, said); }
        catch (Exception e) { said.Add("AUTORIG FAILED: " + e); }
        foreach (var bn in MiniNinjas.Studio.IO.HiroBody.Ninjas.Where(x => x.Who != "hiro"))
            try { OtherBodyTest(bn, levels, Of, outDir, said); }
            catch (Exception e) { said.Add($"BODY {bn.Who} FAILED: " + e); }
    }

    /// <summary>Another ninja's body out as FBX and back in as their body: onto their bones, skinned, patched into C02 (where all of them are).</summary>
    static void OtherBodyTest(MiniNinjas.Studio.IO.BodyNinja bn, Dictionary<string, string> levels, Func<string, MiniNinjas.Studio.IO.ModelData> of, string outDir, List<string> said)
    {
        var who = of(bn.Targets[0]);
        var body = new MiniNinjas.Studio.IO.ModelData(who.Name, [.. who.Parts.Where(p => p.Texture == bn.Slot)], who.Bones);
        var fbx = Path.Combine(outDir, bn.Who + "_only.fbx");
        MiniNinjas.Studio.IO.FbxFile.Write(body, fbx, Path.Combine(outDir, "textures_" + bn.Who));
        var m = MiniNinjas.Studio.IO.FbxRead.Read(fbx);
        var placed = MiniNinjas.Studio.IO.HiroBody.FromFbx(m, who.Bones);
        int n = placed.Pos.Length / 3;
        var bones = placed.Bones ?? new int[n * 4]; var w = placed.Weights ?? new float[n * 4];
        var src = MiniNinjas.Studio.IO.HiroBody.Source(who, bn.Slot);
        var cb = new int[n * 4]; var cw = new float[n * 4];
        MiniNinjas.Studio.IO.HiroBody.CopyWeights(placed.Pos, cb, cw, src, onlyEmpty: false);
        int same = 0; for (int i = 0; i < n; i++) if (cb[i * 4] == bones[i * 4]) same++;
        MiniNinjas.Studio.IO.HiroBody.CopyWeights(placed.Pos, bones, w, src, onlyEmpty: true);
        var (uv, pic) = MiniNinjas.Studio.IO.HiroBody.OnePicture(m, b => { try { return MiniNinjas.Mods.Png.Decode(b); } catch { return null; } });
        var skin = MiniNinjas.Studio.IO.HiroBody.Skin(bn, placed.Pos, m.Idx, uv, pic, bones, w, who.Bones, null, false, false, out var note);
        var bytes = skin.Bytes();
        var back = MiniNinjas.Mods.CharacterSkin.Load(bytes);
        File.WriteAllBytes(Path.Combine(outDir, bn.Who + ".skin"), bytes);
        File.WriteAllBytes(Path.Combine(outDir, bn.Who + "_sheet.png"), MiniNinjas.Mods.Png.Encode(back.Picture));
        var him = new AR.Him(who, bn.Slot);
        // the skin's UVs against the game's own at the same spot, and its sheet against their picture (a flip or a squash shows)
        var gp = body.Parts.SelectMany(p => Enumerable.Range(0, p.Pos.Length / 3).Select(i => (P: new System.Numerics.Vector3(p.Pos[i * 3], p.Pos[i * 3 + 1], p.Pos[i * 3 + 2]), U: p.Uv is null ? default : new System.Numerics.Vector2(p.Uv[i * 2], p.Uv[i * 2 + 1])))).ToArray();
        int uvSame = 0, sn = back.Points.Length / 52;
        for (int i = 0; i < sn; i++)
        {
            var d = back.Points.AsSpan(i * 52);
            var q = new System.Numerics.Vector3(BitConverter.ToSingle(d), BitConverter.ToSingle(d[4..]), BitConverter.ToSingle(d[8..]));
            var su = new System.Numerics.Vector2(BitConverter.ToSingle(d[36..]), BitConverter.ToSingle(d[40..]));
            float best = gp.Min(g => System.Numerics.Vector3.DistanceSquared(g.P, q));
            // (a seam: one spot with two UVs, either may be this one)
            if (gp.Any(g => System.Numerics.Vector3.DistanceSquared(g.P, q) <= best + 1e-4f && System.Numerics.Vector2.Distance(g.U, su) < 0.003f)) uvSame++;
        }
        var game = MiniNinjas.Mods.Png.Decode(body.Parts.First(p => p.Png is not null).Png!);
        long off = 0;
        if (game.Width == back.Picture.Width && game.Height == back.Picture.Height)
            for (int i = 0; i < game.Pixels.Length; i += 4) for (int c = 0; c < 3; c++) off += Math.Abs(game.Pixels[i + c] - back.Picture.Pixels[i + c]);
        said.Add($"  {bn.Who} UVs the game's own at the same spot: {uvSame} of {sn}; sheet vs their picture {game.Width}x{game.Height}: " + (game.Width == back.Picture.Width && game.Height == back.Picture.Height ? $"mean diff {off / (double)(game.Pixels.Length / 4 * 3):0.00}" : "other size"));
        said.Add($"BODY {bn.Who}: {who.Bones.Length} bones, source {src.P.Length} points; read back {n} points, {m.Idx.Length / 3} tris, {m.Bones.Count} bones; "
                 + $"placed {placed.Matched} matched, off {placed.Off:0.000}, not theirs [{string.Join(",", placed.NotHis)}]; copied weights agree {same} of {n}; "
                 + $"picture {(pic is null ? "none" : $"{pic.Width}x{pic.Height}")}; skin {bytes.Length} B, sheet {back.Picture.Width}x{back.Picture.Height}, "
                 + $"material {back.Material}, picture name {back.PictureName}, own {(back.Own is null ? "none" : "yes")}, no tie {back.NoTie}, keep [{string.Join(",", back.Keep)}] {note}; autorig height {him.Marks.H:0.0}");
        string lv = levels.Keys.FirstOrDefault(k => k.StartsWith("C02_")) ?? "";
        if (!levels.TryGetValue(lv, out var zip)) { said.Add("  C02: not found"); return; }
        var g = MiniNinjas.Studio.IO.GameLevel.Open(zip);
        var log = new List<string>();
        var edits = MiniNinjas.Mods.CharacterSwap.Patch(g.Prm, g.Mat, back, log.Add);
        said.Add($"  {lv}: {edits.Length} chunks changed ({edits.Count(e => e.Data.Length > 0 && e.Data.All(x => x == 0))} emptied)" + string.Concat(log.Take(14).Select(x => Environment.NewLine + "    " + x)));
    }

    static readonly string[] MainBones = ["PELVIS", "SPINE", "SPINE_1", "NECK", "HEAD", "LEFT_CLAVICLE", "LEFT_UPPER_ARM", "LEFT_FOREARM", "LEFT_HAND",
        "RIGHT_CLAVICLE", "RIGHT_UPPER_ARM", "RIGHT_FOREARM", "RIGHT_HAND", "LEFT_THIGH", "LEFT_CALF", "LEFT_FOOT", "LEFT_TOE", "RIGHT_THIGH", "RIGHT_CALF", "RIGHT_FOOT", "RIGHT_TOE"];

    /// <summary>The skeleton generator, the fitting onto him and the faces-out fix, on the game's own ninjas (whose real skeletons are known).</summary>
    static void AutoRigTest(MiniNinjas.Studio.IO.ModelData hiro, Func<string, MiniNinjas.Studio.IO.ModelData> of, string outDir, List<string> said)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var him = new AR.Him(hiro);
        var hm = him.Marks;
        said.Add($"AUTORIG him ({sw.ElapsedMilliseconds} ms): height {hm.H:0.0}, groin {(hm.G - hm.Bottom) / hm.H:0.00}, neck {(hm.N - hm.Bottom) / hm.H:0.00}, body {hm.Tw:0.0}x{hm.Td:0.0}, head {hm.HeadW:0.0}x{hm.HeadD:0.0}, arms {hm.Arms.Count(a => a is not null)}, legs {hm.Legs.Count(x => x is not null)}, turned {hm.Turned}, left {him.Left}, front {him.Front} [{hm.Notes}]");
        int[] mainOf = MainOf(hiro.Bones);

        // 1. on himself: his bones back where they are, his weights, nothing turned round
        var (hp, hi, hb, hw) = Mesh(hiro, p => p.Texture == "Hiro");
        sw.Restart();
        var mk = AR.Detect(hp, hi, him.Left, him.Front, hm);
        var gj = AR.Joints(mk, him);
        long tDetect = sw.ElapsedMilliseconds; sw.Restart();
        var (gb, gw) = AR.Weights(hp, hi, gj, mk, hiro.Bones);
        long tWeights = sw.ElapsedMilliseconds;
        said.Add($"  on himself: joints off {Errors(gj, him.J, hiro.Bones, hm.H)} ({tDetect} ms detect, {tWeights} ms weights)");
        said.Add($"  on himself: strongest bone the same as his own (by main bone) for {Agree(gb, gw, hb, hw, mainOf)} of {hp.Length / 3}");
        var rp = AR.Retarget(hp, gb, gw, gj, him, out float g0);
        said.Add($"  on himself: fitted back onto him moves points {Moved(hp, rp)} (size {g0:0.000})");
        var why = new List<string>();
        AR.FaceOut(hp, hi, him, out int fl0, why);
        var rev = (int[])hi.Clone(); for (int t = 0; t < rev.Length; t += 3) (rev[t + 1], rev[t + 2]) = (rev[t + 2], rev[t + 1]);
        AR.FaceOut(hp, rev, him, out int fl1);
        said.Add($"  faces out: his body {fl0} turned of {hi.Length / 3}; his body inside out {fl1} turned of {hi.Length / 3}");
        said.AddRange(why.Select(x => "    " + x));
        // himself in a T
        var hreal = him.J;
        var (htp, htj) = TPose(hp, hb, hw, hiro.Bones, [.. Enumerable.Range(0, hiro.Bones.Length)], hreal, hiro.Bones, him);
        var htm = AR.Detect(htp, hi, him.Left, him.Front, hm);
        said.Add($"  himself in a T: generated joints off {Errors(AR.Joints(htm, him), htj, hiro.Bones, htm.H)} [{htm.Notes}]");
        said.Add("    " + MarksVsReal(htm, htj, hiro.Bones));

        // 2. the others (their real skeletons have his bone names): the generator against them, and each fitted onto him both ways
        foreach (var key in new[] { "suzumebody", "futobody", "kunoichibody", "shunbody", "torabody" })
        {
            MiniNinjas.Studio.IO.ModelData o;
            try { o = of(key); } catch (Exception e) { said.Add($"  {key}: not read ({e.Message})"); continue; }
            var (op, oi, ob, ow) = Mesh(o, _ => true);
            var whyO = new List<string>();
            AR.FaceOut(op, oi, him, out int flO, whyO);
            said.Add($"  {key} as the game has it: {flO} triangles turned" + string.Concat(whyO.Where(x => x.Contains("turned round")).Select(x => Environment.NewLine + "      " + x)));
            var map = AR.MapBones([.. o.Bones.Select(b => (b.Name, b.Parent))], hiro.Bones);
            var real = new System.Numerics.Vector3[hiro.Bones.Length];
            for (int h = 0; h < real.Length; h++)
            {
                int best = -1, bd = int.MaxValue;
                for (int b = 0; b < map.Length; b++) if (map[b] == h) { int d = 0, at = b; while (at >= 0 && d < 99) { at = o.Bones[at].Parent; d++; } if (d < bd) { bd = d; best = b; } }
                real[h] = best >= 0 ? o.Bones[best].World.Translation : new System.Numerics.Vector3(float.NaN);
            }
            sw.Restart();
            var om = AR.Detect(op, oi, him.Left, him.Front, hm);
            var oj = AR.Joints(om, him);
            long td = sw.ElapsedMilliseconds;
            said.Add($"  {key} ({op.Length / 3} points, {o.Bones.Length} bones, {map.Count(x => x >= 0)} his): generated joints off {Errors(oj, real, hiro.Bones, om.H)} ({td} ms) [{om.Notes}]");
            said.Add("    " + MarksVsReal(om, real, hiro.Bones));
            // stood in a T (its arms straight out, as a model to rig mostly is): the generator against the real joints so posed
            var (tp, tj) = TPose(op, ob, ow, o.Bones, map, real, hiro.Bones, him);
            var tm = AR.Detect(tp, oi, him.Left, him.Front, hm);
            said.Add($"    in a T: generated joints off {Errors(AR.Joints(tm, him), tj, hiro.Bones, tm.H)} [{tm.Notes}]");
            said.Add("    in a T: " + MarksVsReal(tm, tj, hiro.Bones));
            WriteObj(Path.Combine(outDir, key + "_T.obj"), tp, oi, o.Parts.SelectMany(pt => pt.Uv is { } u && u.Length == pt.Pos.Length / 3 * 2 ? u : new float[pt.Pos.Length / 3 * 2]).ToArray());
            if (o.Parts.FirstOrDefault(pt => pt.Png is not null)?.Png is { } tpng) File.WriteAllBytes(Path.Combine(outDir, key + "_T.png"), tpng);
            {
                var tjj = AR.Joints(tm, him);
                var (tb, tw) = AR.Weights(tp, oi, tjj, tm, hiro.Bones);
                var tOn = AR.Retarget(tp, tb, tw, tjj, him, out float gT);
                said.Add($"    in a T, fitted onto him: {Box(tOn)} (size {gT:0.00})");
                WriteObj(Path.Combine(outDir, key + "_T_auto_on_hiro.obj"), tOn, oi);
            }
            // its own weights onto his bone numbers (a bone he hasn't: its parent's)
            var mb = new int[ob.Length];
            for (int i = 0; i < ob.Length; i++) { int b = ob[i], guard = 0; while (b >= 0 && b < map.Length && map[b] < 0 && guard++ < 64) b = o.Bones[b].Parent; mb[i] = b >= 0 && b < map.Length && map[b] >= 0 ? map[b] : 0; }
            var own = AR.Retarget(op, mb, ow, real, him, out float gOwn);
            var (ab, aw) = AR.Weights(op, oi, oj, om, hiro.Bones);
            said.Add($"  {key}: generated weights' strongest bone the same as its own for {Agree(ab, aw, mb, ow, mainOf)} of {op.Length / 3}");
            var auto = AR.Retarget(op, ab, aw, oj, him, out float gAuto);
            var whyA = new List<string>();
            AR.FaceOut(auto, oi, him, out int flA, whyA);
            said.AddRange(whyA.Where(x => x.Contains("turned round")).Select(x => "      fitted: " + x));
            said.Add($"  {key} on him: own skeleton {Box(own)} (size {gOwn:0.00}), generated {Box(auto)} (size {gAuto:0.00}), his body {Box(hp)}; faces turned {flA}");
            WriteObj(Path.Combine(outDir, key + "_own_on_hiro.obj"), own, oi);
            WriteObj(Path.Combine(outDir, key + "_auto_on_hiro.obj"), auto, oi);
            // the same body facing away, ten times bigger, off to one side (an .obj from anywhere): it is found and fitted all the same
            var far = new float[op.Length];
            for (int i = 0; i < op.Length; i += 3) (far[i], far[i + 1], far[i + 2]) = (-op[i] * 10 + 500, op[i + 1] * 10 + 50, -op[i + 2] * 10 - 300);
            var fm = AR.Detect(far, oi, him.Left, him.Front, hm);
            var fj = AR.Joints(fm, him);
            var (fb, fw) = AR.Weights(far, oi, fj, fm, hiro.Bones);
            var farOn = AR.Retarget(far, fb, fw, fj, him, out float gFar);
            said.Add($"  {key} turned round x10 elsewhere: turned {fm.Turned}, on him {Box(farOn)} (size {gFar:0.000}), off the plain one by {Moved(auto, farOn)}");
        }

        // 3. bone names from other programs
        foreach (var (rig, list) in new (string, (string, string?)[])[]
        {
            ("Mixamo", [("mixamorig:Hips", null), ("mixamorig:Spine", "mixamorig:Hips"), ("mixamorig:Spine1", "mixamorig:Spine"), ("mixamorig:Spine2", "mixamorig:Spine1"), ("mixamorig:Neck", "mixamorig:Spine2"), ("mixamorig:Head", "mixamorig:Neck"), ("mixamorig:HeadTop_End", "mixamorig:Head"),
                        ("mixamorig:LeftShoulder", "mixamorig:Spine2"), ("mixamorig:LeftArm", "mixamorig:LeftShoulder"), ("mixamorig:LeftForeArm", "mixamorig:LeftArm"), ("mixamorig:LeftHand", "mixamorig:LeftForeArm"), ("mixamorig:LeftHandIndex1", "mixamorig:LeftHand"),
                        ("mixamorig:RightShoulder", "mixamorig:Spine2"), ("mixamorig:RightArm", "mixamorig:RightShoulder"), ("mixamorig:RightForeArm", "mixamorig:RightArm"), ("mixamorig:RightHand", "mixamorig:RightForeArm"),
                        ("mixamorig:LeftUpLeg", "mixamorig:Hips"), ("mixamorig:LeftLeg", "mixamorig:LeftUpLeg"), ("mixamorig:LeftFoot", "mixamorig:LeftLeg"), ("mixamorig:LeftToeBase", "mixamorig:LeftFoot"), ("mixamorig:LeftToe_End", "mixamorig:LeftToeBase"),
                        ("mixamorig:RightUpLeg", "mixamorig:Hips"), ("mixamorig:RightLeg", "mixamorig:RightUpLeg"), ("mixamorig:RightFoot", "mixamorig:RightLeg"), ("mixamorig:RightToeBase", "mixamorig:RightFoot")]),
            ("Mixamo bare", [("Hips", null), ("Spine", "Hips"), ("Spine1", "Spine"), ("Spine2", "Spine1"), ("Neck", "Spine2"), ("Head", "Neck"), ("LeftArm", "Spine2"), ("RightUpLeg", "Hips")]),
            ("Unreal", [("root", null), ("pelvis", "root"), ("spine_01", "pelvis"), ("spine_02", "spine_01"), ("spine_03", "spine_02"), ("neck_01", "spine_03"), ("head", "neck_01"), ("clavicle_l", "spine_03"), ("upperarm_l", "clavicle_l"), ("lowerarm_l", "upperarm_l"), ("hand_l", "lowerarm_l"),
                        ("upperarm_r", "spine_03"), ("thigh_l", "pelvis"), ("calf_l", "thigh_l"), ("foot_l", "calf_l"), ("ball_l", "foot_l"), ("thigh_r", "pelvis"), ("calf_r", "thigh_r")]),
            ("3ds Max Biped", [("Bip01", null), ("Bip01 Pelvis", "Bip01"), ("Bip01 Spine", "Bip01 Pelvis"), ("Bip01 Spine1", "Bip01 Spine"), ("Bip01 Neck", "Bip01 Spine1"), ("Bip01 Head", "Bip01 Neck"), ("Bip01 L Clavicle", "Bip01 Neck"), ("Bip01 L UpperArm", "Bip01 L Clavicle"),
                        ("Bip01 L Forearm", "Bip01 L UpperArm"), ("Bip01 L Hand", "Bip01 L Forearm"), ("Bip01 L Finger0", "Bip01 L Hand"), ("Bip01 R Thigh", "Bip01 Pelvis"), ("Bip01 R Calf", "Bip01 R Thigh"), ("Bip01 R Foot", "Bip01 R Calf"), ("Bip01 R Toe0", "Bip01 R Foot")]),
            ("VRoid", [("Root", null), ("J_Bip_C_Hips", "Root"), ("J_Bip_C_Spine", "J_Bip_C_Hips"), ("J_Bip_C_Chest", "J_Bip_C_Spine"), ("J_Bip_C_UpperChest", "J_Bip_C_Chest"), ("J_Bip_C_Neck", "J_Bip_C_UpperChest"), ("J_Bip_C_Head", "J_Bip_C_Neck"),
                       ("J_Bip_L_Shoulder", "J_Bip_C_UpperChest"), ("J_Bip_L_UpperArm", "J_Bip_L_Shoulder"), ("J_Bip_L_LowerArm", "J_Bip_L_UpperArm"), ("J_Bip_L_Hand", "J_Bip_L_LowerArm"), ("J_Bip_R_UpperLeg", "J_Bip_C_Hips"), ("J_Bip_R_LowerLeg", "J_Bip_R_UpperLeg"), ("J_Bip_R_Foot", "J_Bip_R_LowerLeg"), ("J_Bip_R_ToeBase", "J_Bip_R_Foot")]),
            ("Blender", [("Armature", null), ("Hips", "Armature"), ("Spine", "Hips"), ("Chest", "Spine"), ("Neck", "Chest"), ("Head", "Neck"), ("Shoulder.L", "Chest"), ("UpperArm.L", "Shoulder.L"), ("LowerArm.L", "UpperArm.L"), ("Hand.L", "LowerArm.L"),
                         ("UpperLeg.R", "Hips"), ("LowerLeg.R", "UpperLeg.R"), ("Foot.R", "LowerLeg.R"), ("Toes.R", "Foot.R")]),
            ("Rigify", [("DEF-spine", null), ("DEF-spine.001", "DEF-spine"), ("DEF-spine.002", "DEF-spine.001"), ("DEF-spine.003", "DEF-spine.002"), ("DEF-spine.004", "DEF-spine.003"), ("DEF-spine.005", "DEF-spine.004"), ("DEF-spine.006", "DEF-spine.005"),
                        ("DEF-shoulder.L", "DEF-spine.003"), ("DEF-upper_arm.L", "DEF-shoulder.L"), ("DEF-forearm.L", "DEF-upper_arm.L"), ("DEF-hand.L", "DEF-forearm.L"), ("DEF-thigh.R", "DEF-spine"), ("DEF-shin.R", "DEF-thigh.R"), ("DEF-foot.R", "DEF-shin.R"), ("DEF-toe.R", "DEF-foot.R")]),
        })
        {
            var names = list.Select(x => x.Item1).ToList();
            var bones = list.Select(x => (x.Item1, x.Item2 is null ? -1 : names.IndexOf(x.Item2))).ToList();
            var m = AR.MapBones(bones, hiro.Bones);
            said.Add($"  names {rig}: " + string.Join(", ", names.Select((n, i) => $"{n}→{(m[i] >= 0 ? hiro.Bones[m[i]].Name : "-")}")));
        }

        // 4. the author's own model (the see-through one): its faces
        foreach (var zipPath in new[] { Program.Arg("--skin-zip") }.OfType<string>().Where(File.Exists))
        {
            using var z = System.IO.Compression.ZipFile.OpenRead(zipPath);
            var e = z.Entries.FirstOrDefault(x => x.FullName.EndsWith(".skin", StringComparison.OrdinalIgnoreCase));
            if (e is null) { said.Add("  skin zip: no .skin in it"); continue; }
            using var s = e.Open(); using var ms = new MemoryStream(); s.CopyTo(ms);
            var sk = MiniNinjas.Mods.CharacterSkin.Load(ms.ToArray());
            int n = sk.Points.Length / 52;
            var sp = new float[n * 3];
            for (int i = 0; i < n; i++) for (int k = 0; k < 3; k++) sp[i * 3 + k] = BitConverter.ToSingle(sk.Points, i * 52 + k * 4);
            var whyS = new List<string>();
            AR.FaceOut(sp, sk.Triangles, him, out int fm, whyS);
            said.Add($"  {Path.GetFileName(zipPath)}: {n} points, {sk.Triangles.Length / 3} tris: {fm} turned round to face out");
            said.AddRange(whyS.Take(30).Select(x => "    " + x));
        }
    }

    /// <summary>Where the generator found its parts against where its real joints are (in its frame: x to its left, y up, z to its front).</summary>
    static string MarksVsReal(AR.Marks m, System.Numerics.Vector3[] real, MiniNinjas.Mods.CharBone[] bones)
    {
        string R(string n) { int b = Array.FindIndex(bones, x => x.Name == n); return b < 0 || float.IsNaN(real[b].X) ? "?" : F(m.In(real[b])); }
        static string F(System.Numerics.Vector3 v) => $"({v.X:0},{v.Y:0},{v.Z:0})";
        var s = $"H {m.H:0} bottom {m.Bottom:0} G {m.G:0} N {m.N:0} Tw {m.Tw:0} Td {m.Td:0} U0 {m.U0:0} F0 {m.F0:0} reach {m.Reach:0.000} turned {m.Turned} | real pelvis {R("PELVIS")} neck {R("NECK")} head {R("HEAD")}";
        for (int k = 0; k < 2; k++)
        {
            string sd = k == 0 ? "LEFT_" : "RIGHT_";
            s += $" | arm{k} {(m.Arms[k] is { } a ? F(a.I) + "-" + F(a.E) : "none")} real {R(sd + "UPPER_ARM")}-{R(sd + "HAND")}";
            s += $" | leg{k} {(m.Legs[k] is { } l ? F(l.C) + " " + F(l.B) + " " + F(l.Toe) : "none")} real {R(sd + "THIGH")} {R(sd + "FOOT")} {R(sd + "TOE")}";
        }
        return s;
    }

    /// <summary>A body stood in a T: each upper arm turned (with all below it) so the arm points straight out to its side.</summary>
    static (float[] Pos, System.Numerics.Vector3[] Joints) TPose(float[] pos, int[] ob, float[] ow, MiniNinjas.Mods.CharBone[] own, int[] map, System.Numerics.Vector3[] real, MiniNinjas.Mods.CharBone[] his, AR.Him him)
    {
        var mats = Enumerable.Repeat(System.Numerics.Matrix4x4.Identity, own.Length).ToArray();
        var hj = Enumerable.Repeat(System.Numerics.Matrix4x4.Identity, his.Length).ToArray();
        foreach (var (sd, sg) in new[] { ("LEFT_", 1f), ("RIGHT_", -1f) })
        {
            int ua = Array.FindIndex(his, x => x.Name == sd + "UPPER_ARM"), hd = Array.FindIndex(his, x => x.Name == sd + "HAND");
            if (ua < 0 || hd < 0 || float.IsNaN(real[ua].X) || float.IsNaN(real[hd].X)) continue;
            var dir = System.Numerics.Vector3.Normalize(real[hd] - real[ua]);
            var want = him.Left * sg;
            var axis = System.Numerics.Vector3.Cross(dir, want);
            if (axis.LengthSquared() < 1e-8f) continue;
            var q = System.Numerics.Quaternion.CreateFromAxisAngle(System.Numerics.Vector3.Normalize(axis), MathF.Acos(Math.Clamp(System.Numerics.Vector3.Dot(dir, want), -1, 1)));
            var m = System.Numerics.Matrix4x4.CreateTranslation(-real[ua]) * System.Numerics.Matrix4x4.CreateFromQuaternion(q) * System.Numerics.Matrix4x4.CreateTranslation(real[ua]);
            bool Under(MiniNinjas.Mods.CharBone[] bs, int b, Func<int, bool> isTop) { int g = 0; while (b >= 0 && g++ < 99) { if (isTop(b)) return true; b = bs[b].Parent; } return false; }
            for (int b = 0; b < own.Length; b++) if (Under(own, b, x => map[x] == ua)) mats[b] = m;
            for (int b = 0; b < his.Length; b++) if (Under(his, b, x => x == ua)) hj[b] = m;
        }
        int n = pos.Length / 3;
        var outp = new float[pos.Length];
        for (int i = 0; i < n; i++)
        {
            var p = new System.Numerics.Vector3(pos[i * 3], pos[i * 3 + 1], pos[i * 3 + 2]);
            var acc = System.Numerics.Vector3.Zero; float sum = 0;
            for (int k = 0; k < 4; k++) { float w = ow[i * 4 + k]; int b = ob[i * 4 + k]; if (w <= 0 || b < 0 || b >= own.Length) continue; acc += System.Numerics.Vector3.Transform(p, mats[b]) * w; sum += w; }
            var r = sum > 0 ? acc / sum : p;
            (outp[i * 3], outp[i * 3 + 1], outp[i * 3 + 2]) = (r.X, r.Y, r.Z);
        }
        var joints = new System.Numerics.Vector3[real.Length];
        for (int b = 0; b < real.Length; b++) joints[b] = float.IsNaN(real[b].X) ? real[b] : System.Numerics.Vector3.Transform(real[b], hj[b]);
        return (outp, joints);
    }

    static (float[] Pos, int[] Idx, int[] B, float[] W) Mesh(MiniNinjas.Studio.IO.ModelData m, Func<MiniNinjas.Studio.IO.ModelPart, bool> which)
    {
        var pos = new List<float>(); var idx = new List<int>(); var b = new List<int>(); var w = new List<float>();
        foreach (var p in m.Parts.Where(which))
        {
            int at = pos.Count / 3, n = p.Pos.Length / 3;
            pos.AddRange(p.Pos); idx.AddRange(p.Idx.Select(i => i + at));
            for (int i = 0; i < n * 4; i++) { b.Add(p.Bones is { } pb && pb.Length == n * 4 ? pb[i] : 0); w.Add(p.Weights is { } pw && pw.Length == n * 4 ? pw[i] : i % 4 == 0 ? 1 : 0); }
        }
        return ([.. pos], [.. idx], [.. b], [.. w]);
    }

    /// <summary>Each of his bones' main bone (a finger's hand, the face's head...).</summary>
    static int[] MainOf(MiniNinjas.Mods.CharBone[] bones)
    {
        var outp = new int[bones.Length];
        int pelvis = Array.FindIndex(bones, x => x.Name == "PELVIS");
        for (int b = 0; b < bones.Length; b++)
        {
            int at = b, guard = 0;
            while (at >= 0 && !MainBones.Contains(bones[at].Name) && guard++ < 64) at = bones[at].Parent;
            outp[b] = at >= 0 && MainBones.Contains(bones[at].Name) ? at : pelvis;
        }
        return outp;
    }

    static string Agree(int[] b1, float[] w1, int[] b2, float[] w2, int[] mainOf)
    {
        int n = b1.Length / 4, same = 0;
        int Top(int[] b, float[] w, int i) { int k = 0; for (int j = 1; j < 4; j++) if (w[i * 4 + j] > w[i * 4 + k]) k = j; int x = b[i * 4 + k]; return x >= 0 && x < mainOf.Length ? mainOf[x] : -1; }
        for (int i = 0; i < n; i++) if (Top(b1, w1, i) == Top(b2, w2, i)) same++;
        return $"{same} ({100.0 * same / Math.Max(1, n):0}%)";
    }

    static string Errors(System.Numerics.Vector3[] got, System.Numerics.Vector3[] want, MiniNinjas.Mods.CharBone[] bones, float h)
    {
        var e = new List<(string N, float D)>();
        foreach (var name in MainBones)
        {
            int b = Array.FindIndex(bones, x => x.Name == name);
            if (b < 0 || float.IsNaN(want[b].X)) continue;
            e.Add((name, System.Numerics.Vector3.Distance(got[b], want[b]) / h * 100));
        }
        if (e.Count == 0) return "nothing to compare";
        var worst = e.OrderByDescending(x => x.D).Take(4);
        return $"mean {e.Average(x => x.D):0.0}% of its height, worst {string.Join(" ", worst.Select(x => $"{x.N} {x.D:0.0}%"))}";
    }

    static string Moved(float[] a, float[] b)
    {
        double sum = 0, far = 0; int n = a.Length / 3;
        for (int i = 0; i < n; i++) { var d = System.Numerics.Vector3.Distance(new(a[i * 3], a[i * 3 + 1], a[i * 3 + 2]), new(b[i * 3], b[i * 3 + 1], b[i * 3 + 2])); sum += d; far = Math.Max(far, d); }
        return $"mean {sum / Math.Max(1, n):0.00}, worst {far:0.00}";
    }

    static string Box(float[] p)
    {
        var lo = new System.Numerics.Vector3(float.MaxValue); var hi = new System.Numerics.Vector3(float.MinValue);
        for (int i = 0; i + 2 < p.Length; i += 3) { var v = new System.Numerics.Vector3(p[i], p[i + 1], p[i + 2]); lo = System.Numerics.Vector3.Min(lo, v); hi = System.Numerics.Vector3.Max(hi, v); }
        var s = hi - lo;
        return $"{s.X:0}x{s.Y:0}x{s.Z:0} from y {lo.Y:0}";
    }

    static void WriteObj(string path, float[] p, int[] idx, float[]? uv = null)
    {
        var sb = new System.Text.StringBuilder();
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        for (int i = 0; i + 2 < p.Length; i += 3) sb.Append("v ").Append(p[i].ToString("0.###", inv)).Append(' ').Append(p[i + 1].ToString("0.###", inv)).Append(' ').Append((-p[i + 2]).ToString("0.###", inv)).Append('\n');
        if (uv is not null) for (int i = 0; i + 1 < uv.Length; i += 2) sb.Append("vt ").Append(uv[i].ToString("0.#####", inv)).Append(' ').Append((1 - uv[i + 1]).ToString("0.#####", inv)).Append('\n');
        for (int t = 0; t + 2 < idx.Length; t += 3)
            if (uv is null) sb.Append("f ").Append(idx[t] + 1).Append(' ').Append(idx[t + 1] + 1).Append(' ').Append(idx[t + 2] + 1).Append('\n');
            else sb.Append("f ").Append($"{idx[t] + 1}/{idx[t] + 1} {idx[t + 1] + 1}/{idx[t + 1] + 1} {idx[t + 2] + 1}/{idx[t + 2] + 1}").Append('\n');
        File.WriteAllText(path, sb.ToString());
    }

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
        // --check-sounds <game dir> <out.txt> [<folder> <name>...]: every sound of the game unpacked; the named ones written as .wav
        if (args.Length >= 3 && args[0] == "--check-sounds")
        {
            var levels = MiniNinjas.Studio.IO.GameModels.Levels(args[1], Path.Combine(Api.AppDir, "game assets"));
            var said = MiniNinjas.Studio.IO.GameSounds.Check(args[1], levels);
            if (args.Length > 4)
                foreach (var s in MiniNinjas.Studio.IO.GameSounds.Read(args[1], levels).Where(s => args.Skip(4).Contains(s.Name)))
                    foreach (var (key, data) in s.By) MiniNinjas.Studio.IO.GameSounds.WriteWav(Path.Combine(args[3], s.Title + key + ".wav"), data);
            File.WriteAllLines(args[2], said);
            return;
        }
        // --unmirror-test <game dir> <assets dir> <out dir>: the non-mirrored cut, as Mod Studio shows it, exports it and ships it (checks)
        if (args.Length >= 4 && args[0] == "--unmirror-test")
        {
            var said = new List<string>();
            try { UnmirrorTest(args[1], args[2], args[3], said); }
            catch (Exception e) { said.Add("FAILED: " + e); }
            Directory.CreateDirectory(args[3]);
            File.WriteAllLines(Path.Combine(args[3], "unmirror_test.log"), said);
            return;
        }
        // --body-test <game dir> <assets dir> <out dir>: Hiro's body out as FBX and back in as his body (HiroBody), patched into C01 (checks)
        if (args.Length >= 4 && args[0] == "--body-test")
        {
            var said = new List<string>();
            try { BodyTest(args[1], args[2], args[3], said); }
            catch (Exception e) { said.Add("FAILED: " + e); }
            Directory.CreateDirectory(args[3]);
            File.WriteAllLines(Path.Combine(args[3], "body_test.log"), said);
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
