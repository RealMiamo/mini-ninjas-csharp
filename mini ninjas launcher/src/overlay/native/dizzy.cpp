// How long a snowball makes somebody dizzy (the author 2026-12-20: "snowballstunduration as a command").
//
// Being dizzy is one of the things a samurai's script can be busy with (ZStunnedGoal). Its work is one function that plays the
// dizzy animation and WAITS for the end of it, so the animation's length is how long it takes: there is no number to change.
// For somebody a snowball has hit that function is done here instead, the same way but by the clock. Everybody else (a
// shuriken's dizziness too) goes through the game's own.
//
// ⚠ THE FUNCTION IS LEFT IN THE MIDDLE AND COMES BACK. The game runs it as a piece of work of its own: every Wait() puts the
// stack away and jumps out, and the next step copies the stack back and goes on after it. So there may be nothing on the stack
// but this one plain C++ function (no C#, no exceptions, nothing that has to be cleaned up), and when Wait() says it is over,
// the only thing to do is to return.
#include "native.h"

namespace
{
    constexpr uint32_t ENGINE = 0x863810, PICK = 0x529570, MAY_PLAY = 0x6d9780, PLAY = 0x6d99f0, SLEEP = 0x6f5ec0, WAIT = 0x6f5d60,
                       IS_PLAYING = 0x527660;
    constexpr int GOAL_SCRIPT = 4, GOAL_ANIM = 0x14, GOAL_ALWAYS = 0x16, GOAL_PLAYING = 0x18, GOAL_SPEED = 0x1c;
    constexpr int SCRIPT_ACTOR = 0x40, ENGINE_CLOCK = 0x48, ANIM_FRAMES = 2, SLOT_STAND_STILL = 0x554 / 4;
    constexpr float STEP = 0.1f;                    // seconds: the game's own step for it
    constexpr float FRESH = 1;                      // seconds between the hit and the dizziness, at most
    constexpr float AGAIN = 10, TO_THE_END = -1;    // where the animation starts when it is played once more
    constexpr float FRAMES_A_SECOND = 25;

    struct Hit { void* who; float at, seconds; };   // (only on the game's thread, as everything here)
    Hit g_hits[32];
    int g_next;
    float g_own = -1;
    void(__fastcall* g_game)(char*, void*);

    template <class T> T& At(void* p, int offset) { return *reinterpret_cast<T*>(static_cast<char*>(p) + offset); }
    float Now() { return At<int>(*static_cast<void**>(Va(ENGINE)), ENGINE_CLOCK) / 1024.0f; }

    const Hit* Of(void* who)
    {
        for (const Hit& h : g_hits) if (h.who == who) return &h;
        return nullptr;
    }

    int Play(char* goal, void* anim, float from)
    {
        return At<int>(goal, GOAL_PLAYING) = reinterpret_cast<int(__thiscall*)(void*, void*, int, float, float, float, float)>(Va(PLAY))
            (At<void*>(goal, GOAL_SCRIPT), anim, 0, from, TO_THE_END, 0, At<float>(goal, GOAL_SPEED));
    }

    // For a step, or for what is left. False: it is over (they died, or have something more important to do).
    bool Wait(char* goal, float left)
    {
        reinterpret_cast<void(__thiscall*)(void*, float)>(Va(SLEEP))(goal, left < STEP ? left : STEP);
        return reinterpret_cast<char(__thiscall*)(void*)>(Va(WAIT))(goal) == 0;
    }

    void __fastcall Dizzy(char* goal, void* edx)
    {
        void* const script = At<void*>(goal, GOAL_SCRIPT);
        void* const actor = At<void*>(script, SCRIPT_ACTOR);
        const Hit* hit = Of(actor);
        const float begun = Now();
        const bool ours = hit && begun >= hit->at && begun - hit->at < FRESH;
        if (!ours) { g_game(goal, edx); return; }

        const float seconds = hit->seconds;
        void* const anim = reinterpret_cast<void*(__thiscall*)(void*, int)>(Va(PICK))(actor, At<uint16_t>(goal, GOAL_ANIM));
        if (anim && At<float>(goal, GOAL_SPEED) > 0) g_own = (At<int16_t>(anim, ANIM_FRAMES) - 1) / FRAMES_A_SECOND / At<float>(goal, GOAL_SPEED);
        if (seconds < 0) { g_game(goal, edx); return; }

        (*static_cast<void(__thiscall***)(void*, float, int)>(actor))[SLOT_STAND_STILL](actor, 0, 0);
        if (!anim) return;
        if (!At<char>(goal, GOAL_ALWAYS) && !reinterpret_cast<char(__thiscall*)(void*, void*, int)>(Va(MAY_PLAY))(script, anim, 0)) return;
        int playing = Play(goal, anim, 0);
        if (playing <= 0) return;
        float until = begun + seconds;
        while (Wait(goal, until - Now()))
        {
            hit = Of(actor);                        // (another snowball makes it longer)
            if (hit && hit->at > begun && hit->seconds >= 0 && hit->at + hit->seconds > until) until = hit->at + hit->seconds;
            if (Now() >= until) return;             // (the game stops the animation and takes the stars away)
            if (!reinterpret_cast<char(__thiscall*)(void*, int)>(Va(IS_PLAYING))(actor, playing)) playing = Play(goal, anim, AGAIN);
        }
    }
}

void* __cdecl mn_dizzy_function() { return reinterpret_cast<void*>(&Dizzy); }

void __cdecl mn_dizzy_start(void* game) { g_game = reinterpret_cast<void(__fastcall*)(char*, void*)>(game); }

void __cdecl mn_dizzy_hit(void* actor, float seconds)
{
    Hit* h = const_cast<Hit*>(Of(actor));
    if (!h) { h = &g_hits[g_next]; g_next = (g_next + 1) % 32; }
    *h = { actor, Now(), seconds };
}

float __cdecl mn_dizzy_own() { return g_own; }
