using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay.Console;

/// <summary>
/// `scroll` -- learn or forget each Kuji spell scroll.
/// </summary>
/// <remarks>
/// A learned spell is an INVENTORY ITEM: the scroll, item types 31..42 of the game's own
/// <c>eFF2ItemType</c> enum (ninja.pdb, scripts/python/pdb_enums.py). That is why `set all 99`
/// learns every spell -- `set all` fills every stack with a max above 0, and a scroll's max is 1.
/// <para>
/// ON goes through the game's own AddItem (via <see cref="Inventory.Arm"/>, or AddItem directly
/// when this save has no stack for it yet), which also sets the "has been collected" byte the
/// spell page reads. OFF writes the count to 0 and clears that byte, so it leaves the spell page
/// instead of sitting there empty.
/// </para>
/// </remarks>
static unsafe class Scrolls
{
    public static readonly (string Name, int Type)[] All =
    [
        ("detectshrine", 31), ("possess", 32), ("fireball", 33), ("tornado", 34),
        ("camouflage", 35), ("lightningstorm", 36), ("sunrays", 37), ("sonicboom", 38),
        ("wallofforce", 39), ("icestorm", 40), ("slowtime", 41), ("meteorstorm", 42),
    ];

    const int COLLECTED = 0x9a4;          // inv + 0x9a4 + type = m_abHasBeenCollected
    const uint FN_ADD_ITEM = 0x60a610;    // ZFF2Inventory::AddItem(this, type, count), thiscall

    static int? TypeOf(string name)
    {
        name = name.ToLowerInvariant().Replace("_", "").Replace("-", "");
        if (name is "timewarp" or "slow") name = "slowtime";
        if (name is "lightning") name = "lightningstorm";
        if (name is "meteor") name = "meteorstorm";
        if (name is "ice") name = "icestorm";
        if (name is "wall") name = "wallofforce";
        if (name is "detect" or "shrine") name = "detectshrine";
        foreach (var s in All) if (s.Name == name) return s.Type;
        return null;
    }

    static IntPtr StackOf(IntPtr inv, int type)
    {
        int n = Inventory.StackCount(inv);
        for (int i = 0; i < n; i++)
        {
            var st = Inventory.Stack(inv, i);
            if ((nint)st <= 0x1000000) continue;
            if (Inventory.Read(st).type == type) return st;
        }
        return IntPtr.Zero;
    }

    static bool Has(IntPtr inv, int type)
    {
        var st = StackOf(inv, type);
        return st != IntPtr.Zero && Inventory.Read(st).count > 0;
    }

    public static void Run(string[] a)
    {
        if (!Inventory.Get(out var inv, out var player)) { DevConsole.Log("no inventory - load a level first"); return; }

        if (a.Length < 2 || a[1] is "list" or "show")
        {
            DevConsole.Log("scrolls (`scroll <name> on|off`, `scroll all on|off`):");
            foreach (var (name, type) in All)
                DevConsole.Log($"  {name,-15} {(Has(inv, type) ? "ON" : "off")}");
            return;
        }
        if (a.Length < 3) { DevConsole.Log("usage: scroll <name> on|off   or   scroll all on|off   (`scroll` lists them)"); return; }

        bool? on = a[2].ToLowerInvariant() switch
        {
            "on" or "enable" or "enabled" or "1" or "true" or "learn" => true,
            "off" or "disable" or "disabled" or "0" or "false" or "forget" => false,
            _ => null,
        };
        if (on is null) { DevConsole.Log($"say on or off, not '{a[2]}'"); return; }

        var targets = new List<(string Name, int Type)>();
        if (a[1].Equals("all", StringComparison.OrdinalIgnoreCase)) targets.AddRange(All);
        else
        {
            var t = TypeOf(a[1]);
            if (t is null) { DevConsole.Log($"unknown scroll: {a[1]}  (`scroll` lists them)"); return; }
            targets.Add((All.First(s => s.Type == t).Name, t.Value));
        }

        foreach (var (name, type) in targets)
        {
            var st = StackOf(inv, type);
            try
            {
                if (on.Value)
                {
                    if (st != IntPtr.Zero)
                    {
                        var (_, mx, _) = Inventory.Read(st);
                        Inventory.Arm(inv, player, st, type, 1, mx > 0 ? mx : 1);
                    }
                    else
                    {
                        // this save never had the stack: the game's own add makes one
                        var add = (delegate* unmanaged[Thiscall]<IntPtr, int, int, int>)Mem.Va(FN_ADD_ITEM);
                        add(inv, type, 1);
                    }
                    *(byte*)(inv + COLLECTED + type) = 1;
                }
                else
                {
                    if (st != IntPtr.Zero) *(int*)st = 0;
                    *(byte*)(inv + COLLECTED + type) = 0;
                }
            }
            catch { }
            DevConsole.Log($"scroll {name}: {(Has(inv, type) ? "ON" : "off")}");
        }
    }
}
