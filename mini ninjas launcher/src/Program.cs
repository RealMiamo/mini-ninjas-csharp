using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;

namespace MiniNinjas.Mods;

/// <summary>
/// Headless harness for the mod pipeline. Everything the rewrite claims about speed is measured
/// here, against real level archives, before any of it is wired to a window.
/// </summary>
public static class Program
{
    static string Fmt(long bytes) => $"{bytes / 1048576.0:n1} MB";

    public static int Main(string[] args)
    {
        if (args.Length == 0) { Usage(); return 1; }
        return args[0] switch
        {
            "verify"        => Verify(args.ElementAtOrDefault(1)),
            "bench-zip"     => BenchZip(args.ElementAtOrDefault(1)),
            "bench-compose" => BenchCompose(),
            "tex"           => TexCmd(args.ElementAtOrDefault(1), args.ElementAtOrDefault(2), args.ElementAtOrDefault(3)),
            "dxt"           => Dxt(args.ElementAtOrDefault(1)),
            "prm"           => PrmStages(args.ElementAtOrDefault(1)),
            "chunks"        => Chunks(args.ElementAtOrDefault(1)),
            "split"         => Split(args.ElementAtOrDefault(1)),
            "meshpatch"     => MeshPatch(args.ElementAtOrDefault(1), args.ElementAtOrDefault(2)),
            "apply"         => Apply(args.ElementAtOrDefault(1), args.ElementAtOrDefault(2), args.ElementAtOrDefault(3)),
            "scan"          => Scan(args.ElementAtOrDefault(1)),
            "mods"          => Mods(args.ElementAtOrDefault(1), args.ElementAtOrDefault(2)),
            _               => Usage(),
        };
    }

    static int Usage()
    {
        Console.WriteLine("""
            mnmods — Mini Ninjas mod pipeline (headless)

            This tool has NO WINDOW. The launcher with the interface is
            "Mini Ninjas Magic Mod Launcher.exe", in the folder above this one.

              verify <level.zip>         rewrite it unchanged and prove the output is identical
              bench-zip <level.zip>      time a one-entry replacement: DEFLATE vs STORED
              bench-compose              time composing/diffing many mods (the toggle cost)
              scan <gameDir>             list the level archives, custom ones marked
              mods <modsDir> <gameDir>   read every mod, compile it, show cold vs cached
            """);
        return 1;
    }

    /// <summary>
    /// Decode a PNG and DXT1-encode it at its native size, printing hashes of both stages.
    /// Native size on purpose: it takes the resampler out of the comparison, so the decoder and the
    /// block encoder can each be checked against the Python baker exactly.
    /// </summary>
    static int Dxt(string? png)
    {
        if (png is null || !File.Exists(png)) { Console.Error.WriteLine("need a .png"); return 1; }
        var img = Png.Decode(File.ReadAllBytes(png));
        var rgb = new byte[img.Width * img.Height * 3];     // RGB only: PIL's .load() has no alpha here
        for (int i = 0, o = 0; i < img.Pixels.Length; i += 4, o += 3)
        { rgb[o] = img.Pixels[i]; rgb[o + 1] = img.Pixels[i + 1]; rgb[o + 2] = img.Pixels[i + 2]; }
        var sw = Stopwatch.StartNew();
        var enc = Tex.EncodeDxt1(img);
        sw.Stop();
        Console.WriteLine($"SIZE\t{img.Width}\t{img.Height}");
        Console.WriteLine($"PIXELS\t{Convert.ToHexString(SHA256.HashData(rgb))}");
        Console.WriteLine($"DXT1\t{Convert.ToHexString(SHA256.HashData(enc))}\t{enc.Length}\t{sw.ElapsedMilliseconds}ms");
        return 0;
    }

