using System.Globalization;
using System.Runtime.InteropServices;
using MiniNinjas.Launcher;
using MiniNinjas.Overlay.Hooking;
using MiniNinjas.Overlay.Mp;
using MiniNinjas.Overlay.Tpf;

namespace MiniNinjas.Overlay.Console;

/// <summary>
/// `snowpile`: a pile of snow with three snowballs in it. Beside it, Space takes one (instead of jumping) and the pile
/// gets smaller (the author's idea, 2026-12-17). The ninja reaches down for it (2026-12-20, native/pickup.cpp).
/// </summary>
/// <remarks>
/// A snowball is an item of its own (<see cref="SnowballItem"/>): its own place in the bag, picture and count, thrown its own
/// way (<see cref="SnowballThrow"/>). The ball is drawn by the game as a cherry bomb; which of those are snow is decided here.
/// ⚠ The pile is drawn (Tpf/WorldDraw), but the game does not know of it: nobody bumps into it, and it is gone when the
/// level is left.
/// <para>
/// SAVED SPOTS (the author 12-22: "map out spots i want snowpiles on"): `snowpile save` writes the piles put down here to
/// snow_spots.txt (beside mods/), under the level's own name; `snowpile list` shows them, `snowpile unsave` takes the
/// nearest out again. With the Snowballs mod on, each time a level is loaded its saved piles are there, full. They are put
/// down without their ground (WorldDraw.Thing.On null): WorldDraw looks for it when the player comes near.
/// </para>
/// <para>
/// BUILT-IN SPOTS (the author 12-23, her piles in C10_WinterRange): <see cref="BuiltInSpots"/> come with the Snowballs mod, for
/// everyone, beside the ones in snow_spots.txt (a saved spot within <see cref="SameSpot"/> of a built-in one is that one).
/// `unsave` can't take them out. To add more: `snowpile save` in the game, then copy the lines of snow_spots.txt here.
/// </para>
/// </remarks>
internal static unsafe class SnowPile
{
    const float Near = 140, NearUp = 130;           // centimetres; the pile itself is 130 wide
    const uint ENGINE = 0x863810;                   // -> +0xa8 -> the scene; +0xd0 of that: the game is paused (its menu is open)

    sealed class Pile { public int Left = 3; public bool Saved, BuiltIn; public required WorldDraw.Thing Thing; }

    static readonly List<Pile> _piles = [];
    static WorldDraw.Search? _looking;
    static F3 _from;
    static IntPtr _player;
    static long _gone, _had = -100000, _sayUntil;
    static bool _spaceWas, _holding;
    static volatile bool _asking;
    static string _say = "";
    static readonly Random _any = new();

    /// <summary>The game is not to hear about Space now: it takes a snowball.</summary>
    public static volatile bool HoldSpace;

    // ── the command ─────────────────────────────────────────────────────────────────────────

