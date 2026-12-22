using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MiniNinjas.Launcher;
using MiniNinjas.Overlay.Hooking;
using MiniNinjas.Overlay.Mp;
using MiniNinjas.Overlay.Tpf;

namespace MiniNinjas.Overlay.Console;

/// <summary>
/// The Flask of Strength and the Flask of Speed: two potions of our own (the author 2026-12-22: "1 called flask of strengt that
/// gives you 10% more dammage on all weapons with a command called flashofstrenghtdammage too adjust the %. then flask of
/// speed that makes you run and attack 10% faster with a command called flaskofspeedboost"; "dont make a custom model for
/// them yet just a custom image"; "i can spawn them in by doing set command"). Two of the launcher's built-in mods, each with
/// its own tick (the author 12-22: "make sure the flasks are 2 seperate mods", "built in mods"): MN_FLASK_STRENGTH, MN_FLASK_SPEED.
/// Then three more (the author 12-22: "add shadow step. add flask of ki. add flask of iron skin"): MN_FLASK_KI, MN_FLASK_IRON,
/// MN_SHADOW_STEP; and a recipe for the Flask of Speed (the author: "i also want too be able too craft flask of speed by using blue
/// petral and a horse tail so well need a seperate scroll for that"), sold by the Tengu shop for 30 coins (the author 12-22: "i want
/// too be able too buy flaskofspeed recipie for 30 coins from the tengu shop").
/// </summary>
/// <remarks>
/// Made the way the snowball is (<see cref="SnowballItem"/>), twice:
/// <list type="bullet">
/// <item><b>The kind.</b> Kinds past the game's 92, the same in every level (native/kinds.cpp makes the item directory
///   longer: 92 the Flask of Strength .. 97 the recipe; the author 12-22, "yes make the item list longer", as Winter Range left
///   only 4 kinds free). Its row of the item directory is made a copy of one of the level's potions, with our name, each
///   time its stack is made. The game's lookups by template stop at 92, so the potion stays the potion. If the directory
///   could not be made longer (the log says why): a kind the level has no item of (<see cref="Kinds"/>), chosen in each
///   level, as before.</item>
/// <item><b>The stack.</b> Made by the game's own functions and added to the end of the inventory's list.</item>
/// <item><b>Drinking</b> and what the flask does is the C++ part's (native/flask.cpp): the game drinks it as its Flaming Oil,
///   20 seconds, the weapon in red or blue flames.</item>
/// <item><b>The picture.</b> A texture of ours and a sprite of the screen of its own (native/picture.cpp), made in each level;
///   until it is there, the Flaming Oil's. (the author 12-22: "flask of speed shows where coin picture shows": painting over a
///   picture no item shows was painting over the coin counter's.) The recipe shows the Flask of Speed's, as the game's
///   recipes show their potion's.</item>
/// </list>
/// <item><b>The recipe</b> is a copy of one of the game's recipes. What goes in and what comes out are on its item's
///   template, which is SHARED with that recipe and its potion, so nothing there is changed (the author 12-22: "the postion mix
///   says its full": ours made a Major Healing, and the Major Healing Recipe asked for ours' ingredients). native/flask.cpp
///   answers for ours instead: a Blue Petal and a Horsetail in, the Flask of Speed of this level out.</item>
/// <item><b>The Tengu shop</b> sells the recipe (native/shop.cpp): in each level its row is made and its kind told, with NO
///   stack (the recipe scroll shows every recipe stack, even one of 0); shop.cpp makes the stack when it is bought, and this
///   takes it over. Bought once for each save slot: shop.cpp keeps that beside the saves (mod_shop.txt), and in a new level
///   it is given when the slot has it. Without our kinds past 92 (or the shop's code is not the shipped one): there whenever
///   the Flask of Speed is, as before.</item>
/// ⚠ NEVER IN A SAVE, as the snowball: taken out of the inventory while the game saves, put back after. How many there
/// are is only kept here: a new level gets them again, and they are gone when the game is closed.
/// ⚠ The game's things are only changed on its own thread (P2Body.OnGameThread).
/// </remarks>
internal static unsafe class FlaskItems
{
    /// <summary>As native/flask.cpp numbers them (mn_flask_kind, mn_flask_percent); the recipe is only here.</summary>
    public const int Strength = 0, Speed = 1, Ki = 2, Iron = 3, Step = 4, SpeedRecipe = 5;

    /// <summary>
    /// The item kinds one of ours can be. The game has 91 and every level fills most of them: only 5 or 6 are free in most
    /// levels, 9 in C01, 3 in the last boss's (the author 12-22: "the new postions dont work": every kind the old list allowed was
    /// filled there). These are the ones some levels leave free that the game never asks for by number: the enemies' and
    /// bosses' weapons (the grunt's spear 11, the club 16, the two bosses' 24 and 25, the monk's pipe 27, the assassin's
    /// sword 30), the recipe of the Samurai Healing Brew nobody can find (75), and the water walk potion's recipe (77, cut:
    /// for the Flask of Speed Recipe first). Never: the snowball's (62), the fruits, bows, rods, Jizo, coins (asked for by
    /// number).
    /// </summary>
    static readonly int[] Kinds = [24, 25, 30, 27, 16, 11, 75, 77];
    /// <summary>The game's kinds of items: ours are past them when native/kinds.cpp is in (<see cref="_more"/>).</summary>
    const int GameKinds = 92;
    static readonly int[] RecipeKinds = [77, 75, 24, 25, 30, 27, 16, 11];
    const int WaterWalkRecipe = 77;
    static readonly int[] RecipeSources = [74, 75, 76, 78, 79, 80, 81, 82, 83];
    const int BluePetal = 49, Horsetail = 56;
    /// <summary>
    /// Whose row a flask's is a copy of: a potion of the level. The game finds the kind of a thing in the world by its model,
    /// going through the directory from 0 (0x61cd50 and three more); native/flask.cpp has those skip our rows, so the
    /// potion picked up from the ground stays that potion (before that, a flask had to be a kind after its potion's).
    /// </summary>
    static readonly int[] Sources = [59, 60, 61, 63, 67, 68, 69, 70];
    const int FireOil = 91, FireOilSprite = 32, PictureSide = 128;

    sealed class Flask(int which, string key, string name, string path, string icon, Func<bool> allowed, string command, float normal,
                       float least, float most)
    {
        public readonly int Which = which;
        public readonly string Key = key, Name = name, Path = path, Icon = icon, Command = command;
        public readonly Func<bool> Allowed = allowed;
        public readonly float Normal = normal, Least = least, Most = most;
        public bool Recipe => Which == SpeedRecipe;
        public float Percent = normal;
        public int Type;                            // its kind in this level, 0 = none yet
        public int Source;                          // the kind its row is a copy of
        public IntPtr Stack, Inv, Player, Item;
        public int Last, Carry, Keys;
        public long NoPlayerSince, NewPlayerSince;
        public IntPtr Pictured;                     // the table of pictures its row was put in, with Shown
        public int Shown = -1;
        public long PictureAsked;
        public byte[]? Pixels;
        public bool NoIcon;
        public IntPtr Tex, TexScreen;               // its own texture and sprite (native/picture.cpp), made in level TexLevel
        public int TexId, TexLevel = -1, Slot = -1, NoPictureLevel = -1;
        public long PictureMade;
        public volatile bool Making;
        public bool NoRoom;                         // no kind free in this level: it waits for one
        public byte* NameText, AboutText;
        public bool Out, OutPlaced;                 // taken out while the game saves
        public int OutX, OutY, OutKeys;
        public byte OutSeen;
        public string Said = "";
        public int RowLevel = -1;                   // the level its row was made in
        public int ShopLevel = -1, Sold = -1;       // the recipe: the level it was given or put on sale in; shop.cpp's count then
    }

