using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using MiniNinjas.Mods;

namespace MiniNinjas.Studio.IO;

/// <summary>
/// Breakable containers -- barrels, vases, cages -- and the loot they drop (breakables.py, ported).
/// </summary>
/// <remarks>
/// (the author 2026-11-30: "props didnt work i put down a few barrels … i also dont have the settings too
/// change whats innside the barrel like in the python version".)
/// A breakable is not a prop with a flag on it: it is a GROUP holding a whole mesh (with
/// ShotActivate) and a remains mesh (with an ItemChest: 44 Int32 slots, ZItemChest's item list), as
/// the shipped levels author it. Nothing of that can be created, so dropping one CLAIMS one of the
/// template level's own groups of that kind: moved to the drop point, the group and its whole mesh
/// switched on (and every container above it), the remains left off for ShotActivate, the loot
/// written into the chest, and its static collision box moved with it.
/// </remarks>
static class Breakables
{
    public const string Shot = "ShotActivate", Chest = "ItemChest";

    /// <summary>ZItemChest's fields in order (the prototype PDB): key, label, group.</summary>
    public static readonly (string Key, string Label, string Group)[] Items =
    [
        ("CherryBombs", "Cherry bombs", "Weapons"), ("PepperBombs", "Pepper bombs", "Weapons"), ("Caltrops", "Caltrops", "Weapons"),
        ("Shuriken", "Shuriken", "Weapons"), ("SmokeBombs", "Smoke bombs", "Weapons"), ("TimeBomb", "Time bombs", "Weapons"),
        ("Coins", "Coins", "Coins"),
        ("Possess", "Possess", "Spells"), ("FireBall", "Fire ball", "Spells"), ("IceStorm", "Ice storm", "Spells"),
        ("MeteorStorm", "Meteor storm", "Spells"), ("WallOfForce", "Wall of force", "Spells"), ("SonicBoom", "Sonic boom", "Spells"),
        ("LightningStorm", "Lightning storm", "Spells"), ("Tornado", "Tornado", "Spells"), ("SunRays", "Sun rays", "Spells"),
        ("SlowTime", "Slow time", "Spells"), ("DetectShrine", "Detect shrine", "Spells"),
        ("Burdock", "Burdock", "Plants"), ("Anemone", "Anemone", "Plants"), ("BluePetal", "Blue petal", "Plants"),
        ("TigerLilly", "Tiger lilly", "Plants"), ("Lotus", "Lotus", "Plants"), ("Salvia", "Salvia", "Plants"), ("Oyster", "Oyster", "Plants"),
        ("MountainFire", "Mountain fire", "Plants"), ("HermitsCap", "Hermits cap", "Plants"), ("Ashida", "Ashida", "Plants"),
        ("StoneCap", "Stone cap", "Plants"), ("Ginseng", "Ginseng", "Plants"), ("WaterFlute", "Water flute", "Plants"),
        ("Mint", "Mint", "Plants"), ("Moss", "Moss", "Plants"), ("Parsley", "Parsley", "Plants"),
        ("MajorHealingPotion", "Major healing potion", "Potions"), ("SamuraiHealingPotion", "Samurai healing potion", "Potions"),
        ("StrongGingerPotion", "Strong ginger potion", "Potions"), ("WaterWalkPotion", "Water walk potion", "Potions"),
        ("BarkSkinPotion", "Bark skin potion", "Potions"), ("ShieldPotion", "Shield potion", "Potions"),
        ("StrangeBrewPotion", "Strange brew potion", "Potions"), ("FireOilPotion", "Fire oil potion", "Potions"),
        ("Honey", "Honey", "Potions"), ("AlchemyKit", "Alchemy kit", "Potions"),
    ];

    public static string ItemLabel(string key) => Items.FirstOrDefault(i => i.Key == key).Label ?? key;

    sealed class Host
    {
        public int I, Group, PosIdx; public int? RotIdx;
        public string Key = "", Label = "";
        public int WholeI, WholePrim, WholePrimIdx; public bool WholeOn, On;
        public int? RemainsPrimIdx, SoundIdx;              // the remains' PrimId instruction; its Audio_PlaySound id
        public int WholeObj, RemainsObj;                   // PRP object indices
        public int? ThirdPrimIdx; public int ThirdI = -1;  // the group's other child with a mesh (a vase's shadow): a tent's DESTROYED stage
        public string ThirdName = "";
        public List<int> Chest = [];
        public Dictionary<string, int> Loot = [];
        public double[] Pos = [];
    }

