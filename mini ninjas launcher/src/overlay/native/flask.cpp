// The Flask of Strength and the Flask of Speed (the author 2026-12-22: "1 called flask of strengt that gives you 10% more
// dammage on all weapons ... then flask of speed that makes you run and attack 10% faster"; "i want the flaming oil
// outline effect too display when i use them. strenght has too bed red instead of yellow and speed has too be blue"),
// then the Flask of Ki, the Flask of Iron Skin and Shadow Step (the author 12-22: "add shadow step. add flask of ki. add flask
// of iron skin"). Each one of the launcher's built-in mods (MN_FLASK_STRENGTH, MN_FLASK_SPEED, MN_FLASK_KI,
// MN_FLASK_IRON, MN_SHADOW_STEP). The items themselves (their kind, stack, name and picture) are the C# side's
// (Console/FlaskItems.cs); here is what happens when one is used.
//
// DRINKING. The game's "use an item" (0x5dbad0, thiscall (player, stack)) decides by the stack's kind. A stack of ours is
// told it is Flaming Oil (0x5b) for that one call, and the player's Flaming Oil potion (+0x10aa0) is ours for it: the
// game then plays its own drink, takes one from the stack, and at the end of the drink calls slot 3 of the potion it was
// given. Our potion IS a Flaming Oil potion (made by the game's own maker, 0x5c07a0) with a vtable of ours: the game's
// slots, but 3 (it starts), 4 (it is over) and 5 (every frame) go through here first.
//
// FROM THE BAG the game uses an item another way (0x5db870, thiscall (player, stack), from the inventory's 0x64b080),
// after asking whether the player may (0x5cfc20, thiscall (player, stack) -> bool: no for every kind it does not know).
// Ours may, and the bag's use is told the same as the quick key's.
//
// 20 SECONDS, as the game's Flaming Oil: its own start (0x5c07e0) and step (0x5c3010) keep the time.
//
// THE FLAMES. The Flaming Oil's step puts flames along the weapon (0x5c1dc0: "Flame_Fire_Yellow_Soft", colour 0x7f7f7f,
// both written into the code as numbers). For the one call of the step of a flask of ours, the two numbers are others:
// Strength's flames are the yellow ones made red (green taken out: 0x7f107f is red whichever way round the game reads
// it), Speed's are the game's blue ones ("Flame_Fire_Blue_Soft", in every level).
//
// STRENGTH. The three functions that make the player's blows (0x5d5100, 0x5d5770, 0x5d5950) end with the game's own
// Strength (x2) and the difficulty. Afterwards, while the flask works, the damage (+0x10) is made more by the percent.
// The player's shots are made more on the C# side (ArrowDamage), which asks mn_flask_strength.
//
// SPEED, three places, each only while the flask works for that ninja, each more by the percent:
//  * ANIMATIONS: slot 160 of the player's class (0x79038c -> 0x528370) advances every clip by dt (clip time += dt x
//    its rate). Ours makes dt more, so they swing, shoot and draw the bow faster.
//  * RUNNING is not moved by that (the author 12-22: "make flaskfospeed increase run speed too"). The run is the movement
//    object's (ZFFPlayerMovementBaseMove, class 0x7946ec, its +0x38 = the player): its Move (slot 17, 0x606200)
//    gets the step as speed x DeltaTime, and DeltaTime (0x533fd0) is the movement's own +0x48 when that is not 0,
//    else the frame's seconds. MovementControl (0x539bc0) sets +0x48 just before Move (OverrideFrameTime 0x533fb0)
//    and clears it after; ours, inside Move, makes it more for that one call and puts back what was there. The run
//    animation follows the distance (CalcMovementAnimPrc), so the legs keep up.
//  * AIMING IN ("for shun he needs too use aim in faster too"): the aim pose blends in by +0x2c4 (m_fAimBlendIn,
//    0 -> 1) in UpdateAimTarget (slot 254, 0x52e510), which steps it with the frame's real seconds, not slot 160's
//    dt. Ours makes that one frame's change more (kept in 0..1); the game says "aimed in" when it reaches 1.
//  * HOLDING TO AIM (the author: "to get the aim you hold m1 whitch is the same as attack ... the hold in time needed needs
//    too be reducted"; "shuns aim down still isnt faster"): M1 is HoldFire = hold(ms,left), down with no wait, and
//    sets m_bHoldFire (+0x10aec) at once (0x5d41f0). While it is up, its start (+0x10ae8, the game's ms / 1024) is
//    kept at now. Shun aims (0x5cff10 makes his ZNinjaPlayerActionFireSniperWeapon) once it has been held 0.8 of
//    those (0x5c7ef0 against 0x770690, a number the game shares) = 0.82 s. Ours, in slot 160, makes that start older
//    by the frame's time x (k - 1) while it is held, so it takes 0.82/k s, with no least (the author: "dont have a cap on
//    shuns aim"): at a big boost a click is his aim.
//  * KUNOICHI'S POWER ("kunoichis power needs speed up animation and movement speed"; "the spun up time isnt faster";
//    "doesent seem like her power lasts longer after its spun up"; "still moves slow when her power has spun up"):
//    ZNinjaActionPowerAttackSpear (class 0x790d4c, +0xc = the player), Update = slot 4 (0x5e5930). While Q is held
//    (+0x10af1) and she has not started (+0x20), one more spin (+0x44, at most +0x48 = 14) is won each time the
//    game's ms clock (sys+0x28) is a spin-up's length past +0x18 (the game's ms / 1024); let go, she spins once per
//    attack clip's length per spin won. Ours: the spin-up's start is made older by the clock's step x (k - 1), so it
//    winds k times as fast to the game's 14 (the author 15:5x: "when she winds up her power it still takes the normal time":
//    the most spins made 14 x k had made a full wind-up as long as before), and when she starts to spin, the spins
//    she won are made k times as many, so it lasts k times as long ("keep the spin as long": each spin's time is
//    the game's). She is moved two ways. On the ground, by its own dash: the player's
//    controller speed (+0x10adc, read by 0x5c7940) x the frame's seconds; for that one call ours makes the controller
//    speed more. In the air (her power goes on in the jump, the fall and the balance, movements 7, 0x17, 0x1a), by
//    that movement's Move (slot 17 of 0x7933fc, 0x793f4c, 0x7942ac): while her power runs, ours makes the frame's
//    seconds (sys+0x50) and the movement's own time (+0x48) more for that one call. The log says, once a second,
//    how fast she really goes and how.
// The game's own functions are left as they are: only the slots of those classes point at ours.
//
// KI: while the flask works, the player's Ki (m_fKi +0x109c8, at most m_fMaxKi +0x109cc) fills by the percent of the
// whole meter every second, in the potions' step. Its flames are the yellow ones made green.
//
// IRON SKIN: the player's hitpoints (ZHitpoints, player +0x10d70, m_bIsPlayer +0x20) lose their damage through
// AdjustHitpoints (0x60c3c0, thiscall (hitpoints, float change), ret 4: a blow is a change below 0). While the flask
// works for that ninja, the change is made smaller by the percent (100 = no damage). Its flames are orange.
//
// SHADOW STEP is no potion: used, the ninja is a few meters further at once. Which way: where the stick moves her
// (m_vControllerSpeed +0x10adc); standing still, where she aims (m_AimDirWorld +0x2fc); else her body's turn. A line
// test of the game's (0x4caab0, thiscall (the collision world *0x9c482c, result, from, way, 3 flags), ret 0x18; result
// +0 the part of the way, +4 where it hit) at chest height stops her before a wall; one downwards finds the ground
// there (as the game's 0x5f9b00 does, flag 1, 2 above what it hit); no ground, a shorter step is tried. Then the game's
// own BeamToPosition (0x5c5250) with her own turn, and one is taken from the stack (RemoveItem 0x60ac60). From the bag
// it waits until the bag is closed (the player's next potions' step).
//
// THE ITEM DIRECTORY (ZNinjaItemDirectory, game data +0x156c: its size, 92, then a row of 0xac bytes for each kind). An
// item of ours is a kind no item of the level has, its row a copy of a potion's: the same template. The game finds what
// a thing is by its template, going through the rows from 0 and taking the first of it: its kind (0x61cd50 by the thing,
// 0x61cdb0 by the template), its use (0x61ce50) and its name (0x61cf30). Ours skip the rows of our kinds, so a potion of
// the game picked up is that potion whatever kind ours is (before, a flask had to be a kind after its potion's).
//
// OUR RECIPE (the Flask of Speed Recipe: the author 12-22 "i also want too be able too craft flask of speed by using blue petral
// and a horse tail"; then "the postion mix says its full so i cant mix the flask of speed recepie even when i have under
// 99 and 0"). A recipe's stack has a thing of its POTION's template (the Major Healing Recipe's is the Major Healing's):
// on that template its PotionRecipe part (+0x30 the recipe's own kind, +0x34.. three of kind and count, +0x4c the price)
// and its InventoryBinding part (+0x30 m_eItemType: the potion). Ours is a copy of a game recipe, so the template is
// SHARED with that recipe and that potion: nothing on it is changed (12-22 it was: the Major Healing Recipe asked for a
// Blue Petal and a Horsetail too, and ours made a Major Healing, "full" at 99 of those). Instead:
//  * what goes in: 0x647f80 (stdcall (entry, int[7]), ret 8: the entry of the recipe scroll +0 the stack, +0x10 0x10 = a
//    recipe) copies the three pairs and the price; for ours the pairs are a Blue Petal and a Horsetail. It is all the
//    game asks: the mix (0x64b080), "is there enough" (0x6480d0) and what the scroll shows (0x650ac0).
//  * what comes out: the mix (0x64b080, fastcall (inventory screen), its chosen entry at +0x1150) adds one of the kind
//    the InventoryBinding says (0x60a610, thiscall (inventory, kind, 1); less than 1 = "PotionMixInventoryFull"). For
//    that one call of ours, the binding says the Flask of Speed of this level; then what it said again.
#include "native.h"
#include <math.h>
#include <string.h>

