using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay.Console;

/// <summary>
/// `set <level> statues <n>` -- the per-level collection counters (Jizo statues and friends).
/// </summary>
/// <remarks>
/// Proto: <c>ZLevelStatistics</c> (28 bytes) = <c>m_iCounterTotal</c> at +0x0 and
/// <c>m_iCounterCurrent</c> at +0xe, 2 bytes per <c>EType</c> (0 animals, 1 JIZU, 2 Kuji shrines,
/// 3 ingredients, 4 coins, 5 playing style, 6 tengu quests); the getters read the low byte
/// (retail 0x679e20 total, 0x679e30 current).
/// <para>
/// Retail, read from ZLevelStats::UpdateDescription (0x6451b0): the profile storage is
/// <c>0x67a090()</c>, its current profile's ZHeader at +8, and <c>ZHeader::Statistics(level)</c>
/// (0x677e30) = header + 0x3c + level*28 for level &lt; 25 -- the same numbering `load` uses.
/// ⚠ The level being played also has a LIVE copy, <c>ZLevelStatistics::Instance()</c> (0x679ef0) =
/// the static at 0x9deb24, which the game saves over the profile's -- so for the current level both
/// are written.
/// </para>
/// </remarks>
static unsafe class LevelStats
{
    const uint FN_PROFILE = 0x67a090, LIVE = 0x9deb24;
    const int HEADER = 8, STATS = 0x3c, STRIDE = 28, CURRENT = 0xe, LEVELS = 25;

    public static readonly Dictionary<string, int> Kinds = new(StringComparer.OrdinalIgnoreCase)
    {
        ["statues"] = 1, ["statue"] = 1, ["jizo"] = 1, ["jizu"] = 1,
        ["animals"] = 0, ["shrines"] = 2, ["kujishrines"] = 2, ["ingredients"] = 3,
        ["coins"] = 4, ["tengu"] = 6, ["tenguquests"] = 6,
    };

    static IntPtr Stats(int level)
    {
        if (level is < 0 or >= LEVELS) return IntPtr.Zero;
        var prof = ((delegate* unmanaged[Cdecl]<IntPtr>)Mem.Va(FN_PROFILE))();
        if ((nint)prof < 0x10000 || !Mem.Readable(prof + HEADER + STATS + LEVELS * STRIDE, 1)) return IntPtr.Zero;
        return prof + HEADER + STATS + level * STRIDE;
    }

    /// <summary>Is the first word of `set` a level, and the second a counter? Then this handles it.</summary>
    public static bool TryRun(string[] a)
    {
        if (a.Length < 3 || !Commands.TryLevel(a[1], out var level) || level < 2) return false;
        if (!Kinds.TryGetValue(a[2], out var kind))
        {
            DevConsole.Log($"set {a[1]} <what> <n>   what = statues | animals | shrines | ingredients | coins | tengu");
            return true;
        }
        var st = Stats(level);
        if (st == IntPtr.Zero) { DevConsole.Log("no player profile loaded"); return true; }
        int total = *(byte*)(st + kind * 2), cur = *(byte*)(st + CURRENT + kind * 2);
        if (a.Length < 4)
        {
            DevConsole.Log($"{a[1]} {a[2]}: {cur} / {total}");
            return true;
        }
        int n;
        if (a[3].Equals("all", StringComparison.OrdinalIgnoreCase) || a[3].Equals("max", StringComparison.OrdinalIgnoreCase)) n = total;
        else if (!int.TryParse(a[3], out n) || n < 0 || n > 255) { DevConsole.Log("bad count: " + a[3] + "  (0-255, or `all`)"); return true; }

        *(byte*)(st + CURRENT + kind * 2) = (byte)n;
        // [0x9deb1c] is the current level (the level-linking code's own: next = it + 1)
        bool live = Mem.Readable(Mem.Va(0x9deb1c), 4) && *(int*)Mem.Va(0x9deb1c) == level;
        if (live && Mem.Readable(Mem.Va(LIVE), STRIDE)) *(byte*)(Mem.Va(LIVE) + CURRENT + kind * 2) = (byte)n;
        DevConsole.Log($"{a[1]} {a[2]}: {cur} -> {n} / {total}" + (live ? "   (the level you are in, live too)" : ""));
        return true;
    }
}
