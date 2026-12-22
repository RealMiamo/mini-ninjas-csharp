using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MiniNinjas.Launcher;
using MiniNinjas.Overlay.Hooking;
using MiniNinjas.Overlay.Mp;
using MiniNinjas.Overlay.Tpf;

namespace MiniNinjas.Overlay.Console;

/// <summary>
/// The snowball as an item of its own: its own place in the bag, its own picture, name and count, put on a quick key and
/// thrown like any other (the author 2026-12-17: "i want it too be a new item slot").
/// </summary>
/// <remarks>
/// The game knows 91 kinds of items. One of them, 62, is a "water walk potion" its makers took out again: nothing in the
/// game uses it, but its place in the table of item pictures is still there. That number becomes the snowball:
/// <list type="bullet">
/// <item><b>The kind.</b> Row 62 of the item directory is filled in as a copy of the cherry bomb's, with our name.</item>
/// <item><b>The stack.</b> Made by the game's own functions, the way it makes all of them when a level begins, and added to
///   the end of the inventory's list. The ball that is thrown is a copy of the cherry bomb's, so for everything that looks at
///   the BALL it is a cherry bomb; only the STACK is of kind 62. Where the game decides by the stack's kind what a throw is
///   (<see cref="ThrowDetour"/>, <see cref="HeldDetour"/>), it is told 1 for that moment.</item>
/// <item><b>The throw.</b> What is different from a bomb's is in <see cref="SnowballThrow"/>.</item>
/// <item><b>The picture.</b> Painted over the one of the potion, in the game's own copy of it.</item>
/// </list>
/// ⚠ NEVER IN A SAVE. The game without us would read one stack too many and crash. So the stack is taken out of the
/// inventory while the game saves (<see cref="TakeOut"/>) and put back right after, and put back after a checkpoint is
/// loaded. How many there are is only kept here: a checkpoint does not change it, a new level gets them again, and they are
/// gone when the game is closed.
/// ⚠ NOTHING IS HOOKED BEFORE THE FIRST SNOWBALL. ⚠ The game's things are only changed on its own thread (P2Body.OnGameThread).
/// </remarks>
internal static unsafe class SnowballItem
{
    public const int Type = 62;
    const int CherryBomb = 1, Sprite = 0x22;        // its number in the game's table of pictures (0x82e7c8)
    const string Path = "AllLevels/Items/Snowball", Name = "Snowball", About = "A ball of packed snow. Hold to aim. Hit an enemy with it to make them dizzy.";

    const uint GAME_DATA = 0x86382c, RENDER = 0x873984;
    const uint FN_NEW = 0x4414f0, FN_DELETE = 0x4414c0, FN_TEXT = 0x45e810, FN_HELD = 0x5c8180, FN_PLAYER_SAVE = 0x5c8550,
               FN_PICKUP = 0x5cce60, FN_THROW = 0x5db6c0, FN_STACK = 0x609f50, FN_MAKE = 0x60a280, FN_ADD = 0x60a610, FN_SAVE = 0x60aa30,
               FN_LOAD = 0x60af40, FN_GRID_OUT = 0x60b4a0, FN_GRID_FIND = 0x60b650, FN_GRID_IN = 0x60b740, FN_PROFILE_SAVE = 0x6780a0;
    const uint VT_SCREEN = 0x7a10e4, VT_TEXTURES = 0x76e6e4;

    const int G_DIRECTORY = 0x156c, G_SCREEN = 0x1598;                      // game data
    const int ROW = 0xac;                                                   // ZItemDirectory: one kind of item, from +4
    const int R_TYPE = 4, R_CATEGORY = 0x10, R_TEMPLATE = 0x18, R_PATH = 0x1c, R_NAME = 0x5c, R_ANYONE = 0xac;
    const int I_COUNT = 0x30, I_LIST = 0x34, I_GRID = 0x28c, I_SEEN = 0x9a4, MAX_STACKS = 150;      // ZFF2Inventory
    const int S_MOST = 4, S_TYPE = 8, S_SIZE = 0xc, S_PLAYER = 0x1c, S_ITEM = 0x20;     // a stack: count, the most, kind, size in the bag, ..., its item
    const int P_KEYS = 0x10860, P_KEY_HELD = 0x10878, P_WEAPON = 0x10998, P_INVENTORY = 0x10f8c;   // ZFFPlayer
    // The player's "effect mover" (ninja\characters\effectmover.cpp): what was just picked up floats above them a moment.
    // FN_PICKUP 0x5cce60 -> 0x615770 on [player+0x10ac8]: +0x34 = the item whose model it moves, +0x3c = moving now
    // (0x614370 clears both when done).
    const int P_MOVER = 0x10ac8, M_ITEM = 0x34, M_ON = 0x3c;
    /// <summary>The mover's step, every frame while something floats (native/float.cpp keeps where it puts it).</summary>
    internal const uint FN_FLOAT = 0x6141c0;
    internal static readonly uint[] FloatNeeds = [FN_FLOAT, 0x4f94d0, 0x430520];

