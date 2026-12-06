using MiniNinjas.Mods;

namespace MiniNinjas.Studio.IO;

/// <summary>The rebuild steps around the terrain that decide what the engine draws.</summary>
/// <remarks>
/// The rebuild steps around the terrain that decide what the engine DRAWS (the author 2026-11-30: "still
/// load in level but cant see anything since we are probably outside the box borders"):
/// <list type="bullet">
/// <item>the sky dome hidden (rebuild_scene: set_types BACKDROP_TYPE off),</item>
/// <item>the ROOM grown around the terrain (bounds.set_bounds): the engine draws one room at a time,
/// found by the .rmi inside tree at the player's position -- past the room the template's designers
/// drew, the room list is empty and nothing is drawn,</item>
/// <item>the template's swim volumes neutralised and its rooms' INSIDE-BOUND volumes switched off
/// (water.install_water with no water): walk into one and the engine draws that empty room instead
/// of the ground you stand on.</item>
/// </list>
/// Ported from level_editor.py / bounds.py / water.py, same order as rebuild_scene runs them.
/// </remarks>
static class RoomPasses
{
    const uint BackdropType = 0x0010003F, InsideBoundType = 0x20001C, WaterBoxType = 0x2000D2, RoomType = 0x100021;

    /// <summary>level_editor.read_level: every entity's index, type and whether it is on.</summary>
    static List<(int I, uint Type, bool On, int Addr)> Entities(byte[] gms)
    {
        int table = LE32.I(gms, 0), count = LE32.I(gms, table);
        var outl = new List<(int, uint, bool, int)>();
        for (int i = 0; i < count; i++)
        {
            int decl = LE32.I(gms, table + 4 + i * 8), addr = 4 * (decl & 0xFFFFFF);
            if (addr + 0x60 > gms.Length) continue;
            outl.Add((i, LE32.U(gms, addr + 5 * 4), (LE32.U(gms, addr + 7 * 4) & SceneGraph.Deactivated) == 0, addr));
        }
        return outl;
    }

    /// <summary>The sky dome off (set_types [BACKDROP_TYPE], False). Returns how many.</summary>
    public static int HideBackdrop(LevelFile lv)
    {
        var (gms, slack) = SceneGraph.GmsDecompress(lv.Get(".gms"));
        int n = 0;
        foreach (var (_, type, _, addr) in Entities(gms))
        {
            if (type != BackdropType) continue;
            uint ctl = LE32.U(gms, addr + 7 * 4), want = ctl | SceneGraph.Deactivated;
            if (want != ctl) { LE32.PutU(gms, addr + 7 * 4, want); n++; }
        }
        if (n > 0) lv.Set(".gms", SceneGraph.GmsCompress(gms, slack));
        return n;
    }

    // ── room trees (.rmi) ───────────────────────────────────────────────────────────────────

    sealed class Volume { public uint Aligned, Room, Obj; public float[] Matrix = new float[9], Cen = new float[3], Pivot = new float[3], Half = new float[3]; }

    static (float[] Origin, float Scale, List<Volume> Vols) ReadTree(byte[] d)
    {
        int objoff = (int)LE32.U(d, 0);
        float[] origin = [LE32.F(d, 4), LE32.F(d, 8), LE32.F(d, 12)];
        float scale = LE32.F(d, 16);
        int n = Oct.ObjectCountAt(d, 0, objoff);
        var vols = new List<Volume>();
        var seen = new HashSet<int>();
        for (int i = 0; i < n; i++)
        {
            int off = (int)LE32.U(d, objoff + i * 16);
            if (off + 84 > d.Length) continue;
            if (!seen.Add(off)) continue;              // a real octree (the .rmc) lists a volume in every node it touches
            var v = new Volume { Aligned = LE32.U(d, off), Room = LE32.U(d, off + 0x4C), Obj = LE32.U(d, off + 0x50) };
            for (int k = 0; k < 9; k++) v.Matrix[k] = LE32.F(d, off + 4 + k * 4);
            for (int k = 0; k < 3; k++) { v.Cen[k] = LE32.F(d, off + 0x28 + k * 4); v.Pivot[k] = LE32.F(d, off + 0x34 + k * 4); v.Half[k] = LE32.F(d, off + 0x40 + k * 4); }
            vols.Add(v);
        }
        return (origin, scale, vols);
    }

