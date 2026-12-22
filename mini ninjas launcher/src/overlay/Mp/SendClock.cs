using System.Diagnostics;

namespace MiniNinjas.Overlay.Mp;

/// <summary>
/// When our next position is due, at the session's rate.
/// </summary>
/// <remarks>
/// ⚠ NOT Environment.TickCount64, which moves in steps of 15-16 ms: "16 ms from now" was two of them, so a session at 60
/// got our position 32 times a second (2026-12-16). And the next one counts from when this one was DUE, not from now:
/// each is a little late, and that added up.
/// </remarks>
sealed class SendClock
{
    public const int MaxHz = 64;

    double _next;

    static double Now => Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency;

    public bool Due(int hz)
    {
        double now = Now;
        if (now < _next) return false;
        double every = 1000.0 / Math.Clamp(hz, 1, MaxHz);
        _next = now - _next > 4 * every ? now + every : _next + every;     // far behind (a level loaded): start over
        return true;
    }

    /// <summary>Microseconds until then, 50 ms at most: how long the socket may be waited on.</summary>
    public int Wait() => (int)(Math.Clamp(_next - Now, 0, 50) * 1000);
}
