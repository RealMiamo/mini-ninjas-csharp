using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MiniNinjas.Overlay.Hooking;
using MiniNinjas.Overlay.Tpf;

namespace MiniNinjas.Overlay;

/// <summary>The C++ part of the console (native/native.h), which is linked into this same dll.</summary>
internal static unsafe class Native
{
    const string Lib = "mn_native";

    /// <summary>As View in native.h: 4 rows, then one row each. All in the world.</summary>
    internal struct View
    {
        public F4 X, Y, Z, W;                       // a point of the world -> the screen
        public F4 Eye, Fog, FogColor, Ambient, Light, LightFrom;
    }

    /// <summary>As Chase in native.h: somebody a snowball is thrown at.</summary>
    internal struct Chase
    {
        public F3 Feet, Way;
        public float Up;                // how far above the feet
        public float Seen;
        public F3 Speed;
        public float Told, Turned, Due;
        public int Times;
        public readonly F3 Body => Feet with { Y = Feet.Y + Up };
    }

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern void mn_start(nint exe, delegate* unmanaged[Cdecl]<byte*, void> log);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern int mn_arrow_sound(int material, F3* at, IntPtr geom);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern float mn_throw(F3* way, F3* speed);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern int mn_chase_see(Chase* c, F3* feet, float now);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern void mn_chase_aim(Chase* c, F3* from, float now, F3* at, F3* speed);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern int mn_chase_turn(Chase* c, IntPtr ball, F3* at, float now);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern int mn_part_of(IntPtr thing, IntPtr actor);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern IntPtr mn_dizzy_function();
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern void mn_dizzy_start(IntPtr game);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern void mn_dizzy_hit(IntPtr actor, float seconds);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern float mn_dizzy_own();
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern IntPtr mn_view_function();
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern void mn_view_start(IntPtr game);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern void mn_view_snow();
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern int mn_pick_start(IntPtr player, F3* pile);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern int mn_pick_state(F3* hand);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern void mn_puff_add(F3* at, F3* normal);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern int mn_puff_count();
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern void mn_puff_clear();
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern int mn_puff_draw(IntPtr dev, View* view);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern IntPtr mn_look_make(IntPtr dev, LookIn* look, byte** why);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern int mn_look_draw(IntPtr dev, IntPtr look, IntPtr picture, LookStages* stages, IntPtr draw);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern void mn_look_free(IntPtr look);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern IntPtr mn_float_function();
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern void mn_float_start(IntPtr game);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern IntPtr mn_float_at(float* m);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern int mn_float_where(IntPtr thing, F3* at, float* scale);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern int mn_float_told(float* nearest, int* how);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern int mn_screenshot(IntPtr device, char* path);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern IntPtr mn_drink_function();
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern void mn_drink_start(IntPtr game);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern void mn_drink_forget();
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern void mn_drink_ready();
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern void mn_drink_sorts(int on);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern int mn_flask_setup();
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern IntPtr mn_flask_function(int which);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern void mn_flask_game(int which, IntPtr game);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern void mn_flask_kind(int which, int kind);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern void mn_flask_percent(int which, float percent);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern float mn_flask_strength(IntPtr player);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern int mn_flask_working(int which);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern void mn_flask_forget();
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern int mn_pages_setup();
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern IntPtr mn_pages_function(int which);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern void mn_pages_game(int which, IntPtr game);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern int mn_pages_wheel(int turned);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern int mn_pages_info(out int itemPage, out int itemPages, out int recipePage, out int recipePages);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern void mn_pages_rebuild();
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern IntPtr mn_picture_texture(IntPtr device, byte* bgra, int side, int levels);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern void mn_picture_release(IntPtr texture);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern int mn_picture_sprite(IntPtr screen, IntPtr texture, int like, int slot, out int id);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern int mn_picture_alive(IntPtr screen, int sprite, int id, IntPtr texture);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern int mn_kinds_setup();
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern IntPtr mn_kinds_function(int which);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern void mn_kinds_game(int which, IntPtr game);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern int mn_kinds_first();
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern IntPtr mn_kinds_picture_row(IntPtr converter, int kind);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern int mn_shop_setup(int price);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern IntPtr mn_shop_function(int which);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern void mn_shop_game(int which, IntPtr game);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern int mn_shop_bought();
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern void mn_shop_keep(int owned);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern int mn_shop_sold();
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern void mn_shop_forget();