    /// <summary>
    /// Hash every stage of the mesh path so it can be diffed against the Python baker.
    /// Each stage is printed separately: if one diverges, that is the one to look at, rather than
    /// discovering at the end that the final buffer differs for an unknown reason.
    /// </summary>
    static int PrmStages(string? objPath)
    {
        if (objPath is null || !File.Exists(objPath)) { Console.Error.WriteLine("need an .obj"); return 1; }
        var (verts, tris) = Prm.LoadObj(File.ReadAllText(objPath));
        Console.WriteLine($"OBJ\t{verts.Count}\t{tris.Count / 3}");

        var fl = new MemoryStream();
        foreach (var v in verts)
        {
            foreach (var f in new[] { v.P.X, v.P.Y, v.P.Z, v.T.U, v.T.V })
                fl.Write(BitConverter.GetBytes((float)f));   // float32, to match the baker's struct.pack("<5f")
        }
        Console.WriteLine($"VERTS\t{H(fl.ToArray())}");
        var ib = new MemoryStream();
        foreach (int t in tris) ib.Write(BitConverter.GetBytes(t));
        Console.WriteLine($"TRIS\t{H(ib.ToArray())}");

        var (dv, dt) = Prm.Decimate(verts, tris, 4000);
        Console.WriteLine($"DECIMATE\t{dv.Count}\t{dt.Count / 3}");

        var pos = verts.Select(v => v.P).ToList();
        var nm = new MemoryStream();
        foreach (var (x, y, z) in Prm.ComputeVertexNormals(pos, tris))
            foreach (var d in new[] { x, y, z }) nm.Write(BitConverter.GetBytes(d));
        Console.WriteLine($"NORMALS\t{H(nm.ToArray())}");

        var packed = new MemoryStream();
        foreach (var n in Prm.ComputeVertexNormals(pos, tris)) packed.Write(Prm.PackNormalD3DColor(n));
        Console.WriteLine($"PACKNORM\t{H(packed.ToArray())}");

        // a deterministic stand-in for the real template vertex
        var tpl40 = new byte[40]; for (int i = 0; i < 40; i++) tpl40[i] = (byte)(i * 7 + 3);
        var tpl52 = new byte[52]; for (int i = 0; i < 52; i++) tpl52[i] = (byte)(i * 5 + 11);
        var uvs = verts.Select(v => v.T).ToList();
        var chunked = verts.Select(v => Prm.FlatToChunk(v.P)).ToList();
        Console.WriteLine($"TOCHUNK\t{H(Bytes(chunked))}");
        Console.WriteLine($"V40\t{H(Prm.BuildV40(chunked, uvs, tpl40, tris))}");
        Console.WriteLine($"V52\t{H(Prm.BuildV52(pos, uvs, tpl52, 3, tris))}");
        Console.WriteLine($"INDEX\t{H(Prm.BuildIndex(tris, 0x1234))}");
        return 0;

        static string H(byte[] b) => Convert.ToHexString(SHA256.HashData(b));
        static byte[] Bytes(List<(double, double, double)> v)
        {
            var ms = new MemoryStream();
            foreach (var (a, b, c) in v)
                foreach (var f in new[] { a, b, c }) ms.Write(BitConverter.GetBytes((float)f));
            return ms.ToArray();
        }
    }

