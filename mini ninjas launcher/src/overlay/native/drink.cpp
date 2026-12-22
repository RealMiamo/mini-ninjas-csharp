// A potion is drunk from its own model (the author 2026-12-21: "samurai healing brew looks good on the ground now but still no
// custom model when you drink from it"). Part of the launcher's Vanilla Enhanced: the hook goes in only then.
//
// The game shows ONE thing in the hand for every potion. The player keeps it at +0x10E50, made the first time it is
// needed by 0x5c83f0(0x3b): a new instance of the item of kind 59, the Healing Potion. 0x5cc720 puts it in the hand and
// shows it, 0x5cc800 hides it again (those are the only ones that touch the field, besides the player's start, which
// sets it to 0). So every potion was drunk from the Healing Potion's flask, whatever its own model is.
//
// Here, in the place of the potions' step (0x5bfcf0, every frame of a drink, ECX = the potion; between two keys of its
// clip it shows the thing, after them it hides it), just before the thing is shown the player is given one of the
// potion's own kind instead: made once per ninja the way the game makes its own, and kept beside the game's, which is
// given back for every other potion. Nothing is made that the game would not have shown; a kind the level has no item
// of stays the game's.
//
// THE FLASK OF SPEED (the launcher's built-in mod, the author 12-22 "make a custom model for flask of speed") is no item of the
// game, so no level has its model on anything: the launcher puts it in every level as a SPARE (core Potions.Look.Spare),
// a copy of the Healing Potion's flask model with its own points and picture, that nothing shows. Its box gives it away
// (every number whole + TAG). Here the Speed potion (flask.cpp's) gets a Healing Potion of its own, made as the game makes
// its own, and that one is given the spare model before it is ever shown: ZBaseGeom +0x68 m_lPrim, and the "model
// changed" bit 0x100000 in +0x3c, which is all the game's SetPrim (0x42e7c0) does to a geom not drawn yet (+0x58 = 0).
//
// The spare is looked for once a level, among the level's models (thousands). The author 12-22: "first time i load into a level
// and take a sip from flask of speed i get a lag spike before it spawns in": that was done at the first sip, asking
// Windows about each model's memory. Now it asks only when a model lies outside the stretches it was told of, and it is
// done a moment after the level begins (mn_drink_ready, from PotionInHand); the first sip logs how long its parts took.
#include "native.h"
#include <math.h>
#include <string.h>

namespace
{
    constexpr uint32_t MAKE_ITEM = 0x5c83f0;    // thiscall (player, kind): a new instance of the item of that kind
    constexpr uint32_t GAME = 0x86382c;         // [[it] + 0x156c] + kind * 0xac + 0x18: the item of that kind, 0 = none
    constexpr int ITEMS = 0x156c, ITEM_SIZE = 0xac, ITEM_TEMPLATE = 0x18;
    constexpr int HAND = 0x10e50;               // the player's: the thing in the hand while a potion is drunk
    constexpr int POTION_PLAYER = 8, POTION_FROM = 0x3c, POTION_TO = 0x40, POTION_SHOWN = 0x44;

    // The models the level has loaded, by number: each the bytes of its .prm chunk (a group: 0x00070100, +0x14 how many
    // pieces, +0x20 its box)
    constexpr uint32_t PRIMS = 0x8b2798;
    constexpr uint32_t GROUP = 0x00070100;
    constexpr int MOST_PRIMS = 0x20000;
    constexpr float TAG = 0.3779296875f;        // core Potions.SpareTag
    constexpr int HEALING = 59;                 // the Healing Potion: every level has it (the game's own hand flask is one)
    constexpr int SPEED_FLASK = 1;              // flask.cpp's Flask of Speed
    // a geom (ZGEOM): +4 its ZBaseGeom; a group of them (ZGROUP, an item): +0x3c m_pGroupFirst, +0x40 m_pGroupLast =
    // the ZBaseGeoms of the first and last in it, NOT their ZGEOMs (read in the running game 12-22: the Healing Potion
    // made for the hand, a ZFFItem, has model 0 itself; its one child's ZBaseGeom, 0x70 bytes after its own, parent = the
    // item's, holds the flask, a group of one piece).
    // ZBaseGeom (0x70): +0x3c m_lControl, +0x50 m_pParent, +0x58 m_lDrawEntryId (u16), +0x68 m_lPrim
    constexpr int GEOM_BASE = 4, GROUP_FIRST = 0x3c, GROUP_LAST = 0x40;
    constexpr int BASE_CONTROL = 0x3c, BASE_DRAW = 0x58, BASE_PRIM = 0x68, BASE_SIZE = 0x70;
    constexpr uint32_t PRIM_CHANGED = 0x100000;

