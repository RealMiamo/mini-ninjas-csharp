// Find the game and the launcher the way the launcher itself finds the game.
//
// The author: "just do it the same way mod launcher auto finds game".
//
// HiroInvisMod.find_mini_ninjas() reads Steam's install path out of three registry keys, pulls the
// extra library folders out of steamapps\libraryfolders.vdf, and then CONSTRUCTS the path it
// expects -- steamapps\common\Mini Ninjas\ninja.exe -- in each one. No sweeping, no guessing at
// folder names. This is the same thing, and the launcher is looked for under those same libraries,
// which is where it lives (the project sits in steamapps\common beside the game).

using Microsoft.Win32;
using System.Text.RegularExpressions;

namespace MiniNinjas.Mp;

public static class SteamFinder
{
    public const string LauncherExe = "Mini Ninjas Magic Mod Launcher.exe";

    /// <summary>Every Steam library on this machine: the install itself, plus the ones named in
    /// libraryfolders.vdf.</summary>
    public static List<string> Libraries()
    {
        var libs = new List<string>();
        void Add(string? p)
        {
            if (!string.IsNullOrWhiteSpace(p) && Directory.Exists(p) && !libs.Contains(p!))
                libs.Add(p!);
        }

        foreach (var (hive, key) in new (RegistryKey, string)[]
                 {
                     (Registry.CurrentUser, @"Software\Valve\Steam"),
                     (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Valve\Steam"),
                     (Registry.LocalMachine, @"SOFTWARE\Valve\Steam"),
                 })
        {
            try
            {
                using var k = hive.OpenSubKey(key);
                if (k is null) continue;
                foreach (var name in new[] { "InstallPath", "SteamPath" })
                    Add(k.GetValue(name) as string);
            }
            catch (Exception) { }
        }

        foreach (var lib in libs.ToList())
        {
            var vdf = Path.Combine(lib, "steamapps", "libraryfolders.vdf");
            if (!File.Exists(vdf)) continue;
            try
            {
                var text = File.ReadAllText(vdf);
                foreach (Match m in Regex.Matches(text, "\"path\"\\s*\"([^\"]+)\""))
                    Add(m.Groups[1].Value.Replace(@"\\", @"\"));
            }
            catch (Exception) { }
        }
        return libs;
    }

    /// <summary>The game folder, or "" -- the same construction the launcher uses.</summary>
    public static string FindGame()
    {
        foreach (var lib in Libraries())
        {
            var cand = Path.Combine(lib, "steamapps", "common", "Mini Ninjas");
            if (File.Exists(Path.Combine(cand, "ninja.exe"))) return cand;
        }
        return "";
    }

    /// <summary>The folder holding the launcher .exe, or "". Looked for beside this program first
    /// (the project layout), then under each Steam library's common folder, which is where the
    /// project lives. Known relative paths, one listing per library -- not a sweep.</summary>
    public static string FindLauncher()
    {
        // ⚠ THE APPS MOVED UNDER apps/. This program is now at
        // <root>\apps\csharp\mini ninjas server\ and the launcher at
        // <root>\apps\python\magic mod launcher\dev. The flat spellings are kept below so a copy
        // sitting beside the launcher in the old layout still resolves; a candidate that does not
        // exist costs one File.Exists.
        foreach (var rel in new[]
                 {
                     @"..\..\python\magic mod launcher\dev",
                     @"..\..\python\magic mod launcher",
                     @"..\..\..\apps\python\magic mod launcher\dev",
                     @"..\..\..\apps\python\magic mod launcher",
                     @"..\magic mod launcher\dev",
                     @"..\magic mod launcher",
                     @"..\..\magic mod launcher\dev",
                     @"..\..\magic mod launcher",
                     ".",
                 })
        {
            var p = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, rel));
            if (File.Exists(Path.Combine(p, LauncherExe))) return p;
        }

        foreach (var lib in Libraries())
        {
            var common = Path.Combine(lib, "steamapps", "common");
            if (!Directory.Exists(common)) continue;
            string[] dirs;
            try { dirs = Directory.GetDirectories(common); }
            catch (Exception) { continue; }
            foreach (var d in dirs)
            {
                // the project folder sits in a Steam library's common/, so d is <root>; the
                // launcher is under apps\python\ since the reorg, and directly under d before it
                foreach (var rel in new[]
                         {
                             Path.Combine(d, "apps", "python", "magic mod launcher", "dev"),
                             Path.Combine(d, "apps", "python", "magic mod launcher"),
                             Path.Combine(d, "magic mod launcher", "dev"),
                             Path.Combine(d, "magic mod launcher"),
                             d,
                         })
                {
                    if (File.Exists(Path.Combine(rel, LauncherExe))) return rel;
                }
            }
        }
        return "";
    }
}
