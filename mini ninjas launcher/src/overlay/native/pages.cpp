// Pages of the item scroll and of the recipe scroll (the author 2026-12-22: "once we have those 3 we have 1 too manny items in
// the scroll inventory so well need a way too scroll frouh pages of the items can you add that?"). On whenever one of the
// launcher's item mods is (Console/InventoryPages.cs).
//
// THE BAG (ZNinjaSpatialInventory, the inventory +0x28c): its width and height (8 x 3), how many, then { stack, x, y }
// each, at most 150. The item scroll (ZItemInventoryDisplay, class 0x79cfd4) has 24 cells (m_aSlots, vectorS<ZSlot,24>):
// its builder (0x64fb70, fastcall (scroll)) clears them and puts each stack of the bag in cell y x width + x. 24 is all
// it can ever have, so the bag stays one page of 8 x 3, the page shown. The stacks of the other pages are kept here,
// each with the place it had on its page, and swapped in when the page is turned.
//
// A FULL PAGE. The game looks for a place for a stack (0x60b650, thiscall (bag, size, int* x, int* y) -> bool) when the
// stack gets its first one (0x60a560); none, and the pickup is refused. Ours then says yes, with a place outside the bag
// (-1000): the game's own put-in (0x60b740) refuses that place, the count is added all the same, and the stack waits out
// of the bag until the scroll is built, when it goes onto the first page with room. (The game's sort, 0x60b7b0, checks
// the place it is given and leaves such a stack out too.)
//
// TURNING. The inventory screen (ZInventoryDisplay, class 0x79cbf0) steps its mouse in its slot 4 (0x649e00, fastcall)
// on the game's thread: the pages are turned there, by the mouse wheel (from the overlay's DirectInput hook) over the
// scroll, or by PgUp / PgDn, and the scroll is built anew (its slot 6). Its 11 parts are at +0x118c; the mouse at +0x35c,
// plus the pan +0x1160; which part it is over, each part's slot 4 says (0x64c6d0, thiscall (part, float[2]) -> bool).
// Not while something is dragged (+0x1148) or the screen asks a question (+0x1168, +0x1169).
//
// RECIPES (ZRecipesInventoryDisplay, class 0x79d07c): its builder (0x650350, fastcall) shows the stacks of category 4
// (stack +0x10), in the list's order, at most 8 (vectorS<...,8>). With more, the ones not on the page shown have another
// category for that one call.
//
// BUILT AGAIN (a page turned, an item's picture changed): its builder (slot 6) puts every picture at (0, 0) of the screen,
// and slot 10 (0x64dc90 the items', 0x64ef20 the recipes') puts them in their places -- the game calls the two together;
// the first build had only the first (the author 12-22: "sometimes show inventory items in the top left").
//
// THE RECIPE UNDER THE MOUSE (slot 5, 0x64f370, from the screen's mouse) cuts the scroll's area into columns x 2 (the
// builder sets columns = recipes / 2, rounded down) and asserts -- int3, the game goes down -- when the cell is not a
// recipe: with ONE recipe there are 0 columns (the author 12-22: "game died after i scrolled a few times": page 2 had 1), and
// with an odd number the last one can't be reached. Ours: in that area, the recipe whose picture is nearest.
//
// THE RECIPE PAGES: 8 on each, the rest on the last (9 = 8 + 1), none on two pages (the author 12-22: "flaming oil postion
// recepie is listed twice its listed on second page too": a page of 1 was made 2 by showing the one before it again;
// then, split evenly, "recepie has pulled recepies from page 1 too put on page 2 so page 1 isnt filled anymore"). A page
// of 1 or of an odd number is safe now: the mouse test is ours; after the build its columns (+0x17e8, the game's
// count / 2) are made count / 2 rounded UP and the chosen recipe (+0x17e4, kept by the build) stays on the page; the
// arrow keys' move (slot 14, 0x64cdd0) is not let past the last recipe.
//
// WHICH SCROLL the wheel turns (the author 12-22: "scroll only worked on a part of the scroll"): the game's own test (slot 4)
// is the list's rectangle, smaller than the scroll's picture. Ours: over it, else the nearer of the two, wherever the
// mouse is (the author 12-22: "now i cant scroll items anymore": on the item scroll's picture, outside its list and more than
// half its height away, the wheel went to the recipes). Over the item scroll it is always the items, also with one page (the author 12-22: "Scrolling up and
// down with mouse whell doesent work on the item part of the inventory where all the postions are": the items had one
// page, everything fit, and the wheel over them turned the recipes). The item scroll gets a page 2 when the bag is full.
//
// SAVES hold the bag as it is, the page shown; the stacks of the other pages are saved too, out of the bag, and come
// back onto a page the next time the scroll is built.
#include "native.h"
#include <string.h>