    /// <summary>Locate every known mesh target in a level's PRM, for diffing against Python.</summary>
    static int Chunks(string? levelZip)
    {
        if (levelZip is null || !File.Exists(levelZip)) { Console.Error.WriteLine("need a level .zip"); return 1; }
        using var z = ZipFile.OpenRead(levelZip);
        var e = z.Entries.FirstOrDefault(x => x.FullName.EndsWith(".prm", StringComparison.OrdinalIgnoreCase));
        if (e is null) { Console.Error.WriteLine("no .prm in that zip"); return 1; }
        byte[] prm;
        using (var st = e.Open()) using (var ms = new MemoryStream()) { st.CopyTo(ms); prm = ms.ToArray(); }
        var sw = Stopwatch.StartNew();
        var c = ChunkFinder.Locate(prm);
        sw.Stop();
        if (c.Problem is not null) Console.Error.WriteLine("PROBLEM: " + c.Problem);
        static string P(ChunkPair? p) => p is null ? "-" : p.Value.Vertex + "/" + p.Value.Index;
        Console.WriteLine("blade	" + P(c.Blade));
        Console.WriteLine("sheath_vertex	" + (c.SheathVertex?.ToString() ?? "-"));
        Console.WriteLine("pack	" + P(c.Pack));
        Console.WriteLine("cover_vertex	" + (c.CoverVertex?.ToString() ?? "-"));
        Console.WriteLine("glow	" + P(c.Glow));
        Console.WriteLine("hammer	" + (c.Hammer is null ? "-" : P(c.Hammer.Value.Head) + " hide=" + string.Join(",", c.Hammer.Value.Hide)));
        Console.WriteLine("flute	" + P(c.Flute));
        Console.WriteLine("kunoichi_spear	" + (c.KunoichiSpear is null ? "-" : P(c.KunoichiSpear.Value.Blade) + " handle=" + P(c.KunoichiSpear.Value.Handle)));
        Console.WriteLine("shun_bow	" + (c.ShunBow is null ? "-" : P(c.ShunBow.Value.Main) + " piece2=" + P(c.ShunBow.Value.Piece2)));
        Console.Error.WriteLine("(" + sw.ElapsedMilliseconds + " ms, " + prm.Length + " B prm)");
        return 0;
    }

    /// <summary>Split Hiro's sword onto its own material+texture and hash the result.</summary>
    static int Split(string? levelZip)
    {
        if (levelZip is null || !File.Exists(levelZip)) { Console.Error.WriteLine("need a level .zip"); return 1; }
        using var z = ZipFile.OpenRead(levelZip);
        byte[] Get(string ext)
        {
            var e = z.Entries.First(x => x.FullName.EndsWith(ext, StringComparison.OrdinalIgnoreCase));
            using var s = e.Open(); using var ms = new MemoryStream(); s.CopyTo(ms); return ms.ToArray();
        }
        var prm = Get(".prm"); var mat = Get(".mat"); var tex = Get(".TEX");
        var (srcMat, rows) = MaterialSplit.FindSwordMaterial(prm);
        if (srcMat is null) { Console.WriteLine("sword_material	-"); return 0; }
        Console.WriteLine("sword_material	" + srcMat.Value);
        Console.WriteLine("parts	" + string.Join(",", rows.Select(r => r.DescId + ":" + r.VertexChunk + ":" + r.VertexCount)));
        Console.WriteLine("src_txid	" + MaterialSplit.MatDiffuseTxid(mat, srcMat.Value));
        var (p2, m2, t2, newMat, newTxid) = MaterialSplit.SplitGroup(
            prm, mat, tex, srcMat.Value, rows,
            "Weapons/Sword_Hiro_01_WPN_LN", "Weapons/Sword_Hiro_01_WPN_LN");
        Console.WriteLine("new_material	" + newMat);
        Console.WriteLine("new_txid	" + newTxid);
        Console.WriteLine("PRM	" + Convert.ToHexString(SHA256.HashData(p2)));
        Console.WriteLine("MAT	" + Convert.ToHexString(SHA256.HashData(m2)));
        Console.WriteLine("TEX	" + Convert.ToHexString(SHA256.HashData(t2)));
        var t3 = MaterialSplit.ForceOpaqueDxt1(t2, "Weapons/Sword_Hiro_01_WPN_LN");
        Console.WriteLine("TEX_OPAQUE	" + Convert.ToHexString(SHA256.HashData(t3)));
        return 0;
    }

