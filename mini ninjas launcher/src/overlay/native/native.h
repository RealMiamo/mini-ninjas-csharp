// The C++ part of the in-game console (the author 2026-12-20: new code that runs inside the game is C++).
//
// It is built into native/bin/mn_native.lib (build.cmd, started by Native.targets) and linked INTO MiniNinjasOverlay.dll:
// there is no extra file beside the game. The C# side calls it through Native.cs; every function it calls is listed here,
// and nothing else of it is seen from outside.
//
// Rules for this folder:
//   * 32 bit only, as the game is. Plain functions in and out (extern "C"), plain numbers and pointers, no exceptions.
//   * An address of the game is written as it stands in the shipped ninja.exe and goes through Va().
//   * The game's own functions are only called after the C# side has looked at their first bytes (shared/GameExe.cs).
#pragma once
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <stddef.h>
#include <stdint.h>
#include <limits.h>

struct V3 { float x, y, z; };

inline V3 operator+(V3 a, V3 b) { return { a.x + b.x, a.y + b.y, a.z + b.z }; }
inline V3 operator-(V3 a, V3 b) { return { a.x - b.x, a.y - b.y, a.z - b.z }; }
inline V3 operator*(V3 a, float k) { return { a.x * k, a.y * k, a.z * k }; }
inline float Dot(V3 a, V3 b) { return a.x * b.x + a.y * b.y + a.z * b.z; }
inline V3 Cross(V3 a, V3 b) { return { a.y * b.z - a.z * b.y, a.z * b.x - a.x * b.z, a.x * b.y - a.y * b.x }; }

// flask.cpp: which of our flasks a potion is (0 Strength, 1 Speed, 2 Ki, 3 Iron Skin), -1 = none of them
int FlaskOfPotion(const void* potion);
// flask.cpp: the item kind one of ours is in this level (0..3 the flasks, 4 Shadow Step, 5 the Flask of Speed Recipe); 0 = none
int FlaskKindOf(int which);

// shop.cpp: kinds.cpp's AddItem of one of our kinds, before (the Tengu shop's recipe gets its stack) and after (it is kept
// with the save slot). On the game's thread.
void ShopBefore(char* inv, int kind);
void ShopAfter(char* inv, int kind, int added);

// base.cpp
void* Va(uint32_t shippedAddress);
bool Readable(const void* at, size_t bytes);
void Log(const char* format, ...);

struct IDirect3DDevice9;
struct IDirect3DBaseTexture9;
struct Look;

// A model of ours, to be written the way a piece of the game's has its points (look.cpp).
struct LookIn
{
    const float* points;            // the model: x y z, normal x y z, u v for each point, in its own space
    int count;
    const uint16_t* numbers;
    int triangles;
    float place[3][4];              // the model's space -> the piece's: row r . (x, y, z, 1)
    const void* elements;           // how the piece writes its points: its D3DVERTEXELEMENT9 list, up to the end mark
    UINT strides[8];                // ... how far apart they are, in each stream (0 = not used)
    const uint8_t* from[8][3];      // ... and 3 of them, as they lie under the model (one point's bytes each)
    float part[3];                  // how much of each
    float bright;                   // the light the piece gets, times this
    float lift;                     // and of that light, how much comes from all around too
    float color;                    // the model's own color, in the place of the vertex color (0..1, grey)
};

// Where the shader of the draw being made reads its pictures and its tint (-1: not there).
struct LookStages { int diffuse, normal, normalDetail, specular, vsTint, psTint; };

// Somebody a snowball is thrown at. All zero = nobody was looked at yet.
struct Chase
{
    V3 feet, way;               // where they stood last, and how fast they go
    float up;                   // how far above that the ball is to go (set by whoever throws)
    float seen;                 // when (seconds, the game's clock, which a flight goes by)
    V3 speed;                   // what the ball was told last
    float told, turned, due;    // when that was; when it was looked at last; when it will be there
    int times;                  // how often they were seen
};

// What a draw of the game's tells about where things are, and the light for the puff. All in the world.
struct View
{
    float toScreen[4][4];       // a point of the world -> the screen, one row for each output
    float eye[4];
    float fog[4];               // the game's vFogSettings
    float fogColor[4];          // a = is there fog
    float ambient[4], light[4], lightFrom[4];
};