    static IntPtr _stack, _inv, _player, _item;
    static bool _hooked, _failed;
    static int _last, _carry;                       // how many there were; how many go along into the next level
    static long _noPlayerSince, _newPlayerSince;

    // for the throw, as they are (on the game's thread)
    internal static IntPtr Stack => _stack;
    internal static IntPtr Ball => _item;
    internal static IntPtr Player => _player;

    /// <summary>It does not work in this game (the log says why).</summary>
    public static bool Failed => _failed;

    /// <summary>How many are in the bag.</summary>
    public static int Count => Here(out _) ? Math.Max(0, *(int*)_stack) : 0;

    /// <summary>No more fit in the bag.</summary>
    public static bool Full => Here(out _) && *(int*)_stack >= *(int*)(_stack + S_MOST);

    // ── is it there? ────────────────────────────────────────────────────────────────────────

    static bool Real(IntPtr p) => (nint)p > 0x10000 && (nint)p < 0x7ff00000;

    /// <summary>Our stack is in this level's inventory.</summary>
    static bool Here(out IntPtr inv)
    {
        inv = IntPtr.Zero;
        return _stack != IntPtr.Zero && Inventory.Get(out inv, out var pl) && inv == _inv && pl == _player && At(inv) >= 0;
    }

    /// <summary>Where in the list, or -1. ⚠ Looked at every time: a new level may put other things at the same addresses.</summary>
    static int At(IntPtr inv)
    {
        if (_stack == IntPtr.Zero || inv != _inv) return -1;
        int n = *(int*)(inv + I_COUNT);
        for (int i = Math.Min(n, MAX_STACKS) - 1; i >= 0; i--)
            if (*(IntPtr*)(inv + I_LIST + i * 4) == _stack)
                return Mem.Readable(_stack, 0x28) && (*(int*)(_stack + S_TYPE) is Type or CherryBomb) && *(IntPtr*)(_stack + S_ITEM) == _item
                       && _item != IntPtr.Zero && *(IntPtr*)(_stack + S_PLAYER) == _player ? i : -1;
        return -1;
    }

    /// <summary>
    /// The same, for the game's own thread, by what it IS: nobody else makes one of kind 62 that has a ball. ⚠ So that one we
    /// lost sight of (the player was gone for a moment) still never gets into a save.
    /// </summary>
    static int Find(IntPtr inv)
    {
        if (!Real(inv)) return -1;
        if (At(inv) is var at && at >= 0) return at;
        int n = Math.Min(*(int*)(inv + I_COUNT), MAX_STACKS);
        for (int i = n - 1; i >= 0; i--)
        {
            var st = *(IntPtr*)(inv + I_LIST + i * 4);
            if (!Real(st) || !Mem.Readable(st, 0x28) || *(int*)(st + S_TYPE) != Type || *(IntPtr*)(st + S_ITEM) == IntPtr.Zero) continue;
            _item = *(IntPtr*)(st + S_ITEM);
            _player = *(IntPtr*)(st + S_PLAYER);
            _inv = inv;
            _stack = st;
            return i;
        }
        return -1;
    }

    /// <summary>The ball in the player's hand, or the last one that was, is one of ours.</summary>
    public static bool InHand() => Here(out _) && Mem.Readable(_player + P_WEAPON, 4) && *(IntPtr*)(_player + P_WEAPON) == _item;

    /// <summary>
    /// The game shows a snowball that was just picked up floating above the player: its item's own model, the cherry bomb's
    /// (the author 2026-12-21: "cherrybomb 3d model floats above the player when the player picks up snowballs").
    /// </summary>
    public static bool Shown() => Floated() != IntPtr.Zero;

