// Start game copies that join a server -- what the Mod Studio panel's "Launch N" did, in the
// window that now owns the servers.
//
// The author: "can you add the option too add copies into our new mini ninjas server exe ... so we can
// play test", then "why does it tell me too add python? i should just need the file location for
// mod studio" and "it shoudl auto find it".
//
// So: no Python, and nothing to fill in.
//
// ⚠ NO PYTHON AT ALL ANY MORE, AND NO SINGLE WORKER. This used to run the Mod Launcher's
// `runtime_hooks.py` -- one worker process that spawned every copy, because two Frida workers kill
// each other's game. The launcher is C# now and its in-game side is a native dll, so each copy is
// completely independent: one `mninject.exe` per copy, which starts ninja.exe suspended, puts the
// overlay inside it, and resumes it. Nothing is shared between copies, so nothing can clash.
//
// What the overlay does for a copy, which is what the worker used to do:
//   * renames the engine's named mutex and events so a second instance can run at all;
//   * forces the device windowed, because two fullscreen D3D9 devices cannot share a display;
//   * keeps an unfocused copy playing, and stops it stealing the cursor;
//   * joins the session by itself and reports where its player is.

using System.Diagnostics;

namespace MiniNinjas.Mp;

public static class CopyLauncher
{
    private const string InjectExe = "mninject.exe";
    private const string OverlayDll = "MiniNinjasOverlay.dll";

    /// <summary>What copies will be started with, and what is missing if they cannot be.</summary>
    public sealed class Setup
    {
        /// <summary>The 32-bit injector that starts a copy and puts the overlay in it.</summary>
        public string Inject = "";
        /// <summary>The overlay dll it injects.</summary>
        public string Overlay = "";
        public string GameExe = "";
        public string Problem = "";
        /// <summary>The launcher folder these were found in.</summary>
        public string FoundIn = "";
        public bool Ready => Problem.Length == 0;
    }

    /// <summary>Find the launcher's tools and the game. <paramref name="launcherDir"/> is the
    /// Settings value and may be empty, in which case this looks in the obvious places.</summary>
    public static Setup Find(string gameDir, string? launcherDir = null, string? unused = null)
    {
        var s = new Setup();

        if (!string.IsNullOrWhiteSpace(gameDir))
        {
            var exe = Path.Combine(gameDir, "ninja.exe");
            if (File.Exists(exe)) s.GameExe = exe;
        }

        foreach (var root in CandidateRoots(gameDir, launcherDir))
        {
            if (!Directory.Exists(root)) continue;
            // ⚠ TWO SPELLINGS: the launcher keeps them in `tools\`, and a build or a copy that was
            // unpacked flat has them beside the exe. Both cost one File.Exists.
            foreach (var sub in new[] { "tools", "" })
            {
                var dir = sub.Length > 0 ? Path.Combine(root, sub) : root;
                var inject = Path.Combine(dir, InjectExe);
                var overlay = Path.Combine(dir, OverlayDll);
                if (!File.Exists(inject) || !File.Exists(overlay)) continue;
                s.Inject = inject;
                s.Overlay = overlay;
                s.FoundIn = root;
                break;
            }
            if (s.Inject.Length > 0) break;
        }

        if (s.Inject.Length == 0)
            s.Problem = string.IsNullOrWhiteSpace(launcherDir)
                ? "the Mod Launcher was not found. Set its folder in Settings -- the one with " +
                  "\"" + SteamFinder.LauncherExe + "\" and a \"tools\" folder in it."
                : $"no tools\\{InjectExe} and tools\\{OverlayDll} under '{launcherDir}' " +
                  "(build the launcher's overlay: build-overlay.cmd)";
        else if (s.GameExe.Length == 0)
            s.Problem = "ninja.exe was not found in the game folder on the main window";
        return s;
    }

