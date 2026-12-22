// THE TENGU SHOP SELLS THE FLASK OF SPEED RECIPE (the author 2026-12-22: "i want too be able too buy flaskofspeed recipie for 30
// coins from the tengu shop"). Before that the recipe was simply there whenever the Flask of Speed mod was on.
//
// THE SHOP (retail, read in full; names from the prototype's ZTenguShopDisplay / ZPotionShop):
//  * Its recipe page is filled by 0x663180 (Rebuild 0x663480 calls it for mode +0x20 == 0): 8 places (+0x10d8 = 8) of
//    0x53c bytes from +0x10dc. For each place i it asks the shop's controller (ZPotionShop, display +0x28; up to 10
//    recipes, their templates' references at +0x30..+0x54):
//      0x627ec0 GetPotionType(i)   thiscall (shop, i), ret 4: the potion the recipe makes; its picture (converter 0x64b630)
//      0x627c50 GetPotionRecipe(i) thiscall (shop, i), ret 4: the recipe's PotionRecipe part, 0 = none at i
//    The place is shown when both are there (place +0x52c). The part's +0x30 (0x5541e0) is the RECIPE's own kind (place
//    +0x538); its price (0x61cfa0) and how many one buys (0x61cfc0) are in the item directory's row of that kind
//    (directory + kind * 0xac + 0xa4 / + 0xa8). A recipe the player has (0x60a6f0) is shown dimmed. Nothing else calls
//    those two getters (all of .text was searched), so answering for one place changes only this page.
//  * Buying (0x6637a5..): has it already (0x60a6f0) -> "already"; price > coins (+0xcc4) -> "not enough"; AddItem
//    (0x60a610, kinds.cpp's for ours) of that many -> 0 added = "inventory full", nothing paid; else the coins are taken
//    (0x5c8010) and the page is built again.
//
// OURS: the first of the 8 places the shop has no recipe in is the Flask of Speed Recipe's, when this level has both of
// our kinds (the C# side, Console/FlaskItems.cs, makes the rows and says the kinds: mn_flask_kind). The part answered is
// our own copy of a PotionRecipe (only its +0x30 is read). The price goes into our row of the directory. When it is bought,
// there is no stack of its kind yet (an unbought recipe must have none: the recipe scroll shows every recipe stack in the
// list, even with 0), so ShopBefore makes one the way the C# side does; the C# side takes it over (mn_shop_sold).
//
// KEPT PER SAVE SLOT: the game saves only its 92 kinds, never ours. So "Saved Games\Eidos\Mini Ninjas\mod_shop.txt", beside
// playerprofiles.bin, has a line for each slot that bought it: slot, the slot's name, its playing time then, the item. The
// profile storage is the static at 0x9deb48 (ZPlayerProfileStorageWintel): the slot chosen at +0x137c (0..5), the slot's
// profile copied to +8 (0x12b0 bytes: name at +0x11, 16 bytes; playing time, a 64-bit count, at +0x30; checked against
// playerprofiles.bin). A slot whose playing time is now LESS than it was when the recipe was bought has been begun anew
// (or was not saved since): the recipe is not its.
#include "native.h"
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

namespace
{
    constexpr uint32_t GAME_DATA = 0x86382c, PROFILES = 0x9deb48, RECIPE_VT = 0x79671c;
    constexpr uint32_t FN_NEW = 0x4414f0, FN_DELETE = 0x4414c0, FN_STACK = 0x609f50, FN_MAKE = 0x60a280;
    constexpr int G_DIRECTORY = 0x156c, ROW = 0xac, R_KIND = 4, R_PRICE = 0xa4, R_AMOUNT = 0xa8;
    constexpr int PLACES = 8;                                   // the shop's recipe page
    constexpr int PART = 0x58, PART_KIND = 0x30, PART_IN = 0x34, PART_PRICE = 0x4c, PART_POTION = 0x54;
    constexpr int BLUE_PETAL = 49, HORSETAIL = 56;
    constexpr int I_COUNT = 0x30, I_LIST = 0x34, MOST_STACKS = 150, STACK = 0x28, S_KIND = 8, S_PLAYER = 0x1c, S_ITEM = 0x20;
    constexpr int P_SLOT = 0x137c, P_PROFILE = 8, H_EMPTY = 8, H_NAME = 0x11, NAME = 16, H_TIME = 0x30, SLOTS = 6;
    constexpr const char* ITEM = "flaskofspeedrecipe";

