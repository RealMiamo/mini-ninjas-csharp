using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace MiniNinjas.Launcher;

/// <summary>
/// The unlock popup: a borderless, click-through, always-on-top window over the game.
/// </summary>
/// <remarks>
/// Drawn by us rather than inside the game, which is what lets it show the real achievement
/// artwork — the in-game overlay route could only ever have drawn text.
/// <para>
/// ⚠ AN OVERLAY WINDOW CANNOT APPEAR OVER EXCLUSIVE FULLSCREEN. A D3D9 device in true fullscreen
/// owns the display and nothing else is composited over it. Windowed and borderless are fine, and
/// that is the honest limit of doing this from outside the process.
/// </para>
/// </remarks>
public sealed class AchievementToast : Form
{
    const int W = 380, H = 92, Pad = 10, IconPx = 64, Gap = 13, Margin = 16;
    const int HoldMs = 5000, FadeMs = 260;

    static readonly List<AchievementToast> Live = [];

    /// <summary>Why the last Pop produced nothing, if it did. A silent catch hides exactly this.</summary>
    public static string? LastError;

    readonly Image? _icon;
    readonly string _title, _desc;
    readonly System.Windows.Forms.Timer _timer = new();
    internal int _phase;                  // 0 = sliding in, 1 = holding, 2 = fading out
    int _elapsed;
    readonly int _slideFrom = 18;

    AchievementToast(string title, string desc, Image? icon)
    {
        _title = title; _desc = desc; _icon = icon;

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        Size = new Size(W, H);
        BackColor = Color.FromArgb(0x1b, 0x28, 0x38);
        DoubleBuffered = true;

        _timer.Interval = 16;
        _timer.Tick += Step;
    }

    // never take focus, never steal a click from the game
    protected override bool ShowWithoutActivation => true;
    protected override CreateParams CreateParams
    {
        get
        {
            var p = base.CreateParams;
            // ⚠ WE OWN THE ALPHA, NOT Form.Opacity. WinForms treats WS_EX_LAYERED as its own:
            // it adds the style below opacity 1 and drops it at 1, while this override keeps
            // putting it back — so the window stayed layered holding the LAST alpha it was given
            // and never went fully opaque, which is why the popup looked see-through. The style
            // is set once here and the alpha is driven directly with SetLayeredWindowAttributes,
            // which also keeps WS_EX_TRANSPARENT (click-through) painting reliably.
            p.ExStyle |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT | WS_EX_LAYERED;
            return p;
        }
    }

    /// <summary>
    /// Render one to a bitmap without showing it, so the look can be checked from a build script.
    /// </summary>
    /// <summary>The alpha the window is actually holding, read back from Windows. 255 = opaque.</summary>
    internal static int ProbeHoldAlpha()
    {
        var t = new AchievementToast("probe", "", null);
        try
        {
            t.CreateControl();
            _ = t.Handle;
            t.SetAlpha(1);                                     // what the hold phase sets
            if (!GetLayeredWindowAttributes(t.Handle, out _, out var a, out _)) return -1;
            return a;
        }
        finally { t.Dispose(); }
    }

    /// <summary>
    /// Pop a real toast and watch it for a couple of seconds, reporting what Windows says about
    /// it. This is the only way to test the thing that actually matters — the timer-driven fade
    /// needs a message loop, so a static render cannot show whether it ever becomes visible.
    /// </summary>
    internal static string TraceLive(Achv a, Image? icon, string? sound)
    {
        var sb = new System.Text.StringBuilder();
        var owner = new Form { Opacity = 0, ShowInTaskbar = false,
                               FormBorderStyle = FormBorderStyle.None, Size = new Size(1, 1) };
        owner.Load += (_, _) =>
        {
            Pop(owner, a, icon, sound);
            sb.AppendLine("popError   : " + (LastError ?? "none"));
            sb.AppendLine("sound      : " + SoundStatus);
            sb.AppendLine("liveCount  : " + Live.Count);
            var t = Live.Count > 0 ? Live[0] : null;
            sb.AppendLine("created    : " + (t is not null));
            if (t is null) { owner.Close(); return; }
            int n = 0;
            var probe = new System.Windows.Forms.Timer { Interval = 120 };
            probe.Tick += (_, _) =>
            {
                n++;
                string line;
                if (t.IsDisposed) line = "disposed";
                else
                {
                    GetLayeredWindowAttributes(t.Handle, out _, out var al, out _);
                    line = $"visible={IsWindowVisible(t.Handle)} alpha={al,3} phase={t._phase} " +
                           $"pos={t.Left},{t.Top} size={t.Width}x{t.Height}";
                }
                sb.AppendLine($"t+{n * 120,4}ms : {line}");
                if (n >= 16) { probe.Stop(); owner.Close(); }
            };
            probe.Start();
        };
        Application.Run(owner);
        return sb.ToString();
    }

