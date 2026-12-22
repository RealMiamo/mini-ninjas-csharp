using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MiniNinjas.Launcher;
using MiniNinjas.Overlay.Hooking;
using MiniNinjas.Overlay.Mp;
using MiniNinjas.Overlay.Tpf;

namespace MiniNinjas.Overlay.Console;

/// <summary>
/// How a snowball is thrown: aimed with the bow's crosshair, flying in a bomb's arc, and only for the one it hits: that one
/// loses some health and is dizzy, like from a shuriken (the author 2026-12-17: "i want it too only do dammage when it directly hits
/// a enemy ... i want more of a arrow type of arrow bow aim ... move like a bomb when you trow it").
/// </summary>
/// <remarks>
/// The throw is the cherry bomb's own (ZFFActionThrowGrenade, ZProjectileBallistic); only what is different for a snowball is
/// done here, and a cherry bomb goes through untouched.
/// <list type="bullet">
/// <item><b>The aim.</b> The bomb shows a blue mark on the ground. Here the crosshair is the bow's (mode 3), and the point it
///   looks at is where the ball goes, with no lower limit to the ground and no mark. The camera stays where it is, which with
///   the bow comes closer (the author 2026-12-20: "remove the snowball zoom in"; native/aim_view.cpp).</item>
/// <item><b>The flight.</b> A bomb is thrown at a speed between two limits and so falls short of a far point. The ball gets
///   the arc that ends exactly at the aim.</item>
/// <item><b>Who it is for.</b> The throw takes half a second and the flight another half, and samurai walk. So it is not
///   thrown at a point but at somebody: to where they will be, and it bends a little on its way (native/chase.cpp).</item>
/// <item><b>The hit.</b> The game gives a flying bomb nothing to do with a samurai, so the enemies on each step of the way are
///   looked for here: a simple body around each. ⚠ But the ball does burst on what they really are, and a helmet, a shoulder
///   plate or a spear reaches out of that body (the author 2026-12-20: "seems like headshot or something makes it so the snowball
///   doesent do dammage"). So what it burst on is asked whose it is.</item>
/// <item><b>No explosion.</b> Flash, smoke, petals, sound and the damage around it all come from one message the bomb sends
///   when it goes off. A snowball does not send it.</item>
/// <item><b>The landing.</b> A puff of snow and the sound of an arrow that hits (the author 2026-12-20), both in C++:
///   native/puff.cpp and native/hit_sound.cpp.</item>
/// </list>
/// ⚠ THE FLYING BALLS ARE THE CHERRY BOMBS' OWN, used again and again: nothing may be left changed on one.
/// </remarks>
internal static unsafe class SnowballThrow
{
    const float Reach = 4000;                       // centimetres: how far the aim goes
    const float OwnDamage = 20;                     // an ordinary samurai has 50, a cherry bomb does 75
    const int Dizzy = 0xb, Flinch = 2;              // the kind of hit a shuriken is; an arrow
    const float Ball = 10, Longest = 8;             // its radius; seconds in the air
    const float Beside = 30;                        // the crosshair this far beside somebody still means them
    const float Stays = 0.6f, StaysWithin = 180;    // they walk out of the crosshair during the throw: it is still for them

    const uint GAME_DATA = 0x86382c, ENGINE = 0x863810, MSG_FLY = 0x9c7b4c;
    const uint FN_GET_REF = 0x4f8f40, FN_WORLD = 0x4f9430, FN_ACTOR_AT = 0x516900, FN_COMMAND = 0x54f7f0, FN_BREAK = 0x551610,
               FN_FLY = 0x551840, FN_ON_DAMAGE = 0x5ab4d0, FN_CROSSHAIR = 0x62ac30, FN_LINE = 0x62c820, FN_LOOK = 0x62ca70,
               FN_NEXT_ACTOR = 0x669c70, FN_AIM = 0x698a90, FN_UPDATE = 0x698c00, FN_SET_SPEED = 0x54fe90;
    // for the sound: from a reference to the thing, its flags, and what native/hit_sound.cpp calls
    const uint FN_DIZZY = 0x6df020, FN_VIEW = 0x62b840;
    static ReadOnlySpan<uint> DizzyNeeds => [FN_DIZZY, 0x529570, 0x6d9780, 0x6d99f0, 0x6f5ec0, 0x6f5d60, 0x527660];     // (what native/dizzy.cpp calls)
    const uint FN_THING = 0x4f8f60, FN_FLAGS = 0x4fa230, FN_ROOM = 0x4fa220, FN_CHILD = 0x4fde50, FN_IMPACT_SOUND = 0x6750b0;