namespace
{
    constexpr uint32_t VIEW_VT = 0x79cbf0, ITEMS_VT = 0x79cfd4, RECIPES_VT = 0x79d07c;
    constexpr uint32_t VIEW_MOUSE = 0x649e00, ITEMS_DRAW = 0x64d9e0, RECIPES_DRAW = 0x64eb70;
    constexpr int MOUSE_SLOT = 4, DRAW_SLOT = 1, OVER_SLOT = 4, BUILD_SLOT = 6, PLACE_SLOT = 10, AT_SLOT = 5;
    constexpr uint32_t ITEMS_PLACE = 0x64dc90, RECIPES_PLACE = 0x64ef20, RECIPE_AT = 0x64f370;
    constexpr int A_X = 4, A_Y = 8, A_W = 0xc, A_H = 0x10;                     // a part's place and size
    constexpr int R_COUNT = 0x164, R_ENTRIES = 0x168, R_ENTRY = 0x128, R_AT = 8, R_CELL = 0x17d8, R_CHOSEN = 0x17e4, R_ROWS = 0x17e8;
    constexpr int MOVE_SLOT = 14;
    constexpr uint32_t RECIPE_MOVE = 0x64cdd0;                                  // the recipe scroll's arrow keys, thiscall (scroll, way) -> moved
    constexpr int V_PARTS = 0x118c, PARTS = 11, V_MOUSE = 0x35c, V_PAN = 0x1160, V_DRAGGED = 0x1148, V_ASKING = 0x1168;
    constexpr int D_PLAYER = 0x38, D_BAG = 0x5108;
    constexpr int P_INVENTORY = 0x10f8c;
    constexpr int I_COUNT = 0x30, I_LIST = 0x34, I_BAG = 0x28c, MOST = 150;
    constexpr int B_WIDE = 0, B_TALL = 1, B_COUNT = 2, B_FIRST = 3;     // the bag, in ints; then 3 a stack
    constexpr int S_SIZE = 0xc, S_KIND = 0x10, STACK = 0x28;
    constexpr uint32_t BAG_IN = 0x60b740, WIDE = 0x61cc90, TALL = 0x61ccf0;
    constexpr int RECIPE = 4, RECIPE_SLOTS = 8, HIDDEN = 0x4e;
    constexpr int AWAY = -1000, PAGES = 10;
    constexpr DWORD SHOWN = 300;                    // ms: drawn as lately as this, it is on the screen

    // our detours, as mn_pages_function numbers them
    enum { P_FIND, P_ITEMS, P_RECIPES, FUNCTIONS };
    void* g_game[FUNCTIONS];

    using Thin = void(__fastcall*)(char*);
    using DrawFn = void(__fastcall*)(char*, void*, void*, void*);
    using AtFn = uint32_t(__fastcall*)(char*, void*, const float*, float*);
    AtFn g_recipeAt;                // the game's, kept (ours does not call it)
    using MoveFn = uint32_t(__fastcall*)(char*, void*, int);
    MoveFn g_recipeMove;
    bool g_placeItems, g_placeRecipes;  // their slot 10 is the game's
    using FindFn = uint32_t(__fastcall*)(char*, void*, int, int*, int*);
    Thin g_mouse;
    DrawFn g_itemsDraw, g_recipesDraw;