    /// <summary>Patch one level's sword geometry with an OBJ and hash the PRM, for diffing.</summary>
    static int MeshPatch(string? levelZip, string? objPath)
    {
        if (levelZip is null || !File.Exists(levelZip)) { Console.Error.WriteLine("need a level .zip"); return 1; }
        if (objPath is null || !File.Exists(objPath)) { Console.Error.WriteLine("need an .obj"); return 1; }
        using var z = ZipFile.OpenRead(levelZip);
        var pe = z.Entries.First(x => x.FullName.EndsWith(".prm", StringComparison.OrdinalIgnoreCase));
        byte[] prm;
        using (var s = pe.Open()) using (var ms = new MemoryStream()) { s.CopyTo(ms); prm = ms.ToArray(); }

        var (v, t) = Prm.LoadObj(File.ReadAllText(objPath));
        (v, t) = Prm.Decimate(v, t, ModCompiler.MaxTris);
        Console.WriteLine("geo	" + v.Count + "	" + t.Count / 3);

        var c = ChunkFinder.Locate(prm);
        if (c.Blade is null || c.SheathVertex is null) { Console.WriteLine("no sword here"); return 0; }
        var targets = new List<(int, int)> { (c.Blade.Value.Vertex, c.Blade.Value.Index) };
        if (c.Glow is not null) targets.Add((c.Glow.Value.Vertex, c.Glow.Value.Index));
        Console.WriteLine("targets	" + string.Join(",", targets.Select(x => x.Item1 + "/" + x.Item2)));
        Console.WriteLine("hide	" + c.SheathVertex.Value);
        var outp = Prm.PatchPrm(prm, v, t, targets, [c.SheathVertex.Value]);
        Console.WriteLine("size	" + outp.Length);
        Console.WriteLine("PRM	" + Convert.ToHexString(SHA256.HashData(outp)));
        return 0;
    }

    /// <summary>
    /// Run the real delivery headlessly: compile the enabled mods, mirror the game, write the
    /// archives. Reports the FULL exception for each failure, with its path — an aggregated
    /// "Access to the path is denied" with no path in it is unactionable.
    /// </summary>
    static int Apply(string? modsDir, string? gameDir, string? targetDir)
    {
        if (modsDir is null || !Directory.Exists(modsDir)) { Console.Error.WriteLine("need the mods folder"); return 1; }
        if (gameDir is null || !Directory.Exists(gameDir)) { Console.Error.WriteLine("need the game folder"); return 1; }
        targetDir ??= Path.Combine(Directory.GetCurrentDirectory(), "ModdedGame");

        var inv = ArchiveInventory.Scan(gameDir);
        var cache = new CompileCache(Path.Combine(Directory.GetCurrentDirectory(), "cache", "compiled"), new ModCompiler());
        var compiled = new List<ModOverrides>();
        foreach (var mp in Directory.GetFiles(modsDir, "*.zip").OrderBy(x => x))
        {
            using var pkg = ModPackage.Open(mp);
            try { compiled.Add(cache.Get(pkg, inv)); Console.WriteLine("compiled " + pkg.Id); }
            catch (Exception ex) { Console.WriteLine("FAILED  " + pkg.Id + ": " + ex.Message); }
        }
        var composed = Composer.Compose(compiled);
        Console.WriteLine($"composed {composed.Items.Count} override(s), {composed.Conflicts.Count} conflict(s)");

        var statePath = Path.Combine(Directory.GetCurrentDirectory(), "cache", "applied.json");
        var state = DeliveryState.Load(statePath);
        SoundSwap.Recover(targetDir, state, Console.WriteLine);
        var (copied, invalidated) = GameMirror.Sync(gameDir, targetDir, state);
        Console.WriteLine($"mirror: {copied} file(s) copied, {invalidated} re-queued for patching");
        var del = new FileDeliverer(gameDir, targetDir);
        var plan = del.Plan(composed, state);
        Console.WriteLine($"plan: {plan.Rewrite.Count} to write, {plan.Restore.Count} to restore");
        try
        {
            del.Apply(composed, state, Console.WriteLine);
            state.Save(statePath);
            foreach (var n in SoundSwap.Apply(gameDir, targetDir, composed, state, () => state.Save(statePath), Console.WriteLine))
                Console.WriteLine("note: " + n);
            state.Save(statePath);
            Console.WriteLine("applied cleanly");
        }
        catch (AggregateException agg)
        {
            Console.WriteLine($"{agg.InnerExceptions.Count} failure(s):");
            foreach (var ex in agg.InnerExceptions.Take(8))
                Console.WriteLine("  " + ex.GetType().Name + ": " + ex.Message);
            return 1;
        }
        catch (Exception ex) { Console.WriteLine("FAILED: " + ex); return 1; }
        return 0;
    }

