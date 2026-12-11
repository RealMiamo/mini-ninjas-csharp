using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay.Console;

/// <summary>
/// `pos` (also `position`, `player position`) -- show where the player is, teleport, and named waypoints.
/// `tp` / `teleport` followed by a position (or a waypoint's name) goes there.
/// </summary>
/// <remarks>
/// Ported from the JS console's `player position show|tp|save|goto|marks|forget`.
/// <para>
/// ⚠ READ through <see cref="GameApi.WorldPos"/> (player+0x1ac -> +0x2a8), the measured chain:
/// player+0x458 is a recomputed output that drifts.
/// </para>
/// <para>
/// ⚠ MOVE ONLY THROUGH ZFFPlayer::BeamToPosition (0x5c5250, thiscall, ret 8): arg1 = which way he is
/// turned, a WHOLE 3x3 (nine floats: 0x537d00 copies nine; the teleport trigger at 0x697e00 passes
/// the pair 0x4f94d0 fills), arg2 = the position. Memory writes never stick, and ZGEOM::SetWorldPosition
/// sends the camera out of the level.
/// </para>
/// <para>
/// ⚠ THE CRASH OF 2026-12-11 (int3 0x539833, "the way he faces is not a direction"): this used to pass
/// the first three of the nine and leave the rest zero, and from a thread of its own, in the middle of
/// the game's own step for him (0x5396f0). Either can trip that check, depending on what he was doing.
/// It now hands over the turn he already has, on the game's own thread.
/// </para>
/// </remarks>
static unsafe class Position
{
    const uint FN_BEAM = 0x5c5250, FN_MAT_POS = 0x4f94d0;
    const int WAIT_MS = 3000;
    static readonly Dictionary<string, float[]> _marks = new(StringComparer.OrdinalIgnoreCase);
    static bool _loaded;

    /// <summary>The saved waypoint names, for completion.</summary>
    public static string[] MarkNames { get { LoadMarks(); return [.. _marks.Keys.OrderBy(k => k)]; } }

    static string MarksPath => Path.Combine(Path.GetDirectoryName(Environment.ProcessPath) ?? ".", "positions.txt");

    public static void Run(string[] a, int first)
    {
        string act = a.Length > first ? a[first].ToLowerInvariant() : "show";
        var rest = a.Skip(first + 1).ToArray();
        LoadMarks();
        switch (act)
        {
            case "show" or "where":
                // ⚠ THE NUMBERS AND NOTHING ELSE: this line is copied out and typed back in after `tp`
                if (GameApi.WorldPos(out var x, out var y, out var z))
                    DevConsole.LogToCopy($"{x:0.00} {y:0.00} {z:0.00}");
                else DevConsole.Log("no player loaded");
                return;

            case "set" or "tp" or "teleport" or "goto":
                Go(rest, "pos set <x> <y> <z>   or   pos goto <waypoint>");
                return;

            case "save" or "mark":
            {
                var nm = string.Join(" ", rest).Trim();
                if (nm.Length == 0) nm = "here";
                if (!GameApi.WorldPos(out var sx, out var sy, out var sz)) { DevConsole.Log("no position to save"); return; }
                _marks[nm] = [sx, sy, sz];
                SaveMarks();
                DevConsole.Log($"saved \"{nm}\" at {sx:0.0}, {sy:0.0}, {sz:0.0}");
                return;
            }

            case "marks" or "list":
                if (_marks.Count == 0) { DevConsole.Log("no waypoints - `pos save <name>`"); return; }
                foreach (var kv in _marks) DevConsole.Log($"  {kv.Key,-16} {kv.Value[0]:0.0}, {kv.Value[1]:0.0}, {kv.Value[2]:0.0}");
                return;

            case "forget":
            {
                var nm = string.Join(" ", rest).Trim();
                if (!_marks.Remove(nm)) { DevConsole.Log($"no waypoint called \"{nm}\""); return; }
                SaveMarks();
                DevConsole.Log($"forgot \"{nm}\"");
                return;
            }

            default:
                DevConsole.Log("usage: pos [show] | pos set <x> <y> <z> | pos save <name> | pos goto <name> | pos marks | pos forget <name>");
                return;
        }
    }

    /// <summary>`tp x y z`, or `tp waypoint`.</summary>
    public static void Teleport(string[] a)
    {
        LoadMarks();
        Go([.. a.Skip(1)], a[0].ToLowerInvariant() + " <x> <y> <z>   (`pos` shows where you are; Ctrl+C then copies it, Ctrl+V pastes it here)");
    }