    struct Away { char* stack; int page, x, y; };
    Away g_away[MOST];              // the stacks of the pages not shown (only on the game's thread)
    int g_aways;
    int g_page;                     // the page the bag is
    char* g_bag;                    // the bag these are of
    char* g_items;                  // the item scroll, as last built
    char* g_recipes;
    volatile LONG g_itemPages = 1, g_itemPage, g_recipePages = 1, g_recipePage;
    volatile LONG g_wheel;          // from the overlay's thread
    volatile LONG g_over;           // 1 the items, 2 the recipes: the mouse is over it
    volatile LONG g_itemsAt, g_recipesAt, g_viewAt;
    volatile LONG g_rebuild;        // an item's picture changed (the scrolls keep the pictures they were built with)
    bool g_on, g_pgUp, g_pgDown;
    bool g_saidFull, g_saidLost, g_saidSteps, g_saidWhere, g_saidNone, g_saidAt, g_saidOnePage;
    int g_saidStacks = -1, g_saidCells = -1, g_saidPages = -1, g_saidAways = -1;
    DWORD g_stepsFrom;
    int g_steps;

    int Wide(int size) { return reinterpret_cast<int(__stdcall*)(int)>(Va(WIDE))(size); }
    int Tall(int size) { return reinterpret_cast<int(__stdcall*)(int)>(Va(TALL))(size); }
    int Clamp(int v, int lo, int hi) { return v < lo ? lo : v > hi ? hi : v; }
    char* At(const int* b, int i) { return reinterpret_cast<char*>(static_cast<uintptr_t>(static_cast<uint32_t>(b[B_FIRST + i * 3]))); }

    bool BagOk(const char* bag)
    {
        if (!bag || !Readable(bag, (B_FIRST + MOST * 3) * 4)) return false;
        const int* b = reinterpret_cast<const int*>(bag);
        return b[B_WIDE] > 0 && b[B_WIDE] <= 32 && b[B_TALL] > 0 && b[B_TALL] <= 32 && b[B_COUNT] >= 0 && b[B_COUNT] <= MOST;
    }

    bool Listed(const char* inv, const char* st)
    {
        const int n = Clamp(*reinterpret_cast<const int*>(inv + I_COUNT), 0, MOST);
        for (int i = 0; i < n; i++)
            if (reinterpret_cast<char* const*>(inv + I_LIST)[i] == st) return true;
        return false;
    }

    bool InBag(const int* b, const char* st)
    {
        for (int i = 0; i < b[B_COUNT]; i++)
            if (At(b, i) == st) return true;
        return false;
    }

    int Aside(const char* st)
    {
        for (int i = 0; i < g_aways; i++)
            if (g_away[i].stack == st) return i;
        return -1;
    }

    bool BagIn(char* bag, char* st, int x, int y)
    {
        return (reinterpret_cast<uint32_t(__thiscall*)(char*, char*, int, int)>(Va(BAG_IN))(bag, st, x, y) & 0xff) != 0;
    }

    // Within the page, and over none of its stacks
    bool Free(int page, int x, int y, int w, int h, int wide, int tall)
    {
        if (x < 0 || y < 0 || x + w > wide || y + h > tall) return false;
        for (int i = 0; i < g_aways; i++)
        {
            const Away& a = g_away[i];
            if (a.page != page) continue;
            const int size = *reinterpret_cast<const int*>(a.stack + S_SIZE), aw = Wide(size), ah = Tall(size);
            if (x < a.x + aw && a.x < x + w && y < a.y + ah && a.y < y + h) return false;
        }
        return true;
    }

    // A place on a page not shown: the first with room, the game's order (across, then down each column)
    bool PutAway(char* st, int wide, int tall)
    {
        if (g_aways >= MOST) return false;
        const int size = *reinterpret_cast<const int*>(st + S_SIZE), w = Wide(size), h = Tall(size);
        for (int p = 0; p < PAGES; p++)
        {
            if (p == g_page) continue;
            for (int x = 0; x <= wide - w; x++)
                for (int y = 0; y <= tall - h; y++)
                    if (Free(p, x, y, w, h, wide, tall)) { g_away[g_aways++] = Away{ st, p, x, y }; return true; }
        }
        return false;
    }

