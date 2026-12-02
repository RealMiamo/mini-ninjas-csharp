namespace MiniNinjas.Launcher;

/// <summary>
/// Finds the Mini Ninjas install the way the Python launcher's find_mini_ninjas does: the three
/// registry keys, then every Steam library in libraryfolders.vdf.
/// <para>
/// ⚠ There can be more than one install. The session server hit this: auto-detect returned a
/// second copy on another drive with one custom level instead of eight, and everything downstream
/// looked broken. Whatever this returns is a suggestion the user can overrule, never a silent
/// default that overwrites a configured path.
/// </para>
/// </summary>
static class SteamFind
{
    public static string? FindGame()
    {
        // ⚠ PICK THE ONE THAT IS ACTUALLY BEING USED, not the first one found. There really are
        // two installs on this machine, and taking the first gave the copy with one custom level
        // instead of eight — which made the session server list almost nothing and looked like a
        // bug in everything downstream. The install carrying more content under Scenes/Locations
        // is the one being modded, so it wins; a straight tie falls back to first found.
        string? best = null;
        int bestScore = -1;
        foreach (var lib in Libraries())
        {
            var p = Path.Combine(lib, "steamapps", "common", "Mini Ninjas");
            if (!File.Exists(Path.Combine(p, "ninja.exe"))) continue;
            int score = 0;
            try
            {
                var loc = Path.Combine(p, "Scenes", "Locations");
                if (Directory.Exists(loc))
                    score = Directory.GetFiles(loc, "*.zip", SearchOption.AllDirectories).Length;
            }
            catch { }
            if (score > bestScore) { bestScore = score; best = p; }
        }
        return best;
    }

    static IEnumerable<string> Libraries()
    {
        var roots = new List<string>();
        foreach (var key in new[]
        {
            @"HKEY_CURRENT_USER\Software\Valve\Steam",
            @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam",
            @"HKEY_LOCAL_MACHINE\SOFTWARE\Valve\Steam",
        })
        {
            foreach (var name in new[] { "SteamPath", "InstallPath" })
            {
                try
                {
                    if (Microsoft.Win32.Registry.GetValue(key, name, null) is string s &&
                        Directory.Exists(s)) roots.Add(s);
                }
                catch { }
            }
        }
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots)
        {
            if (seen.Add(root)) yield return root;
            var vdf = Path.Combine(root, "steamapps", "libraryfolders.vdf");
            if (!File.Exists(vdf)) continue;
            foreach (var line in File.ReadLines(vdf))
            {
                // "path"   "D:\\SteamLibrary"
                int a = line.IndexOf("\"path\"", StringComparison.OrdinalIgnoreCase);
                if (a < 0) continue;
                int q1 = line.IndexOf('"', a + 6);
                if (q1 < 0) continue;
                int q2 = line.IndexOf('"', q1 + 1);
                if (q2 < 0) continue;
                var p = line[(q1 + 1)..q2].Replace("\\\\", "\\");
                if (Directory.Exists(p) && seen.Add(p)) yield return p;
            }
        }
    }
}
