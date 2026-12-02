using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay.Console;

/// <summary>
/// Shuriken flight speed: reads it, sets it, and measures it as a cross-check.
/// </summary>
/// <remarks>
/// A shuriken carries its own speed as a float, <c>m_fMetersPerSecond</c> at <c>+0x74</c>, so this
/// does not have to infer anything: it writes that field on every live shuriken each frame.
/// <para>
/// ⚠ THE SHURIKEN VTABLE'S SLOT 25 IS A THUNK, NOT AN OVERRIDE. It differs from the base class's
/// slot, which looks like <c>ZProjectileShuriken</c> replacing the update — it does not.
/// <c>0x6762c0</c> is five bytes, <c>e9 5b fe ff ff</c> = <c>jmp 0x676120</c>, then <c>cc</c>
/// padding. So the base body IS the shuriken's update, reached through that jump, and the vtable
/// filter below is what separates shuriken from the other deflectables that share it. Hooking the
/// thunk instead fails outright — no prologue to relocate — which is what "the frame-update hook
/// could not be installed" meant.
/// </para>
/// <para>
/// ⚠ THE ENGINE WRITES THE SPEED FIELD ITSELF, so the value is re-asserted rather than set once.
/// <c>ZProjectileShuriken</c>'s slot 40 (<c>0x6762d0</c>) does <c>fld dword [esi+0x74]</c> at
/// <c>0x676372</c> and <c>fstp dword [esi+0x74]</c> at <c>0x676381</c> — it recomputes the speed
/// from its own previous value. The write here happens at update entry, so every frame starts from
/// the asked-for speed. (Same reason the health ceiling in <see cref="Tuning"/> is re-asserted.)
/// </para>
/// <para>
/// The offsets are confirmed against RETAIL code, not only the prototype symbols: this function
/// reads <c>+0x78</c>, slot 40 reads and writes <c>+0x74</c>, matching the prototype's
/// <c>m_fTravelDistance</c> and <c>m_fMetersPerSecond</c>. The vtable is confirmed by RTTI —
/// <c>0x7a3854</c> carries the name <c>.?AVZProjectileShuriken@@</c>, 41 slots.
/// </para>
/// <para>
/// ⚠ TIMED WITH <see cref="Stopwatch"/>, NOT TickCount. The measurement samples intervals of about
/// one frame (~16 ms) and <c>Environment.TickCount64</c> only advances every ~15.6 ms, so elapsed
/// came out quantised to 0, 15 or 31 ms. Intervals reading 0 were then dropped by the "elapsed > 0"
/// filter, keeping only the samples that straddled a tick boundary — a biased subset divided by a
/// wrong interval, which produced confident, plausible, wrong numbers.
/// </para>
/// </remarks>
internal static unsafe class ShurikenSpeed
{
    /// <summary>
    /// The projectile frame update — the body a shuriken actually runs.
    /// </summary>
    /// <remarks>
    /// ⚠ DO NOT RE-AIM THIS AT THE SHURIKEN VTABLE'S OWN SLOT 25 (<c>0x6762c0</c>). It looks like
    /// an override, and it is not: it is a five-byte linker thunk, <c>e9 5b fe ff ff</c> =
    /// <c>jmp 0x676120</c>, followed by <c>cc</c> padding. Two things follow. A shuriken reaches
    /// THIS function, through that jump, so filtering by vtable here is correct; and an inline hook
    /// on the thunk cannot work, because there is no prologue to relocate — which is exactly what
    /// "the frame-update hook could not be installed" was.
    /// </remarks>
    const uint FN_PROJECTILE_FRAME_UPDATE = 0x676120;

    const uint VT_SHURIKEN = 0x7a3854;      // RTTI: .?AVZProjectileShuriken@@

