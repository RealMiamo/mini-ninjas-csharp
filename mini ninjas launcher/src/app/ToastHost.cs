namespace MiniNinjas.Launcher;

/// <summary>
/// The WinForms half of the achievement popup, for both windows that use WinForms.
/// </summary>
/// <remarks>
/// ⚠ THE DECODE LIVES HERE, NOT IN THE BACKEND. The artwork travels from Api as a data URI
/// precisely so the backend never names a drawing type; turning it into an Image is the window's
/// job, and both WinForms windows do it the same way, so they do it once here.
/// </remarks>
static class ToastHost
{
    public static Image? Decode(string? dataUri)
    {
        if (string.IsNullOrEmpty(dataUri)) return null;
        try
        {
            int comma = dataUri.IndexOf(',');
            if (comma < 0) return null;
            using var ms = new MemoryStream(Convert.FromBase64String(dataUri[(comma + 1)..]));
            return Image.FromStream(ms);
        }
        catch { return null; }
    }
}
