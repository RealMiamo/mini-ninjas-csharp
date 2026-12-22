using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;

namespace MiniNinjas.Studio.IO;

/// <summary>
/// A level's .ANM, read straight from the file (no runtime capture) -- the decode the Python tools
/// verified against the game (scripts/python/anm_clip_decode.py, anm_fk_export.py; spec in
/// docs/formats/anm_format.md):
/// <list type="bullet">
/// <item>2132 clip NAMES ("anim:Category/Path#variant" strings, in order) and a HEADER per clip
/// (0x50 bytes: frames u16 @+2, fps u16 @+4, dataOff u32 @+0xc; the clip data starts at the end of
/// the header array + dataOff).</item>
/// <item>26 COLLECTIONS ("anmcol:animationdatabase#Ninja", ...), one per skeleton: what the game can ask a character to do
/// ("/Movement/Stand/Normal") and the clips it picks from. See <see cref="ReadSets"/>.</item>
/// <item>A clip: track count @+0x1c, tracks @+0x24 (0x14 each: rotTime, rotVal, posTime, posVal,
/// boneId -- boneId LAST), 'IdxT' bit-packed key times, smallest-3 rotation keys (decode_rot_key,
/// 100% vs the game), raw float positions. ⚠ Until 2026-12-15 the tracks were read from +0x38, one late: the
/// first one (GROUND, or the SPINE of a clip for the upper body only) was left out, and the row after the last was read as a
/// bone. That row is zero in most clips; in some it is one of the count @+0x20 rows of 12 bytes (time, value, number) that
/// follow: single numbers over time, for no bone (35 to 43; not used here).</item>
/// </list>
/// </summary>
sealed class AnmFile
{
    public readonly byte[] B;
    public readonly List<string> Names = [];
    public readonly int Toc, DataBase;
    /// <summary>Every clip a character has.</summary>
    public readonly Dictionary<string, List<int>> Collections = [];

    /// <summary>One clip the game may pick when a character does something.</summary>
    /// <param name="What">What they do: "/Movement/Run/Forward".</param>
    /// <param name="When">Bits 4 to 6: 1 = only with the weapon out, 2 = only with it put away, 0 = either way, when nothing
    /// above it in the list fits. The lowest bits: how often, against the others that fit.</param>
    public readonly record struct Use(string What, int Clip, int When)
    {
        public bool Armed => (When >> 4 & 7) == 1;
        public bool Unarmed => (When >> 4 & 7) == 2;
    }

    /// <summary>When the game plays a character's clips.</summary>
    public readonly Dictionary<string, List<Use>> Uses = [];

    public AnmFile(byte[] b)
    {
        B = b;
        foreach (Match m in Regex.Matches(Encoding.Latin1.GetString(b), "anim:([\\x20-\\x7e]{3,200})\\x00")) Names.Add(m.Groups[1].Value);
        Toc = FindToc(b, Names.Count);
        if (Toc < 0) throw new InvalidDataException("the clip headers could not be found in this .ANM");
        DataBase = Toc + Names.Count * 0x50;
        ReadSets();
    }

    /// <summary>
    /// What each character can do, and with which clips.
    /// </summary>
    /// <remarks>
    /// A block of kind 6, one per character: its name; the number of things it can do
    /// (n); its clips (clip &lt;&lt; 16 | when), each thing's in a row, the last of them with a low byte of 0; a 0; the number of
    /// things anybody can do (N); and N places, from n on in bytes, of where that thing's clips start (-1: not this one).
    /// Kind 7: the names of those N (u16 where in the text after the list, u16 which).
    /// ⚠ Until 2026-12-15 only the first n clips were read, and a third of Hiro's animations were missing.
    /// </remarks>
    void ReadSets()
    {
        var sets = new List<(string Name, int At, int End)>(); var what = new Dictionary<int, string>();
        string Text(int at) { int e = at; while (e < B.Length && B[e] != 0) e++; return Encoding.Latin1.GetString(B, at, e - at); }
        foreach (var (kind, o, stop) in Blocks(B))
            if (kind == 6) { var name = Text(o + 8); sets.Add((name[(name.IndexOf('#') + 1)..], (o + 8 + name.Length + 4) & ~3, stop)); }
            else if (kind == 7)
            {
                int n = (int)LE32.U(B, o + 8), text = o + 12 + n * 4;
                for (int i = 0; i < n && o + 12 + i * 4 < B.Length; i++) what[LE32.H(B, o + 14 + i * 4)] = Text(text + LE32.H(B, o + 12 + i * 4));
            }
        foreach (var (name, at, end) in sets)
        {
            uint W(int i) => LE32.U(B, at + i * 4);
            int words = (end - at) / 4, last = 1;
            // the clips end at a 0 whose next number counts exactly the rest of the block
            while (last + 1 < words && !(W(last) == 0 && W(last + 1) == words - last - 2)) last++;
            if (last + 1 >= words) throw new InvalidDataException($"the animations of {name} could not be read");
            var clips = new List<int>(); var uses = new List<Use>();
            for (int i = 1; i < last; i++) { int c = (int)(W(i) >> 16); if (c < Names.Count && !clips.Contains(c)) clips.Add(c); }
            for (int k = 0; k < words - last - 2; k++)
                for (uint i = W(last + 2 + k) / 4; i >= 1 && i < last; i++)         // (-1 is far past the end)
                {
                    uint u = W((int)i);
                    if (u >> 16 < Names.Count) uses.Add(new Use(what.GetValueOrDefault(k, ""), (int)(u >> 16), (int)(u & 0xFFFF)));
                    if ((u & 0xFF) == 0) break;
                }
            Collections[name] = clips; Uses[name] = uses;
        }
    }

