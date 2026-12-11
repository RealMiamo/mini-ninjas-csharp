using System.Text;

namespace MiniNinjas.Studio.IO;

/// <summary>
/// Editing the entries of a level's .gms in place. ⚠ NOTHING IS EVER ADDED: an extra object a build
/// needs is one of C02's own, switched off by the template, made a TWIN of the object it stands in
/// for (<see cref="GmsEdit.Twin"/>).
/// </summary>
/// <remarks>
/// ⚠ WHY (ninja.exe, 2026-12-08: oki crashed loading on the int3 at 0x4c7056 -- the room-tree check
/// that a room volume's room is a ZROOM). Every geom lives in ONE pool of 0x70-byte ZBaseGeoms, and
/// the level's files name geoms by their SLOT in it: a room volume's room and object (.rmi/.rmc
/// +0x4c/+0x50, handle = slot + 1, FUN_0045c0f0), the static tree's entries (.oct), every +0x18
/// record (0x70 × slot − 0x60). The slots are dealt out CLUSTER BY CLUSTER -- the 24-word censuses
/// at header +0x14, one per group in entry order, the ROOT's first -- and inside a census by its
/// word (the type's slot + 8 × block/256), then in entry order; slot 0 is reserved. (Checked on the
/// template: its eleven ZROOMs, one group's word 0, come out at slots 3102..3112 -- exactly the
/// handles 0xc1f..0xc29 its room trees hold.) So an entry ADDED as a child of the root -- counted in
/// the root's census, the first -- moved every later geom down a slot per entry: Builder 7's eight
/// tent emitters turned room handle 0xc23 into a ZCAMERA (type & 0xff = 3), and the load asserted.
/// Builder 6's created breakables did the same. A twin keeps its entry, type and block, so its
/// census word and slot -- and every other geom's -- stay where they are.
/// </remarks>
static class GmsEdit
{
    const int DeclSize = 0x40, XformOff = 0x08, XformSize = 16, InstanceOff = 0x30, Pool = 0x18;
    /// <summary>What is left of the 8-byte runtime area (CListUser::AddRuntimeMember's) when records are added: never below this.</summary>
    const uint RuntimeReserve = 4000;
    public const int BlockOff = 0x34;
    const uint RootOfGroup = 0x1000000, HasExtra = 0x80;
    const int DepthShift = 25;

    public static int Count(byte[] g) => LE32.I(g, LE32.I(g, 0));
    static uint Unk4(byte[] g, int e) => LE32.U(g, LE32.I(g, 0) + 8 + e * 8);

    static uint AddName(ref byte[] buf, string name)
    {
        var nb = new List<byte>(buf);
        int at = nb.Count;
        nb.AddRange(Encoding.Latin1.GetBytes(name)); nb.Add(0);
        while (nb.Count % 4 != 0) nb.Add(0);
        buf = [.. nb];
        return (uint)at;
    }

    /// <summary>A new name (.buf) for an entry -- a path to it is its ancestors' names and its own, so a unique one makes its path unique.</summary>
    public static void Rename(byte[] g, ref byte[] buf, int entry, string name) => SceneGraph.WriteField(g, entry, 0, AddName(ref buf, name));