    static readonly Flask[] _flasks =
    [
        new(Strength, "flaskofstrength", "Flask of Strength", "AllLevels/Items/FlaskOfStrength", "flask_strength_icon.png",
            () => Options.FlaskStrengthOn, "flaskofstrengthdamage", 10f, -90f, 1000f),
        new(Speed, "flaskofspeed", "Flask of Speed", "AllLevels/Items/FlaskOfSpeed", "flask_speed_icon.png",
            () => Options.FlaskSpeedOn, "flaskofspeedboost", 10f, -90f, 1000f),
        new(Ki, "flaskofki", "Flask of Ki", "AllLevels/Items/FlaskOfKi", "flask_ki_icon.png",
            () => Options.FlaskKiOn, "flaskofkirefill", 10f, 0f, 1000f),
        new(Iron, "flaskofironskin", "Flask of Iron Skin", "AllLevels/Items/FlaskOfIronSkin", "flask_iron_icon.png",
            () => Options.FlaskIronOn, "flaskofironskinarmor", 50f, -200f, 100f),
        new(Step, "shadowstep", "Shadow Step", "AllLevels/Items/ShadowStep", "shadow_step_icon.png",
            () => Options.ShadowStepOn, "shadowstepdistance", 6f, 1f, 30f),
        new(SpeedRecipe, "flaskofspeedrecipe", "Flask of Speed Recipe", "AllLevels/Items/FlaskOfSpeedRecipe", "",
            () => Options.FlaskSpeedOn, "", 0f, 0f, 0f),
    ];

    const uint GAME_DATA = 0x86382c, RENDER = 0x873984, PICTURE_TABLE = 0x82e7c8, PICTURE_TABLE_END = 0x82ed20;
    const uint FN_THING = 0x60a200, FN_PART = 0x4f99f0, RECIPE_PART = 0x7911dc, VT_RECIPE = 0x79671c;   // the item's thing; its part by name: "PotionRecipe"
    const int RP_POTION = 0x30, RP_FIRST = 0x34, RECIPE_SIZE = 0x58;
    const uint FN_NEW = 0x4414f0, FN_DELETE = 0x4414c0, FN_TEXT = 0x45e810, FN_PLAYER_SAVE = 0x5c8550, FN_STACK = 0x609f50,
               FN_MAKE = 0x60a280, FN_ADD = 0x60a610, FN_SAVE = 0x60aa30, FN_LOAD = 0x60af40, FN_GRID_OUT = 0x60b4a0,
               FN_GRID_FIND = 0x60b650, FN_GRID_IN = 0x60b740, FN_PICTURE_ROW = 0x64a200, FN_PROFILE_SAVE = 0x6780a0;
    /// <summary>What native/flask.cpp hooks, in its order: use an item, the potions' step, the three blows, use from the bag,
    /// may it be used, the hitpoints' change, the item directory's four lookups by template (kind of a thing, kind of a
    /// template, use, name), a recipe's ingredients, the mix.</summary>
    static readonly uint[] Hooked = [0x5dbad0, 0x5ca550, 0x5d5100, 0x5d5770, 0x5d5950, 0x5db870, 0x5cfc20, 0x60c3c0,
                                     0x61cd50, 0x61cdb0, 0x61ce50, 0x61cf30, 0x647f80, 0x64b080];
    /// <summary>What native/kinds.cpp hooks, in its order: add an item, a kind's row of the inventory's pictures, its five
    /// pictures (the quick key, the main quick key, the silhouette, the collection, the bag).</summary>
    static readonly uint[] KindHooked = [0x60a610, 0x64a200, 0x64b570, 0x64b5a0, 0x64b5d0, 0x64b600, 0x64b630];
    /// <summary>... and what it calls or changes: a stack's count, the size the item directory is made with.</summary>
    static readonly uint[] KindNeeds = [0x60a560, 0x66f640];
    /// <summary>... and what it calls or changes: the Flaming Oil's maker, start, end, step, its flames, the player's weapon, the
    /// animations, the aim blend, the run, Kunoichi's power, the jump, the fall, the balance, where an actor is, the move to a
    /// place, the line test.</summary>
    static readonly uint[] Needs = [0x5c07a0, 0x5c07e0, 0x5c0840, 0x5c3010, 0x5c1dc0, 0x5c1efe, 0x5c88f0, 0x528370, 0x60ac60, 0x5d76c0,
                                    0x52e510, 0x606200, 0x5e5930, 0x602040, 0x6084e0, 0x607f20, 0x4f94d0, 0x5c5250, 0x4caab0,
                                    0x48e140, 0x651340,      // (native/picture.cpp: a free texture id; the screen's sprites, as it copies them)
                                    0x60a200, 0x4f9b50];     // (the mix: a stack's template; its part of a class)
    const uint VT_SCREEN = 0x7a10e4, VT_TEXTURES = 0x76e6e4;

    const int G_DIRECTORY = 0x156c, G_SCREEN = 0x1598;
    const int ROW = 0xac, R_TYPE = 4, R_TEMPLATE = 0x18, R_PATH = 0x1c, R_NAME = 0x5c, R_ANYONE = 0xac;
    const int I_COUNT = 0x30, I_LIST = 0x34, I_GRID = 0x28c, I_SEEN = 0x9a4, MAX_STACKS = 150;
    const int S_TYPE = 8, S_SIZE = 0xc, S_PLAYER = 0x1c, S_ITEM = 0x20;
    const int P_KEYS = 0x10860, P_INVENTORY = 0x10f8c;
    const int PIC_ROW = 0x28, PIC_ON = 0, PIC_ABOUT = 0x1c, PIC_NAME = 0x24;    // the inventory's table of item pictures and names

    static bool _on, _hooked, _failed, _arrows;
    /// <summary>The Tengu shop sells the recipe (native/shop.cpp); else it is there whenever the Flask of Speed is.</summary>
    static bool _shop;
    const int ShopPrice = 30;
    /// <summary>What native/shop.cpp hooks, in its order: the shop's GetPotionRecipe and GetPotionType.</summary>
    static readonly uint[] ShopHooked = [0x627c50, 0x627ec0];
    static int _more;                               // the first of our kinds past the game's (92), 0 = the free kinds of each level
    static volatile int _level;                     // counts the levels: a picture made in another is gone with it

    /// <summary>A flask's mod is on, and the game's code is the one this is made for.</summary>
    public static bool On => _on;

    static bool Real(IntPtr p) => (nint)p > 0x10000 && (nint)p < 0x7ff00000;

    // ── at the start ────────────────────────────────────────────────────────────────────────

    /// <summary>One of the item mods is on in this launch.</summary>
    public static bool AnyMod => _flasks.Any(f => f.Allowed());

    /// <summary>Once, at the start: what happens when one is drunk (native/flask.cpp).</summary>
    public static void Install()
    {
        if (!AnyMod) return;
        foreach (uint at in Hooked.Concat(Needs))
            if (!GameExe.AsShipped(at)) { Win32.Log($"flask: the game's code at 0x{at:x} is not the one this is made for: no flasks"); return; }
        _on = Native.HookFlasks([.. Hooked.Select(Mem.Va)]);
        if (_on)
        {
            uint bad = KindHooked.Concat(KindNeeds).FirstOrDefault(at => !GameExe.AsShipped(at));
            if (bad != 0) Win32.Log($"flask: the game's code at 0x{bad:x} is not the one this is made for: our items take the free item kinds of each level");
            else _more = Native.HookKinds([.. KindHooked.Select(Mem.Va)]);
            if (_more > 0) Win32.Log($"flask: our items are item kinds {_more} .. {_more + _flasks.Length - 1}, in every level");
        }
        foreach (var f in _flasks) if (!f.Recipe) Native.FlaskPercent(f.Which, f.Percent);
        // the recipe: the Tengu shop sells it; without our kinds, it is there whenever the Flask of Speed is, in every level
        if (_on && Options.FlaskSpeedOn)
        {
            _shop = _more > 0 && HookShop();
            if (!_shop) _flasks[SpeedRecipe].Carry = 1;
        }
        Win32.Log(_on ? $"flask: can be used here (built-in mods: {string.Join(", ", _flasks.Where(f => !f.Recipe && !Hidden(f)).Select(f => $"{f.Name} {(f.Allowed() ? "on" : "off")}"))})"
                      : "flask: they can't be used here (the log says why)");
    }

    /// <summary>The flask's own built-in mod is on in this launch.</summary>
    static bool Allowed(Flask f) => f.Allowed();
    /// <summary>Not in this build at all: the items still being tested, in a release overlay (<see cref="Options.TestItems"/>).</summary>
    static bool Hidden(Flask f) => !Options.TestItems && f.Which is Strength or Ki or Iron or Step;