    public static void Run(string[] a)
    {
        var what = a.Length > 1 ? a[1].ToLowerInvariant() : "";
        // the launcher's built-in "Snowballs" mod (Options.SnowballsOn): off, there are none
        if (!Options.SnowballsOn && what is not ("clear" or "remove" or "off")) { DevConsole.Log(Options.SnowballsOffText); return; }
        switch (what)
        {
            case "" or "spawn" or "here": break;
            case "clear" or "remove" or "off":
            {
                int put = _piles.Count(p => !p.Saved), saved = _piles.Count - put;
                DevConsole.Log((put == 0 ? "there is no snow pile you put down here" : $"{put} snow pile{(put == 1 ? "" : "s")} taken away")
                               + (saved > 0 ? $"; the {saved} saved one{(saved == 1 ? "" : "s")} stay (`snowpile unsave` beside one takes it out)" : ""));
                if (saved == 0) Forget();
                else foreach (var p in _piles.Where(p => !p.Saved).ToList()) Drop(p);
                return;
            }
            case "list" or "spots" or "where":
                List();
                return;
            case "save" or "mark":
                Save();
                return;
            case "unsave" or "unmark" or "forget":
                Unsave();
                return;
            case "show":
                DevConsole.Log($"{_piles.Count} snow pile(s) here{string.Concat(_piles.Select(p => $"  [{p.Left} left{(p.Thing.Drawn ? "" : ", not drawn yet")}]"))}; {SnowballItem.Count} snowballs in your bag");
                return;
            case "bright" or "brightness":
                if (a.Length > 2 && float.TryParse(a[2].TrimEnd('%'), out var n) && n is >= 10 and <= 400) { WorldDraw.Brightness = n / 100; WorldDraw.Refresh(); }
                DevConsole.Log($"the snow is {WorldDraw.Brightness * 100:0}% bright (100 = normal)");
                return;
            case "look" or "shader":
                // (the author 12-21: "needs too be affected by the levels shaders"; the old look stays to compare)
                if (a.Length > 2) WorldDraw.GameLook = a[2].ToLowerInvariant() is not ("own" or "old" or "off" or "0");
                DevConsole.Log(WorldDraw.GameLook ? "the snow is drawn by the level's own shaders (`snowpile look own`: by its own, as before)"
                                                  : "the snow is drawn by its own small shader (`snowpile look game`: by the level's)");
                return;
            default: DevConsole.Log("usage: snowpile | snowpile list | snowpile save | snowpile unsave | snowpile clear | snowpile bright <percent> | snowpile look <game|own> | snowpile show"); return;
        }
        if (!GameApi.WorldPos(out var x, out var y, out var z)) { DevConsole.Log("no player - load a level first"); return; }
        if (_looking is not null) { DevConsole.Log("the last one is still being put down"); return; }
        if (_piles.Count(p => !p.Saved) >= 12) { DevConsole.Log("you put down 12 snow piles here already - `snowpile save` keeps them, `snowpile clear` takes them away"); return; }
        if (!WorldDraw.Want() || WorldDraw.Failed) { DevConsole.Log("the snow pile can't be shown in this game (overlay.log says why)"); return; }
        _player = GameApi.Player();
        _gone = 0;
        _from = new(x, y, z);
        _looking = WorldDraw.FindGround(_from);
    }

    /// <summary>The ground around has been looked at: put the pile on it, a step in front of the player.</summary>
    static void Place(WorldDraw.Search s)
    {
        if (!s.Ok) { DevConsole.Log($"no snow pile: {s.Why}"); return; }
        float feet = WorldDraw.Under(_from, 60, 200, out _, out var ground, out _) ? ground.Y : _from.Y;
        var ahead = s.Ahead.Length() > 0.5f ? s.Ahead : new F3(0, 0, 1);
        // (a little to the side: right in front, the player is in the way of seeing it)
        var side = new F3(ahead.Z, 0, -ahead.X);
        foreach (float far in (ReadOnlySpan<float>)[120, 90, 60, 0])
        {
            var spot = (_from + ahead * far + side * (far * 0.35f)) with { Y = feet };
            if (!WorldDraw.Under(spot, 45, 90, out var host, out var at, out _)) continue;

            // it lies the way the ground around it does: the slope that fits eight points at its rim best
            const float rim = 48;
            float sx = 0, sz = 0, sum = 0;
            for (int i = 0; i < 8; i++)
            {
                var (sin, cos) = MathF.SinCos(i * MathF.PI / 4);
                float dy = WorldDraw.Under(at + new F3(cos * rim, 0, sin * rim), 35, 35, out _, out var p, out _) ? p.Y - at.Y : 0;
                sx += dy * cos; sz += dy * sin; sum += dy;
            }
            sx = Math.Clamp(sx / 4 / rim, -0.6f, 0.6f); sz = Math.Clamp(sz / 4 / rim, -0.6f, 0.6f);
            var up = F3.Normalize(new(-sx, 1, -sz));
            // the side with the snowballs (Z of the model) to the player, not always the same way
            float turn = MathF.Atan2(-ahead.X, -ahead.Z) + _any.NextSingle() * 0.8f - 0.4f;
            var right = F3.Normalize(F3.Cross(up, new(MathF.Sin(turn), 0, MathF.Cos(turn))));
            var t = new WorldDraw.Thing
            {
                Model = 3, On = host, X = right, Y = up, Z = F3.Cross(right, up),
                At = at with { Y = at.Y + sum / 8 * 0.7f - 1.5f },
            };
            WorldDraw.Add(t);
            _piles.Add(new Pile { Thing = t });
            Win32.Log($"snow pile: at {t.At.X:0},{t.At.Y:0},{t.At.Z:0} ({far:0} in front of {_from.X:0},{_from.Y:0},{_from.Z:0}, ground {feet:0}), slope {sx:0.00} {sz:0.00}");
            DevConsole.Log("a snow pile with 3 snowballs, in front of you. Close the console and press Space beside it to take one.");
            return;
        }
        Win32.Log($"snow pile: no ground within reach of {_from.X:0},{_from.Y:0},{_from.Z:0}");
        DevConsole.Log("no ground to put a snow pile on here - try a step further");
    }

