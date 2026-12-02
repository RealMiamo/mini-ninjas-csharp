// Where the Mod Launcher is. One field, and a button that fills it in.
//
// The author, in order: "add a settings button where you can find mod launcher file path so you can
// launcht he copies innside mini ninjas server", "why does it tell me too add python? i should just
// need the file location for mod studio", "and it shoudl auto find it", "you should have a button
// you click too auto find game ... i mean launcher", "make the check auto fill so the user doesent
// have too copy the answer".
//
// So there is no Python box (the launcher's .exe runs the worker with the frida it already
// carries), and Find it does the finding AND the filling -- reporting a path for someone to retype
// is work handed back to the person who asked for it.

namespace MiniNinjas.Mp;

public sealed class SettingsForm : Form
{
    private readonly TextBox _launcher = new();
    private readonly Label _result = new() { Dock = DockStyle.Fill, AutoSize = false };
    private readonly Button _find = new() { Text = "Find it", Width = 90 };
    private readonly string _gameDir;

    public string LauncherPath => _launcher.Text.Trim();

    public SettingsForm(string launcher, string gameDir)
    {
        _gameDir = gameDir;
        Text = "Settings";
        Width = 700;
        Height = 240;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        _launcher.Text = launcher;
        _launcher.AccessibleName = "Mod Launcher";
        _result.AccessibleName = "result";

        var row = new Panel { Dock = DockStyle.Top, Height = 34, Padding = new Padding(8, 6, 8, 0) };
        var lab = new Label
        {
            Text = "Mod Launcher", Dock = DockStyle.Left, Width = 90,
            Padding = new Padding(0, 4, 0, 0),
        };
        var browse = new Button { Text = "...", Dock = DockStyle.Right, Width = 32 };
        browse.Click += (_, _) => Browse();
        _find.Dock = DockStyle.Right;
        _find.Click += async (_, _) => await FindIt();
        _launcher.Dock = DockStyle.Fill;
        row.Controls.Add(_launcher);
        row.Controls.Add(browse);
        row.Controls.Add(_find);
        row.Controls.Add(lab);

        var hint = new Label
        {
            Dock = DockStyle.Top, Height = 30, Padding = new Padding(10, 4, 10, 0),
            Text = "The folder with \"" + SteamFinder.LauncherExe + "\" in it. " +
                   "Press Find it, or leave it empty -- it is looked for automatically.",
        };

        var bar = new Panel { Dock = DockStyle.Bottom, Height = 42, Padding = new Padding(8) };
        var ok = new Button
        {
            Text = "OK", Width = 80, Dock = DockStyle.Right, DialogResult = DialogResult.OK,
        };
        var cancel = new Button
        {
            Text = "Cancel", Width = 80, Dock = DockStyle.Right, DialogResult = DialogResult.Cancel,
        };
        bar.Controls.Add(cancel);
        bar.Controls.Add(ok);
        /* ⚠ NO AcceptButton. The key press that opens this dialog finishes AFTER it is up, and
           its key-up reaches the new window: with a default button, the dialog accepted itself and
           vanished the instant it appeared -- which is exactly what it did, auto-finding the
           launcher and closing before anything could be read. Esc to cancel is safe, because Esc
           is not how anyone opens it. */
        CancelButton = cancel;

        var res = new Panel { Dock = DockStyle.Fill, Padding = new Padding(10, 6, 10, 6) };
        res.Controls.Add(_result);

        Controls.Add(res);
        Controls.Add(bar);
        Controls.Add(hint);
        Controls.Add(row);

        Shown += async (_, _) => await FindIt();     // say where things stand without being asked
    }

    private void Browse()
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = "The folder with " + SteamFinder.LauncherExe + " in it",
            SelectedPath = Directory.Exists(_launcher.Text) ? _launcher.Text : "",
        };
        if (dlg.ShowDialog(this) == DialogResult.OK) _launcher.Text = dlg.SelectedPath;
    }

    /// <summary>Find the launcher, FILL THE BOX with it, and say whether copies can be started.
    ///
    /// ⚠ Off the UI thread: it walks several candidate folders, and a window that stops
    /// repainting while it does looks broken.</summary>
    private async Task FindIt()
    {
        _find.Enabled = false;
        _result.Text = "looking...";
        var given = LauncherPath;
        var game = _gameDir;
        try
        {
            var s = await Task.Run(() => CopyLauncher.Find(game, given));
            // the point of the button: what it found goes IN, so there is nothing to copy out
            if (s.FoundIn.Length > 0 && !PathEquals(s.FoundIn, given)) _launcher.Text = s.FoundIn;

            _result.Text = s.Ready
                ? "Ready — copies can be started.\r\n\r\n" +
                  "injector:  " + s.Inject + "\r\n" +
                  "overlay:   " + s.Overlay + "\r\n" +
                  "           both are the launcher's own, so there is no Python in this at all\r\n" +
                  "game:      " + s.GameExe
                : "Copies cannot be started yet.\r\n\r\n" + s.Problem +
                  "\r\n\r\ninjector:  " + (s.Inject.Length > 0 ? s.Inject : "(not found)") +
                  "\r\ngame:      " + (s.GameExe.Length > 0 ? s.GameExe : "(not found)");
        }
        catch (Exception e)
        {
            _result.Text = "could not look: " + e.Message;
        }
        finally
        {
            _find.Enabled = true;
        }
    }

    private static bool PathEquals(string a, string b)
    {
        try
        {
            return Path.GetFullPath(a).TrimEnd('\\')
                       .Equals(Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception) { return false; }
    }
}
