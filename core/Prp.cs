using System.Text;

namespace MiniNinjas.Mods;

// ─────────────────────────────────────────────────────────────────────────────────────────────
//  PRP: a level's property file ("IOPacked v0.1"). A header, a symbol table, a list of
//  definitions, then a flat stream of tagged instructions -- every entity's properties, in order.
//  Ported from the Python HBM_GMSTool PRP package (PRPReader / PRPWriter / PRPInstruction), which
//  round-trips byte-identically; this does too (checked on the template level).
// ─────────────────────────────────────────────────────────────────────────────────────────────

public enum PrpOp : byte
{
    Array = 0x01, BeginObject = 0x02, Reference = 0x03, Container = 0x04, Char = 0x05, Bool = 0x06,
    Int8 = 0x07, Int16 = 0x08, Int32 = 0x09, Float32 = 0x0A, Float64 = 0x0B, String = 0x0C, RawData = 0x0D,
    StringOrArrayE = 0x0E, StringArray = 0x0F,
    EndArray = 0x7C, SkipMark = 0x7D, EndObject = 0x7E, EndOfStream = 0x7F,
    NamedArray = 0x81, BeginNamedObject = 0x82, NamedReference = 0x83, NamedContainer = 0x84, NamedChar = 0x85,
    NamedBool = 0x86, NamedInt8 = 0x87, NamedInt16 = 0x88, NamedInt32 = 0x89, NamedFloat32 = 0x8A,
    NamedFloat64 = 0x8B, NamedString = 0x8C, NamedRawData = 0x8D, StringOrArray8E = 0x8E, NamedBitfield = 0x8F,
}

/// <summary>One instruction. <see cref="Num"/> holds numbers (and array/container lengths), <see cref="Text"/> strings, <see cref="Raw"/> raw data, <see cref="Strings"/> string arrays.</summary>
public sealed class PrpIns
{
    public PrpOp Op;
    public double Num;
    public string? Text;
    public byte[]? Raw;
    public List<string>? Strings;
    /// <summary>Where in the file its value is (as read).</summary>
    public int At;
    public PrpIns(PrpOp op) { Op = op; }
    public float F => (float)Num;
    public override string ToString() => $"{Op} {(Text ?? (Strings is null ? Num.ToString(System.Globalization.CultureInfo.InvariantCulture) : string.Join(",", Strings)))}";
}

public sealed class PrpDef
{
    public string Name = "";
    public int Type;                 // 2 int array, 3 float array, 0xC/0xE/0x10 string ref, 0x11 string table
    public List<int>? Ints;
    public List<float>? Floats;
    public string? Str;
    public List<string>? Strs;
}

public sealed class PrpFile
{
    public bool IsRaw;
    public uint Flags, Unk;
    public List<PrpDef> Defs = [];
    public List<PrpIns> Ins = [];

    bool Tokens => ((Flags >> 3) & 1) != 0;
    bool StrFlag => ((Flags >> 2) & 1) != 0;

    static readonly byte[] Magic = Encoding.ASCII.GetBytes("IOPacked v0.1\0");