    // our detours, as mn_shop_function numbers them
    enum { S_RECIPE, S_POTION, FUNCTIONS };
    void* g_game[FUNCTIONS];
    int g_price = 30;
    volatile LONG g_sold;           // how many were bought (the C# side takes the stack over when this changes)
    bool g_saidPlace, g_saidFull;
    alignas(8) char g_part[PART];   // the PotionRecipe answered for our place

    using Getter = void*(__fastcall*)(char* shop, void* edx, int i);

    char* Directory()
    {
        char* const* gd = static_cast<char* const*>(Va(GAME_DATA));
        if (!Readable(gd, 4) || !*gd || !Readable(*gd + G_DIRECTORY, 4)) return nullptr;
        return *reinterpret_cast<char**>(*gd + G_DIRECTORY);
    }

    // Our place on this shop's page: the first the shop has no recipe in; -1 = none (not ours in this level, or all 8 taken)
    int OurPlace(char* shop, void* edx)
    {
        const int recipe = FlaskKindOf(5), potion = FlaskKindOf(1);
        if (recipe <= 0 || potion <= 0 || !g_game[S_RECIPE]) return -1;
        for (int i = 0; i < PLACES; i++)
            if (!reinterpret_cast<Getter>(g_game[S_RECIPE])(shop, edx, i)) return i;
        if (!g_saidFull) { g_saidFull = true; Log("shop: this Tengu shop's 8 recipe places are all the game's: no Flask of Speed Recipe in it"); }
        return -1;
    }

    // thiscall (shop, i) -> the recipe's PotionRecipe part, or 0; ret 4
    void* __fastcall Recipe(char* shop, void* edx, int i)
    {
        if (i < 0 || i >= PLACES || i != OurPlace(shop, edx)) return reinterpret_cast<Getter>(g_game[S_RECIPE])(shop, edx, i);
        const int recipe = FlaskKindOf(5), potion = FlaskKindOf(1);
        memset(g_part, 0, sizeof g_part);
        *reinterpret_cast<void**>(g_part) = Va(RECIPE_VT);
        *reinterpret_cast<int*>(g_part + PART_KIND) = recipe;
        int* const in = reinterpret_cast<int*>(g_part + PART_IN);
        in[0] = BLUE_PETAL; in[1] = 1; in[2] = HORSETAIL; in[3] = 1;
        *reinterpret_cast<int*>(g_part + PART_PRICE) = g_price;
        *reinterpret_cast<int*>(g_part + PART_POTION) = potion;
        return g_part;
    }

    // thiscall (shop, i) -> the kind of potion the recipe at i makes, 0 = none; ret 4
    int __fastcall Potion(char* shop, void* edx, int i)
    {
        using Fn = int(__fastcall*)(char*, void*, int);
        if (i < 0 || i >= PLACES || i != OurPlace(shop, edx)) return reinterpret_cast<Fn>(g_game[S_POTION])(shop, edx, i);
        const int recipe = FlaskKindOf(5), potion = FlaskKindOf(1);
        // the price and how many one buys: in our row of the directory (made by the C# side, a copy of a game recipe's)
        char* const dir = Directory();
        char* const row = dir ? dir + recipe * ROW : nullptr;
        if (row && Readable(row, R_AMOUNT + 4) && *reinterpret_cast<int*>(row + R_KIND) == recipe)
        {
            *reinterpret_cast<int*>(row + R_PRICE) = g_price;
            *reinterpret_cast<int*>(row + R_AMOUNT) = 1;
        }
        if (!g_saidPlace)
        {
            g_saidPlace = true;
            Log("shop: the Tengu shop sells the Flask of Speed Recipe (item %d, makes item %d) in recipe place %d, for %d coins", recipe, potion, i + 1, g_price);
        }
        return potion;
    }

    void* const g_ours[FUNCTIONS] = { reinterpret_cast<void*>(&Recipe), reinterpret_cast<void*>(&Potion) };

    // ── the save slot ─────────────────────────────────────────────────────────────────────

    struct Slot { int index; char name[NAME + 1]; unsigned long long time; };