    // ── saved spots ─────────────────────────────────────────────────────────────────────────

    const uint CUR_LEVEL = 0x9deb1c, SCENE_TABLE = 0x8332c4;     // the level now (index = place in the table + 2); the scenes' paths
    const float SameSpot = 100, Beside = 400;       // centimetres: a pile this near a saved spot is that spot; `unsave` reaches this far

    sealed class Spot(string level, F3 at, F3 up, F3 right)
    {
        public readonly string Level = level;
        public readonly F3 At = at, Up = up, Right = right;
    }

    static IntPtr _spotsFor;                        // the player the level's saved piles were put down for

    /// <summary>Spots that come with the Snowballs mod (as lines of snow_spots.txt): the author's, 2026-12-23.</summary>
    /// <remarks>C10: worked out from her overlay.log ("snow pile: at", its slope, and where she stood: the snowballs' side faces there).
    /// C12, C13 (both), C14: her snow_spots.txt as `snowpile save` wrote it (25 piles in 5 levels).</remarks>
    static readonly string[] BuiltInLines =
    [
        "C10_WinterRange\t145.0 1278.0 20155.0\t0.0000 1.0000 0.0000\t-0.9991 0.0000 0.0424",
        "C10_WinterRange\t1622.0 1278.0 18888.0\t0.0000 1.0000 0.0000\t-0.9999 0.0000 0.0101",
        "C10_WinterRange\t6080.0 1355.0 14158.0\t0.0199 0.9974 0.0698\t-0.9990 0.0170 0.0424",
        "C10_WinterRange\t6030.0 3294.0 7040.0\t0.1675 0.9851 -0.0394\t-0.6854 0.1451 0.7136",
        "C10_WinterRange\t1765.0 4802.0 4019.0\t0.1289 0.9915 0.0198\t0.9138 -0.1265 0.3859",
        "C10_WinterRange\t7.0 4925.0 960.0\t0.0400 0.9988 -0.0300\t-0.9979 0.0414 0.0496",
        "C10_WinterRange\t1977.0 4826.0 391.0\t-0.0400 0.9992 0.0100\t0.7592 0.0239 0.6504",
        "C14_Final_Approach\t2204.0 -1190.8 -7100.1\t0.0184 0.9633 -0.2678\t-0.3881 0.2537 0.8860",
        "C14_Final_Approach\t1147.2 -873.9 -4651.7\t0.0479 0.9880 -0.1467\t-0.9687 0.0818 0.2342",
        "C14_Final_Approach\t2636.3 3596.1 5294.1\t-0.0000 1.0000 -0.0000\t-0.8252 -0.0000 0.5649",
        "C12_SnowCanyon\t43622.4 -154962.1 -136791.7\t0.0645 0.9979 0.0001\t-0.9186 0.0593 0.3908",
        "C12_SnowCanyon\t51391.8 -154896.9 -132982.9\t0.0456 0.9959 -0.0778\t-0.9293 0.0709 0.3624",
        "C13_The_Big_Jump\t47795.9 -11606.4 4690.6\t0.1258 0.9831 -0.1331\t-0.6950 0.1831 0.6953",
        "C13_The_Big_Jump\t101726.9 -26533.2 1691.1\t0.2349 0.9718 -0.0213\t-0.9410 0.2219 -0.2556",
        "C13_The_Big_Jump\t103948.0 -26002.2 1917.1\t0.0497 0.9806 -0.1894\t-0.8771 0.1335 0.4613",
        "C13_The_Big_Jump\t93022.2 -27620.8 -2511.3\t0.0000 1.0000 0.0000\t0.7195 0.0000 -0.6944",
        "C13_Volcanos_Shadow\t-53694.5 9552.4 10846.6\t-0.0864 0.9961 -0.0150\t0.9472 0.0868 0.3087",
        "C13_Volcanos_Shadow\t-53361.7 9609.6 11364.2\t-0.1676 0.9849 -0.0433\t0.4202 0.1111 0.9006",
        "C13_Volcanos_Shadow\t-36593.7 3890.9 11937.1\t0.0128 0.9992 0.0390\t-0.6241 -0.0225 0.7810",
        "C13_Volcanos_Shadow\t-19538.5 -511.8 5973.2\t0.1095 0.9919 -0.0640\t0.6142 -0.0169 0.7890",
        "C13_Volcanos_Shadow\t5721.7 -7653.0 12752.0\t-0.0880 0.9956 -0.0318\t0.9958 0.0888 0.0234",
        "C13_Volcanos_Shadow\t1979.5 -8773.0 11673.8\t0.0874 0.9956 0.0337\t0.1292 -0.0449 0.9906",
        "C13_Volcanos_Shadow\t10065.1 -8944.6 7759.5\t0.0139 0.9997 -0.0202\t-0.8063 0.0232 0.5911",
        "C13_Volcanos_Shadow\t23981.9 -9597.6 5223.8\t0.0181 0.9998 -0.0124\t0.3482 0.0053 0.9374",
        "C13_Volcanos_Shadow\t38986.6 -10429.7 5459.5\t0.0510 0.9761 0.2113\t0.8031 -0.1659 0.5723",
    ];