    public static PrpFile Parse(byte[] b)
    {
        if (b.Length < 0x1F || !b.AsSpan(0, 14).SequenceEqual(Magic)) throw new InvalidDataException("not a PRP (no IOPacked header)");
        var f = new PrpFile { IsRaw = b[14] != 0, Flags = BitConverter.ToUInt32(b, 15), Unk = BitConverter.ToUInt32(b, 19) };
        int keys = BitConverter.ToInt32(b, 23);
        int p = 0x1F;
        var table = new List<string>(keys + 1);
        while (table.Count != keys + 1)
        {
            int s = p; while (b[p] != 0) p++;
            table.Add(Encoding.Latin1.GetString(b, s, p - s)); p++;
        }
        p += 4;                                                     // the object count (recomputed on write)
        byte Op() => b[p++];
        int I32() { int v = BitConverter.ToInt32(b, p); p += 4; return v; }
        void Expect(PrpOp o) { if (b[p] != (byte)o) throw new InvalidDataException($"PRP: expected {o} at {p}, got 0x{b[p]:x2}"); p++; }
        Expect(PrpOp.Container);
        int nd = I32();
        for (int d = 0; d < nd; d++)
        {
            Expect(PrpOp.String);
            var def = new PrpDef { Name = table[I32()] };
            Expect(PrpOp.Int32); def.Type = I32();
            switch (def.Type)
            {
                case 2 or 3:
                    Expect(PrpOp.Int32); int cap = I32(); Expect(PrpOp.Array); int cap2 = I32();
                    if (cap != cap2) throw new InvalidDataException("PRP: array definition lengths differ");
                    if (def.Type == 2) { def.Ints = []; for (int i = 0; i < cap; i++) { Expect(PrpOp.Int32); def.Ints.Add(I32()); } }
                    else { def.Floats = []; for (int i = 0; i < cap; i++) { Expect(PrpOp.Float32); def.Floats.Add(BitConverter.ToSingle(b, p)); p += 4; } }
                    Expect(PrpOp.EndArray);
                    break;
                case 0xC or 0xE or 0x10:
                    Expect(PrpOp.String); def.Str = table[I32()];
                    break;
                case 0x11:
                    Expect(PrpOp.Container); int n = I32(); def.Strs = [];
                    for (int i = 0; i < n; i++)
                    {
                        Expect(PrpOp.String);
                        if (f.Tokens) def.Strs.Add(table[I32()]);
                        else { int len = I32(); def.Strs.Add(Encoding.ASCII.GetString(b, p, len)); p += len; }
                    }
                    break;
                default: throw new InvalidDataException($"PRP: definition type {def.Type} is not known");
            }
            f.Defs.Add(def);
        }
        string Str()
        {
            if (!f.Tokens) throw new NotSupportedException("PRP: inline strings are not supported (no level uses them)");
            return table[I32()];
        }
        while (p < b.Length)
        {
            byte code = Op();
            if (code == 0 || code > 0x8F || code == 0x80 || (code >= 16 && code <= 123)) throw new InvalidDataException($"PRP: bad instruction 0x{code:x2} at {p - 1}");
            var op = (PrpOp)code;
            var ins = new PrpIns(op) { At = p };
            switch (op)
            {
                case PrpOp.Array or PrpOp.NamedArray or PrpOp.Container or PrpOp.NamedContainer: ins.Num = I32(); break;
                case PrpOp.BeginObject or PrpOp.BeginNamedObject or PrpOp.EndArray or PrpOp.EndObject or PrpOp.EndOfStream or PrpOp.SkipMark: break;
                case PrpOp.Reference or PrpOp.NamedReference: throw new NotSupportedException("PRP: Reference instructions are not supported");
                case PrpOp.Char or PrpOp.NamedChar or PrpOp.Bool or PrpOp.NamedBool or PrpOp.Int8 or PrpOp.NamedInt8: ins.Num = b[p++]; break;
                case PrpOp.Int16 or PrpOp.NamedInt16: ins.Num = BitConverter.ToUInt16(b, p); p += 2; break;
                case PrpOp.Int32 or PrpOp.NamedInt32 or PrpOp.NamedBitfield: ins.Num = BitConverter.ToUInt32(b, p); p += 4; break;
                case PrpOp.Float32 or PrpOp.NamedFloat32: ins.Num = BitConverter.ToSingle(b, p); p += 4; break;
                case PrpOp.Float64 or PrpOp.NamedFloat64: ins.Num = BitConverter.ToDouble(b, p); p += 8; break;
                case PrpOp.String or PrpOp.NamedString: ins.Text = Str(); break;
                case PrpOp.RawData or PrpOp.NamedRawData: { int n = I32(); ins.Raw = b.AsSpan(p, Math.Max(0, n)).ToArray(); p += Math.Max(0, n); break; }
                case PrpOp.StringOrArrayE or PrpOp.StringOrArray8E:
                    if (f.StrFlag) ins.Text = Str();
                    else { ins.Num = BitConverter.ToUInt32(b, p); p += 4; }
                    break;
                case PrpOp.StringArray:
                    if (f.StrFlag)
                    {
                        if (!f.Tokens) throw new NotSupportedException("PRP: inline string arrays are not supported");
                        int n = I32(); ins.Strings = []; for (int i = 0; i < n; i++) ins.Strings.Add(Str());
                    }
                    else { ins.Num = BitConverter.ToUInt32(b, p); p += 4; }
                    break;
            }
            f.Ins.Add(ins);
        }
        return f;
    }

