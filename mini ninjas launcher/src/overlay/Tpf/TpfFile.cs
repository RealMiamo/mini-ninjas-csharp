using System.IO.Compression;

namespace MiniNinjas.Overlay.Tpf;

/// <summary>
/// Reading a Texmod <c>.tpf</c>: the replacement textures and the hashes they target.
/// </summary>
/// <remarks>
/// The whole file is XOR'd with a repeating four-byte key, and underneath is an ordinary PKZIP
/// archive whose entries are ZipCrypto-encrypted with a fixed password. Inside is a
/// <c>texmod.def</c> of <c>{hash}|{filename}</c> lines plus the actual images (PNG or DDS).
/// <para>
/// ⚠ THE ZIP IS PARSED BY HAND. <see cref="ZipArchive"/> cannot read ZipCrypto entries at all - it
/// has no password support - so the central directory is walked directly and each entry is
/// decrypted before being inflated.
/// </para>
/// <para>
/// ⚠ A .tpf IS OFTEN INSIDE AN ORDINARY .zip. Downloads commonly wrap a single .tpf up. A real
/// PKZIP starts with "PK"; an XOR'd .tpf never does (its first bytes only become "PK" after the
/// XOR), so testing for that signature cannot false-positive on a genuine .tpf.
/// </para>
/// </remarks>
internal static class TpfFile
{
    /// <summary>
    /// Where this writes its diagnostics.
    /// </summary>
    /// <remarks>
    /// ⚠ INJECTED, NOT HARD-WIRED TO THE OVERLAY'S LOG. This file is compiled into BOTH the
    /// overlay (which logs beside the game) and the launcher (which has no such log and is x64),
    /// so a direct call to the overlay's logger would stop it building in the launcher. Each side
    /// sets this once; unset means say nothing.
    /// </remarks>
    public static Action<string>? Log;

    static void Say(string m) => Log?.Invoke(m);

    static readonly byte[] XorKey = [0xA4, 0x3F, 0xA4, 0x3F];

    // from the open TexModTools project's own TPF writer
    static readonly byte[] Password =
    [
        0x73, 0x2A, 0x63, 0x7D, 0x5F, 0x0A, 0xA6, 0xBD, 0x7D, 0x65,
        0x7E, 0x67, 0x61, 0x2A, 0x7F, 0x7F, 0x74, 0x61, 0x67, 0x5B,
        0x60, 0x70, 0x45, 0x74, 0x5C, 0x22, 0x74, 0x5D, 0x6E, 0x6A,
        0x73, 0x41, 0x77, 0x6E, 0x46, 0x47, 0x77, 0x49, 0x0C, 0x4B,
        0x46, 0x6F,
    ];

    public sealed class Entry
    {
        public uint Hash;
        public string FileName = "";
        public byte[] Data = [];
    }

    /// <summary>Every targeted replacement in a .tpf, keyed by the hash it replaces.</summary>
    public static Dictionary<uint, Entry> Read(string path)
    {
        var outv = new Dictionary<uint, Entry>();
        byte[] raw;
        try { raw = File.ReadAllBytes(path); }
        catch (Exception e) { Say($"tpf: cannot read {path}: {e.Message}"); return outv; }

        // a plain zip wrapping the .tpf
        if (raw.Length > 2 && raw[0] == 'P' && raw[1] == 'K')
        {
            try
            {
                using var ms = new MemoryStream(raw);
                using var z = new ZipArchive(ms, ZipArchiveMode.Read);
                var inner = z.Entries.FirstOrDefault(e =>
                    e.FullName.EndsWith(".tpf", StringComparison.OrdinalIgnoreCase));
                if (inner is null) { Say($"tpf: {path} is a zip with no .tpf inside"); return outv; }
                using var s = inner.Open();
                using var buf = new MemoryStream();
                s.CopyTo(buf);
                raw = buf.ToArray();
            }
            catch (Exception e) { Say($"tpf: unwrap failed: {e.Message}"); return outv; }
        }

        for (int i = 0; i < raw.Length; i++) raw[i] ^= XorKey[i & 3];

        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        string? def = null;
        try
        {
            foreach (var (name, data) in Entries(raw))
            {
                if (name.Equals("texmod.def", StringComparison.OrdinalIgnoreCase))
                    def = System.Text.Encoding.Latin1.GetString(data);
                else files[name] = data;
            }
        }
        catch (Exception e) { Say($"tpf: {Path.GetFileName(path)} unreadable: {e.Message}"); return outv; }

        if (def is null) { Say($"tpf: {Path.GetFileName(path)} has no texmod.def"); return outv; }

        foreach (var line in def.Split('\n'))
        {
            var l = line.Trim('\0', '\r', ' ', '\t');
            int bar = l.IndexOf('|');
            if (bar <= 0) continue;
            var hs = l[..bar].Trim();
            var fn = l[(bar + 1)..].Trim();
            if (hs.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) hs = hs[2..];
            if (!uint.TryParse(hs, System.Globalization.NumberStyles.HexNumber,
                               System.Globalization.CultureInfo.InvariantCulture, out var h)) continue;
            if (!files.TryGetValue(fn, out var data)) continue;
            outv[h] = new Entry { Hash = h, FileName = fn, Data = data };
        }

        Say($"tpf: {Path.GetFileName(path)} -> {outv.Count} replacement(s)");
        return outv;
    }

