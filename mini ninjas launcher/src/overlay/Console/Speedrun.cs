using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay.Console;

/// <summary>
/// `speedrun on|off` (also `display speedrun`) -- an on-screen level timer.
/// </summary>
/// <remarks>
/// Starts the moment the player first MOVES in a level (more than a few units from where the level
/// put them), stops the instant the level is finished, re-arms on every new level or restart.
/// <para>
/// ⚠ "FINISHED" IS THE GAME'S OWN DECISION, read from the level-linking code around ChangeLevel:
/// <c>0x678b10</c> PrepareChangeToNextLevel (<c>upcoming = [0x9deb1c] + 1</c>, what touching the
/// end-of-level zone sets up) and <c>0x678b00</c> SetNextLevel(level) (<c>[0x9deb20] = level</c>,
/// for a level that leads somewhere specific). Both are watched; whichever fires first while the
/// clock runs stops it -- before the fade and the results screen, so those are not timed.
/// <c>[0x9deb1c]</c> is the CURRENT level index.
/// </para>
/// <para>
/// REAL time (Stopwatch), so `timescale` cannot cheat it.
/// </para>
/// </remarks>
static unsafe class Speedrun
{
    const uint FN_PREPARE_NEXT = 0x678b10, FN_SET_NEXT = 0x678b00, CUR_LEVEL = 0x9deb1c;
    const float MOVE = 40f;                // fallback only: units from the start point that count as "moved"

    static bool _on, _hooked;
    static IntPtr _player;
    static int _level = -1;
    static float _sx, _sy, _sz;
    static bool _armed, _haveStart, _running, _done;
    static long _t0, _t1;
    static volatile bool _finishFlag;

    public static void Run(string[] a, int first)
    {
        var w = a.Length > first ? a[first].ToLowerInvariant() : "on";
        switch (w)
        {
            case "on" or "enable" or "show":
                _on = true;
                Hook();
                Rearm();
                DevConsole.Log("speedrun timer ON - starts when you move, stops at the level's finish. `speedrun off` hides it.");
                return;
            case "off" or "disable" or "hide":
                _on = false;
                DevConsole.Log("speedrun timer off");
                return;
            case "reset" or "restart":
                Rearm();
                DevConsole.Log("speedrun timer reset - waiting for you to move");
                return;
            default:
                DevConsole.Log("usage: speedrun on | off | reset   (also `display speedrun`)");
                return;
        }
    }