    /// <summary>The file again: the symbol table rebuilt in first-use order (as PRPWriter does), then everything else.</summary>
    public byte[] Write()
    {
        var symbols = new List<string>();
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        void Sym(string s) { if (!index.ContainsKey(s)) { index[s] = symbols.Count; symbols.Add(s); } }
        foreach (var d in Defs)
        {
            Sym(d.Name);
            if (d.Type is 0xC or 0xE or 0x10) Sym(d.Str!);
            else if (d.Type == 0x11) foreach (var s in d.Strs!) Sym(s);
        }
        foreach (var i in Ins)
        {
            if (i.Op is PrpOp.String or PrpOp.NamedString || (i.Op is PrpOp.StringOrArrayE or PrpOp.StringOrArray8E && i.Text is not null)) Sym(i.Text!);
            else if (i.Op == PrpOp.StringArray && i.Strings is not null) foreach (var s in i.Strings) Sym(s);
        }
        using var ms = new MemoryStream(Ins.Count * 6);
        using var w = new BinaryWriter(ms);
        var table = new MemoryStream();
        foreach (var s in symbols) { var bs = Encoding.Latin1.GetBytes(s); table.Write(bs); table.WriteByte(0); }
        w.Write(Magic);
        w.Write((byte)(IsRaw ? 1 : 0));
        w.Write(Flags); w.Write(Unk);
        w.Write(symbols.Count(s => s.Length > 0));
        w.Write((int)table.Length);
        w.Write(table.ToArray());
        w.Write(Ins.Count(i => i.Op == PrpOp.BeginObject));
        w.Write((byte)PrpOp.Container); w.Write(Defs.Count);
        foreach (var d in Defs)
        {
            w.Write((byte)PrpOp.String); w.Write(index[d.Name]);
            w.Write((byte)PrpOp.Int32); w.Write(d.Type);
            if (d.Type is 2 or 3)
            {
                int cap = d.Type == 2 ? d.Ints!.Count : d.Floats!.Count;
                w.Write((byte)PrpOp.Int32); w.Write(cap);
                w.Write((byte)PrpOp.Array); w.Write(cap);
                for (int k = 0; k < cap; k++)
                {
                    if (d.Type == 2) { w.Write((byte)PrpOp.Int32); w.Write(d.Ints![k]); }
                    else { w.Write((byte)PrpOp.Float32); w.Write(d.Floats![k]); }
                }
                w.Write((byte)PrpOp.EndArray);
            }
            else if (d.Type is 0xC or 0xE or 0x10) { w.Write((byte)PrpOp.String); w.Write(index[d.Str!]); }
            else if (d.Type == 0x11) { w.Write((byte)PrpOp.Container); w.Write(d.Strs!.Count); foreach (var s in d.Strs) { w.Write((byte)PrpOp.String); w.Write(index[s]); } }
        }
        foreach (var i in Ins)
        {
            w.Write((byte)i.Op);
            switch (i.Op)
            {
                case PrpOp.Array or PrpOp.NamedArray or PrpOp.Container or PrpOp.NamedContainer: w.Write((int)i.Num); break;
                case PrpOp.Char or PrpOp.NamedChar or PrpOp.Bool or PrpOp.NamedBool or PrpOp.Int8 or PrpOp.NamedInt8: w.Write((byte)i.Num); break;
                case PrpOp.Int16 or PrpOp.NamedInt16: w.Write((ushort)i.Num); break;
                case PrpOp.Int32 or PrpOp.NamedInt32 or PrpOp.NamedBitfield: w.Write((uint)(long)i.Num); break;
                case PrpOp.Float32 or PrpOp.NamedFloat32: w.Write((float)i.Num); break;
                case PrpOp.Float64 or PrpOp.NamedFloat64: w.Write(i.Num); break;
                case PrpOp.String or PrpOp.NamedString: w.Write(index[i.Text!]); break;
                case PrpOp.RawData or PrpOp.NamedRawData: w.Write(i.Raw!.Length); w.Write(i.Raw); break;
                case PrpOp.StringOrArrayE or PrpOp.StringOrArray8E: if (i.Text is not null) w.Write(index[i.Text]); else w.Write((uint)(long)i.Num); break;
                case PrpOp.StringArray:
                    if (i.Strings is not null) { w.Write(i.Strings.Count); foreach (var s in i.Strings) w.Write(index[s]); }
                    else w.Write((uint)(long)i.Num);
                    break;
            }
        }
        w.Flush();
        return ms.ToArray();
    }
}