    internal static Bitmap Render(Achv a, Image? icon)
    {
        var t = new AchievementToast(a.Title, a.Desc, icon);
        try
        {
            t.CreateControl();
            _ = t.Handle;
            t.SetAlpha(1);                       // DrawToBitmap needs a real handle
            var bmp = new Bitmap(W, H);
            t.DrawToBitmap(bmp, new Rectangle(0, 0, W, H));
            return bmp;
        }
        finally { t.Dispose(); }
    }

    /// <summary>Show one. Safe from any thread.</summary>
    /// <remarks>
    /// ⚠ THE OWNER MAY BE NULL. The backend hands over whatever window it is behind, and that is
    /// now an interface (see ILauncherHost) which a window other than a Form could implement.
    /// A toast with nobody to marshal onto is skipped rather than throwing inside a watcher thread
    /// where nothing would report it.
    /// </remarks>
    public static void Pop(Form? owner, Achv a, Image? icon, string? soundFile)
    {
        if (owner is null || owner.IsDisposed) return;
        void Go()
        {
            try
            {
                var t = new AchievementToast(a.Title, a.Desc, icon);
                Live.Add(t);
                while (Live.Count > 3) { var old = Live[0]; Live.RemoveAt(0); old.Close(); }
                t.Reposition();
                t.Show();
                // ⚠ RE-ASSERT TOPMOST. A game going foreground takes the topmost band with it, so
                // a toast created earlier can end up behind it. Costs nothing and is the
                // difference between showing over a borderless window and not.
                SetWindowPos(t.Handle, HWND_TOPMOST, 0, 0, 0, 0,
                             SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                t._timer.Start();
                Relayout();
                PlaySound(soundFile);
            }
            catch (Exception ex) { LastError = ex.ToString(); }
        }
        if (owner.InvokeRequired) owner.BeginInvoke(Go); else Go();
    }

    /// <summary>Stack upward from the bottom-right of the game's window, newest nearest the corner.</summary>
    static void Relayout()
    {
        var area = GameRect() ?? Screen.PrimaryScreen!.WorkingArea;
        int y = area.Bottom - Margin;
        for (int i = Live.Count - 1; i >= 0; i--)
        {
            var t = Live[i];
            if (t.IsDisposed) continue;
            y -= t.Height;
            t.Location = new Point(area.Right - t.Width - Margin, y + t.SlideOffset());
            y -= 10;
        }
    }

    void Reposition() => Relayout();

    int SlideOffset()
    {
        if (_phase != 0) return 0;
        double k = Math.Min(1.0, _elapsed / (double)FadeMs);
        double e = 1 - (1 - k) * (1 - k);
        return (int)Math.Round((1 - e) * _slideFrom);
    }

    /// <summary>Set the window's alpha directly. 255 is genuinely opaque.</summary>
    void SetAlpha(double k)
    {
        if (!IsHandleCreated || IsDisposed) return;
        var a = (byte)Math.Clamp(Math.Round(k * 255), 0, 255);
        if (a == _alpha) return;
        _alpha = a;
        try { SetLayeredWindowAttributes(Handle, 0, a, LWA_ALPHA); } catch { }
    }
    byte _alpha = 1;                  // not 0/255, so the first SetAlpha always applies

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        SetAlpha(0);                  // start invisible, then fade in
    }