    bool Current(Slot& s)
    {
        const char* const st = static_cast<const char*>(Va(PROFILES));
        if (!Readable(st, P_SLOT + 4) || !Readable(st + P_PROFILE, H_TIME + 8)) return false;
        s.index = *reinterpret_cast<const int*>(st + P_SLOT);
        if (s.index < 0 || s.index >= SLOTS) return false;
        const char* const h = st + P_PROFILE;
        if (*reinterpret_cast<const uint32_t*>(h + H_EMPTY) != 0) return false;
        for (int i = 0; i <= NAME; i++)
        {
            const char c = i < NAME ? h[H_NAME + i] : 0;
            s.name[i] = c == '\t' || c == '\r' || c == '\n' ? ' ' : c;
            if (!c) break;
        }
        s.name[NAME] = 0;
        s.time = *reinterpret_cast<const unsigned long long*>(h + H_TIME);
        return true;
    }

    bool FilePath(wchar_t* path, DWORD room, const wchar_t* name)
    {
        const DWORD n = GetEnvironmentVariableW(L"USERPROFILE", path, room);
        if (!n || n >= room) return false;
        return swprintf_s(path + n, room - n, L"\\Saved Games\\Eidos\\Mini Ninjas\\%s", name) > 0;
    }

    // One line: slot <tab> name <tab> time <tab> item. False: a comment, or not such a line.
    bool Parse(char* line, int& slot, const char*& name, unsigned long long& time, const char*& item)
    {
        if (line[0] == '#') return false;
        char* t1 = strchr(line, '\t');
        if (!t1) return false;
        char* t2 = strchr(t1 + 1, '\t');
        if (!t2) return false;
        char* t3 = strchr(t2 + 1, '\t');
        if (!t3) return false;
        *t1 = *t2 = *t3 = 0;
        char* end = t3 + 1 + strcspn(t3 + 1, "\r\n");
        *end = 0;
        slot = atoi(line);
        name = t1 + 1;
        time = _strtoui64(t2 + 1, nullptr, 10);
        item = t3 + 1;
        return true;
    }

    constexpr int LINES = 64, LINE = 160;
}

// The game adds `count` of one of our kinds past 91 to `inv` (kinds.cpp's AddItem). The Tengu shop's recipe has no stack
// before it is bought: one is made now, as the C# side makes them (Console/FlaskItems.cs Ready). On the game's thread.
void ShopBefore(char* inv, int kind)
{
    if (kind <= 0 || kind != FlaskKindOf(5) || !g_game[S_RECIPE] || !Readable(inv, I_LIST + MOST_STACKS * 4)) return;
    const int n = *reinterpret_cast<int*>(inv + I_COUNT);
    if (n < 1 || n >= MOST_STACKS) return;
    char** const list = reinterpret_cast<char**>(inv + I_LIST);
    char* player = nullptr;
    for (int i = 0; i < n; i++)
    {
        char* const st = list[i];
        if (!st || !Readable(st, STACK)) continue;
        if (*reinterpret_cast<int*>(st + S_KIND) == kind) return;          // there is one
        if (!player) player = *reinterpret_cast<char**>(st + S_PLAYER);
    }
    if (!player) { Log("shop: no player found in the inventory: the recipe can't be made"); return; }
    char* const st = reinterpret_cast<char*(__cdecl*)(int)>(Va(FN_NEW))(STACK);
    if (!st) return;
    reinterpret_cast<void*(__thiscall*)(char*, int, char*)>(Va(FN_STACK))(st, kind, player);
    if ((reinterpret_cast<int(__thiscall*)(char*)>(Va(FN_MAKE))(st) & 0xff) == 0 || !*reinterpret_cast<void**>(st + S_ITEM))
    {
        reinterpret_cast<void(__cdecl*)(char*)>(Va(FN_DELETE))(st);
        Log("shop: the game would not make the recipe's item (item %d)", kind);
        return;
    }
    list[n] = st;
    *reinterpret_cast<int*>(inv + I_COUNT) = n + 1;
    Log("shop: the Flask of Speed Recipe's stack is made (item %d, stack %d of the inventory)", kind, n);
}

