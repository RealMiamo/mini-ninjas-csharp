using System.IO.Compression;
using System.Numerics;
using System.Text.Json;
using MiniNinjas.Mods;
using MiniNinjas.Overlay.Tpf;
using MiniNinjas.Studio.IO;

namespace MiniNinjas.Launcher.Skins;

/// <summary>
/// The ninjas and their weapons, read out of the player's own game, standing the way the game stands them.
/// </summary>
/// <remarks>
/// The geometry is Mod Studio's (<see cref="SubjectsBuild"/>, compiled into the launcher): read once
/// from the level archives and kept in cache/ninjas. Standing: the first moment of each ninja's own idle
/// animation, on their own bones (<see cref="CharRig"/>, the studio's Animation tab), kept there too.
/// </remarks>
public sealed class NinjaModels
{
    sealed class Part
    {
        public string Slot = "";
        public Vector3[] Pos = [];
        public Vector2[] Uv = [];
        public int[] Idx = [];
    }

    readonly List<Part> _parts = [];
    readonly Dictionary<int, DrawMesh> _posed = [];

    /// <summary>The game's own picture for each slot.</summary>
    public readonly Dictionary<string, Rgba> Textures = [];

    /// <summary>What a Texmod pack calls each slot's picture (the hash of the bytes the game uploads).</summary>
    public readonly Dictionary<uint, string> SlotOfHash = [];

    const string Stamp = "ninjas-5", StandingName = "standing.bin";

    /// <summary>Read them (slow the first time: the game's levels are opened; quick afterwards).</summary>
    public static NinjaModels Load(string gamePath, string cacheDir, Action<string>? say = null)
    {
        Directory.CreateDirectory(cacheDir);
        var json = Path.Combine(cacheDir, SubjectsBuild.FileName);
        var stamp = Path.Combine(cacheDir, "made.txt");
        var hashes = Path.Combine(cacheDir, "textures.txt");
        if (!File.Exists(json) || !File.Exists(hashes) || !File.Exists(stamp) || File.ReadAllText(stamp) != Stamp)
        {
            say?.Invoke("Reading the ninjas from your game (only the first time)…");
            SubjectsBuild.Build(gamePath, cacheDir);
            File.WriteAllLines(hashes, HashSlots(gamePath).Select(kv => $"{kv.Key:x8}|{kv.Value}"));
            try { File.Delete(Path.Combine(cacheDir, StandingName)); Stand(gamePath, cacheDir); }
            catch (Exception e) { StandError = e.Message; }       // no animation to be had: arms out, but a picture
            File.WriteAllText(stamp, Stamp);
        }
        var m = new NinjaModels();
        m.Read(json);
        foreach (var line in File.ReadAllLines(hashes))
            if (line.Split('|') is [var h, var slot] && uint.TryParse(h, System.Globalization.NumberStyles.HexNumber, null, out var hash)) m.SlotOfHash[hash] = slot;
        m.Bind(Path.Combine(cacheDir, StandingName));
        return m;
    }

    // ── reading ─────────────────────────────────────────────────────────────────────────────
    void Read(string path)
    {
        using var doc = JsonDocument.Parse(PyStudio.JsonText(path));
        var root = doc.RootElement;
        foreach (var t in root.GetProperty("textures").EnumerateObject())
        {
            var uri = t.Value.GetString() ?? "";
            int comma = uri.IndexOf(',');
            if (comma > 0) try { Textures[t.Name] = Png.Decode(Convert.FromBase64String(uri[(comma + 1)..])); } catch { }
        }
        foreach (var e in root.GetProperty("model").GetProperty("parts").EnumerateArray())
        {
            static float F(JsonElement x) => x.ValueKind == JsonValueKind.Number ? (float)x.GetDouble() : float.NaN;
            var p = new Part { Slot = e.GetProperty("tex").GetString() ?? "" };
            p.Pos = [.. e.GetProperty("verts").EnumerateArray().Select(v => new Vector3(F(v[0]), F(v[1]), F(v[2])))];
            p.Uv = [.. e.GetProperty("uvs").EnumerateArray().Select(v => new Vector2(F(v[0]), F(v[1])))];
            var idx = new List<int>();
            foreach (var x in e.GetProperty("tris").EnumerateArray())
                if (x.ValueKind == JsonValueKind.Array) idx.AddRange(x.EnumerateArray().Select(y => y.GetInt32()));
                else idx.Add(x.GetInt32());
            p.Idx = idx.Any(i => i < 0 || i >= p.Pos.Length) ? [] : [.. idx];
            _parts.Add(p);
        }
    }