    void Step(object? s, EventArgs e)
    {
        _elapsed += _timer.Interval;
        switch (_phase)
        {
            case 0:
                SetAlpha(Math.Min(1.0, _elapsed / (double)FadeMs));
                Relayout();
                if (_elapsed >= FadeMs) { _phase = 1; _elapsed = 0; SetAlpha(1); }
                break;
            case 1:
                if (_elapsed >= HoldMs) { _phase = 2; _elapsed = 0; }
                break;
            default:
                SetAlpha(Math.Max(0, 1 - _elapsed / (double)FadeMs));
                if (_elapsed >= FadeMs) Close();
                break;
        }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _timer.Stop();
        _timer.Dispose();
        Live.Remove(this);
        base.OnFormClosed(e);
        try { Relayout(); } catch { }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;

        var r = new Rectangle(0, 0, Width - 1, Height - 1);
        using (var bg = new LinearGradientBrush(r, Color.FromArgb(0x2a, 0x47, 0x5e),
                                               Color.FromArgb(0x1b, 0x28, 0x38), 60f))
            g.FillRectangle(bg, r);
        using (var pen = new Pen(Color.FromArgb(56, 0x66, 0xc0, 0xf4)))
            g.DrawRectangle(pen, r);

        var ir = new Rectangle(Pad, (Height - IconPx) / 2, IconPx, IconPx);
        if (_icon is not null)
        {
            g.DrawImage(_icon, ir);
            using var ip = new Pen(Color.FromArgb(120, 0, 0, 0));
            g.DrawRectangle(ip, ir);
        }

        int x = Pad + (_icon is not null ? IconPx + Gap : 0);
        int w = Width - x - Pad;
        using var fLabel = new Font("Segoe UI", 8.25f, FontStyle.Bold);
        using var fName = new Font("Segoe UI", 11f, FontStyle.Bold);
        using var fDesc = new Font("Segoe UI", 8.25f);
        using var bLabel = new SolidBrush(Color.FromArgb(0x66, 0xC0, 0xF4));
        using var bName = new SolidBrush(Color.White);
        using var bDesc = new SolidBrush(Color.FromArgb(0x8F, 0x98, 0xA0));
        var fmt = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };

