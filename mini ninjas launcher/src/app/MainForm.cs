using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace MiniNinjas.Launcher;

/// <summary>
/// Window chrome, which Windows will not style for us.
/// <para>
/// ⚠ A dark app does NOT get a dark title bar for free. Left alone, Windows 11 draws a light
/// caption and lays Mica over it, which samples the desktop wallpaper — that is where the
/// washed-out brown tint came from, and it is not the app's own colour at all. Four attributes fix
/// it: dark mode on, an explicit caption and text colour, and the backdrop turned off so nothing is
/// sampled through it.
/// </para>
/// </summary>
static class Chrome
{
    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    const int UseImmersiveDarkMode = 20;   // Windows 10 20H1 and later
    const int CaptionColor         = 35;   // Windows 11 22000 and later
    const int TextColor            = 36;
    const int SystemBackdropType   = 38;
    const int BackdropNone         = 1;

    /// <summary>COLORREF is 0x00BBGGRR, not RGB — swapped, or the title bar comes out blue.</summary>
    static int Bgr(int r, int g, int b) => (b << 16) | (g << 8) | r;

    public static void MakeDark(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        void Set(int attr, int value) { try { DwmSetWindowAttribute(hwnd, attr, ref value, sizeof(int)); } catch { } }
        Set(UseImmersiveDarkMode, 1);
        Set(SystemBackdropType, BackdropNone);
        Set(CaptionColor, Bgr(0x14, 0x16, 0x1a));   // the same near-black the interface sits on
        Set(TextColor,    Bgr(0xe6, 0xe9, 0xef));
    }
}

/// <summary>
/// The launcher window: an Edge WebView2 showing the SAME HTML/CSS/JS interface the Python
/// launcher shows, with a C# backend behind it instead of pywebview.
/// <para>
/// ⚠ THE INTERFACE IS NOT REWRITTEN. `ui/index.html` is lifted verbatim out of
/// HiroInvisMod.py's HTML string, so the window looks and behaves exactly as before. Everything
/// here exists to make that unchanged page believe it is still talking to pywebview.
/// </para>
/// </summary>
public sealed class MainForm : Form, ILauncherHost
{
    readonly WebView2 _web = new() { Dock = DockStyle.Fill };
    readonly Api _api;
    CoreWebView2Environment? _env;

    /// <summary>
    /// The pywebview compatibility shim.
    /// <para>
    /// pywebview gives the page a `window.pywebview.api` object whose every method returns a
    /// Promise, and fires a `pywebviewready` event once it is usable — the page's last line is
    /// <c>window.addEventListener('pywebviewready', init)</c>, so without that event nothing
    /// starts. A Proxy stands in for the api object so any method name forwards without having to
    /// be listed here twice.
    /// </para>
    /// </summary>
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

    /// <param name="env">
    /// An environment Program already created, so Edge is not started twice. Null means this
    /// window was opened on its own (the native window's "Full interface" button) and should make
    /// its own.
    /// </param>
    public MainForm(Api api, CoreWebView2Environment? env = null)
    {
        _api = api;
        _api.Host = this;
        _env = env;

        Text = "Mini Ninjas Magic Mod Launcher v" + Api.CurrentVersion;
        // the Python window's own numbers, kept so the launcher opens the same size as before
        ClientSize = new Size(900, 506);
        MinimumSize = new Size(640, 360);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(0x14, 0x16, 0x1a);
        LoadIcon();
        Controls.Add(_web);
        // the handle has to exist before DWM will take the attributes, and again on Shown because
        // a theme change between the two can put the light caption back
        HandleCreated += (_, _) => Chrome.MakeDark(Handle);
        Shown += async (_, _) => { Chrome.MakeDark(Handle); await Boot(); _api.StartAchievementWatch(); };
        FormClosed += (_, _) => _api.StopAchievementWatch();
    }

