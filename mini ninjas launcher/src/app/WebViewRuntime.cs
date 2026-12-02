using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;

namespace MiniNinjas.Launcher;

/// <summary>
/// Finding the browser engine the interface is drawn with.
/// </summary>
/// <remarks>
/// ⚠⚠ PROJECT RULE — THE LAUNCHER NEVER DOWNLOADS OR INSTALLS ANYTHING. Not an engine, not a
/// runtime, not a redistributable, not "just the small bootstrapper". If something needed is
/// missing, the launcher says so plainly and asks the person to file a report; it does not reach
/// out to the network to repair itself and it does not trigger an installer or a UAC prompt.
/// This applies to every future dependency, not only this one. An earlier draft of this file
/// fetched Microsoft's WebView2 bootstrapper and ran it silently — that was removed on purpose and
/// must not come back.
/// <para>
/// The reasons it is a rule and not a preference: a silent installer means the launcher can change
/// the machine in ways nobody asked for, it needs elevation, it fails confusingly behind a proxy
/// or an offline machine, and it quietly makes "no external dependencies" untrue.
/// </para>
/// <para>
/// So there are exactly two places an engine may come from:
/// </para>
/// <list type="number">
/// <item><b>A copy shipped with the launcher</b> (<c>webview2/</c> beside the exe). Tried FIRST, so
/// a build that carries its own engine depends on the machine for nothing at all — and so a broken
/// system install cannot override a good bundled one.</item>
/// <item><b>The machine's own runtime</b>, if it happens to be installed. Costs the download
/// nothing, which is why the engine is not simply bundled always.</item>
/// </list>
/// <para>
/// Neither available is a reported error, and that is the end of it.
/// </para>
/// <para>
/// ⚠ ON PRIVACY: the engine is Chromium, and by default it carries crash reporting, component
/// updates and background network activity. <see cref="PrivacySwitches"/> turns those off. What
/// those switches CANNOT touch is the machine-wide Microsoft Edge Update service that services the
/// evergreen runtime — that is not ours to configure. A BUNDLED engine is not registered with it
/// and never checks for anything, so shipping the engine is also the most private option.
/// </para>
/// </remarks>
static class WebViewRuntime
{
    /// <summary>
    /// Switches passed to the engine, to stop it talking to anyone.
    /// </summary>
    /// <remarks>
    /// The interface is a local page and makes no API calls of its own — those go through the
    /// launcher's own HttpClient — and every link it offers is handed to the user's browser rather
    /// than opened in the control.
    /// <para>
    /// ⚠ IT IS NOT ENTIRELY OFFLINE, THOUGH. The Browse tab renders mod thumbnails straight from
    /// GameBanana (`&lt;img src=...&gt;` built at runtime), so the engine does fetch remote images
    /// and decode untrusted image data. That matters twice: GameBanana sees the request, and image
    /// decoders are a real CVE surface — so a BUNDLED engine's age is not an academic concern.
    /// </para>
    /// <para>
    /// ⚠ SmartScreen is among them. It is a reputation service that reports URLs, and it has
    /// nothing to protect here — the control only ever loads one local page — so switching it off
    /// removes a reporting channel rather than a safeguard.
    /// </para>
    /// <para>
    /// ⚠ CHROMIUM SILENTLY IGNORES SWITCHES IT DOES NOT WANT, which is worth knowing in both
    /// directions. It means a typo here will not stop the launcher opening — verified by passing a
    /// deliberately rejected argument, which changed nothing. It also means `--engine-check` can
    /// prove the environment still CREATES with these arguments, but cannot prove any individual
    /// switch took effect. Treat the list as best-effort hardening, not as a guarantee.
    /// </para>
    /// </remarks>
    static readonly string[] PrivacySwitches =
    [
        "--disable-breakpad",                 // crash reports
        "--disable-crash-reporter",
        "--disable-background-networking",    // speculative and background fetches
        "--disable-component-update",         // the engine must not update itself behind us
        "--disable-domain-reliability",       // network-reliability reporting
        "--disable-sync",
        "--no-service-autorun",
        "--no-default-browser-check",
        "--no-first-run",
        "--metrics-recording-only",           // record locally, never upload
        "--disable-features=msSmartScreenProtection,msWebOOUI,msPdfOOUI,"
            + "OptimizationHints,InterestFeedContentSuggestions,Translate",
    ];

