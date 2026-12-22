using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace MiniNinjas.Mods;

/// <summary>
/// Gives a ninja's weapon, hat or backpack a picture of its OWN in a level (and Shun's bow a model of its own), so that
/// changing it changes nothing anybody else carries.
/// </summary>
/// <remarks>
/// ⚠ WHY. The game draws Hiro's sword, every samurai's sword, both spears, the bows and the arrows from ONE picture;
/// Futo's hammer from the samurai clubs' one; all seven hats from one. Painting it painted them all. The models are
/// each their own, all but one: Shun's bow IS the samurai archers' bow.
/// <para>
/// So before a mod's changes go in, the level is made to have: a copy of the picture, a copy of the material pointing
/// at it, the ninja's own meshes drawn with that. Who carries what is read out of the level's list of objects (.gms):
/// "Sword_Hiro_01" is his, "Sword_Samurai_01" is theirs.
/// </para>
/// <para>
/// ⚠ IT IS WORKED OUT FROM THE LEVEL, NOT KEPT IN THE MOD: a mod only says WHICH things it changes (<see cref="Ovr.Own"/>,
/// the things of all the mods together) and where in the new picture it paints (<see cref="Edit.In"/>). That is what
/// lets two mods change two ninjas' things in one level. Change what comes out, and <see cref="Version"/> must go up.
/// </para>
/// </remarks>
public sealed class OwnItems
{
    public const int Version = 3;     // 3: Suzume's own hat sign is not tinted black (CopyMaterial's white)

    /// <param name="Slot">What a mod calls it (<see cref="ModCompiler.SlotTex"/>).</param>
    /// <param name="Picture">The picture the game draws it with: only the meshes that use this one are it.</param>
    /// <param name="Of">The objects it is: one of that name, or a part of one.</param>
    sealed record Item(string Slot, string Picture, string[] Of);

    // ⚠ the bow first and nothing moved about: the order is the order they are added to a level in, and a bit of Ovr.Own
    static readonly Item[] Items =
    [
        new("ShunBow",             "Weapons/Bow_Ninja_01_WPN_LN",          ["Bow_Sniper_01"]),
        new("ShunBow2",            "Weapons/Sword_Ninja_01_WPN_LN",        ["Bow_Sniper_01"]),
        new("Sword",               "Weapons/Sword_Ninja_01_WPN_LN",        ["Sword_Hiro_01"]),
        new("Holster",             "Weapons/Sword_Ninja_01_WPN_LN",        ["SwordSheath_Hiro_01"]),
        new("KunoichiSpear",       "Weapons/Sword_Ninja_01_WPN_LN",        ["Spear_Kunoichi_01"]),
        new("KunoichiSpearHandle", "Weapons/Bow_Ninja_01_WPN_LN",          ["Spear_Kunoichi_01"]),
        new("Hammer",              "Weapons/Club_Samurai_Large_01_WPN_LN", ["Hammer_Futo_01"]),
        new("Hammer2",             "Weapons/Club_Samurai_Large_02_WPN",    ["Hammer_Futo_01"]),
        new("Blowpipe",            "Weapons/Blowpipe_Ninja_01_WPN",        ["Blowpipe_Ninja_01"]),
        // (Hiro is "Ninja_01" in some levels and "Hero_01" in others)
        new("Hat",                 "Characters/Ninja/Hat_01",              ["Hat_Hiro_01", "Ninja_01", "Hero_01"]),
        new("HatSign",             "Characters/Ninja/Hat_Sign_01",         ["Suzume_01"]),
        new("Pack",                "Characters/Ninja/Hiro_Scroll_01",      ["Ninja_01", "Hero_01", "Snor_LOD1"]),
    ];

    const string Bow = "Bow_Sniper_01";
    /// <summary>For <see cref="Ovr.Own"/>: Shun's bow as a model of its own.</summary>
    public const int BowModel = 1 << 30;

    /// <summary>For <see cref="Ovr.Own"/>: the thing this slot paints, or 0 when nobody but that ninja uses its picture.</summary>
    public static int Bit(string slot)
    {
        int i = Array.FindIndex(Items, x => x.Slot == slot);
        return i < 0 ? 0 : 1 << i;
    }

    static int BowBits => BowModel | Bit("ShunBow") | Bit("ShunBow2");

    /// <summary>
    /// For <see cref="Ovr.Own"/>: VANILLA ENHANCED's potions (<see cref="Potions"/>), each a model of its own (all the
    /// potions are one flask): the Flask of Strong Ginseng's with a yellow picture of its own, the others made into models of
    /// their own with their own pictures (<see cref="Potions.All"/>).
    /// </summary>
    public const int StrangeBrew = 1 << 22, Burp = 1 << 23, Fish = 1 << 24, ArrowShield = 1 << 25, Unstable = 1 << 26, FlamingOil = 1 << 27,
                     Ginseng = 1 << 28, Brew = 1 << 29,
                     EnhancedBits = StrangeBrew | Burp | Fish | ArrowShield | Unstable | FlamingOil | Ginseng | Brew;
    /// <summary>The built-in Flask of Speed's own model: a spare in the level, put on the flask in the hand by the overlay (<see cref="Potions.Look.Spare"/>).</summary>
    public const int FlaskSpeed = 1 << 21;
    public const int PotionBits = EnhancedBits | FlaskSpeed;
    /// <summary>The level's files a potion of its own changes: ⚠ all of them or none (<see cref="Zip.Rewrite"/>).</summary>
    public static readonly string[] PotionFiles = [".gms", ".prp", ".prm", ".mat", ".tex"];