namespace
{
    constexpr uint32_t NEW = 0x4414f0;                  // cdecl (bytes): the game's new
    constexpr uint32_t OIL_MAKE = 0x5c07a0;             // thiscall (potion, player): a Flaming Oil potion
    constexpr uint32_t OIL_VT = 0x78e35c;               // its class, 16 slots
    constexpr uint32_t OIL_ON = 0x5c07e0, OIL_OFF = 0x5c0840, OIL_STEP = 0x5c3010;     // its slots 3, 4 and 5
    constexpr int SLOTS = 16, S_ON = 3, S_OFF = 4, S_STEP = 5;
    constexpr int OIL_SIZE = 0x5c, O_ON = 4;
    constexpr uint32_t FLAME_NAME = 0x5c1dc6, FLAME_TINT = 0x5c1eff, YELLOW = 0x78e5cc, GREY = 0x7f7f7f;
    constexpr uint32_t ANIMATE = 0x528370, PLAYER_VT = 0x79038c;
    constexpr int ANIMATE_SLOT = 160;
    constexpr uint32_t AIM = 0x52e510;                  // UpdateAimTarget, thiscall (player)
    constexpr int AIM_SLOT = 254, P_AIM_BLEND = 0x2c4;  // m_fAimBlendIn, 0..1
    constexpr uint32_t MOVE = 0x606200, MOVE_VT = 0x7946ec;     // ZFFPlayerMovementBaseMove::Move, thiscall (5), ret 0x14
    constexpr int MOVE_SLOT = 17, M_PLAYER = 0x38, M_TIME = 0x48;
    constexpr int P_FIRE_HELD = 0x10aec, P_FIRE_SINCE = 0x10ae8;    // m_bHoldFire; since when (the game's ms / 1024)
    constexpr float AIM_HOLD = 0.8f;                    // held this long, Shun aims (0x770690)
    constexpr float GAME_SECOND = 1000.f / 1024.f;      // the game's "seconds" are its ms / 1024
    constexpr uint32_t SPEAR = 0x5e5930, SPEAR_VT = 0x790d4c;   // Kunoichi's power: Update, thiscall (action) -> bool
    constexpr int SPEAR_SLOT = 4, A_PLAYER = 0xc, A_WIND_FROM = 0x18, A_STARTED = 0x20, A_SPINS = 0x44, A_MOST = 0x48;
    constexpr int MOST_SPINS = 10000;                   // ours never make more spins than this
    constexpr int P_STICK = 0x10adc, P_POWER_HELD = 0x10af1, P_MOVEMENT = 0x106ec, MV_TYPE = 0x40, P_GROUND = 0x5c8;
    constexpr uint32_t JUMP = 0x602040, JUMP_VT = 0x7933fc;     // the air: Move (slot 17) of the jump, the fall, the balance
    constexpr uint32_t FALL = 0x6084e0, FALL_VT = 0x793f4c;
    constexpr uint32_t BALANCE = 0x607f20, BALANCE_VT = 0x7942ac;
    constexpr uint32_t WHERE = 0x4f94d0;                // thiscall (actor, float[9] turn, float[3] place)
    constexpr DWORD SPIN_GONE = 250;                    // ms without her power's Update: it is over
    constexpr uint32_t SYS = 0x863810;
    constexpr int SYS_CLOCK = 0x28;                     // the game's ms (her power's clock)
    constexpr int SYS_DT = 0x50;                        // the frame's seconds
    constexpr int P_OIL = 0x10aa0, P_KEYS = 0x10860, KEYS = 5;
    constexpr int S_TYPE = 8, OIL_KIND = 0x5b;
    constexpr int HIT_DAMAGE = 0x10;
    constexpr int P_KI = 0x109c8, P_MOST_KI = 0x109cc;          // m_fKi, m_fMaxKi
    constexpr int P_HP = 0x10d70, HP_SIZE = 0x24, HP_IS_PLAYER = 0x20;
    constexpr int P_AIM_DIR = 0x2fc, P_INVENTORY = 0x10f8c;
    constexpr uint32_t BEAM = 0x5c5250;                 // ZFFPlayer::BeamToPosition, thiscall (player, float[9] turn, float[3] place), ret 8
    constexpr uint32_t LINE = 0x4caab0, COLLISION = 0x9c482c;   // the line test, on the collision world
    constexpr uint32_t REMOVE = 0x60ac60;               // ZFF2Inventory::RemoveItem, thiscall (inventory, stack, how many)
    constexpr float CHEST = 90.f, KEEP = 60.f, LEAST = 100.f, ABOVE = 150.f, BELOW = 300.f, LIFT = 2.f;  // Shadow Step, in units (1 = a cm)
    constexpr DWORD STEP_WAITS = 60000;                 // a step asked for in the bag, at most this long ago
    constexpr int D_ROW = 0xac, D_KIND = 4, D_USE = 8, D_TEMPLATE = 0x18, D_NAME = 0x1c;   // the item directory's rows
    constexpr int T_TEMPLATE = 0x1a8;                   // a thing's class: its template, thiscall (thing)
    constexpr uint32_t NO_NAME = 0x796624;              // "NoItemName"
    constexpr uint32_t THING_TEMPLATE = 0x60a200;       // a stack's thing's template, thiscall (stack)
    constexpr uint32_t PART_OF = 0x4f9b50, BINDING = 0x7ac9e4;  // a template's part of a class, thiscall (template, the class's name); "InventoryBinding"
    constexpr int B_KIND = 0x30;                        // ZInventoryBinding::m_eItemType
    constexpr int V_CHOSEN = 0x1150, E_WHAT = 0x10, RECIPE_ENTRY = 0x10;   // the inventory screen's chosen entry: +0 its stack, +0x10 what
    constexpr int BLUE_PETAL = 49, HORSETAIL = 56;      // eNinjaFlowerBluePetal, eNinjaHerbWaterFlute