    // ── the TEX container, and a real reskin ────────────────────────────────────────────────
    static int TexCmd(string? texPath, string? nameSub, string? pngPath)
    {
        if (texPath is null || !File.Exists(texPath)) { Console.Error.WriteLine("need a .TEX"); return 1; }
        var bytes = File.ReadAllBytes(texPath);
        var sw = Stopwatch.StartNew();
        var entries = Tex.Parse(bytes);
        sw.Stop();
        Console.WriteLine($"{Path.GetFileName(texPath)} — {Fmt(bytes.Length)}, {entries.Count} entries in {sw.ElapsedMilliseconds} ms");
        // machine-readable, so the Python parser's output can be diffed against it
        foreach (var e in entries)
            Console.WriteLine($"ENTRY\t{e.Name}\t{e.Width}\t{e.Height}\t{e.Format}\t{e.PixelStart}\t{e.PixelBytes}");

        if (nameSub is null || pngPath is null) return 0;
        if (!File.Exists(pngPath)) { Console.Error.WriteLine($"no such png: {pngPath}"); return 1; }

        var img = Png.Decode(File.ReadAllBytes(pngPath));
        Console.WriteLine($"\npng {Path.GetFileName(pngPath)} — {img.Width}x{img.Height}");

        // ⚠ the same reskin is compiled into every level's TEX, so each mip is encoded once and
        // reused. The Python baker calls this out as the dominant bake cost.
        var cache = new Dictionary<(int, int), byte[]>();
        byte[] Mip(int w, int h)
        {
            if (cache.TryGetValue((w, h), out var c)) return c;
            return cache[(w, h)] = Tex.EncodeDxt1(img.Resize(w, h));
        }

        sw.Restart();
        var (patched, mips, skipped) = Tex.PatchDxt1(bytes, nameSub, img, Mip);
        sw.Stop();
        Console.WriteLine($"patched \"{nameSub}\": {mips} mip(s) in {sw.ElapsedMilliseconds} ms " +
                          $"({cache.Count} distinct mip size(s) encoded)");
        foreach (var s in skipped) Console.WriteLine($"  left alone (mask/second entry): {s}");

        int diff = 0;
        for (int i = 0; i < patched.Length; i++) if (patched[i] != bytes[i]) diff++;
        Console.WriteLine($"  size unchanged: {patched.Length == bytes.Length}, {Fmt(diff)} of bytes differ");

        // re-parsing the patched blob must still find the same records: a splice that shifted
        // anything would corrupt every entry after it
        var after = Tex.Parse(patched);
        bool same = after.Count == entries.Count &&
                    after.Zip(entries).All(p => p.First == p.Second);
        Console.WriteLine($"  {(same ? "PASS" : "FAIL")}  the patched blob re-parses to identical records");
        return same ? 0 : 1;
    }