extern "C"
{
    // Once, before anything else. `base`: where ninja.exe is loaded.
    void __cdecl mn_start(intptr_t base, void(__cdecl* log)(const char*));

    // hit_sound.cpp: the sound an arrow makes when it hits. On the game's thread. `geom`: what is hit. 1 = played.
    int __cdecl mn_arrow_sound(int material, const V3* at, void* geom);

    // chase.cpp: a snowball goes for the one it was thrown at. On the game's thread.
    float __cdecl mn_throw(const V3* way, V3* speed);                           // the speed that brings it along `way`; the seconds it takes
    int __cdecl mn_chase_see(Chase* c, const V3* feet, float now);              // they are here now. 0 = they were put somewhere else
    void __cdecl mn_chase_aim(Chase* c, const V3* from, float now, V3* at, V3* speed);     // to where they will be
    int __cdecl mn_chase_turn(Chase* c, void* ball, const V3* at, float now);   // after a step of the flight, `at`: where it is. 1 = it bends
    int __cdecl mn_part_of(void* thing, void* actor);                           // 1 = the thing is a piece of them: head, armor, what they hold

    // dizzy.cpp: how long a snowball makes somebody dizzy. On the game's thread.
    void* __cdecl mn_dizzy_function();                                          // to be put in the place of the game's (0x6df020)
    void __cdecl mn_dizzy_start(void* game);                                    // the game's own, before that is done
    void __cdecl mn_dizzy_hit(void* actor, float seconds);                      // a snowball hits them now. Below 0: as long as the game does it
    float __cdecl mn_dizzy_own();                                               // how long that is, seconds; below 0 = nobody was seen yet

    // aim_view.cpp: the camera stays where it is while a snowball is aimed. On the game's thread.
    void* __cdecl mn_view_function();                                           // to be put in the place of the game's (0x62b840)
    void __cdecl mn_view_start(void* game);                                     // the game's own, before that is done
    void __cdecl mn_view_snow();                                                // in this frame a snowball is aimed

    // pickup.cpp: the ninja reaches down to the pile for a snowball.
    int __cdecl mn_pick_start(void* player, const V3* pile);                    // on the game's thread. 1 = they do; 0 = not now; -1 = they still do
    int __cdecl mn_pick_state(V3* hand);                                        // 0 = no, or broken off; 1 = reaching; 2 = has it, `hand`: where; 3 = over

    // puff.cpp: a puff of snow. Adding from any thread, drawing on the device's.
    void __cdecl mn_puff_add(const V3* at, const V3* normal);
    int __cdecl mn_puff_count();
    void __cdecl mn_puff_clear();
    int __cdecl mn_puff_draw(IDirect3DDevice9* device, const View* view);
    int __cdecl mn_puff_get(int which, V3* at, V3* up);                         // (only for the tests)

    // look.cpp: our models drawn by the game's own shaders, in the middle of its draws of a piece. On the device's thread.
    Look* __cdecl mn_look_make(IDirect3DDevice9* device, const LookIn* in, const char** why);  // null: `why` says why not
    int __cdecl mn_look_draw(IDirect3DDevice9* device, Look* look, IDirect3DBaseTexture9* picture, const LookStages* stages, void* draw);   // 1 = drawn
    void __cdecl mn_look_free(Look* look);

    // float.cpp: a thing just picked up floats above the player (the game's 0x6141c0). Where the game puts it is kept.
    void* __cdecl mn_float_function();                                          // to be put in the place of the game's (0x6141c0)
    void __cdecl mn_float_start(void* game);                                    // the game's own, before that is done
    void* __cdecl mn_float_at(const float* m);                                  // a draw placed by these 12 numbers (3 rows, then where): the thing floated there, or null
    int __cdecl mn_float_where(void* thing, V3* at, float* scale);              // where it was put last, how grown; how long ago (ms), -1: not lately
    int __cdecl mn_float_told(float* nearest, int* how);                        // draws found floating since the last ask; `nearest`: the nearest of any (cm); `how`[3]: where it was put / turned and grown the same / grown the same

    // drink.cpp: a potion is drunk from its own model, not the Healing Potion's (Vanilla Enhanced). On the game's thread.
    void* __cdecl mn_drink_function();                                          // to be put in the place of the game's (0x5bfcf0)
    void __cdecl mn_drink_start(void* game);                                    // the game's own, before that is done
    void __cdecl mn_drink_forget();                                             // the level is gone, and what was made in it
    void __cdecl mn_drink_ready();                                              // a moment into a level (game thread): its Flask of Speed model looked for
    void __cdecl mn_drink_sorts(int on);                                        // 1 = Vanilla Enhanced's potions each from their own (else only the Flask of Speed's)

    // flask.cpp: the Flasks of Strength, Speed, Ki and Iron Skin are drunk, Shadow Step is taken (built-in mods). On the game's thread.
    int __cdecl mn_flask_setup();                                               // first: 1 = the game's code is the one this is made for
    void* __cdecl mn_flask_function(int which);                                 // ours for the game's: 0 use an item (0x5dbad0), 1 the potions' step (0x5ca550), 2..4 the blows (0x5d5100, 0x5d5770, 0x5d5950),
                                                                                // 5 use from the bag (0x5db870), 6 may it be used (0x5cfc20), 7 the hitpoints change (0x60c3c0),
                                                                                // 8..11 the item directory's lookups: kind of a thing (0x61cd50), of a template (0x61cdb0), use (0x61ce50), name (0x61cf30)
    void __cdecl mn_flask_game(int which, void* game);                          // the game's own, before that is done
    void __cdecl mn_flask_kind(int which, int kind);                            // 0..3 the flasks, 4 Shadow Step, 5 the Flask of Speed Recipe: the item kind it is in this level; 0 = none
    void __cdecl mn_flask_percent(int which, float percent);                    // 0 Strength: more damage; 1 Speed: faster; 2 Ki: of the meter a second; 3 Iron Skin: less damage; 4 Shadow Step: meters
    float __cdecl mn_flask_strength(void* player);                              // their damage is times this now (1 = no flask)
    int __cdecl mn_flask_working(int which);                                    // 1 = somebody's works now
    void __cdecl mn_flask_forget();                                             // the level is gone, and what was made in it

    // pages.cpp: pages of the item scroll and of the recipe scroll. On the game's thread, but for wheel and info.
    int __cdecl mn_pages_setup();                                               // first: the inventory screen's slots; 1 = done
    void* __cdecl mn_pages_function(int which);                                 // ours for the game's: 0 a place in the bag (0x60b650), 1 the item scroll's builder (0x64fb70), 2 the recipe scroll's (0x650350)
    void __cdecl mn_pages_game(int which, void* game);                          // the game's own, before that is done
    int __cdecl mn_pages_wheel(int turned);                                     // the mouse wheel turned (DirectInput's z): 1 = it turns a page, the game should not have it
    int __cdecl mn_pages_info(int* itemPage, int* itemPages, int* recipePage, int* recipePages);   // 1 = a scroll is on the screen
    void __cdecl mn_pages_rebuild();                                            // an item's picture changed: the scrolls on the screen are built again, at the screen's next step

    // kinds.cpp: item kinds past the game's 92, in every level.
    int __cdecl mn_kinds_setup();                                               // first, at the start: 1 = the item directories made from now on have room for ours
    void* __cdecl mn_kinds_function(int which);                                 // ours for the game's: 0 AddItem (0x60a610), 1 InitItem (0x64a200), 2..6 the picture getters (0x64b570, 0x64b5a0, 0x64b5d0, 0x64b600, 0x64b630)
    void __cdecl mn_kinds_game(int which, void* game);                          // the game's own, before that is done
    int __cdecl mn_kinds_first();                                               // the first of our kinds (92), 0 = none: the free kinds of each level
    void* __cdecl mn_kinds_picture_row(void* converter, int kind);              // the row of a kind's pictures (0x28: valid, 5 sprites, 4 texts): the game's, or ours past its kinds

    // picture.cpp: an item picture of our own, in a sprite of the game's screen of its own.
    void* __cdecl mn_picture_texture(void* device, const void* bgra, int side, int levels);    // the render thread: a texture of ours (A8R8G8B8, managed), its smaller sizes made; null = none
    void __cdecl mn_picture_release(void* texture);                             // the render thread: one that could not be given to the game
    int __cdecl mn_picture_sprite(void* screen, void* texture, int like, int slot, int* id);  // the game's thread: the texture into the game's texture manager (its from now on) and a sprite of the screen for it, made as sprite `like` is; slot = the one it had (-1 = none); the sprite, -1 = none (the log says why)
    int __cdecl mn_picture_alive(void* screen, int sprite, int id, void* texture);            // 1 = that sprite still shows that texture

    // shop.cpp: the Tengu shop sells the Flask of Speed Recipe, kept per save slot. On the game's thread.
    int __cdecl mn_shop_setup(int price);                                       // first: its price in coins; 1 = done
    void* __cdecl mn_shop_function(int which);                                  // ours for the game's: 0 GetPotionRecipe (0x627c50), 1 GetPotionType (0x627ec0)
    void __cdecl mn_shop_game(int which, void* game);                           // the game's own, before that is done
    int __cdecl mn_shop_bought();                                               // 1 = the save slot being played has bought it; 0 = not; -1 = no slot chosen
    void __cdecl mn_shop_keep(int owned);                                       // the save slot being played has it (1) or not (0) from now on
    int __cdecl mn_shop_sold();                                                 // how many times one went in: the C# side takes a new stack over when it changes
    void __cdecl mn_shop_forget();                                              // a new level

    // screenshot.cpp
    int __cdecl mn_screenshot(void* device, const wchar_t* path);              // the bound render target now, written as a .png on a thread of its own; 0 = being written, < 0 = not read
}