// ... and after: `added` of them went in. The recipe: kept with the save slot.
void ShopAfter(char* inv, int kind, int added)
{
    (void)inv;
    if (added <= 0 || kind <= 0 || kind != FlaskKindOf(5) || !g_game[S_RECIPE]) return;
    InterlockedIncrement(&g_sold);
    if (mn_shop_bought() == 1) return;                  // (given again in a new level: kept already)
    mn_shop_keep(1);
}

int __cdecl mn_shop_setup(int price)
{
    if (price > 0) g_price = price;
    return 1;
}

void* __cdecl mn_shop_function(int which) { return which >= 0 && which < FUNCTIONS ? g_ours[which] : nullptr; }

void __cdecl mn_shop_game(int which, void* game) { if (which >= 0 && which < FUNCTIONS) g_game[which] = game; }

int __cdecl mn_shop_sold() { return static_cast<int>(g_sold); }

void __cdecl mn_shop_forget() { g_saidPlace = g_saidFull = false; }

int __cdecl mn_shop_bought()
{
    Slot s;
    if (!Current(s)) return -1;
    wchar_t path[MAX_PATH];
    if (!FilePath(path, MAX_PATH, L"mod_shop.txt")) return 0;
    FILE* f = nullptr;
    if (_wfopen_s(&f, path, L"rb") || !f) return 0;
    int result = 0;
    char line[LINE];
    while (fgets(line, sizeof line, f))
    {
        int slot; const char* name; unsigned long long time; const char* item;
        if (!Parse(line, slot, name, time, item) || slot != s.index || strcmp(item, ITEM)) continue;
        if (strcmp(name, s.name)) { Log("shop: save slot %d was \"%s\" when the recipe was bought, \"%s\" now: not its", slot + 1, name, s.name); continue; }
        if (s.time < time) { Log("shop: save slot %d has played %llu, %llu when the recipe was bought: begun anew or not saved since, not its", slot + 1, s.time, time); continue; }
        result = 1;
    }
    fclose(f);
    return result;
}

void __cdecl mn_shop_keep(int owned)
{
    Slot s;
    if (!Current(s)) { Log("shop: no save slot chosen: the recipe is not kept"); return; }
    wchar_t path[MAX_PATH], temp[MAX_PATH];
    if (!FilePath(path, MAX_PATH, L"mod_shop.txt") || !FilePath(temp, MAX_PATH, L"mod_shop.txt.new")) return;
    // what is there, without this slot's line for the recipe
    static char lines[LINES][LINE];
    int count = 0;
    FILE* f = nullptr;
    if (!_wfopen_s(&f, path, L"rb") && f)
    {
        char line[LINE];
        while (count < LINES && fgets(line, sizeof line, f))
        {
            char copy[LINE];
            memcpy(copy, line, sizeof copy);
            int slot; const char* name; unsigned long long time; const char* item;
            if (!Parse(copy, slot, name, time, item)) continue;
            if (slot == s.index && !strcmp(item, ITEM)) continue;
            sprintf_s(lines[count++], LINE, "%d\t%s\t%llu\t%s", slot, name, time, item);
        }
        fclose(f);
    }
    if (owned && count < LINES) sprintf_s(lines[count++], LINE, "%d\t%s\t%llu\t%s", s.index, s.name, s.time, ITEM);
    FILE* o = nullptr;
    if (_wfopen_s(&o, temp, L"wb") || !o) { Log("shop: mod_shop.txt beside the saves could not be written: the recipe is kept until the game is closed"); return; }
    fputs("# Bought at the Tengu shop with the Magic Mod Launcher's built-in mods, per save slot: slot, its name, its playing time then, the item\r\n", o);
    for (int i = 0; i < count; i++) { fputs(lines[i], o); fputs("\r\n", o); }
    const bool written = fclose(o) == 0;
    if (!written || !MoveFileExW(temp, path, MOVEFILE_REPLACE_EXISTING)) { Log("shop: mod_shop.txt could not be replaced (%lu)", GetLastError()); return; }
    Log(owned ? "shop: save slot %d (\"%s\") has the Flask of Speed Recipe from now on (mod_shop.txt beside the saves)"
              : "shop: save slot %d (\"%s\") no longer has the Flask of Speed Recipe: the Tengu shop sells it again", s.index + 1, s.name);
}