    /// <summary>Where to look, best first. The Settings value is tried in the three spellings a
    /// person might reasonably pick -- the launcher folder, its dev folder, or a file inside it --
    /// because getting that wrong is not a mistake worth an error message.</summary>
    private static IEnumerable<string> CandidateRoots(string gameDir, string? launcherDir)
    {
        if (!string.IsNullOrWhiteSpace(launcherDir))
        {
            var given = launcherDir!.Trim().Trim('"');
            if (File.Exists(given)) given = Path.GetDirectoryName(given) ?? given;
            yield return given;
            yield return Path.Combine(given, "dev");
            var up = Path.GetDirectoryName(given.TrimEnd(Path.DirectorySeparatorChar));
            if (up is not null) yield return up;
        }

        // beside this program: the project layout
        var here = AppContext.BaseDirectory;
        // ⚠ THE C# LAUNCHER IS THE ONE WITH THE TOOLS. This program sits at
        // <root>\apps\csharp\mini ninjas server\ and the launcher at
        // <root>\apps\csharp\mini ninjas launcher. The Python spellings are kept below because a
        // folder that holds both still resolves, and a candidate that does not exist costs
        // nothing.
        foreach (var rel in new[]
                 {
                     @"..\mini ninjas launcher",
                     @"..\..\csharp\mini ninjas launcher",
                     @"..\..\..\apps\csharp\mini ninjas launcher",
                     @"..\..\python\magic mod launcher\dev",
                     @"..\..\python\magic mod launcher",
                     @"..\..\..\apps\python\magic mod launcher\dev",
                     @"..\..\..\apps\python\magic mod launcher",
                     @"..\magic mod launcher\dev",
                     @"..\magic mod launcher",
                     ".",
                 })
        {
            yield return Path.GetFullPath(Path.Combine(here, rel));
        }

        // ⚠ and a LOOK AROUND, so nothing has to be filled in: any folder whose name mentions a
        // launcher, next to this program or next to the game, plus its dev child. One level only --
        // a recursive sweep of a Steam library is not something a window should do on a click.
        foreach (var baseDir in new[]
                 {
                     Path.GetFullPath(Path.Combine(here, "..")),
                     Path.GetFullPath(Path.Combine(here, @"..\..")),
                     Path.GetFullPath(Path.Combine(here, @"..\..\csharp")),
                     Path.GetFullPath(Path.Combine(here, @"..\..\python")),
                     Path.GetFullPath(Path.Combine(here, @"..\..\..")),
                     string.IsNullOrWhiteSpace(gameDir) ? "" : Path.GetFullPath(Path.Combine(gameDir, "..")),
                 })
        {
            if (baseDir.Length == 0 || !Directory.Exists(baseDir)) continue;
            string[] dirs;
            try { dirs = Directory.GetDirectories(baseDir); }
            catch (Exception) { continue; }
            foreach (var d in dirs)
            {
                var name = Path.GetFileName(d).ToLowerInvariant();
                if (!name.Contains("launcher") && !name.Contains("mod")) continue;
                yield return d;
                yield return Path.Combine(d, "dev");
            }
        }
    }

