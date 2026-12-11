namespace MiniNinjas.Launcher;

/// <summary>
/// What <see cref="Api"/> needs from whatever window it is behind.
/// </summary>
/// <remarks>
/// ⚠ THERE ARE THREE WINDOWS NOW: the HTML interface in Edge, the WinForms window that needs no
/// engine, and the Avalonia one that replaces both. The backend is the same behind all of them —
/// it always was UI-agnostic, it was just typed to the Edge window.
/// <para>
/// ⚠ AND THAT IS WHY NOTHING HERE MENTIONS A DRAWING TYPE. The toast used to be handed a
/// <c>System.Drawing.Image</c>, which pins the backend to Windows (System.Drawing.Common is
/// Windows-only on modern .NET) — the one thing that would quietly undo running on Linux. The
/// artwork travels as the data URI the interface already uses, and each window decodes it with its
/// own image type.
/// </para>
/// <para>
/// <see cref="CallJs"/> is the leaky member: it exists because the HTML interface is driven by
/// pushing script at it. A native window reads the few messages it cares about and ignores the
/// rest, rather than every caller having to know which window it is talking to.
/// </para>
/// </remarks>
public interface ILauncherHost
{
    /// <summary>One line of progress for the person watching.</summary>
    void Status(string msg);

    /// <summary>Something went wrong and the person has to see it: a box, where there is one.</summary>
    void Problem(string title, string text) => Status(title + ": " + text.ReplaceLineEndings(" "));

    /// <summary>Run script in the HTML interface. A native window interprets what it can.</summary>
    void CallJs(string js);

    /// <summary>Ask for a folder, or null if they cancelled.</summary>
    string? PickFolder(string title);

    /// <summary>Ask for a file, or null if they cancelled.</summary>
    string? PickFile(string title, string filter);

    /// <summary>
    /// Show the unlock popup over the game, with its sound.
    /// </summary>
    /// <param name="iconDataUri">The artwork as a <c>data:</c> URI, or null to draw the badge.</param>
    void Achievement(Achv a, string? iconDataUri, string? soundFile);

    /// <summary>Play the unlock sound only — the overlay is drawing the popup itself.</summary>
    /// <remarks>
    /// ⚠ IT HAS TO COME FROM THE LAUNCHER: MCI refuses the file from inside the game process.
    /// </remarks>
    void PlayUnlockSound(string? soundFile, int volume);

    /// <summary>Why the last popup did not appear, or null. For the diagnostics command.</summary>
    string? LastAchievementError { get; }

    /// <summary>What happened to the last unlock sound. For the diagnostics command.</summary>
    string AchievementSoundStatus { get; }
}