    // The bag and the other pages, as the inventory is now. On the game's thread.
    void Tidy(char* bag)
    {
        if (bag != g_bag) { g_bag = bag; g_aways = 0; g_page = 0; }
        char* const inv = bag - I_BAG;
        if (!Readable(inv, I_LIST + MOST * 4)) return;
        const int* const b = reinterpret_cast<const int*>(bag);
        // gone, used up, or back in the bag (the game sorted it): not aside any more
        for (int i = 0; i < g_aways;)
        {
            char* const st = g_away[i].stack;
            if (!Listed(inv, st) || !Readable(st, STACK) || *reinterpret_cast<int*>(st) <= 0 || InBag(b, st)) g_away[i] = g_away[--g_aways];
            else i++;
        }
        // in neither: on the page shown if it has room, else on the first that has
        const int n = Clamp(*reinterpret_cast<const int*>(inv + I_COUNT), 0, MOST);
        for (int i = 0; i < n; i++)
        {
            char* const st = reinterpret_cast<char**>(inv + I_LIST)[i];
            if (!st || !Readable(st, STACK) || *reinterpret_cast<int*>(st + S_SIZE) == 0 || *reinterpret_cast<int*>(st) <= 0
                || InBag(b, st) || Aside(st) >= 0) continue;
            int x = -1, y = -1;
            if ((reinterpret_cast<FindFn>(g_game[P_FIND])(bag, nullptr, *reinterpret_cast<int*>(st + S_SIZE), &x, &y) & 0xff) && BagIn(bag, st, x, y))
                continue;
            if (PutAway(st, b[B_WIDE], b[B_TALL]))
                Log("pages: a stack of item %d goes on page %d", *reinterpret_cast<int*>(st + 8), g_away[g_aways - 1].page + 1);
            else if (!g_saidLost) { g_saidLost = true; Log("pages: no page has room for a stack of item %d", *reinterpret_cast<int*>(st + 8)); }
        }
        int last = g_page;
        for (int i = 0; i < g_aways; i++)
            if (g_away[i].page > last) last = g_away[i].page;
        g_itemPages = last + 1;
        g_itemPage = g_page;
        // how full the page shown is (said when it changes)
        int cells = 0;
        for (int i = 0; i < b[B_COUNT]; i++)
        {
            const char* const st = At(b, i);
            if (st && Readable(st, STACK)) { const int size = *reinterpret_cast<const int*>(st + S_SIZE); cells += Wide(size) * Tall(size); }
        }
        if (b[B_COUNT] != g_saidStacks || cells != g_saidCells || g_itemPages != g_saidPages || g_aways != g_saidAways)
        {
            g_saidStacks = b[B_COUNT]; g_saidCells = cells; g_saidPages = g_itemPages; g_saidAways = g_aways;
            Log("pages: item page %d of %d holds %d stacks in %d of its %d x %d cells; %d more on the other pages",
                g_page + 1, static_cast<int>(g_itemPages), b[B_COUNT], cells, b[B_WIDE], b[B_TALL], g_aways);
        }
    }

    bool Is(const char* part, uint32_t vt) { return part && Readable(part, 8) && *reinterpret_cast<const uintptr_t*>(part) == reinterpret_cast<uintptr_t>(Va(vt)); }

    // Built again, and its pictures put in their places, as the game does (its pan +0x14 is the one it had)
    void Build(char* part)
    {
        uintptr_t* const vt = *reinterpret_cast<uintptr_t**>(part);
        reinterpret_cast<Thin>(vt[BUILD_SLOT])(part);
        if ((Is(part, ITEMS_VT) && g_placeItems) || (Is(part, RECIPES_VT) && g_placeRecipes)) reinterpret_cast<Thin>(vt[PLACE_SLOT])(part);
    }

    float F(const char* p, int at) { return *reinterpret_cast<const float*>(p + at); }

    // How far the point is from the part's rectangle (0 = in it)
    float Gap(const char* part, const float pt[2])
    {
        const float x = F(part, A_X), y = F(part, A_Y), w = F(part, A_W), h = F(part, A_H);
        const float dx = pt[0] < x ? x - pt[0] : pt[0] > x + w ? pt[0] - (x + w) : 0.f;
        const float dy = pt[1] < y ? y - pt[1] : pt[1] > y + h ? pt[1] - (y + h) : 0.f;
        return dx > dy ? dx : dy;
    }