    /// <summary>Where the block of a kind starts: the file is blocks (u32 kind, u32 size) from +0x10.</summary>
    static IEnumerable<(int Kind, int At, int End)> Blocks(byte[] b)
    {
        for (int o = 0x10; o + 8 <= b.Length;)
        {
            int kind = (int)LE32.U(b, o), size = (int)(LE32.U(b, o + 4) & 0x7FFFFFFF);
            if (size < 8 || o + (long)size > b.Length) yield break;
            yield return (kind, o, o + size);
            o += size;
        }
    }

    /// <summary>The clip headers, 0x3c into the block that holds the clips (kind 4; it starts with how many there are).</summary>
    /// <remarks>Until 2026-12-15 they were looked for by what they look like, and eight levels had none (C03, C07, C14, two bosses').</remarks>
    static int FindToc(byte[] b, int n)
    {
        var (_, at, end) = Blocks(b).FirstOrDefault(x => x.Kind == 4);
        return at > 0 && at + 0x3c + n * 0x50 < end && LE32.U(b, at + 8) == n ? at + 0x3c : -1;
    }

    public int Frames(int clip) => LE32.H(B, Toc + clip * 0x50 + 2);
    public int Fps(int clip) => Math.Max(1, (int)LE32.H(B, Toc + clip * 0x50 + 4));
    /// <summary>Where the clip's data starts; a few clips are listed twice with the same data.</summary>
    public int DataOff(int clip) => (int)LE32.U(B, Toc + clip * 0x50 + 0xc);

    /// <summary>What the game does at a frame of a clip: a number for what, and when (its "meta keys").</summary>
    /// <remarks>
    /// Up to the clip's count (u16 @+6), 8 bytes each (u32 what, u16 frame), from @+0x10 on in the clips' data.
    /// Known: 6 the sword comes out, 7 it goes away (in the boss moves with buttons to press; of the hat: on, off);
    /// 13 and 14 a blow starts and ends; 34 and 35 the sword's trail starts and ends.
    /// </remarks>
    public IEnumerable<(int What, int Frame)> Keys(int clip)
    {
        int n = LE32.H(B, Toc + clip * 0x50 + 6), at = DataBase + (int)LE32.U(B, Toc + clip * 0x50 + 0x10);
        for (int i = 0; i < n && at + i * 8 + 8 <= B.Length; i++) yield return ((int)LE32.U(B, at + i * 8), LE32.H(B, at + i * 8 + 4));
    }

    public sealed class Track
    {
        public int BoneId;
        public int[] RotTimes = [], PosTimes = [];
        public Quaternion[] Rot = [];
        public Vector3[] Pos = [];
    }

    public sealed record Clip(int Index, string Name, float Duration, int MaxFrame, int Fps, List<Track> Tracks);