    /// <summary>bounds.build: one root node holding every volume.</summary>
    static byte[] BuildTree(float[] origin, float scale, List<Volume> vols)
    {
        int n = vols.Count, objoff = 20 + 6;
        while (objoff % 4 != 0) objoff++;
        int first = objoff + 16 * n;
        var o = new byte[first + 84 * n];
        LE32.PutU(o, 0, (uint)objoff);
        for (int k = 0; k < 3; k++) LE32.PutF(o, 4 + k * 4, origin[k]);
        LE32.PutF(o, 16, scale);
        LE32.PutH(o, 20, (ushort)((Math.Min(n, 0xFFF) << 3) | 0x8000)); LE32.PutH(o, 22, 0); LE32.PutH(o, 24, 0);
        int Q(double v, int a) => Math.Max(0, Math.Min(0xFFFF, LE32.Round((v - origin[a]) * scale) + 0x8000));
        for (int i = 0; i < n; i++)
        {
            var v = vols[i]; int at = objoff + i * 16;
            LE32.PutU(o, at, (uint)(first + i * 84));
            for (int a = 0; a < 3; a++) { LE32.PutH(o, at + 4 + a * 2, (ushort)Q(v.Cen[a] - Math.Abs(v.Half[a]), a)); LE32.PutH(o, at + 10 + a * 2, (ushort)Q(v.Cen[a] + Math.Abs(v.Half[a]), a)); }
        }
        for (int i = 0; i < n; i++)
        {
            var v = vols[i]; int at = first + i * 84;
            LE32.PutU(o, at, v.Aligned);
            for (int k = 0; k < 9; k++) LE32.PutF(o, at + 4 + k * 4, v.Matrix[k]);
            for (int k = 0; k < 3; k++) { LE32.PutF(o, at + 0x28 + k * 4, v.Cen[k]); LE32.PutF(o, at + 0x34 + k * 4, v.Pivot[k]); LE32.PutF(o, at + 0x40 + k * 4, v.Half[k]); }
            LE32.PutU(o, at + 0x4C, v.Room); LE32.PutU(o, at + 0x50, v.Obj);
        }
        return o;
    }

    /// <summary>
    /// bounds.set_bounds: the room the terrain stands in gains a volume around the whole terrain
    /// (margin 4000, height 8000 above its top). Only the INSIDE tree -- the .rmc is collision.
    /// </summary>
    public static string SetBounds(LevelFile lv, double[] pos, double w, double d, double top, double margin = 4000.0, double height = 8000.0)
    {
        // ⚠ BOTH room trees (the author 2026-12-02, EPIC2: "when you walk too far out the terrain stops"):
        // the .rmi says which room is DRAWN, the .rmc which room's collision is TESTED. Only the .rmi
        // was ever grown (the Python editor too), so past the template's own room 3107 box in the .rmc
        // -- about 70 to 150 m round the spawn -- the player stood in another room and the terrain
        // bands (filed under room 3107's collision group) were no longer asked.
        var drawn = SetBoundsIn(lv, ".rmi", pos, w, d, top, margin, height);
        if (!lv.Order.Any(n => n.EndsWith(".rmc", StringComparison.OrdinalIgnoreCase))) return drawn;
        var tested = SetBoundsIn(lv, ".rmc", pos, w, d, top, margin, height);
        return drawn + "; collision rooms: " + tested;
    }

