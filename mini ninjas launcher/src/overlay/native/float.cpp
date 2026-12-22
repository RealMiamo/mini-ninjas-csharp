// A thing just picked up floats above the player, turning, and then goes into the bag (the author 2026-12-21: "there is an effect
// where cherrybomb 3d model floats above the player when the player picks up snowballs. make that a snowball").
//
// The game's effect mover (effectmover.cpp) does that: every frame 0x6141c0, ECX = the mover, puts its thing (+0x34) 140 up
// from the mover's own place (+0x24), turned and grown or shrunk. What it floats is the item of the first stack of that kind
// in the bag, with that item's own model: for a snowball, a cherry bomb's (none of the bomb models we know, in her game).
// So here, in the place of that function, where it puts the thing is kept (the game's own 0x4f94d0 reads it back), and a
// draw of the game's can be told by where it stands: the one just there is the floating thing (WorldDraw.cs then draws a
// snowball in its place, when the thing is one of ours).
#include "native.h"
#include <math.h>

namespace
{
    constexpr uint32_t GET_PLACE = 0x4f94d0;        // a thing's place: 3 rows, then where it is (thiscall: rows, at)
    constexpr int MOVER_THING = 0x34, MOVER_ON = 0x3c, THING_NODE = 4;
    constexpr int KEPT = 8;                         // the last frames' places (the drawing is a frame or two behind)
    constexpr DWORD FRESH = 400;                    // ms: a place given longer ago is not looked at

    struct Placed { void* thing; float rows[9]; V3 at; DWORD tick; };

    void(__fastcall* g_game)(char*, void*);
    SRWLOCK g_lock = SRWLOCK_INIT;
    Placed g_kept[KEPT];
    int g_next, g_count;
    volatile DWORD g_newest;                        // when the last place was kept
    volatile LONG g_ever;
    // what was seen since mn_float_told was asked last (only on the device's thread)
    float g_nearest = 1e30f;
    int g_hits[3];

    // How far a piece of the floating thing can stand from where the game put the thing (cm). Its pieces hang off that point
    // each by its own offset, which grows and shrinks with it: a cherry bomb's ball and stalk 56 and 74 cm under it, at full
    // size (12-21 18:09: "the nearest draw 72 cm from there"; 60 was the most: a snowball while small, a cherry when big).
    constexpr float REACH = 250.f, REACH_GROWN = 150.f;

    float Scale(const float* r)
    {
        float s = 0;
        for (int k = 0; k < 9; k++) s += r[k] * r[k];
        return sqrtf(s / 3);
    }

    // Not turned at all (each number 0 or as big as it is grown): then many things look the same
    bool Unturned(const float* sorted, float size)
    {
        for (int k = 0; k < 9; k++)
        {
            const float a = fabsf(sorted[k]);
            if (a > size * 0.02f && fabsf(a - size) > size * 0.02f) return false;
        }
        return true;
    }

    void Sorted(const float* in, float* out)
    {
        for (int i = 0; i < 9; i++)
        {
            float v = in[i];
            int j = i;
            for (; j > 0 && out[j - 1] > v; j--) out[j] = out[j - 1];
            out[j] = v;
        }
    }

    void __fastcall Float(char* mover, void* edx)
    {
        g_game(mover, edx);
        if (!Readable(mover + MOVER_THING, MOVER_ON - MOVER_THING + 1) || !mover[MOVER_ON]) return;
        char* const thing = *reinterpret_cast<char**>(mover + MOVER_THING);
        if (!Readable(thing, THING_NODE + 4) || !Readable(*reinterpret_cast<void**>(thing + THING_NODE), 0x54)) return;
        Placed p{};
        p.thing = thing;
        reinterpret_cast<void(__thiscall*)(void*, float*, float*)>(Va(GET_PLACE))(thing, p.rows, &p.at.x);
        p.tick = GetTickCount();
        AcquireSRWLockExclusive(&g_lock);
        g_kept[g_next] = p;
        g_next = (g_next + 1) % KEPT;
        if (g_count < KEPT) g_count++;
        ReleaseSRWLockExclusive(&g_lock);
        g_newest = p.tick;
        g_ever = 1;
    }
}

void* __cdecl mn_float_function() { return reinterpret_cast<void*>(&Float); }

void __cdecl mn_float_start(void* game) { g_game = reinterpret_cast<void(__fastcall*)(char*, void*)>(game); }

void* __cdecl mn_float_at(const float* m)
{
    // (asked for every thing the game draws: nearly always nothing floats)
    if (!g_ever) return nullptr;
    const DWORD now = GetTickCount();
    if (now - g_newest > FRESH) return nullptr;
    const V3 at{ m[9], m[10], m[11] };
    float mine[9] = {};
    bool sorted = false;
    void* found = nullptr;
    int how = 0;
    AcquireSRWLockShared(&g_lock);
    for (int i = 0; i < g_count && !found; i++)
    {
        const Placed& p = g_kept[i];
        if (now - p.tick > FRESH) continue;
        const V3 d = at - p.at;
        const float away = sqrtf(Dot(d, d));
        if (away < g_nearest) g_nearest = away;
        if (away < 2.f) { found = p.thing; how = 0; break; }        // just where the game put it
        if (away > REACH) continue;
        // a piece of it, off by its own offset: turned and grown the same, which nothing else is just now. The 9 numbers as
        // a set: the game writes its rows in another order than the drawing reads them
        if (!sorted) { Sorted(m, mine); sorted = true; }
        float theirs[9], size = 0, off = 0;
        Sorted(p.rows, theirs);
        for (int k = 0; k < 9; k++)
        {
            size = fmaxf(size, fabsf(theirs[k]));
            off = fmaxf(off, fabsf(theirs[k] - mine[k]));
        }
        if (size > 1e-3f && off < size * 2e-3f && (away < 60.f || !Unturned(theirs, size))) { found = p.thing; how = 1; break; }
        // a piece turned on its own: grown just the same then. Not at its own size (1): most things are that big
        const float grown = Scale(p.rows);
        if (grown > 0.02f && fabsf(grown - 1) > 0.01f && fabsf(Scale(m) - grown) < grown * 2e-3f && away < grown * REACH_GROWN + 5)
        {
            found = p.thing; how = 2; break;
        }
    }
    ReleaseSRWLockShared(&g_lock);
    if (found) g_hits[how]++;
    return found;
}

int __cdecl mn_float_where(void* thing, V3* at, float* scale)
{
    int age = -1;
    AcquireSRWLockShared(&g_lock);
    for (int i = 0; i < g_count; i++)
    {
        const Placed& p = g_kept[(g_next - 1 - i + KEPT) % KEPT];
        if (p.thing != thing) continue;
        *at = p.at;
        if (scale) *scale = Scale(p.rows);
        age = static_cast<int>(GetTickCount() - p.tick);
        break;
    }
    ReleaseSRWLockShared(&g_lock);
    return age;
}

int __cdecl mn_float_told(float* nearest, int* how)
{
    *nearest = g_nearest;
    for (int i = 0; i < 3; i++) { how[i] = g_hits[i]; g_hits[i] = 0; }
    g_nearest = 1e30f;
    return how[0] + how[1] + how[2];
}