    /// <summary>
    /// <c>m_bOwnerIsPlayer</c> — which separates Hiro's shuriken from a boss's.
    /// </summary>
    /// <remarks>
    /// ⚠ THE WATER BOSS THROWS SHURIKEN TOO, and they are the same class, so a speed override
    /// without this filter re-times a boss fight: its phases are tuned in seconds
    /// (<c>hard.waterboss.phase1.fMinShurikenInterval1</c>, <c>fShurikenStabDelay</c>,
    /// <c>fHockeyAttackDelay</c>), and a projectile that arrives far early or late is not what
    /// those numbers were balanced against. Retail reads this byte itself — <c>cmp byte
    /// [esi+0x30], imm8</c> at <c>0x6767ca</c> and <c>0x67689a</c> — so the offset is not just a
    /// prototype-symbol guess.
    /// </remarks>
    const int OWNER_IS_PLAYER = 0x30;

    const int SPEED = 0x74;                 // m_fMetersPerSecond
    const int TRAVEL_DISTANCE = 0x78;       // m_fTravelDistance
    const int MAX_TRAVEL = 0x7c;            // m_fMaxTravelDistance
    const int MAX_SAMPLES = 24;
    const string KEY_SET = "shurikenspeed";
    const string KEY_DEFAULT = "shurikenspeed_default";

    sealed class Sample(long tick, float distance)
    {
        /// <summary>A <see cref="Stopwatch"/> timestamp, not a millisecond tick count.</summary>
        public long LastTick = tick;
        public float LastDistance = distance;
        public float TotalDistance;
        public float LastSpeed;
        public float PeakSpeed;
        public float FieldSpeed;        // what the game itself says, m_fMetersPerSecond
        public bool Mine;               // m_bOwnerIsPlayer - a boss's are left alone
        public float MaxTravel;
        public double MovingMilliseconds;
        public int Intervals;
    }

    static readonly object _gate = new();
    static readonly Dictionary<nint, Sample> _samples = [];
    static bool _installed;
    static volatile bool _active;

    /// <summary>The speed to hold every live shuriken at, or null to leave the game's own.</summary>
    static volatile float _override = -1f;

    /// <summary>
    /// The game's own speed for the player's shuriken, read off a real one.
    /// </summary>
    /// <remarks>
    /// ⚠ IT HAS TO BE OBSERVED; THERE IS NO CONSTANT TO READ. The speed is not a tuning key — a
    /// search of the exe finds none (`demolevel.fShuriken = 12` is an ammo count) — it comes from
    /// the weapon's data, so the only honest source is <c>m_fMetersPerSecond</c> on a real shuriken
    /// BEFORE anything of ours writes to it. Recorded on a projectile's first frame, when the value
    /// is still what the engine spawned it with, and only while no override is active; otherwise it
    /// would record our own number back as the default. Kept in the save file so the answer is
    /// there in later sessions without throwing again.
    /// </remarks>
    static volatile float _default = -1f;

    public static bool Installed => _installed;

    /// <summary>Put the hook in. Both setting and measuring need it.</summary>
    static bool Install()
    {
        if (_installed) return true;
        var target = Mem.Va(FN_PROJECTILE_FRAME_UPDATE);
        if (!Mem.Readable(target, 16))
        {
            DevConsole.Log("shurikenspeed: the shuriken update address is not readable");
            return false;
        }
        if (!CtxHook.Attach(target, (IntPtr)(delegate* unmanaged[Cdecl]<Regs*, void>)&FrameUpdate))
        {
            DevConsole.Log("shurikenspeed: the frame-update hook could not be installed");
            return false;
        }
        _installed = true;
        return true;
    }

    /// <summary>Hold every shuriken at <paramref name="metersPerSecond"/> from now on.</summary>
    public static bool Set(float metersPerSecond)
    {
        if (!Install()) return false;
        _override = metersPerSecond;
        _active = true;             // track as well, so `show` can confirm it took
        UserSave.Set(KEY_SET, UserSave.Fixed(metersPerSecond));
        return true;
    }

