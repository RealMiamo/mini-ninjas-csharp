// MORE ITEM KINDS (the author 2026-12-22: "yes make the item list longer"). The game has 92 kinds of items (eFF2ItemType 0..91),
// and a level fills most of them: our new items had to take the few it left empty, 4 in Winter Range, so the Flask of
// Iron Skin and Shadow Step were missing there ("items are missing"). Now ours are kinds 92 and up, in every level.
//
// WHAT HOLDS A ROW FOR EACH KIND (found in the prototype's structs and the whole of the retail code):
//  * THE ITEM DIRECTORY (ZNinjaItemDirectory, game data +0x156c: its size 92, then 92 rows of 0xac, 0x3dd4 bytes in
//    all). Made new for each level's game data (0x66f2e0: "PUSH 0x3dd4", new, constructor 0x61d1f0 clears rows 0..91
//    and sets the size), filled by RegisterItem (0x61d280). Every reader takes the pointer from game data +0x156c and
//    indexes the row by the kind, with no test. Ours: the size it is made with is written larger in the game's code at
//    the start (0x66f641), so each directory has rows past 91 that the game never touches (its size stays 92, so its
//    own loops and the lookups by template never see them); the C# side copies a potion's row into ours each time it
//    makes a stack. Only before the first directory is made: one made earlier is too small, and then the kinds are
//    the old way (the free ones of the level) until the game is started again.
//  * THE INVENTORY'S "COLLECTED" FLAGS (ZFF2Inventory +0x9a4, 92 bytes, then the bag's width and height at +0xa00): only
//    AddItem (0x60a610, thiscall (inventory, kind, count), ret 8) writes one for any kind it is given (the others loop
//    over 0..91). Ours: for a kind past 91 it does what AddItem does (0x60a560 puts the count on the stack) without the
//    flag.
//  * THE INVENTORY'S PICTURES (ZInventoryItemConverter: 92 rows of 0x28 { valid, 5 sprites, 4 texts }, then its own
//    fields at +0xe60): read only by InitItem (0x64a200, thiscall (converter, kind, int* sprites), ret 8) and five getters
//    (0x64b570 +8, 0x64b5a0 +0xc, 0x64b5d0 +0x14, 0x64b600 +0x10, 0x64b630 +4; thiscall (converter, kind), ret 4). The
//    name and description the inventory shows come from the directory's text path (and the C# side's text hook), not
//    from here. Ours: rows of our own for kinds past 91 (their texts stay none).
//  * The save's per-kind counts (ZPlayerProfile::ZInventory): ours are never saved (the C# side takes them out while the
//    game saves). The Tengu shop sells one of ours, the Flask of Speed Recipe (shop.cpp: our place on its page, our row's
//    price, and its stack made here, through AddItem, when it is bought).
#include "native.h"
#include <string.h>

namespace
{
    constexpr uint32_t DIRECTORY_SIZE_AT = 0x66f641;        // the number of "PUSH 0x3dd4" at 0x66f640
    constexpr uint32_t GAME_DIRECTORY_SIZE = 0x3dd4;
    constexpr int GAME_KINDS = 92, ROW = 0xac, MORE = 16;   // ours: 92 .. 107
    constexpr uint32_t OUR_DIRECTORY_SIZE = 4 + (GAME_KINDS + MORE) * ROW;
    constexpr uint32_t GAME_DATA = 0x86382c;
    constexpr int G_DIRECTORY = 0x156c;
    constexpr uint32_t ADD_TO_STACK = 0x60a560;             // thiscall (inventory, kind, count) -> added
    constexpr int PICTURE_ROW = 0x28, P_VALID = 0;
    constexpr int TABLES = 4;

    // our detours, as mn_kinds_function numbers them
    enum { K_ADD, K_PICTURE_ROW, K_DPAD, K_MAIN_DPAD, K_SILHOUETTE, K_COLLECTION, K_INVENTORY, FUNCTIONS };
    void* g_game[FUNCTIONS];
    bool g_on;                      // the directories are made larger: kinds 92.. are ours
    bool g_said[FUNCTIONS];

    // our rows of the inventory's pictures, for each converter (there may be more than one)
    struct Table { const char* converter; char rows[MORE][PICTURE_ROW]; };
    Table g_tables[TABLES];
    int g_nextTable;

    bool More(int kind) { return kind >= GAME_KINDS && kind < GAME_KINDS + MORE; }

    char* RowOf(const char* converter, int kind)
    {
        if (!converter || !More(kind)) return nullptr;
        for (Table& t : g_tables)
            if (t.converter == converter) return t.rows[kind - GAME_KINDS];
        Table& t = g_tables[g_nextTable];
        g_nextTable = (g_nextTable + 1) % TABLES;
        memset(&t, 0, sizeof t);
        t.converter = converter;
        return t.rows[kind - GAME_KINDS];
    }

    void Said(int which, const char* what, int kind)
    {
        if (g_said[which]) return;
        g_said[which] = true;
        Log("kinds: %s item %d (one of ours)", what, kind);
    }