    static string SetBoundsIn(LevelFile lv, string ext, double[] pos, double w, double d, double top, double margin, double height)
    {
        if (!lv.Order.Any(n => n.EndsWith(ext, StringComparison.OrdinalIgnoreCase))) return "⚠ bounds: this level has no room tree";
        var (origin, scale, vols) = ReadTree(lv.Get(ext));
        if (vols.Count == 0) return "⚠ bounds: the room tree is empty";
        double Size(Volume v) => Math.Abs((double)v.Half[0] * v.Half[1] * v.Half[2]);
        var inside = vols.Where(v => Enumerable.Range(0, 3).All(a => Math.Abs(pos[a] - v.Cen[a]) <= Math.Abs(v.Half[a]))).ToList();
        if (inside.Count == 0) return "⚠ bounds: the terrain is not inside any of this scene's rooms";
        var biggest = vols.OrderByDescending(Size).First();
        var cand = inside.Where(v => v != biggest).ToList();
        if (cand.Count == 0) cand = inside;
        uint room = cand.OrderBy(Size).First().Room;
        double[] cen = [pos[0], pos[1] + (top + height) / 2.0, pos[2]];
        double[] half = [w / 2.0 + margin, (top + height) / 2.0 + margin, d / 2.0 + margin];
        var template = vols.FirstOrDefault(v => v.Room == room) ?? vols[0];
        var box = new Volume { Aligned = 1, Room = room, Obj = 0, Matrix = (float[])template.Matrix.Clone() };
        for (int a = 0; a < 3; a++) { box.Cen[a] = (float)cen[a]; box.Half[a] = (float)half[a]; }
        var keep = vols.Where(v => !(v.Room == room && v.Pivot.All(x => x == 0f) && Math.Abs(v.Cen[0] - pos[0]) < 1e-3 && Math.Abs(v.Cen[2] - pos[2]) < 1e-3)).ToList();
        // ⚠ the game tests collision ROOM BY ROOM: each room has its own group of static trees, and
        // only the room the player stands in is asked. The template's other rooms kept their volumes
        // on top of a big terrain, so walking into one switched rooms and the ground under the player
        // was no longer tested (the author 2026-12-02, EPIC2: "i fall frouh if i walk too far out"). Every
        // other room's volume that overlaps the terrain is moved far below the world (the world room,
        // the biggest, stays: it is the fallback outside every room).
        int movedRooms = 0;
        foreach (var v in keep)
        {
            if (v.Room == room || v == biggest) continue;
            bool overlaps = true;
            for (int a = 0; a < 3; a++)
                if (Math.Abs(v.Cen[a] - cen[a]) > Math.Abs(v.Half[a]) + half[a]) { overlaps = false; break; }
            if (!overlaps) continue;
            v.Cen[1] = -200000f;
            movedRooms++;
        }
        keep.Add(box);
        lv.Set(ext, BuildTree(origin, scale, keep));
        return $"bounds {2 * half[0]:0} × {2 * half[2]:0} (the room the level is drawn in now covers the terrain"
             + (movedRooms > 0 ? $"; {movedRooms} other room volume{(movedRooms == 1 ? "" : "s")} on it moved away)" : ")");
    }

    // ── water boxes and inside bounds ───────────────────────────────────────────────────────

    /// <summary>water.install_water with no water: swim volumes out of the way, inside bounds off.</summary>
    public static string NoWater(LevelFile lv)
    {
        var ins = lv.ParsedPrp().Ins;
        var objs = SceneGraph.Walk(ins);
        var by = objs.ToDictionary(o => o.Index);
        var (gms, slack) = SceneGraph.GmsDecompress(lv.Get(".gms"));
        var ents = Entities(gms);
        int boxes = 0;
        foreach (var e in ents.Where(x => x.Type == WaterBoxType))
        {
            if (!by.TryGetValue(e.I + 1, out var rec)) continue;
            int pe = SceneGraph.PropsEnd(ins, rec);
            int? posIdx = null; var floatsAfter = new List<int>(); bool seenInt = false;
            for (int j = rec.First; j < pe; j++)
            {
                var op = ins[j].Op;
                if (op == PrpOp.Array) { if ((int)ins[j].Num == 3 && posIdx is null) posIdx = j; }
                else if (op == PrpOp.Int32) seenInt = true;
                else if (op == PrpOp.Float32 && seenInt) floatsAfter.Add(j);
            }
            if (posIdx is null || floatsAfter.Count < 3) continue;
            for (int k = 0; k < 3; k++) ins[floatsAfter[k]].Num = 1.0f;
            var origin = WorldOrigin(ins, by, rec);
            double[] to = [0.0, -200000.0, 0.0];
            for (int k = 0; k < 3; k++) ins[posIdx.Value + 1 + k].Num = (float)(to[k] - origin[k]);
            boxes++;
        }
        int off = 0;
        foreach (var e in ents.Where(x => x.Type == InsideBoundType && x.On))
        {
            SceneGraph.SetActive(gms, e.I, false);
            off++;
        }
        if (off > 0) lv.Set(".gms", SceneGraph.GmsCompress(gms, slack));
        return $"{boxes} template swim volume{(boxes == 1 ? "" : "s")} moved away, {off} room inside-bound{(off == 1 ? "" : "s")} off";
    }

    /// <summary>water._world_origin: the sum of the ancestors' positions.</summary>
    static double[] WorldOrigin(List<PrpIns> ins, Dictionary<int, SceneGraph.Obj> by, SceneGraph.Obj rec)
    {
        double[] o = [0, 0, 0];
        SceneGraph.Obj? anc = rec.Parent >= 0 && by.TryGetValue(rec.Parent, out var a0) ? a0 : null;
        while (anc is { } a)
        {
            int pe = SceneGraph.PropsEnd(ins, a);
            for (int j = a.First; j < pe; j++)
                if (ins[j].Op == PrpOp.Array && (int)ins[j].Num == 3)
                {
                    for (int k = 0; k < 3; k++) o[k] += ins[j + 1 + k].F;
                    break;
                }
            anc = a.Parent >= 0 && by.TryGetValue(a.Parent, out var p) ? p : null;
        }
        return o;
    }
}