    /// <summary>
    /// Re-apply a speed saved in an earlier session, at startup.
    /// </summary>
    /// <remarks>
    /// ⚠ WITHOUT THIS, `show shurikenspeed` AFTER A RESTART READS AS BROKEN. The speed lived only
    /// in this process, so a relaunch silently dropped it and the listing fell through to "not
    /// hooked yet — run `shurikenspeed start` first", which looks like the command forgetting how
    /// to work rather than like the setting being gone. fov, pov and binds already persist through
    /// the same file; this is the one tunable that did not.
    /// </remarks>
    public static void LoadSaved()
    {
        var d = UserSave.Num(KEY_DEFAULT);
        if (d is > 0 and < 10000) _default = d.Value;

        var v = UserSave.Num(KEY_SET);
        if (v is > 0 and <= 10000)
        {
            if (Set(v.Value)) Win32.Log($"shurikenspeed: restored {v.Value:0.##} m/s");
            return;
        }

        // ⚠ THE HOOK GOES IN EVEN WITH NOTHING SET, so the game's own speed can be observed.
        // Without it, `show shurikenspeed` could never answer "what is it normally?" until the
        // person had already changed it — which is the one case where the answer is gone.
        Install();
    }

    /// <summary>Measure without changing anything.</summary>
    public static bool Start()
    {
        if (!Install()) return false;
        lock (_gate) _samples.Clear();
        _active = true;
        return true;
    }

    public static void Stop()
    {
        _active = false;
        Show();
    }

    /// <summary>Back to the game's own speed, and stop tracking.</summary>
    public static void Reset()
    {
        _override = -1f;
        _active = false;
        lock (_gate) _samples.Clear();
        UserSave.Set(KEY_SET, null);
    }

