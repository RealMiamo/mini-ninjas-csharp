using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay.Console;

/// <summary>
/// `timescale <n>%` -- the whole game faster or slower (a Cheat-Engine-style clock speedhack).
/// </summary>
/// <remarks>
/// Ported from the JS console: the real clock call runs and only its RESULT is rescaled,
/// <c>fake = fakeBase + (real - realBase) * factor</c>, rebased on every change so the game never
/// sees time jump. Different from `timestop`/`slowdown`, which take the game's OWN slow-downs out.
/// <para>
/// ⚠ THE GAME'S IMPORT SLOTS, NOT THE KERNEL32 FUNCTIONS. ninja.exe reads time through
/// QueryPerformanceCounter and GetTickCount (it imports no timeGetTime); patching its import table
/// rescales only the game, so the overlay, .NET and the network clock keep real time. Patched on
/// first use, so a session that never asks for it runs on the untouched clock.
/// </para>
/// </remarks>
static unsafe class Speed
{
    static IntPtr _realQpc, _realTick;
    static bool _installed, _tried;
    static readonly object _gate = new();
    static double _factor = 1.0;
    static long _qReal, _qFake, _qLast;          // QPC: base pair and last real reading
    static uint _tReal, _tFake, _tLast;          // GetTickCount: the same

    public static double Factor => _factor;

    static bool Install()
    {
        if (_installed) return true;
        if (_tried) return false;
        _tried = true;
        var q = Mem.IatSlot("KERNEL32.dll", "QueryPerformanceCounter");
        var t = Mem.IatSlot("KERNEL32.dll", "GetTickCount");
        if (q == null) { Win32.Log("timescale: the game imports no QueryPerformanceCounter - not patched"); return false; }
        _realQpc = *q;
        long now;
        ((delegate* unmanaged[Stdcall]<long*, int>)_realQpc)(&now);
        _qReal = _qFake = _qLast = now;
        delegate* unmanaged[Stdcall]<long*, int> qd = &QpcDetour;
        Mem.WritePtr(q, (IntPtr)qd);
        if (t != null)
        {
            _realTick = *t;
            uint tn = ((delegate* unmanaged[Stdcall]<uint>)_realTick)();
            _tReal = _tFake = _tLast = tn;
            delegate* unmanaged[Stdcall]<uint> td = &TickDetour;
            Mem.WritePtr(t, (IntPtr)td);
        }
        _installed = true;
        Win32.Log($"timescale: game clock patched (QueryPerformanceCounter{(t != null ? " + GetTickCount" : "")})");
        return true;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int QpcDetour(long* outp)
    {
        int ok = ((delegate* unmanaged[Stdcall]<long*, int>)_realQpc)(outp);
        if (ok == 0 || outp == null) return ok;
        lock (_gate)
        {
            long real = *outp;
            _qLast = real;
            *outp = _qFake + (long)((real - _qReal) * _factor);
        }
        return ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static uint TickDetour()
    {
        uint real = ((delegate* unmanaged[Stdcall]<uint>)_realTick)();
        lock (_gate)
        {
            _tLast = real;
            return unchecked(_tFake + (uint)((real - _tReal) * _factor));
        }
    }

    /// <summary>Change speed without a jump: what the game has seen so far becomes the new base.</summary>
    static void Set(double f)
    {
        lock (_gate)
        {
            _qFake += (long)((_qLast - _qReal) * _factor); _qReal = _qLast;
            _tFake = unchecked(_tFake + (uint)((_tLast - _tReal) * _factor)); _tReal = _tLast;
            _factor = f;
        }
    }

    public static void Run(string[] a)
    {
        var w = a.Length > 1 ? a[1].Trim().TrimEnd('%').ToLowerInvariant() : "";
        if (w is "" or "show")
        {
            DevConsole.Log($"timescale {_factor * 100:0.#}%   (`timescale 50` = half speed, `timescale 200` = double, `timescale reset`)");
            return;
        }
        double pct;
        if (w is "reset" or "off" or "default" or "normal") pct = 100;
        else if (!double.TryParse(w, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out pct)
                 || pct < 1 || pct > 1000)
        { DevConsole.Log("usage: timescale <1-1000>%   (100 = normal) | timescale reset"); return; }

        if (!Install()) { DevConsole.Log("timescale: could not patch the game's clock (see the log)"); return; }
        Set(pct / 100.0);
        DevConsole.Log($"timescale {pct:0.#}%" + (pct == 100 ? "   (normal)" : pct < 100 ? "   (slower)" : "   (faster)"));
    }

    /// <summary>For `reset timescale` / `reset all`.</summary>
    public static void Reset() { if (_installed) Set(1.0); }
}
