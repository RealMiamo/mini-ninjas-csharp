using Avalonia;

namespace MiniNinjas.Ava;

static class Program
{
    /// <summary>
    /// Which tab to open on, from <c>--tab FIXES</c>. Empty means the first.
    /// </summary>
    /// <remarks>
    /// ⚠ IT EXISTS SO THE PANELS CAN BE CHECKED WITHOUT A MOUSE. Avalonia draws every control
    /// inside one window handle, so there are no child windows for a script to click — without
    /// this, only the tab that happens to open can ever be looked at from outside.
    /// </remarks>
    public static string StartTab = "";

    /// <summary>
    /// What to put in the Mods search box at startup, from <c>--find camo</c>. Empty means none.
    /// </summary>
    /// <remarks>
    /// Same reason as <see cref="StartTab"/>: a row halfway down a list cannot be reached from
    /// outside without a mouse, so without this only the first few mods can ever be looked at.
    /// </remarks>
    public static string StartFind = "";

    /// <summary>
    /// <c>--dump &lt;method&gt; &lt;out file&gt; [args...]</c>: call one backend method and write what it
    /// answered, without opening a window.
    /// </summary>
    /// <remarks>
    /// ⚠ IT TAKES ARGUMENTS AND IT AWAITS. The Edge app's version passed null for every
    /// parameter and serialized a Task as an empty object, so anything per-mod or async —
    /// a mod's picture, a GameBanana install — could not be checked from a script at all.
    /// </remarks>
    static bool Dump(string[] args)
    {
        int i = Array.IndexOf(args, "--dump");
        if (i < 0 || args.Length <= i + 2) return false;

        var api = new MiniNinjas.Launcher.Api();
        var m = typeof(MiniNinjas.Launcher.Api).GetMethod(args[i + 1],
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
        object? result;
        if (m is null)
        {
            result = new { ok = false, error = "no such API method: " + args[i + 1] };
        }
        else
        {
            var given = args.Skip(i + 3).ToArray();
            var ps = m.GetParameters();
            var call = ps.Select((p, n) => n < given.Length
                ? Convert.ChangeType(given[n], p.ParameterType == typeof(bool) ? typeof(bool) : p.ParameterType)
                : p.HasDefaultValue ? p.DefaultValue : null).ToArray();
            result = m.Invoke(api, call);
            // a Task<object> would otherwise serialize as {} and say nothing
            if (result is Task t)
            {
                t.GetAwaiter().GetResult();
                result = t.GetType().GetProperty("Result")?.GetValue(t);
            }
        }

        File.WriteAllText(args[i + 2], System.Text.Json.JsonSerializer.Serialize(result,
            new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        return true;
    }

    [STAThread]
    public static void Main(string[] args)
    {
        if (Dump(args)) return;

        int i = Array.IndexOf(args, "--tab");
        if (i >= 0 && args.Length > i + 1) StartTab = args[i + 1];
        int f = Array.IndexOf(args, "--find");
        if (f >= 0 && args.Length > f + 1) StartFind = args[f + 1];
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();
}