    // The potions that get their own (by the class of the potion: its vtable), and their item kinds. Every other one,
    // the Healing Potion too, is drunk from the game's thing, as it always was.
    struct Sort { uint32_t vtable; int item; const char* name; };
    constexpr Sort SORTS[] = {
        { 0x78e184, 60, "Samurai Healing Brew" },          // ZNinjaKujiPotionSamuraiHealing
        { 0x78e1dc, 61, "Flask of Strong Ginseng" },       // ZNinjaKujiPotionStrongGinger
        { 0x78e2ec, 63, "Flask of Unstable Energy" },      // ZNinjaKujiPotionBarkSkin
        { 0x78e3ac, 67, "Burping Potion" },                // ZNinjaKujiPotionBurp
        { 0x78e60c, 68, "Flask of Arrow Shield" },         // ZNinjaKujiPotionShield (its own step calls the shared one)
        { 0x78e424, 69, "Flask of Strange Brew" },         // ZNinjaKujiPotionLSD      } the brew is one of the two
        { 0x78e484, 69, "Flask of Strange Brew" },         // ZNinjaKujiPotionStrength }
        { 0x78e4fc, 70, "Essence of the Fish" },           // ZNinjaKujiPotionEssenceOfFish
        { 0x78e35c, 91, "Flaming Oil Potion" },            // ZNinjaKujiPotionFireOil
    };
    constexpr int SORTED = 1 + sizeof SORTS / sizeof SORTS[0];  // [0] = the game's own
    constexpr int SPEED = SORTED;                                // then the Flask of Speed's
    constexpr int KINDS = SORTED + 1;

    struct Ninja { char* player; void* thing[KINDS]; uint32_t vt[KINDS]; };
    constexpr int NINJAS = 8;

    void(__fastcall* g_game)(char*, void*, float);
    Ninja g_ninjas[NINJAS];                     // only on the game's thread
    int g_next;
    volatile LONG g_forget;
    volatile LONG g_sorts = 1;                  // Vanilla Enhanced's: on
    int g_spare = -1;                           // the Flask of Speed's model in this level: -1 not looked for yet, 0 none

    LONGLONG Now() { LARGE_INTEGER t; QueryPerformanceCounter(&t); return t.QuadPart; }
    double Ms(LONGLONG from, LONGLONG to) { LARGE_INTEGER f; QueryPerformanceFrequency(&f); return static_cast<double>(to - from) * 1000.0 / static_cast<double>(f.QuadPart); }

    // The first sip of a level, watched: how long the frames after it are (is anything still slow then?)
    constexpr int WATCH = 6;
    int g_watch;                                // steps left to watch
    LONGLONG g_watchLast;
    double g_watchLongest, g_makeMs, g_showMs;

    // Readable, asking Windows only about memory outside the few stretches it told of last
    struct Stretches
    {
        uintptr_t from[4] = {}, to[4] = {};
        int next = 0, asked = 0;
        bool Ok(const void* at, size_t bytes)
        {
            const uintptr_t p = reinterpret_cast<uintptr_t>(at);
            for (int i = 0; i < 4; i++)
                if (p >= from[i] && p + bytes <= to[i]) return true;
            asked++;
            MEMORY_BASIC_INFORMATION m;
            if (p < 0x10000 || p > 0xfffeffffu - bytes || !VirtualQuery(at, &m, sizeof m) || m.State != MEM_COMMIT || (m.Protect & (PAGE_NOACCESS | PAGE_GUARD)))
                return false;
            from[next] = reinterpret_cast<uintptr_t>(m.BaseAddress);
            to[next] = from[next] + m.RegionSize;
            next = (next + 1) & 3;
            return p + bytes <= reinterpret_cast<uintptr_t>(m.BaseAddress) + m.RegionSize || Readable(at, bytes);
        }
    };

