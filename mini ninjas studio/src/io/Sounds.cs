using System.Buffers.Binary;
using System.Text;

namespace MiniNinjas.Studio.IO;

/// <summary>Where one sound lies and how it is packed.</summary>
sealed record SoundData(string File, long Offset, long Bytes, int Codec, int Channels, int Rate, long Frames, int Block)
{
    public double Seconds => Rate > 0 ? (double)Frames / Rate : 0;
    public bool Packed => Codec == GameSounds.Adpcm;
    /// <summary>As a .wav of 16 bits.</summary>
    public long WavBytes => 44 + Frames * Channels * 2;
}

/// <summary>One sound of the game, under the name the game knows it by ("SFX/Movement/Whoosh/Whoosh_001.wav").</summary>
sealed class GameSound(string name)
{
    public readonly string Name = name;
    /// <summary>The levels whose files name it.</summary>
    public readonly List<string> Levels = [];
    /// <summary>The sound in each language; "" is the one for everybody (what is spoken is English there).</summary>
    public readonly Dictionary<string, SoundData> By = [];
    /// <summary>It is read from PC_Def.str while it plays; the others are kept in memory, in the level's own file.</summary>
    public bool Streamed;

    public string Title => Name[(Name.LastIndexOf('/') + 1)..] is var f && f.EndsWith(".wav", StringComparison.OrdinalIgnoreCase) ? f[..^4] : Name[(Name.LastIndexOf('/') + 1)..];
    public string Folder => Name.LastIndexOf('/') is > 0 and var i ? Name[..i] : "";
    public SoundData Data(string language) => By.GetValueOrDefault(language) ?? By.GetValueOrDefault("") ?? By.Values.First();
}

/// <summary>
/// Every sound in the game's files (the author 2026-12-20: "can you add a audio section with all the sounds from the file").
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><b>A level's .WHD + .WAV</b> (beside its .zip): the sounds it keeps in memory. The .WHD is 16 bytes, then for each
///   sound its name (zero at the end, padded to 16) and one or more heads of 0x40 bytes: 0, where the name begins, the codec
///   (1 = 16-bit, 0x11 = IMA ADPCM), rate, bits, size unpacked, size in the .WAV, channels, place in the .WAV, samples over
///   all channels, block size, samples in a block. A codec with 0x800000 is one that is streamed: its place is in
///   PC_Def.str. Then seven more heads (0xC00000) may follow, one for each language.</item>
/// <item><b>PC_*.str</b>: the streamed ones, music and everything spoken. "IOISNDSTREAM", at 0x18 where the table is and how
///   many; a row is 0x48: number, place, size, place of the format, size of the format, hash, length and place of the name.
///   The format: codec (2 = 16-bit, 3 = IMA ADPCM), samples over all channels, channels, rate, bits, two words that mean
///   nothing, block size.</item>
/// </list>
/// The same sound is the same data in every level that has it. The films (.bik) have their own sound, which is not here.
/// </remarks>
static class GameSounds
{
    public const int Pcm = 1, Adpcm = 0x11;
    const uint Streamed = 0x800000;

    /// <summary>The languages there are files for. (PC_Eng.str is empty: English is in PC_Def.str.)</summary>
    public static readonly (string Key, string File, string Label)[] Languages =
        [("", "PC_Def.str", "English"), ("ger", "PC_Ger.str", "German"), ("fre", "PC_Fre.str", "French"), ("spa", "PC_Spa.str", "Spanish"), ("ita", "PC_Ita.str", "Italian"), ("dut", "PC_Dut.str", "Dutch")];