    const int G_CROSSHAIRS = 0xac8, G_ACTORS = 0x1554, G_SCREEN = 0x1598;       // game data
    const int P_CAMERA = 0x10e80, C_AT = 0x548, C_FREE = 0x550;                 // ZFFPlayer; its camera: where the crosshair is, and that it may move
    const int H_MODE = 0x184, H_OWN = 0x188, BOW = 3;                           // the crosshair: which, and that an action says so
    const int A_PLAYER = 0xc, A_BEGAN = 0x20, A_AIMING = 0x31, A_TARGET = 0x60, A_STACK = 0x70; // ZFFActionThrowGrenade
    const int B_GEOM = 0x24, B_WEAPON = 0x38, B_SOUND = 0x44, B_STATUS = 0x50, B_HIT = 0x58, B_LAST_HIT = 0x60, B_FUSE = 0xd0, B_SINCE = 0xd8;   // ZProjectileBallistic
    const int FINISHED = 8, OVER = 0xe;                                         // its status; everything of a ball that is done
    const int I_WEAPON = 4, I_ON_IMPACT = 0x10, I_TARGET = 0x14;                // what it is told when it starts
    const int SLOT_BALL_LANDED = 38, SLOT_GEOM_HIDE = 21, SLOT_ACTOR_AT = 320, SLOT_ON_DAMAGE = 395;
    const int ENEMIES = 1 << 1;                                                 // teams to look for
    const int ACTOR_HEAD = 0x1a8;
    const int H_NORMAL = 0xc, H_AT = 0x18, H_MATERIAL = 0x38, H_THING = 0x3c;   // what a flying thing has hit
    const int WATER = 8, ARMOR = 10, IS_WATER = 4;                              // materials (armor: what the game says for any body that is struck); a flag

    sealed class Flight
    {
        public IntPtr Ball, Thing;
        public uint Weapon;
        public F3 At, Normal;
        public int Material, Bends;
        public bool Broke;
        public IntPtr For;                          // somebody it is for
        public Native.Chase Chase;
    }

    static readonly List<Flight> _air = [];         // (only on the game's thread)
    static IntPtr _oCommand, _oBreak, _oFly, _oLook, _oAim, _oUpdate;
    static bool _on, _sound, _bends, _asks, _dizzy, _view;
    static float _damage = OwnDamage, _seconds = -1;    // `snowballdammage`, `snowballstunduration` (below 0: the game's own)
    static IntPtr _mine, _now;                      // the action that throws a snowball; the one the game is in right now
    static F3 _goal;                                // where the ball is to go
    static bool _hasGoal;
    static float _began = float.NaN;                // the throw it is
    static IntPtr _for;                             // somebody it is for, and when the crosshair was on them
    static float _on_them;
    static Native.Chase _chase;
    const int Told = 200;                           // lines in the log
    static int _log;

    // ── hooks ───────────────────────────────────────────────────────────────────────────────