    /// <summary>Where a bundled engine is looked for.</summary>
    public static string BundledFolder => Path.Combine(Api.AppDir, "webview2");

    public enum Source { Bundled, System, None }

    /// <summary>
    /// A bundled engine's folder, or null.
    /// </summary>
    /// <remarks>
    /// ⚠ A FOLDER IS NOT AN ENGINE. The test is for <c>msedgewebview2.exe</c>, because an empty or
    /// half-extracted <c>webview2/</c> would otherwise be preferred over a perfectly good system
    /// runtime and the launcher would fail with the engine apparently sitting right there.
    /// </remarks>
    public static string? Bundled()
    {
        try
        {
            var dir = BundledFolder;
            if (!Directory.Exists(dir)) return null;
            if (File.Exists(Path.Combine(dir, "msedgewebview2.exe"))) return dir;
            // the fixed-version archive unpacks into a versioned subfolder
            foreach (var sub in Directory.GetDirectories(dir))
                if (File.Exists(Path.Combine(sub, "msedgewebview2.exe"))) return sub;
            return null;
        }
        catch { return null; }
    }

    /// <summary>The system runtime's version, or null when it is not installed.</summary>
    public static string? SystemVersion()
    {
        try
        {
            var v = CoreWebView2Environment.GetAvailableBrowserVersionString();
            return string.IsNullOrWhiteSpace(v) ? null : v;
        }
        catch { return null; }
    }

    /// <summary>What would be used right now, without creating anything.</summary>
    public static (Source Source, string? Detail) Resolve()
    {
        if (Bundled() is { } b) return (Source.Bundled, b);
        if (SystemVersion() is { } v) return (Source.System, v);
        return (Source.None, null);
    }

    /// <summary>
    /// Create the environment: bundled engine first, then the machine's.
    /// </summary>
    /// <remarks>
    /// ⚠ A FAILING BUNDLED ENGINE FALLS THROUGH rather than failing the launcher. A corrupt or
    /// mismatched bundled copy is recoverable when the machine has its own runtime, and refusing to
    /// try would turn a cosmetic problem into a launcher that will not open.
    /// </remarks>
    /// <summary>Every attempt made and how it went, for the report.</summary>
    public static string Attempts { get; private set; } = "";

    /// <summary>Which combination finally worked, or null.</summary>
    public static string? Worked { get; private set; }

