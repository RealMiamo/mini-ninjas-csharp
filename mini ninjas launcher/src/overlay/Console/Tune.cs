using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay.Console;

/// <summary>
/// The combat tuning block: AI constants for close combat.
/// </summary>
/// <remarks>
/// A global struct of AI combat constants (<c>closecombat.*</c>, <c>soldierspecs.*</c>). It is not
/// at a fixed address, so it is found by what it CONTAINS.
/// <para>
/// ⚠ NO COMMAND USES THIS YET, DELIBERATELY. It arrived with <c>peace</c>, ported from the JS
/// console - and <c>peace</c> turned out to be scaffolding for the multiplayer test level ("stop
/// the remote body swinging at you"), not a feature, so it was removed. What stays is the part
/// that is genuinely hard: knowing where the block is and that there are several copies. Its
/// sibling <c>bodypeace</c> and the <c>p2</c> work need exactly this, so it waits for them.
/// </para>
/// <para>
/// ⚠ THE REGISTRATION REGISTER IS NOT THE STRUCT. An earlier version hooked <c>0x6f2cbd</c> and
/// took the block from <c>esi</c>. The JS console's own note records why that is wrong: the base
/// read that way had <c>+0x11c</c> = 0.0, so it was something else. A detour on a game function
/// with no consumer and a dubious answer is pure risk, so only the scan remains.
/// </para>
/// <para>
/// ⚠ THERE IS MORE THAN ONE COPY AND THE WRITE GOES TO ALL OF THEM. One instance is a template and
/// another is what the AI actually reads, and nothing from outside says which is which - the JS
/// console found this when <c>peace on</c> appeared to work on a block whose value then read 0.00
/// while enemies kept swinging. So the signature deliberately uses three defaults nobody ever
/// writes, and every match gets the same value.
/// </para>
/// </remarks>
internal static unsafe class Tune
{
    // offsets, from the proto PDB names
    const int INNER_ORBIT = 0xe8;             // fInnerOrbitRadius, default 120
    const int ATTACK_INTERVAL = 0x108;        // closecombat.fAttackInterval, default 5.0
    const int ATTACK_VARIATION = 0x110;       // fAttackVariation, default 450
    const int CAPTAIN_RESPAWN = 0x11c;        // fCaptainRespawnThreshold, default 7500

    static readonly List<IntPtr> _all = [];
    static readonly Dictionary<nint, (float Interval, float Variation)> _saved = [];

    public static IntPtr Base => _all.Count > 0 ? _all[0] : IntPtr.Zero;
    public static int Count => _all.Count;

    /// <summary>
    /// Locate every copy of the block. Cheap once found; pass true to look again.
    /// </summary>
    public static IntPtr Find(bool force = false)
    {
        if (_all.Count > 0 && !force) return _all[0];
        _all.Clear();

        // ⚠ ANCHORED ON THREE DEFAULTS WE NEVER WRITE, not on fAttackInterval - see the remarks.
        foreach (var hit in Scan.FindFloats(w =>
                     w[0] == 120.0f &&          // +0xe8  fInnerOrbitRadius
                     w[10] == 450.0f &&         // +0x110 fAttackVariation
                     w[13] == 7500.0f))         // +0x11c fCaptainRespawnThreshold
        {
            var at = (IntPtr)((nint)hit - INNER_ORBIT);
            if (!_all.Contains(at)) _all.Add(at);
        }

        if (_all.Count > 0)
            Win32.Log("tune: " + string.Join(" ", _all.Select(b => $"0x{(nint)b:x}")));
        return Base;
    }

    static bool Looks(IntPtr b)
    {
        try
        {
            if (!Mem.Readable(b, 0x130)) return false;
            return *(float*)((nint)b + INNER_ORBIT) == 120.0f
                && *(float*)((nint)b + ATTACK_VARIATION) == 450.0f;
        }
        catch { return false; }
    }

    /// <summary>
    /// Stop or restore close-combat attacking, on every copy of the block.
    /// </summary>
    /// <remarks>
    /// ⚠ THE VARIATION HAS TO GO TOO. A huge interval with the default 450 variation can still roll
    /// a short wait, so "never attack" is a long interval AND no variation.
    /// </remarks>
    public static List<string> Peace(bool on)
    {
        var wrote = new List<string>();
        foreach (var b in _all)
        {
            try
            {
                var iv = (float*)((nint)b + ATTACK_INTERVAL);
                var vr = (float*)((nint)b + ATTACK_VARIATION);
                if (on)
                {
                    if (!_saved.ContainsKey((nint)b)) _saved[(nint)b] = (*iv, *vr);
                    *iv = 99999.0f;
                    *vr = 0.0f;
                }
                else
                {
                    var (i0, v0) = _saved.TryGetValue((nint)b, out var s) ? s : (5.0f, 450.0f);
                    *iv = i0;
                    *vr = v0;
                }
                wrote.Add($"0x{(nint)b:x}:{*iv:F0}");
            }
            catch { }
        }
        return wrote;
    }

    /// <summary>The floats around the attack interval, for `peace` with no argument.</summary>
    /// <remarks>
    /// Built into a list rather than yielded: an iterator method cannot be unsafe, and these are
    /// pointer reads.
    /// </remarks>
    public static List<string> Dump()
    {
        var lines = new List<string>();
        var b = Base;
        if (b == IntPtr.Zero) return lines;
        for (int o = 0xf8; o <= 0x120; o += 4)
        {
            float v;
            try { v = *(float*)((nint)b + o); } catch { continue; }
            lines.Add($"   +0x{o:x} = {v:F3}" +
                      (o == ATTACK_INTERVAL ? "   <- closecombat.fAttackInterval (default 5.0)" : ""));
        }
        return lines;
    }
}