    // ── what the game currently has, custom levels included ─────────────────────────────────
    static int Scan(string? gameDir)
    {
        if (gameDir is null || !Directory.Exists(gameDir)) { Console.Error.WriteLine("need the game folder"); return 1; }
        var sw = Stopwatch.StartNew();
        var inv = ArchiveInventory.Scan(gameDir);
        sw.Stop();
        var custom = inv.CustomLevels.ToList();
        Console.WriteLine($"{gameDir}");
        Console.WriteLine($"  {inv.Archives.Count} archive(s), fingerprint {inv.Fingerprint}, scanned in {sw.ElapsedMilliseconds} ms");
        Console.WriteLine($"  {custom.Count} custom level(s):");
        foreach (var c in custom) Console.WriteLine($"     {c}");
        Console.WriteLine("""

              The fingerprint is part of every compile-cache key, so installing or rebuilding a
              custom level re-resolves the mods that touch it instead of leaving them stale.
            """);
        return 0;
    }

    // ── real mods through the real pipeline ──────────────────────────────────────────────────
    static int Mods(string? modsDir, string? gameDir)
    {
        if (modsDir is null || !Directory.Exists(modsDir)) { Console.Error.WriteLine("need the mods folder"); return 1; }
        if (gameDir is null || !Directory.Exists(gameDir)) { Console.Error.WriteLine("need the game folder"); return 1; }

        var inv = ArchiveInventory.Scan(gameDir);
        var cacheDir = Path.Combine(Path.GetTempPath(), "mnmods-cache");
        var cache = new CompileCache(cacheDir, new ModCompiler());
        Console.WriteLine($"inventory {inv.Archives.Count} archives (fp {inv.Fingerprint}), cache {cacheDir}\n");

        var zips = Directory.GetFiles(modsDir, "*.zip").OrderBy(x => x).ToList();
        int ok = 0, notPorted = 0;
        var keys = new List<string>();

        foreach (var p in zips)
        {
            using var mod = ModPackage.Open(p);
            keys.Add(cache.KeyOf(mod, inv));
            Console.WriteLine($"{mod.Id}  [{mod.Kind}]  {mod.ContentHash}");
            if (mod.Manifest?.changes is { } c)
                Console.WriteLine($"   manifest: {c.textures?.Count ?? 0} texture(s), {c.meshes?.Count ?? 0} mesh(es), " +
                                  $"{c.levels?.Count ?? 0} level record(s), console={(c.console_script is null ? "no" : "yes")}");
            try
            {
                var sw = Stopwatch.StartNew();
                var cold = cache.Get(mod, inv, s => Console.WriteLine(s));
                sw.Stop();
                var sw2 = Stopwatch.StartNew();
                var warm = cache.Get(mod, inv);
                sw2.Stop();
                Console.WriteLine($"   compile {sw.ElapsedMilliseconds} ms -> cached read {sw2.Elapsed.TotalMilliseconds:n2} ms" +
                                  $"   ({warm.Items.Count} override(s), {warm.Archives.Count()} archive(s))");
                ok++;
            }
            catch (NotPortedException ex) { Console.WriteLine($"   NOT PORTED: {ex.Message}"); notPorted++; }
            Console.WriteLine();
        }

        Console.WriteLine($"{ok} compiled, {notPorted} still need the Python baker, {cache.Prune(keys)} stale cache file(s) pruned");
        return 0;
    }