    enum { STRENGTH, SPEED, KI, IRON, FLASKS };
    // our detours, as mn_flask_function numbers them
    enum { F_USE, F_POTIONS, F_HIT_A, F_HIT_B, F_HIT_C, F_USE_BAG, F_CAN_USE, F_HURT,
           F_KIND_OF_THING, F_KIND_OF_TEMPLATE, F_USE_OF_THING, F_NAME_OF_TEMPLATE, F_INGREDIENTS, F_MIX, FUNCTIONS };

    struct Flask
    {
        const char* name;
        const char* flame;          // the flames along the weapon; null = the game's
        uint32_t tint;
        volatile LONG kind;         // the item kind it is in this level; 0 = none
        volatile float percent;
    };
    // (the tints are the same read either way round: the yellow flames, red with no green, green with no red, orange)
    Flask g_flask[FLASKS] = {
        { "Flask of Strength", nullptr, 0x7f107f, 0, 10.f },
        { "Flask of Speed", "Flame_Fire_Blue_Soft", GREY, 0, 10.f },
        { "Flask of Ki", nullptr, 0x107f10, 0, 10.f },          // the percent of the Ki meter it fills a second
        { "Flask of Iron Skin", nullptr, 0x7f407f, 0, 50.f },   // the percent less damage
    };
    const char* const g_what[FLASKS] = { "damage", "speed", "Ki a second", "less damage" };
    volatile LONG g_stepKind;       // Shadow Step's item kind in this level; 0 = none
    volatile LONG g_recipeKind;     // the Flask of Speed Recipe's; 0 = none
    volatile float g_stepMeters = 6.f;

    struct Ninja { char* player; char* potion[FLASKS]; };
    constexpr int NINJAS = 8;
    Ninja g_ninjas[NINJAS];         // only on the game's thread
    int g_next;
    volatile LONG g_forget;
    bool g_ready;
    uintptr_t g_vt[FLASKS][SLOTS];  // the Flaming Oil's, with ours in 3, 4 and 5
    uint32_t g_yellow;              // the name the game's code has, as it is loaded

    void* g_game[FUNCTIONS];
    using Animate = uint32_t(__fastcall*)(char*, void*, float);
    Animate g_animate;
    using Aim = uint32_t(__fastcall*)(char*, void*);
    Aim g_aim;
    using Move = void(__fastcall*)(char*, void*, void*, void*, void*, void*, void*);
    Move g_move, g_jump, g_fall, g_balance;
    using Spear = uint32_t(__fastcall*)(char*, void*);
    Spear g_spear;

    void Fresh()
    {
        if (g_forget && InterlockedExchange(&g_forget, 0)) { memset(g_ninjas, 0, sizeof g_ninjas); g_next = 0; }
    }

    int Which(const char* potion)
    {
        const uintptr_t* vt = *reinterpret_cast<uintptr_t* const*>(potion);
        for (int f = 0; f < FLASKS; f++)
            if (vt == g_vt[f]) return f;
        return -1;
    }

    // The potion of that flask that is working for the player now, or null
    char* Working(const char* player, int f)
    {
        for (const Ninja& n : g_ninjas)
            if (n.player == player)
            {
                char* p = n.potion[f];
                return p && Which(p) == f && p[O_ON] ? p : nullptr;
            }
        return nullptr;
    }

    float More(const char* player, int f)
    {
        if (!g_ready || !player) return 1.f;
        Fresh();
        if (!Working(player, f)) return 1.f;
        const float k = 1.f + g_flask[f].percent / 100.f;
        return k > 0.05f ? k : 0.05f;
    }

    Ninja& For(char* player)
    {
        for (Ninja& n : g_ninjas)
            if (n.player == player) return n;
        Ninja& n = g_ninjas[g_next];
        g_next = (g_next + 1) % NINJAS;
        n = Ninja{};
        n.player = player;
        return n;
    }

    // The player's potion of that flask: made the first time, the way the game makes its own
    char* Potion(char* player, int f)
    {
        Ninja& n = For(player);
        char*& p = n.potion[f];
        if (p && Readable(p, OIL_SIZE) && Which(p) == f) return p;
        p = static_cast<char*>(reinterpret_cast<void*(__cdecl*)(size_t)>(Va(NEW))(OIL_SIZE));
        if (!p) return nullptr;
        reinterpret_cast<void*(__thiscall*)(char*, char*)>(Va(OIL_MAKE))(p, player);
        *reinterpret_cast<uintptr_t**>(p) = g_vt[f];
        Log("flask: the %s potion made for the ninja at %p", g_flask[f].name, player);
        return p;
    }

    int FlaskOf(int kind)
    {
        if (kind <= 0) return -1;
        for (int f = 0; f < FLASKS; f++)
            if (g_flask[f].kind == kind) return f;
        return -1;
    }

    // One of our items' kinds in this level
    bool Ours(int kind)
    {
        return kind > 0 && (kind == g_stepKind || kind == g_recipeKind || FlaskOf(kind) >= 0);
    }

    bool AnyOurs()
    {
        if (g_stepKind || g_recipeKind) return true;
        for (const Flask& f : g_flask)
            if (f.kind) return true;
        return false;
    }

    // A number written in the game's code
    void Put(uint32_t at, uint32_t value)
    {
        uint32_t* p = static_cast<uint32_t*>(Va(at));
        if (*p == value) return;
        DWORD old;
        if (!VirtualProtect(p, 4, PAGE_EXECUTE_READWRITE, &old)) return;
        *p = value;
        VirtualProtect(p, 4, old, &old);
        FlushInstructionCache(GetCurrentProcess(), p, 4);
    }

    // ── the potion's slots ──────────────────────────────────────────────────────────────────

    void __fastcall Off(char* potion)
    {
        const bool was = potion[O_ON] != 0;
        reinterpret_cast<void(__thiscall*)(char*)>(Va(OIL_OFF))(potion);
        const int f = Which(potion);
        if (was && f >= 0) Log("flask: the %s is over", g_flask[f].name);
    }

    void __fastcall On(char* potion)
    {
        if (potion[O_ON]) Off(potion);      // drunk again while it works: from the start (its flames would be lost)
        reinterpret_cast<void(__thiscall*)(char*)>(Va(OIL_ON))(potion);
        const int f = Which(potion);
        if (f >= 0) Log("flask: the %s works now (%s %.0f%%)", g_flask[f].name, g_what[f], g_flask[f].percent);
    }

