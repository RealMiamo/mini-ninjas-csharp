using MiniNinjas.Overlay.Console;
using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay.Mp;

/// <summary>
/// `costume master` / `costume tengu` / `costume <model id>` / `costume off`: the OTHER players see
/// us as that character. Nothing on our own screen changes.
/// </summary>
/// <remarks>
/// No donor body: only a MODEL ID travels (the snapshot's "prim"), and every copy builds our body
/// from it the way it already does when we switch ninja -- the model set before ClassInit (slot 62),
/// so the body gets that model's OWN skeleton (the Master has 71 bones to Hiro's 57, which is why
/// putting his mesh on a ninja body crashed). Model ids are per level (chunk indices of its .prm):
/// <list type="bullet">
/// <item>Master on C01 = 10740: the kind-7 root right after his meshes (10705..10720, the ones Mod
/// Studio renders), 138 tall, 71-bone skeleton 10738. C01 is recognised by Hiro's own id there,
/// 10697 (characters' ids are filled at runtime, so the level files cannot name them).</item>
/// <item>Tengu = read off a live actor whose AI script is a Tengu (wandering / shop / fighting) --
/// its number only; the actor itself is never touched.</item>
/// </list>
/// </remarks>
internal static unsafe class Costume
{
    /// <summary>
    /// Every level's character models, by HIRO's own model id there (the level's signature -- characters'
    /// ids are 0 in the .gms and filled at runtime). Found by scanning every level's .prm: each kind-7
    /// root named by its meshes' materials (Characters/Ninja/...), with its skeleton's bone count.
    /// <list type="bullet">
    /// <item>tengu = material 'Tengu', 56 bones, 143 tall -- the dojo / shop Tengu</item>
    /// <item>tengu_winged = 'Tengu2' (+ Tengu_Wings), 45 bones, 151 tall -- C01 only</item>
    /// <item>tengu_wanderer = 'Tengu_Wanderer' (+ Tengu_Bracelet, Tengu_Wings), 61 bones, 151 tall</item>
    /// <item>master = 'Master', 71 bones -- C01 only</item>
    /// </list>
    /// C02 and every C02-based custom level share Hiro 4779 and the same ids.
    /// </summary>
    static readonly Dictionary<uint, (string Level, Dictionary<string, uint> Ids)> Levels = new()
    {
        [10697] = ("C01", new() { ["master"] = 10740, ["tengu"] = 10945, ["tengu_winged"] = 10913 }),
        [4779]  = ("C02 / custom levels", new() { ["tengu"] = 4212, ["tengu_wanderer"] = 4173, ["villager"] = 4390 }),
        [9974]  = ("C04", new() { ["tengu_wanderer"] = 9725 }),
        [4390]  = ("C06 Bridge Lake", new() { ["tengu"] = 5326, ["tengu_wanderer"] = 4615 }),
        [13746] = ("C07 Night Castle", new() { ["tengu_wanderer"] = 13799 }),
        [5237]  = ("C08", new() { ["tengu"] = 5669, ["tengu_wanderer"] = 4988 }),
        [5695]  = ("C09 Flooded Valley", new() { ["tengu"] = 5446, ["tengu_wanderer"] = 5231 }),
        [6616]  = ("C10", new() { ["tengu"] = 5706, ["tengu_wanderer"] = 6367 }),
        [1063]  = ("C13 Volcano's Shadow", new() { ["tengu"] = 811, ["tengu_wanderer"] = 56 }),
    };

    static readonly Dictionary<string, string> What = new(StringComparer.OrdinalIgnoreCase)
    {
        ["master"] = "the Ninja Master",
        ["tengu"] = "the dojo Tengu",
        ["tengu_winged"] = "the winged Tengu",
        ["tengu_wanderer"] = "the wandering Tengu",
        ["villager"] = "a villager",
    };