    public Clip Decode(int index)
    {
        int clip = DataBase + DataOff(index);
        if (clip < 0 || clip + 0x24 > B.Length) throw new InvalidDataException("clip data out of range");
        float dur = LE32.F(B, clip + 0x14);
        int tc = (int)LE32.U(B, clip + 7 * 4);
        if (tc < 0 || tc > 512) throw new InvalidDataException($"clip has {tc} tracks");
        var tracks = new List<Track>();
        int maxf = 1;
        for (int k = 0; k < tc; k++)
        {
            int e = clip + 0x24 + k * 0x14;
            uint rT = LE32.U(B, e), rV = LE32.U(B, e + 4), pT = LE32.U(B, e + 8), pV = LE32.U(B, e + 12), bone = LE32.U(B, e + 16);
            var t = new Track { BoneId = (int)(bone & 0xFF) };
            if (rV > 0)
            {
                var times = rT > 0 ? IdxT(clip + (int)rT) : [0];
                var q = new Quaternion[times.Length];
                for (int i = 0; i < times.Length; i++) q[i] = RotKey(clip + (int)rV, i) ?? Quaternion.Identity;
                t.RotTimes = times; t.Rot = q;
                maxf = Math.Max(maxf, times.Max());
            }
            if (pV > 0)
            {
                var times = pT > 0 ? IdxT(clip + (int)pT) : [0];
                var p = new Vector3[times.Length];
                for (int i = 0; i < times.Length; i++)
                {
                    int o = clip + (int)pV + i * 12;
                    p[i] = o + 12 <= B.Length ? new Vector3(LE32.F(B, o), LE32.F(B, o + 4), LE32.F(B, o + 8)) : Vector3.Zero;
                }
                t.PosTimes = times; t.Pos = p;
                maxf = Math.Max(maxf, times.Max());
            }
            if (t.Rot.Length > 0 || t.Pos.Length > 0) tracks.Add(t);
        }
        return new Clip(index, Names[index], dur, maxf, Fps(index), tracks);
    }

    ulong Read64(int at)
    {
        ulong v = 0;
        for (int i = 0; i < 8; i++) if (at + i < B.Length) v |= (ulong)B[at + i] << (8 * i);
        return v;
    }

    int UB(int baseOff, int bp, int nb) => nb == 0 ? 0 : (int)((Read64(baseOff + (bp >> 3)) >> (bp & 7)) & ((1UL << nb) - 1));
    int SB(int baseOff, int bp, int nb) { int v = UB(baseOff, bp, nb); return (v & (1 << (nb - 1))) != 0 ? v - (1 << nb) : v; }

    /// <summary>An 'IdxT' key-time stream -> the frame of each key.</summary>
    int[] IdxT(int off)
    {
        if (off + 8 > B.Length || B[off] != 'I' || B[off + 1] != 'd' || B[off + 2] != 'x' || B[off + 3] != 'T') return [0];
        int b4 = B[off + 4], b5 = B[off + 5], b6 = B[off + 6], b7 = B[off + 7];
        int nbits = (b4 >> 2) & 0xF;
        int kc = ((((b5 | b6 << 8 | b7 << 16) << 2) | (b4 >> 6)) & 0xFFFF);
        if (kc <= 0) return [0];
        var t = new int[kc];
        for (int i = 0; i < kc; i++) t[i] = nbits == 0 ? i : UB(off, 54 + i * nbits, nbits);
        return t;
    }

    /// <summary>decode_rot_key: one smallest-3 rotation key (verified exact vs the game, both encodings).</summary>
    Quaternion? RotKey(int rel, int key)
    {
        int hdr = B[rel], nbits = (hdr >> 3) & 0x1F, k = hdr & 3, flag = (hdr >> 2) & 1;
        if (nbits == 0 || nbits >= 31) return null;
        double sc = 1.0 / ((1 << (nbits - 1)) - 1);
        int P = 8 + 3 * nbits;
        var comps = new double[3];
        int sign;
        if (flag != 0)
        {
            for (int i = 0; i < 3; i++) comps[i] = SB(rel, 8 + i * nbits, nbits) * sc;
            sign = UB(rel, 8 + 3 * nbits, 1);
        }
        else
        {
            var bas = new int[3]; var bw = new int[3];
            for (int i = 0; i < 3; i++) bas[i] = SB(rel, 8 + i * nbits, nbits);
            for (int i = 0; i < 3; i++) bw[i] = UB(rel, P + i * 5, 5);
            int stride = 1 + bw[0] + bw[1] + bw[2];
            int p = P + 15 + stride * key;
            sign = UB(rel, p, 1); p++;
            for (int i = 0; i < 3; i++) { int dl = bw[i] > 0 ? UB(rel, p, bw[i]) : 0; p += bw[i]; comps[i] = (bas[i] + dl) * sc; }
        }
        double recon = Math.Sqrt(Math.Max(0, 1 - comps[0] * comps[0] - comps[1] * comps[1] - comps[2] * comps[2]));
        if (sign != 0) recon = -recon;
        var q = new double[4]; int ri = 0;
        for (int i = 0; i < 4; i++) q[i] = i == k ? recon : comps[ri++];
        return new Quaternion((float)q[0], (float)q[1], (float)q[2], (float)q[3]);
    }

    /// <summary>The level's .ANM out of its zip.</summary>
    public static AnmFile FromZip(string zip)
    {
        using var z = System.IO.Compression.ZipFile.OpenRead(zip);
        var e = z.Entries.First(x => x.FullName.EndsWith(".anm", StringComparison.OrdinalIgnoreCase));
        using var s = e.Open(); using var ms = new MemoryStream(); s.CopyTo(ms);
        return new AnmFile(ms.ToArray());
    }
}