    void __fastcall Step(char* potion)
    {
        const int f = Which(potion);
        if (f < 0) return;
        const Flask& k = g_flask[f];
        if (k.flame) Put(FLAME_NAME, reinterpret_cast<uint32_t>(k.flame));
        Put(FLAME_TINT, k.tint);
        reinterpret_cast<void(__thiscall*)(char*)>(Va(OIL_STEP))(potion);     // (may call Off: the time is up)
        Put(FLAME_NAME, g_yellow);
        Put(FLAME_TINT, GREY);
    }

    // ── Shadow Step ─────────────────────────────────────────────────────────────────────────

    float FrameSeconds();

    int KindOf(const char* stack) { return stack && Readable(stack, S_TYPE + 4) ? *reinterpret_cast<const int*>(stack + S_TYPE) : 0; }
    bool IsStep(const char* stack) { const int k = KindOf(stack); return k > 0 && k == g_stepKind; }

    // The game's line test: true = it hit, and where
    bool Line(const float from[3], const float way[3], float hit[3], int flag)
    {
        void* const world = *static_cast<void* const*>(Va(COLLISION));
        if (!world || !Readable(world, 0x40)) return false;
        float r[32] = {};
        r[0] = 1.f;
        using Fn = uint32_t(__thiscall*)(void*, float*, const float*, const float*, int, int, int);
        if (!(reinterpret_cast<Fn>(Va(LINE))(world, r, from, way, flag, 0, 0) & 0xff)) return false;
        memcpy(hit, r + 1, 3 * sizeof(float));
        return true;
    }

    // Flat and one long; how long it was
    float Flat(float v[3])
    {
        v[1] = 0.f;
        const float l = sqrtf(v[0] * v[0] + v[2] * v[2]);
        if (l > 1e-4f) { v[0] /= l; v[2] /= l; }
        return l;
    }

    // A turn the game takes: rows one long and square to each other (as Console/Position.cs checks)
    bool Upright(const float m[9])
    {
        for (int i = 0; i < 3; i++)
        {
            const float* a = m + i * 3;
            const float l = a[0] * a[0] + a[1] * a[1] + a[2] * a[2];
            if (!(l > 0.9f && l < 1.1f)) return false;
            for (int j = i + 1; j < 3; j++)
            {
                const float* b = m + j * 3;
                if (fabsf(a[0] * b[0] + a[1] * b[1] + a[2] * b[2]) > 0.1f) return false;
            }
        }
        return true;
    }

    // None left: off the quick keys too
    void Used(char* player, char* stack)
    {
        char* const inv = *reinterpret_cast<char**>(player + P_INVENTORY);
        if (inv && Readable(inv, 0x40) && *reinterpret_cast<int*>(stack) > 0)
            reinterpret_cast<uint32_t(__thiscall*)(char*, char*, int)>(Va(REMOVE))(inv, stack, 1);
        if (*reinterpret_cast<int*>(stack) > 0) return;
        char** const keys = reinterpret_cast<char**>(player + P_KEYS);
        for (int i = 0; i < KEYS; i++)
            if (keys[i] == stack) keys[i] = nullptr;
    }

    bool Blink(char* player, char* stack)
    {
        if (*reinterpret_cast<int*>(stack) <= 0) return false;
        float turn[9], at[3];
        reinterpret_cast<void(__thiscall*)(char*, float*, float*)>(Va(WHERE))(player, turn, at);
        if (!(fabsf(at[0]) < 1e7f && fabsf(at[1]) < 1e7f && fabsf(at[2]) < 1e7f)) return false;
        float way[3];
        const char* how = "moving";
        memcpy(way, player + P_STICK, sizeof way);
        if (!(Flat(way) > 0.05f))
        {
            how = "aiming";
            memcpy(way, player + P_AIM_DIR, sizeof way);
            if (!(Flat(way) > 0.3f))
            {
                how = "facing";
                way[0] = turn[0]; way[1] = 0.f; way[2] = turn[2];
                if (!(Flat(way) > 0.5f)) { Log("flask: Shadow Step: no way to go"); return false; }
            }
        }
        const float longest = g_stepMeters * 100.f;     // ('far' is a word of windows.h)
        const float from[3] = { at[0], at[1] + CHEST, at[2] };
        const float ray[3] = { way[0] * longest, 0.f, way[2] * longest };
        float hit[3], reach = longest, wall = -1.f;
        if (Line(from, ray, hit, 0))
        {
            const float dx = hit[0] - from[0], dz = hit[2] - from[2];
            wall = sqrtf(dx * dx + dz * dz);
            reach = wall - KEEP;
        }
        float place[3] = {};
        bool ground = false;
        for (int t = 0; t < 5 && reach >= LEAST && !ground; t++)
        {
            const float top[3] = { at[0] + way[0] * reach, at[1] + ABOVE, at[2] + way[2] * reach };
            const float down[3] = { 0.f, -(ABOVE + BELOW), 0.f };
            if (Line(top, down, hit, 1)) { place[0] = top[0]; place[1] = hit[1] + LIFT; place[2] = top[2]; ground = true; }
            else reach *= 0.75f;
        }
        Log("flask: Shadow Step (%s, way %.2f %.2f; turn %.2f %.2f %.2f / %.2f %.2f %.2f / %.2f %.2f %.2f): wall %.0f, %s %.0f of %.0f",
            how, way[0], way[2], turn[0], turn[1], turn[2], turn[3], turn[4], turn[5], turn[6], turn[7], turn[8], wall,
            ground ? "goes" : "no ground for", reach, longest);
        if (!ground) return false;
        if (!Upright(turn))
        {
            const float none[9] = { 0, 0, 1, 0, 1, 0, 1, 0, 0 };       // no turn, as the game writes it
            memcpy(turn, none, sizeof turn);
        }
        reinterpret_cast<void(__thiscall*)(char*, float*, float*)>(Va(BEAM))(player, turn, place);
        Used(player, stack);
        Log("flask: Shadow Step from %.0f %.0f %.0f to %.0f %.0f %.0f, %d left", at[0], at[1], at[2], place[0], place[1], place[2], *reinterpret_cast<int*>(stack));
        return true;
    }

    // Still one of the player's stacks
    bool InBag(char* player, const char* stack)
    {
        char* const inv = *reinterpret_cast<char**>(player + P_INVENTORY);
        if (!inv || !Readable(inv, 0x34 + 150 * 4)) return false;
        const int n = *reinterpret_cast<int*>(inv + 0x30);
        for (int i = 0; i < n && i < 150; i++)
            if (reinterpret_cast<char**>(inv + 0x34)[i] == stack) return true;
        return false;
    }

    // asked for in the bag: done at the player's next potions' step, once the bag is closed
    char* g_stepPlayer;
    char* g_stepStack;
    DWORD g_stepAt;

    // ── the game's functions ────────────────────────────────────────────────────────────────