    // ── correctness first: a writer that is fast and wrong is worthless ──────────────────────
    static int Verify(string? path)
    {
        if (path is null || !File.Exists(path)) { Console.Error.WriteLine("need a level .zip"); return 1; }
        string tmp = Path.Combine(Path.GetTempPath(), "mnv_" + Guid.NewGuid().ToString("N") + ".zip");
        int fails = 0;
        void Check(string what, bool ok, string? detail = null)
        {
            Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {what}{(detail is null ? "" : "   " + detail)}");
            if (!ok) fails++;
        }
        try
        {
            var before = Zip.Read(path);
            Console.WriteLine($"source: {Path.GetFileName(path)} — {before.Count} entries, {Fmt(new FileInfo(path).Length)}");

            var sw = Stopwatch.StartNew();
            Zip.Rewrite(path, tmp, new Dictionary<string, Ovr>());
            sw.Stop();
            var after = Zip.Read(tmp);
            Console.WriteLine($"rewrote unchanged in {sw.ElapsedMilliseconds} ms → {Fmt(new FileInfo(tmp).Length)}");

            Check("entry count survives", before.Count == after.Count, $"{before.Count} → {after.Count}");
            Check("names and order survive",
                  before.Select(e => e.Name).SequenceEqual(after.Select(e => e.Name)));
            Check("method/crc/sizes survive",
                  before.Zip(after).All(p => p.First.Method == p.Second.Method
                                          && p.First.Crc == p.Second.Crc
                                          && p.First.CompressedSize == p.Second.CompressedSize
                                          && p.First.UncompressedSize == p.Second.UncompressedSize));

            // the compressed payloads must be byte-identical: that is what "raw copy" means
            using (var a = File.OpenRead(path))
            using (var b = File.OpenRead(tmp))
            {
                bool same = true; string? which = null;
                foreach (var (x, y) in before.Zip(after))
                {
                    if (x.RawLength != y.RawLength) { same = false; which = x.Name; break; }
                    var ba = new byte[x.RawLength]; a.Position = x.RawOffset; a.ReadExactly(ba);
                    var bb = new byte[y.RawLength]; b.Position = y.RawOffset; b.ReadExactly(bb);
                    if (!ba.AsSpan().SequenceEqual(bb)) { same = false; which = x.Name; break; }
                }
                Check("every entry's compressed bytes are identical", same, which is null ? null : "differs: " + which);
            }

            // and a standard reader must still be able to open and inflate it
            try
            {
                using var za = ZipFile.OpenRead(tmp);
                int n = 0; long got = 0;
                foreach (var e in za.Entries.Take(12))
                {
                    using var s = e.Open(); using var ms = new MemoryStream();
                    s.CopyTo(ms); got += ms.Length; n++;
                }
                Check("a standard zip reader can inflate it", n > 0, $"{n} entries, {Fmt(got)} out");
            }
            catch (Exception ex) { Check("a standard zip reader can inflate it", false, ex.Message); }

            // now a real replacement, read back through a standard reader
            var victim = before.OrderByDescending(e => e.UncompressedSize)
                               .FirstOrDefault(e => e.UncompressedSize is > 1024 and < 8_000_000);
            if (victim is not null)
            {
                var payload = new byte[victim.UncompressedSize];
                RandomNumberGenerator.Fill(payload.AsSpan(0, Math.Min(4096, payload.Length)));
                foreach (var st in new[] { Zip.Store.Deflate, Zip.Store.Stored })
                {
                    Zip.Rewrite(path, tmp, new Dictionary<string, Ovr> { [victim.Name] = new Ovr(payload, "verify") }, st);
                    using var za = ZipFile.OpenRead(tmp);
                    var e = za.GetEntry(victim.Name);
                    using var s = e!.Open(); using var ms = new MemoryStream();
                    s.CopyTo(ms);
                    Check($"replacement reads back ({st})", ms.ToArray().AsSpan().SequenceEqual(payload),
                          $"{Fmt(ms.Length)} of {Fmt(payload.Length)}");
                }
            }
        }
        finally { try { File.Delete(tmp); } catch { } }

        Console.WriteLine(fails == 0 ? "\n0 checks failed" : $"\n{fails} check(s) failed");
        return fails == 0 ? 0 : 1;
    }