    // ── the zip, walked by hand ──────────────────────────────────────────────────────────────
    static IEnumerable<(string Name, byte[] Data)> Entries(byte[] z)
    {
        // End of central directory: signature 0x06054b50, scanned from the back
        int eocd = -1;
        for (int i = z.Length - 22; i >= 0 && i > z.Length - 70000; i--)
            if (BitConverter.ToUInt32(z, i) == 0x06054b50) { eocd = i; break; }
        if (eocd < 0) throw new InvalidDataException("no end-of-central-directory record");

        int count = BitConverter.ToUInt16(z, eocd + 10);
        int cd = (int)BitConverter.ToUInt32(z, eocd + 16);

        for (int n = 0; n < count && cd + 46 <= z.Length; n++)
        {
            if (BitConverter.ToUInt32(z, cd) != 0x02014b50) break;      // central file header
            int flags = BitConverter.ToUInt16(z, cd + 8);
            int method = BitConverter.ToUInt16(z, cd + 10);
            int comp = (int)BitConverter.ToUInt32(z, cd + 20);
            int nameLen = BitConverter.ToUInt16(z, cd + 28);
            int extraLen = BitConverter.ToUInt16(z, cd + 30);
            int cmtLen = BitConverter.ToUInt16(z, cd + 32);
            int local = (int)BitConverter.ToUInt32(z, cd + 42);
            var name = System.Text.Encoding.UTF8.GetString(z, cd + 46, nameLen);
            cd += 46 + nameLen + extraLen + cmtLen;

            if (local + 30 > z.Length || BitConverter.ToUInt32(z, local) != 0x04034b50) continue;
            int lNameLen = BitConverter.ToUInt16(z, local + 26);
            int lExtraLen = BitConverter.ToUInt16(z, local + 28);
            int at = local + 30 + lNameLen + lExtraLen;
            if (at + comp > z.Length) continue;

            var payload = new byte[comp];
            Array.Copy(z, at, payload, 0, comp);

            if ((flags & 1) != 0) payload = ZipCrypto(payload);          // encrypted entry
            var data = method == 8 ? Inflate(payload) : payload;
            yield return (name, data);
        }
    }

    /// <summary>
    /// Undo ZipCrypto, the old PKZIP stream cipher.
    /// </summary>
    /// <remarks>
    /// Three rolling keys seeded from the password; each plaintext byte advances them. The first
    /// twelve bytes are a header that is decrypted and discarded - they exist only to verify the
    /// password, which is fixed here, so nothing is checked.
    /// </remarks>
    static byte[] ZipCrypto(byte[] data)
    {
        uint k0 = 305419896, k1 = 591751049, k2 = 878082192;

        void Update(byte b)
        {
            k0 = Crc32.Step(k0, b);
            k1 = (k1 + (k0 & 0xff)) * 134775813 + 1;
            k2 = Crc32.Step(k2, (byte)(k1 >> 24));
        }

        byte Stream()
        {
            uint t = (k2 & 0xffff) | 2;
            return (byte)((t * (t ^ 1)) >> 8);
        }

        foreach (var pb in Password) Update(pb);

        var outv = new byte[Math.Max(0, data.Length - 12)];
        for (int i = 0; i < data.Length; i++)
        {
            byte plain = (byte)(data[i] ^ Stream());
            Update(plain);
            if (i >= 12) outv[i - 12] = plain;
        }
        return outv;
    }

    static byte[] Inflate(byte[] d)
    {
        using var src = new MemoryStream(d);
        using var inf = new DeflateStream(src, CompressionMode.Decompress);
        using var dst = new MemoryStream();
        inf.CopyTo(dst);
        return dst.ToArray();
    }
}

/// <summary>
/// CRC-32, and the texture hash Texmod itself uses.
/// </summary>
/// <remarks>
/// ⚠ THE TEXTURE HASH DOES NOT INVERT AT THE END. Texmod's convention is a plain CRC-32 run over
/// the top mip's bytes with the final complement left off, so a standard CRC-32 never matches and
/// every texture silently fails to be recognised.
/// </remarks>
internal static class Crc32
{
    static readonly uint[] Table = Build();

    static uint[] Build()
    {
        var t = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            t[n] = c;
        }
        return t;
    }

    public static uint Step(uint crc, byte b) => Table[(crc ^ b) & 0xff] ^ (crc >> 8);

    /// <summary>Texmod's texture hash: no final invert.</summary>
    /// <remarks>
    /// Takes a span rather than a raw pointer so this file stays safe code and can be shared with
    /// the launcher, which is not built with /unsafe. The caller in the overlay already has the
    /// pointer and makes the span itself.
    /// </remarks>
    public static uint TexmodHash(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (var b in data) crc = Step(crc, b);
        return crc;
    }
}