    // One of ours drunk as the game's Flaming Oil, through the game's own use (the quick key's or the bag's)
    template <typename Call>
    int Drink(char* player, char* stack, int f, Call game)
    {
        char* const potion = Potion(player, f);
        if (!potion) return 0;

        char** const keys = reinterpret_cast<char**>(player + P_KEYS);
        char* had[KEYS];
        memcpy(had, keys, sizeof had);
        int* const type = reinterpret_cast<int*>(stack + S_TYPE);
        char** const oil = reinterpret_cast<char**>(player + P_OIL);
        char* const ownOil = *oil;
        const int kind = *type;
        *type = OIL_KIND;
        *oil = potion;
        const int r = game();
        *oil = ownOil;
        *type = kind;
        // When a stack runs out, the game puts its quick key on another stack of the same kind -- Flaming Oil, as it
        // was told. The key stays ours, or is empty when none are left.
        const bool left = *reinterpret_cast<int*>(stack) > 0;
        for (int i = 0; i < KEYS; i++)
        {
            if (had[i] == stack) keys[i] = left ? stack : nullptr;
            else if (keys[i] == stack) keys[i] = had[i];
        }
        return r;
    }

    // the quick key's use, thiscall (player, stack)
    int __fastcall Use(char* player, void* edx, char* stack)
    {
        using Fn = int(__fastcall*)(char*, void*, char*);
        const Fn game = reinterpret_cast<Fn>(g_game[F_USE]);
        if (!g_ready || !stack || !player) return game(player, edx, stack);
        Fresh();
        if (IsStep(stack)) return Blink(player, stack) ? 1 : 0;
        const int f = FlaskOf(KindOf(stack));
        if (f < 0) return game(player, edx, stack);
        return Drink(player, stack, f, [&] { return game(player, edx, stack); });
    }

    // the bag's use, thiscall (player, stack)
    void __fastcall UseBag(char* player, void* edx, char* stack)
    {
        using Fn = void(__fastcall*)(char*, void*, char*);
        const Fn game = reinterpret_cast<Fn>(g_game[F_USE_BAG]);
        if (!g_ready || !stack || !player) { game(player, edx, stack); return; }
        Fresh();
        if (IsStep(stack))
        {
            g_stepPlayer = player;
            g_stepStack = stack;
            g_stepAt = GetTickCount();
            Log("flask: Shadow Step from the bag: once it is closed");
            return;
        }
        const int f = FlaskOf(KindOf(stack));
        if (f < 0) { game(player, edx, stack); return; }
        Drink(player, stack, f, [&] { game(player, edx, stack); return 1; });
    }

    // may the player use it now (the bag asks), thiscall (player, stack) -> bool
    uint32_t __fastcall CanUse(char* player, void* edx, char* stack)
    {
        using Fn = uint32_t(__fastcall*)(char*, void*, char*);
        if (g_ready && stack)
        {
            const int k = KindOf(stack);
            if (k > 0 && (k == g_stepKind || FlaskOf(k) >= 0)) return 1;
        }
        return reinterpret_cast<Fn>(g_game[F_CAN_USE])(player, edx, stack);
    }

    // the Flask of Ki: the meter fills while it works
    bool g_saidKi;
    void Ki(char* player)
    {
        float* const ki = reinterpret_cast<float*>(player + P_KI);
        const float most = *reinterpret_cast<const float*>(player + P_MOST_KI), s = FrameSeconds();
        if (!(most > 0.f && most < 1e6f) || !(s > 0.f && s < 1.f) || !(*ki < most)) return;
        float now = *ki + most * g_flask[KI].percent / 100.f * s;
        *ki = now < 0.f ? 0.f : now > most ? most : now;
        if (!g_saidKi) { g_saidKi = true; Log("flask: the Flask of Ki fills the Ki meter (%.0f of %.0f), %.0f%% a second", *ki, most, g_flask[KI].percent); }
    }

    void __fastcall Potions(char* player)
    {
        reinterpret_cast<void(__fastcall*)(char*)>(g_game[F_POTIONS])(player);
        if (!g_ready) return;
        Fresh();
        for (const Ninja& n : g_ninjas)
            if (n.player == player)
                for (int f = 0; f < FLASKS; f++)
                    if (char* p = Working(player, f))
                    {
                        Step(p);
                        if (f == KI) Ki(player);
                    }
        if (g_stepPlayer == player)
        {
            char* const stack = g_stepStack;
            g_stepPlayer = nullptr;
            if (GetTickCount() - g_stepAt < STEP_WAITS && InBag(player, stack) && IsStep(stack)) Blink(player, stack);
        }
    }

    // the Flask of Iron Skin: AdjustHitpoints, thiscall (hitpoints, float change), ret 4
    bool g_saidIron;
    uint32_t __fastcall Hurt(char* hp, void* edx, float change)
    {
        using Fn = uint32_t(__fastcall*)(char*, void*, float);
        if (g_ready && change < 0.f && hp && Readable(hp, HP_SIZE) && hp[HP_IS_PLAYER])
        {
            Fresh();
            for (const Ninja& n : g_ninjas)
            {
                if (!n.player || !Readable(n.player + P_HP, 4) || *reinterpret_cast<char**>(n.player + P_HP) != hp || !Working(n.player, IRON)) continue;
                float p = g_flask[IRON].percent;
                if (p > 100.f) p = 100.f;
                const float less = change * (1.f - p / 100.f);
                if (!g_saidIron) { g_saidIron = true; Log("flask: the Flask of Iron Skin: a blow of %.1f is %.1f", -change, -less); }
                change = less;
                break;
            }
        }
        return reinterpret_cast<Fn>(g_game[F_HURT])(hp, edx, change);
    }

    void Stronger(char* player, char* hit)
    {
        const float k = More(player, STRENGTH);
        if (k != 1.f && hit) *reinterpret_cast<float*>(hit + HIT_DAMAGE) *= k;
    }

    // thiscall (player, hit, 3 more), ret 0x10
    uint32_t __fastcall HitA(char* player, void* edx, char* hit, uint32_t a, uint32_t b, uint32_t c)
    {
        const uint32_t r = reinterpret_cast<uint32_t(__fastcall*)(char*, void*, char*, uint32_t, uint32_t, uint32_t)>(g_game[F_HIT_A])(player, edx, hit, a, b, c);
        Stronger(player, hit);
        return r;
    }

    uint32_t __fastcall HitB(char* player, void* edx, char* hit, uint32_t a, uint32_t b, uint32_t c)
    {
        const uint32_t r = reinterpret_cast<uint32_t(__fastcall*)(char*, void*, char*, uint32_t, uint32_t, uint32_t)>(g_game[F_HIT_B])(player, edx, hit, a, b, c);
        Stronger(player, hit);
        return r;
    }

    // thiscall (player, float*, hit, 2 more), ret 0x10
    uint32_t __fastcall HitC(char* player, void* edx, uint32_t a, char* hit, uint32_t b, uint32_t c)
    {
        const uint32_t r = reinterpret_cast<uint32_t(__fastcall*)(char*, void*, uint32_t, char*, uint32_t, uint32_t)>(g_game[F_HIT_C])(player, edx, a, hit, b, c);
        Stronger(player, hit);
        return r;
    }

    float FrameSeconds()
    {
        const char* sys = *static_cast<char* const*>(Va(SYS));
        return sys ? *reinterpret_cast<const float*>(sys + SYS_DT) : 0.f;
    }