    void TurnItems(int step)
    {
        char* const d = g_items;
        if (!Is(d, ITEMS_VT) || !Readable(d, D_BAG + 4)) return;
        char* const bag = *reinterpret_cast<char**>(d + D_BAG);
        if (!BagOk(bag)) return;
        Tidy(bag);
        const int pages = g_itemPages;
        if (pages <= 1)
        {
            if (!g_saidOnePage) { g_saidOnePage = true; Log("pages: the wheel is over the item scroll, which has one page (everything in the bag fits on it; a full bag gets a page 2)"); }
            return;
        }
        const int to = ((g_page + step) % pages + pages) % pages;
        int* const b = reinterpret_cast<int*>(bag);
        if (to == g_page || g_aways + b[B_COUNT] > MOST) return;
        // the page shown goes aside, as it lies; the other comes into the bag
        for (int i = 0; i < b[B_COUNT]; i++) g_away[g_aways++] = Away{ At(b, i), g_page, b[B_FIRST + i * 3 + 1], b[B_FIRST + i * 3 + 2] };
        b[B_COUNT] = 0;
        for (int i = 0; i < g_aways;)
        {
            if (g_away[i].page != to) { i++; continue; }
            BagIn(bag, g_away[i].stack, g_away[i].x, g_away[i].y);
            g_away[i] = g_away[--g_aways];
        }
        g_page = to;
        g_itemPage = to;
        Build(d);
        Log("pages: the item scroll shows page %d of %d", to + 1, pages);
    }

    void TurnRecipes(int step)
    {
        char* const d = g_recipes;
        const int pages = g_recipePages;
        if (!Is(d, RECIPES_VT) || pages <= 1) return;
        g_recipePage = ((g_recipePage + step) % pages + pages) % pages;
        Build(d);
        Log("pages: the recipe scroll shows page %d of %d", g_recipePage + 1, pages);
    }

    bool Over(char* part, float pt[2])
    {
        return (reinterpret_cast<uint32_t(__thiscall*)(char*, float*)>((*reinterpret_cast<uintptr_t**>(part))[OVER_SLOT])(part, pt) & 0xff) != 0;
    }

    bool Down(int vk) { return (GetAsyncKeyState(vk) & 0x8000) != 0; }