    /// <summary>
    /// Make <paramref name="entry"/> (one of C02's switched-off objects) a twin of
    /// <paramref name="template"/>'s declaration -- same control word, prim, extra block, as the game
    /// has that object -- under its own new <paramref name="name"/> (.buf) and its own instance id.
    /// Its type and block must be the template's: they are its census word, so its pool slot. A twin
    /// with control bit 0x80 gets an EMPTY record of its own (see <see cref="EmptyRecord"/>); an
    /// extra block of its own (a local position [+ rotation]) is a copy at the end of the file.
    /// Returns the .gms, grown by that copy.
    /// </summary>
    public static byte[] Twin(byte[] g, ref byte[] buf, int entry, int template, string name)
    {
        if (SceneGraph.ReadField(g, entry, SceneGraph.TypeOff) != SceneGraph.ReadField(g, template, SceneGraph.TypeOff)
            || SceneGraph.ReadField(g, entry, BlockOff) != SceneGraph.ReadField(g, template, BlockOff))
            throw new InvalidOperationException($"entry {entry} cannot stand in for entry {template}: another type or block is another pool slot");
        int d = SceneGraph.DeclarationOffset(g, entry), src = SceneGraph.DeclarationOffset(g, template);
        var decl = g[src..(src + DeclSize)];

        LE32.PutU(decl, 0, AddName(ref buf, name));
        LE32.PutU(decl, InstanceOff, LE32.U(g, d + InstanceOff));

        var outg = g;
        // its own copy of the template's extra block when +0x08 is one (0x50 is the header's shared
        // zero block): WHOLE, up to the template's declaration, which it precedes -- 16 bytes (a
        // local position) or 64 (position + rotation); nothing in the declaration says which
        uint xs = LE32.U(decl, XformOff);
        if (xs >= 0x100 && xs + XformSize <= g.Length)
        {
            int gap = src - (int)xs;
            int size = gap >= XformSize && gap <= 0x100 && gap % 16 == 0 ? gap : XformSize;
            int at = (g.Length + 15) & ~15;
            outg = new byte[at + size];
            Buffer.BlockCopy(g, 0, outg, 0, g.Length);
            Buffer.BlockCopy(g, (int)xs, outg, at, size);
            LE32.PutU(decl, XformOff, (uint)at);
        }
        decl.CopyTo(outg, d);
        // ⚠ never the object's old record: its words are geoms picked for where it stood in C02
        LE32.PutU(outg, LE32.I(outg, 0) + 8 + entry * 8, (LE32.U(decl, SceneGraph.ControlOff) & HasExtra) != 0 ? EmptyRecord(outg) : 0);
        return outg;
    }

    /// <summary>
    /// Make an entity a SOLID, drawn mesh stage like <paramref name="like"/> (a tent's collapsed or
    /// destroyed stage, built on a vase's remains or shadow): its control word and +0x08 taken from
    /// <paramref name="like"/> minus bit 0x8, which every vase / barrel REMAINS carries and C06's
    /// Tent_Remains / Tent_Destroyed do not (0x2205f2 / 0x2305f2); the deactivated bit is the entity's
    /// own. The control word's LOW BYTE is the geom's collision bits (the prototype's
    /// ZBaseGeom::GetColiBits = lbz 0x3f, the low byte of m_lControl), so a vase's shadow (0x400: none
    /// at all) can only be solid with a new word. An empty record when 0x80 is newly set.
    /// </summary>
    public static void SolidStage(byte[] g, int entry, int like)
    {
        int d = SceneGraph.DeclarationOffset(g, entry), l = SceneGraph.DeclarationOffset(g, like);
        uint off = LE32.U(g, d + SceneGraph.ControlOff) & SceneGraph.Deactivated;
        uint ctl = (LE32.U(g, l + SceneGraph.ControlOff) & ~(0x8u | SceneGraph.Deactivated)) | off;
        LE32.PutU(g, d + SceneGraph.ControlOff, ctl);
        if (entry != like) LE32.PutU(g, d + XformOff, LE32.U(g, l + XformOff));
        int table = LE32.I(g, 0);
        if ((ctl & HasExtra) != 0 && Unk4(g, entry) == 0)
            LE32.PutU(g, table + 8 + entry * 8, EmptyRecord(g));
    }

