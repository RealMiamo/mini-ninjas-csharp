using System.Buffers.Binary;

namespace MiniNinjas.Mods;

/// <summary>A sound as 16-bit samples, the channels in turn.</summary>
public sealed record Pcm(short[] Data, int Channels, int Rate)
{
    public long Frames => Channels > 0 ? Data.Length / Channels : 0;
    public double Seconds => Rate > 0 ? (double)Frames / Rate : 0;
}

/// <summary>
/// .wav files: read whatever kind of plain one there is (8, 16, 24 or 32 bits, or floating point), written as the one kind the
/// game plays without unpacking (16 bits). And the two changes a new sound may need before it goes into the game.
/// </summary>
/// <remarks>
/// (the author 2026-12-20: "on audio can you add hover audio file over an existing one too replace it for a mod".) The game plays
/// nothing faster than 44,100 Hz, and a sound that is placed in the world is mono: <see cref="Fit"/> makes a new one so.
/// </remarks>
public static class Wav
{
    /// <summary>The fastest the game's own sounds are, and so what a new one is made to be at most.</summary>
    public const int MaxRate = 44100;

    /// <summary>The sound in a .wav. A kind it cannot read (packed ones, like the game's own) is a <see cref="NotSupportedException"/>.</summary>
    public static Pcm Read(ReadOnlySpan<byte> f)
    {
        if (f.Length < 12 || !f[..4].SequenceEqual("RIFF"u8) || !f.Slice(8, 4).SequenceEqual("WAVE"u8))
            throw new InvalidDataException("it is not a .wav file");
        int tag = -1, channels = 0, rate = 0, bits = 0, align = 0;
        ReadOnlySpan<byte> data = default;
        bool haveData = false;
        for (int p = 12; p + 8 <= f.Length;)
        {
            var id = f.Slice(p, 4);
            long size = BinaryPrimitives.ReadUInt32LittleEndian(f[(p + 4)..]);
            int body = p + 8;
            long end = Math.Min(f.Length, body + size);           // (a "data" that says more than there is: what there is)
            if (id.SequenceEqual("fmt "u8) && end - body >= 16)
            {
                var c = f[body..];
                tag = BinaryPrimitives.ReadUInt16LittleEndian(c);
                channels = BinaryPrimitives.ReadUInt16LittleEndian(c[2..]);
                rate = (int)BinaryPrimitives.ReadUInt32LittleEndian(c[4..]);
                align = BinaryPrimitives.ReadUInt16LittleEndian(c[12..]);
                bits = BinaryPrimitives.ReadUInt16LittleEndian(c[14..]);
                if (tag == 0xFFFE && end - body >= 40) tag = BinaryPrimitives.ReadUInt16LittleEndian(c[24..]);   // WAVE_FORMAT_EXTENSIBLE: its kind
            }
            else if (id.SequenceEqual("data"u8) && !haveData) { data = f[body..(int)end]; haveData = true; }
            p = (int)Math.Min(int.MaxValue, body + size + (size & 1));
        }
        if (tag < 0 || !haveData) throw new InvalidDataException("the .wav has no sound in it");
        if (channels is < 1 or > 16 || rate is < 1000 or > 400_000) throw new InvalidDataException($"the .wav says {channels} channels at {rate} Hz");
        bool fl = tag == 3;
        if (!(tag == 1 && bits is 8 or 16 or 24 or 32 || fl && bits is 32 or 64) || align != channels * bits / 8)
            throw new NotSupportedException($"this kind of .wav ({(tag == 1 || fl ? $"{bits} bits" : $"kind 0x{tag:x}")}) cannot be read here");
        return FromRaw(data, bits, fl, channels, rate);
    }

    /// <summary>Samples as they lie in a file (little-endian; 8 bits are unsigned) to 16 bits.</summary>
    public static Pcm FromRaw(ReadOnlySpan<byte> raw, int bits, bool isFloat, int channels, int rate)
    {
        int step = bits / 8;
        long n = raw.Length / step / channels * channels;
        if (n > int.MaxValue / 2) throw new InvalidDataException("the sound is too long");
        var o = new short[n];
        static short Clip(double v) => (short)Math.Clamp(Math.Round(v * 32768.0), short.MinValue, short.MaxValue);
        for (int i = 0; i < o.Length; i++)
        {
            var s = raw.Slice(i * step, step);
            o[i] = (bits, isFloat) switch
            {
                (8, false) => (short)((s[0] - 128) << 8),
                (16, false) => BinaryPrimitives.ReadInt16LittleEndian(s),
                (24, false) => (short)((s[2] << 24 | s[1] << 16 | s[0] << 8) >> 16),
                (32, false) => (short)(BinaryPrimitives.ReadInt32LittleEndian(s) >> 16),
                (32, true) => Clip(BinaryPrimitives.ReadSingleLittleEndian(s)),
                (64, true) => Clip(BinaryPrimitives.ReadDoubleLittleEndian(s)),
                _ => throw new NotSupportedException($"{bits}-bit samples"),
            };
        }
        return new Pcm(o, channels, rate);
    }