    void Turn(char* view)
    {
        if (!Readable(view, V_PARTS + PARTS * 4) || !Readable(view, V_PAN + 8)) return;
        g_viewAt = static_cast<LONG>(GetTickCount());
        const DWORD now = GetTickCount();
        if (!g_saidSteps)
        {
            if (!g_stepsFrom) g_stepsFrom = now;
            if (++g_steps >= 2 && now - g_stepsFrom >= 2000)
            {
                g_saidSteps = true;
                Log("pages: the inventory screen steps %.0f times a second", g_steps * 1000.0 / (now - g_stepsFrom));
            }
        }
        float pt[2] = { *reinterpret_cast<float*>(view + V_MOUSE) + *reinterpret_cast<float*>(view + V_PAN),
                        *reinterpret_cast<float*>(view + V_MOUSE + 4) + *reinterpret_cast<float*>(view + V_PAN + 4) };
        LONG over = 0, nearest = 0;
        float best = 1e30f;
        char *items = nullptr, *recipes = nullptr;     // this screen's own
        for (int i = 0; i < PARTS; i++)
        {
            char* const p = *reinterpret_cast<char**>(view + V_PARTS + i * 4);
            const LONG kind = Is(p, ITEMS_VT) ? 1 : Is(p, RECIPES_VT) ? 2 : 0;
            if (!kind) continue;
            if (kind == 1) g_items = items = p;
            else g_recipes = recipes = p;
            if (Over(p, pt)) over = kind;
            const float gap = Gap(p, pt);
            if (gap < best) { best = gap; nearest = kind; }
        }
        if (!g_saidWhere && items && recipes)
        {
            g_saidWhere = true;
            Log("pages: the item scroll's list is at %.0f, %.0f, %.0f x %.0f; the recipe scroll's at %.0f, %.0f, %.0f x %.0f (the mouse %.0f, %.0f)",
                F(items, A_X), F(items, A_Y), F(items, A_W), F(items, A_H), F(recipes, A_X), F(recipes, A_Y), F(recipes, A_W), F(recipes, A_H), pt[0], pt[1]);
        }
        // the scroll it turns: the one it is over, or near; over neither, the only one with pages
        LONG target = over ? over : nearest;
        const bool itemPages = g_itemPages > 1, recipePages = g_recipePages > 1;
        if (!target && itemPages != recipePages) target = itemPages ? 1 : 2;
        g_over = target;
        const bool up = Down(VK_PRIOR), down = Down(VK_NEXT);
        int step = 0;
        if (up && !g_pgUp) step--;
        if (down && !g_pgDown) step++;
        g_pgUp = up;
        g_pgDown = down;
        const LONG wheel = InterlockedExchange(&g_wheel, 0);
        if (view[V_ASKING] || view[V_ASKING + 1] || *reinterpret_cast<void**>(view + V_DRAGGED)) return;
        if (g_rebuild && InterlockedExchange(&g_rebuild, 0))
        {
            if (items) Build(items);
            if (recipes) Build(recipes);
            Log("pages: the scrolls are built again (an item's picture changed)");
        }
        // the wheel towards you (below 0): the next page
        int turns = wheel / 120;
        if (wheel != 0 && turns == 0) turns = wheel > 0 ? 1 : -1;
        if (turns)
        {
            if (target == 2) TurnRecipes(-turns);
            else if (target == 1) TurnItems(-turns);
            else if (!g_saidNone) { g_saidNone = true; Log("pages: the wheel at %.0f, %.0f was over neither scroll", pt[0], pt[1]); }
        }
        if (step) { if (target == 2) TurnRecipes(step); else TurnItems(step); }
    }

    // ── the game's functions ────────────────────────────────────────────────────────────────

    // a place for a stack: none, and it is told to wait for a page
    uint32_t __fastcall Find(char* bag, void* edx, int size, int* x, int* y)
    {
        const uint32_t r = reinterpret_cast<FindFn>(g_game[P_FIND])(bag, edx, size, x, y);
        if ((r & 0xff) || !g_on || !x || !y) return r;
        *x = AWAY;
        *y = AWAY;
        if (!g_saidFull) { g_saidFull = true; Log("pages: the page of the bag is full: what comes now goes onto another page"); }
        return 1;
    }

    // the item scroll is built: the bag and the pages tidied first
    void __fastcall Items(char* d)
    {
        if (g_on && Readable(d, D_BAG + 4))
        {
            char* const bag = *reinterpret_cast<char**>(d + D_BAG);
            if (BagOk(bag)) Tidy(bag);
            g_items = d;
        }
        reinterpret_cast<Thin>(g_game[P_ITEMS])(d);
    }

    // the recipe scroll is built: only the page shown
    void __fastcall Recipes(char* d)
    {
        const Thin game = reinterpret_cast<Thin>(g_game[P_RECIPES]);
        char* const player = g_on && Readable(d, D_PLAYER + 4) ? *reinterpret_cast<char**>(d + D_PLAYER) : nullptr;
        char* const inv = player && Readable(player + P_INVENTORY, 4) ? *reinterpret_cast<char**>(player + P_INVENTORY) : nullptr;
        if (!inv || !Readable(inv, I_LIST + MOST * 4)) { game(d); return; }
        g_recipes = d;
        char* mine[MOST];
        int n = 0;
        const int count = Clamp(*reinterpret_cast<int*>(inv + I_COUNT), 0, MOST);
        for (int i = 0; i < count; i++)
        {
            char* const st = reinterpret_cast<char**>(inv + I_LIST)[i];
            if (st && Readable(st, STACK) && *reinterpret_cast<int*>(st + S_KIND) == RECIPE) mine[n++] = st;
        }
        const int pages = n > RECIPE_SLOTS ? (n + RECIPE_SLOTS - 1) / RECIPE_SLOTS : 1;
        if (g_recipePage >= pages) g_recipePage = 0;
        g_recipePages = pages;
        if (pages <= 1) { game(d); return; }
        const int from = g_recipePage * RECIPE_SLOTS;
        for (int i = 0; i < n; i++)
            if (i < from || i >= from + RECIPE_SLOTS) *reinterpret_cast<int*>(mine[i] + S_KIND) = HIDDEN;
        game(d);
        for (int i = 0; i < n; i++) *reinterpret_cast<int*>(mine[i] + S_KIND) = RECIPE;
        // a short page: all its columns for the arrow keys, and the chosen recipe one of it
        const int shown = *reinterpret_cast<int*>(d + R_COUNT);
        if (shown > 0 && shown <= RECIPE_SLOTS)
        {
            *reinterpret_cast<int*>(d + R_ROWS) = (shown + 1) / 2;
            int* const chosen = reinterpret_cast<int*>(d + R_CHOSEN);
            if (*chosen >= shown) *chosen = shown - 1;
        }
    }