    /// <summary>One kind a level offers: how many of it, the loot its copies carry, its whole mesh.</summary>
    public sealed record Kind(string Key, string Label, int Count, Dictionary<string, int> Loot, int WholePrim, string? Asset, double[] BBox);

    /// <summary>level_editor.read_level with names: (index, name, type, on).</summary>
    internal static Dictionary<int, (string Name, uint Type, bool On)> Entities(LevelFile lv, byte[] gms)
    {
        var buf = lv.Get(".buf");
        int table = LE32.I(gms, 0), count = LE32.I(gms, table);
        var d = new Dictionary<int, (string, uint, bool)>();
        for (int i = 0; i < count; i++)
        {
            int addr = 4 * (LE32.I(gms, table + 4 + i * 8) & 0xFFFFFF);
            if (addr + 0x60 > gms.Length) continue;
            int no = LE32.I(gms, addr);
            string name = "?";
            if (no >= 0 && no < buf.Length) { int e = Array.IndexOf(buf, (byte)0, no); if (e >= 0) name = Encoding.Latin1.GetString(buf, no, e - no); }
            d[i] = (name, LE32.U(gms, addr + 5 * 4), (LE32.U(gms, addr + 7 * 4) & SceneGraph.Deactivated) == 0);
        }
        return d;
    }

    internal static List<(string? Name, int A, int B)> Controllers(List<PrpIns> ins, SceneGraph.Obj rec)
    {
        int ctl = SceneGraph.PropsEnd(ins, rec);
        var outl = new List<(string?, int, int)>();
        int j = ctl + 1;
        for (int k = 0; k < rec.Ctl; k++)
        {
            int end = SceneGraph.EndOf(ins, j + 2);
            outl.Add((ins[j].Text, j + 2, end));
            j = end + 1;
        }
        return outl;
    }

    internal static (int? Pos, int? Rot) Arrays(List<PrpIns> ins, SceneGraph.Obj rec)
    {
        int pe = SceneGraph.PropsEnd(ins, rec);
        int? pos = null, rot = null;
        for (int j = rec.First; j < pe; j++)
        {
            if (ins[j].Op != PrpOp.Array) continue;
            int n = (int)ins[j].Num;
            if (n == 3 && pos is null) pos = j;
            else if (n == 9 && rot is null) rot = j;
        }
        return (pos, rot);
    }

    static string Label(string key)
    {
        var bits = key.Split('_').Where(b => b.Length > 0 && b != "ALL" && !(b.Length > 2 && (b[..2] is "PC" or "SO") && b[2..].All(char.IsDigit)));
        var s = string.Join(" ", bits).Trim();
        return s.Length > 0 ? char.ToUpperInvariant(s[0]) + s[1..] : key;
    }