    // slot 160 of the player's class: every clip faster; and attack held (Shun's aim) counts faster
    bool g_saidFaster, g_saidAimHold;
    uint32_t __fastcall Faster(char* actor, void* edx, float dt)
    {
        const float k = More(actor, SPEED);
        if (k != 1.f)
        {
            if (dt < 0.f) dt = FrameSeconds();
            dt *= k;
            if (!g_saidFaster) { g_saidFaster = true; Log("flask: the player's animations go %.2f times as fast", k); }
            const float s = FrameSeconds();
            if (actor[P_FIRE_HELD] && s > 0.f && s < 1.f)
            {
                *reinterpret_cast<float*>(actor + P_FIRE_SINCE) -= s * GAME_SECOND * (k - 1.f);
                if (!g_saidAimHold)
                {
                    g_saidAimHold = true;
                    Log("flask: attack held to aim (Shun) takes %.2f s instead of %.2f s", AIM_HOLD / GAME_SECOND / k, AIM_HOLD / GAME_SECOND);
                }
            }
        }
        return g_animate(actor, edx, dt);
    }

    // slot 17 of the run's class: the movement's frame time, more for this one call
    bool g_saidRun;
    void __fastcall Run(char* move, void* edx, void* a, void* b, void* c, void* d, void* e)
    {
        const float k = More(*reinterpret_cast<char**>(move + M_PLAYER), SPEED);
        if (k == 1.f) { g_move(move, edx, a, b, c, d, e); return; }
        float* const time = reinterpret_cast<float*>(move + M_TIME);
        const float had = *time;
        const float dt = had != 0.f ? had : FrameSeconds();
        if (!(dt > 0.f && dt < 1.f)) { g_move(move, edx, a, b, c, d, e); return; }
        const float ours = dt * k;
        *time = ours;
        g_move(move, edx, a, b, c, d, e);
        if (*time == ours) *time = had;
        if (!g_saidRun) { g_saidRun = true; Log("flask: the player runs %.2f times as fast", k); }
    }

    // slot 254 of the player's class: this frame's change of the aim blend, more
    bool g_saidAim;
    uint32_t __fastcall AimIn(char* player, void* edx)
    {
        const float k = More(player, SPEED);
        if (k == 1.f) return g_aim(player, edx);
        float* const blend = reinterpret_cast<float*>(player + P_AIM_BLEND);
        const float was = *blend;
        const uint32_t r = g_aim(player, edx);
        const float now = *blend;
        if (now != was && was >= 0.f && was <= 1.f && now >= 0.f && now <= 1.f)
        {
            float b = was + (now - was) * k;
            *blend = b < 0.f ? 0.f : b > 1.f ? 1.f : b;
            if (!g_saidAim && now > was) { g_saidAim = true; Log("flask: the player aims in %.2f times as fast", k); }
        }
        return r;
    }

    // ── Kunoichi's power ────────────────────────────────────────────────────────────────────

    // A float of the game's, made smaller by what is owed; what its precision could not take stays owed
    void Back(float* at, float& owed)
    {
        const float before = *at;
        const float after = before - owed;
        *at = after;
        owed -= before - after;
    }

    char* g_spinner;                // the player whose power ran last, and when (GetTickCount)
    DWORD g_spinAt;
    bool Spinning(const char* player) { return player && player == g_spinner && GetTickCount() - g_spinAt < SPIN_GONE; }

    char* g_spearAction;            // the power it was
    int g_spearClock;               // the game's ms at its last Update
    float g_spearOwed;              // spin-up time not yet taken off its start

    // what the log says, once a second while it runs
    struct SpinLog { char* action; DWORD at; float place[3]; int started, type, ground; int air; };
    SpinLog g_spinLog;
    int g_airMoves;                 // the air's Moves ours made faster since the last line

    int MovementType(const char* player)
    {
        const char* const m = *reinterpret_cast<char* const*>(player + P_MOVEMENT);
        return m && Readable(m, MV_TYPE + 4) ? *reinterpret_cast<const int*>(m + MV_TYPE) : -1;
    }

    void Where(char* actor, float place[3])
    {
        float turn[9];
        reinterpret_cast<void(__thiscall*)(char*, float*, float*)>(Va(WHERE))(actor, turn, place);
    }

    void Watch(char* action, char* player, float k)
    {
        SpinLog& w = g_spinLog;
        const int started = action[A_STARTED] ? 1 : 0, type = MovementType(player), ground = player[P_GROUND] ? 1 : 0;
        const int spins = *reinterpret_cast<int*>(action + A_SPINS), most = *reinterpret_cast<int*>(action + A_MOST);
        const DWORD now = GetTickCount();
        float place[3];
        Where(player, place);
        if (w.action != action)
        {
            w = SpinLog{ action, now, { place[0], place[1], place[2] }, started, type, ground, 0 };
            g_airMoves = 0;
            Log("flask: Kunoichi's power starts (speed x%.2f): movement %d, %s", k, type, ground ? "on the ground" : "in the air");
            return;
        }
        if (started != w.started || type != w.type || ground != w.ground)
        {
            Log("flask: Kunoichi's power: %s, %d of %d spins, movement %d, %s", started ? "spinning" : "spinning up", spins, most, type, ground ? "on the ground" : "in the air");
            w.started = started; w.type = type; w.ground = ground;
        }
        const DWORD ms = now - w.at;
        if (ms < 1000) return;
        const float dx = place[0] - w.place[0], dy = place[1] - w.place[1], dz = place[2] - w.place[2];
        const float* stick = reinterpret_cast<const float*>(player + P_STICK);
        const float s = sqrtf(stick[0] * stick[0] + stick[1] * stick[1] + stick[2] * stick[2]);
        Log("flask: Kunoichi's power: %s, %d of %d spins, she goes %.1f a second across and %.1f up (movement %d, %s, controller %.2f, %d air moves made faster)",
            started ? "spinning" : "spinning up", spins, most, sqrtf(dx * dx + dz * dz) * 1000.f / ms, dy * 1000.f / ms, type,
            ground ? "on the ground" : "in the air", s, g_airMoves);
        w.at = now;
        memcpy(w.place, place, sizeof place);
        g_airMoves = 0;
    }

    // slot 4 of Kunoichi's power
    bool g_saidSpear;
    uint32_t __fastcall SpearUpdate(char* action, void* edx)
    {
        char* const player = *reinterpret_cast<char**>(action + A_PLAYER);
        const float k = More(player, SPEED);
        const char* const sys = *static_cast<char* const*>(Va(SYS));
        const int clock = sys ? *reinterpret_cast<const int*>(sys + SYS_CLOCK) : 0;

        if (action != g_spearAction)
        {
            g_spearAction = action;
            g_spearClock = clock;
            g_spearOwed = 0.f;
        }

        // the spin-up: its start older by the clock's step x (k - 1)
        const int ms = clock - g_spearClock;
        g_spearClock = clock;
        if (k != 1.f && !action[A_STARTED] && player[P_POWER_HELD] && ms > 0 && ms < 1000)
        {
            g_spearOwed += ms / 1024.f * (k - 1.f);
            Back(reinterpret_cast<float*>(action + A_WIND_FROM), g_spearOwed);
        }
        else g_spearOwed = 0.f;

        g_spinner = player;
        g_spinAt = GetTickCount();
        if (k == 1.f) { g_spinLog.action = nullptr; return g_spear(action, edx); }
        if (!g_saidSpear)
        {
            g_saidSpear = true;
            Log("flask: Kunoichi's power winds up %.2f times as fast, spins %.2f times as long and goes %.2f times as fast", k, k, k);
        }
        Watch(action, player, k);

        // her dash on the ground: the controller speed more, for this one call
        float* const stick = reinterpret_cast<float*>(player + P_STICK);
        const float had[3] = { stick[0], stick[1], stick[2] };
        const float ours[3] = { had[0] * k, had[1] * k, had[2] * k };
        memcpy(stick, ours, sizeof ours);
        const bool wasStarted = action[A_STARTED] != 0;
        const uint32_t r = g_spear(action, edx);
        if (memcmp(stick, ours, sizeof ours) == 0) memcpy(stick, had, sizeof had);

        // she starts to spin: the spins she won, k times as many
        if (!wasStarted && action[A_STARTED])
        {
            int* const spins = reinterpret_cast<int*>(action + A_SPINS);
            const int won = *spins;
            float more = won * k + 0.5f;
            if (more > MOST_SPINS) more = MOST_SPINS;
            if (won > 0 && more > won) *spins = static_cast<int>(more);
            Log("flask: Kunoichi's power: %d spins won, %d with the flask", won, *spins);
        }
        if (!(r & 0xff)) { g_spinner = nullptr; g_spinLog.action = nullptr; }
        return r;
    }