        int y = 18;
        g.DrawString("Achievement Unlocked!", fLabel, bLabel, new RectangleF(x, y, w, 16), fmt);
        y += 17;
        g.DrawString(_title, fName, bName, new RectangleF(x, y, w, 20), fmt);
        y += 21;
        if (!string.IsNullOrEmpty(_desc))
            g.DrawString(_desc, fDesc, bDesc, new RectangleF(x, y, w, 16), fmt);
    }

    /// <summary>The game window's bounds, so the toast lands on the game and not another monitor.</summary>
    static Rectangle? GameRect()
    {
        try
        {
            foreach (var p in Process.GetProcessesByName("ninja"))
            {
                if (p.MainWindowHandle == IntPtr.Zero) continue;
                if (GetWindowRect(p.MainWindowHandle, out var r))
                {
                    var rect = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
                    if (rect.Width > 200 && rect.Height > 200) return rect;
                }
            }
        }
        catch { }
        return null;
    }

    /// <summary>
    /// Play the unlock sound.
    /// </summary>
    /// <remarks>
    /// MCI rather than SoundPlayer: the file is an mp3 and SoundPlayer only handles WAV. Opened
    /// once under an alias and replayed from 0 so repeats do not pile up devices. Silent on
    /// failure — no sound must never cost the popup.
    /// </remarks>
    /// <summary>Play the unlock sound on its own, with no popup — the in-game overlay draws that.</summary>
    public static void PlayUnlockSound(string? file, int volume = 100) => PlaySound(file, volume);

    static bool _sndOpen;

    /// <summary>What the sound last did. ⚠ A silent failure here is indistinguishable from "no
    /// sound configured", which is why the result is kept rather than swallowed.</summary>
    public static string SoundStatus = "not tried";

    /// <summary>
    /// Play the unlock sound.
    /// </summary>
    /// <summary>
    /// Play the unlock sound at <paramref name="volume"/> percent.
    /// </summary>
    /// <remarks>
    /// ⚠ THE ALIAS IS OPENED FRESH EVERY TIME. Keeping it open across a game start is what made the
    /// sound go quiet: the handle survives but the audio device behind it does not, and MCI then
    /// reports a perfectly successful `play` into nothing. There is no error to react to, which is
    /// why "it plays in the launcher but not while the game is running" was so hard to see. One
    /// notification sound every few minutes is not worth caching a device for.
    /// <para>
    /// ⚠ VOLUME IS SET BETWEEN open AND play. `setaudio` on an alias that is already playing is
    /// ignored by some drivers, and MCI's scale is 0-1000, not 0-100.
    /// </para>
    /// </remarks>
    static void PlaySound(string? file, int volume = 100)
    {
        if (string.IsNullOrEmpty(file)) { SoundStatus = "no file found"; return; }
        if (!File.Exists(file)) { SoundStatus = "missing: " + file; return; }
        try
        {
            // whatever state a previous play left behind, it goes
            mciSendStringW("close mnachv", null, 0, IntPtr.Zero);
            _sndOpen = false;

            int rc = mciSendStringW($"open \"{file}\" type mpegvideo alias mnachv", null, 0, IntPtr.Zero);
            if (rc != 0)
            {
                // let MCI work the type out from the extension instead
                rc = mciSendStringW($"open \"{file}\" alias mnachv", null, 0, IntPtr.Zero);
                if (rc != 0) { SoundStatus = $"MCI open failed ({rc})"; Log(SoundStatus); return; }
            }
            _sndOpen = true;

            int vol = Math.Clamp(volume, 0, 100) * 10;          // MCI wants 0-1000
            int vr = mciSendStringW($"setaudio mnachv volume to {vol}", null, 0, IntPtr.Zero);

            int pr = mciSendStringW("play mnachv from 0", null, 0, IntPtr.Zero);
            SoundStatus = pr == 0
                ? $"playing at {volume}%: {Path.GetFileName(file)}" + (vr == 0 ? "" : $" (volume refused {vr})")
                : $"MCI play failed ({pr})";
            Log(SoundStatus);
        }
        catch (Exception e) { SoundStatus = "threw: " + e.Message; Log(SoundStatus); }
    }

    /// <summary>
    /// ⚠ THE SOUND STATUS HAS TO BE READABLE FROM OUTSIDE THE INTERFACE. It was only ever shown on
    /// a diagnostics panel, so "no sound" came with no way to tell a missing file from a refused
    /// device from a play that silently went nowhere. It now also goes to a log beside the game.
    /// </summary>
    static void Log(string msg)
    {
        try
        {
            var dir = Path.Combine(AppContext.BaseDirectory, "ModdedGame");
            if (!Directory.Exists(dir)) dir = AppContext.BaseDirectory;
            File.AppendAllText(Path.Combine(dir, "overlay.log"),
                DateTime.Now.ToString("HH:mm:ss.fff") + "  launcher sound: " + msg + Environment.NewLine);
        }
        catch { }
    }

    const int WS_EX_NOACTIVATE = 0x08000000, WS_EX_TOOLWINDOW = 0x00000080,
              WS_EX_TRANSPARENT = 0x00000020, WS_EX_LAYERED = 0x00080000;

    [StructLayout(LayoutKind.Sequential)]
    struct RECT { public int Left, Top, Right, Bottom; }

    const int LWA_ALPHA = 0x2;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetWindowRect(IntPtr hWnd, out RECT r);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetLayeredWindowAttributes(IntPtr hWnd, uint key, byte alpha, int flags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetLayeredWindowAttributes(IntPtr hWnd, out uint key, out byte alpha, out int flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool IsWindowVisible(IntPtr hWnd);

    static readonly IntPtr HWND_TOPMOST = new(-1);
    const int SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOACTIVATE = 0x10;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, int flags);

    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    static extern int mciSendStringW(string cmd, System.Text.StringBuilder? ret, int retLen, IntPtr cb);
}
