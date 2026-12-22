using System.Buffers.Binary;
using System.IO.Compression;

namespace MiniNinjas.Mods;

/// <summary>
/// Zip's CRC-32 (reflected, polynomial 0xEDB88320), written out rather than taken from the
/// System.IO.Hashing package: this tool is one self-contained file and a NuGet restore is a worse
/// trade than fifteen lines.
/// </summary>
internal static class Crc32
{
    static readonly uint[] Table = Build();
    static uint[] Build()
    {
        var t = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            t[i] = c;
        }
        return t;
    }

    public static uint Compute(ReadOnlySpan<byte> data)
    {
        uint c = 0xFFFFFFFFu;
        foreach (byte b in data) c = Table[(c ^ b) & 0xFF] ^ (c >> 8);
        return c ^ 0xFFFFFFFFu;
    }
}

/// <summary>One entry as it exists in a level archive, described from the central directory.</summary>
/// <remarks>
/// RawOffset/RawLength point at the still-COMPRESSED bytes. That is the whole trick: an entry
/// nobody touched is copied across byte for byte, never inflated and re-deflated. A level archive
/// is 34-41 MB of mostly texture and mesh blobs, and re-compressing all of it to change one
/// texture is what made a "cached" install as slow as a full bake in the Python baker.
/// </remarks>
public sealed record ZipEntry(
    string Name, ushort Method, uint Crc, uint CompressedSize, uint UncompressedSize,
    ushort Flags, ushort ModTime, ushort ModDate, long RawOffset, long RawLength,
    byte[] CentralExtra, ushort LocalExtraLen);

/// <summary>
/// A minimal zip reader and writer, because <see cref="ZipArchive"/> cannot hand back an entry's
/// raw compressed bytes and cannot preserve the archive's existing headers.
/// <para>
/// ⚠ Both matter here. The engine's archives are a custom IOI zip with a CRC quirk, so an unchanged
/// entry's central-directory record is copied verbatim (only its offset is rewritten) rather than
/// regenerated from scratch — whatever is odd about it stays exactly as odd as the game expects.
/// </para>
/// </summary>
public static class Zip
{
    const uint SigLocal = 0x04034b50, SigCentral = 0x02014b50, SigEocd = 0x06054b50;

    public static List<ZipEntry> Read(string path)
    {
        using var fs = File.OpenRead(path);
        return Read(fs);
    }

    public static List<ZipEntry> Read(Stream fs)
    {
        // find the End Of Central Directory by scanning the tail (it may carry a comment)
        int tail = (int)Math.Min(fs.Length, 66_000);
        var buf = new byte[tail];
        fs.Position = fs.Length - tail;
        fs.ReadExactly(buf);
        int eocd = -1;
        for (int i = tail - 22; i >= 0; i--)
            if (BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(i)) == SigEocd) { eocd = i; break; }
        if (eocd < 0) throw new InvalidDataException("no end-of-central-directory record");