    /// <summary>
    /// Create the environment, trying every combination that has ever been known to matter.
    /// </summary>
    /// <remarks>
    /// ⚠ ONE ATTEMPT WAS NOT ENOUGH, AND THAT IS WHY EVERY TESTER FAILED THE SAME WAY. The engine
    /// itself is fine — the shipped 2.3 bundle was checked file by file, extracted from the real
    /// .zip, marked as downloaded-from-the-internet, and its browser process verified to run out
    /// of our own folder with nothing loaded from the machine's copy. So what is left is the three
    /// things AROUND it that can each stop <c>CreateAsync</c> dead, none of which were retried:
    /// <list type="number">
    /// <item><b>The user-data folder.</b> WebView2 refuses to start if it cannot write there, and
    /// it refuses if ANOTHER process already holds it — a zombie launcher from a failed first run
    /// locks every launch after it, which is exactly what "it never works for me" looks like. A
    /// folder left half-written by a crash is just as fatal, and it persists forever because
    /// nothing ever tries anywhere else.</item>
    /// <item><b>The browser switches.</b> The privacy switches are handed to Edge verbatim; one
    /// that a given build rejects makes creation throw. The comment on --engine-check has said
    /// this all along: "a single malformed switch makes CreateAsync throw, which would show every
    /// user the failure screen".</item>
    /// <item><b>Which engine.</b> Already tried both, and that part was right.</item>
    /// </list>
    /// So it walks engine × switches × folder and takes the first that works. Every attempt is
    /// logged with its error, so a failure report now says which twelve things were tried rather
    /// than only that the last one failed.
    /// <para>
    /// ⚠ NOTHING IS DELETED to recover a bad folder. An alternative folder is used instead, which
    /// fixes the same problem without a launcher that removes files it did not write.
    /// </para>
    /// </remarks>
    public static async Task<CoreWebView2Environment?> CreateAsync(string dataDir)
    {
        var log = new System.Text.StringBuilder();
        Worked = null;

        var folders = new List<(string? Folder, string Name)>();
        if (Bundled() is { } b) folders.Add((b, "bundled"));
        else BundledError = "no engine folder beside the launcher";
        folders.Add((null, "system"));

        var argSets = new (string? Args, string Name)[]
        {
            (string.Join(' ', PrivacySwitches), "privacy switches"),
            (null, "no switches"),
        };

        foreach (var (folder, engine) in folders)
        {
            foreach (var (args, argName) in argSets)
            {
                foreach (var (dir, dirName) in DataDirs(dataDir))
                {
                    var what = $"{engine} / {argName} / {dirName}";
                    try
                    {
                        Directory.CreateDirectory(dir);
                        var options = new CoreWebView2EnvironmentOptions { Language = "en-GB" };
                        if (args is not null) options.AdditionalBrowserArguments = args;
                        var env = await CoreWebView2Environment.CreateAsync(folder, dir, options);
                        if (env is not null)
                        {
                            log.AppendLine($"  OK   {what}");
                            Attempts = log.ToString();
                            Worked = what;
                            Log("engine: started with " + what);
                            return env;
                        }
                        log.AppendLine($"  no   {what} — returned nothing");
                    }
                    catch (Exception e)
                    {
                        var why = e.GetType().Name + ": " + e.Message.Split('\n')[0].Trim();
                        log.AppendLine($"  no   {what} — {why}");
                        if (engine == "bundled") BundledError ??= why;
                        else SystemError ??= why;
                    }
                }
            }
        }

        Attempts = log.ToString();
        Log("engine: nothing worked;" + Environment.NewLine + Attempts);
        return null;
    }

    /// <summary>
    /// Where the engine may keep its state, best first.
    /// </summary>
    /// <remarks>
    /// ⚠ THE SECOND AND THIRD EXIST BECAUSE THE FIRST CAN BE UNUSABLE AND STAY UNUSABLE. The
    /// per-user folder is right when it works, but it is also the one that a redirected profile,
    /// a locked-down account, a half-written folder or another copy of the launcher can each make
    /// impossible — permanently, since the path never changed. The alternatives are a fresh
    /// sibling, the machine's temp folder, and the launcher's own folder.
    /// </remarks>
    static IEnumerable<(string Dir, string Name)> DataDirs(string preferred)
    {
        yield return (preferred, "normal folder");
        yield return (preferred + "-2", "fresh folder");
        var tmp = Path.Combine(Path.GetTempPath(), "MiniNinjasLauncher", "webview");
        yield return (tmp, "temp folder");
        yield return (Path.Combine(Api.AppDir, "webview-data"), "beside the launcher");
    }

    /// <summary>
    /// What to tell someone when no engine could be used.
    /// </summary>
    /// <remarks>
    /// ⚠ IT ASKS FOR A REPORT; IT DOES NOT ASK THEM TO GO AND INSTALL SOMETHING. Sending people to
    /// a Microsoft download page is the behaviour this replaced — it is a dead end that reads as the
    /// launcher being broken, and it makes the person do work that the build should have done. A
    /// report is something we can act on; a download instruction is not.
    /// </remarks>
    public static string FailureMessage(string? detail)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("The launcher could not start its interface.");
        sb.AppendLine();