    static void Go(string[] rest, string usage)
    {
        var name = string.Join(" ", rest).Trim();
        if (name.Length == 0) { DevConsole.Log("usage: " + usage); return; }
        if (_marks.TryGetValue(name, out var m)) { Beam(m[0], m[1], m[2], $"\"{name}\""); return; }
        // however it is written: "1 2 3", "1, 2, 3", "x 1 y 2 z 3"
        var bits = name.Split([' ', ',', ';', ':', '=', '(', ')', '<', '>', 'x', 'y', 'z', 'X', 'Y', 'Z'], StringSplitOptions.RemoveEmptyEntries);
        var at = new List<float>();
        foreach (var b in bits) if (TryF(b, out var v)) at.Add(v); else { at.Clear(); break; }
        if (at.Count == 3) { Beam(at[0], at[1], at[2], $"{at[0]:0.0}, {at[1]:0.0}, {at[2]:0.0}"); return; }
        DevConsole.Log(bits.Length > 0 && bits.All(b => TryF(b, out _))
            ? $"a position is three numbers, that was {bits.Length}. usage: {usage}"
            : $"no waypoint called \"{name}\" - `pos marks` lists them");
    }

    static bool TryF(string s, out float v) =>
        float.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v)
        && float.IsFinite(v);

    static void Beam(float x, float y, float z, string what)
    {
        var pl = GameApi.Player();
        if (pl == IntPtr.Zero) { DevConsole.Log("no player loaded"); return; }
        DevConsole.Log($"teleporting to {what}");
        long asked = Environment.TickCount64;
        Mp.P2Body.OnGameThread(() =>
        {
            // the game was not running him (a loading screen): the spot may not even be in this level any more
            if (Environment.TickCount64 - asked > WAIT_MS) { DevConsole.Log("teleport: too late, the game was not running"); return; }
            var player = GameApi.Player();
            if (player == IntPtr.Zero || player != pl) return;
            var turn = stackalloc float[12];
            var at = stackalloc float[4];
            for (int i = 0; i < 12; i++) turn[i] = 0f;
            if (Mem.Readable(player + 4, 4) && Mem.Readable(*(IntPtr*)(player + 4), 4))
                ((delegate* unmanaged[Thiscall]<IntPtr, float*, float*, void>)Mem.Va(FN_MAT_POS))(player, turn, at);
            if (!IsTurn(turn))
            {
                Win32.Log("pos: his own turn reads as nonsense, facing him the default way");
                for (int i = 0; i < 9; i++) turn[i] = i is 2 or 4 or 6 ? 1f : 0f;      // the engine's "not turned" (0x430520)
            }
            at[0] = x; at[1] = y; at[2] = z; at[3] = 0f;
            ((delegate* unmanaged[Thiscall]<IntPtr, float*, float*, void>)Mem.Va(FN_BEAM))(player, turn, at);
            Win32.Log($"pos: beamed the player to {x:0.0}, {y:0.0}, {z:0.0} on the game thread");
        });
    }

    /// <summary>Three directions, each one long and square to the others.</summary>
    static bool IsTurn(float* m)
    {
        for (int i = 0; i < 3; i++)
            for (int k = i; k < 3; k++)
            {
                float d = m[i * 3] * m[k * 3] + m[i * 3 + 1] * m[k * 3 + 1] + m[i * 3 + 2] * m[k * 3 + 2];
                if (!(MathF.Abs(d - (i == k ? 1f : 0f)) < 0.02f)) return false;        // NaN fails this too
            }
        return true;
    }

    static void LoadMarks()
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            if (!File.Exists(MarksPath)) return;
            foreach (var line in File.ReadAllLines(MarksPath))
            {
                var p = line.Split('|');
                if (p.Length == 4 && TryF(p[1], out var x) && TryF(p[2], out var y) && TryF(p[3], out var z))
                    _marks[p[0]] = [x, y, z];
            }
        }
        catch { }
    }

    static void SaveMarks()
    {
        try
        {
            var ic = System.Globalization.CultureInfo.InvariantCulture;
            File.WriteAllLines(MarksPath, _marks.Select(kv =>
                $"{kv.Key}|{kv.Value[0].ToString(ic)}|{kv.Value[1].ToString(ic)}|{kv.Value[2].ToString(ic)}"));
        }
        catch { }
    }
}
