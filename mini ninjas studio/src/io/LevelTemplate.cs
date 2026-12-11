using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace MiniNinjas.Studio.IO;

/// <summary>
/// The template every custom level is built from (<c>TES/test_level</c>), made from the PLAYER'S OWN
/// C02 by a fixed recipe -- so the studio and the launcher bake the same level on any machine.
/// </summary>
/// <remarks>
/// ⚠ WHY A RECIPE. The template was made once on the author's machine by the Python tools (mint from C02,
/// add_flat_platform, bake_platform, empty_custom_level, set_player_start, disable_squads) and the
/// copies that exist have since been patched by installed mods (epic_hiro textures, reskinned
/// backdrops, the pause-menu fix). Measured against stock C02 (2026-12-06) the template is:
/// <list type="bullet">
/// <item>PRM: every stock chunk untouched, chunk 0 (the header) rewritten, 44 small chunks appended
/// (7.8 KB: the platforms -- prim 14219 is the terrain slab);</item>
/// <item>GMS: 4,517 single bytes (control bit 0x400: the world switched off);</item>
/// <item>PRP: 47 bytes in 16 runs (spawn, platform, squads); OCT: the platform's collision;</item>
/// <item>MAT / TEX / everything else: stock. (Three of the appended descriptions named a mod's
/// materials 456-458; they are pointed at stock material 271 here.)</item>
/// </list>
/// The recipe (recipes/level_template.json, ~0.1 MB) holds only those edits -- none of the game's
/// data -- and the stock bytes they apply to are checked by hash first.
/// </remarks>
public static class LevelTemplate
{
    public const string Code = "TES", Stem = "test_level", FromCode = "C02", FromStem = "C02_LeavingHome_Main";
    public const int RecipeVersion = 1;

    /// <summary>The game's C02, untouched: its <c>.ORIG</c> backup when a mod was installed into it.</summary>
    public static string? StockC02(string gameDir)
    {
        var z = Path.Combine(gameDir, "Scenes", "Locations", FromCode, FromStem + ".zip");
        if (File.Exists(z + ".ORIG")) return z + ".ORIG";
        return File.Exists(z) ? z : null;
    }

    static JsonObject Recipe()
    {
        using var s = typeof(LevelTemplate).Assembly.GetManifestResourceStream("recipes/level_template.json")
                      ?? throw new FileNotFoundException("level_template.json is not built into this program");
        return (JsonObject)JsonNode.Parse(s)!;
    }

    static string Md5(byte[] b) => Convert.ToHexString(MD5.HashData(b)).ToLowerInvariant();

    /// <summary>
    /// The entries (0-based) the recipe switched off -- C02's own world, dead in every custom level
    /// (the bytes the recipe changes in the .gms are exactly their control words). Empty when the
    /// .gms is no longer laid out as the template's (a recipe byte not on a control word): then
    /// nothing is known to be free.
    /// </summary>
    internal static HashSet<int> SwitchedOff(byte[] gms)
    {
        int table = LE32.I(gms, 0), count = LE32.I(gms, table);
        var at = new Dictionary<int, int>(count * 4);
        for (int e = 0; e < count; e++)
        {
            int d = SceneGraph.DeclarationOffset(gms, e) + SceneGraph.ControlOff;
            for (int k = 0; k < 4; k++) at[d + k] = e;
        }
        var off = new HashSet<int>();
        foreach (var r in Recipe()["gms"]!.AsArray())
        {
            int o = (int)r![0]!, n = r[1]!.ToString().Length / 2;
            for (int k = 0; k < n; k++)
            {
                if (!at.TryGetValue(o + k, out var e)) return [];
                off.Add(e);
            }
        }
        return off;
    }