    /// <summary>What an <see cref="Ovr"/> with these bits puts in its fingerprint: the version of what comes out of them.</summary>
    public static int VersionOf(int own) => (own & PotionBits) != 0 ? Version + 1000 * Potions.Version : Version;

    /// <summary>A picture that now belongs to one thing: what an <see cref="Edit.In"/> calls it, and the picture as a .TEX keeps it.</summary>
    public sealed record Picture(string Key, string Slot, byte[] Entry);

    readonly Dictionary<string, byte[]> _files = new(StringComparer.OrdinalIgnoreCase);
    readonly List<Picture> _pictures = [];
    readonly Dictionary<string, int> _at = [];
    readonly Dictionary<int, int> _copy = [];
    readonly List<(int Bit, int Mesh)> _potions = [];
    byte[]? _prp;
    bool _gmsMoved;
    Func<byte[], byte[]>? _tex;

    public IReadOnlyList<Picture> Pictures => _pictures;
    /// <summary>The level's files that change, by their ending.</summary>
    public IEnumerable<string> Changed => _tex is null ? _files.Keys : _files.Keys.Append(".tex");
    /// <summary>Where in the new .TEX the picture of that key is.</summary>
    public int At(string key) => _at.TryGetValue(key, out var at) ? at : throw new InvalidDataException($"this level has no \"{key}\" of its own");
    /// <summary>Shun's own copy of one of the bow's chunks, or null when there is none.</summary>
    public int? Copy(int chunk) => _copy.TryGetValue(chunk, out var c) ? c : null;

    /// <summary>The level's file with the changes in it: <paramref name="stock"/> itself when there are none in that one.</summary>
    public byte[] File(string ending, byte[] stock) =>
        ending.Equals(".tex", StringComparison.OrdinalIgnoreCase) ? _tex?.Invoke(stock) ?? stock : _files.GetValueOrDefault(ending) ?? stock;

    /// <summary>
    /// The things <paramref name="which"/> names, on their own in this level. Null when the level has none of them.
    /// </summary>
    /// <param name="file">The level's own file by its ending (".prm").</param>
    public static OwnItems? Build(Func<string, byte[]?> file, int which)
    {
        if (which == 0) return null;
        if (file(".gms") is not { } gmsFile || file(".buf") is not { } buf || file(".prm") is not { } prm || file(".mat") is not { } mat || file(".tex") is not { } tex) return null;
        var own = new OwnItems();
        var (gms, slack) = Inflate(gmsFile);
        var things = Thing.All(gms, buf);
        var p = new Meshes(prm);

        if ((which & BowBits) != 0)
        {
            try { own.ShareOut(things, gms, p, file); }
            catch (Exception e) when (e is InvalidDataException or NotSupportedException or IndexOutOfRangeException or ArgumentException)
            { own._copy.Clear(); own._files.Clear(); own._prp = null; own._gmsMoved = false; p.Forget(); which &= ~BowBits; }
            // (a bow that is still the samurai's as well stays as it is)
            if (own._copy.Count == 0) which &= ~BowBits;
        }
        if ((which & PotionBits) != 0)
        {
            // (a level whose potions are not as this knows them keeps them as they are, and the rest goes in all the same)
            var mark = p.Mark();
            try { own.PotionModels(things, gms, p, mat, tex, file, which); }
            catch (Exception e) when (e is InvalidDataException or NotSupportedException or IndexOutOfRangeException or ArgumentException or KeyNotFoundException)
            { own._potions.Clear(); p.Back(mark); which &= ~PotionBits; }
        }
        own.PaintOut(things, p, mat, tex, which);
        if (p.Dirty) own._files[".prm"] = p.Write();
        if (own._gmsMoved) own._files[".gms"] = Deflate(gms, slack);
        if (own._prp is not null) own._files[".prp"] = own._prp;
        return own._files.Count == 0 ? null : own;
    }