    // slot 17 of the jump's, the fall's and the balance's class: while her power runs, the frame's time more for that call
    bool g_saidAir;
    void Air(Move game, char* move, void* edx, void* a, void* b, void* c, void* d, void* e)
    {
        char* const player = *reinterpret_cast<char**>(move + M_PLAYER);
        const float k = Spinning(player) ? More(player, SPEED) : 1.f;
        char* const sys = k != 1.f ? *static_cast<char**>(Va(SYS)) : nullptr;
        if (!sys) { game(move, edx, a, b, c, d, e); return; }
        float* const dt = reinterpret_cast<float*>(sys + SYS_DT);
        float* const time = reinterpret_cast<float*>(move + M_TIME);
        const float hadDt = *dt, hadTime = *time;
        if (!(hadDt > 0.f && hadDt < 1.f)) { game(move, edx, a, b, c, d, e); return; }
        const float ourDt = hadDt * k, ourTime = hadTime * k;
        *dt = ourDt;
        *time = ourTime;
        game(move, edx, a, b, c, d, e);
        if (*dt == ourDt) *dt = hadDt;
        if (*time == ourTime) *time = hadTime;
        g_airMoves++;
        if (!g_saidAir) { g_saidAir = true; Log("flask: Kunoichi's power moves her %.2f times as fast in the air (movement %d)", k, MovementType(player)); }
    }
    void __fastcall Jump(char* move, void* edx, void* a, void* b, void* c, void* d, void* e) { Air(g_jump, move, edx, a, b, c, d, e); }
    void __fastcall Fall(char* move, void* edx, void* a, void* b, void* c, void* d, void* e) { Air(g_fall, move, edx, a, b, c, d, e); }
    void __fastcall Balance(char* move, void* edx, void* a, void* b, void* c, void* d, void* e) { Air(g_balance, move, edx, a, b, c, d, e); }

    // ── the item directory's lookups ────────────────────────────────────────────────────────

    // The first row of that template that is not ours, or -1
    int RowOf(const char* dir, uintptr_t tmpl)
    {
        const uint32_t n = *reinterpret_cast<const uint32_t*>(dir);
        for (uint32_t i = 0; i < n; i++)
        {
            const char* const r = dir + i * D_ROW;
            if (*reinterpret_cast<const uintptr_t*>(r + D_TEMPLATE) == tmpl && !Ours(*reinterpret_cast<const int*>(r + D_KIND))) return static_cast<int>(i);
        }
        return -1;
    }

    uintptr_t TemplateOf(uintptr_t thing)
    {
        void* const t = reinterpret_cast<void*>(thing);
        return reinterpret_cast<uintptr_t(__thiscall*)(void*)>((*reinterpret_cast<uintptr_t* const*>(t))[T_TEMPLATE / 4])(t);
    }

    uint32_t Field(const char* dir, int row, int at) { return *reinterpret_cast<const uint32_t*>(dir + row * D_ROW + at); }

    using Lookup = uint32_t(__fastcall*)(char*, void*, uintptr_t);

    // thiscall (directory, thing) -> its kind, 0 = none; ret 4
    uint32_t __fastcall KindOfThing(char* dir, void* edx, uintptr_t thing)
    {
        if (!thing || !AnyOurs()) return reinterpret_cast<Lookup>(g_game[F_KIND_OF_THING])(dir, edx, thing);
        const int i = RowOf(dir, TemplateOf(thing));
        return i < 0 ? 0 : Field(dir, i, D_KIND);
    }

    // thiscall (directory, template) -> its kind, 0 = none; ret 4
    uint32_t __fastcall KindOfTemplate(char* dir, void* edx, uintptr_t tmpl)
    {
        if (!tmpl || !AnyOurs()) return reinterpret_cast<Lookup>(g_game[F_KIND_OF_TEMPLATE])(dir, edx, tmpl);
        const int i = RowOf(dir, tmpl);
        return i < 0 ? 0 : Field(dir, i, D_KIND);
    }

    // thiscall (directory, thing) -> its use, 5 = none; ret 4
    uint32_t __fastcall UseOfThing(char* dir, void* edx, uintptr_t thing)
    {
        if (!thing || !AnyOurs()) return reinterpret_cast<Lookup>(g_game[F_USE_OF_THING])(dir, edx, thing);
        const int i = RowOf(dir, TemplateOf(thing));
        return i < 0 ? 5 : Field(dir, i, D_USE);
    }

    // thiscall (directory, template) -> its name, "NoItemName" = none; ret 4
    uint32_t __fastcall NameOfTemplate(char* dir, void* edx, uintptr_t tmpl)
    {
        if (!tmpl || !AnyOurs()) return reinterpret_cast<Lookup>(g_game[F_NAME_OF_TEMPLATE])(dir, edx, tmpl);
        const int i = RowOf(dir, tmpl);
        return i < 0 ? reinterpret_cast<uint32_t>(Va(NO_NAME)) : reinterpret_cast<uint32_t>(dir + i * D_ROW + D_NAME);
    }

    // ── our recipe ──────────────────────────────────────────────────────────────────────────

    // An entry of the recipe scroll that is our recipe's stack
    bool OurRecipe(char* const* entry)
    {
        const LONG kind = g_recipeKind;
        if (kind <= 0 || !entry || !Readable(entry, E_WHAT + 4)) return false;
        const char* const stack = entry[0];
        return stack && *reinterpret_cast<const int*>(reinterpret_cast<const char*>(entry) + E_WHAT) == RECIPE_ENTRY
               && Readable(stack, S_TYPE + 4) && *reinterpret_cast<const int*>(stack + S_TYPE) == kind;
    }

    bool g_saidIngredients, g_saidNoBinding;

    // stdcall (entry, int out[7]): a recipe's three (kind, count) and its price; ret 8
    void __stdcall Ingredients(char** entry, int* out)
    {
        reinterpret_cast<void(__stdcall*)(char**, int*)>(g_game[F_INGREDIENTS])(entry, out);
        if (!out || !OurRecipe(entry)) return;
        out[0] = BLUE_PETAL; out[1] = 1;
        out[2] = HORSETAIL; out[3] = 1;
        out[4] = 0; out[5] = 0;
        if (!g_saidIngredients) { g_saidIngredients = true; Log("flask: the Flask of Speed Recipe asks for a Blue Petal (%d) and a Horsetail (%d)", BLUE_PETAL, HORSETAIL); }
    }