    /// <summary>breakables.hosts: every self-contained breakable group the level ships.</summary>
    static List<Host> Hosts(LevelFile lv)
    {
        var ins = lv.ParsedPrp().Ins;
        var (gms, _) = SceneGraph.GmsDecompress(lv.Get(".gms"));
        var ents = Entities(lv, gms);
        var objs = SceneGraph.Walk(ins);
        var by = objs.ToDictionary(o => o.Index);
        var kidsOf = objs.GroupBy(o => o.Parent).ToDictionary(g => g.Key, g => g.ToList());
        var blocks = new Dictionary<int, (int[] P, long Pid)>();
        foreach (var (p, i, pid) in Bounds.Blocks(ins)) blocks[i] = (p, pid);
        var outl = new List<Host>();
        foreach (var rec in objs)
        {
            if (rec.Ctl == 0) continue;
            var ctls = Controllers(ins, rec);
            if (!ctls.Any(c => c.Name == Shot)) continue;
            if (rec.Parent < 0 || !by.TryGetValue(rec.Parent, out var grp) || !(grp.Kids >= 2 && grp.Kids <= 4)) continue;
            var (gpos, grot) = Arrays(ins, grp);
            if (gpos is not { } gp) continue;
            if (!Enumerable.Range(0, 3).Any(k => Math.Abs(ins[gp + 1 + k].F) > 0.01)) continue;
            SceneGraph.Obj? remains = null;
            foreach (var sib in kidsOf.GetValueOrDefault(grp.Index) ?? [])
                if (sib.Index != rec.Index && sib.Ctl > 0 && Controllers(ins, sib).Any(c => c.Name == Chest)) { remains = sib; break; }
            if (remains is not { } rem) continue;
            var chest = Controllers(ins, rem).First(c => c.Name == Chest);
            if (!ents.TryGetValue(grp.Index - 1, out var ge) || !ents.TryGetValue(rec.Index - 1, out var we) || !ents.ContainsKey(rem.Index - 1)) continue;
            int? wIdx = null;
            for (int i = rec.First; i < rec.End; i++) if (blocks.ContainsKey(i)) { wIdx = i; break; }
            if (wIdx is null) continue;
            int? rIdx = null;
            for (int i = rem.First; i < rem.End; i++) if (blocks.ContainsKey(i)) { rIdx = i; break; }
            // whether the remains has an Audio_PlaySound (a vase does, a barrel does not): a tent
            // claiming the group retunes it to the tent's own sound
            int? snd = null;
            foreach (var (cn, ca, cb) in Controllers(ins, rem))
            {
                if (cn != "Audio_PlaySound") continue;
                for (int j = ca; j < cb; j++) if (ins[j].Op == PrpOp.Int32) { snd = j; break; }
                break;
            }
            int? tIdx = null; int tI = -1; string tName = "";
            foreach (var sib in kidsOf.GetValueOrDefault(grp.Index) ?? [])
            {
                if (sib.Index == rec.Index || sib.Index == rem.Index) continue;
                for (int i = sib.First; i < sib.End; i++) if (blocks.ContainsKey(i)) { tIdx = i; break; }
                if (tIdx is not null) { tI = sib.Index - 1; tName = ents.TryGetValue(tI, out var te) ? te.Name : ""; break; }
            }
            var slots = Enumerable.Range(chest.A, chest.B - chest.A).Where(j => ins[j].Op == PrpOp.Int32).ToList();
            var loot = new Dictionary<string, int>();
            for (int n = 0; n < Math.Min(slots.Count, Items.Length); n++)
                if ((int)ins[slots[n]].Num is var v && v != 0) loot[Items[n].Key] = v;
            var key = ge.Name.Split('!')[^1].Split('#')[0];
            int us = key.LastIndexOf('_');
            if (us >= 0 && key[(us + 1)..].Length > 0 && key[(us + 1)..].All(char.IsDigit)) key = key[..us];
            outl.Add(new Host
            {
                I = grp.Index - 1, Key = key, Label = Label(key), Group = grp.Index, PosIdx = gp, RotIdx = grot,
                WholeI = rec.Index - 1, WholePrim = (int)blocks[wIdx.Value].Pid, WholePrimIdx = wIdx.Value, WholeOn = we.On,
                RemainsPrimIdx = rIdx, SoundIdx = snd, WholeObj = rec.Index, RemainsObj = rem.Index,
                ThirdPrimIdx = tIdx, ThirdI = tI, ThirdName = tName,
                Chest = [.. slots.Take(Items.Length)], Loot = loot, On = ge.On,
                Pos = [.. Enumerable.Range(0, 3).Select(k => (double)ins[gp + 1 + k].F)],
            });
        }
        return outl;
    }