    // ── the pictures ────────────────────────────────────────────────────────────────────────
    void PaintOut(List<Thing> things, Meshes p, byte[] mat, byte[] tex, int which)
    {
        // ⚠ the list of pictures by number is at the end of the .TEX, and it says where each one is
        int list = I(tex, 0), slots = (I(tex, 4) - list) / 4;
        if (list <= 0 || slots <= 0 || (long)list + slots * 4L > tex.Length) return;
        int start(uint id) => id > 0 && id < slots && I(tex, list + (int)id * 4) is var s && s > 0 && s + 64 < list && U(tex, s + 12) == id ? s : -1;
        string name(uint id) => start(id) is var s && s >= 0 ? MaterialSplit.CStr(tex, s + 36) : "";

        var taken = MaterialSplit.MatUsedTxids(mat).ToHashSet();
        for (int i = 0; i < slots; i++) if (I(tex, list + i * 4) != 0) taken.Add((uint)i);
        uint lastId = taken.Where(i => i < slots).DefaultIfEmpty(0u).Max();
        // (past the last one, as long as there is any room there: a mod's level can have its own picture as the very last)
        uint Free()
        {
            uint id = lastId + 1 < slots ? ++lastId : (uint)slots - 1;
            while (id > 0 && !taken.Add(id)) id--;
            return id > 0 ? id : throw new InvalidDataException("the level has no room for another picture");
        }
        int table = MaterialSplit.MatTableOffset(mat), lastMat = -1;
        for (int i = 0; i < 2048 && table + i * 4 + 4 <= mat.Length; i++) if (U(mat, table + i * 4) != 0) lastMat = i;
        if (lastMat < 0) return;

        var texAdd = new List<byte>(); var texIds = new List<(uint Id, int At)>();
        var matAdd = new List<byte>(); var matAt = new List<int>();
        int matEnd = I(mat, 0);
        var diffuse = new Dictionary<int, uint>();
        uint Diffuse(int m) => diffuse.TryGetValue(m, out var d) ? d : diffuse[m] = MaterialSplit.MatDiffuseTxid(mat, m) ?? 0;

        for (int k = 0; k < Items.Length; k++)
        {
            var it = Items[k];
            if ((which & 1 << k) == 0) continue;
            var groups = things.Where(t => it.Of.Contains(t.Name) || it.Of.Contains(t.Parent))
                               .Select(t => t.Parent == Bow || t.Name == Bow ? _copy.GetValueOrDefault(t.Model, t.Model) : t.Model)
                               .Where(p.IsGroup).ToHashSet();
            var newIds = new Dictionary<uint, uint>(); var newMats = new Dictionary<int, int>(); var copies = new Dictionary<int, int>();
            foreach (var g in groups.Order())
                for (int j = 0; j < p.Count(g); j++)
                {
                    int mesh = p.Mesh(g, j);
                    if (!p.IsMesh(mesh)) continue;
                    int m = p.Material(mesh);
                    uint id = Diffuse(m);
                    if (copies.ContainsValue(mesh) || newMats.ContainsValue(m) || name(id) != it.Picture) continue;

                    if (!newIds.TryGetValue(id, out var newId))
                    {
                        newIds[id] = newId = Free();
                        int s = start(id), size = I(tex, s);
                        var e = tex[s..(s + size)];
                        W(e, 12, newId);
                        // ⚠ the pixels start right after the name's 0: the new name is exactly as long as the old one
                        int len = MaterialSplit.CStr(e, 36).Length;
                        var called = $"Own/{it.Slot}_{newIds.Count - 1}";
                        Encoding.Latin1.GetBytes((called.Length > len ? called[..len] : called.PadRight(len, '_'))).CopyTo(e, 36);
                        var key = $"{it.Slot}/{newIds.Count - 1}";
                        _pictures.Add(new(key, it.Slot, e));
                        _at[key] = list + texAdd.Count;
                        texIds.Add((newId, list + texAdd.Count));
                        texAdd.AddRange(e);
                        while (texAdd.Count % 16 != 0) texAdd.Add(0);
                    }
                    if (!newMats.TryGetValue(m, out var newMat))
                    {
                        // ⚠ the list of materials has no holes: the engine stops at the first empty one
                        newMats[m] = newMat = lastMat + 1 + matAt.Count;
                        if (newMat >= 2048) throw new InvalidDataException("the level has no room for another material");
                        matAt.Add(CopyMaterial(mat, m, id, newId, matEnd, matAdd, white: it.Slot == "HatSign"));
                    }
                    // a mesh another ninja shows as well (Hiro's hat as a boat is also Shun's) is copied, and Hiro shows the copy
                    if (p.GroupsOf(mesh).Any(o => !groups.Contains(o)))
                    {
                        if (!copies.TryGetValue(mesh, out var c)) copies[mesh] = c = p.Add(p.Data(mesh), mesh);
                        p.SetMesh(g, j, c, groups);
                        mesh = c;
                    }
                    p.SetMaterial(mesh, newMat);
                }
        }

        // VANILLA ENHANCED's potions: each copy drawn with a material and a picture of its own (Potions)
        foreach (var (bit, mesh) in _potions)
        {
            int m = p.Material(mesh), s = start(Diffuse(m));
            if (s < 0) continue;
            uint id = Diffuse(m);
            var stock = tex[s..(s + I(tex, s))];
            Rgba img;
            var look = Potions.Of(bit);
            if (Potions.OwnPicture(look)) img = Potions.Picture(look);
            else if (Potions.Decode(stock) is { } flask) img = Potions.Yellow(flask);
            else continue;
            uint newId = Free();
            texIds.Add((newId, list + texAdd.Count));
            texAdd.AddRange(Potions.Entry(stock, newId, look.Called, img));
            while (texAdd.Count % 16 != 0) texAdd.Add(0);
            int newMat = lastMat + 1 + matAt.Count;
            if (newMat >= 2048) throw new InvalidDataException("the level has no room for another material");
            matAt.Add(CopyMaterial(mat, m, id, newId, matEnd, matAdd));
            p.SetMaterial(mesh, newMat);
        }
        if (matAt.Count == 0) return;

        _tex = stock =>
        {
            var o = Insert(stock, list, texAdd, [0, 1, 3]);
            foreach (var (id, at) in texIds) W(o, list + texAdd.Count + (int)id * 4, (uint)at);
            return o;
        };
        var m2 = Insert(mat, matEnd, matAdd, [0, 1, 3]);
        for (int i = 0; i < matAt.Count; i++) W(m2, MaterialSplit.MatTableOffset(m2) + (lastMat + 1 + i) * 4, (uint)matAt[i]);
        _files[".mat"] = m2;
    }