    static bool HookShop()
    {
        uint bad = ShopHooked.FirstOrDefault(at => !GameExe.AsShipped(at));
        if (bad != 0) { Win32.Log($"flask: the game's code at 0x{bad:x} is not the one this is made for: the Flask of Speed Recipe is there without the Tengu shop"); return false; }
        if (!Native.HookShop(ShopPrice, [.. ShopHooked.Select(Mem.Va)])) { Win32.Log("flask: the Tengu shop could not be hooked: the Flask of Speed Recipe is there without it"); return false; }
        Win32.Log($"flask: the Tengu shop sells the Flask of Speed Recipe for {ShopPrice} coins, bought once for each save slot");
        return true;
    }

    /// <summary>The recipe, when the Tengu shop sells it.</summary>
    static bool ForSale(Flask f) => f.Recipe && _shop && f.Allowed();

    /// <summary>`set all n`: each flask whose mod is on (the recipe: known, or not).</summary>
    public static void SetAll(int n)
    {
        foreach (var f in _flasks) if (Allowed(f)) Set(f.Which, f.Recipe ? Math.Min(n, 1) : n);
    }

    /// <summary>A new level: the potions made in the last one are gone with it, and the kinds are chosen anew.</summary>
    public static void Forget()
    {
        if (!_on) return;
        Native.FlaskForget();
        if (_shop) Native.ShopForget();
        _level++;
        foreach (var f in _flasks) { f.Tex = f.TexScreen = IntPtr.Zero; f.TexId = 0; f.NoRoom = false; }
        for (int i = 0; i < _told.Length; i++) { Native.FlaskKind(i, 0); _told[i] = 0; }
    }

    // ── the console ─────────────────────────────────────────────────────────────────────────

    /// <summary>Which flask the name in `set` is, or -1.</summary>
    public static int Which(string name)
    {
        foreach (var f in _flasks) if (!Hidden(f) && (string.Equals(f.Key, name, StringComparison.OrdinalIgnoreCase) || string.Equals(f.Key + "s", name, StringComparison.OrdinalIgnoreCase))) return f.Which;
        return -1;
    }

    /// <summary>The names `set` takes.</summary>
    public static IEnumerable<string> Names => _flasks.Where(f => !Hidden(f)).Select(f => f.Key);

    /// <summary>The name of a kind of item that is a flask in this level, or null.</summary>
    public static string? NameOf(int type)
    {
        foreach (var f in _flasks) if (f.Type != 0 && f.Type == type) return f.Key;
        return null;
    }

    /// <summary>A kind of item that is a flask in this level.</summary>
    public static bool IsFlask(int type) => type != 0 && _flasks.Any(f => f.Type == type);

    /// <summary>There are some of either in the bag, or were in the last level.</summary>
    public static bool Any => _flasks.Any(f => f.Stack != IntPtr.Zero || f.Carry > 0);

    public static void RunStrength(string[] a) => Run(Strength, a);
    public static void RunSpeed(string[] a) => Run(Speed, a);
    public static string StrengthText => TextOf(Strength);
    public static string SpeedText => TextOf(Speed);
    public static void ResetStrength() => Reset(Strength);
    public static void ResetSpeed() => Reset(Speed);

    /// <summary>The console commands that change one (`flaskofkirefill` ...), with the item they are of.</summary>
    public static IEnumerable<(string Command, int Which)> Knobs => _flasks.Where(f => !f.Recipe && !Hidden(f)).Select(f => (f.Command, f.Which));

    public static string TextOf(int which) => Text(_flasks[which]);
    public static void Reset(int which) => Percent(_flasks[which], _flasks[which].Normal);

    public static void Run(int which, string[] a)
    {
        var f = _flasks[which];
        bool meters = f.Which == Step;
        var s = a.Length > 1 ? a[1].ToLowerInvariant().TrimEnd('%', 'm') : "show";
        if (s is "reset" or "off" or "default" or "normal") Percent(f, f.Normal);
        else if (float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && float.IsFinite(v) && v >= f.Least && v <= f.Most) Percent(f, v);
        else if (s != "show") { DevConsole.Log($"usage: {f.Command} <{(meters ? "meters" : "percent")}, {f.Least:0} to {f.Most:0}> | show | reset"); return; }
        DevConsole.Log(Text(f));
    }

    static string Text(Flask f)
    {
        float p = Math.Abs(f.Percent);
        string s = f.Which switch
        {
            Strength => $"{p:0.##}% {(f.Percent >= 0 ? "more" : "less")} damage while the {f.Name} works",
            Speed => $"{p:0.##}% {(f.Percent >= 0 ? "faster" : "slower")} while the {f.Name} works",
            Ki => $"{p:0.##}% of the Ki meter filled every second while the {f.Name} works",
            Iron => f.Percent >= 0 ? $"{p:0.##}% less damage taken while the {f.Name} works" : $"{p:0.##}% more damage taken while the {f.Name} works",
            _ => $"the {f.Name} takes you {p:0.#} meters ahead",
        };
        bool meters = f.Which == Step;
        s = $"{f.Command} = {s}" + (f.Percent == f.Normal ? " (normal)" : $" (normal: {f.Normal:0}{(meters ? " meters" : "%")})");
        if (!Allowed(f)) s += $"   (the {f.Name} mod is off in the launcher: there is none this time)";
        else if (!_on) s += "   (the flasks can't be used in this ninja.exe)";
        return s;
    }

    static void Percent(Flask f, float v)
    {
        if (f.Recipe) return;
        f.Percent = v;
        Native.FlaskPercent(f.Which, v);
        f.AboutText = null;                         // (the old one is left: the game may still show it)
        if (_hooked) P2Body.OnGameThread(() => { if (Here(f, out _)) Texts(f); });
    }

    static string About(Flask f)
    {
        float p = Math.Abs(f.Percent);
        return f.Which switch
        {
            Strength => $"Your weapons do {p:0.#}% {(f.Percent >= 0 ? "more" : "less")} damage for 20 seconds. Your blade burns red while it works.",
            Speed => $"You run, attack and aim {p:0.#}% {(f.Percent >= 0 ? "faster" : "slower")} for 20 seconds. Your blade burns blue while it works.",
            Ki => $"Your Ki fills up, {p:0.#}% of it every second, for 20 seconds. Your blade burns green while it works.",
            Iron => $"You take {p:0.#}% {(f.Percent >= 0 ? "less" : "more")} damage for 20 seconds. Your blade burns orange while it works.",
            Step => $"Use it to step {p:0.#} meters ahead at once, the way you are going, or the way you are looking.",
            _ => "Mix a Blue Petal and a Horsetail into a Flask of Speed.",
        };
    }

    /// <summary>`set flaskofstrength n` / `set flaskofspeed n`. The answer goes to the console.</summary>
    public static void Set(int which, int n) => P2Body.OnGameThread(() =>
    {
        var f = _flasks[which];
        string say;
        try
        {
            if (!Allowed(f)) say = $"there is no {f.Name} this time: its mod is off in the launcher";
            else if (!_on) say = "the flasks can't be drunk in this ninja.exe (overlay.log says why)";
            else if (n <= 0 && !Here(f, out _))
            {
                f.Carry = 0; f.NoRoom = false;
                if (ForSale(f)) Native.ShopKeep(false);
                say = $"{f.Key}: 0" + (ForSale(f) ? " (the Tengu shop sells it)" : "");
            }
            else if (!Ready(f, out var inv)) say = $"there is no {f.Name} in this level: {f.Said}";
            else
            {
                int now = *(int*)f.Stack;
                if (n > now) ((delegate* unmanaged[Thiscall]<IntPtr, int, int, int>)Mem.Va(FN_ADD))(inv, f.Type, n - now);
                else if (n < now) *(int*)f.Stack = Math.Max(n, 0);
                f.Last = *(int*)f.Stack;
                f.Carry = 0;
                say = f.Last <= 0 ? (ForSale(f) ? Unlearn(f, inv) : Release(f, inv)) : $"{f.Key}: {f.Last}" + (f.Last < n ? $" (no room for {n})" : "");
            }
        }
        catch (Exception e) { say = $"{f.Key}: {e.Message}"; Win32.Log("flask: " + e); }
        GameApi.Queue(() => DevConsole.Log(say));
    });