    static void Hook()
    {
        if (_hooked) return;
        _hooked = true;
        bool a = CtxHook.Attach(Mem.Va(FN_PREPARE_NEXT), (IntPtr)(delegate* unmanaged[Cdecl]<Regs*, void>)&OnFinish);
        bool b = CtxHook.Attach(Mem.Va(FN_SET_NEXT), (IntPtr)(delegate* unmanaged[Cdecl]<Regs*, void>)&OnFinish);
        Win32.Log($"speedrun: watching the level finish (PrepareChangeToNextLevel {a}, SetNextLevel {b})");
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnFinish(Regs* r) { if (_running) _finishFlag = true; }

    static void Rearm()
    {
        _armed = true; _haveStart = false; _running = false; _done = false; _finishFlag = false;
        _inputSeen = false; _clipAtInput = IntPtr.Zero;
        _sigLines = 0; _lastSig = "";          // log what the game registers, fresh for each level
        _settle = 15;                          // frames with the player present before it can start
        _startWhy = null;
        _t0 = _t1 = 0;
    }

    // ── the start: the first ANIMATION the player's input causes ─────────────────────────────
    // The author: "the second stand up animation input starts make timer start". C01 opens with Hiro
    // sitting; the level's own opening plays without input, and the stand-up the first input
    // triggers is the start. So: note the first movement input, then start on the first clip
    // change after it -- reported by the engine's own blend/segment calls for the player, i.e. on
    // the frame the animation begins.
    static volatile bool _inputSeen;
    static IntPtr _lastClip, _clipAtInput;
    static long _inputAt;
    static int _inputKey;
    static string? _startNote;
    static readonly bool[] _wasDown = new bool[256];
    const double INPUT_WINDOW_MS = 350;      // the press must change the animation within this
    static readonly int[] MoveKeys = ['W', 'A', 'S', 'D', 0x25, 0x26, 0x27, 0x28, 0x20];

    /// <summary>From P2Body's blend and segment hooks: the player's clip (kept for the start note).</summary>
    public static void PlayerAnim(IntPtr clip)
    {
        if (!_on) return;
        var was = _lastClip;
        _lastClip = clip;
        // ⚠ THE STAND-UP: on C01 the first movement input makes the GAME start a new animation. A
        // clip change while a movement key is held, with controls on and the level settled, is the
        // game registering that input -- start on that frame.
        if (was == IntPtr.Zero || clip == was || !_armed || _running || _done || _settle > 0) return;
        if (!_controls || !MoveKeyHeld()) return;
        _t0 = Stopwatch.GetTimestamp();
        _running = true; _armed = false;
        _startWhy = $"the game started a new animation (clip 0x{(nint)was:x} -> 0x{(nint)clip:x}) while a movement key was held";
    }

    static volatile bool _controls;
    static int _settle;
    static string? _startWhy;
    static long _logUntil;
    static readonly int[] MoveKeys2 = ['W', 'A', 'S', 'D', 0x25, 0x26, 0x27, 0x28];

    static bool MoveKeyHeld()
    {
        foreach (var k in MoveKeys2)
            if ((InputBlock.RealAsyncKeyState(k) & 0x8000) != 0) return true;
        return false;
    }

    // ── the start: the GAME registering that the player moves ─────────────────────────────────
    // The author: "it needs to be based on the game registering that the player is moving, not just a key
    // pressed". A key the game ignores (intro, cutscene, menu) must not start it. Proto ZFFPlayer:
    //   +0x107f4 m_bControlsEnabled      the game is listening to the player at all
    //   +0x10b20 m_fMoveZVal, +0x10b24 m_fMoveXVal   its PROCESSED movement input
    //   +0x10adc m_vControllerSpeed[3]   the speed the controller hands the player
    //   +0x10f6c m_fTotalDistMovedLastSecond   the game's own distance moved
    const int P_CONTROLS = 0x107f4, P_MOVE_Z = 0x10b20, P_MOVE_X = 0x10b24, P_CTRL_SPEED = 0x10adc, P_DIST = 0x10f6c;
    const float EPS = 0.01f;
    static string _lastSig = "";
    static int _sigLines;

    static bool GameSaysMoving(IntPtr pl, out string why)
    {
        why = "";
        if (!Mem.Readable(pl + P_CONTROLS, 1) || !Mem.Readable(pl + P_DIST, 4)) return false;
        bool controls = *(byte*)(pl + P_CONTROLS) != 0;
        _controls = controls;
        float mz = *(float*)(pl + P_MOVE_Z), mx = *(float*)(pl + P_MOVE_X);
        var cs = (float*)(pl + P_CTRL_SPEED);
        float speed = MathF.Sqrt(cs[0] * cs[0] + cs[1] * cs[1] + cs[2] * cs[2]);
        float dist = *(float*)(pl + P_DIST);
        byte activating = Mem.Readable(pl + 0x10b12, 1) ? *(byte*)(pl + 0x10b12) : (byte)0;
        byte locked = Mem.Readable(pl + 0x10b17, 1) ? *(byte*)(pl + 0x10b17) : (byte)0;
        string sig = $"controls {(controls ? 1 : 0)} moveZ {mz:0.00} moveX {mx:0.00} ctrlSpeed {speed:0.0} "
                     + $"activatingInput {activating} movementLocked {locked} key {(MoveKeyHeld() ? 1 : 0)} "
                     + $"clip 0x{(nint)_lastClip:x} (distLastSec {dist:0.0}, not used)";
        if (sig != _lastSig && _sigLines < 80)
        {
            _lastSig = sig; _sigLines++;
            Win32.Log("speedrun: game " + sig);
        }
        if (!controls || _settle > 0) return false;
        // ⚠ NOT m_fTotalDistMovedLastSecond: it reads 24214 the frame C01 loads -- the spawn
        // placement counts as movement -- and that started the timer on the loading screen.
        bool input = float.IsFinite(mz) && float.IsFinite(mx) && (MathF.Abs(mz) > EPS || MathF.Abs(mx) > EPS);
        bool moving = float.IsFinite(speed) && speed > EPS;
        if (!(input || moving)) return false;
        why = sig;
        return true;
    }

    static int Level() => Mem.Readable(Mem.Va(CUR_LEVEL), 4) ? *(int*)Mem.Va(CUR_LEVEL) : -1;

    /// <summary>Per frame: arm on a new level, start on the first move, stop on the finish.</summary>
    public static void Tick()
    {
        if (!_on) return;
        var pl = GameApi.Player();
        int lv = Level();
        if (pl != _player || lv != _level)
        {
            // a new level, a restart or a reload -- unless the run just finished, which keeps its time
            _player = pl; _level = lv;
            if (!_done || pl == IntPtr.Zero) Rearm();
            else { Rearm(); }
        }
        if (pl == IntPtr.Zero) return;
        // level 1 is the front end (menu): never a run -- going back to it started one before
        if (_level <= 1) { _armed = false; return; }

        if (_running && _finishFlag)
        {
            _t1 = Stopwatch.GetTimestamp();
            _running = false; _done = true; _finishFlag = false;
            var s = Format(_t1 - _t0);
            DevConsole.Log($"speedrun: level {_level} finished in {s}");
            Win32.Log($"speedrun: level {_level} finished in {s}");
            return;
        }
        // the start reported from the animation hook (another thread) is logged here
        if (_running && _startWhy is not null)
        {
            Win32.Log($"speedrun: started on level {_level} - {_startWhy}");
            _startWhy = null;
            _logUntil = Environment.TickCount64 + 4000;
        }
        // keep recording what the game registers for a few seconds after the start, to tune by
        if (_running && Environment.TickCount64 < _logUntil) GameSaysMoving(pl, out _);
        if (!_armed || _running || _done) return;
        if (_settle > 0) { _settle--; GameSaysMoving(pl, out _); return; }   // let the load finish
        if (!GameSaysMoving(pl, out var why)) return;
        _t0 = Stopwatch.GetTimestamp();
        _running = true; _armed = false;
        _logUntil = Environment.TickCount64 + 4000;
        Win32.Log($"speedrun: started on level {_level} - the game registered movement input ({why})");
    }

    static string Format(long ticks)
    {
        var t = TimeSpan.FromSeconds(ticks / (double)Stopwatch.Frequency);
        return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss\.fff") : t.ToString(@"m\:ss\.fff");
    }

    /// <summary>Draw the timer, top centre. Called on the frame that is presented.</summary>
    public static void Draw()
    {
        if (!_on || _player == IntPtr.Zero || _level <= 1) return;
        string s; uint col;
        if (_running) { s = Format(Stopwatch.GetTimestamp() - _t0); col = 0xFFFFFFFF; }
        else if (_done) { s = Format(_t1 - _t0); col = 0xFF60FF60; }
        else { s = "0:00.000"; col = 0xFFB0B0B0; }
        int x = Math.Max(16, Renderer.Width / 2 - s.Length * 6);
        Renderer.DrawLine(s, x + 2, 22, 0xC0000000);     // shadow, for any background
        Renderer.DrawLine(s, x, 20, col);
    }
}