    /// <summary>The bytes put in at a place, and the header's pointers past it moved along.</summary>
    static byte[] Insert(byte[] b, int at, List<byte> add, int[] pointers)
    {
        var o = new byte[b.Length + add.Count];
        b.AsSpan(0, at).CopyTo(o);
        add.CopyTo(o, at);
        b.AsSpan(at).CopyTo(o.AsSpan(at + add.Count));
        foreach (int k in pointers) if (U(b, k * 4) is var v && v > 0x1000 && v >= at) W(o, k * 4, v + (uint)add.Count);
        return o;
    }

    /// <summary>A material, with another picture where <paramref name="id"/> is. Returns where it is to be found.</summary>
    /// <param name="white">
    /// The copy's picture is drawn in its own colors: a <c>v4DiffuseColor</c> it is multiplied by is made white (1, 1, 1, 1).
    /// ⚠ SUZUME'S HAT SIGN IS BLACK BY ITS MATERIAL, NOT ITS PICTURE: her sign's pieces are drawn with
    /// "Characters/Ninja/HatSign_Black", the everybody's sign material with v4DiffuseColor (0, 0, 0, 1), and the same picture
    /// as the others' "HatSign_01" (whose color is the shared (1, 1, 1, 1)). So any banner a skin painted for her came out
    /// all black (the author 12-21: "suzumes hat sign still displays all black when i use a custom skin with a custom banner").
    /// </param>
    static int CopyMaterial(byte[] mat, int index, uint id, uint newId, int end, List<byte> into, bool white = false)
    {
        var src = MaterialSplit.MatMaterial(mat, index) ?? throw new InvalidDataException($"material {index} is not resolvable");
        void Put(params uint[] w) { var b = new byte[4]; foreach (var x in w) { W(b, 0, x); into.AddRange(b); } }
        uint text = MaterialSplit.Fourcc("TEXT"), txid = MaterialSplit.Fourcc("TXID");
        uint colo = MaterialSplit.Fourcc("COLO"), nameTag = MaterialSplit.Fourcc("NAME"), valu = MaterialSplit.Fourcc("VALU");

        // every picture of it that is that one (the sword's is also its glow's, the bow's also where it shines)
        var block = mat[src.Block..(src.Block + src.Count * 12)];
        for (int k = 0; k < src.Count; k++)
        {
            if (U(block, k * 12) != text) continue;
            int v = I(block, k * 12 + 4), n = (int)(U(block, k * 12 + 8) & 0xffff);
            if (v <= 0 || (long)v + n * 12 > mat.Length) continue;
            var sub = mat[v..(v + n * 12)];
            bool hit = false;
            for (int j = 0; j < n; j++)
                if (U(sub, j * 12) == txid && U(sub, j * 12 + 4) == id) { W(sub, j * 12 + 4, newId); hit = true; }
            if (!hit) continue;
            W(block, k * 12 + 4, (uint)(end + into.Count));
            into.AddRange(sub);
        }
        // the color it is multiplied by, white: a list {NAME v4DiffuseColor, ENAB, VALU -> 4 floats} of its own, and the 4
        for (int k = 0; white && k < src.Count; k++)
        {
            if (U(block, k * 12) != colo) continue;
            int v = I(block, k * 12 + 4), n = (int)(U(block, k * 12 + 8) & 0xffff);
            if (v <= 0 || (long)v + n * 12 > mat.Length) continue;
            var sub = mat[v..(v + n * 12)];
            int value = -1;
            bool diffuse = false;
            for (int j = 0; j < n; j++)
            {
                uint tag = U(sub, j * 12);
                if (tag == nameTag && I(sub, j * 12 + 4) is var s && s > 0 && s < mat.Length && MaterialSplit.CStr(mat, s) == "v4DiffuseColor") diffuse = true;
                else if (tag == valu && (U(sub, j * 12 + 8) & 0xffff) == 4) value = j;
            }
            if (!diffuse || value < 0) continue;
            W(sub, value * 12 + 4, (uint)(end + into.Count));
            Put(0x3f800000, 0x3f800000, 0x3f800000, 0x3f800000);
            W(block, k * 12 + 4, (uint)(end + into.Count));
            into.AddRange(sub);
        }
        uint blockAt = (uint)(end + into.Count);
        into.AddRange(block);
        // ⚠ INST POINTS AT A LIST, ITS NAME AND THEN ITS BIND, SIDE BY SIDE. Pointed at the old one's name, as this
        // once did, it is the old one's BIND that the game finds after it: every picture stayed the game's own.
        uint list = (uint)(end + into.Count);
        Put(U(mat, src.NameBind), U(mat, src.NameBind + 4), U(mat, src.NameBind + 8));
        Put(MaterialSplit.Fourcc("BIND"), blockAt, U(mat, src.BindRec + 8));
        uint inst = (uint)(end + into.Count);
        Put(MaterialSplit.Fourcc("INST"), list, U(mat, src.Inst + 8));
        int at = end + into.Count;
        var tail = mat[src.Trailer..(src.Trailer + 36)];
        W(tail, 0x1c, inst);
        into.AddRange(tail);
        return at;
    }

