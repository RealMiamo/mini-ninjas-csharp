// Reaching down to the pile for a snowball (the author 2026-12-20: "can you add a pickup animation too the snowpile").
//
// The move is the game's own: the one for picking berries. Every ninja has it, in every level, though on the PC nobody does it:
// there a bush is emptied at once. How it is done is the game's too: what the ninja is busy with is an "action", a small thing
// with a table of functions (start, each frame, end), and one that just plays a move is there already (0x7911f0: "not now", the
// shaking of the head, 0x5ca070). Ours is a copy of that one with its own start, frame and end. It has the same number (0x46),
// so an attack breaks it off, and so does being hit; what the game turns off while it lasts, its own end turns on again.
#include "native.h"
#include <math.h>
#include <string.h>

namespace
{
    constexpr uint32_t ENGINE = 0x863810, PLAY_MOVE = 0x7911f0;                     // the table of the game's own action
    constexpr uint32_t MOVE_OF = 0x529570, PLAYING = 0x526000, TO_WORLD = 0x4f9430, NEW_RAY = 0x423f90;
    constexpr int CLOCK = 0x48;                                                     // of the engine: 1024 in a second
    constexpr uint32_t STAND_STILL = 0x5fecd0, NO_ORDERS = 0x5eeef0, MOVE_OVER = 0x5e2bf0;
    // places in the player's own table
    constexpr int STOP = 0x188, START = 0x190, GO_TO = 0x198, QUIET = 0x1bc, BONE = 0x210, BONE_AT = 0x2c8, DO = 0x310, DROP = 0x314,
                  DOING = 0x328, DOES = 0x32c, GOES = 0x564, WAY_TO_GO = 0x5f0;
    // and in the player
    constexpr int P_WHO = 0x4c, P_FLAGS = 0x98, P_LOCKED = 0x109c0, P_ANIMAL = 0x10a30, P_MOVE = 0x10ba4;
    constexpr int ON_FOOT = 3, FUTO = 1, NOT_NOW = 0x46, IDLE = 0x21, BUSY = 0x4000;
    constexpr int RIGHT_HAND = 0x19, IN_HAND = 0x1f;                                // BoneId: the hand; where things are held in it

    // The move has 40 frames, 25 in a second: the hand is down from 18 to 27, lowest at 24 to 26, and back at the chest at 36.
    constexpr float FAST = 1.5f, GRAB = 23, OVER = 36, THERE = 14;
    constexpr float KNEE = 60, REACH = 66, REACH_FUTO = 100;                        // how far from the middle of the pile they stand

    struct Action
    {
        void** table;
        char one;
        int id;
        char* player;
        void* move;
        uint32_t playing;       // which of the moves that are played it is
        char locked;
        void* thing;
        float time;
        // (from here on only ours)
        V3 pile;
        int began;
    };
    static_assert(offsetof(Action, id) == 8 && offsetof(Action, player) == 0xc && offsetof(Action, move) == 0x10 && offsetof(Action, playing) == 0x14);
    static_assert(offsetof(Action, locked) == 0x18 && offsetof(Action, thing) == 0x1c && offsetof(Action, time) == 0x20);

    void* g_table[12];
    Action g_action;
    volatile LONG g_state;                                                          // mn_pick_state
    V3 g_hand;
    int g_told;

    template <class T> T& At(void* p, int offset) { return *reinterpret_cast<T*>(static_cast<char*>(p) + offset); }
    template <class R, class... A> R Ask(void* o, int slot, A... a) { return At<R(__thiscall*)(void*, A...)>(At<char*>(o, 0), slot)(o, a...); }
    template <class R, class... A> R Call(uint32_t at, void* o, A... a) { return reinterpret_cast<R(__thiscall*)(void*, A...)>(Va(at))(o, a...); }

    int Clock() { return At<int>(At<char*>(Va(ENGINE), 0), CLOCK); }

    // One of the moves that are played: +0 the move, +4 its frame.
    float* Slot(const Action* a) { return Call<float*>(PLAYING, a->player, a->playing); }

    // Is there anything of the level on this way, and where?
    bool Ray(V3 from, V3 way, int kinds, V3* hit)
    {
        char* scene = At<char*>(At<char*>(Va(ENGINE), 0), 0xa8);
        void* solid = scene ? At<void*>(scene, 0x98) : nullptr;
        if (!solid) return false;
        alignas(8) char ask[0x100] = {};
        Call<void>(NEW_RAY, ask);
        At<V3>(ask, 0) = from;
        At<V3>(ask, 0xc) = way;
        if (!Ask<char>(solid, 0x194, static_cast<void*>(ask), 0, kinds, -1, 1, 0, -1)) return false;
        *hit = At<V3>(ask, 0x18);
        return true;
    }

    // Where to stand: at arm's length from the pile. Only ever nearer, over free ground, and not up or down a step.
    V3 Place(const Action* a, V3 me, V3 out, float away)
    {
        const float reach = At<int>(a->player, P_WHO) == FUTO ? REACH_FUTO : REACH;
        if (away <= reach + 2) return me;
        V3 to = a->pile + out * reach, hit;
        to.y = me.y;
        const V3 knee = { 0, KNEE, 0 };
        if (Ray(me + knee, to - me, 0x22, &hit) || !Ray(to + knee, { 0, -2 * KNEE, 0 }, 0x20, &hit)) return me;
        if (hit.y > me.y + 40 || hit.y < me.y - 40) return me;
        to.y = hit.y;
        return to;
    }

