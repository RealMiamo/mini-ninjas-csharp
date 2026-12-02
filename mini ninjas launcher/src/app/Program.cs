namespace MiniNinjas.Launcher;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        // `--dump <method> <file>` answers one API call and exits without opening a window. This
        // is a WinExe with no console, so the result goes to a file. It exists because the window
        // is the only way to reach the API otherwise, which leaves anything it computes — the
        // achievement icons above all — testable only by eye.
        // `--toast-preview <png> [index]` renders the popup to an image without showing it, so a
        // build script can look at the result instead of someone having to earn an achievement.
        int tp = Array.IndexOf(args, "--toast-preview");
        if (tp >= 0 && args.Length > tp + 1)
        {
            ApplicationConfiguration.Initialize();
            var api = new Api();
            var table = Achievements.Table();
            int ix = args.Length > tp + 2 && int.TryParse(args[tp + 2], out var n) ? n : 30;
            ix = Math.Clamp(ix, 0, table.Count - 1);
            using var bmp = AchievementToast.Render(table[ix], ToastHost.Decode(Api.PreviewIcon(table[ix].Enum)));
            bmp.Save(args[tp + 1], System.Drawing.Imaging.ImageFormat.Png);
            Console.WriteLine(table[ix].Title);
            Console.WriteLine("hold alpha = " + AchievementToast.ProbeHoldAlpha() + " / 255");
            return;
        }

        // `--toast-live <file>` pops a real toast and traces it; the fade needs a message loop.
        int tl = Array.IndexOf(args, "--toast-live");
        if (tl >= 0 && args.Length > tl + 1)
        {
            ApplicationConfiguration.Initialize();
            var api2 = new Api();
            var tbl = Achievements.Table();
            File.WriteAllText(args[tl + 1],
                AchievementToast.TraceLive(tbl[30], ToastHost.Decode(Api.PreviewIcon(tbl[30].Enum)), Api.PreviewSound()));
            return;
        }

        int i = Array.IndexOf(args, "--dump");
        if (i >= 0 && args.Length > i + 2)
        {
            var api = new Api();
            var m = typeof(Api).GetMethod(args[i + 1],
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
            object? result = m is null
                ? new { ok = false, error = "no such API method: " + args[i + 1] }
                : m.Invoke(api, m.GetParameters().Select(p =>
                      p.HasDefaultValue ? p.DefaultValue : null).ToArray());
            File.WriteAllText(args[i + 2], System.Text.Json.JsonSerializer.Serialize(result,
                new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            return;
        }
        // ⚠ `--engine-check <file>` ACTUALLY CREATES THE ENVIRONMENT, switches and all. Resolving
        // the engine only reads version numbers; it cannot tell whether the browser arguments we
        // pass are accepted. A single malformed switch makes CreateAsync throw, which would show
        // every user the failure screen — a regression for everyone, caused by a privacy fix. So
        // this is verified from a script before any release.
        int ec = Array.IndexOf(args, "--engine-check");
        if (ec >= 0 && args.Length > ec + 1)
        {
            ApplicationConfiguration.Initialize();
            var dir = Path.Combine(Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData), "MiniNinjasLauncher", "webview-check");
            // ⚠ THIS LINE USED TO BE THE WHOLE PROGRAM'S LAST. Creating the folder outside a try
            // threw an unhandled IOException when anything already occupied that path — so the one
            // tool a tester would be asked to run to explain a failure crashed on the very machine
            // state it exists to describe. CreateAsync tries other folders by itself now; this one
            // just must not take the process with it.
            try { Directory.CreateDirectory(dir); } catch (Exception ex) { Console.WriteLine("check: " + ex.Message); }
            var (src2, det2) = WebViewRuntime.Resolve();
            string report;
            try
            {
                var e = WebViewRuntime.CreateAsync(dir).GetAwaiter().GetResult();
                report = e is null
                    ? $"FAIL  environment was not created (source={src2})"
                    : $"OK    environment created{Environment.NewLine}"
                      + $"      source={src2} detail={det2}{Environment.NewLine}"
                      + $"      browser version={e.BrowserVersionString}";
            }
            catch (Exception ex) { report = "FAIL  " + ex.GetType().Name + ": " + ex.Message; }
            // ...and the same facts the failure box would show, so the two can be compared without
            // having to break a machine on purpose to see the box.
            report += Environment.NewLine + Environment.NewLine
                + "---- diagnosis ----" + Environment.NewLine + WebViewRuntime.Diagnosis()
                + Environment.NewLine + "---- what the user would be told ----" + Environment.NewLine
                + WebViewRuntime.FailureMessage(null);
            File.WriteAllText(args[ec + 1], report);
            return;
        }

        ApplicationConfiguration.Initialize();
        // ⚠ THE BACKEND NO LONGER KNOWS WHAT EDGE IS, so the window that does tells it. Without
        // this the About page reports "no display engine needed", which is true of the Avalonia
        // build and a lie here.
        Api.EngineReport = () =>
        {
            var (src, detail) = WebViewRuntime.Resolve();
            return new
            {
                ok = src != WebViewRuntime.Source.None,
                source = src.ToString().ToLowerInvariant(),
                detail,
                bundled_folder = WebViewRuntime.BundledFolder,
                bundled_present = WebViewRuntime.Bundled() is not null,
                system_version = WebViewRuntime.SystemVersion(),
            };
        };
        Application.Run(OpenWindow(args));
    }

    /// <summary>
    /// Which window the launcher opens: the HTML one, or the native one.
    /// </summary>
    /// <remarks>
    /// ⚠ THE ENGINE IS TRIED BEFORE A WINDOW EXISTS, NOT INSIDE ONE. It used to be created inside
    /// MainForm, which meant a machine where it fails got a window that put up a message box and
    /// then closed — nothing to use, and a playtester with no launcher at all. Creating it here
    /// means the failure has somewhere to go: the native window, which needs no engine.
    /// <para>
    /// ⚠ THE ENVIRONMENT IS HANDED ON RATHER THAN MADE TWICE. Starting Edge is the slowest thing
    /// the launcher does; creating it here and again in MainForm would double that for everyone.
    /// </para>
    /// <para>
    /// <c>--native</c> (or <c>native_ui</c> in config.json) opens the native window without trying
    /// the engine at all — for anyone who prefers it, and because it is the only way to see that
    /// window on a machine where the engine works perfectly well.
    /// </para>
    /// </remarks>
    static Form OpenWindow(string[] args)
    {
        var api = new Api();
        bool wantNative = args.Contains("--native") || args.Contains("--simple") || Api.NativeUiWanted();
        if (wantNative) return new NativeForm(api);

        // ⚠ WINE AND PROTON GO STRAIGHT TO THE NATIVE WINDOW. Edge's browser process does not run
        // under Wine, so trying it costs a Steam Deck several seconds and then fails anyway —
        // which reads as a hang, not as a fallback. Everything else here has a real chance there.
        if (WebViewRuntime.Wine() is { } wine)
        {
            WebViewRuntime.Log("engine: running under Wine/Proton " + wine + " — using the native window");
            return new NativeForm(api, "running under Wine or Proton, where the Edge engine does not run");
        }

        var dataDir = Path.Combine(Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData), "MiniNinjasLauncher", "webview");
        try
        {
            Directory.CreateDirectory(dataDir);
            var (src, detail) = WebViewRuntime.Resolve();
            WebViewRuntime.Log($"engine: {src}" + (detail is null ? "" : $" ({detail})"));
            var env = WebViewRuntime.CreateAsync(dataDir).GetAwaiter().GetResult();
            if (env is not null) return new MainForm(api, env);
        }
        catch (Exception e)
        {
            WebViewRuntime.Log("engine: " + e.GetType().Name + ": " + e.Message);
        }

        // ⚠ THE REPORT IS STILL PRODUCED, just not as a dead end. It goes to both logs and to the
        // clipboard, and the native window says in one line why it is the one that opened — so a
        // report is still possible, and meanwhile the person can play.
        var report = WebViewRuntime.FailureMessage(null);
        WebViewRuntime.Log("interface could not start:" + Environment.NewLine + report);
        WebViewRuntime.LogCopy(report);
        try { Clipboard.SetText(report); } catch { }
        return new NativeForm(api, WebViewRuntime.ShortProblem());
    }
}
