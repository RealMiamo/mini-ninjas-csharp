using MiniNinjas.Launcher;
using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay.Console;

/// <summary>
/// The launcher's Vanilla Enhanced, in the game: the Samurai Healing Brew, the Flask of Strong Ginseng, the Strange Brew,
/// the Burping Potion, the Essence of the Fish, the Arrow Shield, the Unstable Energy and the Flaming Oil are drunk from
/// their own models (the author 2026-12-21: "samurai healing brew looks good on the ground now but still no custom model when you
/// drink from it"; the six after it the same evening). The list is native/drink.cpp's SORTS. The game itself puts the Healing Potion's flask in the hand for every potion; the C++ part
/// (native/drink.cpp) gives the hand the right one. Their models on the ground are the launcher's (core/Potions.cs).
/// <para>
/// The built-in Flask of Speed has a model of its own too (the author 12-22), with or without Vanilla Enhanced: a spare the
/// launcher puts in every level, put on a Healing Potion flask of its own in the hand (drink.cpp).
/// </para>
/// </summary>
internal static class PotionInHand
{
    const uint FN_STEP = 0x5bfcf0;      // a potion's step, every frame of a drink (ECX = the potion)

    /// <summary>The game's code this goes by: the step, the maker of the thing in the hand, and the two that use it.</summary>
    static readonly uint[] Needs = [FN_STEP, 0x5c83f0, 0x5cc720, 0x5cc800];

    static bool _on;

    public static void Install()
    {
        if (!Options.EnhancedOn && !Options.FlaskSpeedOn) return;
        Native.DrinkSorts(Options.EnhancedOn);
        _on = Needs.All(GameExe.AsShipped) && Native.HookDrink(Mem.Va(FN_STEP));
        Win32.Log(!_on ? "potions: drunk from the Healing Potion's flask here (the game's code is not the one this is made for)"
                  : Options.EnhancedOn ? "potions: each is drunk from its own model (Vanilla Enhanced" + (Options.FlaskSpeedOn ? ", and the Flask of Speed's)" : ")")
                  : "potions: the Flask of Speed is drunk from its own model");
    }

    /// <summary>A new level: the things made in the last one are gone with it.</summary>
    public static void Forget() { if (_on) Native.DrinkForget(); }

    static IntPtr _player;
    static long _since;

    /// <summary>
    /// Every frame: two seconds into a level, the Flask of Speed's model is looked for (the author 12-22: "first time i load into a
    /// level and take a sip from flask of speed i get a lag spike before it spawns in": it was looked for at the first sip).
    /// </summary>
    public static void Tick()
    {
        if (!_on || !Options.FlaskSpeedOn) return;
        var pl = GameApi.Player();
        if (pl != _player) { _player = pl; _since = pl == IntPtr.Zero ? 0 : Environment.TickCount64; return; }
        if (_since == 0 || Environment.TickCount64 - _since < 2000) return;
        _since = 0;
        Mp.P2Body.OnGameThread(() => { if (GameApi.Player() == pl) Native.DrinkReady(); });
    }
}