    char __fastcall Begin(Action* a, void*)
    {
        char* slot = Ask<char*>(a->player, START, a->move, 1, 0.0f, -1.0f, FAST);       // (1: instead of what is played now)
        if (!slot) return 0;
        a->playing = At<uint32_t>(slot, 0x18);

        V3 me = {};
        Call<void>(TO_WORLD, a->player, &me);
        V3 out = me - a->pile;
        out.y = 0;
        const float away = sqrtf(Dot(out, out));
        if (away < 5) return 1;                                                         // (on top of it: any way will do)
        out = out * (1 / away);
        // how the game writes a turn: where the back goes, up, and to the side. They look along the first, backwards
        float turn[9] = { out.x, 0, out.z, 0, 1, 0, out.z, 0, -out.x };
        V3 there = Place(a, me, out, away);
        Ask<int>(a->player, GO_TO, static_cast<float*>(turn), &there, THERE);
        return 1;
    }

    void Hand(Action* a)
    {
        const int hand = Ask<int>(a->player, BONE, RIGHT_HAND), in = Ask<int>(a->player, BONE, IN_HAND);
        if (hand < 0) return;
        V3 wrist = {}, palm = {};
        Ask<void>(a->player, BONE_AT, hand, &wrist);
        if (in >= 0) Ask<void>(a->player, BONE_AT, in, &palm); else palm = wrist;
        Call<void>(TO_WORLD, a->player, &wrist);
        Call<void>(TO_WORLD, a->player, &palm);
        // (the ball lies in front of the palm, not in it)
        V3 way = palm - wrist;
        const float length = sqrtf(Dot(way, way));
        g_hand = length > 0.5f && length < 60 ? palm + way * (7 / length) : palm;
    }

    char __fastcall Frame(Action* a, void*)
    {
        const float* slot = Slot(a);
        if (!slot)
        {
            // another move took its place; or the game stood still for so long that this one is over since the last look
            if (g_state == 1 && (Clock() - a->began) * (25 * FAST / 1024) >= GRAB) g_state = 2;
            return 0;
        }
        const float frame = slot[1];
        if (frame >= GRAB && g_state < 3)
        {
            Hand(a);
            g_state = 2;
        }
        return frame < OVER;
    }

    void __fastcall End(Action* a, void*)
    {
        if (float* slot = Slot(a)) Ask<void>(a->player, STOP, slot);
        Call<void>(MOVE_OVER, a);
        g_state = g_state == 2 ? 3 : 0;
    }

    void* __fastcall Keep(Action* a, void*, int) { return a; }                          // it is not one of the game's to delete
    char __fastcall NotYours(Action*, void*) { return 0; }
}

int __cdecl mn_pick_start(void* player, const V3* pile)
{
    if (At<void*>(Va(PLAY_MOVE), 5 * 4) != Va(MOVE_OVER)) return 0;                      // (another game)
    if (Ask<void*>(player, DOES) == &g_action) return -1;
    if (Ask<int>(player, GOES) != ON_FOOT) return 0;
    const int doing = Ask<int>(player, DOING);
    if (doing != 0 && doing != IDLE) return 0;
    if (At<int>(player, P_ANIMAL) && !At<char>(player, P_ANIMAL + 4) && !At<char>(player, P_ANIMAL + 0xc)) return 0;    // (as an animal)
    void* move = Call<void*>(MOVE_OF, player, static_cast<int>(At<uint16_t>(player, P_MOVE)));
    if (!move)
    {
        if (g_told++ < 3) Log("snow pile: this ninja has no move for it here");
        return 0;
    }

    // as the game does it for "not now": no other action, no steps, and no orders to the ninja until it is over
    Ask<void>(player, DROP);
    Ask<void>(player, QUIET);
    At<int>(player, P_FLAGS) |= BUSY;
    At<char>(player, P_LOCKED) = 1;
    Call<void>(STAND_STILL, Ask<void*>(player, WAY_TO_GO, ON_FOOT));
    Call<void>(NO_ORDERS, Ask<void*>(player, WAY_TO_GO, ON_FOOT));

    memcpy(g_table, Va(PLAY_MOVE), sizeof g_table);
    g_table[0] = reinterpret_cast<void*>(&Keep);
    g_table[2] = reinterpret_cast<void*>(&Begin);
    g_table[4] = reinterpret_cast<void*>(&Frame);
    g_table[5] = reinterpret_cast<void*>(&End);
    g_table[9] = reinterpret_cast<void*>(&NotYours);
    g_action = { g_table, 1, NOT_NOW, static_cast<char*>(player), move, 0, 1, nullptr, 0, *pile, Clock() };
    g_state = 1;
    Ask<int>(player, DO, &g_action);                                                    // (when it can't begin, its end has been called)
    return g_state == 1;
}

int __cdecl mn_pick_state(V3* hand)
{
    if (hand) *hand = g_hand;
    return g_state;
}