    /// <summary>Texmod's name for every slot's picture: the hash of its biggest mip as the game uploads it.</summary>
    static Dictionary<uint, string> HashSlots(string gamePath)
    {
        var outp = new Dictionary<uint, string>();
        var want = NinjaParts.Parts.SelectMany(p => p.Slots).Where(ModCompiler.SlotTex.ContainsKey)
                             .GroupBy(s => ModCompiler.SlotTex[s]).ToDictionary(g => g.Key, g => g.First());
        var done = new HashSet<string>();
        var dir = Path.Combine(gamePath, "Scenes", "Locations");
        foreach (var zip in Directory.EnumerateFiles(dir, "*.zip", SearchOption.AllDirectories).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            if (done.Count == want.Count) break;
            if (Path.GetFileName(zip).Contains("loader", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                using var z = ZipFile.OpenRead(File.Exists(zip + ".ORIG") ? zip + ".ORIG" : zip);
                var e = z.Entries.FirstOrDefault(x => x.FullName.EndsWith(".TEX", StringComparison.OrdinalIgnoreCase));
                if (e is null) continue;
                using var ms = new MemoryStream((int)e.Length);
                using (var s = e.Open()) s.CopyTo(ms);
                var data = ms.ToArray();
                foreach (var t in Tex.Parse(data))
                {
                    if (!want.TryGetValue(t.Name, out var slot) || !done.Add(t.Name)) continue;
                    int len = Math.Max(1, (t.Width + 3) / 4) * Math.Max(1, (t.Height + 3) / 4) * t.BytesPerBlock;
                    int at = t.PixelStart + 4;
                    if (at + len <= data.Length) outp[Crc32.TexmodHash(data.AsSpan(at, len))] = slot;
                }
            }
            catch { }
        }
        return outp;
    }

    // ── standing ────────────────────────────────────────────────────────────────────────────
    /// <summary>The ninjas: a studio target for their skeleton, their parts here, and whose animations they stand by.</summary>
    static readonly (string Target, int[] Parts, string Set)[] Bodies =
    [
        ("hiro", [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11], "Ninja"), ("futobody", [17], "Futo"), ("suzumebody", [18, 29], "Suzume"),
        ("torabody", [19, 22], "Tora"), ("kunoichibody", [20], "NinjaGirl"), ("shunbody", [21, 23], "Sniper"),
    ];

    /// <summary>Why the ninjas could not be made to stand, for the tests.</summary>
    internal static string StandError = "";

    /// <summary>Where every point of the ninjas is when they stand: kept, because it takes opening two levels to know.</summary>
    static void Stand(string gamePath, string cacheDir)
    {
        var levels = GameModels.Levels(gamePath, cacheDir);
        var home = levels["C02_LeavingHome_Main"];                      // every ninja has their idle there
        var anm = AnmFile.FromZip(home);
        var file = Path.Combine(cacheDir, StandingName);
        using (var w = new BinaryWriter(File.Create(file + ".part")))
            foreach (var (key, parts, set) in Bodies)
            {
                if (!anm.Collections.TryGetValue(set, out var clips)) continue;
                int Named(string end) => clips.FirstOrDefault(c => anm.Names[c].EndsWith(end, StringComparison.OrdinalIgnoreCase), -1);
                int idle = new[] { "/Stand#stand_idle", "#stand_idle", "#stand_tense" }.Select(Named).FirstOrDefault(c => c >= 0, -1);
                if (idle < 0) continue;
                var m = GameModels.Target(cacheDir, levels, PyStudio.Targets.First(t => t.Key == key) with { Parts = parts });
                if (m is null || m.Parts.Count != parts.Length || GameLevel.Open(home).RouteOf(m.Bones) is not { } route) continue;
                var rig = new CharRig(m.Bones, route);
                var clip = anm.Decode(idle);
                var skin = rig.Skin(rig.Pose(clip, 0, rig.OtherBody(clip)));
                for (int i = 0; i < parts.Length; i++)
                {
                    if (m.Parts[i].Bones is not { } b || m.Parts[i].Weights is not { } bw) continue;
                    var pos = CharRig.Move(m.Parts[i].Pos, b, bw, skin);
                    w.Write(parts[i]); w.Write(pos.Length / 3);
                    foreach (var f in pos) w.Write(f);
                }
            }
        GameLevel.Forget();                                              // (the levels it opened are big)
        File.Move(file + ".part", file, overwrite: true);
    }

    /// <summary>Every part as it stands, or as it was modelled when nobody knows.</summary>
    void Bind(string standing)
    {
        for (int i = 0; i < _parts.Count; i++) _posed[i] = Mesh(_parts[i], _parts[i].Pos);
        if (!File.Exists(standing)) return;
        try
        {
            using var r = new BinaryReader(new MemoryStream(File.ReadAllBytes(standing)));
            while (r.BaseStream.Position < r.BaseStream.Length)
            {
                int part = r.ReadInt32(), n = r.ReadInt32();
                var pos = new Vector3[n];
                for (int i = 0; i < n; i++) pos[i] = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                if (part < _parts.Count && n == _parts[part].Pos.Length) _posed[part] = Mesh(_parts[part], pos);
            }
        }
        catch (EndOfStreamException) { }
    }

    static DrawMesh Mesh(Part p, Vector3[] pos)
    {
        // ⚠ the game's world is left-handed: unmirrored, left and right come out swapped
        var d = new DrawMesh { Pos = [.. pos.Select(v => v with { Z = -v.Z })], Uv = p.Uv, Idx = [.. Flip(p.Idx)] };
        d.MakeNormals();
        return d;
    }

    static IEnumerable<int> Flip(int[] idx)
    {
        for (int i = 0; i + 2 < idx.Length; i += 3) { yield return idx[i]; yield return idx[i + 2]; yield return idx[i + 1]; }
    }

    // ── handing out ─────────────────────────────────────────────────────────────────────────

    /// <summary>The texture slot one of the model parts wears.</summary>
    public string SlotOf(int part) => part < _parts.Count ? _parts[part].Slot : "";

    /// <summary>One model part standing, wearing <paramref name="tex"/> (the game's own when null).</summary>
    /// <param name="sides">Its picture is a sheet with a side of it each (<see cref="Unmirror"/>): the part is cut down the middle as in the game.</param>
    public DrawMesh? Get(int part, Rgba? tex, bool sides = false)
    {
        if (!_posed.TryGetValue(part, out var m) || m.Idx.Length == 0) return null;
        var slot = _parts[part].Slot;
        if (sides)
        {
            m = Cut(part, m);
            tex ??= Textures.GetValueOrDefault(slot) is { } game ? SheetOf.GetValue(game, Unmirror.Sheet) : null;
        }
        var pic = tex ?? Textures.GetValueOrDefault(slot);
        // (Suzume's hat sign: see-through where it is clear, or black on a picture with no alpha, as in the game)
        bool cut = ModCompiler.CutOutSlots.Contains(slot);
        var shown = cut && pic is not null ? CutOf.GetValue(pic, p => p.CutOut()) : pic;
        // (the game's own sign is BLACK on Suzume, by its material; a skin's keeps its colors, as in the game: PyStudio.BlackOn.
        //  Only her body shows the sign here.)
        if (tex is null && shown is not null && PyStudio.BlackOn.ContainsKey(slot)) shown = BlackOf.GetValue(shown, p => p.Blacked());
        return new DrawMesh { Pos = m.Pos, Nrm = m.Nrm, Uv = m.Uv, Idx = m.Idx, Tex = shown, Cut = cut };
    }

    /// <summary>The game's pictures drawn black, made once each.</summary>
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Rgba, Rgba> BlackOf = new();

    /// <summary>The game's pictures as sheets, made once each.</summary>
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Rgba, Rgba> SheetOf = new();
    readonly Dictionary<int, (DrawMesh From, DrawMesh Cut)> _cut = [];

    /// <summary>A part cut down the middle, its right on the bottom of the sheet (their left is +x, as in the level).</summary>
    DrawMesh Cut(int part, DrawMesh m)
    {
        lock (_cut)
        {
            if (_cut.TryGetValue(part, out var had) && had.From == m) return had.Cut;
            var c = Unmirror.Split(m.Pos, m.Idx, Vector3.UnitX, Vector3.Zero);
            var d = new DrawMesh
            {
                Pos = [.. c.From.Select(i => m.Pos[i])], Idx = c.Tris,
                Nrm = m.Nrm.Length == m.Pos.Length ? [.. c.From.Select(i => m.Nrm[i])] : [],
                Uv = m.Uv.Length == m.Pos.Length ? [.. c.From.Select((i, k) => Unmirror.Place(m.Uv[i], c.Right[k]))] : m.Uv,
            };
            if (d.Nrm.Length == 0) d.MakeNormals();
            _cut[part] = (m, d);
            return d;
        }
    }

    /// <summary>The cut-out pictures, made once each.</summary>
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Rgba, Rgba> CutOf = new();

    /// <summary>
    /// Hiro's sword or holster where it hangs on his back while he stands. Both hang on the same place, so one move does for
    /// every sword and every holster there is: the one that takes his own sword there (it is kept lying by itself, part
    /// <see cref="Lying"/>, and as he carries it, part <see cref="Carried"/>: the same points in the same order).
    /// </summary>
    /// <param name="raw">Are its points the game's own (<see cref="WeaponSkins"/>)? Else they are Mod Studio's, as its parts and a mod's .obj are.</param>
    public DrawMesh? OnBack(DrawMesh m, bool raw)
    {
        if ((_back ??= ToBack()) is not { } move) return null;
        // Mod Studio lays the sword down: its x is the game's y, its y the game's z and its z the game's x, moved a little (Prm.FlatToChunk)
        Vector3 At(Vector3 p) { p.Z = -p.Z; if (raw) p = new(p.Y - 17.209685f, p.Z + 5.062502f, p.X - 10.140867f); p = Vector3.Transform(p, move); p.Z = -p.Z; return p; }
        var d = new DrawMesh { Pos = [.. m.Pos.Select(At)], Uv = m.Uv, Idx = m.Idx, Tex = m.Tex, Tint = m.Tint, Cut = m.Cut };
        d.MakeNormals();
        return d;
    }

    const int Carried = 5, Lying = 15;
    Matrix4x4? _back;

    Matrix4x4? ToBack()
    {
        if (_parts.Count <= Lying || !_posed.TryGetValue(Carried, out var worn) || _parts[Lying].Pos is not { Length: > 3 } flat || flat.Length != worn.Pos.Length) return null;
        // three points well apart say how it is turned and where it is
        int a = 0, b = Enumerable.Range(0, flat.Length).MaxBy(i => (flat[i] - flat[a]).LengthSquared());
        var along = Vector3.Normalize(flat[b] - flat[a]);
        int c = Enumerable.Range(0, flat.Length).MaxBy(i => Vector3.Cross(along, flat[i] - flat[a]).LengthSquared());
        static Matrix4x4 Frame(Vector3 o, Vector3 p, Vector3 q)
        {
            var x = Vector3.Normalize(p - o); var z = Vector3.Normalize(Vector3.Cross(x, q - o)); var y = Vector3.Cross(z, x);
            return new(x.X, x.Y, x.Z, 0, y.X, y.Y, y.Z, 0, z.X, z.Y, z.Z, 0, o.X, o.Y, o.Z, 1);
        }
        Vector3 W(int i) => worn.Pos[i] with { Z = -worn.Pos[i].Z };
        return Matrix4x4.Invert(Frame(flat[a], flat[b], flat[c]), out var inv) ? inv * Frame(W(a), W(b), W(c)) : null;
    }

    /// <summary>A mod's model (its .obj), which sits in the same space as the part it replaces.</summary>
    public static DrawMesh FromObj(string obj, Rgba? tex)
    {
        var (v, t) = MiniNinjas.Mods.Prm.LoadObj(obj);
        (v, t) = MiniNinjas.Mods.Prm.Decimate(v, t, ModCompiler.MaxTris);
        var d = new DrawMesh
        {
            Pos = [.. v.Select(x => new Vector3((float)x.P.X, (float)x.P.Y, -(float)x.P.Z))],
            Uv = [.. v.Select(x => new Vector2((float)x.T.U, 1 - (float)x.T.V))],      // an .obj's v runs up
            Idx = [.. Flip([.. t])], Tex = tex,
        };
        d.MakeNormals();
        return d;
    }

    /// <summary>A left and a right one (the claws) brought together, instead of as far apart as the hands.</summary>
    public static List<DrawMesh> Closer(List<DrawMesh> meshes)
    {
        var pts = meshes.SelectMany(m => m.Idx.Select(i => m.Pos[i])).ToArray();
        if (pts.Length == 0) return meshes;
        float mid = (pts.Min(p => p.X) + pts.Max(p => p.X)) / 2;
        var left = pts.Where(p => p.X < mid).ToArray(); var right = pts.Where(p => p.X >= mid).ToArray();
        if (left.Length == 0 || right.Length == 0) return meshes;
        float gap = right.Min(p => p.X) - left.Max(p => p.X), wide = Math.Max(left.Max(p => p.X) - left.Min(p => p.X), right.Max(p => p.X) - right.Min(p => p.X));
        float move = Math.Max(0, gap - wide * 0.5f) / 2;
        // and both at the same depth and height: one hand hangs in front of the other
        Vector3 Mid(Vector3[] a) => a.Aggregate(Vector3.Zero, (x, y) => x + y) / a.Length;
        var lm = Mid(left); var rm = Mid(right);
        var dl = new Vector3(move, (rm.Y - lm.Y) / 2, (rm.Z - lm.Z) / 2); var dr = new Vector3(-move, (lm.Y - rm.Y) / 2, (lm.Z - rm.Z) / 2);
        return [.. meshes.Select(m => new DrawMesh { Pos = [.. m.Pos.Select(p => p + (p.X < mid ? dl : dr))], Nrm = m.Nrm, Uv = m.Uv, Idx = m.Idx, Tex = m.Tex, Tint = m.Tint, Cut = m.Cut })];
    }

    /// <summary>
    /// A weapon laid out to be looked at: its longest side along x, its broad side facing us.
    /// The axes come from the game's own weapon, so every skin of it lies the same way.
    /// </summary>
    public static List<DrawMesh> LayOut(List<DrawMesh> meshes, List<DrawMesh> like)
    {
        var pts = like.SelectMany(m => m.Idx.Select(i => m.Pos[i])).Where(p => float.IsFinite(p.X + p.Y + p.Z)).ToArray();
        if (pts.Length < 3) return meshes;
        var mid = pts.Aggregate(Vector3.Zero, (a, b) => a + b) / pts.Length;
        var c = new double[3, 3];
        foreach (var p in pts)
        {
            var d = p - mid; float[] q = [d.X, d.Y, d.Z];
            for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) c[i, j] += q[i] * q[j];
        }
        Vector3 Top(double[,] m)
        {
            var v = new Vector3(0.6f, 0.7f, 0.5f);
            for (int k = 0; k < 64; k++)
            {
                v = new Vector3((float)(m[0, 0] * v.X + m[0, 1] * v.Y + m[0, 2] * v.Z), (float)(m[1, 0] * v.X + m[1, 1] * v.Y + m[1, 2] * v.Z), (float)(m[2, 0] * v.X + m[2, 1] * v.Y + m[2, 2] * v.Z));
                float l = v.Length(); if (l < 1e-20f) return Vector3.UnitX; v /= l;
            }
            return v;
        }
        var a1 = Top(c);
        double lam = 0; float[] e = [a1.X, a1.Y, a1.Z];
        for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) lam += e[i] * c[i, j] * e[j];
        for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) c[i, j] -= lam * e[i] * e[j];
        var a2 = Top(c); a2 = Vector3.Normalize(a2 - a1 * Vector3.Dot(a1, a2));
        if (a1.Y + 0.3f * a1.X < 0) a1 = -a1;
        if (a2.Y + 0.3f * a2.X < 0) a2 = -a2;
        var a3 = Vector3.Cross(a1, a2);
        return [.. meshes.Select(m =>
        {
            Vector3 T(Vector3 p) => new(Vector3.Dot(p, a1), Vector3.Dot(p, a2), Vector3.Dot(p, a3));
            return new DrawMesh { Pos = [.. m.Pos.Select(p => T(p - mid))], Nrm = [.. m.Nrm.Select(T)], Uv = m.Uv, Idx = m.Idx, Tex = m.Tex, Tint = m.Tint, Cut = m.Cut };
        })];
    }
}