    /// <summary>
    /// The window and taskbar icon. ApplicationIcon in the csproj gives the EXE its icon in
    /// Explorer, but WinForms does not pick that up for the form itself, so it is loaded here too —
    /// from the shipped logo/logo.ico, falling back to the icon baked into the exe.
    /// </summary>
    void LoadIcon()
    {
        try
        {
            var p = Path.Combine(Api.AppDir, "logo", "logo.ico");
            if (File.Exists(p)) { Icon = new Icon(p); return; }
        }
        catch { }
        try
        {
            if (Environment.ProcessPath is { } exe)
                Icon = System.Drawing.Icon.ExtractAssociatedIcon(exe);
        }
        catch { }
    }

    async Task Boot()
    {
        // a per-user data folder: WebView2 refuses to start if it cannot write beside the exe,
        // which is exactly the case when the launcher sits in Program Files or a game folder
        var dataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MiniNinjasLauncher", "webview");
        Directory.CreateDirectory(dataDir);

        // ⚠ NO DOWNLOADING AND NO INSTALLING — see WebViewRuntime for why that is a rule. A bundled
        // engine is used when the build carries one, otherwise the machine's own; if neither works
        // the person is told plainly and asked for a report, never sent to a download page.
        var (engineSource, engineDetail) = WebViewRuntime.Resolve();
        WebViewRuntime.Log($"engine: {engineSource}" +
                           (engineDetail is null ? "" : $" ({engineDetail})"));

        var env = _env ?? await WebViewRuntime.CreateAsync(dataDir);
        if (env is null)
        {
            // ⚠ THE DETAILS GO IN THE BOX, not only in the log. A tester who cannot open the
            // launcher has no reason to know launcher.log exists, and if the exe was run from
            // inside the .zip the log is written into a temp folder that gets swept away — so a
            // message with no facts in it produced the only report possible: "it gave the error".
            var report = WebViewRuntime.FailureMessage(null);
            WebViewRuntime.Log("interface could not start:" + Environment.NewLine + report);
            WebViewRuntime.LogCopy(report);      // survives a temp-folder launch
            try { Clipboard.SetText(report); } catch { }
            MessageBox.Show(this, report + Environment.NewLine
                + "(this text has been copied to your clipboard — paste it into the report)",
                "Mini Ninjas Magic Mod Launcher", MessageBoxButtons.OK, MessageBoxIcon.Error);
            Close();
            return;
        }

        await _web.EnsureCoreWebView2Async(env);
        var core = _web.CoreWebView2;

        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.IsZoomControlEnabled = false;

        // links to real sites open in the user's browser, never inside the launcher frame
        core.NewWindowRequested += (_, e) => { e.Handled = true; Api.OpenExternal(e.Uri); };

        core.WebMessageReceived += OnMessage;
        await core.AddScriptToExecuteOnDocumentCreatedAsync(Shim);

        core.NavigationCompleted += async (_, _) =>
            // ⚠ AFTER navigation, not with the shim. The shim runs before the page's own script,
            // so firing the event there would be too early: the listener the page adds on its last
            // line would never see it and init() would never run.
            await core.ExecuteScriptAsync("window.dispatchEvent(new Event('pywebviewready'))");

        core.NavigateToString(Api.LoadUiHtml());
    }

