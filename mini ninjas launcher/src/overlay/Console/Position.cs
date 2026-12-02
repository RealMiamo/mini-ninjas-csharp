using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay.Console;

/// <summary>
/// `player position` (alias `pos`) -- show where the player is, teleport, and named waypoints.
/// </summary>
/// <remarks>
/// Ported from the JS console's `player position show|tp|save|goto|marks|forget`.
/// <para>
/// ⚠ READ through <see cref="GameApi.WorldPos"/> (player+0x1ac -> +0x2a8), the measured chain:
/// player+0x458 is a recomputed output that drifts.
/// </para>
/// <para>
/// ⚠ MOVE ONLY THROUGH ZFFPlayer::BeamToPosition (0x5c5250, thiscall, ret 8): arg1 = DIRECTION,
/// arg2 = POSITION, 16-byte buffers. Swapping them beams him to the world origin and crashes.
/// Memory writes never stick, and ZGEOM::SetWorldPosition sends the camera out of the level.
/// It must NOT run inside EndScene (that killed the process); the JS ran it on Frida's own thread
/// via setTimeout, so this runs it on a short-lived thread of its own.
/// </para>
/// </remarks>
static unsafe class Position
{
    const uint FN_BEAM = 0x5c5250;
    static IntPtr _dir, _pos;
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
                if (GameApi.WorldPos(out var x, out var y, out var z))
                    DevConsole.Log($"x {x:0.00}  y {y:0.00}  z {z:0.00}   (`pos set {x:0} {y:0} {z:0}` goes back here)");
                else DevConsole.Log("no player loaded");
                return;

            case "set" or "tp" or "teleport" or "goto":
                if (rest.Length >= 3 && TryF(rest[0], out var tx) && TryF(rest[1], out var ty) && TryF(rest[2], out var tz))
                {
                    Beam(tx, ty, tz, $"{tx:0.0}, {ty:0.0}, {tz:0.0}");
                    return;
                }
                var name = string.Join(" ", rest).Trim();
                if (name.Length == 0) { DevConsole.Log("usage: pos set <x> <y> <z>   or   pos goto <waypoint>"); return; }
                if (!_marks.TryGetValue(name, out var m)) { DevConsole.Log($"no waypoint called \"{name}\" - `pos marks` lists them"); return; }
                Beam(m[0], m[1], m[2], $"\"{name}\"");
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

    static bool TryF(string s, out float v) =>
        float.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v)
        && float.IsFinite(v);

    static void Beam(float x, float y, float z, string what)
    {
        var pl = GameApi.Player();
        if (pl == IntPtr.Zero) { DevConsole.Log("no player loaded"); return; }
        if (_dir == IntPtr.Zero) { _dir = Mem.Alloc(16); _pos = Mem.Alloc(16); }
        var d = (float*)_dir; d[0] = 0f; d[1] = 0f; d[2] = 1f; d[3] = 0f;
        var p = (float*)_pos; p[0] = x; p[1] = y; p[2] = z; p[3] = 0f;
        DevConsole.Log($"teleporting to {what}");
        var t = new Thread(() =>
        {
            try
            {
                var player = GameApi.Player();
                if (player == IntPtr.Zero) return;
                // ⚠ DIRECTION FIRST, POSITION SECOND
                ((delegate* unmanaged[Thiscall]<IntPtr, float*, float*, void>)Mem.Va(FN_BEAM))
                    (player, (float*)_dir, (float*)_pos);
                Win32.Log($"pos: beamed the player to {x:0.0}, {y:0.0}, {z:0.0}");
            }
            catch (Exception e) { Win32.Log("pos: beam threw " + e.Message); }
        }) { IsBackground = true };
        t.Start();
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