    static List<Spot>? _builtIn;
    static List<Spot> BuiltInSpots => _builtIn ??= ParseSpots(BuiltInLines, "built-in spots");

    /// <summary>The level's spots: the built-in ones, and the player's own that are not one of those.</summary>
    static List<Spot> SpotsOf(string level, out int builtIn)
    {
        var all = BuiltInSpots.Where(s => s.Level.Equals(level, StringComparison.OrdinalIgnoreCase)).ToList();
        builtIn = all.Count;
        foreach (var s in ReadSpots())
            if (s.Level.Equals(level, StringComparison.OrdinalIgnoreCase) && !IsBuiltIn(level, s.At)) all.Add(s);
        return all;
    }

    static bool IsBuiltIn(string level, F3 at) =>
        BuiltInSpots.Exists(s => s.Level.Equals(level, StringComparison.OrdinalIgnoreCase) && Flat(s.At, at) < SameSpot && MathF.Abs(s.At.Y - at.Y) < NearUp);

    /// <summary>Another level (another player): its saved piles are put down, full.</summary>
    static void Spots()
    {
        if (!Options.SnowballsOn) return;
        var pl = GameApi.Player();
        if (pl == _spotsFor) return;
        _spotsFor = pl;
        if (pl == IntPtr.Zero || LevelName() is not { } level) return;
        var mine = SpotsOf(level, out int builtIn);
        if (mine.Count == 0) return;
        if (!WorldDraw.Want() || WorldDraw.Failed) { Win32.Log($"snow pile: {mine.Count} saved pile(s) of {level}, but they can't be shown in this game"); return; }
        if (pl != _player) Forget();                // (what was put down before is gone with its level)
        _player = pl; _gone = 0;
        for (int i = 0; i < mine.Count; i++) Lay(mine[i], i < builtIn);
        Win32.Log($"snow pile: {mine.Count} saved pile(s) of {level} put down ({builtIn} built in; they are drawn once their ground is near)");
    }

    /// <summary>A saved pile, without its ground: WorldDraw looks for that when the player comes near (as for a pile whose ground went).</summary>
    static void Lay(Spot s, bool builtIn)
    {
        var t = new WorldDraw.Thing { Model = 3, At = s.At, X = s.Right, Y = s.Up, Z = F3.Cross(s.Right, s.Up) };
        WorldDraw.Add(t);
        _piles.Add(new Pile { Thing = t, Saved = true, BuiltIn = builtIn });
    }