    /// <summary>A level zip read and renamed from C02 to TES, the way the launcher always minted it.</summary>
    static LevelFile Renamed(string c02Zip)
    {
        var lv = LevelFile.Read(c02Zip);
        var oldDir = Encoding.ASCII.GetBytes($"Locations/{FromCode}/");
        var newDir = Encoding.ASCII.GetBytes($"Locations/{Code}/");
        string oldEntry = $"Scenes/Locations/{FromCode}/{FromStem}", newEntry = $"Scenes/Locations/{Code}/{Stem}";
        foreach (var n in lv.Order.ToList())
        {
            var data = lv.Blobs[n];
            Replace(data, oldDir, newDir);
            var name = n.StartsWith(oldEntry, StringComparison.Ordinal) ? newEntry + n[oldEntry.Length..] : n;
            if (name != n) { lv.Blobs.Remove(n); lv.Blobs[name] = data; lv.Order[lv.Order.IndexOf(n)] = name; }
        }
        return lv;
    }

    static void Replace(byte[] data, byte[] a, byte[] b)
    {
        var span = data.AsSpan();
        int at = 0;
        while (at <= data.Length - a.Length)
        {
            int k = span[at..].IndexOf(a);
            if (k < 0) break;
            b.CopyTo(span[(at + k)..]);
            at += k + a.Length;
        }
    }

    // ── making the template ──────────────────────────────────────────────────────────────────