    // the recipe scroll's arrow keys: never past the last recipe (an odd page's last column has one)
    uint32_t __fastcall RecipeMove(char* d, void* edx, int way)
    {
        int* const chosen = reinterpret_cast<int*>(d + R_CHOSEN);
        const int had = *chosen;
        const uint32_t moved = g_recipeMove(d, edx, way);
        if (*chosen >= *reinterpret_cast<const int*>(d + R_COUNT)) { *chosen = had; return 0; }
        return moved;
    }

    // slot 5 of the recipe scroll: the recipe under the mouse, thiscall (scroll, float pt[2], float out[2]) -> its entry,
    // 0 = none; ret 8. As the game's (0x64f370), but "none" where it would assert.
    uint32_t __fastcall RecipeAt(char* d, void*, const float* pt, float* out)
    {
        const int count = *reinterpret_cast<const int*>(d + R_COUNT);
        if (count <= 0) return 0;
        out[0] = out[1] = 0.f;
        if (count > RECIPE_SLOTS) return 0;
        const float* const first = reinterpret_cast<const float*>(d + R_ENTRIES + R_AT);
        const float* const last = reinterpret_cast<const float*>(d + R_ENTRIES + (count - 1) * R_ENTRY + R_AT);
        const float ox = F(d, A_X), oy = F(d, A_Y);
        const float right = ox + (last[0] - first[0]) + F(d, R_CELL), bottom = oy + (last[1] - first[1]) + F(d, R_CELL + 4);
        if (!(pt[0] > ox && pt[0] < right && pt[1] > oy && pt[1] < bottom)) return 0;
        // the recipe whose picture's middle is nearest (each picture is at the area's corner + its place - the first's)
        const float halfW = 0.5f * F(d, R_CELL), halfH = 0.5f * F(d, R_CELL + 4);
        int best = -1;
        float bestD = 1e30f;
        for (int i = 0; i < count; i++)
        {
            const float* const at = reinterpret_cast<const float*>(d + R_ENTRIES + i * R_ENTRY + R_AT);
            const float dx = pt[0] - (ox + at[0] - first[0] + halfW), dy = pt[1] - (oy + at[1] - first[1] + halfH);
            const float dd = dx * dx + dy * dy;
            if (dd < bestD) { bestD = dd; best = i; }
        }
        if (best >= 0) return reinterpret_cast<uint32_t>(d + R_ENTRIES + best * R_ENTRY);
        if (!g_saidAt) { g_saidAt = true; Log("pages: no recipe under the mouse in an area of %d recipes", count); }
        return 0;
    }

    // slot 4 of the inventory screen: its mouse, every step
    void __fastcall Mouse(char* view)
    {
        if (g_on) Turn(view);
        g_mouse(view);
    }

    void __fastcall ItemsDraw(char* d, void* edx, void* a, void* b)
    {
        g_itemsAt = static_cast<LONG>(GetTickCount());
        g_itemsDraw(d, edx, a, b);
    }

    void __fastcall RecipesDraw(char* d, void* edx, void* a, void* b)
    {
        g_recipesAt = static_cast<LONG>(GetTickCount());
        g_recipesDraw(d, edx, a, b);
    }