    async void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        int id = 0;
        try
        {
            var msg = JsonNode.Parse(e.TryGetWebMessageAsString())!.AsObject();
            id = (int)msg["id"]!;
            string name = (string)msg["name"]!;
            var args = msg["args"]?.AsArray() ?? [];
            object? result = await Dispatch(name, args);
            Reply(id, result, null);
        }
        catch (Exception ex)
        {
            Reply(id, null, (ex.InnerException ?? ex).Message);
        }
    }

    /// <summary>Find the Api method the page asked for and call it with the JSON arguments.</summary>
    async Task<object?> Dispatch(string name, JsonArray args)
    {
        var m = typeof(Api).GetMethod(name,
            BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase)
            ?? throw new MissingMethodException($"the interface called pywebview.api.{name}(), " +
                                                "which this launcher does not implement yet");
        var ps = m.GetParameters();
        var call = new object?[ps.Length];
        for (int i = 0; i < ps.Length; i++)
        {
            var node = i < args.Count ? args[i] : null;
            call[i] = node is null
                ? (ps[i].HasDefaultValue ? ps[i].DefaultValue : null)
                : Convert(node, ps[i].ParameterType);
        }
        var r = m.Invoke(_api, call);
        if (r is Task t) { await t; r = t.GetType().IsGenericType ? ((dynamic)t).Result : null; }
        return r;
    }

    static object? Convert(JsonNode node, Type want)
    {
        if (want == typeof(JsonNode) || want == typeof(object)) return node;
        if (want == typeof(string)) return node.GetValueKind() == JsonValueKind.Null ? null : node.ToString();
        if (want == typeof(bool)) return node.GetValue<bool>();
        if (want == typeof(int)) return node.GetValue<int>();
        if (want == typeof(double)) return node.GetValue<double>();
        if (want == typeof(string[])) return node.AsArray().Select(x => x!.ToString()).ToArray();
        return node;
    }

    void Reply(int id, object? result, string? error)
    {
        var o = new JsonObject { ["id"] = id };
        if (error is not null) o["error"] = error;
        else o["result"] = result is null ? null
                         : result as JsonNode ?? JsonSerializer.SerializeToNode(result);
        var json = o.ToJsonString();
        // same rule as CallJs: the control is only safe to touch on the UI thread, and an await
        // inside a handler can resume elsewhere
        if (IsDisposed || !IsHandleCreated) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(() => Reply(id, result, error)); }
            catch (ObjectDisposedException) { } catch (InvalidOperationException) { }
            return;
        }
        try { _web.CoreWebView2?.PostWebMessageAsString(json); } catch { }
    }

    /// <summary>Push to the page the way the Python backend does (window.__status and friends).</summary>
    /// <summary>
    /// Push to the page the way the Python backend does (window.__status and friends).
    /// </summary>
    /// <remarks>
    /// ⚠ MARSHAL FIRST, TOUCH THE CONTROL SECOND. `CoreWebView2` may only be ACCESSED from the UI
    /// thread — reading the property, not just calling it — so an `if (_web.CoreWebView2 is null)`
    /// placed before the thread check throws from a worker. The delivery logs progress from a
    /// Parallel.ForEach, so that produced one "CoreWebView2 can only be accessed from the UI
    /// thread" per archive and buried the actual work.
    /// </remarks>
    public void CallJs(string js)
    {
        if (IsDisposed || !IsHandleCreated) return;
        if (InvokeRequired)
        {
            // the form can close between the check and the post, which is a race, not an error
            try { BeginInvoke(() => CallJs(js)); } catch (ObjectDisposedException) { } catch (InvalidOperationException) { }
            return;
        }
        try { _web.CoreWebView2?.ExecuteScriptAsync(js); } catch { }
    }

    public void Status(string msg) =>
        CallJs($"window.__status && window.__status({JsonSerializer.Serialize(msg)})");

    public string? PickFolder(string title)
    {
        using var d = new FolderBrowserDialog { Description = title, UseDescriptionForTitle = true };
        return d.ShowDialog(this) == DialogResult.OK ? d.SelectedPath : null;
    }

    // ── the achievement popup, which is this window's to draw ───────────────────────────────
    public void Achievement(Achv a, string? iconDataUri, string? soundFile)
    {
        AchievementToast.LastError = null;
        AchievementToast.Pop(this, a, ToastHost.Decode(iconDataUri), soundFile);
    }

    public void PlayUnlockSound(string? soundFile, int volume) =>
        AchievementToast.PlayUnlockSound(soundFile, volume);

    public string? LastAchievementError => AchievementToast.LastError;

    public string AchievementSoundStatus => AchievementToast.SoundStatus;

    public string? PickFile(string title, string filter)
    {
        using var d = new OpenFileDialog { Title = title, Filter = filter, Multiselect = false };
        return d.ShowDialog(this) == DialogResult.OK ? d.FileName : null;
    }
}