    public static void Show()
    {
        List<string> lines = [];
        lock (_gate)
        {
            // ⚠ THE SETTING COMES FIRST AND ALONE. `show shurikenspeed` is asked to answer one
            // question — what is it set to — so the answer is the first line, with the probe's
            // bookkeeping after it rather than wrapped around it.
            string def = _default > 0 ? $"{_default:0.##} m/s" : "not seen yet";
            lines.Add(_override >= 0
                ? $"shurikenspeed = {_override:0.##} m/s  (default {def}; yours only, bosses keep theirs)"
                : $"shurikenspeed = {def}  (the game's default, nothing set)");
            foreach (var (projectile, s) in _samples
                         .OrderByDescending(e => e.Value.Intervals).Take(8))
            {
                // the measured units/s next to the game's own m/s is also the unit scale: divide
                // one by the other and that is how many game units a metre is.
                float average = s.MovingMilliseconds > 0
                    ? s.TotalDistance * 1000f / (float)s.MovingMilliseconds : 0;
                string scale = s.FieldSpeed > 0.01f && average > 0
                    ? $", {average / s.FieldSpeed:0.#} units per metre" : "";
                lines.Add($"  0x{projectile:x} {(s.Mine ? "yours" : "ENEMY, left alone")}: "
                          + $"game says {s.FieldSpeed:0.##} m/s, "
                          + $"measured avg {average:0.##} units/s (peak {s.PeakSpeed:0.##}), "
                          + $"flown {s.TotalDistance:0.##} of max {s.MaxTravel:0.##}{scale}");
            }
            if (_samples.Count == 0 && _active)
                lines.Add("  measuring: none in flight yet — throw one");
            else if (_samples.Count == 0 && _override < 0)
                lines.Add(_default > 0
                    ? "  `shurikenspeed <m/s>` to change it, `shurikenspeed start` to measure"
                    : "  throw one and the default shows here; `shurikenspeed <m/s>` to change it");
        }
        foreach (var line in lines) DevConsole.Log(line);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void FrameUpdate(Regs* regs)
    {
        if (regs == null) return;
        try
        {
            nint projectile = (nint)regs->Ecx;
            if (projectile < 0x1000000 || projectile >= 0x7ff00000) return;
            if (!Mem.Readable((IntPtr)projectile, MAX_TRAVEL + sizeof(float))) return;
            if (*(uint*)projectile != (uint)Mem.Va(VT_SHURIKEN)) return;

            // the player's shuriken only — a boss's are the same class and its fight is timed
            // around how long its own throws take to arrive
            bool mine = *(byte*)(projectile + OWNER_IS_PLAYER) != 0;

            // ⚠ THE WRITE GOES IN BEFORE THE ENGINE'S OWN, at function entry: the override
            // recomputes the field from its previous value further down, so a single write would
            // decay away over the next few frames.
            // ⚠ READ BEFORE WRITING. The default is only observable in the instant before our own
            // value lands on the field, so the read comes first and the override second.
            float spawnSpeed = *(float*)(projectile + SPEED);
            if (mine && _override < 0 && float.IsFinite(spawnSpeed)
                && spawnSpeed > _default && spawnSpeed is > 0 and < 10000)
            {
                _default = spawnSpeed;
                UserSave.Set(KEY_DEFAULT, UserSave.Fixed(spawnSpeed));
            }

            float want = _override;
            if (want >= 0 && mine) *(float*)(projectile + SPEED) = want;

            if (!_active) return;

            float distance = *(float*)(projectile + TRAVEL_DISTANCE);
            if (!float.IsFinite(distance) || distance < 0 || distance > 1000000) return;
            float fieldSpeed = *(float*)(projectile + SPEED);
            float maxTravel = *(float*)(projectile + MAX_TRAVEL);

            long now = Stopwatch.GetTimestamp();
            lock (_gate)
            {
                if (!_samples.TryGetValue(projectile, out var sample))
                {
                    if (_samples.Count >= MAX_SAMPLES)
                        _samples.Remove(_samples.MinBy(e => e.Value.LastTick).Key);
                    _samples[projectile] = new Sample(now, distance)
                        { FieldSpeed = fieldSpeed, MaxTravel = maxTravel, Mine = mine };
                    return;
                }

                double elapsedMs = (now - sample.LastTick) * 1000.0 / Stopwatch.Frequency;
                float delta = distance - sample.LastDistance;
                sample.FieldSpeed = fieldSpeed;
                sample.MaxTravel = maxTravel;
                sample.Mine = mine;

                // ⚠ A NEGATIVE DELTA MEANS A DIFFERENT PROJECTILE AT A REUSED ADDRESS, so the
                // sample is REPLACED, not merely re-based. The engine pools projectiles; keeping
                // the old totals silently averaged two separate throws together and reported the
                // result as one. (The same address-reuse trap the texture injector hit.)
                if (delta < -0.01f)
                {
                    _samples[projectile] = new Sample(now, distance)
                        { FieldSpeed = fieldSpeed, MaxTravel = maxTravel, Mine = mine };
                    return;
                }

                if (elapsedMs < 0 || elapsedMs > 3000)
                {
                    sample.LastTick = now;
                    sample.LastDistance = distance;
                    sample.LastSpeed = 0;
                    return;
                }

                // one frame is ~16 ms; anything past 250 is a stall, not travel
                if (elapsedMs is > 0 and <= 250 && delta > 0.0001f)
                {
                    float speed = (float)(delta * 1000.0 / elapsedMs);
                    if (float.IsFinite(speed) && speed < 100000)
                    {
                        sample.TotalDistance += delta;
                        sample.MovingMilliseconds += elapsedMs;
                        sample.LastSpeed = speed;
                        sample.PeakSpeed = Math.Max(sample.PeakSpeed, speed);
                        sample.Intervals++;
                    }
                }

                sample.LastTick = now;
                sample.LastDistance = distance;
            }
        }
        catch (Exception e)
        {
            _active = false;
            _override = -1f;
            Win32.Log("shurikenspeed: disabled after an error: " + e.Message);
        }
    }
}