    // fastcall (inventory screen) -> handled; mixes the chosen recipe
    uint32_t __fastcall Mix(char* view)
    {
        using Game = uint32_t(__fastcall*)(char*);
        const Game game = reinterpret_cast<Game>(g_game[F_MIX]);
        const LONG speed = g_flask[SPEED].kind;
        char** const entry = view && Readable(view + V_CHOSEN, 4) ? *reinterpret_cast<char***>(view + V_CHOSEN) : nullptr;
        if (speed <= 0 || !OurRecipe(entry)) return game(view);
        void* const tmpl = reinterpret_cast<void*(__fastcall*)(char*)>(Va(THING_TEMPLATE))(entry[0]);
        int* const binding = tmpl ? reinterpret_cast<int*(__thiscall*)(void*, uint32_t)>(Va(PART_OF))(tmpl, *static_cast<const uint32_t*>(Va(BINDING))) : nullptr;
        if (!binding || !Readable(binding, B_KIND + 4))
        {
            if (!g_saidNoBinding) { g_saidNoBinding = true; Log("flask: the Flask of Speed Recipe's item has no InventoryBinding: the game mixes what it says"); }
            return game(view);
        }
        int* const kind = reinterpret_cast<int*>(reinterpret_cast<char*>(binding) + B_KIND);
        const int had = *kind;
        *kind = speed;
        const uint32_t handled = game(view);
        *kind = had;
        Log("flask: the Flask of Speed Recipe was mixed: item %d (the Flask of Speed), not %d (the game: %s)", static_cast<int>(speed), had, (handled & 0xff) ? "done or said why not" : "nothing");
        return handled;
    }

    // One slot of a class of the game, if it still has the game's function: ours in it, the game's kept
    template <typename Fn>
    bool Slot(uint32_t table, int slot, uint32_t game, void* ours, Fn& keep, const char* what)
    {
        uintptr_t* at = static_cast<uintptr_t*>(Va(table)) + slot;
        if (*at != reinterpret_cast<uintptr_t>(Va(game)))
        {
            Log("flask: slot %d of the %s's class is not the game's (0x%08x): the Flask of Speed does without it", slot, what, static_cast<unsigned>(*at));
            return false;
        }
        keep = reinterpret_cast<Fn>(*at);
        DWORD old;
        if (!VirtualProtect(at, 4, PAGE_READWRITE, &old))
        {
            Log("flask: the %s's class could not be changed: the Flask of Speed does without slot %d", what, slot);
            return false;
        }
        *at = reinterpret_cast<uintptr_t>(ours);
        VirtualProtect(at, 4, old, &old);
        return true;
    }

    void* const g_ours[FUNCTIONS] = {
        reinterpret_cast<void*>(&Use), reinterpret_cast<void*>(&Potions),
        reinterpret_cast<void*>(&HitA), reinterpret_cast<void*>(&HitB), reinterpret_cast<void*>(&HitC),
        reinterpret_cast<void*>(&UseBag), reinterpret_cast<void*>(&CanUse), reinterpret_cast<void*>(&Hurt),
        reinterpret_cast<void*>(&KindOfThing), reinterpret_cast<void*>(&KindOfTemplate),
        reinterpret_cast<void*>(&UseOfThing), reinterpret_cast<void*>(&NameOfTemplate),
        reinterpret_cast<void*>(&Ingredients), reinterpret_cast<void*>(&Mix),
    };
}

int FlaskOfPotion(const void* potion)
{
    return potion && Readable(potion, 4) ? Which(static_cast<const char*>(potion)) : -1;
}

int __cdecl mn_flask_setup()
{
    if (g_ready) return 1;
    // the Flaming Oil's class, as this is made for
    const uintptr_t* oil = static_cast<const uintptr_t*>(Va(OIL_VT));
    if (!Readable(oil, SLOTS * 4) || oil[S_ON] != reinterpret_cast<uintptr_t>(Va(OIL_ON)) || oil[S_OFF] != reinterpret_cast<uintptr_t>(Va(OIL_OFF))
        || oil[S_STEP] != reinterpret_cast<uintptr_t>(Va(OIL_STEP)))
    {
        Log("flask: the Flaming Oil's class is not the one this is made for");
        return 0;
    }
    g_yellow = *static_cast<const uint32_t*>(Va(FLAME_NAME));
    if (g_yellow != reinterpret_cast<uintptr_t>(Va(YELLOW)) || *static_cast<const uint32_t*>(Va(FLAME_TINT)) != GREY)
    {
        Log("flask: the Flaming Oil's flames are not the ones this is made for");
        return 0;
    }
    for (int f = 0; f < FLASKS; f++)
    {
        memcpy(g_vt[f], oil, sizeof g_vt[f]);
        g_vt[f][S_ON] = reinterpret_cast<uintptr_t>(&On);
        g_vt[f][S_OFF] = reinterpret_cast<uintptr_t>(&Off);
        g_vt[f][S_STEP] = reinterpret_cast<uintptr_t>(&Step);
    }
    // the Flask of Speed: the player's animations and aim, the run, Kunoichi's power and the air while it runs
    Slot(PLAYER_VT, ANIMATE_SLOT, ANIMATE, reinterpret_cast<void*>(&Faster), g_animate, "player");
    Slot(PLAYER_VT, AIM_SLOT, AIM, reinterpret_cast<void*>(&AimIn), g_aim, "player");
    Slot(MOVE_VT, MOVE_SLOT, MOVE, reinterpret_cast<void*>(&Run), g_move, "run");
    Slot(SPEAR_VT, SPEAR_SLOT, SPEAR, reinterpret_cast<void*>(&SpearUpdate), g_spear, "Kunoichi's power");
    Slot(JUMP_VT, MOVE_SLOT, JUMP, reinterpret_cast<void*>(&Jump), g_jump, "jump");
    Slot(FALL_VT, MOVE_SLOT, FALL, reinterpret_cast<void*>(&Fall), g_fall, "fall");
    Slot(BALANCE_VT, MOVE_SLOT, BALANCE, reinterpret_cast<void*>(&Balance), g_balance, "balance");
    g_ready = true;
    return 1;
}

void* __cdecl mn_flask_function(int which) { return which >= 0 && which < FUNCTIONS ? g_ours[which] : nullptr; }

void __cdecl mn_flask_game(int which, void* game) { if (which >= 0 && which < FUNCTIONS) g_game[which] = game; }

int FlaskKindOf(int which)
{
    if (which >= 0 && which < FLASKS) return g_flask[which].kind;
    return which == FLASKS ? g_stepKind : which == FLASKS + 1 ? g_recipeKind : 0;
}

void __cdecl mn_flask_kind(int which, int kind)
{
    if (which >= 0 && which < FLASKS) InterlockedExchange(&g_flask[which].kind, kind);
    else if (which == FLASKS) InterlockedExchange(&g_stepKind, kind);
    else if (which == FLASKS + 1) InterlockedExchange(&g_recipeKind, kind);
}

void __cdecl mn_flask_percent(int which, float percent)
{
    if (which >= 0 && which < FLASKS) g_flask[which].percent = percent;
    else if (which == FLASKS && percent > 0.f) g_stepMeters = percent;
}

float __cdecl mn_flask_strength(void* player) { return More(static_cast<char*>(player), STRENGTH); }

int __cdecl mn_flask_working(int which)
{
    if (which < 0 || which >= FLASKS) return 0;
    for (const Ninja& n : g_ninjas)
        if (n.player && Working(n.player, which)) return 1;
    return 0;
}

void __cdecl mn_flask_forget() { InterlockedExchange(&g_forget, 1); }
