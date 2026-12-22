// The sound of an arrow that hits something, for the snowball (the author 2026-12-20: "i also want the arrow hit sound effect when
// it lands").
//
// In the game it is the BOW that makes it: a thing that was shot asks the weapon it came from for its impact sound
// (ZFFItemWeapon::PlayImpactSound, 0x6750b0), and that takes the sound from the weapon's own "Ground*" piece and the right
// version of it for what was hit (grass, stone, water, armor...). Nobody in the level needs to hold a bow for it: every
// level lists all weapons the ninjas can have, each with its Ground piece, and the list of items knows where the bow is.
// So the game's function is given a stand-in for a weapon: one with the bow's Ground piece and no owner.
#include "native.h"

namespace
{
    constexpr uint32_t GAME_DATA = 0x86382c, FIND_CHILD = 0x4fde50, ROOM_OF = 0x4fa220, PLAY_IMPACT = 0x6750b0;
    constexpr int G_ITEMS = 0x156c;                                     // game data: the list of items (ZItemDirectory)
    constexpr int ROW = 0xac, R_TYPE = 4, R_TEMPLATE = 0x18;            // one of its rows, from its number on
    constexpr int NINJA_BOW = 9;                                        // eNinjaBow
    constexpr int W_GROUND = 0x130, SLOT_OWNER = 111;                   // ZFFItemWeapon
    constexpr int P_SOUND = 0x7c;                                       // the Ground piece: its sound

    template <class T> T At(const void* p, int offset) { return *reinterpret_cast<const T*>(static_cast<const char*>(p) + offset); }

    // "Whose weapon is it?" Nobody's. (With an owner the game plays a second sound when an enemy is hit.)
    int __fastcall Nobody(void*, void*) { return 0; }

    void* g_slots[SLOT_OWNER + 1];
    struct StandIn { void** slots; char rest[W_GROUND - sizeof(void*)]; void* ground; char after[64]; } g_bow;
    static_assert(offsetof(StandIn, ground) == W_GROUND);

    int g_told;

    void* BowGround()
    {
        const void* game = At<void*>(Va(GAME_DATA), 0);
        if (!Readable(game, G_ITEMS + 4)) return nullptr;
        const char* items = At<char*>(game, G_ITEMS);
        const char* row = items + NINJA_BOW * ROW;
        if (!Readable(row, ROW) || At<int>(row, R_TYPE) != NINJA_BOW) return nullptr;
        void* bow = At<void*>(row, R_TEMPLATE);
        if (!Readable(bow, 0x80)) return nullptr;
        // as the game's own weapons look for it when they are made (0x673710)
        void* ground = reinterpret_cast<void*(__thiscall*)(void*, const char*, int)>(Va(FIND_CHILD))(bow, "Ground*", 0);
        return Readable(ground, P_SOUND + 4) && At<int>(ground, P_SOUND) ? ground : nullptr;
    }
}

int __cdecl mn_arrow_sound(int material, const V3* at, void* geom)
{
    if (!at || !Readable(geom, 0x80)) return 0;
    void* ground = BowGround();
    if (!ground)
    {
        if (g_told++ < 3) Log("snowball: no arrow sound here (this level's bow has none)");
        return 0;
    }
    // ⚠ the game takes it for granted that what is hit is in a room
    if (!reinterpret_cast<void*(__thiscall*)(void*)>(Va(ROOM_OF))(geom)) return 0;
    g_slots[SLOT_OWNER] = reinterpret_cast<void*>(&Nobody);
    g_bow.slots = g_slots;
    g_bow.ground = ground;
    V3 where = *at;
    const int playing = reinterpret_cast<int(__thiscall*)(void*, int, V3*, void*)>(Va(PLAY_IMPACT))(&g_bow, material, &where, geom);
    if (g_told++ < 10) Log("snowball: arrow sound on material %d%s", material, playing ? "" : " (the game plays none)");
    return 1;
}