    // ── Shun's bow ──────────────────────────────────────────────────────────────────────────
    /// <summary>
    /// Is Shun's bow a model nobody else carries in this level, so it can be changed as it is? Null: he has no bow in it
    /// (or the level's files cannot say).
    /// </summary>
    public static bool? BowHisAlone(Func<string, byte[]?> file)
    {
        if (file(".gms") is not { } gmsFile || file(".buf") is not { } buf || file(".prm") is not { } prm) return null;
        var things = Thing.All(Inflate(gmsFile).Body, buf);
        var p = new Meshes(prm);
        var his = things.Where(t => (t.Name == Bow || t.Parent == Bow) && p.IsGroup(t.Model)).Select(t => t.Model).Distinct().ToList();
        if (his.Count == 0) return null;
        return !his.Any(model => things.Any(t => t.Model == model && t.Name != Bow && t.Parent != Bow));
    }

    /// <summary>A copy of the model that Shun's bow and the samurai's bows all are, for Shun's alone.</summary>
    void ShareOut(List<Thing> things, byte[] gms, Meshes p, Func<string, byte[]?> file)
    {
        var his = things.Where(t => (t.Name == Bow || t.Parent == Bow) && p.IsGroup(t.Model)).ToList();
        if (his.Count == 0 || file(".prp") is null) return;
        foreach (var model in his.Select(t => t.Model).Distinct().Order())
        {
            if (!things.Any(t => t.Model == model && t.Name != Bow && t.Parent != Bow)) continue;
            foreach (var (from, to) in p.CopyGroup(model)) _copy[from] = to;
        }
        his.RemoveAll(t => !_copy.ContainsKey(t.Model));
        Retarget([.. his.Select(t => (t, _copy[t.Model]))], gms, file);
    }

    /// <summary>
    /// Objects shown as other models. ⚠ Which model an object is stands in two files, and both must say the new one;
    /// nothing is written until every one of them is found in both.
    /// </summary>
    void Retarget(List<(Thing T, int Now)> moves, byte[] gms, Func<string, byte[]?> file)
    {
        if (moves.Count == 0) return;
        var prp = _prp ?? (file(".prp") is { } stock ? (byte[])stock.Clone() : throw new InvalidDataException("the level has no .prp"));
        var props = PrpFile.Parse(prp);
        var first = Objects(props.Ins);
        var at = new int[moves.Count];
        for (int k = 0; k < moves.Count; k++)
        {
            var t = moves[k].T;
            int i = first[t.Number] + 1;
            for (int depth = 0; ; i++)
            {
                var op = props.Ins[i].Op;
                if (op is PrpOp.BeginObject or PrpOp.BeginNamedObject) depth++;
                else if (op == PrpOp.EndObject && depth-- == 0) throw new InvalidDataException("an object that does not say which model it is");
                else if (op == PrpOp.Int32 && depth == 0 && (int)props.Ins[i].Num == t.Model) break;
            }
            at[k] = props.Ins[i].At;
        }
        for (int k = 0; k < moves.Count; k++)
        {
            W(gms, moves[k].T.At + 0x0c, (uint)moves[k].Now);
            W(prp, at[k], (uint)moves[k].Now);
        }
        _prp = prp;
        _gmsMoved = true;
    }

