// The server's rules: console commands every player in the session runs when they join.
//
// The author: "can we add a server rules button where u click on it and it shows a text editor where you
// can make console command default".
//
// One command per line, exactly as typed into the in-game console (`;` chaining and `wait <sec>`
// work too). Blank lines and lines starting with # or // are notes. A running server sends a
// changed text to everyone already in the session, so pressing Save is enough.

namespace MiniNinjas.Mp;

public sealed class RulesForm : Form
{
    /// <summary>Rules are sent inside one datagram with the join reply; this keeps them well
    /// inside it.</summary>
    public const int MaxLength = 8000;

    private readonly TextBox _text = new()
    {
        Multiline = true, AcceptsReturn = true, AcceptsTab = true, WordWrap = false,
        ScrollBars = ScrollBars.Both, Dock = DockStyle.Fill, MaxLength = MaxLength,
        Font = new Font(FontFamily.GenericMonospace, 10f),
    };

    public string Rules => _text.Text.Replace("\r\n", "\n").TrimEnd();

    public RulesForm(string serverName, string rules, bool running)
    {
        Text = $"Server rules — {serverName}";
        StartPosition = FormStartPosition.CenterParent;
        Size = new Size(560, 440);
        MinimumSize = new Size(380, 260);
        ShowInTaskbar = false;

        var help = new Label
        {
            Dock = DockStyle.Top, Height = 54, Padding = new Padding(6, 6, 6, 0),
            Text = "Console commands every player runs when they join, one per line, as you would "
                   + "type them in the game's console. Lines starting with # are notes."
                   + (running ? "\r\nThis server is running: Save sends the new rules to everyone in it." : ""),
        };
        _text.Text = (rules ?? "").Replace("\r\n", "\n").Replace("\n", "\r\n");

        var save = new Button { Text = "Save", DialogResult = DialogResult.OK, Width = 90, Dock = DockStyle.Right };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Width = 90, Dock = DockStyle.Right };
        var bar = new Panel { Dock = DockStyle.Bottom, Height = 38, Padding = new Padding(6) };
        bar.Controls.Add(save);
        bar.Controls.Add(new Panel { Width = 6, Dock = DockStyle.Right });
        bar.Controls.Add(cancel);

        var body = new Panel { Dock = DockStyle.Fill, Padding = new Padding(6, 0, 6, 0) };
        body.Controls.Add(_text);
        Controls.Add(body);
        Controls.Add(bar);
        Controls.Add(help);
        AcceptButton = null;          // Enter is a new line in the editor, not Save
        CancelButton = cancel;
    }
}
