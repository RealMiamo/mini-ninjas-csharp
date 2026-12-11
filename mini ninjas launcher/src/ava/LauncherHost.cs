using Avalonia.Threading;
using MiniNinjas.Launcher;

namespace MiniNinjas.Ava;

/// <summary>
/// What the backend sees of this window.
/// </summary>
/// <remarks>
/// ⚠ EVERY MEMBER CAN BE CALLED FROM A WORKER THREAD. The mod install reports progress from a
/// parallel loop, and in Avalonia, as in WinForms, touching a control off the UI thread is a crash
/// rather than a wrong colour — so each one marshals.
/// </remarks>
public sealed class LauncherHost(MainWindow window) : ILauncherHost
{
    readonly MainWindow _window = window;

    public void Status(string msg) => Dispatcher.UIThread.Post(() => _window.SetStatus(msg));

    public void Problem(string title, string text) => Dispatcher.UIThread.Post(() => _window.ShowProblem(title, text));

    /// <remarks>
    /// ⚠ THE ONE MESSAGE THAT MATTERS IS THE LAUNCH BUTTON COMING BACK. The backend re-enables it
    /// by pushing <c>window.__launchEnable()</c> at the HTML page; read here, a refused launch
    /// would otherwise leave this window's button greyed out for good.
    /// </remarks>
    public void CallJs(string js)
    {
        if (js.Contains("__launchEnable", StringComparison.Ordinal))
            Dispatcher.UIThread.Post(() => _window.EnableLaunch());
    }

    /// <remarks>
    /// ⚠ RETURNS NULL BY DESIGN. Avalonia's folder picker is asynchronous and this contract is
    /// not; blocking the UI thread on it deadlocks, since the dialog needs that thread to run.
    /// The one backend caller is the HTML page's "browse" button, which this interface does not
    /// use — the Settings panel here picks the folder itself and writes the config.
    /// </remarks>
    public string? PickFolder(string title) => null;

    public string? PickFile(string title, string filter) => null;

    // ── the achievement popup ───────────────────────────────────────────────────────────────
    //
    // ⚠ NOT DRAWN YET. The WinForms build pops its own window over the game; doing that here
    // needs an Avalonia window with the same no-focus, click-through behaviour, which is its own
    // piece of work. Until then the unlock SOUND still plays, which is the half that does not
    // depend on a window, and the overlay inside the game draws its own popup regardless.
    public void Achievement(Achv a, string? iconDataUri, string? soundFile)
    {
        PlayUnlockSound(soundFile, 100);
        Dispatcher.UIThread.Post(() => _window.SetStatus("Achievement unlocked: " + a.Title));
    }

    public void PlayUnlockSound(string? soundFile, int volume)
    {
        if (string.IsNullOrEmpty(soundFile) || !File.Exists(soundFile)) return;
        if (!OperatingSystem.IsWindows()) return;          // mciSendString is Windows' own
        try
        {
            // a short alias, opened and played and left to finish on its own
            var alias = "mnunlock" + Environment.TickCount;
            MciSendString($"open \"{soundFile}\" alias {alias}", null, 0, IntPtr.Zero);
            MciSendString($"setaudio {alias} volume to {Math.Clamp(volume, 0, 100) * 10}", null, 0, IntPtr.Zero);
            MciSendString($"play {alias}", null, 0, IntPtr.Zero);
        }
        catch { }
    }

    public string? LastAchievementError => null;

    public string AchievementSoundStatus => "played by the launcher";

    [System.Runtime.InteropServices.DllImport("winmm.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode,
        EntryPoint = "mciSendStringW")]
    static extern int MciSendString(string cmd, System.Text.StringBuilder? ret, int retLen, IntPtr cb);
}
