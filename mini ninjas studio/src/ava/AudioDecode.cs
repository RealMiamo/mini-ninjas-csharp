using System.Runtime.InteropServices;
using MiniNinjas.Mods;

namespace MiniNinjas.Studio.Ava;

/// <summary>
/// A sound file of any kind Windows itself can play (.wav, .mp3, .m4a, .flac, .wma, .aiff...), as 16-bit samples: for a new
/// sound dropped on one of the game's (the Audio tab).
/// </summary>
/// <remarks>
/// A plain .wav is read here (<see cref="Wav.Read"/>). Everything else goes through Windows' own Media Foundation (its source
/// reader, which finds the decoder), so nothing has to be installed: what Windows cannot open is said in a sentence. ⚠ Called
/// through the interfaces' slots, the way the overlay calls the game's: no COM wrappers to keep alive or release by hand.
/// </remarks>
static unsafe class AudioDecode
{
    /// <summary>What the picker offers. (Anything else is tried all the same when it is dropped.)</summary>
    public static readonly string[] Patterns = ["*.wav", "*.mp3", "*.flac", "*.m4a", "*.aac", "*.wma", "*.ogg", "*.opus", "*.aif", "*.aiff", "*.mp4"];

    public static Pcm Read(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("the file is not there any more");
        if (new FileInfo(path).Length is 0) throw new InvalidDataException("the file is empty");
        if (Looks(path, "RIFF"u8))
            try { return Wav.Read(File.ReadAllBytes(path)); }
            catch (NotSupportedException) { }                   // a packed .wav: Windows may know it
        return Windows(path);
    }