    /// <summary>For the console's completion and highlighting.</summary>
    public static readonly string[] Names = ["master", "tengu", "tengu_winged", "tengu_wanderer", "villager", "off"];

    /// <summary>
    /// Every ninja's model id (Hiro, Futo, Suzume, Tora, Kunoichi, Shun) -> its level's key (Hiro's id there), from the
    /// same scan: no id is a ninja on two levels, so WHICHEVER ninja we are names the level.
    /// </summary>
    static readonly Dictionary<uint, uint> LevelOfNinja = new()
    {
        [138] = 968, [139] = 969, [194] = 1063, [198] = 1494, [353] = 968, [354] = 969, [409] = 1063, [413] = 1494,
        [459] = 968, [460] = 969, [508] = 1336, [515] = 1063, [519] = 1494, [600] = 968, [601] = 969, [656] = 1063,
        [660] = 1494, [716] = 968, [717] = 969, [723] = 1336, [772] = 1063, [776] = 1494, [829] = 1336, [968] = 968,
        [969] = 969, [970] = 1336, [1063] = 1063, [1085] = 1336, [1239] = 1239, [1336] = 1336, [1370] = 1239, [1494] = 1494,
        [1518] = 1518, [1584] = 1239, [1684] = 1239, [1825] = 1239, [1939] = 1239, [4116] = 4116, [4126] = 4953,
        [4341] = 4953, [4357] = 4779, [4390] = 4390, [4447] = 4953, [4473] = 5237, [4523] = 4779, [4588] = 4953,
        [4600] = 5695, [4634] = 5817, [4688] = 5237, [4704] = 4953, [4747] = 4390, [4779] = 4779, [4794] = 5237,
        [4815] = 5695, [4849] = 5817, [4921] = 5695, [4935] = 5237, [4953] = 4953, [4955] = 5817, [4961] = 4390,
        [4991] = 4779, [5062] = 5695, [5091] = 4779, [5096] = 5817, [5102] = 4390, [5178] = 5695, [5205] = 4779,
        [5212] = 5817, [5217] = 4390, [5237] = 5237, [5302] = 6616, [5408] = 6616, [5533] = 4390, [5551] = 6616,
        [5630] = 5237, [5666] = 6616, [5695] = 5695, [5817] = 5817, [6313] = 6313, [6315] = 6616, [6616] = 6616,
        [8405] = 8405, [8796] = 9974, [8927] = 9974, [9142] = 9974, [9283] = 9974, [9398] = 9974, [9974] = 9974,
        [10697] = 10697, [10872] = 10697, [10999] = 10999, [13746] = 13746, [13931] = 13746, [14145] = 13746, [14245] = 13746,
        [14386] = 13746, [14502] = 13746,
    };

    /// <summary>
    /// Futo's model id on every level (scanned 2026-12-11: the kind-7 root whose meshes wear material Futo_01). He is the
    /// ninja the launcher can dress as a Tengu (Options.Looks), and only while the player IS him do the others see one.
    /// </summary>
    static readonly HashSet<uint> Futos = [10872, 4523, 508, 8927, 4747, 10210, 13931, 4473, 4600, 4634, 5302, 198, 4126, 138, 194, 1370, 139];

    // ⚠ CHOSEN BY NAME, RESOLVED PER LEVEL (the author: "make the costumes work cross levels"): ids are per level,
    // so the choice is kept as a name and looked up again on every level or ninja change (Tick)
    static string _choice = "";          // a costume name, "#<id>" for a raw id, "" = none
    static bool _none;                   // `costume off`: not even the one the launcher dressed us in
    static uint _resolvedFor;            // the ninja model id the current resolution was made for
    static string _saidFor = "";

