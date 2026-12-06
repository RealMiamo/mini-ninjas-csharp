using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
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
/// <item>26 COLLECTIONS ("anmcol:animationdatabase#Ninja", ...), one per skeleton: the second copy of
/// each name is followed by a count and that many u32 whose high 16 bits are clip indices -- this
/// is "the animations a character has".</item>
/// <item>A clip: track count @+0x1c, tracks @+0x38 (0x14 each: rotTime, rotVal, posTime, posVal,
/// boneId -- boneId LAST), 'IdxT' bit-packed key times, smallest-3 rotation keys (decode_rot_key,
/// 100% vs the game), raw float positions.</item>
/// </list>
/// </summary>
sealed class AnmFile
{
    public readonly byte[] B;
    public readonly List<string> Names = [];
    public readonly int Toc, DataBase;
    public readonly Dictionary<string, List<int>> Collections = [];

    public AnmFile(byte[] b)
    {
        B = b;
        foreach (Match m in Regex.Matches(Encoding.Latin1.GetString(b), "anim:([\\x20-\\x7e]{3,200})\\x00")) Names.Add(m.Groups[1].Value);
        Toc = FindToc(b, Names.Count);
        if (Toc < 0) throw new InvalidDataException("the clip headers could not be found in this .ANM");
        DataBase = Toc + Names.Count * 0x50;
        // the collections: the SECOND copy of each "anmcol:" name carries its clip list
        var seen = new Dictionary<string, int>();
        var text = Encoding.Latin1.GetString(b, 0, Math.Min(b.Length, Toc));
        foreach (Match m in Regex.Matches(text, "anmcol:animationdatabase#([\\x20-\\x7e]{1,80})\\x00"))
        {
            string nm = m.Groups[1].Value;
            seen[nm] = seen.GetValueOrDefault(nm) + 1;
            if (seen[nm] != 2) continue;
            int e = (m.Index + m.Length + 3) & ~3;
            int n = (int)LE32.U(b, e);
            if (n <= 0 || n > 4000 || e + 4 + n * 4 > b.Length) continue;
            var clips = new List<int>();
            for (int i = 0; i < n; i++) { int c = (int)(LE32.U(b, e + 4 + i * 4) >> 16); if (c < Names.Count && !clips.Contains(c)) clips.Add(c); }
            Collections[nm] = clips;
        }
    }

    /// <summary>
    /// The header array: 0x50-byte records with a sane fps (u16 @+4) and zero @+6, the first clip's
    /// data at offset 0 and the next ones' offsets (u32 @+0xc) climbing -- and the first clip's data
    /// (at the array's end) a plausible clip block.
    /// </summary>
    static int FindToc(byte[] b, int n)
    {
        for (int off = 0x1000; off + n * 0x50 + 0x40 < b.Length && off < 0x80000; off += 4)
        {
            if (LE32.U(b, off + 0xc) != 0) continue;
            bool ok = true;
            uint prev = 0;
            for (int i = 0; i < 32 && ok; i++)
            {
                int o = off + i * 0x50;
                int fps = LE32.H(b, o + 4);
                uint d = LE32.U(b, o + 0xc);
                ok = fps >= 10 && fps <= 60 && (i == 0 || i > 12 || d > prev) && d < 0x2000000;
                prev = d;
            }
            if (!ok) continue;
            int db = off + n * 0x50;
            uint tc = LE32.U(b, db + 7 * 4);
            if (tc > 0 && tc < 512) return off;
        }
        return -1;
    }