    /// <summary>
    /// A new, EMPTY record at the end of the GMS +0x18 records; returns its index (an entry's unk4).
    /// </summary>
    /// <remarks>
    /// ⚠ READ OUT OF ninja.exe (2026-12-07: a load crashed on the int3 at 0x45c11b, ZBaseGeom handle
    /// index past the pool, because a record written here had no terminator). The +0x18 section is a
    /// <b>CListUser</b> buffer (RTTI of the vtable at 0x76b224; slot names from the prototype PDB):
    /// <list type="bullet">
    /// <item>the loader (0x458d38) copies <c>pool[0]</c> bytes from <c>pool + 4</c> into a buffer A and
    /// builds <c>CListUser(A)</c> (0x45d860): A[0] = words USED by records, A[1] = words of 16-byte
    /// nodes, A[2] = words of 8-byte runtime records, A[3] = -1;</item>
    /// <item>the records run from A[4] up to A[USED]; an entry's unk4 is the A-index of its record.
    /// Then come the two runtime areas: 8-byte units at A[USED] (A[2] words, AddRuntimeMember), and
    /// 16-byte nodes at A[USED + A[2]] (A[1] words). GetTotalBufferSize = USED + A[1] + A[2], which
    /// is exactly <c>pool[0] / 4</c>: a record added here takes its words from A[2];</item>
    /// <item>a record (ConvertOffsetsToRefs, 0x45ddc0) = word0 (0 on disk) then ZBaseGeom handles
    /// (offset form: <c>(w &amp; ~7) + 0x60 = 0x70 × index</c>; ZBaseGeom is 0x70 bytes), the LAST
    /// one with bit 0 set. <c>{0, 1}</c> is an empty one -- what AddRuntimeMember writes and what
    /// 2164 of C02's 2654 are. A record without the bit runs on into the next one.</item>
    /// </list>
    /// </remarks>
    static uint EmptyRecord(byte[] g)
    {
        int a = LE32.I(g, Pool) + 4;
        uint used = LE32.U(g, a), runtime = LE32.U(g, a + 8);
        const uint Len = 2;                        // even: the 8-byte area right after it stays aligned
        if (used % 2 != 0 || runtime < Len + RuntimeReserve || runtime % 2 != 0)
            throw new InvalidOperationException($"the level's entity record buffer is full (used {used}, runtime {runtime})");
        LE32.PutU(g, a + 4 * (int)used, 0);
        LE32.PutU(g, a + 4 * (int)used + 4, 1);
        LE32.PutU(g, a, used + Len);
        LE32.PutU(g, a + 8, runtime - Len);
        return used;
    }

    /// <summary>Every entry's pop count and group flag, derived from the PRP tree (gms_rebuild_flags).</summary>
    public static void RebuildFlags(byte[] g, List<SceneGraph.Obj> objs)
    {
        int table = LE32.I(g, 0);
        var kids = new Dictionary<int, int>();
        foreach (var ob in objs) kids[ob.Parent] = kids.GetValueOrDefault(ob.Parent) + 1;
        var path = new List<int> { 0 };
        foreach (var ob in objs.OrderBy(x => x.Index))
        {
            if (ob.Index == 0) continue;
            int idx = path.LastIndexOf(ob.Parent);
            if (idx < 0) throw new InvalidDataException($"object {ob.Index}: its parent is not on the path");
            int rd = path.Count - idx - 1;
            path.RemoveRange(idx + 1, path.Count - idx - 1);
            bool group = kids.GetValueOrDefault(ob.Index) > 0;
            int at = table + 4 + (ob.Index - 1) * 8;
            uint word = LE32.U(g, at);
            LE32.PutU(g, at, (word & 0x00FFFFFF) | ((uint)rd << DepthShift) | (group ? RootOfGroup : 0));
            if (group) path.Add(ob.Index);
        }
    }

    /// <summary>The sum of every cluster (must equal the entity count).</summary>
    public static long CensusTotal(byte[] g)
    {
        int at = LE32.I(g, 0x14), n = LE32.I(g, at); long t = 0;
        for (int k = 0; k < n * 24; k++) t += LE32.U(g, at + 4 + k * 4);
        return t;
    }
}