    /// <summary>The item the game floats above the player now, when it is a snowball; else 0.</summary>
    public static IntPtr Floated()
    {
        if (!Here(out _) || !Mem.Readable(_player + P_MOVER, 4)) return IntPtr.Zero;
        var mover = *(IntPtr*)(_player + P_MOVER);
        if (!Real(mover) || !Mem.Readable(mover + M_ITEM, M_ON - M_ITEM + 1) || *(byte*)(mover + M_ON) == 0) return IntPtr.Zero;
        var moved = *(IntPtr*)(mover + M_ITEM);
        return IsOurs(moved) ? moved : IntPtr.Zero;
    }

    /// <summary>Is <paramref name="item"/> the item of a stack of snowballs? (Read from any thread: only looked at.)</summary>
    public static bool IsOurs(IntPtr item)
    {
        if (item == IntPtr.Zero || !Here(out var inv)) return false;
        if (item == _item) return true;
        // (the game takes the FIRST stack of the kind, 0x60a930; ours is the last one found: any stack of ours counts)
        int n = Math.Min(*(int*)(inv + I_COUNT), MAX_STACKS);
        for (int i = 0; i < n; i++)
        {
            var st = *(IntPtr*)(inv + I_LIST + i * 4);
            if (Real(st) && Mem.Readable(st, 0x24) && *(int*)(st + S_TYPE) == Type && *(IntPtr*)(st + S_ITEM) == item) return true;
        }
        return false;
    }

    // ── giving ──────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Put some in the bag, as if picked up from the ground (with the game's own message and sound).
    /// <paramref name="done"/> hears how many went in (-1: it does not work here), on the game's thread.
    /// </summary>
    public static void Give(int n, Action<int> done, bool quiet = false) => P2Body.OnGameThread(() =>
    {
        int got = -1;
        try { got = GiveNow(n, quiet); }
        catch (Exception e) { Win32.Log("snowball: " + e.Message); }
        done(got);
    });

    static int GiveNow(int n, bool quiet)
    {
        if (!Ready(out var inv)) return -1;
        int before = *(int*)_stack;
        if (quiet) n -= before;                     // (from the level before: those that are there already are them)
        if (n > 0)
        {
            if (quiet) ((delegate* unmanaged[Thiscall]<IntPtr, int, int, int>)Mem.Va(FN_ADD))(inv, Type, n);
            else ((delegate* unmanaged[Thiscall]<IntPtr, int, int, int, int, void>)Mem.Va(FN_PICKUP))(_player, Type, n, 0, 1);
        }
        _last = *(int*)_stack;
        return _last - before;
    }

