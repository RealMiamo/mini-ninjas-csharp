// No zoom while a snowball is aimed (the author 2026-12-20: "remove the snowball zoom in").
//
// The camera has ten places it can stand in, and one function (0x62b840) picks one of them every frame. Normally it stands 6 m
// behind the ninja; with the bow's crosshair on, which the snowball has too, it goes to 2 m. So while a snowball is aimed that
// function does not get to see the aiming, and picks what it would pick without it. Everything else does see it: the crosshair,
// the mouse that moves it, and the turning at the edge of the screen. The bow itself is as it was.
#include "native.h"

namespace
{
    constexpr uint32_t ENGINE = 0x863810;
    constexpr int CLOCK = 0x48, CLOCK_BEFORE = 0x4c;        // of this frame and of the one before
    constexpr int CAM_CROSSHAIR = 0xe4, CAM_AIMING = 0x550; // which crosshair (3: the bow's); somebody aims
    int g_aimed = INT_MIN;                                  // the last frame in which a snowball was aimed
    void(__fastcall* g_game)(char*, void*);

    int Engine(int offset) { return *reinterpret_cast<int*>(*static_cast<char**>(Va(ENGINE)) + offset); }

    void __fastcall PickPlace(char* cam, void* edx)
    {
        char& aiming = cam[CAM_AIMING];
        int& crosshair = *reinterpret_cast<int*>(cam + CAM_CROSSHAIR);
        // (by the frame, not by "it began, it ended": a throw can be broken off, and then the next bow would have no zoom)
        if (!aiming || g_aimed < Engine(CLOCK_BEFORE) || g_aimed > Engine(CLOCK)) { g_game(cam, edx); return; }
        const char a = aiming;
        const int c = crosshair;
        aiming = 0;
        crosshair = 0;
        g_game(cam, edx);
        aiming = a;
        crosshair = c;
    }
}

void* __cdecl mn_view_function() { return reinterpret_cast<void*>(&PickPlace); }

void __cdecl mn_view_start(void* game) { g_game = reinterpret_cast<void(__fastcall*)(char*, void*)>(game); }

void __cdecl mn_view_snow() { g_aimed = Engine(CLOCK); }