    // One slot of a class of the game, if it still has the game's function: ours in it, the game's kept
    template <typename Fn>
    bool Slot(uint32_t table, int slot, uint32_t game, void* ours, Fn& keep, const char* what)
    {
        uintptr_t* at = static_cast<uintptr_t*>(Va(table)) + slot;
        if (*at != reinterpret_cast<uintptr_t>(Va(game)))
        {
            Log("pages: slot %d of the %s's class is not the game's (0x%08x)", slot, what, static_cast<unsigned>(*at));
            return false;
        }
        keep = reinterpret_cast<Fn>(*at);
        DWORD old;
        if (!VirtualProtect(at, 4, PAGE_READWRITE, &old)) { Log("pages: the %s's class could not be changed", what); return false; }
        *at = reinterpret_cast<uintptr_t>(ours);
        VirtualProtect(at, 4, old, &old);
        return true;
    }

    bool Lately(LONG at) { return at != 0 && GetTickCount() - static_cast<DWORD>(at) < SHOWN; }

    // Is that slot of that class the game's function
    bool GameSlot(uint32_t table, int slot, uint32_t game) { return static_cast<uintptr_t*>(Va(table))[slot] == reinterpret_cast<uintptr_t>(Va(game)); }

    void* const g_ours[FUNCTIONS] = { reinterpret_cast<void*>(&Find), reinterpret_cast<void*>(&Items), reinterpret_cast<void*>(&Recipes) };
}

int __cdecl mn_pages_setup()
{
    if (g_on) return 1;
    // the inventory screen's mouse first: without it nothing can be turned
    if (!Slot(VIEW_VT, MOUSE_SLOT, VIEW_MOUSE, reinterpret_cast<void*>(&Mouse), g_mouse, "inventory screen")) return 0;
    Slot(ITEMS_VT, DRAW_SLOT, ITEMS_DRAW, reinterpret_cast<void*>(&ItemsDraw), g_itemsDraw, "item scroll");
    Slot(RECIPES_VT, DRAW_SLOT, RECIPES_DRAW, reinterpret_cast<void*>(&RecipesDraw), g_recipesDraw, "recipe scroll");
    // the recipe under the mouse: ours, or no pages of recipes (theirs would stop the game on a page of one)
    if (!Slot(RECIPES_VT, AT_SLOT, RECIPE_AT, reinterpret_cast<void*>(&RecipeAt), g_recipeAt, "recipe scroll")) return 0;
    Slot(RECIPES_VT, MOVE_SLOT, RECIPE_MOVE, reinterpret_cast<void*>(&RecipeMove), g_recipeMove, "recipe scroll");
    g_placeItems = GameSlot(ITEMS_VT, PLACE_SLOT, ITEMS_PLACE);
    g_placeRecipes = GameSlot(RECIPES_VT, PLACE_SLOT, RECIPES_PLACE);
    if (!g_placeItems || !g_placeRecipes) Log("pages: slot 10 of a scroll is not the game's: its pictures may stay in a corner when a page is turned");
    g_on = true;
    return 1;
}

void* __cdecl mn_pages_function(int which) { return which >= 0 && which < FUNCTIONS ? g_ours[which] : nullptr; }

void __cdecl mn_pages_game(int which, void* game) { if (which >= 0 && which < FUNCTIONS) g_game[which] = game; }

int __cdecl mn_pages_wheel(int turned)
{
    if (!g_on || !Lately(g_viewAt)) return 0;
    const LONG over = g_over;
    if (!((over == 1 && g_itemPages > 1) || (over == 2 && g_recipePages > 1))) return 0;
    InterlockedExchangeAdd(&g_wheel, turned);
    return 1;
}

void __cdecl mn_pages_rebuild() { InterlockedExchange(&g_rebuild, 1); }

int __cdecl mn_pages_info(int* itemPage, int* itemPages, int* recipePage, int* recipePages)
{
    *itemPage = g_itemPage;
    *itemPages = g_itemPages;
    *recipePage = g_recipePage;
    *recipePages = g_recipePages;
    return g_on && Lately(g_viewAt) && (Lately(g_itemsAt) || Lately(g_recipesAt)) ? 1 : 0;
}
