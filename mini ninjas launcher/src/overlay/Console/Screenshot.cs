namespace MiniNinjas.Overlay.Console;

/// <summary>
/// <c>screenshot</c> (the author 2026-12-21): a picture of the game as a .png in the launcher's <c>screenshots</c> folder, typed or
/// from a bound key (<c>bind mouse4 screenshot</c>). The picture is taken and written by the C++ part (native/screenshot.cpp).
/// </summary>
/// <remarks>
/// ⚠ THE CONSOLE IS NOT IN IT, AND IT IS NEVER HIDDEN FOR IT. The picture is taken in EndScene, on the pass that draws the
/// frame the window shows, right BEFORE the overlay draws on it (<see cref="Renderer"/> calls <see cref="Take"/>): the
/// game's world and HUD are in the target then, the console, the popups and the "saved" line are not. The author 12-21: "shouldnt
/// screenshot be able too just not show the console? ... i dont want screenshot too disable the controlls".
/// ⚠ THE FIRST VERSION HID THE CONSOLE AND WAITED FOR PRESENT. This engine presents through the swap chain, so the
/// device's Present never comes: no picture, and the console stayed invisible for 2 s while still open and taking every
/// key, which looked like the controls had stopped.
/// </remarks>
internal static class Screenshot
{
    static volatile bool _wanted;
    static long _since, _shownAt = long.MinValue;
    static string _shown = "";

    public static void Want()
    {
        _since = Environment.TickCount64;
        _wanted = true;
    }

    /// <summary>From Renderer.Draw, on the frame's own pass, before the overlay draws anything on it.</summary>
    public static void Take(IntPtr device)
    {
        if (!_wanted) return;
        _wanted = false;
        string path;
        try
        {
            var dir = Folder();
            Directory.CreateDirectory(dir);
            path = NewName(dir);
        }
        catch (Exception e) { DevConsole.Log("screenshot: the folder could not be made (" + e.Message + ")"); return; }
        int r = Native.Screenshot(device, path);
        if (r != 0) { DevConsole.Log($"screenshot: the frame could not be read ({r}; overlay.log says why)"); return; }
        DevConsole.Log($"screenshot: {Path.GetFileName(path)}  (in {Path.GetDirectoryName(path)})");
        Win32.Log("screenshot: " + path);
        _shown = "Screenshot saved: " + Path.GetFileName(path);
        _shownAt = Environment.TickCount64;
    }

    /// <summary>From every EndScene: a picture asked for that no frame pass has taken in 3 s says so instead of waiting for good.</summary>
    public static void Expire()
    {
        if (!_wanted || Environment.TickCount64 - _since < 3000) return;
        _wanted = false;
        DevConsole.Log("screenshot: not taken (no frame was drawn in 3 s)");
        Win32.Log("screenshot: not taken - no frame pass in 3 s");
    }

    /// <summary>A line on the screen for 2.5 s after one is taken: a bound key gives no other sign. (Drawn after the picture is taken, so never in it.)</summary>
    public static string? Note => Environment.TickCount64 - _shownAt < 2500 ? _shown : null;

    /// <summary>The launcher's screenshots folder (it says where, MN_SCREENSHOTS), else one beside the game.</summary>
    static string Folder() =>
        Environment.GetEnvironmentVariable("MN_SCREENSHOTS") is { Length: > 0 } d ? d : Path.Combine(AppContext.BaseDirectory, "screenshots");

    static string NewName(string dir)
    {
        var stem = "Mini Ninjas " + DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss", System.Globalization.CultureInfo.InvariantCulture);
        var path = Path.Combine(dir, stem + ".png");
        for (int n = 2; File.Exists(path); n++) path = Path.Combine(dir, $"{stem} ({n}).png");
        return path;
    }
}