    /// <summary>`snowpile list`: every pile here, where it is, and whether it is saved.</summary>
    static void List()
    {
        var level = LevelName();
        int builtIn = 0, saved = level is null ? 0 : SpotsOf(level, out builtIn).Count - builtIn;
        DevConsole.Log($"{level ?? "this level (its name is not known)"}: {_piles.Count} snow pile(s) here, {(builtIn > 0 ? $"{builtIn} built in, " : "")}{saved} saved in {SpotsPath}");
        bool me = GameApi.WorldPos(out var x, out var y, out var z);
        int i = 0;
        foreach (var p in _piles)
        {
            var at = p.Thing.At;
            string far = me ? $", {new F3(at.X - x, at.Y - y, at.Z - z).Length() / 100:0.0} m from you" : "";
            var line = string.Create(CultureInfo.InvariantCulture, $"  {++i}. {(p.BuiltIn ? "built in" : p.Saved ? "saved" : "not saved")}  at {at.X:0} {at.Y:0} {at.Z:0}{far}  ({p.Left} left{(p.Thing.Drawn ? "" : ", not drawn yet")})");
            DevConsole.Log(line);
            Win32.Log($"snow pile list {level}:{line}");
        }
        if (_piles.Any(p => !p.Saved)) DevConsole.Log("`snowpile save` keeps the ones not saved: they are in this level each time it is loaded with the Snowballs mod on");
    }

    /// <summary>`snowpile save`: the piles put down here become part of the level.</summary>
    static void Save()
    {
        if (LevelName() is not { } level) { DevConsole.Log("the level's name is not known - load a level first"); return; }
        var all = ReadSpots();
        int added = 0, had = 0;
        foreach (var p in _piles.Where(p => !p.Saved))
        {
            var t = p.Thing;
            if (IsBuiltIn(level, t.At) || all.Exists(s => s.Level.Equals(level, StringComparison.OrdinalIgnoreCase) && Flat(s.At, t.At) < SameSpot && MathF.Abs(s.At.Y - t.At.Y) < NearUp)) had++;
            else { all.Add(new Spot(level, t.At, t.Y, t.X)); added++; }
            p.Saved = true;
        }
        if (added + had == 0) { DevConsole.Log("there is no snow pile you put down here to save (`snowpile` puts one down)"); return; }
        if (added > 0 && !WriteSpots(all)) return;
        int now = SpotsOf(level, out _).Count;
        DevConsole.Log($"{added} snow pile(s) saved for {level}{(had > 0 ? $" ({had} were saved already)" : "")}: {now} in this level now, each time it is loaded with the Snowballs mod on");
        Win32.Log($"snow pile: {added} saved for {level}, {now} there now ({SpotsPath})");
    }

    /// <summary>`snowpile unsave`: the saved pile nearest to the player is taken out of the level (and away).</summary>
    static void Unsave()
    {
        if (LevelName() is not { } level) { DevConsole.Log("the level's name is not known - load a level first"); return; }
        if (!GameApi.WorldPos(out var x, out var y, out var z)) { DevConsole.Log("no player - load a level first"); return; }
        var me = new F3(x, y, z);
        var all = ReadSpots();
        Spot? best = null;
        foreach (var s in all)
            if (s.Level.Equals(level, StringComparison.OrdinalIgnoreCase) && (s.At - me).Length() < Beside && (best is null || (s.At - me).Length() < (best.At - me).Length()))
                best = s;
        // (a built-in one nearer than the nearest of the player's own: that is the one meant, and it can't go)
        foreach (var s in BuiltInSpots)
            if (s.Level.Equals(level, StringComparison.OrdinalIgnoreCase) && (s.At - me).Length() < Math.Min(Beside, best is null ? Beside : (best.At - me).Length()))
            {
                DevConsole.Log($"the snow pile {(s.At - me).Length() / 100:0.0} m from you comes with the Snowballs mod: it can't be taken out");
                return;
            }
        if (best is null) { DevConsole.Log($"no saved snow pile within {Beside / 100:0} m of you (`snowpile list` shows where they are)"); return; }
        all.Remove(best);
        if (!WriteSpots(all)) return;
        foreach (var p in _piles.Where(p => p.Saved && !p.BuiltIn && Flat(p.Thing.At, best.At) < SameSpot).ToList()) Drop(p);
        int left = SpotsOf(level, out _).Count;
        DevConsole.Log($"the saved snow pile {(best.At - me).Length() / 100:0.0} m from you is out of {level} ({left} saved there now)");
        Win32.Log($"snow pile: unsaved {best.At.X:0},{best.At.Y:0},{best.At.Z:0} of {level}, {left} there now");
    }

