using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay.Console;

/// <summary>
/// The player's pouch: what is held, and setting counts.
/// </summary>
/// <remarks>
/// Chain, all validated: game data <c>[0x86382c]</c> → player <c>+0xa2c</c> → inventory
/// <c>+0x10f8c</c>. Stack pointers live at <c>inv+0x34 + i*4</c>, <c>inv+0x30</c> holds how many,
/// and each stack is <c>count@+0, max@+4, type@+8</c>.
/// <para>
/// ⚠ RAISING A COUNT GOES THROUGH THE GAME'S OWN AddItem. A bare write bumps the number but the
/// wheel does not notice and an item that hit zero stays unequipped. AddItem is what a floor
/// pickup calls, so adding the difference refreshes the display and un-sticks it; only LOWERING
/// is a raw write.
/// </para>
/// </remarks>
internal static unsafe class Inventory
{
    const uint GAME_DATA_A = 0x86382c, GAME_DATA_B = 0x46382c;
    const int INV_OFF = 0x10f8c, STACK_COUNT = 0x30, STACK_ARRAY = 0x34;
    const int COLLECTED = 0x9a4;          // inv + 0x9a4 + type = m_abHasBeenCollected
    const int RAN_OUT = 0x10878;          // player + this = "just ran out" marker
    const uint FN_ADD_ITEM = 0x60a610;    // ZFF2Inventory::AddItem(this, type, count), thiscall

    public static readonly Dictionary<string, int> Items = new(StringComparer.OrdinalIgnoreCase)
    {
        ["cherrybomb"] = 1, ["smokebomb"] = 2, ["pepperbomb"] = 3, ["caltrops"] = 4,
        ["shuriken"] = 5, ["sushi"] = 28, ["timebomb"] = 29, ["burdockflower"] = 47,
        ["anemone"] = 48, ["bluepetal"] = 49, ["tigerlily"] = 50, ["oystermushroom"] = 51,
        ["mountainfire"] = 52, ["spearofashida"] = 53, ["stonecap"] = 54, ["ginsengroot"] = 55,
        ["horsetails"] = 56, ["wildparsley"] = 57, ["sacredlotus"] = 58, ["healingpotion"] = 59,
        ["samuraihealingbrew"] = 60, ["flaskofstrongginseng"] = 61,
        ["flaskofunstableenergy"] = 63, ["honeycomb"] = 64, ["burpingpotion"] = 67,
        ["flaskofarrowshield"] = 68, ["flaskofstrangebrew"] = 69, ["essenceofthefish"] = 70,
        ["coins"] = 73, ["flamingoilpotion"] = 91,
        ["snowball"] = SnowballItem.Type,       // ours (SnowPile)
    };

    static bool Real(IntPtr p) => (nint)p > 0x1000000 && (nint)p < 0x7ff00000;

    /// <summary>Inventory and player, or zero when there is no level loaded.</summary>
    public static bool Get(out IntPtr inv, out IntPtr player)
    {
        inv = player = IntPtr.Zero;
        foreach (var gdAddr in new[] { GAME_DATA_A, GAME_DATA_B })
        {
            try
            {
                var gdPtr = Mem.Va(gdAddr);
                if (!Mem.Readable(gdPtr, 4)) continue;
                var gd = *(IntPtr*)gdPtr;
                if (!Real(gd) || !Mem.Readable(gd + 0xa2c, 4)) continue;
                var pl = *(IntPtr*)(gd + 0xa2c);
                if (!Real(pl) || !Mem.Readable(pl + INV_OFF, 4)) continue;
                var iv = *(IntPtr*)(pl + INV_OFF);
                if (!Real(iv) || !Mem.Readable(iv, STACK_ARRAY + 4)) continue;
                uint n = *(uint*)(iv + STACK_COUNT);
                if (n is < 1 or > 400) continue;                       // plausible stack count
                if (!Real(*(IntPtr*)(iv + STACK_ARRAY))) continue;     // first stack must be real
                inv = iv; player = pl;
                return true;
            }
            catch { }
        }
        return false;
    }

    public static IntPtr Stack(IntPtr inv, int i) => *(IntPtr*)(inv + STACK_ARRAY + i * 4);
    public static int StackCount(IntPtr inv) => (int)*(uint*)(inv + STACK_COUNT);

    /// <summary>There is a stack of this kind.</summary>
    public static bool Holds(IntPtr inv, int type)
    {
        for (int i = StackCount(inv) - 1; i >= 0; i--)
            if (Stack(inv, i) is var st && (nint)st > 0x10000 && Read(st).type == type) return true;
        return false;
    }

    public static (int count, int max, int type) Read(IntPtr st) =>
        (*(int*)st, *(int*)(st + 4), *(int*)(st + 8));

    public static string Label(int type)
    {
        if (FlaskItems.NameOf(type) is { } flask) return flask;          // (its kind is chosen in each level)
        foreach (var kv in Items) if (kv.Value == type) return kv.Key;
        return "type" + type;
    }

    public static int? Resolve(string token)
    {
        if (Items.TryGetValue(token, out var t)) return t;
        if (token is "shurikens") return 5;
        if (token is "snowballs") return SnowballItem.Type;
        if (token.StartsWith("type", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(token[4..], out var n)) return n;
        return null;
    }

    /// <summary>Set one stack to a count, the way a pickup would.</summary>
    public static void Arm(IntPtr inv, IntPtr player, IntPtr st, int type, int value, int max)
    {
        int target = max > 0 ? Math.Min(value, max) : value;
        if (type == 73) { *(int*)st = target; return; }        // coins: a counter, no grid slot
        int cur = *(int*)st;
        if (target > cur)
        {
            try
            {
                var add = (delegate* unmanaged[Thiscall]<IntPtr, int, int, int>)Mem.Va(FN_ADD_ITEM);
                add(inv, type, target - cur);
            }
            catch { }
            // fallback if it would not take. ⚠ ONLY FOR ONE ALREADY IN THE BAG, or one that takes no room in it: an empty one
            // the game found no room for (0x60a560 -> 0x60b650) stays out of the bag's grid, and a count written into it anyway
            // is an item nobody sees (the author 12-21: "an invisible item with the same supply ... on the set all command")
            if (*(int*)st < target && (cur > 0 || *(int*)(st + 0xc) == 0)) *(int*)st = target;
            if (*(int*)st > 0) try { *(byte*)(inv + COLLECTED + type) = 1; } catch { }
        }
        else if (target < cur) *(int*)st = target;
        try { *(uint*)(player + RAN_OUT) = 0; } catch { }
    }
}