    /// <summary>The same from the bytes of a file (a project keeps them): <paramref name="name"/> is its name, for its kind.</summary>
    public static Pcm Read(byte[] bytes, string name)
    {
        if (bytes.Length >= 4 && bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8))
            try { return Wav.Read(bytes); } catch (NotSupportedException) { }
        var dir = Path.Combine(Path.GetTempPath(), "MiniNinjasStudio", "sounds");
        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, Guid.NewGuid().ToString("N") + Path.GetExtension(name));
        try { File.WriteAllBytes(tmp, bytes); return Windows(tmp); }
        finally { try { File.Delete(tmp); } catch { } }
    }

    static bool Looks(string path, ReadOnlySpan<byte> magic)
    {
        Span<byte> b = stackalloc byte[4];
        using var f = File.OpenRead(path);
        return f.Read(b) == 4 && b.SequenceEqual(magic);
    }

    // ── Media Foundation ─────────────────────────────────────────────────────────────────────

    [DllImport("ole32.dll")] static extern int CoInitializeEx(IntPtr reserved, uint init);
    [DllImport("ole32.dll")] static extern void CoUninitialize();
    [DllImport("mfplat.dll")] static extern int MFStartup(uint version, uint flags);
    [DllImport("mfplat.dll")] static extern int MFShutdown();
    [DllImport("mfplat.dll")] static extern int MFCreateMediaType(out IntPtr type);
    [DllImport("mfreadwrite.dll", CharSet = CharSet.Unicode)] static extern int MFCreateSourceReaderFromURL(string url, IntPtr attributes, out IntPtr reader);

    const uint FirstAudio = 0xFFFFFFFD, AllStreams = 0xFFFFFFFE, EndOfStream = 0x2, Failed = 0x1;
    static Guid MajorType = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f"), Subtype = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    static Guid Audio = new("73647561-0000-0010-8000-00AA00389B71"), PcmType = new("00000001-0000-0010-8000-00AA00389B71"), FloatType = new("00000003-0000-0010-8000-00AA00389B71");
    static Guid ChannelsKey = new("37e48bf5-645e-4c5b-89de-ada9e29b696a"), RateKey = new("5faeeae7-0290-4c31-9e8a-c534f68d9dba"), BitsKey = new("f2deb57f-40fa-4764-aa33-ed4f2d1ff669");

    static void** V(IntPtr o) => *(void***)o;
    static void Release(IntPtr o) { if (o != 0) ((delegate* unmanaged[Stdcall]<IntPtr, uint>)V(o)[2])(o); }
    static void Check(int hr, string what) { if (hr < 0) throw new InvalidDataException($"{what} (0x{hr:x8})"); }

    // IMFAttributes: GetUINT32 7, GetGUID 10, SetUINT32 21, SetGUID 24 · IMFSourceReader: SetStreamSelection 4,
    // GetCurrentMediaType 6, SetCurrentMediaType 7, ReadSample 9 · IMFSample: ConvertToContiguousBuffer 41 · IMFMediaBuffer: Lock 3, Unlock 4
    static uint GetU32(IntPtr o, Guid key) { uint v; int hr = ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, uint*, int>)V(o)[7])(o, &key, &v); return hr < 0 ? 0 : v; }
    static Guid GetGuid(IntPtr o, Guid key) { Guid v; ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, Guid*, int>)V(o)[10])(o, &key, &v); return v; }
    static int SetGuid(IntPtr o, Guid key, Guid value) => ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, Guid*, int>)V(o)[24])(o, &key, &value);

    /// <summary>Windows decodes it, to 16 bits if it will (else floating point, which is turned into 16 bits).</summary>
    static Pcm Windows(string path)
    {
        int com = CoInitializeEx(0, 0);                         // (multithreaded; a thread that already is something else says so, and is fine)
        IntPtr reader = 0, want = 0, have = 0;
        bool started = false;
        try
        {
            Check(MFStartup(0x00020070, 0), "Windows' sound decoding could not be started");
            started = true;
            int hr = MFCreateSourceReaderFromURL(path, 0, out reader);
            if (hr < 0)
                // ⚠ .ogg: Windows has no reader for it that a program like this one may use, even with Microsoft's "Web Media
                // Extensions" installed (seen on the author's PC 2026-12-21: installed, and still refused)
                throw new InvalidDataException(Path.GetExtension(path).ToLowerInvariant() is ".ogg" or ".opus"
                    ? "Windows does not open .ogg files for programs like this one. Save it as .wav, .flac or .mp3 and try again"
                    : "Windows cannot open this kind of file. Save it as .wav, .flac or .mp3 and try again");
            var sel = (delegate* unmanaged[Stdcall]<IntPtr, uint, int, int>)V(reader)[4];
            sel(reader, AllStreams, 0);
            Check(sel(reader, FirstAudio, 1), "there is no sound in it");
            Check(MFCreateMediaType(out want), "Windows' sound decoding failed");
            SetGuid(want, MajorType, Audio);
            SetGuid(want, Subtype, PcmType);
            if (((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, int>)V(reader)[7])(reader, FirstAudio, 0, want) < 0)
            {
                SetGuid(want, Subtype, FloatType);
                Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, int>)V(reader)[7])(reader, FirstAudio, 0, want), "Windows cannot turn it into plain sound");
            }
            Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)V(reader)[6])(reader, FirstAudio, &have), "Windows' sound decoding failed");
            bool isFloat = GetGuid(have, Subtype) == FloatType;
            int channels = (int)GetU32(have, ChannelsKey), rate = (int)GetU32(have, RateKey), bits = (int)GetU32(have, BitsKey);
            if (channels is < 1 or > 16 || rate is < 1000 or > 400_000 || !(bits is 8 or 16 or 24 or 32 || isFloat && bits is 32 or 64))
                throw new InvalidDataException($"Windows gives it as {channels} channels at {rate} Hz, {bits} bits, which cannot be used");

            using var raw = new MemoryStream();
            var read = (delegate* unmanaged[Stdcall]<IntPtr, uint, uint, uint*, uint*, long*, IntPtr*, int>)V(reader)[9];
            long limit = (long)rate * channels * (bits / 8) * 60 * 20;      // (20 minutes: more than any game sound could be)
            while (true)
            {
                uint stream, flags; long time; IntPtr sample = 0;
                Check(read(reader, FirstAudio, 0, &stream, &flags, &time, &sample), "Windows could not read all of it");
                try
                {
                    if ((flags & Failed) != 0) throw new InvalidDataException("Windows could not read all of it");
                    if (sample != 0)
                    {
                        IntPtr buffer = 0;
                        Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)V(sample)[41])(sample, &buffer), "Windows could not read all of it");
                        try
                        {
                            byte* at; uint max, len;
                            Check(((delegate* unmanaged[Stdcall]<IntPtr, byte**, uint*, uint*, int>)V(buffer)[3])(buffer, &at, &max, &len), "Windows could not read all of it");
                            raw.Write(new ReadOnlySpan<byte>(at, (int)len));
                            ((delegate* unmanaged[Stdcall]<IntPtr, int>)V(buffer)[4])(buffer);
                        }
                        finally { Release(buffer); }
                    }
                }
                finally { Release(sample); }
                if ((flags & EndOfStream) != 0) break;
                if (raw.Length > limit) throw new InvalidDataException("it is longer than 20 minutes");
            }
            if (raw.Length == 0) throw new InvalidDataException("there is no sound in it");
            return Wav.FromRaw(raw.GetBuffer().AsSpan(0, (int)raw.Length), bits, isFloat, channels, rate);
        }
        finally
        {
            Release(have); Release(want); Release(reader);
            if (started) MFShutdown();
            if (com >= 0) CoUninitialize();
        }
    }
}
