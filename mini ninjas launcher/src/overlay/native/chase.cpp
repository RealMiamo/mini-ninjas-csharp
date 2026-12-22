// A snowball goes for the one it was thrown at (the author 2026-12-20: "alot of the time the snowballs dont stun the samurai even
// tho i see the cool snow hit effect").
//
// The game looks for somebody to throw at ONCE, when the key goes down. The ball leaves the hand almost half a second later
// and flies for another half: whoever walks is gone by then, and the ball burst on the ground behind them. So:
//   * where they are and how fast they go is looked at on every step (mn_chase_see);
//   * the ball is thrown at where they WILL be (mn_chase_aim);
//   * on its way it bends a little when they turn or stop (mn_chase_turn). Not more than somebody can dodge: a ball that is
//     thrown at somebody who stands still is not touched at all.
#include "native.h"
#include <math.h>

namespace
{
    constexpr float GRAVITY = 982;                                      // the game's, cm/s^2
    constexpr float SPEED = 1500, AS_FAR = 2000, SOONEST = 0.15f;       // a bomb's speed, how far it goes with that; seconds
    constexpr float BEND = 6000, NOTHING = 15;                          // how hard it can turn, cm/s^2; a change too small to make, cm/s
    constexpr float LAST = 0.05f;                                       // seconds before the end: from here on it only flies
    constexpr float RUN = 900, CLIMB = 500;                             // nobody is faster, cm/s
    constexpr float SMOOTH = 0.12f;                                     // seconds: a walk is made of steps
    constexpr float AHEAD = 1, AHEAD_UP = 120;                          // how far ahead is guessed at most: seconds; centimetres up or down
    constexpr int SLOT_FLY_TO = 36;                                     // ZProjectileBallistic: "from here, so fast that without
    constexpr uint32_t FLY_TO = 0x54fe90;                               // falling it would be there after one second"

    float Length(V3 v) { return sqrtf(Dot(v, v)); }
    float Between(float v, float lo, float hi) { return v < lo ? lo : v > hi ? hi : v; }

    // How long the ball takes: as fast as a bomb up to as far as one goes, then faster.
    float Takes(float far_)
    {
        if (far_ > AS_FAR) return AS_FAR / SPEED + (far_ - AS_FAR) / (SPEED * 2);
        return far_ / SPEED > SOONEST ? far_ / SPEED : SOONEST;
    }

    // The speed that brings it along `way` in that time, in a bomb's arc.
    V3 Thrown(V3 way, float time) { return way * (1 / time) + V3{ 0, GRAVITY / 2 * time, 0 }; }

    // Where they will be.
    V3 Later(const Chase& c, float time)
    {
        const float t = time < AHEAD ? time : AHEAD;
        return c.feet + V3{ c.way.x * t, Between(c.way.y * t, -AHEAD_UP, AHEAD_UP) + c.up, c.way.z * t };
    }
}

float __cdecl mn_throw(const V3* way, V3* speed)
{
    const float time = Takes(Length(*way));
    *speed = Thrown(*way, time);
    return time;
}

int __cdecl mn_chase_see(Chase* c, const V3* feet, float now)
{
    const float dt = now - c->seen;
    if (c->times > 0 && dt >= 0 && dt < 0.5f)
    {
        if (dt < 0.001f) return 1;                                      // (the same step)
        const V3 gone = *feet - c->feet;
        if (Length(gone) > 100 + 1500 * dt) return 0;                   // put somewhere else
        V3 way = gone * (1 / dt);
        const float flat = sqrtf(way.x * way.x + way.z * way.z);
        if (flat > RUN) { way.x *= RUN / flat; way.z *= RUN / flat; }
        way.y = Between(way.y, -CLIMB, CLIMB);
        const float part = c->times == 1 ? 1 : dt < SMOOTH ? dt / SMOOTH : 1;
        c->way = c->way + (way - c->way) * part;
    }
    else if (c->times > 0) { c->way = { 0, 0, 0 }; c->times = 0; }      // (nothing was seen for a while)
    c->feet = *feet;
    c->seen = now;
    c->times++;
    return 1;
}

void __cdecl mn_chase_aim(Chase* c, const V3* from, float now, V3* at, V3* speed)
{
    V3 goal = Later(*c, 0);
    float time = 0;
    for (int i = 0; i < 4; i++)
    {
        time = Takes(Length(goal - *from));
        goal = Later(*c, time);
    }
    *at = goal;
    *speed = c->speed = Thrown(goal - *from, time);
    c->told = c->turned = now;
    c->due = now + time;
}

// A samurai is many things, one hanging on the other, and what is struck is one of them (a helmet, a shoulder plate, a spear).
// From there up to what it hangs on, as the game does it for an arrow (0x54f380).
int __cdecl mn_part_of(void* thing, void* actor)
{
    constexpr int PLACE = 4, PARENT = 0x50, THING = 0x60;               // a thing's place in the tree; there: the one above, and whose it is
    if (!actor || !Readable(thing, 8)) return 0;
    if (thing == actor) return 1;
    const char* place = *reinterpret_cast<char**>(static_cast<char*>(thing) + PLACE);
    for (int i = 0; i < 64 && Readable(place, THING + 4); i++)
    {
        if (*reinterpret_cast<void* const*>(place + THING) == actor) return 1;
        place = *reinterpret_cast<char* const*>(place + PARENT);
    }
    return 0;
}

int __cdecl mn_chase_turn(Chase* c, void* ball, const V3* at, float now)
{
    const float left = c->due - now, dt = now - c->turned;
    c->turned = now;
    if (left < LAST || dt <= 0) return 0;
    const V3 is = c->speed - V3{ 0, GRAVITY * (now - c->told), 0 };
    V3 more = Thrown(Later(*c, left) - *at, left) - is;
    const float much = Length(more), most = BEND * dt;
    if (!(much >= NOTHING)) return 0;
    if (much > most) more = more * (most / much);
    const V3 speed = is + more;
    V3 to = *at + speed;
    // (the game's own way to do it; before the flight starts and after it is over it would not be there)
    void** slots = *static_cast<void***>(ball);
    if (slots[SLOT_FLY_TO] != Va(FLY_TO)) return 0;
    reinterpret_cast<void(__thiscall*)(void*, V3*)>(slots[SLOT_FLY_TO])(ball, &to);
    c->speed = speed;
    c->told = now;
    return 1;
}