    static float Flat(F3 a, F3 b) => new F3(a.X - b.X, 0, a.Z - b.Z).Length();

    /// <summary>The level's own name (its scene file's, without _Main.gms; a custom level's too: it has the free place in the table).</summary>
    static string? LevelName()
    {
        try
        {
            var a = Mem.Va(CUR_LEVEL);
            if (!Mem.Readable(a, 4)) return null;
            int i = *(int*)a;
            if (i is < 2 or > 24) return null;
            var e = Mem.Va(SCENE_TABLE) + (i - 2) * 4;
            if (!Mem.Readable(e, 4)) return null;
            var s = *(byte**)e;
            var name = new System.Text.StringBuilder();
            for (int k = 0; k < 260 && s != null && Mem.Readable((IntPtr)(s + k), 1) && s[k] != 0; k++) name.Append((char)s[k]);
            var file = Path.GetFileNameWithoutExtension(name.ToString().Replace('\\', '/').Split('/')[^1]);
            if (file.EndsWith("_Main", StringComparison.OrdinalIgnoreCase)) file = file[..^5];
            return file.Length > 0 && !file.Any(char.IsWhiteSpace) ? file : null;
        }
        catch { return null; }
    }

    /// <summary>Beside mods/ (the launcher's folder: the game copy in it is made again now and then), else beside the game.</summary>
    static string SpotsPath
    {
        get
        {
            var here = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
            var up = Path.GetDirectoryName(here);
            return Path.Combine(up is not null && Directory.Exists(Path.Combine(up, "mods")) ? up : here, "snow_spots.txt");
        }
    }

    static List<Spot> ReadSpots()
    {
        try { return File.Exists(SpotsPath) ? ParseSpots(File.ReadAllLines(SpotsPath), "snow_spots.txt") : []; }
        catch (Exception e) { Win32.Log("snow pile: snow_spots.txt: " + e.Message); return []; }
    }

