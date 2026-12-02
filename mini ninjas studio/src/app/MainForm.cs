using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace MiniNinjas.Studio;

/// <summary>
/// Window chrome, which Windows will not style for a dark app by itself.
/// </summary>
/// <remarks>
/// ⚠ A DARK APP DOES NOT GET A DARK TITLE BAR FOR FREE. Left alone, Windows 11 draws a light
/// caption and lays Mica over it, which samples the desktop wallpaper — so the window picks up a
/// tint that is not the app's colour at all. Four attributes fix it: dark mode on, an explicit
/// caption and text colour, and the backdrop turned off so nothing is sampled through it. Lifted
/// from the launcher, which had to work this out the hard way.
/// </remarks>
static class Chrome
{
    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    const int UseImmersiveDarkMode = 20, CaptionColor = 35, TextColor = 36;
    const int SystemBackdropType = 38, BackdropNone = 1;

    /// <summary>COLORREF is 0x00BBGGRR, not RGB — swapped, or the title bar comes out blue.</summary>
    static int Bgr(int r, int g, int b) => (b << 16) | (g << 8) | r;

    public static void MakeDark(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        void Set(int attr, int value)
        { try { DwmSetWindowAttribute(hwnd, attr, ref value, sizeof(int)); } catch { } }
        Set(UseImmersiveDarkMode, 1);
        Set(SystemBackdropType, BackdropNone);
        Set(CaptionColor, Bgr(0x14, 0x16, 0x1a));
        Set(TextColor, Bgr(0xe6, 0xe9, 0xef));
    }
}

/// <summary>
/// The Mod Studio window: an Edge WebView2 with a C# backend.
/// </summary>
/// <remarks>
/// ⚠ THE PAGE TALKS pywebview, DELIBERATELY. The Python studio's interface is 8,169 lines of HTML
/// that calls <c>pywebview.api.*</c>, and the plan is to lift it across unchanged once the backend
/// behind it exists — exactly as the launcher did. Presenting the same shim now means that lift is
/// a copy rather than a rewrite, and the page cannot tell the difference.
/// </remarks>
public sealed class MainForm : Form, IStudioHost
{
    readonly WebView2 _web = new() { Dock = DockStyle.Fill };
    readonly Api _api;

    const string Shim = """
        (function () {
          const pending = new Map();
          let seq = 0;
          function call(name, args) {
            return new Promise((resolve, reject) => {
              const id = ++seq;
              pending.set(id, { resolve, reject });
              window.chrome.webview.postMessage(JSON.stringify({ id, name, args }));
            });
          }
          window.chrome.webview.addEventListener('message', ev => {
            let m = ev.data;
            if (typeof m === 'string') { try { m = JSON.parse(m); } catch (e) { return; } }
            const p = pending.get(m.id);
            if (!p) return;
            pending.delete(m.id);
            if (m.error) p.reject(new Error(m.error)); else p.resolve(m.result);
          });
          window.pywebview = {
            api: new Proxy({}, { get: (_t, name) => (...args) => call(String(name), args) })
          };
        })();
        """;

    public MainForm(Api api)
    {
        _api = api;
        _api.Host = this;

        Text = "Mini Ninjas Mod Studio " + Api.CurrentVersion;
        ClientSize = new Size(1180, 720);
        MinimumSize = new Size(880, 560);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(0x14, 0x16, 0x1a);
        Controls.Add(_web);
        HandleCreated += (_, _) => Chrome.MakeDark(Handle);
        Shown += async (_, _) => { Chrome.MakeDark(Handle); await Boot(); };
    }

    /// <summary>Show a folder picker on the UI thread and return what was chosen.</summary>
    public string? PickFolder(string title)
    {
        string? result = null;
        void Pick()
        {
            using var d = new FolderBrowserDialog { Description = title, UseDescriptionForTitle = true };
            if (d.ShowDialog(this) == DialogResult.OK) result = d.SelectedPath;
        }
        if (InvokeRequired) Invoke(Pick); else Pick();
        return result;
    }

    async Task Boot()
    {
        try
        {
            // ⚠ A WRITABLE USER-DATA FOLDER IS REQUIRED. WebView2 defaults to one beside the exe,
            // which fails outright in a read-only or Program Files install and leaves a blank
            // window with no message at all.
            var data = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "MiniNinjasModStudio");
            Directory.CreateDirectory(data);
            var env = await CoreWebView2Environment.CreateAsync(null, data);
            await _web.EnsureCoreWebView2Async(env);

            var core = _web.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDevToolsEnabled = true;       // the viewport will need them

            await core.AddScriptToExecuteOnDocumentCreatedAsync(Shim);
            core.WebMessageReceived += OnMessage;
            core.NavigateToString(PageHtml());
            core.DOMContentLoaded += async (_, _) =>
                await core.ExecuteScriptAsync("window.dispatchEvent(new Event('pywebviewready'))");
        }
        catch (Exception e)
        {
            MessageBox.Show(this, "The interface could not start.\n\n" + e.Message,
                            "Mini Ninjas Mod Studio", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    /// <summary>
    /// Dispatch one call from the page by name.
    /// </summary>
    /// <remarks>
    /// Reflection rather than a hand-written switch: the bridge is then one method instead of a
    /// list that has to be edited every time the API grows, which is a list that goes stale.
    /// ⚠ Every failure is reported back as a result, never thrown — an exception escaping here is
    /// swallowed by WebView2 and the page simply waits forever.
    /// </remarks>
    void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        int id = 0;
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson is { Length: > 0 } j && j[0] == '"'
                ? JsonSerializer.Deserialize<string>(j)!
                : e.WebMessageAsJson);
            var root = doc.RootElement;
            id = root.GetProperty("id").GetInt32();
            var name = root.GetProperty("name").GetString() ?? "";
            var args = root.TryGetProperty("args", out var a) && a.ValueKind == JsonValueKind.Array
                ? a.EnumerateArray().ToArray() : [];

            var mi = typeof(Api).GetMethod(name,
                BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            if (mi is null) { Reply(id, null, $"no such method: {name}"); return; }

            var ps = mi.GetParameters();
            var call = new object?[ps.Length];
            for (int i = 0; i < ps.Length; i++)
                call[i] = i < args.Length
                    ? JsonSerializer.Deserialize(args[i].GetRawText(), ps[i].ParameterType)
                    : ps[i].HasDefaultValue ? ps[i].DefaultValue : null;

            Reply(id, mi.Invoke(_api, call), null);
        }
        catch (Exception ex)
        {
            Reply(id, null, (ex.InnerException ?? ex).Message);
        }
    }

    void Reply(int id, object? result, string? error)
    {
        try
        {
            var payload = JsonSerializer.Serialize(new { id, result, error });
            if (InvokeRequired) BeginInvoke(() => _web.CoreWebView2?.PostWebMessageAsJson(payload));
            else _web.CoreWebView2?.PostWebMessageAsJson(payload);
        }
        catch { }
    }

    /// <summary>The interface, embedded in the exe so there is nothing loose to go missing.</summary>
    static string PageHtml()
    {
        var asm = Assembly.GetExecutingAssembly();
        var name = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith("index.html"));
        if (name is not null)
        {
            using var s = asm.GetManifestResourceStream(name)!;
            using var r = new StreamReader(s);
            return r.ReadToEnd();
        }
        // the dev tree, when running from bin/ without the resource bundled
        var dev = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "ui", "index.html");
        if (File.Exists(dev)) return File.ReadAllText(dev);
        return "<h1 style='font:14px sans-serif;color:#fff'>ui/index.html was not bundled</h1>";
    }
}
