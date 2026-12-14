using System.Diagnostics;

namespace MiniNinjas.Launcher;

/// <summary>
/// Starting ninja.exe with the in-game add-on in it. Used by the launcher itself and, for the
/// session server and Mod Studio, by tools\mninject.exe (this same file, compiled into both).
/// </summary>
/// <remarks>
/// ⚠ NOTHING IS INJECTED, AND NOTHING EVER OPENS THE GAME'S PROCESS. It used to be started suspended
/// and written into (VirtualAllocEx + WriteProcessMemory + CreateRemoteThread), which Windows Defender
/// reports as Behavior:Win32/DefenseEvasion.A!ml and answers by quarantining ninja.exe. Now our
/// dinput8.dll is put beside the game, the game is started NORMALLY, and it loads that dll itself.
/// Keep it that way: any remote write or remote thread brings the quarantine back.
/// </remarks>
public static class GameStart
{
    const string Marker = "MiniNinjasDinput8Proxy";

    /// <summary>
    /// Start the game. <paramref name="overlayDll"/> null = the plain game, no add-on.
    /// Throws what Windows says when it refuses. <paramref name="env"/>: more for the add-on to read
    /// (the mods' connection: <c>MN_API_PORT</c>, <c>MN_API_TOKEN</c>, <c>MN_MOD_DLLS</c>, see CodeMods).
    /// </summary>
    public static Process? Start(string exe, string? overlayDll, string overlayArgs,
                                 IReadOnlyDictionary<string, string>? env = null)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(exe)!,
        };
        if (overlayDll is not null)
        {
            psi.Environment["MN_OVERLAY_DLL"] = overlayDll;
            psi.Environment["MN_OVERLAY_ARGS"] = overlayArgs;   // "-" included, as the add-on expects it
            foreach (var (k, v) in env ?? new Dictionary<string, string>()) psi.Environment[k] = v;
        }
        return Process.Start(psi);
    }

    /// <summary>
    /// Make <c>gameDir\dinput8.dll</c> our proxy (<paramref name="src"/>). Null when it is, else what went wrong.
    /// </summary>
    /// <remarks>
    /// A dinput8.dll that is NOT ours (a player's ASI loader, a ReShade install) is moved to
    /// <c>dinput8.next.dll</c>, which the proxy loads in place of the system one, so it keeps working.
    /// A copy of ours that is in use (another copy of the game from the same folder) cannot be
    /// overwritten, but CAN be renamed -- so an older one is moved aside before the new one goes in.
    /// </remarks>
    public static string? PlaceProxy(string src, string gameDir, Action<string>? say)
    {
        if (!File.Exists(src)) return "missing " + src;
        var dst = Path.Combine(gameDir, "dinput8.dll");
        try
        {
            var want = File.ReadAllBytes(src);
            if (File.Exists(dst))
            {
                var have = File.ReadAllBytes(dst);
                if (have.AsSpan().SequenceEqual(want)) return null;
                if (!IsOurs(have))
                {
                    var next = Path.Combine(gameDir, "dinput8.next.dll");
                    if (File.Exists(next))
                        return "the game folder has a dinput8.dll and a dinput8.next.dll that are not ours; move one away";
                    File.Move(dst, next);
                    say?.Invoke("the game's own dinput8.dll kept as dinput8.next.dll");
                }
                else
                {
                    try { File.Delete(dst); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        // loaded by a running copy: a rename is allowed where a delete is not
                        var old = Path.Combine(gameDir, $"dinput8.old-{Environment.TickCount64:x}.dll");
                        File.Move(dst, old);
                        say?.Invoke("the previous dinput8.dll is in use; moved to " + Path.GetFileName(old));
                    }
                }
            }
            File.WriteAllBytes(dst, want);
            say?.Invoke("dinput8.dll placed");
            SweepOld(gameDir);
            return null;
        }
        catch (Exception e) { return "could not place dinput8.dll: " + e.Message; }
    }

    /// <summary>Take our dinput8.dll out of the game's folder again (never someone else's).</summary>
    public static void RemoveProxy(string gameDir)
    {
        var dst = Path.Combine(gameDir, "dinput8.dll");
        if (File.Exists(dst) && IsOurs(File.ReadAllBytes(dst))) File.Delete(dst);
        var next = Path.Combine(gameDir, "dinput8.next.dll");
        if (!File.Exists(dst) && File.Exists(next)) File.Move(next, dst);   // the player's own one back
    }

    static bool IsOurs(byte[] b) =>
        b.AsSpan().IndexOf(System.Text.Encoding.ASCII.GetBytes(Marker)) >= 0;

    /// <summary>Old copies moved aside while in use go once nothing holds them.</summary>
    static void SweepOld(string gameDir)
    {
        foreach (var f in Directory.EnumerateFiles(gameDir, "dinput8.old-*.dll"))
            try { File.Delete(f); } catch { }
    }
}
