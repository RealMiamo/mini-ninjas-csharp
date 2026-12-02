using System.IO.Compression;
using System.Text;

namespace MiniNinjas.Launcher;

/// <summary>
/// Writing a zip where an entry that was stored stays stored.
/// </summary>
/// <remarks>
/// ⚠ .NET CANNOT DO THIS. <c>ZipArchive.CreateEntry(name, CompressionLevel.NoCompression)</c>
/// still writes a DEFLATE stream — method 8 with no compression — not a STORED entry, and the
/// game can tell the difference: four entries of the shipped frontend.zip (frontend.zgf, .sup,
/// .smp and .sgd) are stored, the engine reads them straight out of the file, and an archive
/// where they had been deflated killed the game the next time it reached for them. With a page of
/// ours in the menu it crashed about twenty seconds in, every time; with the pristine archive it
/// never did, which made the page look guilty while the archive was the problem.
/// <para>
/// So the container is written by hand. It is the plain format: a local header and the bytes for
/// each entry, then the central directory, then the end record. No zip64, no data descriptors,
/// no encryption — none of which this archive uses.
/// </para>
/// </remarks>
public static class ZipWrite
{
    public sealed record Item(string Name, byte[] Data, bool Stored);

    public static void Write(string path, IEnumerable<Item> items)
    {
        var tmp = path + ".new";
        using (var fs = File.Create(tmp))
        using (var w = new BinaryWriter(fs, Encoding.UTF8, leaveOpen: true))
        {
            var central = new List<(Item It, uint Crc, int Comp, int Raw, long Offset)>();

            foreach (var it in items)
            {
                var offset = fs.Position;
                var crc = Crc32(it.Data);
                var body = it.Stored ? it.Data : Deflate(it.Data);

                w.Write(0x04034b50);                 // local file header
                w.Write((ushort)20);                 // version needed
                w.Write((ushort)0);                  // flags
                w.Write((ushort)(it.Stored ? 0 : 8));
                w.Write((ushort)0);                  // time
                w.Write((ushort)0x21);               // date: a fixed, valid 1980-01-01
                w.Write(crc);
                w.Write((uint)body.Length);
                w.Write((uint)it.Data.Length);
                var name = Encoding.UTF8.GetBytes(it.Name.Replace('\\', '/'));
                w.Write((ushort)name.Length);
                w.Write((ushort)0);                  // no extra field
                w.Write(name);
                w.Write(body);

                central.Add((it, crc, body.Length, it.Data.Length, offset));
            }

            var dirStart = fs.Position;
            foreach (var (it, crc, comp, raw, offset) in central)
            {
                w.Write(0x02014b50);                 // central directory header
                w.Write((ushort)20);                 // version made by
                w.Write((ushort)20);                 // version needed
                w.Write((ushort)0);
                w.Write((ushort)(it.Stored ? 0 : 8));
                w.Write((ushort)0);
                w.Write((ushort)0x21);
                w.Write(crc);
                w.Write((uint)comp);
                w.Write((uint)raw);
                var name = Encoding.UTF8.GetBytes(it.Name.Replace('\\', '/'));
                w.Write((ushort)name.Length);
                w.Write((ushort)0);                  // extra
                w.Write((ushort)0);                  // comment
                w.Write((ushort)0);                  // disk
                w.Write((ushort)0);                  // internal attributes
                w.Write((uint)0);                    // external attributes
                w.Write((uint)offset);
                w.Write(name);
            }
            var dirEnd = fs.Position;

            w.Write(0x06054b50);                     // end of central directory
            w.Write((ushort)0);
            w.Write((ushort)0);
            w.Write((ushort)central.Count);
            w.Write((ushort)central.Count);
            w.Write((uint)(dirEnd - dirStart));
            w.Write((uint)dirStart);
            w.Write((ushort)0);                      // no comment
        }
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>Raw deflate, the way a zip entry carries it (no zlib header).</summary>
    static byte[] Deflate(byte[] data)
    {
        using var ms = new MemoryStream();
        using (var d = new DeflateStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            d.Write(data, 0, data.Length);
        return ms.ToArray();
    }

    static readonly uint[] Table = BuildTable();

    static uint[] BuildTable()
    {
        var t = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            t[i] = c;
        }
        return t;
    }

    static uint Crc32(byte[] data)
    {
        var c = 0xFFFFFFFFu;
        foreach (var b in data) c = Table[(c ^ b) & 0xFF] ^ (c >> 8);
        return c ^ 0xFFFFFFFFu;
    }
}