    /// <summary>
    /// breakables.catalogue on the template level: one row per kind, with the loot its copies carry
    /// and the asset id of its whole mesh (the hash over its visible passes -- the same id the entity
    /// library and the picture catalogue use).
    /// </summary>
    public static List<Kind> Catalogue(string templateZip)
    {
        var lv = LevelFile.Read(templateZip);
        var prm = lv.Get(".prm"); var mat = lv.Get(".mat");
        var rows = new Dictionary<string, (Host First, int Count)>();
        foreach (var h in Hosts(lv))
            rows[h.Key] = rows.TryGetValue(h.Key, out var r) ? (r.First, r.Count + 1) : (h, 1);
        var outl = new List<Kind>();
        foreach (var (key, (h, count)) in rows)
        {
            string? asset = null; double[] bb = [0, 0, 0, 60, 60, 60];
            try
            {
                var vis = Prm.PropParts(prm, mat, h.WholePrim).Where(p => !p.Collision).ToList();
                if (vis.Count > 0)
                {
                    using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
                    foreach (var p in vis) { sha.AppendData(p.Verts); sha.AppendData(p.Idx); }
                    asset = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant()[..16];
                    var pts = vis.SelectMany(p => p.Positions()).ToList();
                    bb = [pts.Min(q => q.X), pts.Min(q => q.Y), pts.Min(q => q.Z), pts.Max(q => q.X), pts.Max(q => q.Y), pts.Max(q => q.Z)];
                }
            }
            catch { }
            outl.Add(new Kind(key, h.Label, count, h.Loot, h.WholePrim, asset, bb));
        }
        return [.. outl.OrderBy(k => k.Label.ToLowerInvariant(), StringComparer.Ordinal)];
    }

    /// <summary>The whole mesh of a kind from the template (positions + triangles), for drawing one without a library asset.</summary>
    public static (float[] Pos, int[] Idx)? WholeMesh(string templateZip, int wholePrim)
    {
        var lv = LevelFile.Read(templateZip);
        var parts = Prm.PropParts(lv.Get(".prm"), lv.Get(".mat"), wholePrim).Where(p => !p.Collision).ToList();
        var pos = new List<float>(); var idx = new List<int>();
        foreach (var p in parts)
        {
            int b = pos.Count / 3;
            foreach (var (x, y, z) in p.Positions()) { pos.Add((float)x); pos.Add((float)y); pos.Add((float)z); }
            int count = LE32.H(p.Idx, 2);
            for (int i = 0; i < count && 4 + i * 2 + 1 < p.Idx.Length; i++) idx.Add(b + LE32.H(p.Idx, 4 + i * 2));
        }
        return pos.Count >= 9 ? ([.. pos], [.. idx]) : null;
    }

    /// <summary>One dropped breakable, as the build takes it. <paramref name="Pair"/>: its meshes come from the library (a tent).</summary>
    public sealed record Wanted(string Key, double[] Pos, double Yaw, Dictionary<string, int> Loot, Pair? Pair = null);

    /// <summary>A library Whole/Remains pair that breaks like the template's own kinds (breakables._asset_breakables).</summary>
    public sealed record Pair(string WholeAsset, string RemainsAsset, string Label, int? Sound, string? DestroyedAsset = null);

    /// <summary>The tent's own sound, read off C06's Tent_Remains. A vase's is 1025936.</summary>
    public const int TentSound = 1014000;