    // ── VANILLA ENHANCED's potions ──────────────────────────────────────────────────────────
    /// <summary>
    /// The potions' flasks each a copy of the model of their own (made the potion's own model, when it has one); their
    /// pictures go in with the rest (<see cref="PaintOut"/>).
    /// </summary>
    void PotionModels(List<Thing> things, byte[] gms, Meshes p, byte[] mat, byte[] tex, Func<string, byte[]?> file, int which)
    {
        var moves = new List<(Thing, int)>();
        foreach (var look in Potions.All)
        {
            int bit = look.Bit;
            string of = look.Of;
            if ((which & bit) == 0) continue;
            var mine = things.Where(t => t.Parent == of && p.IsGroup(t.Model)).ToList();
            // (a spare: one copy of the first of them, and nothing moved onto it)
            foreach (var model in look.Spare ? mine.Select(t => t.Model).Order().Take(1) : mine.Select(t => t.Model).Distinct().Order())
            {
                if (p.Count(model) != 1 || !p.IsMesh(p.Mesh(model, 0))) throw new NotSupportedException("a potion that is not one piece");
                // (a picture this cannot paint, and the potion stays as it is)
                if (!PaintablePicture(mat, tex, p.Material(p.Mesh(model, 0)))) throw new NotSupportedException("a potion drawn with a picture of another kind");
                var to = p.CopyGroup(model);
                int g = to[model], mesh = p.Mesh(g, 0);
                if (look.Model is not null) Reshape(p, g, mesh, look);
                _potions.Add((bit, mesh));
                if (!look.Spare) moves.AddRange(mine.Where(t => t.Model == model).Select(t => (t, g)));
            }
        }
        Retarget(moves, gms, file);
    }

    /// <summary>Is a material's picture a DXT1 one of the .TEX (the flask's is)?</summary>
    static bool PaintablePicture(byte[] mat, byte[] tex, int material)
    {
        int list = I(tex, 0), slots = (I(tex, 4) - list) / 4;
        if (list <= 0 || slots <= 0 || (long)list + slots * 4L > tex.Length) return false;
        if (MaterialSplit.MatDiffuseTxid(mat, material) is not { } id || id == 0 || id >= slots) return false;
        int s = I(tex, list + (int)id * 4);
        return s > 0 && s + 64 < list && U(tex, s + 12) == id && Potions.Decode(tex.AsSpan(s, I(tex, s))) is not null;
    }

    /// <summary>A potion's copy of the flask made its own model: its points, its triangles, the box round it.</summary>
    static void Reshape(Meshes p, int group, int mesh, Potions.Look look)
    {
        int rec = I(p.Data(mesh), 40), side = I(p.Data(rec), 0);
        var s = (byte[])p.Data(side).Clone();
        int n = I(s, 0), vc = I(s, 4), ic = I(s, 12);
        var flask = p.Data(vc); var index = p.Data(ic);
        if (n <= 0 || flask.Length != n * 40 || index.Length < 4) throw new NotSupportedException("a flask that is not the model it was");
        var (points, tris, lo, hi) = Potions.Model(look, flask);
        int count = points.Length / 40;
        if (count > 65535 || tris.Count > 65535) throw new NotSupportedException("too big a model");
        p.Set(vc, points);
        p.Set(ic, Prm.BuildIndex(tris, BinaryPrimitives.ReadUInt16LittleEndian(index)));
        // (how many points, twice: as the model import writes them)
        W(s, 0, (uint)count); W(s, 8, (uint)count);
        p.Set(side, s);
        var g = (byte[])p.Data(group).Clone();
        float[] box = [lo.X, lo.Y, lo.Z, hi.X, hi.Y, hi.Z];
        // a spare is known by its box: each number a whole one and Potions.SpareTag, round the model all the same
        if (look.Spare)
            for (int k = 0; k < 6; k++) box[k] = MathF.Floor(box[k]) + (k < 3 ? -1 : 1) + Potions.SpareTag;
        for (int k = 0; k < 6; k++) BinaryPrimitives.WriteSingleLittleEndian(g.AsSpan(32 + k * 4), box[k]);
        p.Set(group, g);
    }

    /// <summary>Where each object's properties start, by its number: 0 is the level, the rest are the .gms's in the same order.</summary>
    static List<int> Objects(List<PrpIns> ins)
    {
        var outp = new List<int>();
        static bool Begin(PrpOp o) => o is PrpOp.BeginObject or PrpOp.BeginNamedObject;
        int End(int i)
        {
            for (int depth = 0; i < ins.Count; i++)
                if (Begin(ins[i].Op)) depth++;
                else if (ins[i].Op == PrpOp.EndObject && depth-- == 0) return i;
            throw new InvalidDataException("an object that does not end");
        }
        int Number(int i) => ins[i].Op is PrpOp.Container or PrpOp.NamedContainer ? (int)ins[i].Num : throw new InvalidDataException("not a list of objects");
        int One(int i)
        {
            int start = i;
            if (!Begin(ins[i].Op)) throw new InvalidDataException("not an object");
            i = End(i + 1) + 1;
            int controllers = Number(i++);
            for (int c = 0; c < controllers; c++) i = End(i + 2) + 1;
            outp.Add(start);
            int inside = Number(i++);
            for (int c = 0; c < inside; c++) i = One(i);
            return i;
        }
        One(0);
        return outp;
    }