    /// <summary>As LookIn in native.h: a model of ours, to be written the way a piece of the game's has its points.</summary>
    internal struct LookIn
    {
        public float* Points;                       // x y z, normal x y z, u v
        public int Count;
        public ushort* Numbers;
        public int Triangles;
        public fixed float Place[12];               // the model's space -> the piece's, 3 rows
        public byte* Elements;                      // the piece's D3DVERTEXELEMENT9 list
        public fixed uint Strides[8];
        public fixed int From[24];                  // for each stream 3 points of the piece (byte*: 32 bits, as the game is)
        public fixed float Part[3];
        public float Bright, Lift, Color;
    }

    /// <summary>As LookStages in native.h: where the shader of the draw being made reads its pictures and its tint (-1: not there).</summary>
    internal struct LookStages { public int Diffuse, Normal, NormalDetail, Specular, VsTint, PsTint; }

    static readonly object _gate = new();
    static bool _started;

    static void Start()
    {
        if (_started) return;
        lock (_gate)
        {
            if (!_started) mn_start(Mem.Base, &FromNative);
            _started = true;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void FromNative(byte* text) { try { Win32.Log(Marshal.PtrToStringAnsi((IntPtr)text) ?? ""); } catch { } }

    /// <summary>The sound of an arrow that hits <paramref name="geom"/>. On the game's thread; the functions it calls were looked at before.</summary>
    public static bool ArrowSound(int material, F3 at, IntPtr geom) { Start(); return mn_arrow_sound(material, &at, geom) != 0; }

    /// <summary>The speed that brings a ball along <paramref name="way"/> in a bomb's arc.</summary>
    public static F3 Throw(F3 way) { Start(); F3 speed; mn_throw(&way, &speed); return speed; }

    /// <summary>They stand here now. False: they were put somewhere else.</summary>
    public static bool See(ref Chase c, F3 feet, float now) { Start(); fixed (Chase* p = &c) return mn_chase_see(p, &feet, now) != 0; }
    /// <summary>The speed that brings a ball to where they will be, which is <paramref name="at"/>.</summary>
    public static F3 Aim(ref Chase c, F3 from, float now, out F3 at) { Start(); F3 speed, there; fixed (Chase* p = &c) mn_chase_aim(p, &from, now, &there, &speed); at = there; return speed; }
    /// <summary>After a step of its flight: the ball bends when they turn or stop.</summary>
    public static bool Turn(ref Chase c, IntPtr ball, F3 at, float now) { Start(); fixed (Chase* p = &c) return mn_chase_turn(p, ball, &at, now) != 0; }

    /// <summary>Is <paramref name="thing"/> a piece of them: the head, armor, what they hold?</summary>
    public static bool PartOf(IntPtr thing, IntPtr actor) { Start(); return mn_part_of(thing, actor) != 0; }

    /// <summary>From now on the dizziness from a snowball goes by the clock; the functions it calls were looked at before. False: it stays the game's.</summary>
    public static bool HookDizzy(IntPtr game) => Put(game, mn_dizzy_function(), &mn_dizzy_start);

    /// <summary>A C++ function in the place of one of the game's. ⚠ It is told the game's own before anybody can come through it.</summary>
    static bool Put(IntPtr game, IntPtr ours, delegate*<IntPtr, void> start)
    {
        Start();
        var own = Detour.Prepare(game, out var pending);
        if (own == IntPtr.Zero) return false;
        start(own);
        return Detour.Commit(pending, ours);
    }

    /// <summary>A potion is drunk from its own model (native/drink.cpp). False: it can't be here.</summary>
    public static bool HookDrink(IntPtr game) => Put(game, mn_drink_function(), &mn_drink_start);
    /// <summary>The level is gone: what drink.cpp made in it is too.</summary>
    public static void DrinkForget() => mn_drink_forget();

    /// <summary>On the game's thread, a moment into a level: the Flask of Speed's model is looked for then, not at the first sip.</summary>
    public static void DrinkReady() => mn_drink_ready();
    /// <summary>Vanilla Enhanced's potions each from their own model (else only the Flask of Speed's).</summary>
    public static void DrinkSorts(bool on) => mn_drink_sorts(on ? 1 : 0);

    /// <summary>
    /// The Flask of Strength and the Flask of Speed are drunk (native/flask.cpp). <paramref name="game"/>: the game's
    /// functions in mn_flask_function's order. False: not here (the log says why); what was hooked passes everything on.
    /// </summary>
    public static bool HookFlasks(IntPtr[] game)
    {
        Start();
        if (mn_flask_setup() == 0) return false;
        for (int i = 0; i < game.Length; i++)
        {
            var own = Detour.Prepare(game[i], out var pending);
            if (own == IntPtr.Zero) return false;
            mn_flask_game(i, own);
            if (!Detour.Commit(pending, mn_flask_function(i))) return false;
        }
        return true;
    }
    /// <summary>
    /// Item kinds past the game's 92, in every level (native/kinds.cpp). <paramref name="game"/>: the game's functions in
    /// mn_kinds_function's order. The first of ours (92), or 0: our items take the free kinds of each level (the log says why).
    /// </summary>
    public static int HookKinds(IntPtr[] game)
    {
        Start();
        if (mn_kinds_setup() == 0) return 0;
        for (int i = 0; i < game.Length; i++)
        {
            var own = Detour.Prepare(game[i], out var pending);
            if (own == IntPtr.Zero) return 0;
            mn_kinds_game(i, own);
            if (!Detour.Commit(pending, mn_kinds_function(i))) return 0;
        }
        return mn_kinds_first();
    }
    /// <summary>The row of a kind's pictures in the inventory's converter (0x28 bytes): the game's, or ours past its kinds; zero = none.</summary>
    public static IntPtr KindsPictureRow(IntPtr converter, int kind) => mn_kinds_picture_row(converter, kind);
    /// <summary>The item kind a flask is in this level (0..3 the flasks, 4 Shadow Step, 5 the Flask of Speed Recipe); 0 = none.
    /// The game's lookups of the item directory skip the rows of these kinds.</summary>
    public static void FlaskKind(int which, int kind) => mn_flask_kind(which, kind);
    /// <summary>0 Strength: this much more damage; 1 Speed: this much faster; 2 Ki: of the meter a second; 3 Iron Skin: less damage; 4 Shadow Step: meters.</summary>
    public static void FlaskPercent(int which, float percent) => mn_flask_percent(which, percent);
    /// <summary>The damage of <paramref name="player"/> is times this now (1: no Flask of Strength works). On the game's thread.</summary>
    public static float FlaskStrength(IntPtr player) => mn_flask_strength(player);
    /// <summary>Somebody's flask of that kind works now.</summary>
    public static bool FlaskWorking(int which) => mn_flask_working(which) != 0;
    /// <summary>The level is gone: the flasks' potions made in it are too.</summary>
    public static void FlaskForget() => mn_flask_forget();

    /// <summary>
    /// The item scroll and the recipe scroll get pages (native/pages.cpp). <paramref name="game"/>: the game's functions
    /// in mn_pages_function's order. False: not here (the log says why).
    /// </summary>
    public static bool HookPages(IntPtr[] game)
    {
        Start();
        if (mn_pages_setup() == 0) return false;
        for (int i = 0; i < game.Length; i++)
        {
            var own = Detour.Prepare(game[i], out var pending);
            if (own == IntPtr.Zero) return false;
            mn_pages_game(i, own);
            if (!Detour.Commit(pending, mn_pages_function(i))) return false;
        }
        return true;
    }
    /// <summary>
    /// The Tengu shop sells the Flask of Speed Recipe for <paramref name="price"/> coins, kept per save slot (native/shop.cpp).
    /// <paramref name="game"/>: GetPotionRecipe (0x627c50), GetPotionType (0x627ec0). False: not here.
    /// </summary>
    public static bool HookShop(int price, IntPtr[] game)
    {
        Start();
        if (mn_shop_setup(price) == 0) return false;
        for (int i = 0; i < game.Length; i++)
        {
            var own = Detour.Prepare(game[i], out var pending);
            if (own == IntPtr.Zero) return false;
            mn_shop_game(i, own);
            if (!Detour.Commit(pending, mn_shop_function(i))) return false;
        }
        return true;
    }
    /// <summary>1: the save slot being played has bought the recipe; 0: not; -1: no slot chosen.</summary>
    public static int ShopBought() => mn_shop_bought();
    /// <summary>The save slot being played has the recipe from now on, or not (the shop sells it again).</summary>
    public static void ShopKeep(bool owned) => mn_shop_keep(owned ? 1 : 0);
    /// <summary>How many times the recipe went into a bag since the start: a new stack to take over when it changes.</summary>
    public static int ShopSold() => mn_shop_sold();
    /// <summary>A new level.</summary>
    public static void ShopForget() => mn_shop_forget();

    /// <summary>The mouse wheel turned (DirectInput's z). True: it turned a page, the game should not see it.</summary>
    public static bool PagesWheel(int turned) => mn_pages_wheel(turned) != 0;
    /// <summary>True: a scroll is on the screen; the pages are counted from 0.</summary>
    public static bool PagesInfo(out int itemPage, out int itemPages, out int recipePage, out int recipePages)
        => mn_pages_info(out itemPage, out itemPages, out recipePage, out recipePages) != 0;
    /// <summary>An item's picture changed: the scrolls on the screen are built again (they keep the pictures they were built with).</summary>
    public static void PagesRebuild() => mn_pages_rebuild();

    /// <summary>
    /// A texture of ours for an item picture (native/picture.cpp): A8R8G8B8 (the bytes as they lie: blue, green, red, alpha),
    /// managed, <paramref name="levels"/> sizes (0 = all). On the render thread. Zero = none (the log says why).
    /// </summary>
    public static IntPtr PictureTexture(IntPtr device, byte[] bgra, int side, int levels)
    {
        if (bgra.Length < side * side * 4) return IntPtr.Zero;
        fixed (byte* p = bgra) return mn_picture_texture(device, p, side, levels);
    }
    /// <summary>A texture made by <see cref="PictureTexture"/> that the game never got. On the render thread.</summary>
    public static void PictureRelease(IntPtr texture) => mn_picture_release(texture);
    /// <summary>
    /// The texture into the game's texture manager (the game's from now on: it lets it go with the level) and a sprite of
    /// the screen for it, made as sprite <paramref name="like"/> is. On the game's thread. The sprite, or -1 (the log says why).
    /// </summary>
    public static int PictureSprite(IntPtr screen, IntPtr texture, int like, int slot, out int id) => mn_picture_sprite(screen, texture, like, slot, out id);
    /// <summary>That sprite of the screen still shows that texture.</summary>
    public static bool PictureAlive(IntPtr screen, int sprite, int id, IntPtr texture) => mn_picture_alive(screen, sprite, id, texture) != 0;

    /// <summary>Where the game floats a thing just picked up is kept (native/float.cpp). False: it can't be here.</summary>
    public static bool HookFloat(IntPtr game) => Put(game, mn_float_function(), &mn_float_start);
    /// <summary>A draw placed by these 12 numbers: the thing the game floats just there, or 0. (For every draw: no Start.)</summary>
    public static IntPtr FloatAt(float* m) => mn_float_at(m);
    /// <summary>Where the game put <paramref name="thing"/> last; how long ago (ms), -1: not lately.</summary>
    public static int FloatWhere(IntPtr thing, out F3 at) => FloatWhere(thing, out at, out _);
    /// <summary>The back buffer now, written to <paramref name="path"/> (.png) on a thread of its own: 0, or below 0 when it could not be read.</summary>
    public static int Screenshot(IntPtr device, string path) { fixed (char* p = path) return mn_screenshot(device, p); }
    public static int FloatWhere(IntPtr thing, out F3 at, out float scale) { F3 a; float s = 0; int age = mn_float_where(thing, &a, &s); at = a; scale = s; return age; }
    /// <summary>
    /// Draws found floating since the last ask; <paramref name="nearest"/>: the nearest of any to where a thing floated (cm);
    /// <paramref name="how"/>: just where it was put / turned and grown the same / grown the same.
    /// </summary>
    public static int FloatTold(out float nearest, out (int Put, int Turned, int Grown) how)
    {
        float n; int* h = stackalloc int[3];
        int hits = mn_float_told(&n, h);
        nearest = n; how = (h[0], h[1], h[2]);
        return hits;
    }

    /// <summary>The camera does not go closer while a snowball is aimed. False: it does, as with the bow.</summary>
    public static bool HookView(IntPtr game) => Put(game, mn_view_function(), &mn_view_start);
    /// <summary>In this frame a snowball is aimed.</summary>
    public static void SnowAimed() { Start(); mn_view_snow(); }

    /// <summary>A snowball hits them now: dizzy for so long. Below 0: as long as the game does it.</summary>
    public static void DizzyHit(IntPtr actor, float seconds) { Start(); mn_dizzy_hit(actor, seconds); }
    /// <summary>The seconds the game does it; below 0: nobody was seen dizzy yet.</summary>
    public static float DizzyOwn { get { Start(); return mn_dizzy_own(); } }

    /// <summary>The ninja reaches down to a pile. 1: they do; 0: not now; -1: they still do. On the game's thread; the functions it calls were looked at before.</summary>
    public static int Reach(IntPtr player, F3 pile) { Start(); return mn_pick_start(player, &pile); }
    /// <summary>How far they are: 0 nothing (or broken off before they had it), 1 reaching down, 2 a ball is in the hand, 3 over.</summary>
    public static int Reached(out F3 hand) { F3 h; int at = mn_pick_state(&h); hand = h; return at; }

    /// <summary>A puff of snow in the world.</summary>
    public static void Puff(F3 at, F3 normal) { Start(); mn_puff_add(&at, &normal); }
    public static int Puffs { get { Start(); return mn_puff_count(); } }
    public static void ClearPuffs() { Start(); mn_puff_clear(); }
    public static int DrawPuffs(IntPtr dev, in View view) { Start(); fixed (View* v = &view) return mn_puff_draw(dev, v); }

    /// <summary>A model of ours written the way the game's piece writes its points; 0 = it can't be, <paramref name="why"/> says why.</summary>
    public static IntPtr LookMake(IntPtr dev, LookIn* look, out string why)
    {
        Start();
        byte* w = null;
        var made = mn_look_make(dev, look, &w);
        why = w == null ? "" : Marshal.PtrToStringAnsi((IntPtr)w) ?? "";
        return made;
    }
    /// <summary>Drawn in the middle of a draw of the game's, with its shaders; <paramref name="draw"/> = the device's own DrawIndexedPrimitive.</summary>
    public static bool LookDraw(IntPtr dev, IntPtr look, IntPtr picture, LookStages* stages, IntPtr draw) => mn_look_draw(dev, look, picture, stages, draw) != 0;
    public static void LookFree(IntPtr look) { if (look != IntPtr.Zero) mn_look_free(look); }
}