    public int Frames(int clip) => LE32.H(B, Toc + clip * 0x50 + 2);
    public int Fps(int clip) => Math.Max(1, (int)LE32.H(B, Toc + clip * 0x50 + 4));
    int DataOff(int clip) => (int)LE32.U(B, Toc + clip * 0x50 + 0xc);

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
        if (clip < 0 || clip + 0x38 > B.Length) throw new InvalidDataException("clip data out of range");
        float dur = LE32.F(B, clip + 0x14);
        int tc = (int)LE32.U(B, clip + 7 * 4);
        if (tc < 0 || tc > 512) throw new InvalidDataException($"clip has {tc} tracks");
        var tracks = new List<Track>();
        int maxf = 1;
        for (int k = 0; k < tc; k++)
        {
            int e = clip + 0x38 + k * 0x14;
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

/// <summary>
/// Hiro's rig from C01's PRM + the conversion solved live against the game (2026-07-13, err 0.000):
/// a track's bone id goes through the engine's ROUTING table to a skeleton bone; its rotation is
/// L = A·qm(q)·B and its translation t = C·pos + d (per-bone constants, hiro_anim_calib.json);
/// forward kinematics over the PRM hierarchy, then skin = world · inverse(bind). His mesh is drawn
/// through two palettes ("body", "upper") whose slots map to bones (hiro_slotmaps.json). This is
/// anm_fk_export.py, the pipeline whose output played in the Python viewer.
/// </summary>
sealed class HiroRig
{
    const int N = 57, ParentOff = 0xd3f460, BindOff = 0xd3f4a0, RestOff = 0xd3ff50;
    readonly int[] _parent = new int[N];
    readonly double[][] _bindR = new double[N][], _invR = new double[N][];
    readonly double[][] _bindT = new double[N][], _invT = new double[N][];
    readonly double[][] _blocR = new double[N][], _blocT = new double[N][];
    readonly double[][] _rest = new double[N][];
    readonly int[] _routing;
    readonly Dictionary<int, (double[] A, double[] B, double[] C, double[] D, bool Fixed)> _cal = [];
    public readonly Dictionary<string, Dictionary<int, int>> SlotMaps = [];

    static JsonNode Res(string name)
    {
        using var s = typeof(HiroRig).Assembly.GetManifestResourceStream("anim/" + name) ?? throw new FileNotFoundException(name);
        return JsonNode.Parse(s)!;
    }

    static double[] M3(JsonNode? n) => [.. (n as JsonArray ?? []).SelectMany(r => (r as JsonArray ?? []).Select(v => (double)v!))];

    public HiroRig(byte[] prm)
    {
        for (int b = 0; b < N; b++) { int p = prm[ParentOff + b]; _parent[b] = p >= N ? -1 : p; }
        if (_parent[0] != -1) throw new InvalidDataException("C01's skeleton is not where Hiro's was found");
        for (int b = 0; b < N; b++)
        {
            int o = BindOff + b * 48;
            _bindR[b] = [.. Enumerable.Range(0, 9).Select(i => (double)LE32.F(prm, o + i * 4))];
            _bindT[b] = [LE32.F(prm, o + 36), LE32.F(prm, o + 40), LE32.F(prm, o + 44)];
            int r = RestOff + b * 0x30 + 0x24;
            _rest[b] = [LE32.F(prm, r), LE32.F(prm, r + 4), LE32.F(prm, r + 8)];
        }
        for (int b = 0; b < N; b++)
        {
            (_invR[b], _invT[b]) = Inv(_bindR[b], _bindT[b]);
            int p = _parent[b];
            if (p < 0) { _blocR[b] = _bindR[b]; _blocT[b] = _bindT[b]; }
            else (_blocR[b], _blocT[b]) = Compose(_invR[p], _invT[p], _bindR[b], _bindT[b]);
        }
        _routing = [.. (Res("hiro_routing_table.json") as JsonArray)!.Select(v => (int)v!)];
        foreach (var (k, v) in (Res("hiro_anim_calib.json")["calib"] as JsonObject)!)
        {
            if (v is not JsonObject c) continue;
            bool fx = c["fixed"]?.GetValue<bool>() == true;
            _cal[int.Parse(k)] = (M3(c["A"]), M3(c["B"]), M3(c["C"]), [.. (c["d"] as JsonArray ?? []).Select(x => (double)x!)], fx);
        }
        foreach (var (sig, m) in (Res("hiro_slotmaps.json") as JsonObject)!)
            SlotMaps[sig == "700:782" ? "body" : sig == "834:981" ? "upper" : sig] = (m as JsonObject)!.ToDictionary(kv => int.Parse(kv.Key), kv => (int)kv.Value!);
    }

    // ── 3x3 (row-major) + translation helpers ──
    static double[] Mul(double[] a, double[] b)
    {
        var o = new double[9];
        for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) o[i * 3 + j] = a[i * 3] * b[j] + a[i * 3 + 1] * b[3 + j] + a[i * 3 + 2] * b[6 + j];
        return o;
    }
    static double[] Mv(double[] a, double[] v) => [a[0] * v[0] + a[1] * v[1] + a[2] * v[2], a[3] * v[0] + a[4] * v[1] + a[5] * v[2], a[6] * v[0] + a[7] * v[1] + a[8] * v[2]];
    static double[] Tr(double[] a) => [a[0], a[3], a[6], a[1], a[4], a[7], a[2], a[5], a[8]];
    static (double[], double[]) Inv(double[] r, double[] t) { var rt = Tr(r); var m = Mv(rt, t); return (rt, [-m[0], -m[1], -m[2]]); }
    static (double[], double[]) Compose(double[] r1, double[] t1, double[] r2, double[] t2) { var m = Mv(r1, t2); return (Mul(r1, r2), [t1[0] + m[0], t1[1] + m[1], t1[2] + m[2]]); }
    static double[] Qm(Quaternion q)
    {
        double x = q.X, y = q.Y, z = q.Z, w = q.W, n = Math.Sqrt(x * x + y * y + z * z + w * w);
        if (n == 0) n = 1;
        x /= n; y /= n; z /= n; w /= n;
        return [1 - 2 * (y * y + z * z), 2 * (x * y - w * z), 2 * (x * z + w * y),
                2 * (x * y + w * z), 1 - 2 * (x * x + z * z), 2 * (y * z - w * x),
                2 * (x * z - w * y), 2 * (y * z + w * x), 1 - 2 * (x * x + y * y)];
    }

    static (int Lo, int Hi, double F) Bracket(int[] times, double f)
    {
        if (times.Length == 1 || f <= times[0]) return (0, 0, 0);
        for (int i = 0; i < times.Length - 1; i++)
            if (times[i] <= f && f <= times[i + 1]) { int span = times[i + 1] - times[i]; return (i, i + 1, span > 0 ? (f - times[i]) / span : 0); }
        return (times.Length - 1, times.Length - 1, 0);
    }

    static Quaternion Slerp(Quaternion a, Quaternion b, double t)
    {
        double d = Quaternion.Dot(a, b);
        if (d < 0) { b = Quaternion.Negate(b); d = -d; }
        if (d > 0.9995) return Quaternion.Lerp(a, b, (float)t);
        double th = Math.Acos(Math.Clamp(d, -1, 1)), s = Math.Sin(th);
        float wa = (float)(Math.Sin((1 - t) * th) / s), wb = (float)(Math.Sin(t * th) / s);
        return new Quaternion(a.X * wa + b.X * wb, a.Y * wa + b.Y * wb, a.Z * wa + b.Z * wb, a.W * wa + b.W * wb);
    }

    /// <summary>The skinning matrix of every skeleton bone (3x4 row-major) at frame f of the clip; null clip = the bind pose.</summary>
    /// <summary>Where a bone's joint is in the bind pose (world space).</summary>
    public Vector3 BindJoint(int b) => new((float)_bindT[b][0], (float)_bindT[b][1], (float)_bindT[b][2]);

    public float[][] Skin(AnmFile.Clip? clip, double f)
    {
        var lr = new double[N][]; var lt = new double[N][];
        for (int b = 0; b < N; b++) { lr[b] = _blocR[b]; lt[b] = _blocT[b]; }
        if (clip is not null)
        {
            foreach (var (b, c) in _cal) if (c.Fixed) { lr[b] = [1, 0, 0, 0, 1, 0, 0, 0, 1]; lt[b] = c.D; }
            foreach (var t in clip.Tracks)
            {
                int bone = t.BoneId < _routing.Length ? _routing[t.BoneId] : 255;
                if (bone >= N || !_cal.TryGetValue(bone, out var c) || c.Fixed) continue;     // uncalibrated: keep its bind local
                if (t.Rot.Length > 0)
                {
                    var (lo, hi, fr) = Bracket(t.RotTimes, f);
                    lr[bone] = Mul(Mul(c.A, Qm(Slerp(t.Rot[lo], t.Rot[hi], fr))), c.B);
                }
                var p = _rest[bone];
                if (t.Pos.Length > 0)
                {
                    var (lo, hi, fr) = Bracket(t.PosTimes, f);
                    var v = Vector3.Lerp(t.Pos[lo], t.Pos[hi], (float)fr);
                    p = [v.X, v.Y, v.Z];
                }
                var cp = Mv(c.C, p);
                lt[bone] = [cp[0] + c.D[0], cp[1] + c.D[1], cp[2] + c.D[2]];
            }
        }
        var wr = new double[N][]; var wt = new double[N][];
        void Solve(int b)
        {
            if (wr[b] is not null) return;
            int p = _parent[b];
            if (p < 0) { wr[b] = lr[b]; wt[b] = lt[b]; return; }
            Solve(p);
            (wr[b], wt[b]) = Compose(wr[p], wt[p], lr[b], lt[b]);
        }
        var skin = new float[N][];
        for (int b = 0; b < N; b++)
        {
            Solve(b);
            var (sr, st) = Compose(wr[b], wt[b], _invR[b], _invT[b]);
            skin[b] = [(float)sr[0], (float)sr[1], (float)sr[2], (float)st[0], (float)sr[3], (float)sr[4], (float)sr[5], (float)st[1], (float)sr[6], (float)sr[7], (float)sr[8], (float)st[2]];
        }
        return skin;
    }
}
