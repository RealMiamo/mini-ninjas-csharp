using System.Runtime.InteropServices;

namespace MiniNinjas.Studio.Ava;

/// <summary>
/// Plays one sound: 16-bit samples, from anywhere in it, once or over and over, with its own volume. Windows' own sound
/// output (winmm), nothing to install.
/// </summary>
/// <remarks>
/// The window's thread calls all of this. Each Play is a <see cref="Run"/>: a thread with the output open, which keeps four
/// short buffers filled and lets go of everything when it is stopped or through. A new one does not wait for the old one.
/// </remarks>
sealed class SoundPlayer : IDisposable
{
    short[] _pcm = [];
    int _channels = 1, _rate = 44100;
    long _at;                                   // where it stands while it is not playing (samples of one channel)
    Run? _run;
    volatile float _volume = 0.7f;
    volatile bool _loop;

    /// <summary>0 to 1. (Squared on the way out: half way is heard as about half.)</summary>
    public double Volume { get => _volume; set => _volume = (float)Math.Clamp(value, 0, 1); }
    public bool Loop { get => _loop; set => _loop = value; }

    public bool Loaded => _pcm.Length > 0;
    public bool Playing => _run is { Over: false };
    long Frames => _pcm.Length / _channels;
    public double Length => (double)Frames / _rate;
    /// <summary>In seconds.</summary>
    public double At => (double)(_run?.At ?? _at) / _rate;

    /// <summary>Why the last Play made no sound; asked for once.</summary>
    public string? TakeProblem()
    {
        if (_run is not { Over: true, Problem: { } p } r) return null;
        r.Problem = null;
        return p;
    }

    /// <summary>Another sound, from its beginning, not playing yet.</summary>
    public void Load(short[] pcm, int channels, int rate)
    {
        Halt();
        (_pcm, _channels, _rate, _at) = (pcm, Math.Max(1, channels), Math.Max(1, rate), 0);
    }

    public void Play()
    {
        if (Playing || !Loaded) return;
        Halt();
        if (_at >= Frames) _at = 0;
        _run = new Run(this, _at);
    }

    public void Pause() => Halt();

    /// <summary>To a place in it (seconds): playing goes on from there.</summary>
    public void Seek(double seconds)
    {
        bool on = Playing;
        Halt();
        _at = Math.Clamp((long)(seconds * _rate), 0, Frames);
        if (on && _at < Frames) _run = new Run(this, _at);
    }

    void Halt()
    {
        if (_run is not { } r) return;
        _at = Math.Min(r.At, Frames);
        r.Stop();
        _run = null;
    }

    public void Dispose() => Halt();

    // ── one time through ──────────────────────────────────────────────────────────────────

    sealed unsafe class Run
    {
        const int Buffers = 4, BufferMs = 40;

        readonly SoundPlayer _of;
        readonly AutoResetEvent _woken = new(false);
        readonly object _gate = new();
        readonly List<(long Played, long At)> _turns = [];      // from this much played on, it is at this place (a new one each time round)
        short[] _pcm;
        int _channels, _rate;
        double _scale = 1;                                      // (samples of the sound in one that is played)
        long _next, _written, _last;
        IntPtr _out;
        volatile bool _stop, _over;

        public bool Over => _over;
        public string? Problem;

        public Run(SoundPlayer of, long from)
        {
            (_of, _pcm, _channels, _rate, _next, _last) = (of, of._pcm, of._channels, of._rate, from, from);
            new Thread(Go) { IsBackground = true, Name = "sound", Priority = ThreadPriority.AboveNormal }.Start();
        }

        public void Stop() { _stop = true; try { _woken.Set(); } catch (ObjectDisposedException) { } }

        /// <summary>Where it is, as far as it is heard.</summary>
        public long At
        {
            get
            {
                lock (_gate)
                {
                    if (_out == 0) return _last;
                    var t = new Time { Type = TimeSamples };
                    if (waveOutGetPosition(_out, &t, (uint)sizeof(Time)) != 0) return _last;
                    long played = t.Type switch { TimeSamples => t.Value, TimeBytes => t.Value / (2 * _channels), _ => 0 };
                    played = Math.Min(played, _written);
                    for (int i = _turns.Count - 1; i >= 0; i--)
                        if (_turns[i].Played <= played) return _last = (long)((_turns[i].At + played - _turns[i].Played) * _scale);
                    return _last;
                }
            }
        }