        // The one cause the person can fix themselves, and by far the most likely: the launcher is
        // running on its own, away from the engine folder that ships beside it.
        if (RunningFromArchive())
        {
            sb.AppendLine("It looks like the launcher is running from inside the .zip.");
            sb.AppendLine();
            sb.AppendLine("Extract the WHOLE folder first (right-click the .zip, Extract All), then");
            sb.AppendLine("run the launcher from the extracted folder. It needs the \"webview2\"");
            sb.AppendLine("folder that sits next to it.");
        }
        else if (Bundled() is null)
        {
            sb.AppendLine("The display engine that ships with the launcher is not next to it.");
            sb.AppendLine();
            sb.AppendLine("The \"webview2\" folder has to stay in the same folder as the .exe. If you");
            sb.AppendLine("copied just the .exe out, copy the rest of the folder too; if the .zip was");
            sb.AppendLine("only partly extracted, extract it again.");
        }
        else
        {
            sb.AppendLine("The display engine shipped with the launcher would not start on this PC.");
        }

        sb.AppendLine();
        sb.AppendLine("Please report this so it can be fixed — send this whole message and your");
        sb.AppendLine("Windows version. The Discord link is on the About page, or GitHub.");
        sb.AppendLine();
        sb.AppendLine("---- details to copy ----");
        sb.Append(Diagnosis());
        if (!string.IsNullOrWhiteSpace(detail)) sb.AppendLine("detail        : " + detail);
        return sb.ToString();
    }

    /// <summary>What was found, in a form someone can paste into a report.</summary>
    /// <remarks>
    /// ⚠ THIS IS THE WHOLE POINT OF THE FAILURE BOX. The first version showed a sentence with no
    /// facts in it, and the call site passed <c>FailureMessage(null)</c> — throwing away even the
    /// detail it had. The only report a tester could then give was "it gave the custom error",
    /// which names nothing: a missing folder, a half-extracted one and an engine that is present
    /// and refuses to start all look identical. A screenshot now has to be enough to tell them
    /// apart, because a tester is not going to go hunting for launcher.log.
    /// </remarks>
    public static string Diagnosis()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("launcher      : " + Api.CurrentVersion);
        sb.AppendLine("running from  : " + Api.AppDir);
        if (RunningFromArchive())
            sb.AppendLine("              : ^ that looks like a temporary .zip folder");
        try
        {
            bool there = Directory.Exists(BundledFolder);
            int files = there
                ? Directory.GetFiles(BundledFolder, "*", SearchOption.AllDirectories).Length : 0;
            sb.AppendLine("webview2/     : " + (there ? $"present, {files} file(s)" : "NOT FOUND"));
            if (there)
                sb.AppendLine("msedgewebview2: "
                    + (File.Exists(Path.Combine(BundledFolder, "msedgewebview2.exe"))
                        ? "found" : "MISSING from webview2/"));
        }
        catch (Exception e) { sb.AppendLine("webview2/     : could not be read — " + e.Message); }
        sb.AppendLine("bundled engine: " + (BundledError ?? "used, or not reached"));
        sb.AppendLine("system runtime: " + (SystemVersion() ?? "not installed"));
        if (Wine() is { } wine) sb.AppendLine("wine/proton   : " + wine + " — Edge does not run here");
        if (SystemError is not null) sb.AppendLine("              : " + SystemError);
        if (Worked is { } w) sb.AppendLine("engine started: " + w);
        if (Attempts.Length > 0)
        {
            sb.AppendLine("attempts      :");
            foreach (var line in Attempts.TrimEnd().Split('\n')) sb.AppendLine("  " + line.TrimEnd());
        }
        sb.AppendLine("windows       : " + Environment.OSVersion.Version
            + (Environment.Is64BitOperatingSystem ? " 64-bit" : " 32-bit")
            + ", process " + System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture
            + ", os " + System.Runtime.InteropServices.RuntimeInformation.OSArchitecture);
        return sb.ToString();
    }

    /// <summary>
    /// Wine's version when the launcher is running under Wine or Proton, else null.
    /// </summary>
    /// <remarks>
    /// ⚠ ASKED BEFORE EDGE IS, because Edge is the one part of this that does not run there.
    /// Chromium's sandbox and the WebView2 host are not something Wine implements, so attempting
    /// it on a Steam Deck spends several seconds and then fails — and a failure that takes ten
    /// seconds reads as a hang. Everything else (WinForms, the file work, the game itself through
    /// Proton) has a real chance, so the native window is simply the right one to open there.
    /// <para>
    /// ⚠ THE EXPORT IS THE TEST, not an environment variable or a path: <c>wine_get_version</c>
    /// exists in ntdll under Wine and nowhere else. Proton is Wine, so it answers too.
    /// </para>
    /// </remarks>
    public static string? Wine()
    {
        try
        {
            var nt = GetModuleHandleW("ntdll.dll");
            if (nt == IntPtr.Zero) return null;
            var fn = GetProcAddress(nt, "wine_get_version");
            if (fn == IntPtr.Zero) return null;
            try
            {
                var get = Marshal.GetDelegateForFunctionPointer<WineGetVersion>(fn);
                return Marshal.PtrToStringAnsi(get()) ?? "yes";
            }
            catch { return "yes"; }
        }
        catch { return null; }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate IntPtr WineGetVersion();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr GetModuleHandleW(string name);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
    static extern IntPtr GetProcAddress(IntPtr mod, [MarshalAs(UnmanagedType.LPStr)] string name);

    /// <summary>
    /// One line naming the cause, for a window to show without printing the whole report.
    /// </summary>
    /// <remarks>
    /// The full report goes to the log and the clipboard; this is what fits on a label. It names
    /// the thing the person could act on, in the order they could act on it.
    /// </remarks>
    public static string ShortProblem()
    {
        if (RunningFromArchive())
            return "the launcher is running from inside the .zip — extract the folder first";
        if (!Directory.Exists(BundledFolder) && SystemVersion() is null)
            return "no display engine on this machine and none beside the launcher";
        if (!Directory.Exists(BundledFolder))
            return "the \"webview2\" folder is not next to the launcher";
        if (BundledError is { } be) return be;
        if (SystemError is { } se) return se;
        return "the display engine would not start";
    }

    /// <summary>Why the bundled engine was not used, once an attempt has been made.</summary>
    public static string? BundledError { get; private set; }

    /// <summary>Why the machine's own runtime was not used.</summary>
    public static string? SystemError { get; private set; }

    /// <summary>
    /// Whether the launcher is running out of a temporary folder an archive viewer made.
    /// </summary>
    /// <remarks>
    /// ⚠ Double-clicking the .exe INSIDE Explorer's zip view copies that ONE file to
    /// <c>%Temp%\Temp1_&lt;zipname&gt;\</c> and runs it there — alone, with no engine folder and no
    /// mods — which is indistinguishable in code from a broken build. 7-Zip (<c>7z*</c>) and WinRAR
    /// (<c>Rar$</c>) do the same under their own names. Worth naming explicitly: the person fixes
    /// it in ten seconds, and otherwise reports a bug that is not one.
    /// </remarks>
    public static bool RunningFromArchive()
    {
        try
        {
            var dir = Api.AppDir;
            var temp = Path.GetTempPath().TrimEnd('\\', '/');
            if (!dir.StartsWith(temp, StringComparison.OrdinalIgnoreCase)) return false;
            var leaf = new DirectoryInfo(dir).Name;
            return leaf.StartsWith("Temp", StringComparison.OrdinalIgnoreCase)
                || leaf.StartsWith("7z", StringComparison.OrdinalIgnoreCase)
                || leaf.StartsWith("Rar$", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>
    /// A second copy of a failure, under the user's own profile.
    /// </summary>
    /// <remarks>
    /// ⚠ <see cref="Log"/> writes beside the exe, which is exactly where a failing launch cannot be
    /// read back from: run from inside a .zip, the log lands in a temp folder Windows later sweeps;
    /// installed under Program Files, the write is refused outright. This copy always lands
    /// somewhere writable and permanent, so a report can be reconstructed afterwards.
    /// </remarks>
    internal static void LogCopy(string msg)
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData), "MiniNinjasLauncher");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "launcher.log"),
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}{Environment.NewLine}{msg}{Environment.NewLine}");
        }
        catch { }
    }

    internal static void Log(string msg)
    {
        try
        {
            File.AppendAllText(Path.Combine(Api.AppDir, "launcher.log"),
                $"{DateTime.Now:HH:mm:ss} webview2: {msg}{Environment.NewLine}");
        }
        catch { }
    }
}