    /// <summary>With the first snowball. If it does not work here, snowballs stay what they were: thrown like a cherry bomb.</summary>
    public static void Hook()
    {
        if (_oCommand != IntPtr.Zero) return;
        foreach (uint at in (ReadOnlySpan<uint>)[FN_GET_REF, FN_WORLD, FN_ACTOR_AT, FN_COMMAND, FN_BREAK, FN_FLY, FN_ON_DAMAGE, FN_CROSSHAIR, FN_LINE, FN_LOOK,
                                                 FN_NEXT_ACTOR, FN_AIM, FN_UPDATE])
            if (!GameExe.AsShipped(at)) { Win32.Log($"snowball: thrown like a cherry bomb here (the game's code at 0x{at:x} is another)"); return; }
        _oCommand = Detour.Install(Mem.Va(FN_COMMAND), (IntPtr)(delegate* unmanaged[Thiscall]<IntPtr, uint, IntPtr, int>)&CommandDetour);
        _oBreak = Detour.Install(Mem.Va(FN_BREAK), (IntPtr)(delegate* unmanaged[Thiscall]<IntPtr, IntPtr, void>)&BreakDetour);
        _oFly = Detour.Install(Mem.Va(FN_FLY), (IntPtr)(delegate* unmanaged[Thiscall]<IntPtr, void>)&FlyDetour);
        _oLook = Detour.Install(Mem.Va(FN_LOOK), (IntPtr)(delegate* unmanaged[Thiscall]<IntPtr, float*, F3*, float, int, int, int, int, int>)&LookDetour);
        _oAim = Detour.Install(Mem.Va(FN_AIM), (IntPtr)(delegate* unmanaged[Thiscall]<IntPtr, void>)&AimDetour);
        _oUpdate = Detour.Install(Mem.Va(FN_UPDATE), (IntPtr)(delegate* unmanaged[Thiscall]<IntPtr, int>)&UpdateDetour);
        _on = _oCommand != IntPtr.Zero && _oBreak != IntPtr.Zero && _oFly != IntPtr.Zero && _oLook != IntPtr.Zero && _oAim != IntPtr.Zero && _oUpdate != IntPtr.Zero;
        _bends = GameExe.AsShipped(FN_SET_SPEED);
        _asks = GameExe.AsShipped(FN_THING);
        bool known = true;
        foreach (uint at in DizzyNeeds) known &= GameExe.AsShipped(at);
        _dizzy = known && Native.HookDizzy(Mem.Va(FN_DIZZY));
        _view = GameExe.AsShipped(FN_VIEW) && Native.HookView(Mem.Va(FN_VIEW));
        if (!_view) Win32.Log("snowball: the camera comes closer while aiming here");
        if (!_dizzy) Win32.Log("snowball: how long somebody is dizzy can't be changed here");
        // one just picked up floats above the player: as a snowball, not as the item's own model (a cherry bomb's)
        if (!SnowballItem.FloatNeeds.All(GameExe.AsShipped) || !Native.HookFloat(Mem.Va(SnowballItem.FN_FLOAT)))
            Win32.Log("snowball: one just picked up floats as a cherry bomb here");
        _sound = GameExe.AsShipped(FN_THING) && GameExe.AsShipped(FN_FLAGS) && GameExe.AsShipped(FN_ROOM) && GameExe.AsShipped(FN_CHILD) && GameExe.AsShipped(FN_IMPACT_SOUND);
        Win32.Log(_on ? "snowball: its own throw is ready" : "snowball: thrown like a cherry bomb here (a function could not be hooked)");
    }

    /// <summary>The level is gone, and whatever flew in it.</summary>
    public static void Forget() => P2Body.OnGameThread(() => { _air.Clear(); Show(); _mine = _for = IntPtr.Zero; _hasGoal = false; _began = float.NaN; });