        void Go()
        {
            byte* room = null;
            IntPtr dev = 0;
            try
            {
                uint err = Open(out dev);
                if (err is not (0 or BadDevice or NoDriver))
                {
                    // a rate or a number of channels this PC's output does not take: as 44100 in stereo, which all of them do
                    (_pcm, _scale) = (Plain(_pcm, _channels, _rate), _rate / 44100.0);
                    (_next, _channels, _rate) = ((long)(_next / _scale), 2, 44100);
                    err = Open(out dev);
                }
                if (err != 0) { Problem = err is BadDevice or NoDriver ? "Windows has no sound output to play it on." : $"Windows could not play it (error {err})."; return; }
                lock (_gate) { _turns.Add((0, _next)); _out = dev; }

                int per = Math.Max(64, _rate * BufferMs / 1000), size = per * _channels * 2;
                room = (byte*)NativeMemory.AllocZeroed((nuint)(Buffers * (sizeof(Head) + size)));
                var heads = (Head*)room;
                for (int i = 0; i < Buffers; i++)
                {
                    heads[i].Data = room + Buffers * sizeof(Head) + i * size;
                    heads[i].Length = (uint)size;
                    if (waveOutPrepareHeader(dev, &heads[i], (uint)sizeof(Head)) is > 0 and var bad) { Problem = $"Windows could not play it (error {bad})."; return; }
                }
                while (!_stop)
                {
                    bool queued = false;
                    for (int i = 0; i < Buffers && !_stop; i++)
                    {
                        if ((Volatile.Read(ref heads[i].Flags) & InQueue) != 0) { queued = true; continue; }
                        int n = Fill((short*)heads[i].Data, per);
                        if (n == 0) continue;
                        heads[i].Length = (uint)(n * _channels * 2);
                        if (waveOutWrite(dev, &heads[i], (uint)sizeof(Head)) is > 0 and var bad) { Problem = $"The sound output stopped (error {bad})."; return; }
                        queued = true;
                    }
                    if (!queued) { if (!_stop) { _woken.WaitOne(50); lock (_gate) { _out = 0; _last = (long)(_pcm.Length / _channels * _scale); } } break; }       // through
                    _woken.WaitOne(250);
                }
            }
            catch (Exception e) { Problem = e.Message; App.Log("SoundPlayer", e); }
            finally
            {
                if (dev != 0)
                {
                    _ = At;                             // (kept for whoever asks later)
                    lock (_gate) _out = 0;
                    waveOutReset(dev);
                    bool free = true;
                    if (room != null)
                        for (int i = 0; i < Buffers; i++)
                            if (waveOutUnprepareHeader(dev, (Head*)room + i, (uint)sizeof(Head)) == StillPlaying) free = false;
                    waveOutClose(dev);
                    if (room != null && free) NativeMemory.Free(room);
                }
                _over = true;
                _woken.Dispose();
            }
        }

        uint Open(out IntPtr dev)
        {
            var f = new Format
            {
                Tag = 1, Channels = (ushort)_channels, Rate = (uint)_rate, Bits = 16,
                Align = (ushort)(_channels * 2), PerSecond = (uint)(_rate * _channels * 2),
            };
            IntPtr d = 0;
            uint err = waveOutOpen(&d, uint.MaxValue, &f, _woken.SafeWaitHandle.DangerousGetHandle(), 0, CallbackEvent);
            dev = err == 0 ? d : 0;
            return err;
        }

        /// <summary>The next samples, as loud as it is set. Returns how many (of one channel); 0 when there are no more.</summary>
        int Fill(short* to, int per)
        {
            long all = _pcm.Length / _channels;
            float v = _of._volume; v *= v;
            int n = 0;
            while (n < per)
            {
                if (_next >= all)
                {
                    if (!_of._loop || all == 0) break;
                    _next = 0;
                    lock (_gate) _turns.Add((_written + n, 0));
                }
                int some = (int)Math.Min(per - n, all - _next);
                var from = _pcm.AsSpan((int)(_next * _channels), some * _channels);
                var into = to + n * _channels;
                for (int i = 0; i < from.Length; i++) into[i] = (short)(from[i] * v);
                _next += some; n += some;
            }
            lock (_gate) _written += n;
            return n;
        }

        /// <summary>44100 a second, two channels.</summary>
        static short[] Plain(short[] pcm, int channels, int rate)
        {
            long all = pcm.Length / channels, n = all * 44100 / rate;
            var to = new short[n * 2];
            double step = rate / 44100.0;
            for (long i = 0; i < n; i++)
            {
                double at = i * step; long a = Math.Min((long)at, all - 1), b = Math.Min(a + 1, all - 1); double part = at - a;
                for (int c = 0; c < 2; c++)
                {
                    int from = Math.Min(c, channels - 1);
                    to[i * 2 + c] = (short)(pcm[a * channels + from] * (1 - part) + pcm[b * channels + from] * part);
                }
            }
            return to;
        }
    }

    // ── winmm ───────────────────────────────────────────────────────────────────────────

    const uint TimeSamples = 2, TimeBytes = 4, CallbackEvent = 0x50000, InQueue = 0x10, BadDevice = 2, NoDriver = 6, StillPlaying = 33;

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    struct Format { public ushort Tag, Channels; public uint Rate, PerSecond; public ushort Align, Bits, Extra; }

    [StructLayout(LayoutKind.Sequential)]
    unsafe struct Head { public byte* Data; public uint Length, Recorded; public nuint User; public uint Flags, Loops; public void* Next; public nuint Reserved; }

    [StructLayout(LayoutKind.Sequential)]
    struct Time { public uint Type, Value, More; }

    [DllImport("winmm.dll")] static extern unsafe uint waveOutOpen(IntPtr* dev, uint which, Format* format, IntPtr callback, nuint user, uint flags);
    [DllImport("winmm.dll")] static extern unsafe uint waveOutPrepareHeader(IntPtr dev, Head* head, uint size);
    [DllImport("winmm.dll")] static extern unsafe uint waveOutUnprepareHeader(IntPtr dev, Head* head, uint size);
    [DllImport("winmm.dll")] static extern unsafe uint waveOutWrite(IntPtr dev, Head* head, uint size);
    [DllImport("winmm.dll")] static extern unsafe uint waveOutGetPosition(IntPtr dev, Time* time, uint size);
    [DllImport("winmm.dll")] static extern uint waveOutReset(IntPtr dev);
    [DllImport("winmm.dll")] static extern uint waveOutClose(IntPtr dev);
}