    // ── the level's files ───────────────────────────────────────────────────────────────────
    static uint U(ReadOnlySpan<byte> b, int o) => BinaryPrimitives.ReadUInt32LittleEndian(b[o..]);
    static int I(ReadOnlySpan<byte> b, int o) => BinaryPrimitives.ReadInt32LittleEndian(b[o..]);
    static void W(Span<byte> b, int o, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(b[o..], v);

    static (byte[] Body, int Slack) Inflate(byte[] raw)
    {
        int slack = I(raw, 4) - (raw.Length - 9);
        if (raw[8] != 0) return (raw[9..], slack);
        using var ds = new DeflateStream(new MemoryStream(raw, 9, raw.Length - 9), CompressionMode.Decompress);
        using var ms = new MemoryStream(Math.Max(I(raw, 0), 16));
        ds.CopyTo(ms);
        return (ms.ToArray(), slack);
    }

    static byte[] Deflate(byte[] body, int slack)
    {
        using var ms = new MemoryStream();
        ms.Write(new byte[9]);
        using (var ds = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true)) ds.Write(body);
        var o = ms.ToArray();
        W(o, 0, (uint)body.Length);
        W(o, 4, (uint)(o.Length - 9 + Math.Max(slack, 0)));
        return o;
    }

    /// <summary>One of the level's objects: its number in the list, its name, the name of what it is part of, its model.</summary>
    sealed record Thing(int Number, string Name, string Parent, int Model, int At)
    {
        public static List<Thing> All(byte[] gms, byte[] buf)
        {
            int table = I(gms, 0), n = I(gms, table);
            var names = new List<string> { "" };
            var path = new List<int> { 0 };
            var outp = new List<Thing>(n);
            for (int i = 1; i <= n; i++)
            {
                // the top bits say how many levels to come back up, the one under them whether it has parts of its own
                uint w = U(gms, table + 4 + (i - 1) * 8);
                int up = (int)(w >> 25), at = 4 * (int)(w & 0xffffff);
                if (up >= path.Count) throw new InvalidDataException("the level's list of objects does not add up");
                path.RemoveRange(path.Count - up, up);
                int parent = path[^1];
                if ((w & 1 << 24) != 0) path.Add(i);
                var name = U(gms, at) is var s && s < buf.Length ? MaterialSplit.CStr(buf, (int)s, 400) : "";
                names.Add(name[(name.LastIndexOf('!') + 1)..]);
                outp.Add(new(i, names[i], names[parent], I(gms, at + 0x0c), at));
            }
            return outp;
        }
    }

    /// <summary>A .prm's groups of meshes (a model is one), changed in place and added to.</summary>
    sealed class Meshes
    {
        readonly byte[] _b;
        readonly int _toc, _n;
        readonly SortedDictionary<int, byte[]> _new = [];
        readonly List<(byte[] Data, uint F, uint P)> _added = [];
        Dictionary<int, HashSet<int>>? _groups;

        public Meshes(byte[] prm)
        {
            _b = prm; _toc = I(prm, 0); _n = I(prm, 4);
            if (_toc < 16 || _n < 0 || (long)_toc + _n * 16L > prm.Length) throw new InvalidDataException("not a .prm");
        }

        public bool Dirty => _new.Count > 0 || _added.Count > 0;
        public void Forget() { _new.Clear(); _added.Clear(); _groups = null; }

        /// <summary>Where the changes are now, to go back to (<see cref="Back"/>).</summary>
        public (int Added, Dictionary<int, byte[]> Changed) Mark() => (_added.Count, new Dictionary<int, byte[]>(_new));
        public void Back((int Added, Dictionary<int, byte[]> Changed) mark)
        {
            _added.RemoveRange(mark.Added, _added.Count - mark.Added);
            _new.Clear();
            foreach (var (k, v) in mark.Changed) _new[k] = v;
        }

        /// <summary>A chunk's new bytes: as long as they like in one this added, ⚠ as long as they were in one of the level's.</summary>
        public void Set(int i, byte[] d)
        {
            if (i < _n && d.Length != Data(i).Length) throw new InvalidDataException("a chunk of the level cannot change its length");
            Put(i, d);
        }

        public byte[] Data(int i)
        {
            if (_new.TryGetValue(i, out var d)) return d;
            if (i >= _n && i < _n + _added.Count) return _added[i - _n].Data;
            if (i < 0 || i >= _n) return [];
            int o = I(_b, _toc + i * 16), z = I(_b, _toc + i * 16 + 4);
            return o < 0 || z <= 0 || (long)o + z > _b.Length ? [] : _b[o..(o + z)];
        }

        void Put(int i, byte[] d) { if (i >= _n) _added[i - _n] = _added[i - _n] with { Data = d }; else _new[i] = d; }

        /// <summary>A new chunk, the same kind as an old one.</summary>
        public int Add(byte[] data, int like)
        {
            var (f, p) = like >= _n ? (_added[like - _n].F, _added[like - _n].P) : (U(_b, _toc + like * 16 + 8), U(_b, _toc + like * 16 + 12));
            _added.Add(((byte[])data.Clone(), f, p));
            return _n + _added.Count - 1;
        }