    // A new level: what was made in the last one is gone with it (on the game's thread, as everything here)
    void Fresh()
    {
        if (InterlockedExchange(&g_forget, 0)) { memset(g_ninjas, 0, sizeof g_ninjas); g_spare = -1; g_watch = 0; }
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

    bool Ours(const Ninja& n, void* thing)
    {
        for (void* t : n.thing)
            if (t == thing) return true;
        return false;
    }

    void Keep(Ninja& n, int kind, void* thing)
    {
        n.thing[kind] = thing;
        n.vt[kind] = thing && Readable(thing, 4) ? *static_cast<uint32_t*>(thing) : 0;
    }

    // Still there, and still what it was (the level it was made in is not gone)
    void* Alive(const Ninja& n, int kind)
    {
        void* t = n.thing[kind];
        return t && Readable(t, 4) && *static_cast<uint32_t*>(t) == n.vt[kind] ? t : nullptr;
    }

    const char* Prim(uint32_t i)
    {
        if (i == 0 || i >= MOST_PRIMS) return nullptr;
        const char* const* table = static_cast<const char* const*>(Va(PRIMS));
        if (!Readable(table + i, 4)) return nullptr;
        const char* p = table[i];
        return p && Readable(p, 64) ? p : nullptr;
    }

    // One flask's model: a group of one piece
    bool Flask(uint32_t i)
    {
        const char* g = Prim(i);
        return g && *reinterpret_cast<const uint32_t*>(g) == GROUP && *reinterpret_cast<const int*>(g + 0x14) == 1;
    }

    // The spare the launcher put in this level for the Flask of Speed (looked for once a level), 0 = none. Early (the
    // level just begun): not found is not told, and is looked for again at the first sip
    int Spare(bool early = false)
    {
        if (g_spare >= 0) return g_spare;
        const LONGLONG start = Now();
        g_spare = 0;
        Stretches table_, prims;
        const char* const* table = static_cast<const char* const*>(Va(PRIMS));
        int i = 1;
        for (; i < MOST_PRIMS; i++)
        {
            if (!table_.Ok(table + i, 4)) break;        // (where the table ends, so does the looking)
            const char* g = table[i];
            if (!g || !prims.Ok(g, 64) || *reinterpret_cast<const uint32_t*>(g) != GROUP) continue;
            const float* box = reinterpret_cast<const float*>(g + 0x20);
            bool tagged = true;
            for (int k = 0; k < 6 && tagged; k++) tagged = box[k] - floorf(box[k]) == TAG;
            if (!tagged) continue;
            g_spare = i;
            break;
        }
        const double ms = Ms(start, Now());
        if (g_spare)
            Log("drink: the Flask of Speed's own model is model %d in this level (%s; %d models looked at in %.1f ms, %d asked about)",
                g_spare, early ? "looked for as the level began" : "looked for at the first sip", i, ms, table_.asked + prims.asked);
        else if (early) g_spare = -1;
        else Log("drink: this level has no model of the Flask of Speed's own (the launcher did not put one in it): drunk from the Healing Potion's flask (%d models looked at in %.1f ms)", i, ms);
        return g_spare > 0 ? g_spare : 0;
    }

    // A geom's ZBaseGeom, or null
    char* Base(char* geom)
    {
        if (!geom || !Readable(geom, GEOM_BASE + 4)) return nullptr;
        char* b = *reinterpret_cast<char**>(geom + GEOM_BASE);
        return b && Readable(b, BASE_SIZE) ? b : nullptr;
    }

    // The flask's model on a thing made from the Healing Potion: on the thing itself, or on the first or last in its group
    // (those are ZBaseGeoms already). The author 12-22, the first test: "no flask model found" -- this took +4 of them as well.
    char* FlaskGeom(char* thing)
    {
        char* look[3] = { Base(thing), nullptr, nullptr };
        if (Readable(thing, GROUP_LAST + 4))
        {
            look[1] = *reinterpret_cast<char**>(thing + GROUP_FIRST);
            look[2] = *reinterpret_cast<char**>(thing + GROUP_LAST);
        }
        for (char* b : look)
            if (b && Readable(b, BASE_SIZE) && Flask(*reinterpret_cast<uint32_t*>(b + BASE_PRIM))) return b;
        return nullptr;
    }

    // The spare model on it, before it is ever shown
    bool Dress(char* thing, int spare)
    {
        char* b = FlaskGeom(thing);
        if (!b) { Log("drink: no flask model found on the Flask of Speed's flask (%p): it stays the Healing Potion's", thing); return false; }
        if (*reinterpret_cast<uint16_t*>(b + BASE_DRAW)) { Log("drink: the Flask of Speed's flask is drawn already: it stays the Healing Potion's"); return false; }
        const uint32_t was = *reinterpret_cast<uint32_t*>(b + BASE_PRIM);
        *reinterpret_cast<uint32_t*>(b + BASE_PRIM) = static_cast<uint32_t>(spare);
        *reinterpret_cast<uint32_t*>(b + BASE_CONTROL) |= PRIM_CHANGED;
        Log("drink: the Flask of Speed is drunk from its own model (model %d in the place of %u)", spare, was);
        return true;
    }

    void* Make(char* player, int item)
    {
        char* const* game = static_cast<char* const*>(Va(GAME));
        if (!Readable(game, 4) || !Readable(*game + ITEMS, 4)) return nullptr;
        char* const table = *reinterpret_cast<char* const*>(*game + ITEMS);
        char* const at = table + item * ITEM_SIZE + ITEM_TEMPLATE;
        if (!Readable(at, 4) || !*reinterpret_cast<void* const*>(at)) return nullptr;      // (the game would stop at an int3)
        return reinterpret_cast<void*(__thiscall*)(char*, int)>(Va(MAKE_ITEM))(player, item);
    }

    // Just before the game shows the thing: the one of this potion in the hand. The kind that is there after the game's
    // step, or -1: nothing to keep
    int Before(char* potion, float time, Ninja*& who)
    {
        Fresh();
        if (!Readable(potion, POTION_SHOWN + 1) || potion[POTION_SHOWN]) return -1;
        const float from = *reinterpret_cast<float*>(potion + POTION_FROM), to = *reinterpret_cast<float*>(potion + POTION_TO);
        if (!(time >= from && time < to)) return -1;            // (as the game asks; not shown now)
        char* const player = *reinterpret_cast<char**>(potion + POTION_PLAYER);
        if (!Readable(player + HAND, 4)) return -1;
        void** const hand = reinterpret_cast<void**>(player + HAND);

        int kind = 0;
        const uint32_t vt = *reinterpret_cast<uint32_t*>(potion);
        if (g_sorts)
            for (int k = 1; k < SORTED; k++)
                if (vt == reinterpret_cast<uint32_t>(Va(SORTS[k - 1].vtable))) kind = k;
        if (FlaskOfPotion(potion) == SPEED_FLASK && Spare()) kind = SPEED;

        Ninja& n = For(player);
        void* const now = *hand;
        if (!now) { n = Ninja{}; n.player = player; }           // a new ninja: what was kept is of before
        else if (!Ours(n, now)) Keep(n, 0, now);                // the game made its own
        void* want = Alive(n, kind);
        if (!want && kind == SPEED)
        {
            const LONGLONG start = Now();
            want = Make(player, HEALING);
            if (!want) return -1;
            Dress(static_cast<char*>(want), g_spare);
            Keep(n, kind, want);
            g_makeMs = Ms(start, Now());
            g_watch = WATCH + 1;                                // (the step that shows it, then a few frames: the drink is over soon)
        }
        else if (!want && kind > 0)
        {
            want = Make(player, SORTS[kind - 1].item);
            if (!want) return -1;
            Keep(n, kind, want);
            Log("drink: the %s is drunk from its own model (made for the ninja at %p)", SORTS[kind - 1].name, player);
        }
        *hand = want;                                           // 0: the game makes its own, as before
        who = &n;
        return kind;
    }

    void __fastcall Step(char* potion, void* edx, float time)
    {
        Ninja* n = nullptr;
        const int kind = Before(potion, time, n);
        const LONGLONG start = Now();
        g_game(potion, edx, time);
        if (g_watch > 0)
        {
            const LONGLONG now = Now();
            if (g_watch == WATCH + 1) { g_showMs = Ms(start, now); g_watchLongest = 0; }
            else g_watchLongest = g_watchLongest > Ms(g_watchLast, now) ? g_watchLongest : Ms(g_watchLast, now);
            g_watchLast = now;
            if (--g_watch == 0)
                Log("drink: the Flask of Speed's first sip here: made in %.1f ms, shown in %.1f ms, the longest of the %d frames after %.1f ms",
                    g_makeMs, g_showMs, WATCH, g_watchLongest);
        }
        if (kind < 0 || !n) return;
        void* const got = *reinterpret_cast<void**>(n->player + HAND);
        if (got && got != n->thing[kind]) Keep(*n, kind, got);
    }
}

void* __cdecl mn_drink_function() { return reinterpret_cast<void*>(&Step); }

void __cdecl mn_drink_start(void* game) { g_game = reinterpret_cast<void(__fastcall*)(char*, void*, float)>(game); }

void __cdecl mn_drink_forget() { InterlockedExchange(&g_forget, 1); }

// A moment after a level began, on the game's thread: the Flask of Speed's model looked for now, not at the first sip
void __cdecl mn_drink_ready() { Fresh(); Spare(true); }

void __cdecl mn_drink_sorts(int on) { InterlockedExchange(&g_sorts, on ? 1 : 0); }