    /// <summary>A .wav of 16 bits.</summary>
    public static byte[] Write(Pcm p)
    {
        int size = p.Data.Length * 2;
        var b = new byte[44 + size];
        void Put(int at, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(at), v);
        "RIFF"u8.CopyTo(b); Put(4, (uint)(36 + size)); "WAVEfmt "u8.CopyTo(b.AsSpan(8)); Put(16, 16);
        Put(20, 1 | (uint)p.Channels << 16); Put(24, (uint)p.Rate); Put(28, (uint)(p.Rate * p.Channels * 2)); Put(32, (uint)(p.Channels * 2) | 16u << 16);
        "data"u8.CopyTo(b.AsSpan(36)); Put(40, (uint)size);
        p.Data.AsSpan().CopyTo(System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(b.AsSpan(44)));
        return b;
    }

    /// <summary>As the game wants it: <paramref name="channels"/> channels (those of the sound it replaces), and not faster than it plays.</summary>
    public static Pcm Fit(Pcm p, int channels)
    {
        if (p.Rate > MaxRate) p = Resample(p, MaxRate);
        return p.Channels == channels ? p : Channels(p, channels);
    }

    /// <summary>
    /// Another number of channels. To one: all of them together. From one: the same in each. Otherwise each of the new ones is
    /// made of the old ones that lie on its side (the even ones left, the odd ones right, as .wav files lay them out).
    /// </summary>
    public static Pcm Channels(Pcm p, int to)
    {
        int from = p.Channels;
        long frames = p.Frames;
        var o = new short[frames * to];
        for (long f = 0; f < frames; f++)
        {
            var src = p.Data.AsSpan((int)(f * from), from);
            for (int c = 0; c < to; c++)
            {
                if (from == 1) { o[f * to + c] = src[0]; continue; }
                int sum = 0, n = 0;
                for (int k = 0; k < from; k++)
                    if (to == 1 || k % to == c % to) { sum += src[k]; n++; }
                o[f * to + c] = (short)(n == 0 ? 0 : sum / n);
            }
        }
        return new Pcm(o, to, p.Rate);
    }

    /// <summary>
    /// The same sound at another rate: windowed sinc (a Blackman window over 16 zero crossings), low-passed below the new
    /// rate's half when going down, so nothing above it folds back as a whistle.
    /// </summary>
    public static Pcm Resample(Pcm p, int rate)
    {
        if (p.Rate == rate || p.Frames == 0) return p with { Rate = rate };
        int ch = p.Channels;
        double ratio = (double)rate / p.Rate, cut = Math.Min(1.0, ratio) * 0.97;
        int half = (int)Math.Ceiling(Zeros / cut);
        long frames = (long)Math.Floor(p.Frames * ratio);
        var o = new short[frames * ch];
        var src = p.Data;
        long inFrames = p.Frames;
        var kernel = Kernel.Value;
        Parallel.For(0, (int)((frames + 4095) / 4096), block =>
        {
            var taps = new double[2 * half];
            var sums = new double[ch];
            for (long f = block * 4096L, last = Math.Min(frames, f + 4096); f < last; f++)
            {
                double at = f / ratio, weight = 0;
                long first = (long)Math.Floor(at) - half + 1;
                // the weights, once for all the channels (from the table, between its two nearest points)
                for (int t = 0; t < taps.Length; t++)
                {
                    double x = Math.Abs(at - (first + t)) * cut * Steps;
                    int i = (int)x;
                    double h = i >= Zeros * Steps ? 0 : kernel[i] + (kernel[i + 1] - kernel[i]) * (x - i);
                    taps[t] = h; weight += h;
                }
                Array.Clear(sums);
                for (int t = 0; t < taps.Length; t++)
                {
                    long k = first + t;
                    if (k < 0 || k >= inFrames || taps[t] == 0) continue;
                    long b = k * ch;
                    for (int c = 0; c < ch; c++) sums[c] += taps[t] * src[b + c];
                }
                for (int c = 0; c < ch; c++)
                    o[f * ch + c] = (short)Math.Clamp(Math.Round(weight > 0 ? sums[c] / weight : 0), short.MinValue, short.MaxValue);
            }
        });
        return new Pcm(o, ch, rate);
    }

    const int Zeros = 16, Steps = 512;

    /// <summary>The windowed sinc from 0 to <see cref="Zeros"/> zero crossings, <see cref="Steps"/> points to each.</summary>
    static readonly Lazy<double[]> Kernel = new(() =>
    {
        var k = new double[Zeros * Steps + 2];
        for (int i = 0; i < k.Length; i++)
        {
            double x = (double)i / Steps;
            if (x >= Zeros) continue;
            double sinc = x == 0 ? 1 : Math.Sin(Math.PI * x) / (Math.PI * x);
            k[i] = sinc * (0.42 + 0.5 * Math.Cos(Math.PI * x / Zeros) + 0.08 * Math.Cos(2 * Math.PI * x / Zeros));
        }
        return k;
    });
}