    /// <summary>`set snowball n`. The answer goes to the console.</summary>
    public static void Set(int n) => P2Body.OnGameThread(() =>
    {
        string say;
        if (!Ready(out var inv)) say = "there are no snowballs in this game (overlay.log says why)";
        else
        {
            int now = *(int*)_stack;
            if (n > now) ((delegate* unmanaged[Thiscall]<IntPtr, int, int, int>)Mem.Va(FN_ADD))(inv, Type, n - now);
            else if (n < now) { *(int*)_stack = n; if (n == 0) ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, int>)Mem.Va(FN_GRID_OUT))(inv + I_GRID, _stack); }
            _last = *(int*)_stack;
            say = $"snowballs: {_last}" + (_last < n ? $" (no room for {n})" : "");
        }
        GameApi.Queue(() => DevConsole.Log(say));
    });

    /// <summary>The kind, the stack and the hooks are there, or are made now. On the game's thread.</summary>
    static bool Ready(out IntPtr inv)
    {
        if (Here(out inv)) return true;
        if (_failed) return false;
        if (!Inventory.Get(out inv, out var player)) return No("no inventory", false);
        if (_hooked && Find(inv) >= 0) return true;
        var gd = *(IntPtr*)Mem.Va(GAME_DATA);
        var dir = *(IntPtr*)(gd + G_DIRECTORY);
        if (!Real(dir) || !Mem.Readable(dir, (Type + 2) * ROW)) return No("no item directory", false);
        IntPtr bomb = dir + CherryBomb * ROW, row = dir + Type * ROW;
        if (*(int*)(bomb + R_TYPE) != CherryBomb || *(IntPtr*)(bomb + R_TEMPLATE) == IntPtr.Zero) return No("no cherry bombs in this level", false);
        bool used = *(int*)(row + R_TYPE) != 0;
        if (used && !Is(row + R_PATH, Path)) return No("another mod already uses item 62", true);
        if (!Hook()) return false;
        int n = *(int*)(inv + I_COUNT);
        if (n is < 1 or >= MAX_STACKS) return No($"{n} stacks in the inventory", false);

        if (!used)
        {
            Buffer.MemoryCopy((void*)(bomb + 4), (void*)(row + 4), ROW, ROW);
            Put(row + R_PATH, 0x40, Path);
            Put(row + R_NAME, 0x40, Name);
            *(int*)(row + R_CATEGORY) = 0;
            *(byte*)(row + R_ANYONE) = 1;           // the other ninjas may throw them too
            *(int*)(row + R_TYPE) = Type;
        }
        var st = ((delegate* unmanaged[Cdecl]<int, IntPtr>)Mem.Va(FN_NEW))(0x28);
        if (st == IntPtr.Zero) return No("no memory", false);
        ((delegate* unmanaged[Thiscall]<IntPtr, int, IntPtr, IntPtr>)Mem.Va(FN_STACK))(st, Type, player);
        if ((((delegate* unmanaged[Thiscall]<IntPtr, int>)Mem.Va(FN_MAKE))(st) & 0xff) == 0 || *(IntPtr*)(st + S_ITEM) == IntPtr.Zero)
        {
            ((delegate* unmanaged[Cdecl]<IntPtr, void>)Mem.Va(FN_DELETE))(st);
            return No("the game would not make its ball", true);
        }
        _item = *(IntPtr*)(st + S_ITEM);
        _player = player;
        _inv = inv;
        _stack = st;
        Append(inv);
        Texts(gd);
        Win32.Log($"snowball: item {Type} made, stack {n} of the inventory, at most {*(int*)(st + 4)}, size {*(int*)(st + S_SIZE)} in the bag");
        return true;
    }

    static string _said = "";
    static bool No(string why, bool forGood)
    {
        if (why != _said) { _said = why; Win32.Log("snowball: " + why); }
        _failed |= forGood;
        return false;
    }

    static void Append(IntPtr inv)
    {
        int n = *(int*)(inv + I_COUNT);
        if (n >= MAX_STACKS) return;
        *(IntPtr*)(inv + I_LIST + n * 4) = _stack;
        *(int*)(inv + I_COUNT) = n + 1;
    }

    static bool Is(IntPtr at, string s)
    {
        for (int i = 0; i < s.Length; i++) if (((byte*)at)[i] != s[i]) return false;
        return ((byte*)at)[s.Length] == 0;
    }

    static void Put(IntPtr at, int room, string s)
    {
        for (int i = 0; i < room; i++) ((byte*)at)[i] = i < s.Length ? (byte)s[i] : (byte)0;
    }

    // ── hooks ───────────────────────────────────────────────────────────────────────────────

    static IntPtr _oText, _oHeld, _oThrow, _oSave, _oLoad, _oPlayerSave, _oProfileSave;

    static bool Hook()
    {
        if (_hooked) return true;
        foreach (uint at in (ReadOnlySpan<uint>)[FN_NEW, FN_DELETE, FN_TEXT, FN_HELD, FN_PLAYER_SAVE, FN_PICKUP, FN_THROW, FN_STACK, FN_MAKE,
                                                 FN_ADD, FN_SAVE, FN_LOAD, FN_GRID_OUT, FN_GRID_FIND, FN_GRID_IN, FN_PROFILE_SAVE])
            if (!GameExe.AsShipped(at)) return No($"the game's code at 0x{at:x} is not the one this is made for", true);

        // ⚠ the saves first: without those there must be no stack. ⚠ Chain, not Install: the flasks (FlaskItems) hook the
        // same five, and whichever comes second must go in front of the first, not be left out
        _oSave = Detour.Chain(Mem.Va(FN_SAVE), (IntPtr)(delegate* unmanaged[Thiscall]<IntPtr, IntPtr, void>)&SaveDetour);
        _oPlayerSave = Detour.Chain(Mem.Va(FN_PLAYER_SAVE), (IntPtr)(delegate* unmanaged[Thiscall]<IntPtr, IntPtr, void>)&PlayerSaveDetour);
        _oProfileSave = Detour.Chain(Mem.Va(FN_PROFILE_SAVE), (IntPtr)(delegate* unmanaged[Thiscall]<IntPtr, void>)&ProfileSaveDetour);
        _oLoad = Detour.Chain(Mem.Va(FN_LOAD), (IntPtr)(delegate* unmanaged[Thiscall]<IntPtr, IntPtr, void>)&LoadDetour);
        _oThrow = Detour.Install(Mem.Va(FN_THROW), (IntPtr)(delegate* unmanaged[Thiscall]<IntPtr, IntPtr, int>)&ThrowDetour);
        _oHeld = Detour.Install(Mem.Va(FN_HELD), (IntPtr)(delegate* unmanaged[Thiscall]<IntPtr, int, float, int>)&HeldDetour);
        _name = Native(Name); _about = Native(About);
        _oText = Detour.Chain(Mem.Va(FN_TEXT), (IntPtr)(delegate* unmanaged[Thiscall]<IntPtr, byte*, byte*>)&TextDetour);
        if (_oSave == IntPtr.Zero || _oPlayerSave == IntPtr.Zero || _oProfileSave == IntPtr.Zero || _oLoad == IntPtr.Zero
            || _oThrow == IntPtr.Zero || _oHeld == IntPtr.Zero || _oText == IntPtr.Zero) return No("a function could not be hooked", true);
        _hooked = true;
        SnowballThrow.Hook();
        return true;
    }

    /// <summary>A throw begins. The game only lets stacks of some kinds be thrown from, the cherry bomb's is one.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvThiscall)])]
    static int ThrowDetour(IntPtr player, IntPtr st)
    {
        var orig = (delegate* unmanaged[Thiscall]<IntPtr, IntPtr, int>)_oThrow;
        if (st == IntPtr.Zero || *(int*)(st + S_TYPE) != Type) return orig(player, st);
        *(int*)(st + S_TYPE) = CherryBomb;
        int r = orig(player, st);
        *(int*)(st + S_TYPE) = Type;
        return r;
    }

    /// <summary>"Is the quick key of this kind of item still held?" -- asked with the kind of the ball, a cherry bomb's.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvThiscall)])]
    static int HeldDetour(IntPtr player, int type, float time)
    {
        var orig = (delegate* unmanaged[Thiscall]<IntPtr, int, float, int>)_oHeld;
        uint key = *(uint*)(player + P_KEY_HELD);
        var st = key < 5 ? *(IntPtr*)(player + P_KEYS + (int)key * 4) : IntPtr.Zero;
        if (type != CherryBomb || st == IntPtr.Zero || *(int*)(st + S_TYPE) != Type) return orig(player, type, time);
        *(int*)(st + S_TYPE) = CherryBomb;
        int r = orig(player, type, time);
        *(int*)(st + S_TYPE) = Type;
        return r;
    }

    // ── saving and loading ──────────────────────────────────────────────────────────────────

    static int _outDepth, _outX, _outY, _outKeys;
    static bool _out, _outPlaced;
    static byte _outSeen;

    /// <summary>The game is about to write its inventory down: without ours.</summary>
    static void TakeOut(IntPtr inv)
    {
        if (_outDepth++ > 0) return;                // (the player's save has the inventory's in it)
        _out = false;
        int at = Find(inv);
        if (at < 0) return;
        _out = true;
        int n = *(int*)(inv + I_COUNT);
        var list = (IntPtr*)(inv + I_LIST);
        for (int i = at; i < n - 1; i++) list[i] = list[i + 1];
        *(int*)(inv + I_COUNT) = n - 1;
        _outPlaced = InGrid(inv, out _outX, out _outY);
        if (_outPlaced) ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, int>)Mem.Va(FN_GRID_OUT))(inv + I_GRID, _stack);
        _outKeys = 0;
        for (int i = 0; i < 5; i++)
            if (*(IntPtr*)(_player + P_KEYS + i * 4) == _stack) { _outKeys |= 1 << i; *(IntPtr*)(_player + P_KEYS + i * 4) = IntPtr.Zero; }
        _outSeen = *(byte*)(inv + I_SEEN + Type);
        *(byte*)(inv + I_SEEN + Type) = 0;
    }

    static void PutBack()
    {
        if (--_outDepth > 0 || !_out) return;
        _out = false;
        Append(_inv);
        if (_outPlaced) ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, int, int, int>)Mem.Va(FN_GRID_IN))(_inv + I_GRID, _stack, _outX, _outY);
        for (int i = 0; i < 5; i++) if ((_outKeys >> i & 1) != 0) *(IntPtr*)(_player + P_KEYS + i * 4) = _stack;
        *(byte*)(_inv + I_SEEN + Type) = _outSeen;
    }

    /// <summary>Where in the bag (the grid: width, height, how many, then stack, x, y each).</summary>
    static bool InGrid(IntPtr inv, out int x, out int y)
    {
        var g = (int*)(inv + I_GRID);
        for (int i = 0; i < Math.Clamp(g[2], 0, MAX_STACKS); i++)
            if (g[3 + i * 3] == (int)_stack) { x = g[4 + i * 3]; y = g[5 + i * 3]; return true; }
        x = y = 0;
        return false;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvThiscall)])]
    static void SaveDetour(IntPtr inv, IntPtr to)
    {
        TakeOut(inv);
        ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, void>)_oSave)(inv, to);
        PutBack();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvThiscall)])]
    static void PlayerSaveDetour(IntPtr player, IntPtr to)
    {
        TakeOut(*(IntPtr*)(player + P_INVENTORY));
        ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, void>)_oPlayerSave)(player, to);
        PutBack();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvThiscall)])]
    static void ProfileSaveDetour(IntPtr state)
    {
        TakeOut(Inventory.Get(out var inv, out _) ? inv : IntPtr.Zero);
        ((delegate* unmanaged[Thiscall]<IntPtr, void>)_oProfileSave)(state);
        PutBack();
    }

    static int _keys;                               // the quick keys it is on
    static volatile bool _rekey;

    /// <summary>A checkpoint is loaded: the list gets as long as it was saved and the bag is laid out anew, both without ours.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvThiscall)])]
    static void LoadDetour(IntPtr inv, IntPtr from)
    {
        bool ours = Find(inv) >= 0;
        if (ours) _rekey = true;
        ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, void>)_oLoad)(inv, from);
        if (!ours) return;
        if (At(inv) < 0) Append(inv);
        if (*(int*)_stack > 0 && !InGrid(inv, out _, out _))
        {
            int x, y;
            if ((((delegate* unmanaged[Thiscall]<IntPtr, int, int*, int*, int>)Mem.Va(FN_GRID_FIND))(inv + I_GRID, *(int*)(_stack + S_SIZE), &x, &y) & 0xff) != 0)
                ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, int, int, int>)Mem.Va(FN_GRID_IN))(inv + I_GRID, _stack, x, y);
            else Win32.Log("snowball: no place in the bag after the checkpoint");
        }
        *(byte*)(inv + I_SEEN + Type) = 1;
        // the quick keys come after the inventory in the save, so at the player's next step
        P2Body.OnGameThread(() =>
        {
            if (Here(out _))
                for (int i = 0; i < 5; i++)
                    if ((_keys >> i & 1) != 0 && *(IntPtr*)(_player + P_KEYS + i * 4) == IntPtr.Zero) *(IntPtr*)(_player + P_KEYS + i * 4) = _stack;
            _rekey = false;
        });
        Win32.Log($"snowball: a checkpoint was loaded, {*(int*)_stack} still in the bag");
    }

    // ── its name ────────────────────────────────────────────────────────────────────────────

    static byte* _name, _about;

    static byte* Native(string s)
    {
        var p = (byte*)NativeMemory.AllocZeroed((nuint)s.Length + 1);
        for (int i = 0; i < s.Length; i++) p[i] = (byte)s[i];
        return p;
    }

    /// <summary>The game looks a text up by its path. Ours are not in its language files.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvThiscall)])]
    static byte* TextDetour(IntPtr texts, byte* path)
    {
        if (path != null)
        {
            var p = path[0] == '/' ? path + 1 : path;
            int i = 0;
            while (i < Path.Length && (p[i] | 0x20) == (Path[i] | 0x20)) i++;
            if (i == Path.Length && p[i] == '/')
            {
                if ((p[i + 1] | 0x20) == 's') return _name;
                if ((p[i + 1] | 0x20) == 'd') return _about;
            }
        }
        return ((delegate* unmanaged[Thiscall]<IntPtr, byte*, byte*>)_oText)(texts, path);
    }

    /// <summary>The game's on-screen display (ZOnScreenDisplay2), or zero.</summary>
    static IntPtr Screen(IntPtr gd)
    {
        if (!Real(gd) || !Mem.Readable(gd + G_SCREEN, 4)) return IntPtr.Zero;
        var holder = *(IntPtr*)(gd + G_SCREEN);
        if (!Real(holder) || !Mem.Readable(holder, 4)) return IntPtr.Zero;
        var s = *(IntPtr*)holder;
        return Real(s) && Mem.Readable(s, 0x1200) && *(IntPtr*)s == Mem.Va(VT_SCREEN) ? s : IntPtr.Zero;
    }

    /// <summary>
    /// The inventory's name and description of every kind are made once, when it is first wanted. If that has been, 62 was
    /// still nothing then, and its two get their texts now.
    /// </summary>
    static void Texts(IntPtr gd)
    {
        var s = Screen(gd);
        if (s == IntPtr.Zero) return;
        var items = *(IntPtr*)(s + 0x10e4 + 0x20);              // ZInventoryItemConverter, as the quick keys' display has it
        if (!Real(items) || !Mem.Readable(items, 0x11a0) || *(IntPtr*)(items + 0xe68) != s + 0xd4) { Win32.Log("snowball: the table of item names was not found"); return; }
        if (*(byte*)(items + 0xe60) == 0) return;               // not made yet: it will ask TextDetour
        var row = items + Type * 0x28;
        foreach (var (at, text) in (ReadOnlySpan<(int, IntPtr)>)[(0x1c, (IntPtr)_about), (0x24, (IntPtr)_name)])
        {
            var o = *(IntPtr*)(row + at);
            if (!Real(o) || !Mem.Readable(o, 4) || !Mem.Readable(*(IntPtr*)o + 0x1c4, 4)) { Win32.Log("snowball: no text for its name in the inventory"); continue; }
            ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, void>)(*(IntPtr**)o)[0x1c4 / 4])(o, text);      // ZCHAROBJ::SetText
        }
    }

    // ── its picture ─────────────────────────────────────────────────────────────────────────

    static IntPtr _painted;
    static byte[]? _icon;
    static bool _noIcon;

    /// <summary>
    /// Paint it over the potion's, once a level. The screen's table knows the number of the texture, the game's texture
    /// manager where it is: 0x44 bytes each, the size in front, the Direct3D texture at +0x2c.
    /// </summary>
    static void Paint()
    {
        if (_noIcon) return;
        var s = Screen(*(IntPtr*)Mem.Va(GAME_DATA));
        if (s == IntPtr.Zero) return;
        int id = *(int*)(s + 0xce4 + Sprite * 4);
        var render = *(IntPtr*)Mem.Va(RENDER);
        if (id is <= 0 or >= 0x800 || !Real(render) || !Mem.Readable(render + 0x48, 4)) return;
        var all = *(IntPtr*)(render + 0x48);
        if (!Real(all) || !Mem.Readable(all, 4) || *(IntPtr*)all != Mem.Va(VT_TEXTURES)) { NoIcon("the game's textures were not found"); return; }
        var entry = all + 4 + id * 0x44;
        if (!Mem.Readable(entry, 0x44)) return;
        var tex = *(IntPtr*)(entry + 0x2c);
        if (tex == _painted || !Real(tex) || !Mem.Readable(tex, 4)) return;
        _painted = tex;
        if (_icon is null)
        {
            using var r = typeof(SnowballItem).Assembly.GetManifestResourceStream("snowball_icon.png");
            if (r is null) { NoIcon("its picture is not in the overlay"); return; }
            var png = new byte[r.Length];
            r.ReadExactly(png);
            _icon = Png.Decode(png, out int w, out int h);
            if (_icon is null || w != 128 || h != 128) { NoIcon("its picture can't be read"); return; }
        }
        var vt = *(IntPtr**)tex;
        var d = stackalloc int[8];                              // D3DSURFACE_DESC: format, kind, usage, pool, 2 x multisample, width, height
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, int*, int>)vt[17])(tex, 0, d);
        if (hr < 0 || d[0] is not (21 or 22) || d[6] != 128 || d[7] != 128) { Win32.Log($"snowball: the potion's picture is {d[6]}x{d[7]}, format {d[0]}: left as it is"); return; }
        var px = _icon;
        uint levels = ((delegate* unmanaged[Stdcall]<IntPtr, uint>)vt[13])(tex);
        for (uint l = 0, side = 128; l < levels && side > 0; l++, side /= 2)
        {
            if (l > 0) px = Half(px, (int)side);
            var locked = stackalloc IntPtr[2];                  // D3DLOCKED_RECT { INT Pitch; void* pBits; }
            hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, IntPtr, uint, int>)vt[19])(tex, l, locked, IntPtr.Zero, 0);
            if (hr < 0) { Win32.Log($"snowball: its picture could not be painted (0x{(uint)hr:x8}, pool {d[3]})"); return; }
            for (int y = 0; y < side; y++) px.AsSpan(y * (int)side * 4, (int)side * 4).CopyTo(new Span<byte>((byte*)locked[1] + y * (int)locked[0], (int)side * 4));
            ((delegate* unmanaged[Stdcall]<IntPtr, uint, int>)vt[20])(tex, l);
        }
        Win32.Log($"snowball: its picture is in the inventory (texture {id}, {levels} size(s))");
    }

    static void NoIcon(string why) { _noIcon = true; Win32.Log("snowball: " + why); }

    static byte[] Half(byte[] big, int side)
    {
        var o = new byte[side * side * 4];
        for (int y = 0; y < side; y++)
            for (int x = 0; x < side * 4; x++)
            {
                int c = x & 3, at = y * 2 * side * 8 + (x >> 2) * 8 + c;
                o[y * side * 4 + x] = (byte)((big[at] + big[at + 4] + big[at + side * 8] + big[at + side * 8 + 4] + 2) / 4);
            }
        return o;
    }

    // ── every frame ─────────────────────────────────────────────────────────────────────────

    /// <summary>There is something to look after (one has been taken in this game).</summary>
    public static bool Active => _stack != IntPtr.Zero || _carry > 0;

    public static void Tick(long now)
    {
        if (!Active) return;
        if (Here(out _))
        {
            _noPlayerSince = _newPlayerSince = 0;
            _last = Math.Max(0, *(int*)_stack);
            if (!_rekey)
            {
                int k = 0;
                for (int i = 0; i < 5; i++) if (*(IntPtr*)(_player + P_KEYS + i * 4) == _stack) k |= 1 << i;
                _keys = k;
            }
            Paint();
            return;
        }
        // (taken out this very moment, while the game saves on its own thread)
        if (_outDepth > 0) return;
        var pl = GameApi.Player();
        if (_stack != IntPtr.Zero)
        {
            // another level, or the menu. What was left goes along
            if (_noPlayerSince == 0) _noPlayerSince = now;
            if ((pl == _player || pl == IntPtr.Zero) && now - _noPlayerSince < 1000) return;
            WorldDraw.ForgetBalls();
            SnowballThrow.Forget();
            _carry = Math.Max(_carry, _last);
            _stack = _inv = _item = _player = _painted = IntPtr.Zero;
            _noPlayerSince = now; _newPlayerSince = 0;
            if (_carry > 0) Win32.Log($"snowball: the level is gone; {_carry} go along into the next one");
            return;
        }
        if (pl == IntPtr.Zero || !GameApi.WorldPos(out _, out _, out _))
        {
            _newPlayerSince = 0;
            if (now - _noPlayerSince > 180_000) { _carry = 0; Win32.Log("snowball: no level for three minutes, the snowballs are gone"); }
            return;
        }
        // the new level's own inventory is filled while it begins: ours after that
        if (_newPlayerSince == 0) { _newPlayerSince = now; return; }
        if (now - _newPlayerSince < 2500) return;
        int n = _carry;
        _carry = 0;
        Give(n, got => Win32.Log($"snowball: {got} of {n} in this level's bag too"), quiet: true);
        WorldDraw.Want();
    }
}
