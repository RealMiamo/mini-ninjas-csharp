namespace MiniNinjas.Overlay.Shading;

/// <summary>
/// Shading presets on disk, beside the game.
/// </summary>
/// <remarks>
/// A flat text file rather than JSON: the overlay is NativeAOT and a hand-rolled two-column format
/// costs nothing, cannot drag in a serializer, and stays readable if someone wants to edit or share
/// a preset by hand.
/// <para>
/// ⚠ WRITTEN VIA A TEMPORARY FILE. The game can be killed at any moment — mid-write is exactly when
/// — and a half-written preset file that fails to parse would silently lose every preset. The
/// replace is the last step, so the file on disk is always a complete one.
/// </para>
/// </remarks>
internal static class Store
{
    static string Path_ => System.IO.Path.Combine(AppContext.BaseDirectory, "shading_presets.txt");

    public static Dictionary<string, Dictionary<string, float>> LoadPresets()
    {
        var all = new Dictionary<string, Dictionary<string, float>>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!File.Exists(Path_)) return all;
            Dictionary<string, float>? cur = null;
            foreach (var raw in File.ReadAllLines(Path_))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line[0] == '#') continue;
                if (line[0] == '[' && line[^1] == ']')
                {
                    cur = new Dictionary<string, float>(StringComparer.Ordinal);
                    all[line[1..^1]] = cur;
                    continue;
                }
                int eq = line.IndexOf('=');
                if (eq <= 0 || cur is null) continue;
                if (float.TryParse(line[(eq + 1)..].Trim(), System.Globalization.NumberStyles.Float,
                                   System.Globalization.CultureInfo.InvariantCulture, out var v))
                    cur[line[..eq].Trim()] = v;
            }
        }
        catch { }
        return all;
    }

    public static void SavePresets(Dictionary<string, Dictionary<string, float>> all)
    {
        try
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("# Mini Ninjas shading presets. One [name] block per preset.");
            foreach (var kv in all.OrderBy(k => k.Key))
            {
                sb.AppendLine($"[{kv.Key}]");
                foreach (var p in kv.Value)
                    sb.AppendLine($"{p.Key}={p.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
                sb.AppendLine();
            }
            var tmp = Path_ + ".tmp";
            File.WriteAllText(tmp, sb.ToString());
            File.Move(tmp, Path_, overwrite: true);
        }
        catch { }
    }
}