    static bool Real(IntPtr p) => (nint)p > 0x10000 && (nint)p < 0x7ff00000;
    static bool Ok(F3 p) => float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z);

    // ── aiming ──────────────────────────────────────────────────────────────────────────────

    /// <summary>One step of a throw. ⚠ Its stack is forgotten the moment the ball leaves the hand, so whose it is is kept.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvThiscall)])]
    static int UpdateDetour(IntPtr act)
    {
        var orig = (delegate* unmanaged[Thiscall]<IntPtr, int>)_oUpdate;
        var st = *(IntPtr*)(act + A_STACK);
        if (st != IntPtr.Zero) _mine = _on && st == SnowballItem.Stack ? act : IntPtr.Zero;
        if (_mine != act) return orig(act);
        // As long as the key was only tapped, it is for the enemy in front that the game has picked, or for a point on the
        // ground. ⚠ It picks once, when the throw begins: from then on the ball is for THEM, not for where they were
        if (*(byte*)(act + A_AIMING) == 0)
        {
            if (_began != *(float*)(act + A_BEGAN)) Picked(*(F3*)(act + A_TARGET));
            if (StillThere(ref _chase, _for)) _goal = _chase.Body;
            else _for = IntPtr.Zero;
            _hasGoal = true;
        }
        _began = *(float*)(act + A_BEGAN);
        _now = act;
        int r = orig(act);
        _now = IntPtr.Zero;
        // (the game lets the bomb's mark swing up and down, and its goal with it)
        if (*(byte*)(act + A_AIMING) != 0)
        {
            *(F3*)(act + A_TARGET) = _goal;
            if (_view) Native.SnowAimed();
        }
        return r;
    }

    /// <summary>The key is held: the aiming begins. As the bow does it; the bomb's mark on the ground stays hidden.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvThiscall)])]
    static void AimDetour(IntPtr act)
    {
        if (_now != act) { ((delegate* unmanaged[Thiscall]<IntPtr, void>)_oAim)(act); return; }
        if (*(byte*)(act + A_AIMING) != 0) return;
        var cam = *(IntPtr*)(*(IntPtr*)(act + A_PLAYER) + P_CAMERA);
        var cross = ((delegate* unmanaged[Thiscall]<IntPtr, int, IntPtr>)Mem.Va(FN_CROSSHAIR))(*(IntPtr*)(*(IntPtr*)Mem.Va(GAME_DATA) + G_CROSSHAIRS), 0);
        *(float*)(cam + C_AT) = *(float*)(cam + C_AT + 4) = 0;
        *(byte*)(cam + C_FREE) = 1;
        *(byte*)(cross + H_OWN) = 1;
        *(int*)(cross + H_MODE) = BOW;
        var mat = stackalloc float[16];
        F3 at;
        Look(cam, mat, &at, 0, 2, 1);
        *(F3*)(act + A_TARGET) = _goal;
        *(byte*)(act + A_AIMING) = 1;
    }

    /// <summary>"What is under the crosshair?" The bomb asks for a point on the ground, the snowball for the thing itself.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvThiscall)])]
    static int LookDetour(IntPtr cam, float* mat, F3* at, float range, int ground, int p6, int mask, int p8) =>
        _now == IntPtr.Zero ? ((delegate* unmanaged[Thiscall]<IntPtr, float*, F3*, float, int, int, int, int, int>)_oLook)(cam, mat, at, range, ground, p6, mask, p8)
                            : Look(cam, mat, at, p6, mask, p8);

    static int Look(IntPtr cam, float* mat, F3* at, int p6, int mask, int p8)
    {
        int r = ((delegate* unmanaged[Thiscall]<IntPtr, float*, F3*, float, int, int, int, int, int>)_oLook)(cam, mat, at, Reach, 0, p6, mask, p8);
        F3 from, dir;
        ((delegate* unmanaged[Thiscall]<IntPtr, F3*, F3*, void>)Mem.Va(FN_LINE))(cam, &from, &dir);
        // ⚠ The line from the camera ends at the wall BEHIND an enemy; the arc to there would go over the enemy's head. So the
        // goal is on the enemy. Not on one between the camera and the player
        var to = *at + dir * 40;
        float back = SnowballItem.Player is var pl && Real(pl) && Place(pl, out var me) ? F3.Dot(me - from, dir) : 0;
        bool line = Ok(from) && Ok(dir) && Ok(to) && (to - from).Length() > back;
        var start = from + dir * MathF.Max(0, back);
        if (line && On(start, to))
        {
            *at = _chase.Body;
            if (*(IntPtr*)(*(IntPtr*)Mem.Va(GAME_DATA) + G_SCREEN) is var h && Real(h) && *(IntPtr*)h is var s && Real(s)) *(byte*)(s + 0x92a0) = 1;   // (as the bow: there is somebody)
        }
        _goal = *at;
        _hasGoal = true;
        return r;
    }

    // ── who it is for ───────────────────────────────────────────────────────────────────────

    /// <summary>The seconds a flight goes by.</summary>
    static float Now => *(int*)(*(IntPtr*)Mem.Va(ENGINE) + 0x48) / 1024f;

    /// <summary>From now on it is for this one; <paramref name="body"/>: the place on them.</summary>
    static void For(IntPtr actor, F3 body)
    {
        if (!Place(actor, out var feet)) return;
        if (actor != _for) _chase = new() { Feet = feet };
        _for = actor;
        _chase.Up = body.Y - feet.Y;
    }

    /// <summary>They are still in the level and alive: look where they are now.</summary>
    static bool StillThere(ref Native.Chase c, IntPtr actor)
    {
        if (actor == IntPtr.Zero) return false;
        // ⚠ it may be gone, so it is only touched when the game's list still has it
        var all = *(IntPtr*)(*(IntPtr*)Mem.Va(GAME_DATA) + G_ACTORS);
        if (!Real(all)) return false;
        var near = c.Feet;
        int step = -1;
        for (int n = 0; n < 400; n++)
        {
            var a = ((delegate* unmanaged[Thiscall]<IntPtr, F3*, float, int*, int, IntPtr>)Mem.Va(FN_NEXT_ACTOR))(all, &near, 700, &step, ENEMIES);
            if (a == IntPtr.Zero) return false;
            if (a == actor) break;
        }
        return !(EnemyHp.HpPublic(actor) <= 0) && Place(actor, out var feet) && Native.See(ref c, feet, Now);
    }

    /// <summary>The game's pick for a quick throw. Usually a place on an enemy; or a point ahead, with perhaps somebody on the way there.</summary>
    static void Picked(F3 p)
    {
        _for = IntPtr.Zero;
        _on_them = -1;
        _goal = p;
        if (!Ok(p)) return;
        var who = FirstOn(p with { Y = p.Y + 60 }, p with { Y = p.Y - 60 }, Beside, out _, out var body);
        if (who == IntPtr.Zero && SnowballItem.Player is var pl && Real(pl) && Place(pl, out var me))
            who = FirstOn(me with { Y = me.Y + 90 }, p with { Y = MathF.Max(p.Y, me.Y + 90) }, Beside, out _, out body);
        if (who == IntPtr.Zero) return;
        if (Body(who, out var low, out var high, out _)) body = (low + high) * 0.5f;
        For(who, body);
    }

    /// <summary>Is the crosshair on somebody (or just beside them, or was it a moment ago)? Then it is for them.</summary>
    static bool On(F3 from, F3 to)
    {
        float now = Now;
        var who = FirstOn(from, to, 0, out _, out var body);
        if (who == IntPtr.Zero) who = FirstOn(from, to, Beside, out _, out body);
        if (who != IntPtr.Zero) { For(who, body); _on_them = now; }
        else if (_for != IntPtr.Zero && now - _on_them is >= 0 and < Stays)
        {
            var b = _chase.Body;
            Nearest(from, to, b, b, out var on, out _);
            if ((on - b).Length() > StaysWithin) _for = IntPtr.Zero;
        }
        else _for = IntPtr.Zero;
        if (StillThere(ref _chase, _for)) return true;
        _for = IntPtr.Zero;
        return false;
    }

    // ── flying ──────────────────────────────────────────────────────────────────────────────

    /// <summary>The middle of a thing of the level, in the world.</summary>
    static F3 World(IntPtr geom)
    {
        F3 p = new(0, 0, 0);
        ((delegate* unmanaged[Thiscall]<IntPtr, F3*, void>)Mem.Va(FN_WORLD))(geom, &p);
        return p;
    }

    static Flight? Of(IntPtr ball)
    {
        foreach (var f in _air) if (f.Ball == ball) return f.Weapon == *(uint*)(ball + B_WEAPON) ? f : null;
        return null;
    }

    static void Landed(Flight f) { _air.Remove(f); Show(); }

    /// <summary>A ball (of any kind of bomb, or an arrow) is told to fly.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvThiscall)])]
    static int CommandDetour(IntPtr ball, uint msg, IntPtr info)
    {
        var orig = (delegate* unmanaged[Thiscall]<IntPtr, uint, IntPtr, int>)_oCommand;
        if (!_on || (ushort)msg != *(int*)Mem.Va(MSG_FLY) || info == IntPtr.Zero) return orig(ball, msg, info);
        for (int i = _air.Count - 1; i >= 0; i--) if (_air[i].Ball == ball) _air.RemoveAt(i);      // (it was one of ours, and is used again)
        var item = SnowballItem.Ball;
        uint weapon = item == IntPtr.Zero ? 0 : ((delegate* unmanaged[Thiscall]<IntPtr, uint>)Mem.Va(FN_GET_REF))(item);
        if (weapon == 0 || *(uint*)(info + I_WEAPON) != weapon || *(IntPtr*)(ball + B_GEOM) == IntPtr.Zero) return orig(ball, msg, info);

        // ⚠ what it is told is one piece of memory for everything that is shot: back to what it was afterwards
        byte onImpact = *(byte*)(info + I_ON_IMPACT);
        var target = *(F3*)(info + I_TARGET);
        int sound = *(int*)(ball + B_SOUND);
        var from = World(*(IntPtr*)(ball + B_GEOM));
        *(byte*)(info + I_ON_IMPACT) = 1;           // (a bomb bounces and waits)
        var f = new Flight { Ball = ball, Weapon = weapon, At = from };
        if (_hasGoal && Ok(_goal) && Ok(from))
        {
            F3 speed;
            if (StillThere(ref _chase, _for))
            {
                speed = Native.Aim(ref _chase, from, Now, out _goal);
                f.For = _for; f.Chase = _chase;
            }
            else speed = Native.Throw(_goal - from);
            *(F3*)(info + I_TARGET) = from + speed;
        }
        *(int*)(ball + B_SOUND) = 0;                // (the burning fuse)
        _air.Add(f);
        WorldDraw.GetReady(from);                   // (for the puff)
        Show();
        int r = orig(ball, msg, info);
        *(byte*)(info + I_ON_IMPACT) = onImpact;
        *(F3*)(info + I_TARGET) = target;
        *(int*)(ball + B_SOUND) = sound;
        if (_log++ < Told) Win32.Log($"snowball: thrown {(f.For != IntPtr.Zero ? $"at an enemy ({_chase.Way.Length():0} cm/s)" : "at no one")}, {(_goal - from).Length():0} away");
        return r;
    }

    /// <summary>One step of the flight.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvThiscall)])]
    static void FlyDetour(IntPtr ball)
    {
        var orig = (delegate* unmanaged[Thiscall]<IntPtr, void>)_oFly;
        var f = _air.Count == 0 ? null : Of(ball);
        if (f is null) { orig(ball); return; }
        if ((*(int*)(ball + B_STATUS) & FINISHED) != 0) { Landed(f); orig(ball); return; }
        var geom = *(IntPtr*)(ball + B_GEOM);
        var a = World(geom);
        float fuse = *(float*)(ball + B_FUSE);
        *(float*)(ball + B_FUSE) = 0;               // none
        orig(ball);
        *(float*)(ball + B_FUSE) = fuse;
        if (!f.Broke) { f.At = World(geom); Show(); }
        if (!Ok(a) || !Ok(f.At)) { if (!f.Broke) End(ball); Landed(f); return; }

        var hit = FirstOn(a, f.At, Ball, out var at, out _);
        var way = f.At - a;
        way = way.Length() > 0.01f ? F3.Normalize(way) : F3.Up;
        if (hit == IntPtr.Zero && f.Broke && (hit = Whose(f)) != IntPtr.Zero)
        {
            Arrive(f.At, f.Normal, ARMOR, hit, false);
            Hurt(hit, f.At, way);
        }
        else if (hit != IntPtr.Zero)
        {
            // (the hit is somewhere in the body: the puff is on the side it came from)
            Arrive(at - way * (Body(hit, out _, out _, out float around) ? around * 0.6f : 0), -way, ARMOR, hit, false);
            Hurt(hit, at, way);
        }
        else if (f.Broke) Arrive(f.At, f.Normal, f.Material, f.Thing, _sound && f.Thing != IntPtr.Zero && (((delegate* unmanaged[Thiscall]<IntPtr, uint>)Mem.Va(FN_FLAGS))(f.Thing) & IS_WATER) != 0);
        float now = Now;
        if (!f.Broke && (hit != IntPtr.Zero || now - *(float*)(ball + B_SINCE) > Longest)) End(ball);
        else if (!f.Broke)
        {
            // ⚠ after the game's own step: a new speed counts from where the ball is
            if (f.For != IntPtr.Zero && !StillThere(ref f.Chase, f.For)) f.For = IntPtr.Zero;
            if (f.For != IntPtr.Zero && _bends && Native.Turn(ref f.Chase, ball, f.At, now)) f.Bends++;
            return;
        }
        if (hit == IntPtr.Zero && f.For != IntPtr.Zero && _log++ < Told) Win32.Log($"snowball: missed by {(f.At - f.Chase.Body).Length():0} ({f.Bends} bends, {f.Chase.Due - now:0.00} s early, on material {f.Material})");
        Landed(f);
    }

    /// <summary>It goes off: on the ground, a wall, the water. Ours just ends there.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvThiscall)])]
    static void BreakDetour(IntPtr ball, IntPtr speed)
    {
        var f = _air.Count == 0 ? null : Of(ball);
        if (f is null) { ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, void>)_oBreak)(ball, speed); return; }
        var hit = *(IntPtr*)(ball + B_HIT);
        f.Broke = true;
        f.At = *(F3*)(hit + H_AT);
        f.Normal = *(F3*)(hit + H_NORMAL);
        f.Material = *(int*)(hit + H_MATERIAL);
        f.Thing = _asks ? ((delegate* unmanaged[Cdecl]<uint, IntPtr>)Mem.Va(FN_THING))(*(uint*)(hit + H_THING)) : IntPtr.Zero;
        End(ball);
    }

    /// <summary>It has come to something: the sound of an arrow that hits that, and a puff of snow (not in the water).</summary>
    static void Arrive(F3 at, F3 normal, int material, IntPtr thing, bool water)
    {
        if (!Ok(at)) return;
        if (_sound && Real(thing)) Native.ArrowSound(water && material == 0 ? WATER : material, at, thing);
        if (!water) WorldDraw.Puff(at, normal);
    }

    /// <summary>What the game does with a bomb that has gone off, without the message that makes the explosion.</summary>
    static void End(IntPtr ball)
    {
        ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, void>)(*(IntPtr**)ball)[SLOT_BALL_LANDED])(ball, ball + B_LAST_HIT);     // (the game counts them)
        *(int*)(ball + B_STATUS) |= OVER;
        var geom = *(IntPtr*)(ball + B_GEOM);
        ((delegate* unmanaged[Thiscall]<IntPtr, void>)(*(IntPtr**)geom)[SLOT_GEOM_HIDE])(geom);
    }

    // ── who is hit ──────────────────────────────────────────────────────────────────────────

    /// <summary>Where an actor stands.</summary>
    static bool Place(IntPtr actor, out F3 feet)
    {
        F3 p = new(float.NaN);
        if ((*(IntPtr**)actor)[SLOT_ACTOR_AT] == Mem.Va(FN_ACTOR_AT)) ((delegate* unmanaged[Thiscall]<IntPtr, F3*, void>)Mem.Va(FN_ACTOR_AT))(actor, &p);
        feet = p;
        return Ok(p);
    }

    /// <summary>The line down the middle of a body, and how far around it the body is.</summary>
    static bool Body(IntPtr actor, out F3 low, out F3 high, out float around)
    {
        low = high = F3.Zero; around = 0;
        if (!Real(actor) || !Mem.Readable(actor, ACTOR_HEAD + 4) || !Place(actor, out var feet)) return false;
        float tall = *(float*)(actor + ACTOR_HEAD);
        tall = tall is > 40 and < 1000 ? tall : 160;
        around = Math.Clamp(tall * 0.36f, 45, 130);     // (a bit more than there is, as a ball that brushes them counts)
        low = feet with { Y = feet.Y + around };
        high = feet with { Y = feet.Y + MathF.Max(tall - around * 0.5f, around) };
        return true;
    }

    /// <summary>The first living enemy that a way goes through. <paramref name="at"/>: where; <paramref name="body"/>: the middle of it there.</summary>
    static IntPtr FirstOn(F3 a, F3 b, float wide, out F3 at, out F3 body)
    {
        at = body = F3.Zero;
        var first = IntPtr.Zero;
        float soonest = 2;
        var all = *(IntPtr*)(*(IntPtr*)Mem.Va(GAME_DATA) + G_ACTORS);
        if (!Real(all)) return first;
        var mid = (a + b) * 0.5f;
        int step = -1;
        for (int n = 0; n < 400; n++)
        {
            var actor = ((delegate* unmanaged[Thiscall]<IntPtr, F3*, float, int*, int, IntPtr>)Mem.Va(FN_NEXT_ACTOR))(all, &mid, (b - a).Length() / 2 + 300, &step, ENEMIES);
            if (actor == IntPtr.Zero) break;
            if (!Body(actor, out var low, out var high, out float around)) continue;
            around += wide;
            float s = Nearest(a, b, low, high, out var on, out var mine);
            if ((on - mine).Length() > around || s >= soonest || EnemyHp.HpPublic(actor) <= 0) continue;
            soonest = s; first = actor; at = on; body = mine;
        }
        return first;
    }

    /// <summary>The living enemy whose piece a ball burst on.</summary>
    static IntPtr Whose(Flight f)
    {
        if (!Real(f.Thing)) return IntPtr.Zero;
        var all = *(IntPtr*)(*(IntPtr*)Mem.Va(GAME_DATA) + G_ACTORS);
        if (!Real(all)) return IntPtr.Zero;
        var near = IntPtr.Zero;
        float least = 60;                           // (this far out of the simple body: for a body that is struck but not as one of its pieces)
        var at = f.At;
        int step = -1;
        for (int n = 0; n < 400; n++)
        {
            var actor = ((delegate* unmanaged[Thiscall]<IntPtr, F3*, float, int*, int, IntPtr>)Mem.Va(FN_NEXT_ACTOR))(all, &at, 700, &step, ENEMIES);
            if (actor == IntPtr.Zero) break;
            bool dead = EnemyHp.HpPublic(actor) <= 0;
            if (Native.PartOf(f.Thing, actor))
            {
                if (!dead && _log++ < Told) Win32.Log("snowball: on a piece of them");
                return dead ? IntPtr.Zero : actor;
            }
            if (dead || f.Material != ARMOR || !Body(actor, out var low, out var high, out float around)) continue;
            Nearest(at, at, low, high, out _, out var mine);
            float out_ = (at - mine).Length() - around;
            if (out_ < least) { least = out_; near = actor; }
        }
        if (near != IntPtr.Zero && _log++ < Told) Win32.Log($"snowball: on something at them ({least:0} out of the body)");
        return near;
    }

    /// <summary>Where two lines (a-b and c-d) are nearest to each other: how far along the first, and the point on each.</summary>
    static float Nearest(F3 a, F3 b, F3 c, F3 d, out F3 on1, out F3 on2)
    {
        F3 u = b - a, v = d - c, w = a - c;
        float uu = F3.Dot(u, u), vv = F3.Dot(v, v), uv = F3.Dot(u, v), uw = F3.Dot(u, w), vw = F3.Dot(v, w);
        float det = uu * vv - uv * uv;
        float s = det > 1e-3f * uu * vv ? Math.Clamp((uv * vw - vv * uw) / det, 0, 1) : 0;
        float t = vv > 1e-4f ? Math.Clamp((uv * s + vw) / vv, 0, 1) : 0;
        if (uu > 1e-4f) s = Math.Clamp((uv * t - uw) / uu, 0, 1);
        on1 = a + u * s;
        on2 = c + v * t;
        return s;
    }

    /// <summary>A hit like a shuriken's: the flash, the dizziness, then the health. In multiplayer it goes to the server from there (Mp/EnemyHits).</summary>
    static void Hurt(IntPtr actor, F3 at, F3 way)
    {
        var fn = (*(IntPtr**)actor)[SLOT_ON_DAMAGE];
        var pl = SnowballItem.Player;
        if (fn != Mem.Va(FN_ON_DAMAGE) || EnemyHp.ScriptOfPublic(actor) == IntPtr.Zero || pl == IntPtr.Zero)
        {
            if (_log++ < Told) Win32.Log($"snowball: hit 0x{(nint)actor:x}, which can't be hurt this way");
            return;
        }
        float before = EnemyHp.HpPublic(actor), l = way.Length();
        var hit = stackalloc int[0x10];             // SDamageInfo
        new Span<int>(hit, 0x10).Clear();
        hit[0] = (int)((delegate* unmanaged[Thiscall]<IntPtr, uint>)Mem.Va(FN_GET_REF))(pl);
        hit[2] = _dizzy && _seconds == 0 ? Flinch : Dizzy;
        *(F3*)(hit + 4) = at;
        *(F3*)(hit + 7) = l > 0.01f ? way / l : F3.Up;
        ((float*)hit)[10] = _damage;
        ((float*)hit)[11] = 1;
        if (_dizzy) Native.DizzyHit(actor, _seconds);
        ((delegate* unmanaged[Thiscall]<IntPtr, int*, void>)fn)(actor, hit);
        if (_log++ < Told) Win32.Log($"snowball: hit an enemy, {before:0.#} -> {EnemyHp.HpPublic(actor):0.#}");
    }

    // ── the two commands (the author 2026-12-20) ───────────────────────────────────────────────────

    public static string DamageText => $"snowballdammage = {_damage:0.##}" + (_damage == OwnDamage ? " (normal)" : $" (normal: {OwnDamage:0})");

    public static string StunText
    {
        get
        {
            float own = _dizzy ? Native.DizzyOwn : -1;
            return "snowballstunduration = " + (_seconds >= 0 ? $"{_seconds:0.##} seconds" + (own > 0 ? $" (normal: {own:0.#})" : "")
                                                : own > 0 ? $"{own:0.#} seconds (normal)" : "normal (as long as from a shuriken)");
        }
    }

    public static void ResetDamage() => _damage = OwnDamage;
    public static void ResetStun() => _seconds = -1;

    static bool Number(string s, float most, out float v) =>
        float.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v) && float.IsFinite(v) && v >= 0 && v <= most;

    public static void RunDamage(string[] a)
    {
        var s = a.Length > 1 ? a[1].ToLowerInvariant() : "show";
        if (s is "reset" or "off" or "default" or "normal") ResetDamage();
        else if (Number(s, 10000, out float v)) _damage = v;
        else if (s != "show") { DevConsole.Log("usage: snowballdammage <0-10000> | show | reset"); return; }
        DevConsole.Log(DamageText);
    }

    public static void RunStun(string[] a)
    {
        var s = a.Length > 1 ? a[1].ToLowerInvariant() : "show";
        if (s is "reset" or "off" or "default" or "normal") ResetStun();
        else if (Number(s, 600, out float v)) _seconds = v;
        else if (s != "show") { DevConsole.Log("usage: snowballstunduration <seconds, 0-600> | show | reset"); return; }
        DevConsole.Log(StunText + (_on && !_dizzy ? "   (can't be changed in this ninja.exe)" : _seconds == 0 ? "   (not dizzy at all)" : ""));
    }

    // ── for the drawing (its own thread) ────────────────────────────────────────────────────

    static volatile F3[] _shown = [];
    static void Show() => _shown = [.. _air.Select(f => f.At)];

    /// <summary>Snowballs are in the air.</summary>
    public static bool Any => _shown.Length > 0;

    /// <summary>Is the ball drawn at <paramref name="at"/> a snowball that flies? (It may be a few steps behind.)</summary>
    public static bool IsAt(F3 at)
    {
        foreach (var p in _shown) if ((at - p).Length() < 150) return true;
        return false;
    }
}