        int count = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(eocd + 10));
        long cdOff = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(eocd + 16));

        var list = new List<ZipEntry>(count);
        fs.Position = cdOff;
        var hdr = new byte[46];
        for (int i = 0; i < count; i++)
        {
            fs.ReadExactly(hdr);
            if (BinaryPrimitives.ReadUInt32LittleEndian(hdr) != SigCentral)
                throw new InvalidDataException($"bad central header at entry {i}");
            ushort flags  = BinaryPrimitives.ReadUInt16LittleEndian(hdr.AsSpan(8));
            ushort method = BinaryPrimitives.ReadUInt16LittleEndian(hdr.AsSpan(10));
            ushort mtime  = BinaryPrimitives.ReadUInt16LittleEndian(hdr.AsSpan(12));
            ushort mdate  = BinaryPrimitives.ReadUInt16LittleEndian(hdr.AsSpan(14));
            uint crc      = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(16));
            uint csize    = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(20));
            uint usize    = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(24));
            int nameLen   = BinaryPrimitives.ReadUInt16LittleEndian(hdr.AsSpan(28));
            int extraLen  = BinaryPrimitives.ReadUInt16LittleEndian(hdr.AsSpan(30));
            int cmtLen    = BinaryPrimitives.ReadUInt16LittleEndian(hdr.AsSpan(32));
            long lho      = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(42));

            var nameB = new byte[nameLen]; fs.ReadExactly(nameB);
            var extra = new byte[extraLen]; if (extraLen > 0) fs.ReadExactly(extra);
            if (cmtLen > 0) fs.Position += cmtLen;

            // the local header repeats name/extra, and its extra length can differ from the
            // central one, so the data offset has to be read from the local header itself
            long save = fs.Position;
            fs.Position = lho;
            var lh = new byte[30]; fs.ReadExactly(lh);
            if (BinaryPrimitives.ReadUInt32LittleEndian(lh) != SigLocal)
                throw new InvalidDataException($"bad local header for {System.Text.Encoding.UTF8.GetString(nameB)}");
            int lNameLen  = BinaryPrimitives.ReadUInt16LittleEndian(lh.AsSpan(26));
            ushort lExtra = BinaryPrimitives.ReadUInt16LittleEndian(lh.AsSpan(28));
            long dataOff = lho + 30 + lNameLen + lExtra;
            fs.Position = save;

            list.Add(new ZipEntry(System.Text.Encoding.UTF8.GetString(nameB), method, crc, csize,
                                  usize, flags, mtime, mdate, dataOff, csize, extra, lExtra));
        }
        return list;
    }

    /// <summary>How a replacement entry's bytes should be stored.</summary>
    public enum Store
    {
        /// <summary>DEFLATE at the fastest level. Bigger CPU cost, smaller file.</summary>
        Deflate,
        /// <summary>
        /// Uncompressed. ⚠ The Python baker measured this ~30% faster and rejected it because it
        /// adds about +1.5 GB on disk for a mod spanning all 22 levels. That trade only exists when
        /// the archive is WRITTEN; a VFS serving the same bytes from memory pays nothing for it, so
        /// the in-memory deliverer uses this and the on-disk one does not.
        /// </summary>
        Stored,
    }

    /// <summary>The decompressed contents of one entry.</summary>
    public static byte[] ReadEntry(Stream fs, ZipEntry e)
    {
        fs.Position = e.RawOffset;
        var raw = new byte[e.RawLength];
        fs.ReadExactly(raw);
        if (e.Method == 0) return raw;
        if (e.Method != 8) throw new NotSupportedException($"zip method {e.Method} for {e.Name}");
        using var ms = new MemoryStream(raw);
        using var ds = new DeflateStream(ms, CompressionMode.Decompress);
        var outp = new byte[e.UncompressedSize];
        ds.ReadExactly(outp);
        return outp;
    }

    /// <summary>
    /// Write <paramref name="dst"/> as <paramref name="src"/> with some entries changed.
    /// Unchanged entries are copied as raw compressed bytes with their central record preserved.
    /// </summary>
    /// <remarks>
    /// An override carrying edits rather than whole contents is materialised HERE, against the
    /// entry this function is already reading — so the launcher never has to hold a patched 78 MB
    /// blob just to hand it over.
    /// </remarks>
    public static void Rewrite(string src, string dst, IReadOnlyDictionary<string, Ovr> replace,
                               Store store = Store.Deflate)
    {
        var entries = Read(src);
        using var inFs = File.OpenRead(src);
        using var outFs = new FileStream(dst, FileMode.Create, FileAccess.Write, FileShare.None,
                                         1 << 20, FileOptions.SequentialScan);
        var central = new List<byte[]>(entries.Count);
        var pool = new byte[1 << 20];

        // the ninjas' things that mods change here, each made its own first (the mods all together, so just once)
        int which = replace.Values.Aggregate(0, (a, o) => a | o.Own);
        // ⚠ A POTION OF ITS OWN CHANGES FIVE FILES TOGETHER, and a .gms showing a model the .prm has not got is a crash: when
        // another mod puts a whole file of its own in place of one of them, the potions stay as they were
        if ((which & OwnItems.PotionBits) != 0
            && !OwnItems.PotionFiles.All(end => entries.Find(e => e.Name.EndsWith(end, StringComparison.OrdinalIgnoreCase)) is { } f
                                                && replace.TryGetValue(f.Name, out var o) && !o.IsWholeContent && (o.Own & OwnItems.PotionBits) != 0))
            which &= ~OwnItems.PotionBits;
        var read = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        byte[] Stock(ZipEntry e) => read.Remove(e.Name, out var had) ? had : ReadEntry(inFs, e);
        var own = OwnItems.Build(ending =>
        {
            if (entries.Find(e => e.Name.EndsWith(ending, StringComparison.OrdinalIgnoreCase)) is not { } e) return null;
            var b = ReadEntry(inFs, e);
            if (replace.ContainsKey(e.Name)) read[e.Name] = b;
            return b;
        }, which);

        foreach (var e in entries)
        {
            long offset = outFs.Position;
            ushort method = e.Method; uint crc = e.Crc, csize = e.CompressedSize, usize = e.UncompressedSize;
            byte[]? body = null;

            if (replace.TryGetValue(e.Name, out var ovr))
            {
                var nb = ovr.Bytes;
                if (!ovr.IsWholeContent)
                {
                    var stock = Stock(e);
                    nb = ovr.Materialise(ovr.Own != 0 && own is not null ? own.File(Path.GetExtension(e.Name), stock) : stock, own);
                    // (every piece a mod changes is marked: the live Inventory tells them apart by it)
                    if (ovr.Chunks is { Length: > 0 } ch && e.Name.EndsWith(".prm", StringComparison.OrdinalIgnoreCase)) LiveLooks.MarkPrm(nb, ch, e.Name);
                }
                usize = (uint)nb!.Length;
                crc = Crc32.Compute(nb);
                if (store == Store.Stored) { method = 0; body = nb; }
                else
                {
                    using var ms = new MemoryStream(nb.Length / 2 + 64);
                    using (var ds = new DeflateStream(ms, CompressionLevel.Fastest, true)) ds.Write(nb);
                    body = ms.ToArray(); method = 8;
                }
                csize = (uint)body.Length;
            }

            // local header
            var lh = new byte[30];
            BinaryPrimitives.WriteUInt32LittleEndian(lh, SigLocal);
            BinaryPrimitives.WriteUInt16LittleEndian(lh.AsSpan(4), 20);
            BinaryPrimitives.WriteUInt16LittleEndian(lh.AsSpan(6), (ushort)(e.Flags & ~8));
            BinaryPrimitives.WriteUInt16LittleEndian(lh.AsSpan(8), method);
            BinaryPrimitives.WriteUInt16LittleEndian(lh.AsSpan(10), e.ModTime);
            BinaryPrimitives.WriteUInt16LittleEndian(lh.AsSpan(12), e.ModDate);
            BinaryPrimitives.WriteUInt32LittleEndian(lh.AsSpan(14), crc);
            BinaryPrimitives.WriteUInt32LittleEndian(lh.AsSpan(18), csize);
            BinaryPrimitives.WriteUInt32LittleEndian(lh.AsSpan(22), usize);
            var nameB = System.Text.Encoding.UTF8.GetBytes(e.Name);
            BinaryPrimitives.WriteUInt16LittleEndian(lh.AsSpan(26), (ushort)nameB.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(lh.AsSpan(28), 0);
            outFs.Write(lh); outFs.Write(nameB);

            if (body is not null) outFs.Write(body);
            else
            {
                // raw copy: no inflate, no deflate, just bytes
                inFs.Position = e.RawOffset;
                long left = e.RawLength;
                while (left > 0)
                {
                    int n = inFs.Read(pool, 0, (int)Math.Min(pool.Length, left));
                    if (n <= 0) throw new EndOfStreamException($"truncated entry {e.Name}");
                    outFs.Write(pool, 0, n); left -= n;
                }
            }

            // central record: preserved apart from what actually changed
            var cd = new byte[46 + nameB.Length + e.CentralExtra.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(cd, SigCentral);
            BinaryPrimitives.WriteUInt16LittleEndian(cd.AsSpan(4), 20);
            BinaryPrimitives.WriteUInt16LittleEndian(cd.AsSpan(6), 20);
            BinaryPrimitives.WriteUInt16LittleEndian(cd.AsSpan(8), (ushort)(e.Flags & ~8));
            BinaryPrimitives.WriteUInt16LittleEndian(cd.AsSpan(10), method);
            BinaryPrimitives.WriteUInt16LittleEndian(cd.AsSpan(12), e.ModTime);
            BinaryPrimitives.WriteUInt16LittleEndian(cd.AsSpan(14), e.ModDate);
            BinaryPrimitives.WriteUInt32LittleEndian(cd.AsSpan(16), crc);
            BinaryPrimitives.WriteUInt32LittleEndian(cd.AsSpan(20), csize);
            BinaryPrimitives.WriteUInt32LittleEndian(cd.AsSpan(24), usize);
            BinaryPrimitives.WriteUInt16LittleEndian(cd.AsSpan(28), (ushort)nameB.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(cd.AsSpan(30), (ushort)e.CentralExtra.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(cd.AsSpan(42), (uint)offset);
            nameB.CopyTo(cd, 46);
            e.CentralExtra.CopyTo(cd, 46 + nameB.Length);
            central.Add(cd);
        }

        long cdStart = outFs.Position;
        foreach (var cd in central) outFs.Write(cd);
        long cdSize = outFs.Position - cdStart;

        var eo = new byte[22];
        BinaryPrimitives.WriteUInt32LittleEndian(eo, SigEocd);
        BinaryPrimitives.WriteUInt16LittleEndian(eo.AsSpan(8), (ushort)central.Count);
        BinaryPrimitives.WriteUInt16LittleEndian(eo.AsSpan(10), (ushort)central.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(eo.AsSpan(12), (uint)cdSize);
        BinaryPrimitives.WriteUInt32LittleEndian(eo.AsSpan(16), (uint)cdStart);
        outFs.Write(eo);
    }
}