    public static void Run(string[] a)
    {
        string what = a.Length > 1 ? a[1].ToLowerInvariant() : "";
        if (what is "" or "help")
        {
            DevConsole.Log("usage: costume master | tengu | tengu_winged | tengu_wanderer | villager | <model id> | off  (what the OTHER players see, on every level that has it)");
            if (Here() is { } here) DevConsole.Log($"on {here.Level}: {string.Join(", ", here.Ids.Keys)}");
            var now = Wanted(MyRealPrim());
            DevConsole.Log(now.Length == 0 ? "no costume now" : $"costume: {now} (model {P2Body.Costume} here){(_choice.Length == 0 ? " -- from your Inventory" : "")}");
            return;
        }
        if (what is "off" or "reset" or "none") { _choice = ""; _none = true; Apply(true); return; }
        _none = false;
        if (uint.TryParse(what, out var id) && id > 0) { _choice = "#" + id; Apply(true); return; }
        if (what == "tengu2") what = "tengu_winged";
        if (!What.ContainsKey(what)) { DevConsole.Log($"unknown costume '{a[1]}' -- master, tengu, tengu_winged, tengu_wanderer, villager, a model id, or off"); return; }
        _choice = what;
        Apply(true);
    }

    /// <summary>The player's engine step: a new level or ninja re-resolves the costume.</summary>
    public static void Tick()
    {
        if (_choice.Length == 0 && Options.Looks.Count == 0) return;
        uint mine = MyRealPrim();
        if (mine != 0 && mine != _resolvedFor) Apply(false);
    }

    /// <summary>The costume asked for in the console, else the character the launcher dressed this ninja as.</summary>
    static string Wanted(uint mine) =>
        _choice.Length > 0 ? _choice :
        !_none && Futos.Contains(mine) && Options.Looks.TryGetValue("futo", out var look) && What.ContainsKey(look) ? look : "";

    static (string Level, Dictionary<string, uint> Ids)? Here()
    {
        uint mine = MyRealPrim();
        if (!LevelOfNinja.TryGetValue(mine, out var key)) key = mine;
        return Levels.TryGetValue(key, out var lv) ? lv : null;
    }

    static void Apply(bool asked)
    {
        uint mine = MyRealPrim();
        _resolvedFor = mine;
        string choice = Wanted(mine);
        bool dressed = _choice.Length == 0;          // by the launcher, not asked for here: nothing to say about it
        uint prim = 0; string what = "your own ninja", why = "";
        if (choice.StartsWith('#')) { prim = uint.Parse(choice[1..]); what = $"model {prim}"; }
        else if (choice.Length > 0)
        {
            var here = Here();
            if (here is null) why = $"this level is not in the costume table (you are model {mine})";
            else if (here.Value.Ids.TryGetValue(choice, out var cid)) { prim = cid; what = What[choice]; }
            else why = $"{What[choice]} is not in {here.Value.Level}'s files -- this level has: {string.Join(", ", here.Value.Ids.Keys)}";
        }
        bool changed = P2Body.Costume != prim;
        P2Body.Costume = prim;
        if (why.Length > 0)
        {
            string key = $"{choice}@{mine}";
            if (asked || (!dressed && _saidFor != key))
            {
                _saidFor = key;
                DevConsole.Log($"{why} -- the others see your own ninja here; the costume comes back on a level that has it");
            }
        }
        else if (asked || (changed && !dressed))
            DevConsole.Log(prim == 0 ? "costume off: the others see your own ninja again"
                                     : $"the others see you as {what} (model {prim}){(asked ? " -- it follows you to other levels; `costume off` to stop" : " on this level")}");
        if (changed || asked) Win32.Log($"costume: {(choice.Length == 0 ? "off" : choice)} -> model {prim} (ninja {mine})");
        if (asked && !MpClient.InSession) DevConsole.Log("(not in a session -- it shows once you join one)");
    }

    static uint MyRealPrim()
    {
        var pg = P2Body.PlayerGeomPublic();
        return pg != IntPtr.Zero && Mem.Readable(pg + 0x68, 4) ? *(uint*)(pg + 0x68) : 0u;
    }
}