    // ── the archive cost, which is the floor for any on-disk deliverer ───────────────────────
    static int BenchZip(string? path)
    {
        if (path is null || !File.Exists(path)) { Console.Error.WriteLine("need a level .zip"); return 1; }
        var entries = Zip.Read(path);
        var victim = entries.OrderByDescending(e => e.UncompressedSize)
                            .First(e => e.UncompressedSize > 1024);
        var payload = new byte[victim.UncompressedSize];
        RandomNumberGenerator.Fill(payload.AsSpan(0, Math.Min(65536, payload.Length)));
        string tmp = Path.Combine(Path.GetTempPath(), "mnb_" + Guid.NewGuid().ToString("N") + ".zip");
        Console.WriteLine($"{Path.GetFileName(path)} — {entries.Count} entries, {Fmt(new FileInfo(path).Length)}");
        Console.WriteLine($"replacing \"{victim.Name}\" ({Fmt(victim.UncompressedSize)} uncompressed)\n");
        try
        {
            foreach (var (label, st, rep) in new (string, Zip.Store, Dictionary<string, Ovr>)[]
            {
                ("raw copy, nothing replaced", Zip.Store.Deflate, new()),
                ("one entry, DEFLATE fastest", Zip.Store.Deflate, new() { [victim.Name] = new Ovr(payload, "bench") }),
                ("one entry, STORED",          Zip.Store.Stored,  new() { [victim.Name] = new Ovr(payload, "bench") }),
            })
            {
                Zip.Rewrite(path, tmp, rep, st);                      // warm the file cache
                var sw = Stopwatch.StartNew();
                Zip.Rewrite(path, tmp, rep, st);
                sw.Stop();
                Console.WriteLine($"  {label,-30} {sw.ElapsedMilliseconds,6} ms   out {Fmt(new FileInfo(tmp).Length)}");
            }
            Console.WriteLine("\n  × ~22 archives for a mod that touches a shared asset:");
            Console.WriteLine("    that product is the floor for writing files at all, and the reason");
            Console.WriteLine("    the in-memory deliverer is the only route to instant.");
        }
        finally { try { File.Delete(tmp); } catch { } }
        return 0;
    }

    // ── the toggle cost, which is what the rewrite is actually for ───────────────────────────
    static int BenchCompose()
    {
        const int archivesPerMod = 22, entriesPerArchive = 2;
        var rnd = new Random(7);

        ModOverrides Make(int i)
        {
            var items = new Dictionary<OverrideKey, Ovr>();
            for (int a = 0; a < archivesPerMod; a++)
                for (int e = 0; e < entriesPerArchive; e++)
                {
                    var bytes = new byte[64]; rnd.NextBytes(bytes);
                    items[new OverrideKey($"Scenes/Locations/C{a:00}/C{a:00}_Main.zip",
                                          $"asset_{e}.TEX")] = new Ovr(bytes, $"mod{i}");
                }
            return new ModOverrides { ModId = $"mod{i}", Items = items };
        }

        Console.WriteLine($"each mod: {archivesPerMod} archives × {entriesPerArchive} entries\n");
        Console.WriteLine($"  {"mods",5}  {"compose",9}  {"diff vs +1 mod",16}  {"archives to touch",18}");
        foreach (int n in new[] { 1, 2, 5, 10, 25, 50 })
        {
            var mods = Enumerable.Range(0, n).Select(Make).ToList();

            var sw = Stopwatch.StartNew();
            var composed = Composer.Compose(mods);
            sw.Stop();
            double composeMs = sw.Elapsed.TotalMilliseconds;

            // the real question: turn ONE more mod on when n are already enabled
            var state = new DeliveryState();
            var del = new FileDeliverer("pristine", "target");
            foreach (var a in composed.Items.Keys.Select(k => k.Archive).Distinct())
                state.ArchiveFingerprints[a] = composed.ArchiveFingerprint(a);

            var plusOne = Composer.Compose(mods.Append(Make(9000 + n)));
            sw.Restart();
            var plan = del.Plan(plusOne, state);
            sw.Stop();

            Console.WriteLine($"  {n,5}  {composeMs,7:n2} ms  {sw.Elapsed.TotalMilliseconds,13:n2} ms  {plan.Touches,18}");
        }
        Console.WriteLine("""

              Compose and diff stay flat in the hundreds of microseconds, and the archives to touch
              depend on the ONE mod being toggled, not on how many are already enabled. That is the
              property the Python launcher lacks: there, toggling one mod re-bakes every enabled mod.
            """);
        return 0;
    }
}