    /// <summary>All of them, by name. <paramref name="levels"/>: a level's name and its .zip. What could not be read goes to <paramref name="problem"/>.</summary>
    public static List<GameSound> Read(string gameDir, IEnumerable<KeyValuePair<string, string>> levels, Action<string>? problem = null)
    {
        var all = new Dictionary<string, GameSound>(StringComparer.OrdinalIgnoreCase);
        GameSound Of(string name) => all.TryGetValue(name, out var s) ? s : all[name] = new GameSound(name);

        foreach (var (key, file, _) in Languages)
        {
            var path = Path.Combine(gameDir, file);
            try
            {
                if (!File.Exists(path)) { if (key == "") problem?.Invoke(file + " is not in the game folder"); continue; }
                foreach (var (name, data) in ReadStream(path)) { var s = Of(name); s.By[key] = data; s.Streamed = true; }
            }
            catch (Exception e) { problem?.Invoke($"{file}: {e.Message}"); }
        }
        foreach (var (level, zip) in levels.OrderBy(l => l.Key, StringComparer.OrdinalIgnoreCase))
        {
            var stem = zip.EndsWith(".ORIG", StringComparison.OrdinalIgnoreCase) ? zip[..^5] : zip;
            var head = Path.ChangeExtension(stem, ".WHD"); var wav = Path.ChangeExtension(stem, ".WAV");
            if (!File.Exists(head) || !File.Exists(wav)) continue;
            try
            {
                foreach (var (name, data) in ReadLevel(head, wav))
                {
                    if (data is null && !all.ContainsKey(name)) { problem?.Invoke($"{level}: {name} is in no file"); continue; }
                    var s = Of(name);
                    if (data is not null) s.By.TryAdd("", data);
                    s.Levels.Add(level);
                }
            }
            catch (Exception e) { problem?.Invoke($"{level}: {e.Message}"); }
        }
        return [.. all.Values.Where(s => s.By.Count > 0).OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)];
    }

    static string Text(ReadOnlySpan<byte> b) => Encoding.Latin1.GetString(b);
    static uint U(ReadOnlySpan<byte> b, int at) => BinaryPrimitives.ReadUInt32LittleEndian(b[at..]);
    static long L(ReadOnlySpan<byte> b, int at) => BinaryPrimitives.ReadInt64LittleEndian(b[at..]);

    static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    /// <summary>A level's: the name, and where it is (null: streamed).</summary>
    static IEnumerable<(string Name, SoundData? Data)> ReadLevel(string head, string wav)
    {
        var d = File.ReadAllBytes(head);
        long room = new FileInfo(wav).Length;
        for (int p = 16; p < d.Length && d[p] != 0;)
        {
            int end = Array.IndexOf(d, (byte)0, p);
            if (end < 0) yield break;
            var name = Text(d.AsSpan(p, end - p));
            int q = p + (end - p + 16 & ~15), heads = 0;
            SoundData? data = null;
            for (; q + 0x40 <= d.Length && U(d, q) == 0 && U(d, q + 4) == p; q += 0x40)
            {
                if (heads++ > 0) continue;
                uint codec = U(d, q + 8);
                if ((codec & Streamed) != 0) continue;
                int channels = (int)U(d, q + 0x1c);
                data = Good(new(wav, U(d, q + 0x20), U(d, q + 0x18), (int)codec, channels, (int)U(d, q + 0xc), U(d, q + 0x24) / Math.Max(1, channels), (int)U(d, q + 0x28)), name, room);
            }
            if (heads == 0) throw new InvalidDataException($"{Path.GetFileName(head)} is not understood at 0x{p:x}");
            yield return (name, data);
            p = q;
        }
    }

    static IEnumerable<(string Name, SoundData Data)> ReadStream(string path)
    {
        using var f = Open(path);
        byte[] At(long at, int n) { var b = new byte[n]; f.Position = at; f.ReadExactly(b); return b; }
        var h = At(0, 0x30);
        if (Text(h.AsSpan(0, 12)) != "IOISNDSTREAM") throw new InvalidDataException("not a file of sounds");
        uint table = U(h, 0x18), count = U(h, 0x1c);
        if (count == 0) yield break;
        if (count > 100_000) throw new InvalidDataException($"{count} sounds?");
        var rows = At(table, (int)count * 0x48);
        for (int i = 0; i < count; i++)
        {
            int r = i * 0x48;
            long names = L(rows, r + 0x28);
            if (names is <= 0 or > 1000) throw new InvalidDataException($"row {i} is not understood");
            var name = Text(At(L(rows, r + 0x30), (int)names)).TrimEnd('\0');
            var w = At(L(rows, r + 0x18), 0x20);
            int codec = U(w, 0) switch { 2 => Pcm, 3 => Adpcm, var x => (int)x }, channels = (int)U(w, 8);
            yield return (name, Good(new(path, L(rows, r + 8), L(rows, r + 0x10), codec, channels, (int)U(w, 0xc), U(w, 4) / Math.Max(1, channels), (int)U(w, 0x1c)), name, f.Length));
        }
    }

    /// <summary>The same, when it makes sense.</summary>
    static SoundData Good(SoundData s, string name, long room)
    {
        if (s.Codec is not (Pcm or Adpcm) || s.Channels is < 1 or > 8 || s.Rate is < 100 or > 200_000 || s.Offset < 0 || s.Bytes < 0 || s.Offset + s.Bytes > room
            || s.Codec == Adpcm && s.Block <= 4 * s.Channels)
            throw new InvalidDataException($"{name} is not understood ({s})");
        return s;
    }

    // ── unpacking ───────────────────────────────────────────────────────────────────────────

    /// <summary>The sound itself: 16 bits, the channels in turn.</summary>
    public static short[] Decode(SoundData s)
    {
        var raw = new byte[s.Bytes];
        using (var f = Open(s.File)) { f.Position = s.Offset; f.ReadExactly(raw); }
        if (s.Codec == Pcm)
        {
            var pcm = new short[Math.Min(s.Frames * s.Channels, raw.Length / 2)];
            for (int i = 0; i < pcm.Length; i++) pcm[i] = BinaryPrimitives.ReadInt16LittleEndian(raw.AsSpan(i * 2));
            return pcm;
        }
        return Unpack(raw, s.Channels, s.Block, s.Frames);
    }

    static readonly int[] Steps =
    [
        7, 8, 9, 10, 11, 12, 13, 14, 16, 17, 19, 21, 23, 25, 28, 31, 34, 37, 41, 45, 50, 55, 60, 66, 73, 80, 88, 97, 107, 118, 130, 143, 157, 173, 190, 209, 230, 253,
        279, 307, 337, 371, 408, 449, 494, 544, 598, 658, 724, 796, 876, 963, 1060, 1166, 1282, 1411, 1552, 1707, 1878, 2066, 2272, 2499, 2749, 3024, 3327, 3660, 4026,
        4428, 4871, 5358, 5894, 6484, 7132, 7845, 8630, 9493, 10442, 11487, 12635, 13899, 15289, 16818, 18500, 20350, 22385, 24623, 27086, 29794, 32767,
    ];
    static readonly int[] Turns = [-1, -1, -1, -1, 2, 4, 6, 8];

    /// <summary>
    /// IMA ADPCM as in a .wav file: a block begins with the first sample and the step of each channel, then four bits a sample,
    /// eight samples of one channel and then eight of the next.
    /// </summary>
    static short[] Unpack(ReadOnlySpan<byte> raw, int channels, int block, long frames)
    {
        int inBlock = (block - 4 * channels) * 2 / channels + 1;
        long have = raw.Length / block * (long)inBlock;
        if (raw.Length % block is var rest && rest > 4 * channels) have += (rest - 4 * channels) / (4 * channels) * 8 + 1;
        var pcm = new short[Math.Min(frames, have) * channels];
        for (int b = 0; b * block < raw.Length; b++)
        {
            var part = raw.Slice(b * block, Math.Min(block, raw.Length - b * block));
            long first = (long)b * inBlock * channels;
            if (part.Length < 4 * channels || first >= pcm.Length) break;
            for (int c = 0; c < channels; c++)
            {
                int now = BinaryPrimitives.ReadInt16LittleEndian(part[(c * 4)..]), step = Math.Clamp((int)part[c * 4 + 2], 0, 88);
                long to = first + c;
                if (to < pcm.Length) pcm[to] = (short)now;
                for (int at = (channels + c) * 4; at + 4 <= part.Length; at += 4 * channels)
                    for (int k = 0; k < 8; k++)
                    {
                        int four = part[at + k / 2] >> (k & 1) * 4 & 15, size = Steps[step], by = size >> 3;
                        if ((four & 1) != 0) by += size >> 2;
                        if ((four & 2) != 0) by += size >> 1;
                        if ((four & 4) != 0) by += size;
                        now = Math.Clamp((four & 8) != 0 ? now - by : now + by, short.MinValue, short.MaxValue);
                        step = Math.Clamp(step + Turns[four & 7], 0, 88);
                        to += channels;
                        if (to < pcm.Length) pcm[to] = (short)now;
                    }
            }
        }
        return pcm;
    }

    /// <summary>A .wav anything can open: 16 bits, not packed.</summary>
    public static void WriteWav(string path, SoundData s) => WriteWav(path, Decode(s), s.Channels, s.Rate);

    public static void WriteWav(string path, short[] pcm, int channels, int rate)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        int size = pcm.Length * 2;
        var b = new byte[44 + size];
        void Put(int at, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(at), v);
        "RIFF"u8.CopyTo(b); Put(4, (uint)(36 + size)); "WAVEfmt "u8.CopyTo(b.AsSpan(8)); Put(16, 16);
        Put(20, 1 | (uint)channels << 16); Put(24, (uint)rate); Put(28, (uint)(rate * channels * 2)); Put(32, (uint)(channels * 2) | 16u << 16);
        "data"u8.CopyTo(b.AsSpan(36)); Put(40, (uint)size);
        for (int i = 0; i < pcm.Length; i++) BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(44 + i * 2), pcm[i]);
        File.WriteAllBytes(path, b);
    }

    // ── a check ─────────────────────────────────────────────────────────────────────────────

    /// <summary>Every sound unpacked, and what is odd about it. (A step between two blocks much bigger than those within them would mean it is read wrongly.)</summary>
    public static List<string> Check(string gameDir, IEnumerable<KeyValuePair<string, string>> levels)
    {
        var said = new List<string>(); var clock = System.Diagnostics.Stopwatch.StartNew();
        var all = Read(gameDir, levels, said.Add);
        said.Add($"{all.Count} sounds in {clock.ElapsedMilliseconds} ms: {all.Count(s => s.Streamed)} streamed, {all.Count(s => s.By.Count > 1)} in {all.Max(s => s.By.Count)} languages, {all.Count(s => s.Levels.Count == 0)} named by no level");
        clock.Restart();
        double seconds = 0; long bytes = 0; int bad = 0; var gate = new object();
        Parallel.ForEach(all.SelectMany(s => s.By.Select(b => (s.Name, b.Key, Data: b.Value))), new ParallelOptions { MaxDegreeOfParallelism = 4 }, x =>
        {
            string? odd = null;
            try
            {
                var pcm = Decode(x.Data);
                if (pcm.Length != x.Data.Frames * x.Data.Channels) odd = $"{pcm.Length / x.Data.Channels} of {x.Data.Frames} samples";
                else if (pcm.Length > 0 && pcm.All(p => p == 0)) odd = "silent";
                else if (x.Data.Packed)
                {
                    int inBlock = (x.Data.Block - 4) * 2 + 1; double across = 0, within = 0; int n = 0;
                    for (int i = inBlock; i + 1 < pcm.Length; i += inBlock) { across += Math.Abs(pcm[i] - pcm[i - 1]); within += (Math.Abs(pcm[i - 1] - pcm[i - 2]) + Math.Abs(pcm[i + 1] - pcm[i])) / 2.0; n++; }
                    if (n > 3 && across > within * 4 + n * 60) odd = $"jumps between its blocks: {across / n:0} against {within / n:0}";
                }
                if (pcm.Count(p => p is short.MaxValue or short.MinValue) is var top && top > pcm.Length / 20) odd += $" {top * 100 / pcm.Length}% at the top";
            }
            catch (Exception e) { odd = e.Message; }
            lock (gate) { seconds += x.Data.Seconds; bytes += x.Data.WavBytes; if (odd is not null) { bad++; if (bad < 60) said.Add($"odd: {x.Name} {x.Key} ({x.Data}): {odd}"); } }
        });
        said.Add($"{bad} odd; {TimeSpan.FromSeconds(seconds):h\\:mm\\:ss} of sound, {bytes / 1e9:0.00} GB as .wav; unpacked in {clock.Elapsed.TotalSeconds:0.0} s");
        return said;
    }
}
