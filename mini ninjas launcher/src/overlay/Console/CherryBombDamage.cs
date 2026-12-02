using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay.Console;

/// <summary>Optional base-damage override for the Cherry Bomb's generic explosion object.</summary>
internal static unsafe class CherryBombDamage
{
    const uint DAMAGE_HELPER = 0x67c6a0;
    const int OUTER_RADIUS = 0x30, INNER_RADIUS = 0x34, HEIGHT = 0x38, BASE_DAMAGE = 0x3c;
    const float DEFAULT_DAMAGE = 75f;
    const float TIMEBOMB_OUTER_RADIUS = 1300f, TIMEBOMB_INNER_RADIUS = 200f;
    const float TIMEBOMB_HEIGHT = 1000f, TIMEBOMB_DEFAULT_DAMAGE = 160f;

    public static float? Override;
    public static float? TimeBombOverride;
    static bool _installed;
    static int _calls, _matches, _timeBombMatches, _lastOuter, _lastInner, _lastHeight, _lastBaseDamage;

    public static bool Install()
    {
        if (_installed) return true;
        bool ok = CtxHook.Attach(Mem.Va(DAMAGE_HELPER),
            (IntPtr)(delegate* unmanaged[Cdecl]<Regs*, void>)&BeforeDamage);
        _installed = ok;
        Win32.Log($"cherry bomb damage hook: {(ok ? "installed" : "failed")}");
        return ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void BeforeDamage(Regs* r)
    {
        // This helper is shared by explosions. Match the Cherry Bomb geometry sampled in-game
        // before touching the base-damage field.
        var obj = (IntPtr)r->Ecx;
        if (obj == IntPtr.Zero || !Mem.Readable(obj + OUTER_RADIUS, 0x10)) return;
        float outer = *(float*)(obj + OUTER_RADIUS);
        float inner = *(float*)(obj + INNER_RADIUS);
        float height = *(float*)(obj + HEIGHT);
        float baseDamage = *(float*)(obj + BASE_DAMAGE);
        Interlocked.Increment(ref _calls);
        Volatile.Write(ref _lastOuter, BitConverter.SingleToInt32Bits(outer));
        Volatile.Write(ref _lastInner, BitConverter.SingleToInt32Bits(inner));
        Volatile.Write(ref _lastHeight, BitConverter.SingleToInt32Bits(height));
        Volatile.Write(ref _lastBaseDamage, BitConverter.SingleToInt32Bits(baseDamage));
        if (Math.Abs(outer - 700f) <= 0.01f && Math.Abs(inner - 150f) <= 0.01f
            && Math.Abs(height - 1000f) <= 0.01f)
        {
            Interlocked.Increment(ref _matches);
            *(float*)(obj + BASE_DAMAGE) = Override ?? DEFAULT_DAMAGE;
        }

        // Time Bomb configuration observed in-game: 1300 / 200 / 1000, base damage 160.
        // Keep this separate from the Cherry Bomb geometry so the command cannot affect it.
        if (Math.Abs(outer - TIMEBOMB_OUTER_RADIUS) <= 0.01f
            && Math.Abs(inner - TIMEBOMB_INNER_RADIUS) <= 0.01f
            && Math.Abs(height - TIMEBOMB_HEIGHT) <= 0.01f)
        {
            Interlocked.Increment(ref _timeBombMatches);
            *(float*)(obj + BASE_DAMAGE) = TimeBombOverride ?? TIMEBOMB_DEFAULT_DAMAGE;
        }
    }

    public static void Reset() => Override = null;
    public static void ResetTimeBomb() => TimeBombOverride = null;
    public static string TimeBombTrace
    {
        get
        {
            float outer = BitConverter.Int32BitsToSingle(Volatile.Read(ref _lastOuter));
            float inner = BitConverter.Int32BitsToSingle(Volatile.Read(ref _lastInner));
            float height = BitConverter.Int32BitsToSingle(Volatile.Read(ref _lastHeight));
            float damage = BitConverter.Int32BitsToSingle(Volatile.Read(ref _lastBaseDamage));
            string value = TimeBombOverride is float d ? $"override={d:0.##}" : $"default={TIMEBOMB_DEFAULT_DAMAGE:0.##}";
            return $"Time Bomb {value}; calls={Volatile.Read(ref _calls)}, matches={Volatile.Read(ref _timeBombMatches)}; last={outer:0.##}/{inner:0.##}/{height:0.##}, base={damage:0.##}";
        }
    }
    public static string Status
    {
        get
        {
            float lastOuter = BitConverter.Int32BitsToSingle(Volatile.Read(ref _lastOuter));
            float lastInner = BitConverter.Int32BitsToSingle(Volatile.Read(ref _lastInner));
            float lastHeight = BitConverter.Int32BitsToSingle(Volatile.Read(ref _lastHeight));
            string value = Override is float d ? $"{d:0.##} game damage points (override)" : $"{DEFAULT_DAMAGE:0.##} game damage points (default)";
            return $"{value}; hook={(_installed ? "installed" : "FAILED")}, calls={Volatile.Read(ref _calls)}, matches={Volatile.Read(ref _matches)}, last fields={lastOuter:0.##}/{lastInner:0.##}/{lastHeight:0.##}";
        }
    }
}