    static List<Spot> ParseSpots(IEnumerable<string> lines, string from)
    {
        var all = new List<Spot>();
        try
        {
            var n = new float[9];
            foreach (var line in lines)
            {
                var w = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (w.Length < 10 || w[0].StartsWith('#')) continue;
                bool ok = true;
                for (int i = 0; i < 9 && ok; i++) ok = float.TryParse(w[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out n[i]) && float.IsFinite(n[i]);
                F3 up = new(n[3], n[4], n[5]), right = new(n[6], n[7], n[8]);
                if (!ok || up.Length() < 0.5f || right.Length() < 0.5f) { Win32.Log($"snow pile: {from}: a line not understood: " + line); continue; }
                all.Add(new Spot(w[0], new(n[0], n[1], n[2]), F3.Normalize(up), F3.Normalize(right)));
            }
        }
        catch (Exception e) { Win32.Log($"snow pile: {from}: " + e.Message); }
        return all;
    }

    static bool WriteSpots(List<Spot> all)
    {
        try
        {
            var sb = new System.Text.StringBuilder();
            sb.Append("# Snow piles that are part of a level when the launcher's Snowballs mod is on.\n");
            sb.Append("# In the game's console: `snowpile save` adds the piles you put down, `snowpile unsave` takes out the saved one nearest to you, `snowpile list` shows them.\n");
            sb.Append("# level   x y z (centimetres)   up: x y z   right: x y z\n");
            foreach (var s in all.OrderBy(s => s.Level, StringComparer.OrdinalIgnoreCase))     // (stable: within a level, as they were saved)
                sb.Append(string.Create(CultureInfo.InvariantCulture,
                    $"{s.Level}\t{s.At.X:0.0} {s.At.Y:0.0} {s.At.Z:0.0}\t{s.Up.X:0.0000} {s.Up.Y:0.0000} {s.Up.Z:0.0000}\t{s.Right.X:0.0000} {s.Right.Y:0.0000} {s.Right.Z:0.0000}\n"));
            var tmp = SpotsPath + ".new";
            File.WriteAllText(tmp, sb.ToString());
            File.Move(tmp, SpotsPath, true);
            return true;
        }
        catch (Exception e)
        {
            Win32.Log("snow pile: snow_spots.txt not written: " + e.Message);
            DevConsole.Log("the snow pile spots could not be saved: " + e.Message);
            return false;
        }
    }

    // ── every frame (EndScene) ──────────────────────────────────────────────────────────────

    public static void Tick()
    {
        Spots();
        if (_looking is null && _piles.Count == 0 && !SnowballItem.Active && !WorldDraw.BombsAreSnow) return;
        long now = Environment.TickCount64;
        SnowballItem.Tick(now);
        if (SnowballItem.Count > 0) _had = now;
        WorldDraw.BombsAreSnow = now - _had < 6000 || SnowballThrow.Any;        // (the last one still looks like one until it is gone)

        // another level (or none): what was here is gone
        var pl = GameApi.Player();
        if (pl != _player && (_piles.Count > 0 || _looking is not null))
        {
            HoldSpace = false;
            if (_gone == 0) _gone = now;
            if (pl != IntPtr.Zero || now - _gone > 1000) Forget();
            return;
        }
        _gone = 0;

        if (_looking is { Done: true } s) { _looking = null; Place(s); }

        Pile? by = null;
        if (_piles.Count > 0 && !DevConsole.Open && !Paused() && GameApi.WorldPos(out var x, out var y, out var z))
        {
            float nearest = Near;
            foreach (var p in _piles)
            {
                float far = new F3(p.Thing.At.X - x, 0, p.Thing.At.Z - z).Length();
                if (p.Left == 0 || far >= nearest || MathF.Abs(p.Thing.At.Y - y) > NearUp) continue;
                nearest = far; by = p;
            }
        }
        bool space = (InputBlock.RealAsyncKeyState(0x20) & 0x8000) != 0 && GetForegroundWindow() == D3D9Hook.GameWindow;
        Reaching(by);
        if (by is not null && space && !_spaceWas) { Take(by); _holding = true; }
        if (!space) _holding = false;
        _spaceWas = space;
        // ⚠ until it is let go again, or the last ball of a pile would also be a jump
        HoldSpace = by is not null || _holding || _reach is not null;
        _by = by;
    }
    static Pile? _by;

    // ── taking one ──────────────────────────────────────────────────────────────────────────

    static Pile? _reach;                            // the ninja is reaching down to this one
    static bool _has, _again;                       // the ball is out of it; Space was pressed once more meanwhile
    static WorldDraw.Thing? _held;                  // the ball in the hand
    static bool? _moves;                            // the functions it needs are the ones it is made for

    /// <summary>Space: the ninja reaches down, and has it when the hand is there. While they can't (in the air, in a fight), they just have it.</summary>
    static void Take(Pile p)
    {
        if (_asking) return;                        // (the one before is still being put in the bag)
        if (_reach is not null) { _again = true; return; }
        if (_moves is null)
        {
            _moves = true;
            foreach (uint at in (ReadOnlySpan<uint>)[0x423f90, 0x4f9430, 0x526000, 0x529570, 0x5e2bf0, 0x5eeef0, 0x5fecd0])
                _moves &= GameExe.AsShipped(at);
            if (_moves == false) Win32.Log("snow pile: nobody reaches down for a snowball here (a function of the game is another)");
        }
        if (_moves == false || SnowballItem.Failed || SnowballItem.Full) { Put(p); return; }
        _asking = true;
        var (pl, at0) = (_player, p.Thing.At);
        P2Body.OnGameThread(() =>
        {
            int how = 0;
            try { if (GameApi.Player() == pl) how = Native.Reach(pl, at0); }
            catch (Exception e) { Win32.Log("snow pile: " + e.Message); }
            GameApi.Queue(() =>
            {
                _asking = false;
                if (!_piles.Contains(p)) return;
                if (how > 0) { _reach = p; _has = _again = false; }
                else if (how == 0) Put(p);
            });
        });
    }

    /// <summary>Every frame while they reach down.</summary>
    static void Reaching(Pile? by)
    {
        if (_reach is not { } p) return;
        int how = Native.Reached(out var hand);
        if (how >= 2 && !_has) { _has = true; Put(p); }
        if (_held is { } h) h.At = hand;
        if (how is 1 or 2) return;
        // over, or broken off: by a blow, or because they attack
        if (_held is not null) WorldDraw.Remove(_held);
        _held = null;
        _reach = null;
        if (_again && how == 3 && by == p) Take(p);
        _again = false;
    }

    /// <summary>One ball less in the pile, one more in the bag.</summary>
    static void Put(Pile p)
    {
        _asking = true;
        SnowballItem.Give(1, got => GameApi.Queue(() =>
        {
            _asking = false;
            if (got < 0) { Say("You can't take snowballs in this game", Environment.TickCount64); return; }
            if (got == 0) { Win32.Log("snow pile: the bag took none"); return; }        // (the game says so itself)
            if (p.Left > 0) p.Left--;
            p.Thing.Model = p.Left;
            if (_reach == p && _has && Native.Reached(out var hand) == 2)
                WorldDraw.Add(_held = new() { Model = WorldDraw.Snowball, On = p.Thing.By ?? p.Thing.On, At = hand, X = p.Thing.X, Y = p.Thing.Y, Z = p.Thing.Z });
            Win32.Log($"snow pile: a snowball taken{(_reach == p ? " by hand" : "")}, {p.Left} left in it, {SnowballItem.Count} in the bag");
        }));
    }

    // ── which of the balls are snow ─────────────────────────────────────────────────────────

    /// <summary>
    /// The game is drawing a bomb at <paramref name="at"/>: is it one of ours? The one in the player's hand
    /// (<paramref name="held"/>: the model for that) is when the snowballs were used last; one that flies is known by its throw.
    /// </summary>
    public static bool IsSnow(F3 at, bool held)
    {
        if (!GameApi.WorldPos(out var x, out var y, out var z)) return !held && SnowballThrow.IsAt(at);
        float side = new F3(at.X - x, 0, at.Z - z).Length(), up = at.Y - y;
        // (one just picked up, which the game floats above them: known by just where it stands, WorldDraw.FloatBall)
        if (!held) return SnowballThrow.IsAt(at);
        return side < 110 && up is > 20 and < 200 && SnowballItem.InHand();
    }

    /// <summary>A pile taken away (the others stay).</summary>
    static void Drop(Pile p)
    {
        _piles.Remove(p);
        WorldDraw.Remove(p.Thing);
        if (_by == p) _by = null;
        if (_reach == p)
        {
            if (_held is not null) WorldDraw.Remove(_held);
            _held = null; _reach = null; _has = _again = false;
        }
        HoldSpace = false;
    }

    static void Forget()
    {
        WorldDraw.Clear();
        _piles.Clear();
        _looking = null;
        _by = _reach = null;
        _held = null;
        _has = _again = false;
        HoldSpace = false;
    }

    static bool Paused()
    {
        try
        {
            var e = *(IntPtr*)Mem.Va(ENGINE);
            if (e == IntPtr.Zero || !Mem.Readable(e + 0xa8, 4)) return false;
            var s = *(IntPtr*)(e + 0xa8);
            return s != IntPtr.Zero && Mem.Readable(s + 0xd0, 1) && *(byte*)(s + 0xd0) != 0;
        }
        catch { return false; }
    }

    static void Say(string s, long now) { _say = s; _sayUntil = now + 2200; }

    /// <summary>The line at the bottom of the screen, beside a pile.</summary>
    public static void Draw()
    {
        if (_by is null && _say.Length == 0) return;
        if (DevConsole.Open) return;
        int y = Renderer.ScreenH * 80 / 100;
        long now = Environment.TickCount64;
        if (_say.Length > 0 && now < _sayUntil) Renderer.Centered(_say, y - Renderer.ScreenH / 28, 0xFFFFFFFF);
        else _say = "";
        if (_by is { Left: > 0 } p) Renderer.Centered($"Space: take a snowball  ({p.Left} left)", y, 0xFFE4F1FF);
    }

    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
}