    /// <summary>
    /// Every X_Whole in the library with an X_Remains, matched BY FOOTPRINT: the library holds two
    /// tents, both called Tent_Whole, and matching on the name gave the big tent the small one's remains.
    /// </summary>
    public static List<Pair> Pairs(string assetsDir)
    {
        var lib = new List<(string Id, string Name, double[] Size)>();
        var root = Path.Combine(assetsDir, "entities");
        if (!Directory.Exists(root)) return [];
        foreach (var dir in Directory.GetDirectories(root))
        {
            try
            {
                if (JsonNode.Parse(PyStudio.JsonText(Path.Combine(dir, "asset.json"))) is not JsonObject a) continue;
                var nm = a["name"]?.ToString() ?? "";
                if (!(nm.EndsWith("_Whole", StringComparison.OrdinalIgnoreCase) || nm.EndsWith("_Remains", StringComparison.OrdinalIgnoreCase))) continue;
                double[] sz = a["size"] is JsonArray { Count: 3 } z ? [.. z.Select(v => PyStudio.N(v))] : [60, 60, 60];
                lib.Add((Path.GetFileName(dir), nm, sz));
            }
            catch { }
        }
        var outl = new List<Pair>();
        var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var w in lib.Where(x => x.Name.EndsWith("_Whole", StringComparison.OrdinalIgnoreCase)).OrderBy(x => x.Name).ThenBy(x => x.Id))
        {
            var stem = w.Name[..^"_Whole".Length];
            var mates = lib.Where(x => x.Name.Equals(stem + "_Remains", StringComparison.OrdinalIgnoreCase)).ToList();
            if (mates.Count == 0) continue;
            var mate = mates.OrderBy(m => Math.Abs(m.Size[0] - w.Size[0]) + Math.Abs(m.Size[2] - w.Size[2])).First();
            var label = stem.Replace('_', ' ').Trim();
            int n = seen[label] = seen.GetValueOrDefault(label) + 1;
            // its DESTROYED stage (a tent's flattened canvas), from the library or the catalogue, by footprint
            string? destroyed = null;
            try
            {
                var cands = IO.Catalogue.Load(assetsDir).Where(e => e.Name.Equals(stem + "_Destroyed", StringComparison.OrdinalIgnoreCase)).ToList();
                if (cands.Count > 0) destroyed = cands.OrderBy(e => Math.Abs(e.Size[0] - w.Size[0]) + Math.Abs(e.Size[2] - w.Size[2])).First().Id;
            }
            catch { }
            outl.Add(new Pair(w.Id, mate.Id, n == 1 ? $"{label} (breakable)" : $"{label} {n} (breakable)",
                              stem.Contains("tent", StringComparison.OrdinalIgnoreCase) ? TentSound : null, destroyed));
        }
        return outl;
    }

    /// <summary>breakables.apply_breakables: claim a group per dropped breakable. Returns the build log lines.</summary>
    public static List<string> Apply(LevelFile lv, List<Wanted> wanted, string? assetsDir = null, Dictionary<string, PlaceAsset.Source>? levels = null)
    {
        var steps = new List<string>();
        if (wanted.Count == 0) return steps;
        var all = Hosts(lv);
        var prm = lv.Get(".prm");
        var oct = (byte[])lv.Get(".oct").Clone();
        Oct.Index? index = null;
        try { index = new Oct.Index(oct, Oct.Walk(oct, Oct.FirstRecord(prm))); } catch { }
        var primBox = Prm.PrimHeadersAll(prm).ToDictionary(kv => kv.Key, kv => Enumerable.Range(0, 6).Select(i => (double)LE32.F(prm, kv.Value.Off + 32 + i * 4)).ToArray());
        var ins = lv.ParsedPrp().Ins;
        var objs = SceneGraph.Walk(ins);
        var by = objs.ToDictionary(o => o.Index);
        var (gms, slack) = SceneGraph.GmsDecompress(lv.Get(".gms"));
        var used = new HashSet<int>();
        int done = 0, moved = 0;
        var missing = new Dictionary<string, int>();
        int silent = 0, staged = 0;
        var meshNotes = new List<string>();
        var stage2 = new List<(int RemainsObj, string Destroyed, string Remains, int ThirdObj)>();
        // the template's own kinds first, so a tent never takes the last vase someone placed
        foreach (var w in wanted.OrderBy(x => x.Pair is null ? 0 : 1))
        {
            Host? h;
            if (w.Pair is { } pair)
            {
                // a tent is a vase with other meshes and another sound: it claims a group of any
                // kind, one whose remains has a sound to retune when it wants its own
                var free = all.Where(c => !used.Contains(c.I)).ToList();
                var sounded = free.Where(c => c.SoundIdx is not null).ToList();
                var pool = pair.Sound is not null && sounded.Count > 0 ? sounded : free;
                h = pool.GroupBy(c => c.Key).OrderByDescending(g => g.Count()).FirstOrDefault()?.OrderBy(c => c.I).First();
                if (h is not null && pair.Sound is not null && h.SoundIdx is null) silent++;
            }
            else h = all.Where(c => c.Key == w.Key && !used.Contains(c.I)).OrderBy(c => c.I).FirstOrDefault();
            if (h is null) { missing[w.Key] = missing.GetValueOrDefault(w.Key) + 1; continue; }
            used.Add(h.I);
            var rec = by[h.Group];
            var origin = Origin(ins, by, rec);
            for (int k = 0; k < 3; k++) ins[h.PosIdx + 1 + k].Num = (float)(w.Pos[k] - origin[k]);
            if (h.RotIdx is { } rot)
            {
                double a = w.Yaw * Math.PI / 180, c = Math.Cos(a), s = Math.Sin(a);
                double[] m = [c, 0, s, 0, 1, 0, s, 0, -c];
                for (int n = 0; n < 9; n++) ins[rot + 1 + n].Num = (float)m[n];
            }
            SceneGraph.SetActive(gms, h.I, true);
            SceneGraph.SetActive(gms, h.WholeI, true);
            ActivateChain(gms, by, rec);
            for (int n = 0; n < h.Chest.Count; n++)
                if (ins[h.Chest[n]].Op == PrpOp.Int32) ins[h.Chest[n]].Num = w.Loot.GetValueOrDefault(Items[n].Key);
            double[]? bbAs = null;
            if (w.Pair is { } pr)
            {
                if (assetsDir is null || levels is null) meshNotes.Add($"{pr.Label}: no asset library to read its meshes from");
                else
                {
                    try
                    {
                        var whole = PlaceAsset.AppendAsset(lv, assetsDir, pr.WholeAsset, levels);
                        ins[h.WholePrimIdx].Num = whole.Prim;
                        (int Prim, List<int> CollDescs, double[] BBox)? remains = null;
                        if (h.RemainsPrimIdx is { } rpi)
                        {
                            remains = PlaceAsset.AppendAsset(lv, assetsDir, pr.RemainsAsset, levels);
                            ins[rpi].Num = remains.Value.Prim;
                        }
                        if (pr.Sound is { } snd && h.SoundIdx is { } si) ins[si].Num = snd;
                        // their own collision -- the claimed whole's record as the template, shaped round
                        // each: the COLLAPSED tent is solid too (the author 2026-12-02: "i can walk frouh the
                        // tent once i hit it once whitch is wrong"; a vase's remains are shards, no record)
                        var p2 = lv.Get(".prm");
                        var (t2, _) = Prm.Toc(p2);
                        uint donor = LE32.U(p2, Prm.Chunk(p2, t2, h.WholePrim, 64)!.Value + 28);
                        foreach (var (prim, coll) in new[] { (whole.Prim, whole.CollDescs) }.Concat(remains is { } rm ? [(rm.Prim, rm.CollDescs)] : []))
                        {
                            int po = Prm.Chunk(p2, t2, prim, 64)!.Value;
                            LE32.PutU(p2, po + 28, donor);
                            if (coll.Count > 0 && donor != 0) oct = Coll.OwnRecord(p2, oct, prim, coll);
                            else LE32.PutU(p2, po + 28, 0);
                        }
                        lv.Set(".prm", p2);
                        bbAs = whole.BBox;
                        // as tough as the game's tent: whole 35 (a vase is 10), remains 55
                        var shot = Controllers(ins, by[h.WholeObj]).FirstOrDefault(c => c.Name == Shot);
                        var fl = Enumerable.Range(shot.A, Math.Max(0, shot.B - shot.A)).Where(j => ins[j].Op == PrpOp.Float32).ToList();
                        if (fl.Count >= 2) { ins[fl[0]].Num = 35; ins[fl[1]].Num = 15; }
                        // the second stage: the group's third child (a vase's shadow) re-meshed as the
                        // DESTROYED tent, off until the remains is broken; the remains gets a ShotActivate
                        // of its own (inserted after this loop, so no index here moves)
                        var remainsName = RemainsName(lv, gms, h);
                        string? remainsPath = Enumerable.Range(shot.A, Math.Max(0, shot.B - shot.A)).Select(j => ins[j].Text)
                            .FirstOrDefault(t => t is not null && t.EndsWith("\\" + remainsName, StringComparison.Ordinal));
                        if (pr.DestroyedAsset is { } da && h.ThirdPrimIdx is { } tpi && h.ThirdName.Length > 0 && remainsPath is not null)
                        {
                            if (!Directory.Exists(Path.Combine(assetsDir, "entities", da)) && IO.Catalogue.Load(assetsDir).FirstOrDefault(e => e.Id == da) is { } ce)
                                IO.Catalogue.Import(assetsDir, ce, levels);
                            var dest = PlaceAsset.AppendAsset(lv, assetsDir, da, levels);
                            ins[tpi].Num = dest.Prim;
                            SceneGraph.SetActive(gms, h.ThirdI, false);
                            stage2.Add((h.RemainsObj, remainsPath[..(remainsPath.LastIndexOf('\\') + 1)] + h.ThirdName, remainsPath, h.ThirdI + 1));
                            staged++;
                        }
                    }
                    catch (Exception e) { meshNotes.Add($"{pr.Label}: {e.Message} (it breaks, but looks like the {h.Label.ToLowerInvariant()})"); }
                }
            }
            // every breakable is a hole in the navmesh, so samurai path round it (the author 2026-12-03: "they
            // can walk frouh tents vases"): a tent by its own box, a vase or barrel by its whole mesh's
            if ((bbAs ?? primBox.GetValueOrDefault(h.WholePrim)) is { } fbLocal)
            {
                var fb = YawBox(fbLocal, w.Yaw);
                lv.Footprints.Add([w.Pos[0] + fb[0], w.Pos[1] + fb[1], w.Pos[2] + fb[2], w.Pos[0] + fb[3], w.Pos[1] + fb[4], w.Pos[2] + fb[5]]);
            }
            if (index is not null && primBox.TryGetValue(h.WholePrim, out var bb))
            {
                double[] was = [h.Pos[0] + bb[0], h.Pos[1] + bb[1], h.Pos[2] + bb[2], h.Pos[0] + bb[3], h.Pos[1] + bb[4], h.Pos[2] + bb[5]];
                var nb = bbAs is not null ? YawBox(bbAs, w.Yaw) : bb;
                double[] now = [w.Pos[0] + nb[0], w.Pos[1] + nb[1], w.Pos[2] + nb[2], w.Pos[0] + nb[3], w.Pos[1] + nb[4], w.Pos[2] + nb[5]];
                try { if (Oct.Relocate(oct, index, was, now, lv.ClaimedOct) is not null) moved++; } catch { }
            }
            done++;
        }
        // the remains' own ShotActivate, inserted last and from the back, so no index above moves
        // (each tent's three edits all lie inside its own group, so going group by group from the back
        // keeps every lower index where it was)
        foreach (var (remObj, destroyedPath, remainsPath, thirdObj) in stage2.OrderByDescending(s => Math.Min(s.RemainsObj, s.ThirdObj)))
        {
            var rec = SceneGraph.Walk(ins).First(o => o.Index == remObj);
            int ctl = SceneGraph.PropsEnd(ins, rec);
            var cs = Controllers(ins, rec);
            int at = cs.Count > 0 ? cs[^1].B + 1 : ctl + 1;
            ins.InsertRange(at,
            [
                new PrpIns(PrpOp.String) { Text = Shot }, new PrpIns(PrpOp.BeginObject),
                new PrpIns(PrpOp.Bool) { Num = 1 }, new PrpIns(PrpOp.String) { Text = "" }, new PrpIns(PrpOp.Int8) { Num = 0 },
                new PrpIns(PrpOp.Container) { Num = 1 }, new PrpIns(PrpOp.String) { Text = destroyedPath },
                new PrpIns(PrpOp.Container) { Num = 1 }, new PrpIns(PrpOp.String) { Text = remainsPath },
                new PrpIns(PrpOp.Float32) { Num = 55 }, new PrpIns(PrpOp.Float32) { Num = 15 },
                new PrpIns(PrpOp.EndObject),
            ]);
            ins[ctl].Num += 1;
            // the LOOT drops when the tent is destroyed, as a shipped tent's does (its ItemChest is
            // switched on by the remains' ShotActivate), not at the first hit as a vase's: the chest
            // controller moves from the remains to the destroyed stage
            // both places read from ONE walk (a walk in between would meet a controller count that
            // no longer matches), then the later edit first so the earlier one's indices hold
            var walk = SceneGraph.Walk(ins);
            rec = walk.First(o => o.Index == remObj);
            var third = walk.First(o => o.Index == thirdObj);
            var chest = Controllers(ins, rec).FirstOrDefault(c => c.Name == Chest);
            if (chest.Name is null) continue;
            int rctl = SceneGraph.PropsEnd(ins, rec);
            int from = chest.A - 2, count = chest.B - from + 1;
            var moving = ins.GetRange(from, count);
            int tctl = SceneGraph.PropsEnd(ins, third);
            var tcs = Controllers(ins, third);
            int into = tcs.Count > 0 ? tcs[^1].B + 1 : tctl + 1;
            if (into > from)
            {
                ins.InsertRange(into, moving); ins[tctl].Num += 1;
                ins.RemoveRange(from, count); ins[rctl].Num -= 1;
            }
            else
            {
                ins.RemoveRange(from, count); ins[rctl].Num -= 1;
                ins.InsertRange(into, moving); ins[tctl].Num += 1;
            }
        }
        lv.Set(".gms", SceneGraph.GmsCompress(gms, slack));
        lv.Set(".oct", oct);
        steps.Add($"{done} breakable{(done == 1 ? "" : "s")} ({moved} solid where they stand)");
        if (staged > 0) steps.Add($"{staged} tent{(staged == 1 ? "" : "s")} break in two stages, as in the game (whole → collapsed, still solid → destroyed)");
        int pairs = wanted.Count(x => x.Pair is not null);
        if (pairs > 0) steps.Add($"{pairs} library breakable{(pairs == 1 ? "" : "s")} (tents) built on the template's breakable groups" + (silent > 0 ? $" — {silent} on a barrel's group, which has no sound to give it" : ""));
        steps.AddRange(meshNotes.Select(n => "⚠ " + n));
        foreach (var (k, n) in missing) steps.Add($"⚠ {n} × {Label(k)}: the level has no more of those to claim");
        return steps;
    }

    static string RemainsName(LevelFile lv, byte[] gms, Host h) =>
        Entities(lv, gms).TryGetValue(h.RemainsObj - 1, out var e) ? e.Name : "\u0000";

    /// <summary>A local box turned by the build's yaw matrix (the one written to the group).</summary>
    static double[] YawBox(double[] bb, double yawDeg)
    {
        double a = yawDeg * Math.PI / 180, c = Math.Cos(a), s = Math.Sin(a);
        double[] m = [c, 0, s, 0, 1, 0, s, 0, -c];
        double[] lo = [1e30, 1e30, 1e30], hi = [-1e30, -1e30, -1e30];
        foreach (var x in new[] { bb[0], bb[3] }) foreach (var y in new[] { bb[1], bb[4] }) foreach (var z in new[] { bb[2], bb[5] })
                {
                    double[] v = [m[0] * x + m[3] * y + m[6] * z, m[1] * x + m[4] * y + m[7] * z, m[2] * x + m[5] * y + m[8] * z];
                    for (int k = 0; k < 3; k++) { lo[k] = Math.Min(lo[k], v[k]); hi[k] = Math.Max(hi[k], v[k]); }
                }
        return [lo[0], lo[1], lo[2], hi[0], hi[1], hi[2]];
    }

    /// <summary>Sum of the ancestors' positions (entities._origin).</summary>
    static double[] Origin(List<PrpIns> ins, Dictionary<int, SceneGraph.Obj> by, SceneGraph.Obj rec)
    {
        double[] o = [0, 0, 0];
        SceneGraph.Obj? anc = rec.Parent >= 0 && by.TryGetValue(rec.Parent, out var a0) ? a0 : null;
        while (anc is { } a)
        {
            int pe = SceneGraph.PropsEnd(ins, a);
            for (int j = a.First; j < pe; j++)
                if (ins[j].Op == PrpOp.Array && (int)ins[j].Num == 3) { for (int k = 0; k < 3; k++) o[k] += ins[j + 1 + k].F; break; }
            anc = a.Parent >= 0 && by.TryGetValue(a.Parent, out var p) ? p : null;
        }
        return o;
    }

    /// <summary>scene_graph.activate_chain: every group and room container above this object switched on.</summary>
    static void ActivateChain(byte[] gms, Dictionary<int, SceneGraph.Obj> by, SceneGraph.Obj rec)
    {
        var r = rec;
        while (r.Parent >= 0 && by.TryGetValue(r.Parent, out var up))
        {
            r = up;
            if (r.Index >= 1 && SceneGraph.ReadField(gms, r.Index - 1, SceneGraph.TypeOff) is 0x100001 or 0x100021)
                SceneGraph.SetActive(gms, r.Index - 1, true);
        }
    }

    /// <summary>A loot object from the document ({item: count}).</summary>
    public static Dictionary<string, int> LootOf(JsonNode? n) =>
        (n as JsonObject ?? []).Where(kv => Items.Any(i => i.Key == kv.Key)).ToDictionary(kv => kv.Key, kv => (int)PyStudio.N(kv.Value));
}