    /// <summary>None left: out of the bag and off the quick keys.</summary>
    static void Empty(Flask f, IntPtr inv)
    {
        if (InGrid(f, inv, out _, out _)) ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, int>)Mem.Va(FN_GRID_OUT))(inv + I_GRID, f.Stack);
        for (int i = 0; i < 5; i++) if (*(IntPtr*)(f.Player + P_KEYS + i * 4) == f.Stack) *(IntPtr*)(f.Player + P_KEYS + i * 4) = IntPtr.Zero;
    }

    /// <summary>
    /// `set x 0`: none left, and its kind given back, so another of ours can have it in this level (there are only a few).
    /// Not the Flask of Speed while its recipe is in the bag: the recipe makes that kind. On the game's thread.
    /// </summary>
    static string Release(Flask f, IntPtr inv)
    {
        Empty(f, inv);
        var recipe = _flasks[SpeedRecipe];
        if (f.Which == Speed && (Here(recipe, out _) || ForSale(recipe) && recipe.RowLevel == _level))
            return $"{f.Key}: 0 (its item kind stays: the recipe makes it)";
        int type = f.Type;
        int at = At(f, inv);
        if (at >= 0)
        {
            int n = *(int*)(inv + I_COUNT);
            var list = (IntPtr*)(inv + I_LIST);
            for (int i = at; i < n - 1; i++) list[i] = list[i + 1];
            *(int*)(inv + I_COUNT) = n - 1;
        }
        var dir = Directory();
        if (dir != IntPtr.Zero && RowIsOurs(f, type)) new Span<byte>((void*)(dir + type * ROW + 4), ROW).Clear();
        bool shared = type < GameKinds;                 // one of the level's free kinds: another of ours may take it now
        if (shared) *(byte*)(inv + I_SEEN + type) = 0;  // (past them there is no flag: the bag's width is there)
        f.Stack = f.Item = f.Inv = f.Player = f.Pictured = IntPtr.Zero;
        f.Type = 0;
        f.Last = f.Keys = 0;
        f.Shown = -1;
        Tell();
        foreach (var o in _flasks) o.NoRoom = false;    // the ones waiting for a kind may have this one
        Native.PagesRebuild();
        if (!shared) { Win32.Log($"flask: the {f.Name} is gone from this level (item {type})"); return $"{f.Key}: 0"; }
        Win32.Log($"flask: the {f.Name} is gone from this level; item kind {type} is free again");
        return $"{f.Key}: 0 (item kind {type} is free again for the other new items)";
    }

    /// <summary>Some into the bag again, as they were in the level before. On the game's thread. No room: they wait.</summary>
    static void Give(Flask f, int n) => P2Body.OnGameThread(() =>
    {
        try
        {
            if (!Ready(f, out var inv))
            {
                f.Carry = Math.Max(f.Carry, n);
                f.NoRoom = true;
                Win32.Log($"flask: the {n} {f.Name} can't be in this level's bag ({f.Said}): they wait");
                return;
            }
            int now = *(int*)f.Stack;
            if (n > now) ((delegate* unmanaged[Thiscall]<IntPtr, int, int, int>)Mem.Va(FN_ADD))(inv, f.Type, n - now);
            f.Last = *(int*)f.Stack;
            Win32.Log($"flask: {f.Last} {f.Name} in this level's bag too");
        }
        catch (Exception e) { f.Carry = Math.Max(f.Carry, n); Win32.Log("flask: " + e.Message); }
    });

    // ── is it there? ────────────────────────────────────────────────────────────────────────

    static IntPtr Directory()
    {
        var gd = *(IntPtr*)Mem.Va(GAME_DATA);
        if (!Real(gd) || !Mem.Readable(gd + G_DIRECTORY, 4)) return IntPtr.Zero;
        var dir = *(IntPtr*)(gd + G_DIRECTORY);
        return Real(dir) && Mem.Readable(dir, (FireOil + 2) * ROW) ? dir : IntPtr.Zero;
    }

    /// <summary>The directory's row of this kind is the flask's.</summary>
    static bool RowIsOurs(Flask f, int type)
    {
        var dir = Directory();
        if (dir == IntPtr.Zero || type <= 0) return false;
        var row = dir + type * ROW;
        return *(int*)(row + R_TYPE) == type && Is(row + R_PATH, f.Path);
    }

    static bool Here(Flask f, out IntPtr inv)
    {
        inv = IntPtr.Zero;
        return f.Stack != IntPtr.Zero && Inventory.Get(out inv, out var pl) && inv == f.Inv && pl == f.Player && At(f, inv) >= 0;
    }

    /// <summary>Where in the list, or -1. ⚠ Looked at every time: a new level may put other things at the same addresses.</summary>
    static int At(Flask f, IntPtr inv)
    {
        if (f.Stack == IntPtr.Zero || inv != f.Inv) return -1;
        int n = *(int*)(inv + I_COUNT);
        for (int i = Math.Min(n, MAX_STACKS) - 1; i >= 0; i--)
            if (*(IntPtr*)(inv + I_LIST + i * 4) == f.Stack)
                return Mem.Readable(f.Stack, 0x28) && *(int*)(f.Stack + S_TYPE) == f.Type && *(IntPtr*)(f.Stack + S_ITEM) == f.Item
                       && f.Item != IntPtr.Zero && *(IntPtr*)(f.Stack + S_PLAYER) == f.Player ? i : -1;
        return -1;
    }

    /// <summary>The same, for the game's own thread, by what it IS: a stack of the kind whose row is ours.</summary>
    static int Find(Flask f, IntPtr inv)
    {
        if (!Real(inv)) return -1;
        if (At(f, inv) is var at && at >= 0) return at;
        if (f.Type == 0 || !RowIsOurs(f, f.Type)) return -1;
        int n = Math.Min(*(int*)(inv + I_COUNT), MAX_STACKS);
        for (int i = n - 1; i >= 0; i--)
        {
            var st = *(IntPtr*)(inv + I_LIST + i * 4);
            if (!Real(st) || !Mem.Readable(st, 0x28) || *(int*)(st + S_TYPE) != f.Type || *(IntPtr*)(st + S_ITEM) == IntPtr.Zero) continue;
            f.Item = *(IntPtr*)(st + S_ITEM);
            f.Player = *(IntPtr*)(st + S_PLAYER);
            f.Inv = inv;
            f.Stack = st;
            return i;
        }
        return -1;
    }

    // ── making it ───────────────────────────────────────────────────────────────────────────

    /// <summary>The kind, the stack and the hooks are there, or are made now. On the game's thread.</summary>
    static bool Ready(Flask f, out IntPtr inv)
    {
        if (Here(f, out inv)) return true;
        if (_failed) return false;
        if (!Inventory.Get(out inv, out var player)) return No(f, "no inventory", false);
        if (!Hook()) return false;
        // the recipe makes this level's Flask of Speed: that one first
        if (f.Recipe && !Ready(_flasks[Speed], out _)) return No(f, "no Flask of Speed in this level to make", false);
        if (Find(f, inv) >= 0) { Tell(); PictureRow(f); return true; }
        var dir = Directory();
        if (dir == IntPtr.Zero) return No(f, "no item directory", false);
        int n = *(int*)(inv + I_COUNT);
        if (n is < 1 or >= MAX_STACKS) return No(f, $"{n} stacks in the inventory", false);
        if (!MakeRow(f, dir, inv)) return false;
        int type = f.Type;
        var st = ((delegate* unmanaged[Cdecl]<int, IntPtr>)Mem.Va(FN_NEW))(0x28);
        if (st == IntPtr.Zero) return No(f, "no memory", false);
        ((delegate* unmanaged[Thiscall]<IntPtr, int, IntPtr, IntPtr>)Mem.Va(FN_STACK))(st, type, player);
        if ((((delegate* unmanaged[Thiscall]<IntPtr, int>)Mem.Va(FN_MAKE))(st) & 0xff) == 0 || *(IntPtr*)(st + S_ITEM) == IntPtr.Zero)
        {
            ((delegate* unmanaged[Cdecl]<IntPtr, void>)Mem.Va(FN_DELETE))(st);
            return No(f, "the game would not make its item", true);
        }
        f.Item = *(IntPtr*)(st + S_ITEM);
        f.Player = player;
        f.Inv = inv;
        f.Stack = st;
        f.Pictured = IntPtr.Zero;
        f.Shown = -1;
        f.NoRoom = false;
        f.Said = "";
        Append(f, inv);
        if (f.Recipe && !Teach(f)) Win32.Log("flask: the recipe can't make anything (see above)");
        Tell();
        Win32.Log($"flask: the {f.Name} is item {type} in this level (a copy of item {f.Source}), stack {n} of the inventory, at most {*(int*)(st + 4)}");
        PictureRow(f);          // (at once: a kind with a picture row of the game's would show the game's picture until then)
        Texts(f);
        return true;
    }

    /// <summary>
    /// Its kind in this level and its row of the item directory there: a copy of one of the level's own potions (recipes),
    /// with our name and path. No stack. False: the log says why. On the game's thread.
    /// </summary>
    static bool MakeRow(Flask f, IntPtr dir, IntPtr inv)
    {
        // what its row is a copy of: one of the level's own potions (recipes)
        IntPtr src = IntPtr.Zero;
        foreach (int s in f.Recipe ? RecipeSources : Sources)
        {
            var sr = dir + s * ROW;
            if (*(int*)(sr + R_TYPE) == s && *(IntPtr*)(sr + R_TEMPLATE) != IntPtr.Zero && !Ours(s)) { src = sr; break; }
        }
        if (src == IntPtr.Zero) return No(f, $"no {(f.Recipe ? "recipe" : "potion")} in this level to make it from", false);
        // its kind: ours past the game's, else one the level has no item of, nor a stack of, and not another of ours
        int type = _more > 0 ? _more + f.Which : 0;
        if (type == 0)
        foreach (int k in (ReadOnlySpan<int>)[f.Type, .. f.Recipe ? RecipeKinds : Kinds])
        {
            if (k <= 0 || (!f.Recipe && k == WaterWalkRecipe && Allowed(_flasks[SpeedRecipe]))) continue;
            if (_flasks.Any(o => o != f && o.Type == k && RowIsOurs(o, k))) continue;
            if (*(int*)(dir + k * ROW + R_TYPE) != 0 && !RowIsOurs(f, k)) continue;
            if (HasStackOf(inv, k)) continue;
            type = k;
            break;
        }
        if (type == 0)
        {
            var mine = _flasks.Where(o => o != f && o.Type != 0 && RowIsOurs(o, o.Type)).Select(o => $"{o.Key} {o.Type}").ToList();
            return No(f, "no item kind is free in this level (the game has 91 kinds of items, and this level's own items" +
                         (mine.Count > 0 ? $" and the other new ones ({string.Join(", ", mine)})" : "") + " fill them all)" +
                         (mine.Count > 0 ? ": `set <one of them> 0` frees one" : ""), false);
        }
        var row = dir + type * ROW;
        // (past the game's kinds always: the row may be the last level's, in the same memory, with its template gone)
        if (type >= GameKinds || !RowIsOurs(f, type))
        {
            Buffer.MemoryCopy((void*)(src + 4), (void*)(row + 4), ROW, ROW);
            Put(row + R_PATH, 0x40, f.Path);
            Put(row + R_NAME, 0x40, f.Name);
            if (!f.Recipe) *(byte*)(row + R_ANYONE) = 1;   // every ninja may drink it, not only Hiro (the game's potions are in its list, 0x5c6e10)
            *(int*)(row + R_TYPE) = type;
        }
        f.Type = type;
        f.Source = *(int*)(src + R_TYPE);
        f.RowLevel = _level;
        return true;
    }

    // ── the Tengu shop ──────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The recipe in a new level, when the Tengu shop sells it: given when this save slot has bought it (native/shop.cpp keeps
    /// that), else put on sale. Looked at again when one was bought: the stack shop.cpp made then is taken over. Every frame
    /// until the level has it.
    /// </summary>
    static void Shop(Flask f)
    {
        int sold = Native.ShopSold();
        if (f.ShopLevel == _level && f.Sold == sold) return;
        f.ShopLevel = _level;
        f.Sold = sold;
        f.Carry = 0;                                // (what the last level had says nothing: it may have been another save slot)
        if (Native.ShopBought() > 0) { Give(f, 1); return; }
        P2Body.OnGameThread(() => { try { Offer(f); } catch (Exception e) { Win32.Log("flask: " + e.Message); } });
    }

    /// <summary>On sale in this level: its row and its kind told, NO stack (the recipe scroll would show it). On the game's thread.</summary>
    static void Offer(Flask f)
    {
        if (Here(f, out _) || !Inventory.Get(out var inv, out _) || !Hook()) return;
        if (!Ready(_flasks[Speed], out _)) { No(f, "no Flask of Speed in this level: the Tengu shop can't sell its recipe", false); return; }
        if (Find(f, inv) >= 0)
        {
            // bought, and mod_shop.txt could not say so (shop.cpp logs why): it is the player's until the game is closed
            Tell();
            PictureRow(f);
            Win32.Log($"flask: the {f.Name} was bought (item {f.Type})");
            return;
        }
        var dir = Directory();
        if (dir == IntPtr.Zero) { No(f, "no item directory", false); return; }
        if (!MakeRow(f, dir, inv)) return;
        Tell();
        Win32.Log($"flask: the {f.Name} is for sale at the Tengu shop in this level, {ShopPrice} coins (item {f.Type}, a copy of item {f.Source}'s row)");
    }

    /// <summary>`set flaskofspeedrecipe 0`: out of the bag, this save slot has it no more, and the Tengu shop sells it again (its
    /// row stays). On the game's thread.</summary>
    static string Unlearn(Flask f, IntPtr inv)
    {
        Empty(f, inv);
        int at = At(f, inv);
        if (at >= 0)
        {
            int n = *(int*)(inv + I_COUNT);
            var list = (IntPtr*)(inv + I_LIST);
            for (int i = at; i < n - 1; i++) list[i] = list[i + 1];
            *(int*)(inv + I_COUNT) = n - 1;
        }
        f.Stack = f.Item = f.Inv = f.Player = f.Pictured = IntPtr.Zero;
        f.Last = f.Keys = 0;
        f.Shown = -1;
        Native.ShopKeep(false);
        f.ShopLevel = _level;                       // (not given again in this level)
        f.Sold = Native.ShopSold();
        Tell();
        Native.PagesRebuild();
        Win32.Log($"flask: the {f.Name} is gone from the bag; the Tengu shop sells it again");
        return $"{f.Key}: 0 (the Tengu shop sells it again)";
    }

    /// <summary>A kind that is one of our items' in this level.</summary>
    static bool Ours(int type) => type > 0 && _flasks.Any(o => o.Type == type && RowIsOurs(o, type));

    /// <summary>The inventory has a stack of that kind.</summary>
    static bool HasStackOf(IntPtr inv, int type)
    {
        int n = Math.Min(*(int*)(inv + I_COUNT), MAX_STACKS);
        for (int i = 0; i < n; i++)
        {
            var st = *(IntPtr*)(inv + I_LIST + i * 4);
            if (Real(st) && Mem.Readable(st, 0x28) && *(int*)(st + S_TYPE) == type) return true;
        }
        return false;
    }

    /// <summary>
    /// What our recipe makes and of what. Its item's PotionRecipe part is on the template it shares with the game's recipe
    /// and potion: only looked at, never changed. native/flask.cpp says a Blue Petal and a Horsetail go in and the Flask of
    /// Speed of this level comes out (Native.FlaskKind tells it both kinds). On the game's thread.
    /// </summary>
    static bool Teach(Flask r)
    {
        int speed = _flasks[Speed].Type;
        if (speed <= 0) return No(r, "no Flask of Speed kind", false);
        var thing = ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr>)Mem.Va(FN_THING))(r.Stack);
        if (!Real(thing)) return No(r, "its item has no thing", false);
        var part = ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, IntPtr>)Mem.Va(FN_PART))(thing, Mem.Va(RECIPE_PART));
        if (!Real(part) || !Mem.Readable(part, RECIPE_SIZE) || *(IntPtr*)part != Mem.Va(VT_RECIPE))
            return No(r, $"its item has no recipe part ({(Real(part) && Mem.Readable(part, 4) ? $"0x{*(uint*)part:x}" : "none")})", false);
        var p = (int*)(part + RP_FIRST);
        Win32.Log($"flask: the recipe is a copy of item {r.Source}'s (its PotionRecipe: item {*(int*)(part + RP_POTION)} from {p[1]} x {p[0]}, {p[3]} x {p[2]}, {p[5]} x {p[4]}; left as it is)");
        Win32.Log($"flask: the {r.Name} makes item {speed} (the Flask of Speed) from a Blue Petal ({BluePetal}) and a Horsetail ({Horsetail})");
        return true;
    }

    static readonly int[] _told = new int[SpeedRecipe + 1];

    /// <summary>
    /// native/flask.cpp hears the kinds that are ours in this level (what is drunk; the rows its lookups skip). By the row,
    /// not by the stack: the stack is out of the list while the game saves.
    /// </summary>
    static void Tell()
    {
        for (int i = 0; i < _told.Length; i++)
        {
            var f = _flasks[i];
            // (the recipe on sale has no stack: its row of this level is enough)
            bool there = f.Stack != IntPtr.Zero || ForSale(f) && f.RowLevel == _level;
            int k = f.Type != 0 && there && RowIsOurs(f, f.Type) ? f.Type : 0;
            if (k == _told[i]) continue;
            _told[i] = k;
            Native.FlaskKind(i, k);
        }
    }

    static bool No(Flask f, string why, bool forGood)
    {
        if (why != f.Said) { f.Said = why; Win32.Log($"flask: {f.Name}: {why}"); }
        _failed |= forGood;
        return false;
    }

    static void Append(Flask f, IntPtr inv)
    {
        int n = *(int*)(inv + I_COUNT);
        if (n >= MAX_STACKS) return;
        *(IntPtr*)(inv + I_LIST + n * 4) = f.Stack;
        *(int*)(inv + I_COUNT) = n + 1;
    }

    static bool Is(IntPtr at, string s)
    {
        for (int i = 0; i < s.Length; i++) if (((byte*)at)[i] != s[i]) return false;
        return ((byte*)at)[s.Length] == 0;
    }

    static void Put(IntPtr at, int room, string s)
    {
        for (int i = 0; i < room; i++) ((byte*)at)[i] = i < s.Length ? (byte)s[i] : (byte)0;
    }

    // ── hooks ───────────────────────────────────────────────────────────────────────────────

    static IntPtr _oText, _oSave, _oLoad, _oPlayerSave, _oProfileSave;

    /// <summary>
    /// The saves, the checkpoint load and the texts. ⚠ The snowball hooks the same ones: Detour.Chain puts each in front
    /// of whatever is there already, whichever comes first.
    /// </summary>
    static bool Hook()
    {
        if (_hooked) return true;
        if (_failed) return false;
        foreach (uint at in (ReadOnlySpan<uint>)[FN_NEW, FN_DELETE, FN_TEXT, FN_PLAYER_SAVE, FN_STACK, FN_MAKE, FN_ADD, FN_SAVE, FN_LOAD,
                                                 FN_GRID_OUT, FN_GRID_FIND, FN_GRID_IN, FN_PICTURE_ROW, FN_PROFILE_SAVE])
            if (!GameExe.AsShipped(at)) { _failed = true; Win32.Log($"flask: the game's code at 0x{at:x} is not the one this is made for"); return false; }
        // ⚠ the saves first: without those there must be no stack
        _oSave = Detour.Chain(Mem.Va(FN_SAVE), (IntPtr)(delegate* unmanaged[Thiscall]<IntPtr, IntPtr, void>)&SaveDetour);
        _oPlayerSave = Detour.Chain(Mem.Va(FN_PLAYER_SAVE), (IntPtr)(delegate* unmanaged[Thiscall]<IntPtr, IntPtr, void>)&PlayerSaveDetour);
        _oProfileSave = Detour.Chain(Mem.Va(FN_PROFILE_SAVE), (IntPtr)(delegate* unmanaged[Thiscall]<IntPtr, void>)&ProfileSaveDetour);
        _oLoad = Detour.Chain(Mem.Va(FN_LOAD), (IntPtr)(delegate* unmanaged[Thiscall]<IntPtr, IntPtr, void>)&LoadDetour);
        foreach (var f in _flasks) f.NameText = Ansi(f.Name);
        _oText = Detour.Chain(Mem.Va(FN_TEXT), (IntPtr)(delegate* unmanaged[Thiscall]<IntPtr, byte*, byte*>)&TextDetour);
        if (_oSave == IntPtr.Zero || _oPlayerSave == IntPtr.Zero || _oProfileSave == IntPtr.Zero || _oLoad == IntPtr.Zero || _oText == IntPtr.Zero)
        {
            _failed = true;
            Win32.Log("flask: a function could not be hooked");
            return false;
        }
        _hooked = true;
        return true;
    }

    // ── saving and loading ──────────────────────────────────────────────────────────────────

    static int _outDepth;

    /// <summary>The game is about to write its inventory down: without ours.</summary>
    static void TakeOut(IntPtr inv)
    {
        if (_outDepth++ > 0) return;                // (the player's save has the inventory's in it)
        foreach (var f in _flasks)
        {
            f.Out = false;
            int at = Find(f, inv);
            if (at < 0) continue;
            f.Out = true;
            int n = *(int*)(inv + I_COUNT);
            var list = (IntPtr*)(inv + I_LIST);
            for (int i = at; i < n - 1; i++) list[i] = list[i + 1];
            *(int*)(inv + I_COUNT) = n - 1;
            f.OutPlaced = InGrid(f, inv, out f.OutX, out f.OutY);
            if (f.OutPlaced) ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, int>)Mem.Va(FN_GRID_OUT))(inv + I_GRID, f.Stack);
            f.OutKeys = 0;
            for (int i = 0; i < 5; i++)
                if (*(IntPtr*)(f.Player + P_KEYS + i * 4) == f.Stack) { f.OutKeys |= 1 << i; *(IntPtr*)(f.Player + P_KEYS + i * 4) = IntPtr.Zero; }
            if (f.Type < GameKinds)
            {
                f.OutSeen = *(byte*)(inv + I_SEEN + f.Type);
                *(byte*)(inv + I_SEEN + f.Type) = 0;
            }
        }
    }

    static void PutBack()
    {
        if (--_outDepth > 0) return;
        for (int k = _flasks.Length - 1; k >= 0; k--)
        {
            var f = _flasks[k];
            if (!f.Out) continue;
            f.Out = false;
            Append(f, f.Inv);
            if (f.OutPlaced) ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, int, int, int>)Mem.Va(FN_GRID_IN))(f.Inv + I_GRID, f.Stack, f.OutX, f.OutY);
            for (int i = 0; i < 5; i++) if ((f.OutKeys >> i & 1) != 0) *(IntPtr*)(f.Player + P_KEYS + i * 4) = f.Stack;
            if (f.Type < GameKinds) *(byte*)(f.Inv + I_SEEN + f.Type) = f.OutSeen;
        }
    }

    /// <summary>Where in the bag (the grid: width, height, how many, then stack, x, y each).</summary>
    static bool InGrid(Flask f, IntPtr inv, out int x, out int y)
    {
        var g = (int*)(inv + I_GRID);
        for (int i = 0; i < Math.Clamp(g[2], 0, MAX_STACKS); i++)
            if (g[3 + i * 3] == (int)f.Stack) { x = g[4 + i * 3]; y = g[5 + i * 3]; return true; }
        x = y = 0;
        return false;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvThiscall)])]
    static void SaveDetour(IntPtr inv, IntPtr to)
    {
        TakeOut(inv);
        ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, void>)_oSave)(inv, to);
        PutBack();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvThiscall)])]
    static void PlayerSaveDetour(IntPtr player, IntPtr to)
    {
        TakeOut(*(IntPtr*)(player + P_INVENTORY));
        ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, void>)_oPlayerSave)(player, to);
        PutBack();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvThiscall)])]
    static void ProfileSaveDetour(IntPtr state)
    {
        TakeOut(Inventory.Get(out var inv, out _) ? inv : IntPtr.Zero);
        ((delegate* unmanaged[Thiscall]<IntPtr, void>)_oProfileSave)(state);
        PutBack();
    }

    static volatile bool _rekey;

    /// <summary>A checkpoint is loaded: the list gets as long as it was saved and the bag is laid out anew, both without ours.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvThiscall)])]
    static void LoadDetour(IntPtr inv, IntPtr from)
    {
        Span<bool> ours = stackalloc bool[_flasks.Length];
        bool any = false;
        for (int k = 0; k < _flasks.Length; k++) { ours[k] = Find(_flasks[k], inv) >= 0; any |= ours[k]; }
        if (any) _rekey = true;
        ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, void>)_oLoad)(inv, from);
        if (!any) return;
        for (int k = 0; k < _flasks.Length; k++)
        {
            if (!ours[k]) continue;
            var f = _flasks[k];
            if (At(f, inv) < 0) Append(f, inv);
            if (*(int*)f.Stack > 0 && *(int*)(f.Stack + S_SIZE) != 0 && !InGrid(f, inv, out _, out _))
            {
                int x, y;
                if ((((delegate* unmanaged[Thiscall]<IntPtr, int, int*, int*, int>)Mem.Va(FN_GRID_FIND))(inv + I_GRID, *(int*)(f.Stack + S_SIZE), &x, &y) & 0xff) != 0)
                    ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, int, int, int>)Mem.Va(FN_GRID_IN))(inv + I_GRID, f.Stack, x, y);
                else Win32.Log($"flask: no place in the bag for the {f.Name} after the checkpoint");
            }
            if (f.Type < GameKinds) *(byte*)(inv + I_SEEN + f.Type) = 1;
            Win32.Log($"flask: a checkpoint was loaded, {*(int*)f.Stack} {f.Name} still in the bag");
        }
        // the quick keys come after the inventory in the save, so at the player's next step
        P2Body.OnGameThread(() =>
        {
            foreach (var f in _flasks)
                if (Here(f, out _))
                    for (int i = 0; i < 5; i++)
                        if ((f.Keys >> i & 1) != 0 && *(IntPtr*)(f.Player + P_KEYS + i * 4) == IntPtr.Zero && *(int*)f.Stack > 0)
                            *(IntPtr*)(f.Player + P_KEYS + i * 4) = f.Stack;
            _rekey = false;
        });
    }

    // ── its name ────────────────────────────────────────────────────────────────────────────

    static byte* Ansi(string s)
    {
        var p = (byte*)NativeMemory.AllocZeroed((nuint)s.Length + 1);
        for (int i = 0; i < s.Length; i++) p[i] = (byte)s[i];
        return p;
    }

    static byte* AboutOf(Flask f)
    {
        if (f.AboutText == null) f.AboutText = Ansi(About(f));
        return f.AboutText;
    }

    /// <summary>The game looks a text up by its path. Ours are not in its language files.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvThiscall)])]
    static byte* TextDetour(IntPtr texts, byte* path)
    {
        if (path != null)
        {
            var p = path[0] == '/' ? path + 1 : path;
            foreach (var f in _flasks)
            {
                int i = 0;
                while (i < f.Path.Length && (p[i] | 0x20) == (f.Path[i] | 0x20)) i++;
                if (i != f.Path.Length || p[i] != '/') continue;
                if ((p[i + 1] | 0x20) == 's') return f.NameText;
                if ((p[i + 1] | 0x20) == 'd') return AboutOf(f);
            }
        }
        return ((delegate* unmanaged[Thiscall]<IntPtr, byte*, byte*>)_oText)(texts, path);
    }

    /// <summary>The game's on-screen display (ZOnScreenDisplay2), or zero.</summary>
    static IntPtr Screen()
    {
        var gd = *(IntPtr*)Mem.Va(GAME_DATA);
        if (!Real(gd) || !Mem.Readable(gd + G_SCREEN, 4)) return IntPtr.Zero;
        var holder = *(IntPtr*)(gd + G_SCREEN);
        if (!Real(holder) || !Mem.Readable(holder, 4)) return IntPtr.Zero;
        var s = *(IntPtr*)holder;
        return Real(s) && Mem.Readable(s, 0x1200) && *(IntPtr*)s == Mem.Va(VT_SCREEN) ? s : IntPtr.Zero;
    }

    /// <summary>The inventory's table of item pictures and names (ZInventoryItemConverter), or zero.</summary>
    static IntPtr Pictures(IntPtr s)
    {
        if (s == IntPtr.Zero) return IntPtr.Zero;
        var items = *(IntPtr*)(s + 0x10e4 + 0x20);
        return Real(items) && Mem.Readable(items, 0x11a0) && *(IntPtr*)(items + 0xe68) == s + 0xd4 ? items : IntPtr.Zero;
    }

    /// <summary>The name and description the inventory shows, made before our texts were there: ours now.</summary>
    static void Texts(Flask f)
    {
        var items = Pictures(Screen());
        if (items == IntPtr.Zero || f.Type <= 0) return;
        var row = PictureRowOf(items, f.Type);
        if (row == IntPtr.Zero || *(byte*)(row + PIC_ON) == 0) return;      // (ours past the game's kinds have no texts: the text hook names them)
        foreach (var (at, text) in (ReadOnlySpan<(int, IntPtr)>)[(PIC_ABOUT, (IntPtr)AboutOf(f)), (PIC_NAME, (IntPtr)f.NameText)])
        {
            var o = *(IntPtr*)(row + at);
            if (!Real(o) || !Mem.Readable(o, 4) || !Mem.Readable(*(IntPtr*)o + 0x1c4, 4)) continue;
            ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, void>)(*(IntPtr**)o)[0x1c4 / 4])(o, text);      // ZCHAROBJ::SetText
        }
    }

    // ── its picture ─────────────────────────────────────────────────────────────────────────

    /// <summary>A kind's row of the inventory's pictures: the game's, or native/kinds.cpp's past its 92 kinds; zero = none.</summary>
    static IntPtr PictureRowOf(IntPtr items, int kind) => kind < GameKinds ? items + kind * PIC_ROW : Native.KindsPictureRow(items, kind);

    /// <summary>The Flaming Oil's row of the game's table of pictures: kind, then 5 numbers.</summary>
    static int[] FireOilPictures() => PicturesOf(FireOil) ?? [FireOil, FireOilSprite, FireOilSprite, FireOilSprite, 0, 0];

    /// <summary>A kind's row of the game's table of pictures, or null.</summary>
    static int[]? PicturesOf(int kind)
    {
        for (uint at = PICTURE_TABLE; at < PICTURE_TABLE_END; at += 24)
        {
            var r = (int*)Mem.Va(at);
            if (r[0] == kind) return [r[0], r[1], r[2], r[3], r[4], r[5]];
        }
        return null;
    }

    /// <summary>
    /// The sprite of the screen its picture is: its own, made in this level for this screen, else the Flaming Oil's. The
    /// recipe shows the Flask of Speed's, as the game's recipes show their potion's.
    /// </summary>
    static int SpriteOf(Flask f, IntPtr s)
    {
        if (f.Recipe) f = _flasks[Speed];
        return s != IntPtr.Zero && f.TexId > 0 && f.TexLevel == _level && f.TexScreen == s && f.Slot >= 0 ? f.Slot : FireOilSprite;
    }

    /// <summary>
    /// The inventory's row of pictures of its kind shows its picture. A kind the game has a row of has it made at the
    /// start: its numbers are changed. The others get theirs made by the game's own function. The scrolls on the screen
    /// are built again (they keep the pictures they were built with: the author 12-22, "the other new items display as the
    /// snowball in the inventory untill i close it and re open it": the water walk recipe's row shows the snowball's
    /// picture). On the game's thread.
    /// </summary>
    static void PictureRow(Flask f)
    {
        var s = Screen();
        var items = Pictures(s);
        if (items == IntPtr.Zero || f.Type <= 0 || !Here(f, out _)) return;
        if (*(byte*)(items + 0xe60) == 0 || *(int*)(items + 0xe64) == 0) return;      // (not made yet: the game's own rows come first)
        int sprite = SpriteOf(f, s);
        if (f.Pictured == items && f.Shown == sprite) return;
        var pics = FireOilPictures();
        pics[0] = f.Type;
        for (int c = 1; c <= 5; c++) if (pics[c] == FireOilSprite) pics[c] = sprite;
        var row = PictureRowOf(items, f.Type);
        if (row == IntPtr.Zero) return;
        if (*(byte*)(row + PIC_ON) == 0)
        {
            fixed (int* p = pics) ((delegate* unmanaged[Thiscall]<IntPtr, int, int*, void>)Mem.Va(FN_PICTURE_ROW))(items, f.Type, p);
        }
        else
        {
            for (int c = 1; c <= 5; c++) *(int*)(row + c * 4) = pics[c];
        }
        Texts(f);
        f.Pictured = items;
        f.Shown = sprite;
        Native.PagesRebuild();
        Win32.Log($"flask: the {f.Name} (item {f.Type}) shows " +
                  (sprite == FireOilSprite ? "the Flaming Oil's picture until its own is made" : $"its own picture (sprite {sprite} of the screen)"));
    }

    /// <summary>The Direct3D texture of a picture number, or zero.</summary>
    static IntPtr Texture(IntPtr s, int sprite, out int id)
    {
        id = *(int*)(s + 0xce4 + sprite * 4);
        var render = *(IntPtr*)Mem.Va(RENDER);
        if (id is <= 0 or >= 0x800 || !Real(render) || !Mem.Readable(render + 0x48, 4)) return IntPtr.Zero;
        var all = *(IntPtr*)(render + 0x48);
        if (!Real(all) || !Mem.Readable(all, 4) || *(IntPtr*)all != Mem.Va(VT_TEXTURES)) return IntPtr.Zero;
        var entry = all + 4 + id * 0x44;
        if (!Mem.Readable(entry, 0x44)) return IntPtr.Zero;
        var tex = *(IntPtr*)(entry + 0x2c);
        return Real(tex) && Mem.Readable(tex, 4) ? tex : IntPtr.Zero;
    }

    /// <summary>Its picture's pixels (blue, green, red, alpha), from the overlay. False: it has none.</summary>
    static bool Pixels(Flask f)
    {
        if (f.Pixels is not null) return true;
        if (f.NoIcon) return false;
        using var r = typeof(FlaskItems).Assembly.GetManifestResourceStream(f.Icon);
        if (r is null) { f.NoIcon = true; Win32.Log($"flask: the {f.Name}'s picture is not in the overlay: it shows the Flaming Oil's"); return false; }
        var png = new byte[r.Length];
        r.ReadExactly(png);
        var px = Png.Decode(png, out int w, out int h);
        if (px is null || w != PictureSide || h != PictureSide) { f.NoIcon = true; Win32.Log($"flask: the {f.Name}'s picture can't be read ({w}x{h})"); return false; }
        f.Pixels = px;
        return true;
    }

    /// <summary>Textures made for a picture that the game never got (another level came first): let go on the render thread.</summary>
    static readonly System.Collections.Concurrent.ConcurrentQueue<IntPtr> _unused = new();

    /// <summary>
    /// Its own picture, once a level (the game lets every texture go with the level): the texture made here, on the render
    /// thread; the sprite on the game's (<see cref="Install"/>).
    /// </summary>
    static void OwnPicture(Flask f, IntPtr s, IntPtr device, long now)
    {
        if (f.Recipe || f.NoIcon || f.Making || device == IntPtr.Zero || f.NoPictureLevel == _level) return;
        if (f.TexId > 0)
        {
            if (f.TexLevel == _level && f.TexScreen == s && Native.PictureAlive(s, f.Slot, f.TexId, f.Tex)) return;
            Win32.Log($"flask: the {f.Name}'s own picture is gone (another level or screen): it is made again");
            f.Tex = IntPtr.Zero;
            f.TexId = 0;
        }
        if (now - f.PictureMade < 1000 || !Pixels(f)) return;
        f.PictureMade = now;
        int levels = 1;
        var fire = Texture(s, FireOilSprite, out _);
        if (fire != IntPtr.Zero) levels = (int)((delegate* unmanaged[Stdcall]<IntPtr, uint>)(*(IntPtr**)fire)[13])(fire);    // GetLevelCount: as the game's
        var tex = Native.PictureTexture(device, f.Pixels!, PictureSide, levels);
        if (tex == IntPtr.Zero) { f.NoPictureLevel = _level; Win32.Log($"flask: no texture for the {f.Name}'s picture: it shows the Flaming Oil's"); return; }
        f.Making = true;
        int level = _level;
        P2Body.OnGameThread(() => Install(f, tex, s, level));
    }

    /// <summary>The texture into the game's texture manager, and a sprite of the screen for it. On the game's thread.</summary>
    static void Install(Flask f, IntPtr tex, IntPtr s, int level)
    {
        bool given = false;
        try
        {
            if (level != _level || Screen() != s || !Here(f, out _)) return;
            int sprite = Native.PictureSprite(s, tex, FireOilSprite, f.Slot, out int id);
            if (sprite < 0) { f.NoPictureLevel = level; Win32.Log($"flask: the {f.Name} shows the Flaming Oil's picture in this level (see above)"); return; }
            given = true;
            f.Slot = sprite;
            f.TexId = id;
            f.Tex = tex;
            f.TexScreen = s;
            f.TexLevel = level;
            PictureRow(f);
            if (f.Which == Speed) PictureRow(_flasks[SpeedRecipe]);
        }
        catch (Exception e) { Win32.Log("flask: " + e.Message); }
        finally
        {
            if (!given) _unused.Enqueue(tex);
            f.Making = false;
        }
    }

    // ── every frame (the device's thread) ───────────────────────────────────────────────────

    public static void Tick(IntPtr device)
    {
        while (_unused.TryDequeue(out var t)) Native.PictureRelease(t);
        if (!_on || !_flasks.Any(f => f.Stack != IntPtr.Zero || f.Carry > 0 || ForSale(f))) return;
        long now = Environment.TickCount64;
        // the player's shots too, once a Flask of Strength works (ArrowDamage is where they are made)
        if (!_arrows && Native.FlaskWorking(Strength)) { _arrows = true; ArrowDamage.ForFlasks(); }
        foreach (var f in _flasks) Tick(f, now, device);
    }

    static void Tick(Flask f, long now, IntPtr device)
    {
        if (f.Stack == IntPtr.Zero && f.Carry <= 0 && !ForSale(f)) return;
        if (Here(f, out _))
        {
            f.NoPlayerSince = f.NewPlayerSince = 0;
            f.Last = Math.Max(0, *(int*)f.Stack);
            if (!_rekey)
            {
                int k = 0;
                for (int i = 0; i < 5; i++) if (*(IntPtr*)(f.Player + P_KEYS + i * 4) == f.Stack) k |= 1 << i;
                f.Keys = k;
            }
            Tell();
            var s = Screen();
            if (s == IntPtr.Zero) return;
            OwnPicture(f, s, device, now);
            if ((f.Pictured != Pictures(s) || f.Shown != SpriteOf(f, s)) && now - f.PictureAsked > 500)
            {
                f.PictureAsked = now;
                P2Body.OnGameThread(() => { try { PictureRow(f); } catch (Exception e) { Win32.Log("flask: " + e.Message); } });
            }
            return;
        }
        if (_outDepth > 0) return;                  // (taken out this very moment, while the game saves on its own thread)
        var pl = GameApi.Player();
        if (f.Stack != IntPtr.Zero)
        {
            // another level, or the menu. What was left goes along
            if (f.NoPlayerSince == 0) f.NoPlayerSince = now;
            if ((pl == f.Player || pl == IntPtr.Zero) && now - f.NoPlayerSince < 1000) return;
            if (!ForSale(f)) f.Carry = Math.Max(f.Carry, f.Last);     // (the recipe: as the save slot has it, Shop)
            f.Stack = f.Inv = f.Item = f.Player = f.Pictured = IntPtr.Zero;
            f.Shown = -1;
            f.NoPlayerSince = now; f.NewPlayerSince = 0;
            if (f.Carry > 0) Win32.Log($"flask: the level is gone; {f.Carry} {f.Name} go along into the next one");
            return;
        }
        if (pl == IntPtr.Zero || !GameApi.WorldPos(out _, out _, out _))
        {
            f.NewPlayerSince = 0;
            if (now - f.NoPlayerSince > 180_000 && f.Carry > 0 && !f.Recipe) { f.Carry = 0; Win32.Log($"flask: no level for three minutes, the {f.Name} are gone"); }
            return;
        }
        if (f.NoRoom) return;                       // (no kind free in this level: until one is, or the next level)
        // the new level's own inventory is filled while it begins: ours after that
        if (f.NewPlayerSince == 0) { f.NewPlayerSince = now; return; }
        if (now - f.NewPlayerSince < 2500) return;
        if (ForSale(f)) { Shop(f); return; }
        int n = f.Carry;
        f.Carry = 0;
        Give(f, n);
    }
}