    /// <summary>
    /// Wait for the copies to be gone, then give main.ini back the mode it had.
    /// </summary>
    /// <remarks>
    /// The games are not the processes we started — the injector starts one and exits — so this
    /// watches for ninja.exe disappearing instead. It gives them a minute to appear first, so a
    /// slow first window is not mistaken for "they all closed already".
    /// </remarks>
    static async Task WatchCopies(string gameDir, Action<string> log)
    {
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(90);
            bool seen = false;
            while (true)
            {
                await Task.Delay(2000);
                int live = Process.GetProcessesByName("ninja").Length;
                if (live > 0) { seen = true; continue; }
                if (seen || DateTime.UtcNow > deadline) break;
            }
        }
        catch { }
        WindowMode.Restore(log);
    }

    /// <summary>Start `copies` game copies. -> how many were started.
    ///
    /// ⚠ A session is OPTIONAL. `port` of 0 means "just open the copies" -- The author: "i dont want the
    /// launch copies too be tied too servers. i just want too launch 2 game copies". They still
    /// get the in-game browser, so a server can be picked from inside the game afterwards.</summary>
    public static int Launch(Setup s, int port, int copies, string playerName, string gameDir,
                             Action<string> log)
    {
        if (!s.Ready) { log("cannot start copies: " + s.Problem); return 0; }
        copies = Math.Clamp(copies, 1, 4);
        var who = string.IsNullOrWhiteSpace(playerName) ? "player" : playerName.Trim();
        int started = 0;

        // ⚠ TELL THE ENGINE, don't just force the device. The overlay can make the device
        // windowed behind the engine's back, which is what lets two copies run at all, but the
        // engine then lays its movies and menus out for the resolution it still thinks it has —
        // a Bink drawn for 1080p into a smaller frame, zoomed in. And the size has to be one the
        // engine accepts: 1280x720 runs, 940x530 killed both copies before they drew a frame.
        var dir = Directory.Exists(gameDir) ? gameDir : Path.GetDirectoryName(s.GameExe) ?? "";
        WindowMode.Windowed(dir, log);

        // ⚠ THE SERVERS PAGE IS PARSED ONCE, WHEN THE GAME'S MENU LOADS. A session that appeared
        // after the page was written cannot show up on it — the player gets a line telling them
        // to press Refresh, which is the wrong answer when this window is the thing that started
        // both the session and the game. So the page is written here, before a copy goes up, and
        // the menu parses one that already lists the server.
        var said = MiniNinjas.Launcher.ServersPageRewrite.Apply(dir);
        if (said.Length > 0) log(said);

        var running = new List<Process>();

        for (var i = 0; i < copies; i++)
        {
            // what this copy is told to be -- see the overlay's Options
            // ⚠ `windowed` ALONE IS NOT ENOUGH. It makes the DEVICE windowed, which is what lets
            // two copies run at all, but the game's window is still the screen-sized borderless
            // one it built for fullscreen — so both copies covered the screen and one hid the
            // other. `tile` tells each copy which share of the screen to take.
            var opts = new List<string> { "second", "windowed", "bgplay", $"tile={i}/{copies}" };
            opts.Add("name=" + (copies > 1 ? $"{who}-{i + 1}" : who));
            if (port > 0) opts.Add("mp=127.0.0.1:" + port);

            // ⚠ THE COPIES ARE STAGGERED BY THEIR OWN SUSPEND, not by sleeping here. This runs on
            // the window's thread, so a Thread.Sleep between copies would freeze the window for as
            // long as it took. Each injector holds its game suspended while the overlay goes in
            // anyway, so a later copy is simply held a little longer.
            var delay = 2000 + i * 1500;
            var args = $"--spawn {Quote(s.Overlay)} {Quote(string.Join(";", opts))} " +
                       $"{Quote(s.GameExe)} --resume-delay {delay}";

            var psi = new ProcessStartInfo(s.Inject, args)
            {
                // the game reads main.ini from its working directory, so the injector runs where
                // the game lives
                WorkingDirectory = Directory.Exists(gameDir) ? gameDir : AppContext.BaseDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            try
            {
                var p = Process.Start(psi);
                if (p is null) { log($"copy {i + 1} did not start (no process)"); continue; }
                running.Add(p);
                started++;
            }
            catch (Exception e)
            {
                log($"copy {i + 1} did not start: " + e.Message);
            }
        }

        // ⚠ PUT main.ini BACK WHEN THEY ARE GONE. A leftover `Resolution 1280 720` makes the next
        // ordinary, fullscreen launch render at 720p on a 1080p screen — zoomed in, which is the
        // very thing this is here to prevent. The injector exits as soon as the game is resumed,
        // so the GAME processes are what has to be waited for.
        if (started > 0) _ = WatchCopies(dir, log);

        if (started > 0)
        {
            log($"starting {started} cop{(started == 1 ? "y" : "ies")} " +
                (port > 0 ? $"joining port {port} " : "") +
                "through the launcher's own injector -- no Python. " +
                "The first window takes a few seconds.");
            if (port == 0)
                log("   they are not joined to a session: press C in the game and type `servers`, " +
                    "then `join 1`.");
            else
                log("   each copy joins by itself; they appear in the player list above. A VISIBLE " +
                    "body for the other player is not in the C# overlay yet.");
        }
        return started;
    }

    private static string Quote(string s) => s.Contains(' ') ? "\"" + s.Trim('"') + "\"" : s;

    /// <summary>One line for the log: what was found, or what is missing.</summary>
    public static string Describe(Setup s) =>
        s.Ready
            ? "copies will run: " + s.Inject + "  +  " + Path.GetFileName(s.Overlay)
            : "copies cannot be started: " + s.Problem;
}
