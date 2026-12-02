using System.Diagnostics;
using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay.Console;

/// <summary>
/// The standing gameplay overrides: stamina, damage taken, the health ceiling, the frame cap.
/// </summary>
/// <remarks>
/// ⚠ EVERY ONE OF THESE IS A WATCHER, NOT A ONE-OFF WRITE, and that is not a shortcut around
/// hooking — it is what the JS console does, for a reason in each case. The level re-inits the
/// health ceiling from the 150.0 config default on every load and respawn. Stamina and damage are
/// scaled PER-FRAME DELTAS: the override is "let the game move the number, then re-scale how far
/// it moved", which is why there is a <c>Prev</c> for each and why losing the player resets it to
/// null rather than zero (a stale Prev across a load would read as a colossal hit).
/// <para>
/// The tick runs from EndScene, so "per frame" is literal and no timer is involved.
/// </para>
/// </remarks>
internal static unsafe class Tuning
{
    const int SHADOWKI = 0x109d0, SHADOWKI_USETIME = 0x109d8;   // m_fShadowKi, its recovery gate

    // stamina: fractions, null = the game's own behaviour
    public static float? Drain, Recover, Delay;
    static float? _kiPrev;
    static long _lastDrainMs;

    // damage taken: a fraction of each drop
    public static float? DamageTaken;
    static float? _hpPrev;

    // the health ceiling, re-asserted because the level keeps putting 150 back
    public static float? MaxOverride;
    public static bool Hardcore;

    // frame cap
    public static int MaxFps;
    static long _nextTick;
    static readonly long _qpcFreq = Stopwatch.Frequency;

    public static bool StaminaActive => Drain is not null || Recover is not null || Delay is not null;

    /// <summary>One pass of every standing override. Called from the render thread each frame.</summary>
    public static void Tick()
    {
        var pl = GameApi.Player();
        if (pl == IntPtr.Zero) { _kiPrev = null; _hpPrev = null; return; }   // menus / loading
        if (StaminaActive) Stamina(pl);
        if (DamageTaken is not null || MaxOverride is not null) Health();
    }

    static void Stamina(IntPtr pl)
    {
        try
        {
            var f = (float*)(pl + SHADOWKI);
            float cur = *f;
            if (_kiPrev is null) { _kiPrev = cur; _lastDrainMs = Environment.TickCount64; return; }
            float d = cur - _kiPrev.Value;

            // ⚠ RISING IS DRAINING. m_fShadowKi is a "used" accumulator, so sprinting pushes it UP
            // and resting pulls it DOWN - the opposite way round from a stamina bar on screen.
            if (d > 1e-6f)
            {
                _lastDrainMs = Environment.TickCount64;
                if (Drain is not null)
                {
                    float s = Math.Max(0, _kiPrev.Value + d * Drain.Value);
                    *f = s; _kiPrev = s;
                }
                else _kiPrev = cur;
                return;
            }

            if (Delay is not null && cur > 0)
            {
                float elapsed = (Environment.TickCount64 - _lastDrainMs) / 1000f;
                if (elapsed < Delay.Value)
                {
                    if (cur < _kiPrev.Value - 1e-6f) *f = _kiPrev.Value;   // undo an early recovery
                    return;                                                // hold, keep _kiPrev
                }
                try { *(float*)(pl + SHADOWKI_USETIME) = 0; } catch { }    // release the game's gate
            }

            if (d < -1e-6f && Recover is not null)
            {
                float s2 = Math.Max(0, _kiPrev.Value + d * Recover.Value);
                *f = s2; _kiPrev = s2;
            }
            else _kiPrev = cur;
        }
        catch { _kiPrev = null; }
    }

    static void Health()
    {
        var hp = GameApi.Health();
        if (hp == IntPtr.Zero) { _hpPrev = null; return; }
        try
        {
            if (MaxOverride is not null)
            {
                var mx = (float*)(hp + 8);
                if (Math.Abs(*mx - MaxOverride.Value) > 1e-3f) *mx = MaxOverride.Value;
                // ⚠ CLAMP CURRENT EVERY TICK, not only when the ceiling drifted. The game's own heal
                // sets current to an absolute value with no regard for the ceiling at all, so a heal
                // sails straight past an override that has already settled.
                var cr = (float*)(hp + 4);
                if (*cr > MaxOverride.Value) *cr = MaxOverride.Value;      // down only, never a top-up
            }
            if (DamageTaken is not null)
            {
                var f = (float*)(hp + 4);
                float cur = *f;
                if (_hpPrev is null) { _hpPrev = cur; return; }
                if (cur < _hpPrev.Value - 1e-4f)                           // took damage this frame
                {
                    float scaled = _hpPrev.Value - (_hpPrev.Value - cur) * DamageTaken.Value;
                    scaled = Math.Clamp(scaled, 0, *(float*)(hp + 8));
                    *f = scaled; _hpPrev = scaled;
                }
                else _hpPrev = cur;                                        // healed or idle: follow
            }
        }
        catch { _hpPrev = null; }
    }

    public static void SetMax(float? n)
    {
        MaxOverride = n;
        if (n is null) return;
        var hp = GameApi.Health();
        if (hp == IntPtr.Zero) return;
        try
        {
            *(float*)(hp + 8) = n.Value;
            if (*(float*)(hp + 4) > n.Value) *(float*)(hp + 4) = n.Value;
        }
        catch { }
    }

    public static void SetFps(int n)
    {
        MaxFps = n <= 0 ? 0 : Math.Clamp(n, 5, 1000);
        _nextTick = 0;
        if (MaxFps > 0) Win32.BeginTimePeriod();
    }

    /// <summary>Hold the frame back to the cap. Called at the end of EndScene.</summary>
    public static void Pace()
    {
        if (MaxFps <= 0) return;
        long target = _qpcFreq / MaxFps;
        long now = Stopwatch.GetTimestamp();
        if (_nextTick == 0) { _nextTick = now + target; return; }
        long wait = _nextTick - now;
        if (wait > 0)
        {
            // coarse sleep for the bulk, spin for the last millisecond so the cap is actually hit
            int ms = (int)(wait * 1000 / _qpcFreq) - 1;
            if (ms > 0) Thread.Sleep(ms);
            while (Stopwatch.GetTimestamp() < _nextTick) Thread.SpinWait(1);
        }
        _nextTick = Math.Max(Stopwatch.GetTimestamp(), _nextTick + target);
    }

    public static string Pct(float? v) => v is null ? "100% (default)" : $"{Math.Round(v.Value * 100)}%";
}