    /// <summary>
    /// The template in <paramref name="outDir"/> (<c>TES/test_level.zip</c>, its <c>.editor.json</c> and
    /// its sound banks), made from the game's stock C02 when it is missing or stale. Returns the zip.
    /// </summary>
    public static string Ensure(string outDir, string gameDir, Action<string>? progress = null)
    {
        var c02 = StockC02(gameDir) ?? throw new InvalidOperationException($"the game's C02 ({FromStem}.zip) is missing, so the level template cannot be made");
        var dir = Path.Combine(outDir, Code);
        var zip = Path.Combine(dir, Stem + ".zip");
        var fi = new FileInfo(c02);
        var stamp = $"v{RecipeVersion} {fi.Length} {fi.LastWriteTimeUtc.Ticks}";
        var stampFile = zip + ".stamp";
        if (File.Exists(zip) && File.Exists(zip + ".editor.json") && File.Exists(stampFile) && File.ReadAllText(stampFile) == stamp)
            return zip;
        progress?.Invoke("making the level template from C02");
        Directory.CreateDirectory(dir);
        var rec = Recipe();
        var lv = Make(c02, rec);
        lv.Write(zip);
        File.WriteAllText(zip + ".editor.json", rec["sidecar"]!.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        // the sound bank is C02's (a level finds it by its own stem)
        var c02Base = Path.Combine(gameDir, "Scenes", "Locations", FromCode, FromStem);
        foreach (var ext in new[] { ".WAV", ".WHD" })
        {
            var src = c02Base + ext;
            if (!File.Exists(src)) continue;
            var dst = Path.ChangeExtension(zip, ext);
            if (File.Exists(dst) && new FileInfo(dst).Length == new FileInfo(src).Length) continue;
            if (File.Exists(dst)) File.Delete(dst);
            File.Copy(src, dst);
        }
        File.WriteAllText(stampFile, stamp);
        return zip;
    }

    static LevelFile Make(string c02Zip, JsonObject rec)
    {
        var lv = Renamed(c02Zip);
        var chk = rec["check"]!.AsObject();
        string Bad(string what) => $"this game's C02 is not the version the level template is made from ({what} differs) -- custom levels cannot be built from it";

        // PRP: same length, a few runs
        var prp = lv.Get(".prp");
        if (Md5(prp) != chk["prp"]!.ToString()) throw new InvalidOperationException(Bad("its .prp"));
        ApplyRuns(prp, rec["prp"]!.AsArray());

        // GMS: the control bits, in the decompressed body
        var (gms, slack) = SceneGraph.GmsDecompress(lv.Get(".gms"));
        if (Md5(gms) != chk["gms"]!.ToString()) throw new InvalidOperationException(Bad("its .gms"));
        ApplyRuns(gms, rec["gms"]!.AsArray());
        lv.Set(".gms", SceneGraph.GmsCompress(gms, slack));

        // OCT: the platform's collision (a new length, then runs)
        var oct = lv.Get(".oct");
        if (Md5(oct) != chk["oct"]!.ToString()) throw new InvalidOperationException(Bad("its .oct"));
        var octNew = new byte[(int)rec["oct_len"]!];
        Array.Copy(oct, octNew, Math.Min(oct.Length, octNew.Length));
        ApplyRuns(octNew, rec["oct"]!.AsArray());
        lv.Set(".oct", octNew);

        // PRM: the stock chunks kept, the platforms appended
        var prm = lv.Get(".prm");
        if (Md5(prm) != chk["prm"]!.ToString()) throw new InvalidOperationException(Bad("its .prm"));
        lv.Set(".prm", AppendChunks(prm, rec["prm_chunks"]!.AsArray().Select(c => (Convert.FromBase64String(c!["data"]!.ToString()), (uint)c["f"]!, (uint)c["p"]!)).ToList()));
        return lv;
    }

    static void ApplyRuns(byte[] data, JsonArray runs)
    {
        foreach (var r in runs)
        {
            int off = (int)r![0]!;
            var bytes = Convert.FromHexString(r[1]!.ToString());
            bytes.CopyTo(data, off);
        }
    }

    /// <summary>Raw chunks appended after the data with a new TOC at the end (the layout <see cref="Prm.AppendPropChunks"/> writes).</summary>
    static byte[] AppendChunks(byte[] prm, List<(byte[] Data, uint F, uint P)> chunks)
    {
        var (toc, num) = Prm.Toc(prm);
        var outb = new List<byte>(prm.Length + 65536);
        outb.AddRange(prm);
        void Pad() { while (outb.Count % 16 != 0) outb.Add(0); }
        var entries = new List<(int Off, int Size, uint F, uint P)>();
        foreach (var (data, f, p) in chunks)
        {
            Pad();
            entries.Add((outb.Count, data.Length, f, p));
            outb.AddRange(data);
        }
        Pad();
        int newToc = outb.Count;
        outb.AddRange(prm.AsSpan(toc, num * 16).ToArray());
        foreach (var (o, sz, f, p) in entries)
        {
            var e = new byte[16];
            LE32.PutU(e, 0, (uint)o); LE32.PutU(e, 4, (uint)sz); LE32.PutU(e, 8, f); LE32.PutU(e, 12, p);
            outb.AddRange(e);
        }
        var res = outb.ToArray();
        LE32.PutU(res, 0, (uint)newToc);
        LE32.PutU(res, 4, (uint)(num + entries.Count));
        LE32.PutU(res, 8, (uint)newToc);
        return res;
    }

    // ── deriving the recipe (once, on the machine that has the hand-made template) ────────────

    static JsonArray Runs(byte[] a, byte[] b)
    {
        var outp = new JsonArray();
        int n = Math.Min(a.Length, b.Length), i = 0;
        while (i < n)
        {
            if (a[i] == b[i]) { i++; continue; }
            int j = i;
            while (j < n && a[j] != b[j]) j++;
            outp.Add(new JsonArray(i, Convert.ToHexString(b, i, j - i)));
            i = j;
        }
        if (b.Length > n) outp.Add(new JsonArray(n, Convert.ToHexString(b, n, b.Length - n)));
        return outp;
    }

    /// <summary>
    /// The recipe: stock C02 (<paramref name="c02Zip"/>) against the hand-made template
    /// (<paramref name="templateZip"/>, with its .editor.json). MAT/TEX/other entries are deliberately
    /// NOT taken (in every surviving copy they carry installed mods).
    /// </summary>
    public static JsonObject MakeRecipe(string c02Zip, string templateZip)
    {
        var stock = Renamed(c02Zip);
        var tmpl = LevelFile.Read(templateZip);
        var rec = new JsonObject { ["version"] = RecipeVersion, ["from"] = FromCode + "/" + FromStem };
        var chk = new JsonObject();

        var sp = stock.Get(".prp"); var tp = tmpl.Get(".prp");
        if (sp.Length != tp.Length) throw new InvalidOperationException("the template's .prp is not the stock length");
        chk["prp"] = Md5(sp); rec["prp"] = Runs(sp, tp);

        var sg = SceneGraph.GmsDecompress(stock.Get(".gms")).Body; var tg = SceneGraph.GmsDecompress(tmpl.Get(".gms")).Body;
        if (sg.Length != tg.Length) throw new InvalidOperationException("the template's .gms is not the stock length");
        chk["gms"] = Md5(sg); rec["gms"] = Runs(sg, tg);

        var so = stock.Get(".oct"); var to = tmpl.Get(".oct");
        chk["oct"] = Md5(so); rec["oct_len"] = to.Length; rec["oct"] = Runs(so, to);

        var sm = stock.Get(".prm"); var tm = tmpl.Get(".prm");
        chk["prm"] = Md5(sm);
        var (stoc, snum) = Prm.Toc(sm); var (ttoc, tnum) = Prm.Toc(tm);
        // every stock chunk must be untouched (chunk 0 is the header and is rewritten anyway)
        for (int i = 1; i < snum; i++)
        {
            int so2 = (int)LE32.U(sm, stoc + i * 16), ss = (int)LE32.U(sm, stoc + i * 16 + 4);
            int to2 = (int)LE32.U(tm, ttoc + i * 16), ts = (int)LE32.U(tm, ttoc + i * 16 + 4);
            if (ss != ts || !sm.AsSpan(so2, ss).SequenceEqual(tm.AsSpan(to2, ts)))
                throw new InvalidOperationException($"the template changes stock chunk {i}; the recipe only appends");
        }
        var chunks = new JsonArray();
        for (int i = snum; i < tnum; i++)
        {
            int o = (int)LE32.U(tm, ttoc + i * 16), s = (int)LE32.U(tm, ttoc + i * 16 + 4);
            uint f = LE32.U(tm, ttoc + i * 16 + 8), p = LE32.U(tm, ttoc + i * 16 + 12);
            var data = tm.AsSpan(o, s).ToArray();
            // a description naming a material stock C02 does not have (a mod's) -> a stock one
            if (s == 64 && (LE32.U(data, 0) >> 16) == Prm.DescMagicHi && (LE32.U(data, 16) >> 16) is var mi && mi >= 456)
                LE32.PutU(data, 16, (LE32.U(data, 16) & 0xFFFF) | (271u << 16));
            chunks.Add(new JsonObject { ["data"] = Convert.ToBase64String(data), ["f"] = f, ["p"] = p });
        }
        rec["prm_chunks"] = chunks;
        rec["check"] = chk;
        rec["sidecar"] = JsonNode.Parse(File.ReadAllText(templateZip + ".editor.json"));
        return rec;
    }

    /// <summary>For tests: what differs between two templates, entry by entry ("" when the edited parts match).</summary>
    public static string Compare(string a, string b)
    {
        var la = LevelFile.Read(a); var lb = LevelFile.Read(b);
        var outp = new List<string>();
        foreach (var ext in new[] { ".prp", ".oct" })
            if (Md5(la.Get(ext)) != Md5(lb.Get(ext))) outp.Add(ext + " differs");
        if (Md5(SceneGraph.GmsDecompress(la.Get(".gms")).Body) != Md5(SceneGraph.GmsDecompress(lb.Get(".gms")).Body)) outp.Add(".gms differs");
        var (pa, na) = Prm.Toc(la.Get(".prm")); var (pb, nb) = Prm.Toc(lb.Get(".prm"));
        if (na != nb) outp.Add($".prm chunk count {na} vs {nb}");
        else
        {
            var A = la.Get(".prm"); var B = lb.Get(".prm"); int diff = 0;
            for (int i = 1; i < na; i++)
            {
                int ao = (int)LE32.U(A, pa + i * 16), asz = (int)LE32.U(A, pa + i * 16 + 4), bo = (int)LE32.U(B, pb + i * 16), bsz = (int)LE32.U(B, pb + i * 16 + 4);
                if (asz != bsz || !A.AsSpan(ao, asz).SequenceEqual(B.AsSpan(bo, bsz))) diff++;
            }
            if (diff > 0) outp.Add($".prm {diff} chunk(s) differ");
        }
        return string.Join("; ", outp);
    }
}