    // thiscall (inventory, kind, count) -> how many were added; ret 8
    int __fastcall Add(char* inv, void* edx, int kind, int count)
    {
        using Fn = int(__fastcall*)(char*, void*, int, int);
        if (!More(kind)) return reinterpret_cast<Fn>(g_game[K_ADD])(inv, edx, kind, count);
        if (count < 1) return 0;
        Said(K_ADD, "the game adds", kind);
        ShopBefore(inv, kind);
        const int added = reinterpret_cast<int(__thiscall*)(char*, int, int)>(Va(ADD_TO_STACK))(inv, kind, count);
        ShopAfter(inv, kind, added);
        return added;
    }

    // thiscall (converter, kind, int sprites[6]: kind, then 5): the row of a kind's pictures; ret 8
    void __fastcall PictureRow(char* converter, void* edx, int kind, const int* sprites)
    {
        using Fn = void(__fastcall*)(char*, void*, int, const int*);
        char* const row = RowOf(converter, kind);
        if (!row) { reinterpret_cast<Fn>(g_game[K_PICTURE_ROW])(converter, edx, kind, sprites); return; }
        if (row[P_VALID]) return;
        memset(row, 0, PICTURE_ROW);
        row[P_VALID] = 1;
        if (sprites) memcpy(row + 4, sprites + 1, 5 * 4);
        Log("kinds: item %d has its pictures (%d, %d, %d, %d, %d)", kind, *reinterpret_cast<int*>(row + 4), *reinterpret_cast<int*>(row + 8),
            *reinterpret_cast<int*>(row + 0xc), *reinterpret_cast<int*>(row + 0x10), *reinterpret_cast<int*>(row + 0x14));
    }

    // thiscall (converter, kind) -> one of the row's sprites, 0 = none; ret 4
    template <int WHICH, int AT>
    int __fastcall Sprite(char* converter, void* edx, int kind)
    {
        using Fn = int(__fastcall*)(char*, void*, int);
        if (!More(kind)) return reinterpret_cast<Fn>(g_game[WHICH])(converter, edx, kind);
        const char* const row = RowOf(converter, kind);
        Said(WHICH, "the inventory shows a picture of", kind);
        return row && row[P_VALID] ? *reinterpret_cast<const int*>(row + AT) : 0;
    }

    void* const g_ours[FUNCTIONS] = {
        reinterpret_cast<void*>(&Add), reinterpret_cast<void*>(&PictureRow),
        reinterpret_cast<void*>(&Sprite<K_DPAD, 8>), reinterpret_cast<void*>(&Sprite<K_MAIN_DPAD, 0xc>),
        reinterpret_cast<void*>(&Sprite<K_SILHOUETTE, 0x14>), reinterpret_cast<void*>(&Sprite<K_COLLECTION, 0x10>),
        reinterpret_cast<void*>(&Sprite<K_INVENTORY, 4>),
    };
}

// Once, at the start, before the hooks: the directories made from now on are larger. 0 = not (the log says why).
int __cdecl mn_kinds_setup()
{
    if (g_on) return 1;
    uint32_t* const size = static_cast<uint32_t*>(Va(DIRECTORY_SIZE_AT));
    if (!Readable(size, 4) || (*size != GAME_DIRECTORY_SIZE && *size != OUR_DIRECTORY_SIZE))
    {
        Log("kinds: the size of the item directory is not where this is made for: our items take the free kinds of each level");
        return 0;
    }
    // one made already is the small one: not before the game is started again
    const char* const gd = *static_cast<char* const*>(Va(GAME_DATA));
    if (gd && Readable(gd + G_DIRECTORY, 4) && *reinterpret_cast<char* const*>(gd + G_DIRECTORY))
    {
        Log("kinds: the item directory was made before the overlay came: our items take the free kinds of each level this time");
        return 0;
    }
    DWORD old;
    if (!VirtualProtect(size, 4, PAGE_EXECUTE_READWRITE, &old))
    {
        Log("kinds: the game's code could not be changed: our items take the free kinds of each level");
        return 0;
    }
    *size = OUR_DIRECTORY_SIZE;
    VirtualProtect(size, 4, old, &old);
    FlushInstructionCache(GetCurrentProcess(), size, 4);
    g_on = true;
    Log("kinds: the item directory has room for %d more kinds (%d .. %d): our items are those, in every level", MORE, GAME_KINDS, GAME_KINDS + MORE - 1);
    return 1;
}

void* __cdecl mn_kinds_function(int which) { return which >= 0 && which < FUNCTIONS ? g_ours[which] : nullptr; }

void __cdecl mn_kinds_game(int which, void* game) { if (which >= 0 && which < FUNCTIONS) g_game[which] = game; }

// The first of our kinds, 0 = none (the old way)
int __cdecl mn_kinds_first() { return g_on && g_game[K_ADD] && g_game[K_INVENTORY] ? GAME_KINDS : 0; }

// The row of a kind's pictures in that converter: the game's for its own kinds, ours past them (made if there is none)
void* __cdecl mn_kinds_picture_row(void* converter, int kind)
{
    if (!converter || kind <= 0) return nullptr;
    if (More(kind)) return RowOf(static_cast<const char*>(converter), kind);
    return kind < GAME_KINDS ? static_cast<char*>(converter) + kind * PICTURE_ROW : nullptr;
}
