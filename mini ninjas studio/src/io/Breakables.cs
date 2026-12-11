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
        /// <summary>Made by this build of C02's switched-off props (<see cref="ReuseHosts"/>): no group of its own -- each part placed itself.</summary>
        public bool Created;
        public List<int> Kids = [];                        // its objects (PRP object indices), created hosts only
        public bool RootLevel;                             // its group is a child of the ROOT (not in a room)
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
                I = grp.Index - 1, Key = key, Label = Label(key), Group = grp.Index, PosIdx = gp, RotIdx = grot, RootLevel = grp.Parent == 0,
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

    /// <summary>How high above the ground the destroyed tent's loot pops: C06's tent keeps its ItemChest 89.7 up.</summary>
    const double LootLift = 90;

    /// <summary>One of the game's tent-break emitters: where it sits in the tent's own frame, and what it throws.</summary>
    sealed record Debris(string Name, double[] At, float[] Spread, float Interval, float SpeedY, float SpeedVar, bool Square, string Template);

    /// <summary>
    /// The game's tent break effect, value for value (the author 2026-12-07: tents made the BARREL's breaking
    /// sound, the claimed group's PropEffects): C06's <c>Tents_01</c>, which every tent the game ships
    /// carries the same (both C06 tent kinds, the flattened ones in C06 and C08) -- a group 133.4 up the
    /// tent holding four particle emitters (ZParticleEmitter, type 0x2000ff) that splinter wood, throw
    /// shards and raise dust. Each names its particle template, found BY NAME among the shared
    /// Effects/ParticleTemplates every level includes (the template level has all four).
    /// <c>At</c> = Tents_01's 133.4 plus the emitter's own offset: the game's default matrix (0,0,1 /
    /// 0,1,0 / 1,0,0) turns NOTHING -- C06's pathblocker box fits the tent mesh's bounds only read that
    /// way, and the editor's flattened tents keep the group's yaw on every part.
    /// </summary>
    static readonly Debris[] TentDebris =
    [
        new("Emitter03", [0, 198.371704, 0], [80, 80, 80], 0.00200000009f, 800, 0.600000024f, false, "Debris_Wood_Splinter_Tents_01"),
        new("Emitter05", [0, 123.011306, 35.2528], [80, 80, 80], 0.00333332992f, 800, 0, false, "Debris_Dust_Tents_01"),
        new("Emitter06", [0, 211.198609, 0], [80, 80, 80], 0.00400000019f, 400, 0.600000024f, false, "Debris_Ceramic_02"),
        new("Emitter07", [0, 29.430008, 34.1767998], [150, 80, 200], 0.00166666997f, 800, 0, true, "Debris_Dust_Tents_02"),
    ];
    const uint EmitterType = 0x2000ff;

    /// <summary>
    /// A ZParticleEmitter's run as C06's tent emitters and the template's PropEffects ones have it, 76
    /// instructions: +2 rotation, +13 position, +21 random-position spread, +26 particles per emit,
    /// +32 interval, +33 deactivate, +34/+35 inner/outer cone, +36 speed, +41 speed variation,
    /// +52 bounds type, +53 square spread, +57 receive light, +60 activate message, +72 particle template.
    /// </summary>
    const int DebrisRun = 76;

    /// <summary>The run's instructions, one letter each (B begin, E enum, A array, ] end array, F float, b bool, I int32, h int16, S string, C container, O end).</summary>
    const string DebrisOps = "BEAFFFFFFFFF]AFFF]bIbAFFF]hAFFF]FFFFAFFF]FFFSIIbFFIbEbbbbbICSbbbbbbAFF]FSOCC";

    static bool IsDebrisRun(List<PrpIns> ins, int f)
    {
        if (f + DebrisRun > ins.Count) return false;
        for (int k = 0; k < DebrisRun; k++)
        {
            var want = DebrisOps[k] switch
            {
                'B' => PrpOp.BeginObject, 'E' => PrpOp.StringOrArrayE, 'A' => PrpOp.Array, ']' => PrpOp.EndArray, 'F' => PrpOp.Float32,
                'b' => PrpOp.Bool, 'I' => PrpOp.Int32, 'h' => PrpOp.Int16, 'S' => PrpOp.String, 'C' => PrpOp.Container, _ => PrpOp.EndObject,
            };
            if (ins[f + k].Op != want) return false;
        }
        return (int)ins[f + 2].Num == 9 && (int)ins[f + 13].Num == 3 && (int)ins[f + 21].Num == 3 && (int)ins[f + 27].Num == 3
            && (int)ins[f + 36].Num == 3 && (int)ins[f + 67].Num == 2
            && ins[f + 59].Num == 0 && ins[f + 74].Num == 0 && ins[f + 75].Num == 0;
    }

    /// <summary>
    /// Every value of the run C06's tent emitters have, but the rotation and position (where the tent
    /// stands, <see cref="PlaceDebris"/>): nothing is left to whichever emitter was copied.
    /// </summary>
    static void SetDebrisValues(List<PrpIns> r, Debris d)
    {
        const double None = uint.MaxValue;                // an Int32 -1, as the reader keeps it
        r[1].Text = "BOUNDING_Static";
        r[18].Num = 0; r[19].Num = 0; r[20].Num = 0;
        for (int k = 0; k < 3; k++)
        {
            r[22 + k].Num = d.Spread[k];                  // random-position spread
            r[28 + k].Num = 0;                            // random rotation
            r[37 + k].Num = k == 1 ? d.SpeedY : 0;        // speed: straight up
        }
        r[26].Num = 1;                                    // particles per emit
        r[32].Num = d.Interval; r[33].Num = 0.100000001f; r[34].Num = 10; r[35].Num = 90;   // interval, deactivate after, cones
        r[41].Num = d.SpeedVar; r[42].Num = 0; r[43].Num = 0;
        r[44].Text = "";
        r[45].Num = None; r[46].Num = None; r[47].Num = 0; r[48].Num = 1; r[49].Num = 0; r[50].Num = None; r[51].Num = 0;   // no loop
        r[52].Text = "eRoomOrParent";
        r[53].Num = d.Square ? 1 : 0; r[54].Num = 1; r[55].Num = 1; r[56].Num = 1; r[57].Num = 0; r[58].Num = 0;
        r[60].Text = "Activate";                          // what switches it on
        r[61].Num = 0; r[62].Num = 0; r[63].Num = 0; r[64].Num = 1; r[65].Num = 1; r[66].Num = 0;
        r[68].Num = -1; r[69].Num = -1; r[71].Num = 2;
        r[72].Text = d.Template;
    }

    /// <summary>
    /// A local offset turned the way the engine turns a child by its parent's stored matrix: the nine
    /// read row-major, after the X/Z swap the default matrix is (E = M·S, so the default reads as no
    /// turn). Measured on the five flattened tents of C06/C08: their pathblocker's offset comes out
    /// the same under every yaw only this way.
    /// </summary>
    static double[] Turn(double[] m, double[] v) =>
        [m[0] * v[2] + m[1] * v[1] + m[2] * v[0], m[3] * v[2] + m[4] * v[1] + m[5] * v[0], m[6] * v[2] + m[7] * v[1] + m[8] * v[0]];

    static double[] YawMatrix(double yaw)
    {
        double a = yaw * Math.PI / 180, c = Math.Cos(a), s = Math.Sin(a);
        return [c, 0, s, 0, 1, 0, s, 0, -c];
    }

    /// <summary>Move a claimed group to a world point, turned by the build's yaw matrix.</summary>
    static void PlaceGroup(List<PrpIns> ins, Dictionary<int, SceneGraph.Obj> by, Host h, double[] pos, double yaw)
    {
        var origin = Origin(ins, by, by[h.Group]);
        for (int k = 0; k < 3; k++) ins[h.PosIdx + 1 + k].Num = (float)(pos[k] - origin[k]);
        if (h.RotIdx is { } rot)
        {
            double a = yaw * Math.PI / 180, c = Math.Cos(a), s = Math.Sin(a);
            double[] m = [c, 0, s, 0, 1, 0, s, 0, -c];
            for (int n = 0; n < 9; n++) ins[rot + 1 + n].Num = (float)m[n];
        }
    }

    static SceneGraph.Obj ObjAt(List<PrpIns> ins, int obj) => SceneGraph.Walk(ins).First(o => o.Index == obj);

    /// <summary>
    /// Put a host where it is wanted: a claimed group moves as one; a MADE host has no group, so each
    /// of its objects takes the place and turn (its template offset kept, a small vase's shadow sits
    /// 4.8 down), less the offsets of the C02 groups it sits in (they turn nothing: <see cref="Spares"/>).
    /// </summary>
    static void Place(List<PrpIns> ins, Dictionary<int, SceneGraph.Obj> by, Host h, double[] pos, double yaw)
    {
        if (!h.Created) { PlaceGroup(ins, by, h, pos, yaw); return; }
        // each object takes the yaw itself, as the parts of the game's flattened tents (C06/C08
        // "PC06_ALL_Tent_01_01!…") do: a group's default matrix on its children turns nothing
        var m = YawMatrix(yaw);
        foreach (var k in h.Kids)
        {
            var (p, r) = Arrays(ins, by[k]);
            if (p is { } pi)
            {
                var off = Turn(m, [ins[pi + 1].Num, ins[pi + 2].Num, ins[pi + 3].Num]);
                var o = Origin(ins, by, by[k]);
                for (int q = 0; q < 3; q++) ins[pi + 1 + q].Num = (float)(pos[q] + off[q] - o[q]);
            }
            if (r is { } ri) for (int n = 0; n < 9; n++) ins[ri + 1 + n].Num = (float)m[n];
        }
    }

    /// <summary>The height <paramref name="obj"/> of this host sits at when lifted <paramref name="dy"/>: a group's children are relative to it, a made host's to the C02 groups it sits in.</summary>
    static double Lifted(List<PrpIns> ins, Dictionary<int, SceneGraph.Obj> by, Host h, int obj, double[] pos, double dy) =>
        h.Created ? pos[1] + dy - Origin(ins, by, by[obj])[1] : dy;

    static PrpIns Copy(PrpIns x) => new(x.Op) { Num = x.Num, Text = x.Text, Raw = x.Raw is null ? null : (byte[])x.Raw.Clone(), Strings = x.Strings is null ? null : [.. x.Strings] };

    /// <summary>The group a kind's new copies are made from: one the ROOT holds itself, else the first.</summary>
    static Host Model(List<Host> have)
    {
        return have.OrderBy(h => h.RootLevel ? 0 : 1).ThenBy(h => h.I).First();
    }

    // ── what a build may make things of: C02's own world, switched off by the template ─────────

    const uint GeomType = 0x200002;

    /// <summary>
    /// The objects a build turns into MORE breakables and into the tents' emitters (the author 2026-12-07:
    /// "can you fix the limit then"), since nothing may be ADDED to a level's scene (see
    /// <see cref="GmsEdit"/>: an added entry moved every geom's pool slot, and oki crashed loading).
    /// Leaves of C02's own world -- under the template's "…_Locations.zip" group -- that the template's
    /// recipe switched off and nothing earlier in this build switched on, whose groups turn nothing (a
    /// world point is then their position plus the groups' offsets). Never the effect templates the
    /// game clones (CloneGroup_…), the AI or the audio, which the recipe switched off too. Emitters:
    /// ZParticleEmitters of the tent emitters' own 76-instruction run; geoms: static meshes (type
    /// 0x200002, block 0, as every breakable's parts are). The ones whose groups are already on first.
    /// </summary>
    static (Queue<int> Emitters, Queue<int> Geoms) Spares(LevelFile lv)
    {
        var ins = lv.ParsedPrp().Ins;
        var objs = SceneGraph.Walk(ins);
        var by = objs.ToDictionary(o => o.Index);
        var (gms, _) = SceneGraph.GmsDecompress(lv.Get(".gms"));
        var dead = LevelTemplate.SwitchedOff(gms);
        var ents = Entities(lv, gms);
        bool Off(int o) => (SceneGraph.ReadField(gms, o - 1, SceneGraph.ControlOff) & SceneGraph.Deactivated) != 0;
        bool World(int o)
        {
            int p = o;
            while (by[p].Parent > 0) p = by[p].Parent;
            return p != o && ents.TryGetValue(p - 1, out var e) && e.Name.StartsWith("Locations/", StringComparison.Ordinal) && e.Name.EndsWith("_Locations.zip", StringComparison.Ordinal);
        }
        bool Awake(int o) { for (int p = by[o].Parent; p > 0; p = by[p].Parent) if (Off(p)) return false; return true; }
        var em = new List<int>(); var geo = new List<int>();
        foreach (var o in objs)
        {
            if (o.Index <= 0 || o.Kids != 0 || !dead.Contains(o.Index - 1) || !Off(o.Index) || !World(o.Index) || !UnturnedAbove(ins, by, o.Index)) continue;
            uint t = SceneGraph.ReadField(gms, o.Index - 1, SceneGraph.TypeOff);
            if (t == EmitterType && o.Ctl == 0 && o.End - o.First == DebrisRun && IsDebrisRun(ins, o.First)) em.Add(o.Index);
            else if (t == GeomType && SceneGraph.ReadField(gms, o.Index - 1, GmsEdit.BlockOff) == 0) geo.Add(o.Index);
        }
        return (new(em.OrderBy(o => Awake(o) ? 0 : 1).ThenBy(o => o)), new(geo.OrderBy(o => Awake(o) ? 0 : 1).ThenBy(o => o)));
    }

    /// <summary>The game's default stored matrix -- it turns nothing (E = M·S).</summary>
    static readonly float[] DefaultMatrix = [0, 0, 1, 0, 1, 0, 1, 0, 0];

    /// <summary>Whether every group above <paramref name="o"/> turns nothing (its world point is then its position plus their offsets).</summary>
    static bool UnturnedAbove(List<PrpIns> ins, Dictionary<int, SceneGraph.Obj> by, int o)
    {
        for (int p = by[o].Parent; p > 0; p = by[p].Parent)
            if (Arrays(ins, by[p]).Rot is { } r)
                for (int n = 0; n < 9; n++) if (Math.Abs(ins[r + 1 + n].F - DefaultMatrix[n]) > 1e-4) return false;
        return true;
    }

    static Dictionary<int, List<int>> KidsOf(List<SceneGraph.Obj> objs) =>
        objs.Where(o => o.Index > 0).GroupBy(o => o.Parent).ToDictionary(g => g.Key, g => g.Select(o => o.Index).ToList());

    /// <summary>
    /// Switch on every group above <paramref name="obj"/> that is off, and switch OFF each of their
    /// other children that is on: those were dead with the group and stay dead, so nothing of C02 but
    /// the object itself comes back. (ActivateChain switched the groups on alone, waking whatever in
    /// them the recipe had only switched off at the group.)
    /// </summary>
    static void WakePath(byte[] gms, Dictionary<int, SceneGraph.Obj> by, Dictionary<int, List<int>> kidsOf, int obj)
    {
        bool Off(int o) => (SceneGraph.ReadField(gms, o - 1, SceneGraph.ControlOff) & SceneGraph.Deactivated) != 0;
        var chain = new List<int>();
        for (int p = by[obj].Parent; p > 0; p = by[p].Parent) chain.Insert(0, p);
        for (int i = 0; i < chain.Count; i++)
        {
            int a = chain[i];
            if (!Off(a)) continue;
            SceneGraph.SetActive(gms, a - 1, true);
            int keep = i + 1 < chain.Count ? chain[i + 1] : obj;
            foreach (var k in kidsOf.GetValueOrDefault(a) ?? [])
                if (k != keep && !Off(k)) SceneGraph.SetActive(gms, k - 1, false);
        }
    }

    /// <summary>The path the game finds an object by: ROOT, its groups' names, its own (<paramref name="name"/>).</summary>
    static string PathOf(Dictionary<int, (string Name, uint Type, bool On)> ents, Dictionary<int, SceneGraph.Obj> by, int obj, string name)
    {
        var parts = new List<string> { name };
        for (int p = by[obj].Parent; p > 0; p = by[p].Parent) parts.Insert(0, ents[p - 1].Name);
        return "ROOT\\" + string.Join("\\", parts);
    }

    /// <summary>
    /// Each tent's break emitters (<see cref="TentDebris"/>), made of C02's switched-off emitters
    /// (<see cref="Spares"/>): set to C06's values, renamed so their paths are their own, left OFF
    /// (C06's are, 0x400) until a break switches them on, their groups woken. Returns, per tent, its
    /// emitters (object index, path) -- as many tents as the spares serve.
    /// </summary>
    static List<(int Obj, string Path)[]> ReuseDebris(LevelFile lv, int tents, Queue<int> spare)
    {
        var made = new List<(int, string)[]>();
        if (tents <= 0 || spare.Count < TentDebris.Length) return made;
        var ins = lv.ParsedPrp().Ins;
        var objs = SceneGraph.Walk(ins);
        var by = objs.ToDictionary(o => o.Index);
        var kidsOf = KidsOf(objs);
        var (gms, slack) = SceneGraph.GmsDecompress(lv.Get(".gms"));
        var buf = lv.Get(".buf");
        var ents = Entities(lv, gms);
        for (int t = 0; t < tents && spare.Count >= TentDebris.Length; t++)
        {
            var set = new (int, string)[TentDebris.Length];
            for (int k = 0; k < TentDebris.Length; k++)
            {
                int o = spare.Dequeue();
                if (!IsDebrisRun(ins, by[o].First)) throw new InvalidDataException($"object {o} is not an emitter run");
                SetDebrisValues(ins.GetRange(by[o].First, DebrisRun), TentDebris[k]);
                var name = $"Studio!Breakables!TentDebris_{t + 1:000}!{TentDebris[k].Name}";
                GmsEdit.Rename(gms, ref buf, o - 1, name);
                SceneGraph.SetActive(gms, o - 1, false);
                WakePath(gms, by, kidsOf, o);
                set[k] = (o, PathOf(ents, by, o, name));
            }
            made.Add(set);
        }
        lv.Set(".gms", SceneGraph.GmsCompress(gms, slack));
        lv.Set(".buf", buf);
        return made;
    }

    /// <summary>A tent's emitters to where it stands, turned with it (the stored yaw on each, as the game's flattened Tents_01 has it), less their C02 groups' offsets.</summary>
    static void PlaceDebris(List<PrpIns> ins, Dictionary<int, SceneGraph.Obj> by, (int Obj, string Path)[] set, double[] pos, double yaw)
    {
        var m = YawMatrix(yaw);
        for (int k = 0; k < set.Length && k < TentDebris.Length; k++)
        {
            var (p, r) = Arrays(ins, by[set[k].Obj]);
            var off = Turn(m, TentDebris[k].At);
            var o = Origin(ins, by, by[set[k].Obj]);
            if (p is { } pi) for (int q = 0; q < 3; q++) ins[pi + 1 + q].Num = (float)(pos[q] + off[q] - o[q]);
            if (r is { } ri) for (int n = 0; n < 9; n++) ins[ri + 1 + n].Num = (float)m[n];
        }
    }

    /// <summary>Paths added to an object's ShotActivate activate list (its first container).</summary>
    static void AddActivates(List<PrpIns> ins, int obj, List<string> paths)
    {
        if (paths.Count == 0) return;
        var shot = Controllers(ins, ObjAt(ins, obj)).FirstOrDefault(c => c.Name == Shot);
        if (shot.Name is null) return;
        int c1 = Enumerable.Range(shot.A, shot.B - shot.A).FirstOrDefault(j => ins[j].Op == PrpOp.Container, -1);
        if (c1 < 0) return;
        ins.InsertRange(c1 + 1 + (int)ins[c1].Num, paths.Select(p => new PrpIns(PrpOp.String) { Text = p }));
        ins[c1].Num += paths.Count;
    }

    /// <summary>
    /// MORE breakables than the template's groups (the author 2026-12-07: "research why we have a limit": the
    /// build could only CLAIM the 17 groups the template ships -- 6 barrels, 6 large vases, 5 small):
    /// each part of a template group (whole, remains, a vase's shadow; controllers and all) is copied
    /// over one of C02's switched-off props (<see cref="Spares"/>) -- its run replaced, its declaration
    /// made the part's twin (<see cref="GmsEdit.Twin"/>), its groups woken. Paths inside the copies
    /// point at the copies. Returns the hosts made; <paramref name="shortBy"/>: how many the spares
    /// could not serve.
    /// </summary>
    static List<Host> ReuseHosts(LevelFile lv, List<(Host T, int N)> plan, Queue<int> spare, out int shortBy)
    {
        var made = new List<Host>();
        shortBy = 0;
        if (plan.All(p => p.N <= 0)) return made;
        var ins = lv.ParsedPrp().Ins;
        var objs = SceneGraph.Walk(ins);
        var by = objs.ToDictionary(o => o.Index);
        var kidsOf = KidsOf(objs);
        var (gms, slack) = SceneGraph.GmsDecompress(lv.Get(".gms"));
        var buf = lv.Get(".buf");
        var ents = Entities(lv, gms);
        int serial = 0;
        var swaps = new List<(int Obj, List<PrpIns> Run)>();
        var sets = new List<(Host T, int W, int R, int Th, string ThName)>();
        foreach (var (t, n) in plan)
        {
            if (n <= 0) continue;
            var kids = new List<int> { t.WholeObj, t.RemainsObj };
            if (t.ThirdI >= 0) kids.Add(t.ThirdI + 1);
            kids.Sort();
            var names = kids.ToDictionary(k => k, k => ents.TryGetValue(k - 1, out var e) ? e.Name : "");
            // the group's path, from the whole's own ShotActivate / SaveStateCtrl (paths name the whole)
            string wholeName = names[t.WholeObj], prefix = "";
            foreach (var (_, ca, cb) in Controllers(ins, by[t.WholeObj]))
                for (int j = ca; j < cb && prefix.Length == 0; j++)
                    if (ins[j].Text is { } tx && tx.StartsWith("ROOT\\", StringComparison.Ordinal) && tx.EndsWith("\\" + wholeName, StringComparison.Ordinal)) prefix = tx[..^wholeName.Length];
            if (prefix.Length == 0) throw new InvalidDataException($"{t.Label}: no path to its whole in its own controllers");
            for (int c = 0; c < n; c++)
            {
                if (spare.Count < kids.Count) { shortBy += n - c; break; }
                serial++;
                var take = kids.ToDictionary(k => k, k => spare.Dequeue());
                var nn = kids.ToDictionary(k => k, k => $"Studio!Breakables!{t.Key}_{serial:000}!{names[k]}");
                var map = kids.ToDictionary(k => prefix + names[k], k => PathOf(ents, by, take[k], nn[k]));
                foreach (var k in kids)
                {
                    var rec = by[k];
                    if (rec.Kids != 0) throw new InvalidDataException($"{t.Label}: {names[k]} has children");
                    var run = new List<PrpIns>();
                    foreach (var x in ins.GetRange(rec.First, rec.End - rec.First))
                    {
                        var y = Copy(x);
                        if (y.Text is { } tx && map.TryGetValue(tx, out var to)) y.Text = to;
                        run.Add(y);
                    }
                    swaps.Add((take[k], run));
                    gms = GmsEdit.Twin(gms, ref buf, take[k] - 1, k - 1, nn[k]);
                    WakePath(gms, by, kidsOf, take[k]);
                }
                sets.Add((t, take[t.WholeObj], take[t.RemainsObj], t.ThirdI >= 0 ? take[t.ThirdI + 1] : -1, t.ThirdI >= 0 ? nn[t.ThirdI + 1] : ""));
            }
        }
        // the runs, the last one first, so each still stands where the walk above found it
        foreach (var (o, run) in swaps.OrderByDescending(x => by[x.Obj].First))
        {
            var rec = by[o];
            ins.RemoveRange(rec.First, rec.End - rec.First);
            ins.InsertRange(rec.First, run);
        }
        lv.Set(".gms", SceneGraph.GmsCompress(gms, slack));
        lv.Set(".buf", buf);
        objs = SceneGraph.Walk(ins);
        by = objs.ToDictionary(o => o.Index);
        var have = new HashSet<int>(Bounds.Blocks(ins).Select(b => b.PrimIdx));
        int? Prim(int obj) { var rec = by[obj]; for (int i = rec.First; i < rec.End; i++) if (have.Contains(i)) return i; return null; }
        foreach (var (t, w, r, th, thName) in sets)
        {
            var rem = by[r];
            var chest = Controllers(ins, rem).First(c => c.Name == Chest);
            int? snd = null;
            foreach (var (cn, ca, cb) in Controllers(ins, rem))
            {
                if (cn != "Audio_PlaySound") continue;
                for (int j = ca; j < cb; j++) if (ins[j].Op == PrpOp.Int32) { snd = j; break; }
                break;
            }
            var kidsList = new List<int> { w, r };
            if (th >= 0) kidsList.Add(th);
            made.Add(new Host
            {
                Created = true, Kids = kidsList, I = w - 1, Group = -1, Key = t.Key, Label = t.Label,
                WholeI = w - 1, WholePrim = t.WholePrim, WholePrimIdx = Prim(w)!.Value, WholeOn = false,
                RemainsPrimIdx = Prim(r), SoundIdx = snd, WholeObj = w, RemainsObj = r,
                ThirdPrimIdx = th >= 0 ? Prim(th) : null, ThirdI = th >= 0 ? th - 1 : -1, ThirdName = thName,
                Chest = [.. Enumerable.Range(chest.A, chest.B - chest.A).Where(j => ins[j].Op == PrpOp.Int32).Take(Items.Length)],
                Loot = new(t.Loot), On = true, Pos = [0, 0, 0],
            });
        }
        return made;
    }

    static bool HasController(List<PrpIns> ins, int obj, string name) => Controllers(ins, ObjAt(ins, obj)).Any(c => c.Name == name);

    /// <summary>Append controllers (complete name + object runs) to an object and count them in.</summary>
    static void AddControllers(List<PrpIns> ins, int obj, List<PrpIns> run, int count)
    {
        var rec = ObjAt(ins, obj);
        int ctl = SceneGraph.PropsEnd(ins, rec);
        var cs = Controllers(ins, rec);
        ins.InsertRange(cs.Count > 0 ? cs[^1].B + 1 : ctl + 1, run);
        ins[ctl].Num += count;
    }

    /// <summary>Remove an object's first controller of that name, returning its run (null if none).</summary>
    static List<PrpIns>? TakeController(List<PrpIns> ins, int obj, string name)
    {
        var rec = ObjAt(ins, obj);
        var c = Controllers(ins, rec).FirstOrDefault(x => x.Name == name);
        if (c.Name is null) return null;
        int from = c.A - 2, count = c.B - from + 1;
        var run = ins.GetRange(from, count);
        ins.RemoveRange(from, count);
        ins[SceneGraph.PropsEnd(ins, rec)].Num -= 1;
        return run;
    }

    /// <summary>Take every PropEffects target out of an object's ShotActivate activate list.</summary>
    static void DropEffects(List<PrpIns> ins, int obj)
    {
        var shot = Controllers(ins, ObjAt(ins, obj)).FirstOrDefault(c => c.Name == Shot);
        if (shot.Name is null) return;
        int c1 = Enumerable.Range(shot.A, shot.B - shot.A).FirstOrDefault(j => ins[j].Op == PrpOp.Container, -1);
        if (c1 < 0) return;
        for (int j = c1 + (int)ins[c1].Num; j > c1; j--)
            if (ins[j].Op == PrpOp.String && ins[j].Text is { } t && t.Contains("PropEffects!", StringComparison.Ordinal))
            {
                ins.RemoveAt(j);
                ins[c1].Num -= 1;
            }
    }

    /// <summary>Set an object's own position Y (its BOUNDING block's first Array(3)).</summary>
    static void SetY(List<PrpIns> ins, SceneGraph.Obj rec, double y)
    {
        if (Arrays(ins, rec).Pos is { } p) ins[p + 2].Num = (float)y;
    }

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
                if (!(nm.EndsWith("_Whole", StringComparison.OrdinalIgnoreCase) || nm.EndsWith("_Remains", StringComparison.OrdinalIgnoreCase)
                      || nm.EndsWith("_Destroyed", StringComparison.OrdinalIgnoreCase))) continue;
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
            // its DESTROYED stage (a tent's flattened canvas), from the library or the catalogue, by footprint.
            // ⚠ THE LIBRARY TOO, not only the catalogue: a mod's level carries its destroyed stage as an
            // entity of its own (LevelMod.Kit) and has no catalogue at all, so the launcher's bake of
            // EPIC2 never found it and every tent broke once and stayed standing (the author 2026-12-08: "tent
            // didnt work on epic2").
            string? destroyed = null;
            var dcands = lib.Where(x => x.Name.Equals(stem + "_Destroyed", StringComparison.OrdinalIgnoreCase)).Select(x => (x.Id, x.Size)).ToList();
            try
            {
                dcands.AddRange(IO.Catalogue.Load(assetsDir).Where(e => e.Name.Equals(stem + "_Destroyed", StringComparison.OrdinalIgnoreCase))
                                                            .Where(e => dcands.All(d => d.Id != e.Id)).Select(e => (e.Id, e.Size)));
            }
            catch { }
            if (dcands.Count > 0) destroyed = dcands.OrderBy(e => Math.Abs(e.Size[0] - w.Size[0]) + Math.Abs(e.Size[2] - w.Size[2])).First().Id;
            outl.Add(new Pair(w.Id, mate.Id, n == 1 ? $"{label} (breakable)" : $"{label} {n} (breakable)",
                              stem.Contains("tent", StringComparison.OrdinalIgnoreCase) ? TentSound : null, destroyed));
        }
        return outl;
    }

    /// <summary>breakables.apply_breakables: claim a group per dropped breakable. Returns the build log lines.</summary>
    /// <param name="terrainPrim">The built terrain's prim: the static entities of its group carry the destroyed tents' floors (<see cref="PlaceAsset.AppendAsset"/>); 0 = none.</param>
    public static List<string> Apply(LevelFile lv, List<Wanted> wanted, string? assetsDir = null, Dictionary<string, PlaceAsset.Source>? levels = null, int terrainPrim = 0)
    {
        var steps = new List<string>();
        if (wanted.Count == 0) return steps;
        var all = Hosts(lv);
        // ⚠ NO LIMIT (2026-12-07), and ⚠ NOTHING ADDED (2026-12-08, see GmsEdit): what the template's
        // groups cannot carry -- more breakables, every tent's emitters -- is MADE of C02's switched-off
        // world, before anything is claimed (the copies are of untouched groups)
        var (spareEm, spareGeo) = Spares(lv);
        {
            var plan = new List<(Host T, int N)>();
            var need = wanted.Where(x => x.Pair is null).GroupBy(x => x.Key).ToDictionary(g => g.Key, g => g.Count());
            foreach (var (key, n) in need)
                if (all.Where(h => h.Key == key).ToList() is { Count: > 0 } have && n > have.Count) plan.Add((Model(have), n - have.Count));
            // a tent wants a group with a third child (its destroyed stage); those the plain ones leave
            int free3 = all.Where(h => h.ThirdPrimIdx is not null && h.ThirdName.Length > 0).GroupBy(h => h.Key)
                           .Sum(g => Math.Max(0, g.Count() - need.GetValueOrDefault(g.Key)));
            int tents = wanted.Count(x => x.Pair is not null);
            var with3 = all.Where(h => h.ThirdPrimIdx is not null && h.ThirdName.Length > 0 && h.SoundIdx is not null).ToList();
            var large = with3.Where(h => h.Key.Contains("Large", StringComparison.OrdinalIgnoreCase)).ToList();
            if (tents > free3 && with3.Count > 0) plan.Add((Model(large.Count > 0 ? large : with3), tents - free3));
            try
            {
                var made = ReuseHosts(lv, plan, spareGeo, out int shortBy);
                if (made.Count > 0) steps.Add($"{made.Count} more breakable{(made.Count == 1 ? "" : "s")} made of C02's switched-off props (the template ships {all.Count})");
                if (shortBy > 0) steps.Add($"⚠ {shortBy} breakable{(shortBy == 1 ? "" : "s")} could not be made: C02 has no switched-off props left to make them of");
                // the template's groups read again: the copies moved the instructions they were found at
                if (made.Count > 0)
                {
                    var taken = made.SelectMany(m => m.Kids).ToHashSet();
                    all = [.. Hosts(lv).Where(h => !taken.Contains(h.WholeObj) && !taken.Contains(h.RemainsObj)), .. made];
                }
            }
            catch (Exception e) { steps.Add("⚠ could not make more breakables: " + e.Message); }
        }
        // the tents' break effect (C06's four emitters each): made before anything below reads the level
        var debris = new List<(int Obj, string Path)[]>();
        int tentCount = wanted.Count(x => x.Pair is not null);
        if (tentCount > 0)
        {
            try
            {
                debris = ReuseDebris(lv, tentCount, spareEm);
                if (debris.Count < tentCount) steps.Add($"⚠ {tentCount - debris.Count} tent{(tentCount - debris.Count == 1 ? "" : "s")} break without the game's dust and splinters: C02 has no switched-off emitters left to make them of");
            }
            catch (Exception e) { steps.Add("⚠ the tents break without the game's dust and splinters: " + e.Message); }
        }
        int debrisNext = 0, withFx = 0;
        var wholeFx = new List<(int Obj, List<string> Paths)>();   // wholes whose break switches a tent's emitters on
        var prm = lv.Get(".prm");
        var oct = (byte[])lv.Get(".oct").Clone();
        Oct.Index? index = null;
        try { index = new Oct.Index(oct, Oct.Walk(oct, Oct.FirstRecord(prm))); } catch { }
        var primBox = Prm.PrimHeadersAll(prm).ToDictionary(kv => kv.Key, kv => Enumerable.Range(0, 6).Select(i => (double)LE32.F(prm, kv.Value.Off + 32 + i * 4)).ToArray());
        var ins = lv.ParsedPrp().Ins;
        var objs = SceneGraph.Walk(ins);
        var by = objs.ToDictionary(o => o.Index);
        var kidsOf = KidsOf(objs);
        var (gms, slack) = SceneGraph.GmsDecompress(lv.Get(".gms"));
        var used = new HashSet<int>();
        int done = 0, moved = 0;
        var missing = new Dictionary<string, int>();
        int staged = 0, single = 0, carried = 0;
        var meshNotes = new List<string>();
        // (the remains, the path of what its break switches on, its own path, that object, whether the
        // chest moves there -- not when it is a carrier's remains, which has a chest of its own)
        var stage2 = new List<(int RemainsObj, string Destroyed, string Remains, int ThirdObj, bool MoveChest, List<string> Fx)>();
        var needSound = new List<(int Obj, int Sound)>();   // objects that get an Audio_PlaySound if they have none
        var noEffect = new List<int>();                     // wholes whose PropEffects target is taken out

        // ── the destroyed tents' FLOORS: what their loot lands on (see PlaceAsset.AppendAsset) ──
        // A static entity of the terrain's group -- the hosts placed props take (TerrainPass.FreeHosts),
        // one switched OFF, as the game's Tent_Destroyed is at load, with a static-tree entry that can be
        // found and moved, under groups that turn nothing (so the build's yaw matrix turns its mesh as
        // it turns the drawn stage), not one this build made a breakable of. Placed props switched
        // theirs on, so they are never offered here.
        var mats = Bounds.Matrices(ins);
        var floorHosts = new Queue<(int Obj, int[] PosIdx, int PrimIdx, int Prim, double[] Authored)>();
        uint floorCtl = 0;
        var floorWhy = new Dictionary<string, int>();     // why the terrain group's entities were not taken
        void Why(string k) => floorWhy[k] = floorWhy.GetValueOrDefault(k) + 1;
        if (terrainPrim != 0 && index is not null)
        {
            try
            {
                var madeKids = all.Where(x => x.Created).SelectMany(x => x.Kids).ToHashSet();
                foreach (var fh in TerrainPass.FreeHosts(lv, terrainPrim, [0, 0, 0]))
                {
                    if (fh.Prim <= 0) { Why("no mesh"); continue; }
                    if (fh.Active) { Why("switched on"); continue; }
                    // ⚠ a prim a prop took over IN PLACE (its header rewritten) spends every entity
                    // sharing it for PROPS -- but the others are off, and their static entries are where
                    // they were authored: found with the prim's bounds from before (EPIC2: 253 of the
                    // group's 299 entities share the few prims its props took, and it got no floor)
                    double[] authored;
                    if (lv.HijackedPrims.Contains(fh.Prim))
                    {
                        if (!lv.HijackedBoxes.TryGetValue(fh.Prim, out var hb)) { Why("a prop's"); continue; }
                        authored = Oct.WorldBox(ins, fh.PosIdx, fh.PrimIdx, hb, mats);
                        if (Oct.Match(index, authored, null, lv.ClaimedOct) is null) { Why("not in the static trees"); continue; }
                    }
                    else
                    {
                        if (!fh.Static) { Why("not in the static trees"); continue; }
                        authored = Oct.WorldBox(ins, fh.PosIdx, fh.PrimIdx, prm, fh.Prim, mats);
                    }
                    if (SceneGraph.OwnerObject(objs, fh.PrimIdx) is not { } fo || madeKids.Contains(fo.Index)) { Why("a breakable's"); continue; }
                    if (Arrays(ins, fo).Rot is null) { Why("no rotation"); continue; }
                    if (!UnturnedAbove(ins, by, fo.Index)) { Why("under a turned group"); continue; }
                    floorHosts.Enqueue((fo.Index, fh.PosIdx, fh.PrimIdx, fh.Prim, authored));
                }
                var tb = Bounds.Blocks(ins).FirstOrDefault(b => b.Prim == terrainPrim);
                if (tb.Pos is not null && SceneGraph.OwnerObject(objs, tb.PrimIdx) is { } trec) floorCtl = SceneGraph.ReadField(gms, trec.Index - 1, SceneGraph.ControlOff);
            }
            catch (Exception e) { floorHosts.Clear(); Why("error: " + e.Message); }
        }
        else Why(terrainPrim == 0 ? "no terrain" : "no static trees");
        var ents0 = Entities(lv, gms);
        int floors = 0, floorless = 0;
        // A floor to where its stage is drawn: the stage stands at the tent lifted LootLift, turned by the
        // build's yaw matrix under a default child matrix (E = M·S), and its mesh is lowered as much;
        // the floor's mesh is the same lowered one, so the host takes the same point and the same yaw.
        // Its static entry is moved to that box, it is switched OFF (the terrain's control word
        // otherwise, as a placed prop's), renamed so its path is its own, and that path is returned
        // for the break that shows the destroyed stage to switch it on with it.
        string? Floor(int fprim, List<int> fdescs, double[] pos, double yaw, List<(int Prim, List<int> Coll)> meshes)
        {
            if (fprim == 0 || fdescs.Count == 0) return null;
            var pf = lv.Get(".prm");
            var (foff, _) = Prm.PrimHeadersAll(pf)[fprim];
            double[] fbb = [.. Enumerable.Range(0, 6).Select(i => (double)LE32.F(pf, foff + 32 + i * 4))];
            double[] at = [pos[0], pos[1] + LootLift, pos[2]];
            var yb = YawBox(fbb, yaw);
            double[] now = [at[0] + yb[0], at[1] + yb[1], at[2] + yb[2], at[0] + yb[3], at[1] + yb[4], at[2] + yb[5]];
            while (floorHosts.Count > 0)
            {
                var fh = floorHosts.Dequeue();
                if (Oct.Relocate(oct, index!, fh.Authored, now, lv.ClaimedOct) is null) continue;
                ins[fh.PrimIdx].Num = fprim;
                var origin = Origin(ins, by, by[fh.Obj]);
                for (int k = 0; k < 3; k++) ins[fh.PosIdx[k]].Num = (float)(at[k] - origin[k]);
                var m = YawMatrix(yaw);
                if (Arrays(ins, by[fh.Obj]).Rot is { } ri) for (int n = 0; n < 9; n++) ins[ri + 1 + n].Num = (float)m[n];
                uint ctl = floorCtl != 0 ? floorCtl : SceneGraph.ReadField(gms, fh.Obj - 1, SceneGraph.ControlOff);
                SceneGraph.WriteField(gms, fh.Obj - 1, SceneGraph.ControlOff, ctl | SceneGraph.Deactivated);
                SceneGraph.WriteField(gms, fh.Obj - 1, SceneGraph.PrimitiveOff, (uint)fprim);
                WakePath(gms, by, kidsOf, fh.Obj);
                var name = $"Studio!Breakables!TentFloor_{++floors:000}";
                var buf = lv.Get(".buf");
                GmsEdit.Rename(gms, ref buf, fh.Obj - 1, name);
                lv.Set(".buf", buf);
                meshes.Add((fprim, fdescs));
                return PathOf(ents0, by, fh.Obj, name);
            }
            floorless++;
            return null;
        }
        // the template's own kinds first, so a tent never takes the last vase someone placed
        foreach (var w in wanted.OrderBy(x => x.Pair is null ? 0 : 1))
        {
            Host? h;
            if (w.Pair is { } pair)
            {
                // a tent is a vase with other meshes and another sound: it claims a group of any kind.
                // ⚠ A GROUP WITH A THIRD CHILD FIRST (a vase's shadow): that is where the DESTROYED tent
                // is drawn, and without one the tent can only break once. It used to take the kind with
                // the most groups left -- a barrel's, once the vases were gone -- and that tent's
                // collapsed remains then stood there solid for good (the author 2026-12-07: "sometimes you cant
                // even break the tent fully"). Then one whose remains has a sound to retune.
                h = all.Where(c => !used.Contains(c.I))
                       .OrderByDescending(c => (c.ThirdPrimIdx is not null && c.ThirdName.Length > 0 ? 2 : 0) + (pair.Sound is not null && c.SoundIdx is not null ? 1 : 0))
                       .ThenBy(c => c.Created).ThenBy(c => c.I).FirstOrDefault();
            }
            else h = all.Where(c => c.Key == w.Key && !used.Contains(c.I)).OrderBy(c => c.Created).ThenBy(c => c.I).FirstOrDefault();
            if (h is null) { var mk = w.Pair?.Label ?? w.Key; missing[mk] = missing.GetValueOrDefault(mk) + 1; continue; }
            used.Add(h.I);
            Place(ins, by, h, w.Pos, w.Yaw);
            if (!h.Created) { SceneGraph.SetActive(gms, h.I, true); WakePath(gms, by, kidsOf, h.Group); }
            SceneGraph.SetActive(gms, h.WholeI, true);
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
                        var shot = Controllers(ins, by[h.WholeObj]).FirstOrDefault(c => c.Name == Shot);
                        var remainsName = RemainsName(lv, gms, h);
                        string? remainsPath = Enumerable.Range(shot.A, Math.Max(0, shot.B - shot.A)).Select(j => ins[j].Text)
                            .FirstOrDefault(t => t is not null && t.EndsWith("\\" + remainsName, StringComparison.Ordinal));
                        string? da = pr.DestroyedAsset;
                        if (da is not null && !Directory.Exists(Path.Combine(assetsDir, "entities", da)))
                        {
                            if (IO.Catalogue.Load(assetsDir).FirstOrDefault(e => e.Id == da) is { } ce) IO.Catalogue.Import(assetsDir, ce, levels);
                            else da = null;
                        }
                        // WHERE THE DESTROYED STAGE IS DRAWN: the group's third child (a vase's shadow), or
                        // -- a barrel's group has none -- the remains of a SECOND free group moved onto the
                        // tent ("carrier"): a ShotActivate target is a path, it need not be in the same
                        // group. Without either the tent breaks once and drops its loot at that break
                        // (the author 2026-12-07: "still drops coin on first breakdown even tho coins are only
                        // supposed too drop on the last breakdown" -- EPIC2: 6 tents, 3 vase groups free).
                        Host? carrier = null; string? carrierPath = null;
                        bool ownThird = da is not null && h.ThirdPrimIdx is not null && h.ThirdName.Length > 0 && remainsPath is not null;
                        if (da is not null && !ownThird && remainsPath is not null)
                            foreach (var cand in all.Where(x => !used.Contains(x.I) && x.RemainsPrimIdx is not null && x.Chest.Count > 0)
                                                    .OrderBy(x => x.ThirdPrimIdx is null ? 0 : 1).ThenBy(x => x.Created).ThenBy(x => x.I))
                            {
                                var cshot = Controllers(ins, by[cand.WholeObj]).FirstOrDefault(x => x.Name == Shot);
                                var cname = RemainsName(lv, gms, cand);
                                carrierPath = Enumerable.Range(cshot.A, Math.Max(0, cshot.B - cshot.A)).Select(j => ins[j].Text)
                                    .FirstOrDefault(t => t is not null && t.EndsWith("\\" + cname, StringComparison.Ordinal));
                                if (carrierPath is not null) { carrier = cand; break; }
                            }
                        bool twoStage = ownThird || carrier is not null;
                        if (da is null) meshNotes.Add($"{pr.Label}: no \"_Destroyed\" mesh in the library or the catalogue, so it breaks once and its remains stay standing");
                        // ⚠ THE GAME'S BREAK EFFECT: C06's four emitters, here, switched on by EVERY break --
                        // C06's Tent_Whole and Tent_Remains both name Tents_01 among what they activate
                        List<string> fx = [];
                        if (debrisNext < debris.Count)
                        {
                            var set = debris[debrisNext++];
                            PlaceDebris(ins, by, set, w.Pos, w.Yaw);
                            fx = [.. set.Select(d => d.Path)];
                            wholeFx.Add((h.WholeObj, fx));
                            withFx++;
                        }

                        var meshes = new List<(int Prim, List<int> Coll)>();
                        var whole = PlaceAsset.AppendAsset(lv, assetsDir, pr.WholeAsset, levels);
                        ins[h.WholePrimIdx].Num = whole.Prim;
                        meshes.Add((whole.Prim, whole.CollDescs));
                        if (h.RemainsPrimIdx is { } rpi)
                        {
                            // ⚠ ONE STAGE ONLY WHEN NOTHING CAN CARRY A SECOND (every group taken): the remains
                            // IS the destroyed tent, so it still ends up flat instead of standing collapsed and
                            // unbreakable. Lifted like the destroyed stage below, for its loot.
                            bool flat = !twoStage && da is not null;
                            var rm = PlaceAsset.AppendAsset(lv, assetsDir, flat ? da! : pr.RemainsAsset, levels, flat ? LootLift : 0, catchLoot: flat);
                            ins[rpi].Num = rm.Prim;
                            meshes.Add((rm.Prim, rm.CollDescs));
                            if (flat)
                            {
                                SetY(ins, by[h.RemainsObj], Lifted(ins, by, h, h.RemainsObj, w.Pos, LootLift)); single++;
                                // its floor switched on by the one break there is (the whole's)
                                if (Floor(rm.FloorPrim, rm.FloorDescs, w.Pos, w.Yaw, meshes) is { } fp1) wholeFx.Add((h.WholeObj, [fp1]));
                            }
                        }
                        // ⚠ SOLID WHEN BROKEN: the claimed remains is a vase's / barrel's shards, whose control
                        // word carries 0x8 (walk-through) -- C06's tent stages do not (the author 2026-12-07: "it
                        // looses collition when broken")
                        GmsEdit.SolidStage(gms, h.RemainsObj - 1, h.RemainsObj - 1);
                        if (pr.Sound is { } snd && h.SoundIdx is { } si) ins[si].Num = snd;
                        // a barrel's remains has no Audio_PlaySound to retune: one is added after this loop
                        else if (pr.Sound is { } snd2) needSound.Add((h.RemainsObj, snd2));
                        // ⚠ NOT THE CLAIMED GROUP'S BREAK EFFECT. It is the wrong thing whichever it is: a
                        // vase's (PropEffects!Vase_Large_Breaking) throws pottery shards, a barrel's
                        // (Breaking_Barrels) throws six barrel staves AND carries a Sound object -- the
                        // barrel noise the author heard (2026-12-07). The game's tent fires its own dust and
                        // splinter emitters (C06's Tents_01: made for it, fx above); its sound is its own
                        // Audio_PlaySound, which this tent has. Taken out after this loop (it moves indices).
                        noEffect.Add(h.WholeObj);
                        // as tough as the game's tent: whole 35 (a vase is 10), remains 55
                        var fl = Enumerable.Range(shot.A, Math.Max(0, shot.B - shot.A)).Where(j => ins[j].Op == PrpOp.Float32).ToList();
                        if (fl.Count >= 2) { ins[fl[0]].Num = 35; ins[fl[1]].Num = 15; }
                        // the second stage: the DESTROYED tent, off until the remains is broken; the remains
                        // gets a ShotActivate of its own (inserted after this loop, so no index here moves)
                        if (twoStage)
                        {
                            var dest = PlaceAsset.AppendAsset(lv, assetsDir, da!, levels, LootLift, catchLoot: true);
                            meshes.Add((dest.Prim, dest.CollDescs));
                            // its floor switched on by the second break, with the stage itself (a new list:
                            // fx is the whole's too)
                            List<string> fx2 = Floor(dest.FloorPrim, dest.FloorDescs, w.Pos, w.Yaw, meshes) is { } fp2 ? [.. fx, fp2] : fx;
                            // ⚠ THE LOOT POPS FROM THIS OBJECT'S POSITION (ZItemChest::PopItem), and the
                            // shadow it was sat on is at the ground -- a small vase's 4.8 BELOW it -- so the
                            // coins came out under the flattened canvas or under the world. The game's tent
                            // keeps its chest 90 up and the canvas solid, so they drop onto the canvas:
                            // the object goes up, the mesh down (LootLift), and the canvas gets collision.
                            if (carrier is { } cr)
                            {
                                used.Add(cr.I);
                                Place(ins, by, cr, w.Pos, w.Yaw);
                                if (!cr.Created) { SceneGraph.SetActive(gms, cr.I, true); WakePath(gms, by, kidsOf, cr.Group); }
                                SceneGraph.SetActive(gms, cr.WholeI, false);     // only its remains is used
                                ins[cr.RemainsPrimIdx!.Value].Num = dest.Prim;
                                GmsEdit.SolidStage(gms, cr.RemainsObj - 1, cr.RemainsObj - 1);
                                SetY(ins, by[cr.RemainsObj], Lifted(ins, by, cr, cr.RemainsObj, w.Pos, LootLift));
                                // the loot is the carrier's chest now; the tent's own remains drops nothing
                                for (int n = 0; n < cr.Chest.Count; n++)
                                    if (ins[cr.Chest[n]].Op == PrpOp.Int32) ins[cr.Chest[n]].Num = w.Loot.GetValueOrDefault(Items[n].Key);
                                for (int n = 0; n < h.Chest.Count; n++)
                                    if (ins[h.Chest[n]].Op == PrpOp.Int32) ins[h.Chest[n]].Num = 0;
                                if (pr.Sound is { } cs2) { if (cr.SoundIdx is { } csi) ins[csi].Num = cs2; else needSound.Add((cr.RemainsObj, cs2)); }
                                stage2.Add((h.RemainsObj, carrierPath!, remainsPath!, cr.RemainsObj, false, fx2));
                                carried++;
                            }
                            else
                            {
                                ins[h.ThirdPrimIdx!.Value].Num = dest.Prim;
                                // a SHADOW's declaration is not a mesh stage's (bare control word, a transform
                                // offset at +0x08): it takes the remains' -- as C06's Tent_Destroyed has it
                                GmsEdit.SolidStage(gms, h.ThirdI, h.RemainsObj - 1);
                                SetY(ins, by[h.ThirdI + 1], Lifted(ins, by, h, h.ThirdI + 1, w.Pos, LootLift));
                                SceneGraph.SetActive(gms, h.ThirdI, false);
                                stage2.Add((h.RemainsObj, remainsPath![..(remainsPath!.LastIndexOf('\\') + 1)] + h.ThirdName, remainsPath!, h.ThirdI + 1, true, fx2));
                                // the shadow has no sound of its own: the game's Tent_Destroyed plays the tent's
                                if (pr.Sound is { } ts) needSound.Add((h.ThirdI + 1, ts));
                            }
                            staged++;
                        }
                        // their own collision -- the claimed whole's record as the template, shaped round
                        // each: the COLLAPSED tent is solid too (the author 2026-12-02: "i can walk frouh the
                        // tent once i hit it once whitch is wrong"; a vase's remains are shards, no record),
                        // and the destroyed canvas, which the loot lands on
                        var p2 = lv.Get(".prm");
                        var (t2, _) = Prm.Toc(p2);
                        uint donor = LE32.U(p2, Prm.Chunk(p2, t2, h.WholePrim, 64)!.Value + 28);
                        foreach (var (prim, coll) in meshes)
                        {
                            int po = Prm.Chunk(p2, t2, prim, 64)!.Value;
                            LE32.PutU(p2, po + 28, donor);
                            if (coll.Count > 0 && donor != 0) oct = Coll.OwnRecord(p2, oct, prim, coll);
                            else LE32.PutU(p2, po + 28, 0);
                        }
                        lv.Set(".prm", p2);
                        bbAs = whole.BBox;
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
            // a made one keeps its C02 prop's static-tree entry where it was: the game's breakables are
            // in no static tree (their parts collide by their control bits, as a made one's twins do)
            if (!h.Created && index is not null && primBox.TryGetValue(h.WholePrim, out var bb))
            {
                double[] was = [h.Pos[0] + bb[0], h.Pos[1] + bb[1], h.Pos[2] + bb[2], h.Pos[0] + bb[3], h.Pos[1] + bb[4], h.Pos[2] + bb[5]];
                var nb = bbAs is not null ? YawBox(bbAs, w.Yaw) : bb;
                double[] now = [w.Pos[0] + nb[0], w.Pos[1] + nb[1], w.Pos[2] + nb[2], w.Pos[0] + nb[3], w.Pos[1] + nb[4], w.Pos[2] + nb[5]];
                try { if (Oct.Relocate(oct, index, was, now, lv.ClaimedOct) is not null) moved++; } catch { }
            }
            done++;
        }
        // ── edits that move instructions: each re-walks, so nothing read earlier is relied on ──
        foreach (var obj in noEffect) DropEffects(ins, obj);
        foreach (var (obj, paths) in wholeFx) AddActivates(ins, obj, paths);
        foreach (var (remObj, destroyedPath, remainsPath, thirdObj, moveChest, fx) in stage2)
        {
            // the remains' own ShotActivate: what the second break switches on (the destroyed stage and
            // the tent's emitters again, as C06's Tent_Remains) and off
            AddControllers(ins, remObj,
            [
                new PrpIns(PrpOp.String) { Text = Shot }, new PrpIns(PrpOp.BeginObject),
                new PrpIns(PrpOp.Bool) { Num = 1 }, new PrpIns(PrpOp.String) { Text = "" }, new PrpIns(PrpOp.Int8) { Num = 0 },
                new PrpIns(PrpOp.Container) { Num = 1 + fx.Count }, new PrpIns(PrpOp.String) { Text = destroyedPath },
                .. fx.Select(p => new PrpIns(PrpOp.String) { Text = p }),
                new PrpIns(PrpOp.Container) { Num = 1 }, new PrpIns(PrpOp.String) { Text = remainsPath },
                new PrpIns(PrpOp.Float32) { Num = 55 }, new PrpIns(PrpOp.Float32) { Num = 15 },
                new PrpIns(PrpOp.EndObject),
                // as the game's Tent_Remains and the vase's whole have it: a save made after the first
                // break, loaded, keeps the second one done (or not) instead of standing the tent back up
                new PrpIns(PrpOp.String) { Text = "SaveStateCtrl" }, new PrpIns(PrpOp.BeginObject),
                new PrpIns(PrpOp.String) { Text = "ShotActivateTriggered" }, new PrpIns(PrpOp.String) { Text = "TriggerShotActivate" },
                new PrpIns(PrpOp.Bool) { Num = 0 },
                new PrpIns(PrpOp.Container) { Num = 1 }, new PrpIns(PrpOp.String) { Text = remainsPath },
                new PrpIns(PrpOp.EndObject),
            ], 2);
            // ⚠ THE LOOT DROPS AT THE LAST BREAK, as a shipped tent's does: ZItemChest pops on the
            // Activate its OWN object receives (or an ExplosionSplash / ProjectileHit on it), so a chest
            // left on the remains pops at the first break. It goes to the destroyed stage.
            if (moveChest && TakeController(ins, remObj, Chest) is { } chest) AddControllers(ins, thirdObj, chest, 1);
        }
        foreach (var (obj, snd) in needSound)
            if (!HasController(ins, obj, "Audio_PlaySound"))
                AddControllers(ins, obj,
                [
                    new PrpIns(PrpOp.String) { Text = "Audio_PlaySound" }, new PrpIns(PrpOp.BeginObject),
                    new PrpIns(PrpOp.Int32) { Num = snd }, new PrpIns(PrpOp.String) { Text = "Activate" }, new PrpIns(PrpOp.String) { Text = "Deactivate" },
                    new PrpIns(PrpOp.Bool) { Num = 0 }, new PrpIns(PrpOp.EndObject),
                ], 1);
        lv.Set(".gms", SceneGraph.GmsCompress(gms, slack));
        lv.Set(".oct", oct);
        steps.Add($"{done} breakable{(done == 1 ? "" : "s")} ({moved} solid where they stand)");
        if (staged > 0) steps.Add($"{staged} tent{(staged == 1 ? "" : "s")} break in two stages, as in the game (whole → collapsed, still solid → destroyed, loot onto the canvas)" + (carried > 0 ? $" — {carried} using a second breakable's group for the last stage" : ""));
        if (withFx > 0) steps.Add($"{withFx} tent{(withFx == 1 ? "" : "s")} throw the game's wood splinters, shards and dust at each break (C06's four emitters)");
        if (floors > 0) steps.Add($"{floors} destroyed tent{(floors == 1 ? "" : "s")} catch their coins: the canvas is in the static world too, the only collision dropped loot tests");
        if (floorless > 0) steps.Add($"⚠ {floorless} destroyed tent{(floorless == 1 ? "" : "s")}: the coins can fall through the canvas — the level has no switched-off static entity left by the terrain to carry {(floorless == 1 ? "its" : "their")} canvas in the static world ({floorHosts.Count} left; {(floorWhy.Count == 0 ? "the group has none" : string.Join(", ", floorWhy.Select(kv => $"{kv.Value} {kv.Key}")))})");
        if (single > 0) steps.Add($"⚠ {single} tent{(single == 1 ? "" : "s")} break{(single == 1 ? "s" : "")} in ONE stage, loot and all: the level has no breakable groups left to carry a second (fewer vases, barrels or tents in this level fixes it)");
        int pairs = wanted.Count(x => x.Pair is not null);
        if (pairs > 0) steps.Add($"{pairs} library breakable{(pairs == 1 ? "" : "s")} (tents) built on breakable groups");
        steps.AddRange(meshNotes.Select(n => "⚠ " + n));
        foreach (var (k, n) in missing) steps.Add($"⚠ {n} × {Label(k)}: the template has none of those to copy");
        return steps;
    }

    static string RemainsName(LevelFile lv, byte[] gms, Host h) =>
        Entities(lv, gms).TryGetValue(h.RemainsObj - 1, out var e) ? e.Name : "\u0000";

    /// <summary>
    /// A mesh's local box turned the way the GAME turns the mesh by the yaw matrix the build writes
    /// (<see cref="Turn"/>) -- it used to apply the nine as they stand, which swaps a long tent's
    /// footprint end for end (C06's: 437 × 497).
    /// </summary>
    static double[] YawBox(double[] bb, double yawDeg)
    {
        var m = YawMatrix(yawDeg);
        double[] lo = [1e30, 1e30, 1e30], hi = [-1e30, -1e30, -1e30];
        foreach (var x in new[] { bb[0], bb[3] }) foreach (var y in new[] { bb[1], bb[4] }) foreach (var z in new[] { bb[2], bb[5] })
                {
                    var v = Turn(m, [x, y, z]);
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

    /// <summary>A loot object from the document ({item: count}).</summary>
    public static Dictionary<string, int> LootOf(JsonNode? n) =>
        (n as JsonObject ?? []).Where(kv => Items.Any(i => i.Key == kv.Key)).ToDictionary(kv => kv.Key, kv => (int)PyStudio.N(kv.Value));
}