        // (only what is looked at for every chunk: no copying)
        bool Sixty(int i) => i >= _n ? i < _n + _added.Count && _added[i - _n].Data.Length == 64
                                     : i > 0 && I(_b, _toc + i * 16 + 4) == 64 && I(_b, _toc + i * 16) is var o && o >= 0 && (long)o + 64 <= _b.Length;
        uint Head(int i) => i >= _n ? U(_added[i - _n].Data, 0) : U(_b, I(_b, _toc + i * 16));

        public bool IsGroup(int i) => Sixty(i) && Head(i) == 0x00070100 && Data(i) is var d && I(d, 20) is > 0 and < 4096 && Data(I(d, 24)).Length >= I(d, 20) * 4;
        public bool IsMesh(int i) => Sixty(i) && Head(i) >> 16 == 8;
        public int Count(int group) => I(Data(group), 20);
        public int Mesh(int group, int k) => I(Data(I(Data(group), 24)), k * 4);
        public int Material(int mesh) => (int)(U(Data(mesh), 16) >> 16);

        public void SetMaterial(int mesh, int material)
        {
            var d = (byte[])Data(mesh).Clone();
            W(d, 16, U(d, 16) & 0xffff | (uint)material << 16);
            Put(mesh, d);
        }

        /// <summary>The groups a mesh is in, as the level came.</summary>
        public HashSet<int> GroupsOf(int mesh)
        {
            if (_groups is null)
            {
                _groups = [];
                for (int g = 0; g < _n; g++)
                    if (IsGroup(g)) for (int k = 0; k < Count(g); k++) (_groups.TryGetValue(Mesh(g, k), out var s) ? s : _groups[Mesh(g, k)] = []).Add(g);
            }
            return _groups.GetValueOrDefault(mesh) ?? [];
        }

        /// <summary>Show another mesh as a group's k-th: in the group's list, or a copy of it when some other group goes by the same list.</summary>
        public void SetMesh(int group, int k, int mesh, HashSet<int> mine)
        {
            int list = I(Data(group), 24);
            bool others = false;
            for (int g = 0; g < _n && !others; g++) others = !mine.Contains(g) && IsGroup(g) && I(Data(g), 24) == list;
            if (others)
            {
                int copy = Add(Data(list), list);
                var d = (byte[])Data(group).Clone();
                W(d, 24, (uint)copy);
                Put(group, d);
                list = copy;
            }
            var l = (byte[])Data(list).Clone();
            W(l, k * 4, (uint)mesh);
            Put(list, l);
        }

        /// <summary>A copy of a group down to its points: old chunk -> new one. (What its bones are, both go by.)</summary>
        public Dictionary<int, int> CopyGroup(int group)
        {
            var all = new SortedSet<int> { group, I(Data(group), 24) };
            for (int k = 0; k < Count(group); k++)
            {
                int mesh = Mesh(group, k);
                if (!IsMesh(mesh)) throw new InvalidDataException("a model with something else in it");
                int rec = I(Data(mesh), 40), side = I(Data(rec), 0);
                var s = Data(side);
                all.UnionWith([mesh, rec, side, I(s, 4), I(s, 12)]);
            }
            if (all.Any(i => Data(i).Length == 0)) throw new InvalidDataException("a model with a piece missing");
            // (in the order they come in: a mesh's pieces are looked for close together)
            var to = all.ToDictionary(i => i, i => Add(Data(i), i));
            void Re(int from, int word) { var d = Data(to[from]); if (to.TryGetValue(I(d, word * 4), out var c)) W(d, word * 4, (uint)c); }
            Re(group, 6);
            for (int k = 0; k < Count(group); k++) Re(I(Data(group), 24), k);
            for (int k = 0; k < Count(group); k++)
            {
                int mesh = Mesh(group, k), rec = I(Data(mesh), 40), side = I(Data(rec), 0);
                Re(mesh, 10); Re(rec, 0); Re(side, 1); Re(side, 3);
            }
            return to;
        }

        public byte[] Write()
        {
            using var o = new MemoryStream(_b.Length + _added.Sum(a => a.Data.Length + 32) + (_added.Count > 0 ? (_n + _added.Count) * 16 : 0) + 64);
            o.Write(_b);
            foreach (var (i, d) in _new)        // (all as long as they were)
            {
                o.Position = I(_b, _toc + i * 16);
                o.Write(d);
            }
            if (_added.Count == 0) return o.ToArray();
            void Pad() { o.Position = o.Length; while (o.Length % 16 != 0) o.WriteByte(0); }
            var rows = new List<byte>(_b[_toc..(_toc + _n * 16)]);
            foreach (var (d, f, p) in _added)
            {
                Pad();
                var row = new byte[16];
                W(row, 0, (uint)o.Length); W(row, 4, (uint)d.Length); W(row, 8, f); W(row, 12, p);
                rows.AddRange(row);
                o.Write(d);
            }
            Pad();
            int toc = (int)o.Length;
            o.Write(rows.ToArray());
            var b = o.ToArray();
            // ⚠ where the list is stands in the header twice
            W(b, 0, (uint)toc); W(b, 4, (uint)(_n + _added.Count)); W(b, 8, (uint)toc);
            return b;
        }
    }
}
