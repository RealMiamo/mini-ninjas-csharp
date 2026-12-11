using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace MiniNinjas.Ava;

/// <summary>Log in, or make an account: a name and a password, nothing else.</summary>
internal sealed class LoginDialog : Window
{
    readonly MainWindow _owner;
    readonly TextBox _name = Box("Name"), _pass = Box("Password"), _again = Box("Password again");
    readonly TextBlock _title = new(), _problem = new(), _askText = new();
    readonly Button _go = new(), _other = new();
    bool _making, _busy;

    public LoginDialog(MainWindow owner)
    {
        _owner = owner;
        Title = "Log in";
        Width = 360;
        SizeToContent = SizeToContent.Height;
        Background = Brush.Parse("#14161A");
        FontFamily = new FontFamily("Segoe UI");
        RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        CanResize = false;
        ShowInTaskbar = false;

        // the theme turns a box black while it is typed in, and its hint with it
        foreach (var k in new[] { "TextControlBackgroundFocused", "TextControlBackgroundPointerOver" }) Resources[k] = Brush.Parse("#1AFFFFFF");
        foreach (var k in new[] { "TextControlForegroundFocused", "TextControlForegroundPointerOver" }) Resources[k] = Brushes.White;
        foreach (var k in new[] { "TextControlPlaceholderForegroundFocused", "TextControlPlaceholderForegroundPointerOver" }) Resources[k] = Brush.Parse("#80FFFFFF");
        Resources["TextControlBorderBrushFocused"] = Brush.Parse("#8BD968");
        _name.MaxLength = 20;
        _pass.PasswordChar = '•';
        _again.PasswordChar = '•';
        _title.Foreground = Brushes.White; _title.FontSize = 20; _title.FontWeight = FontWeight.Bold; _title.Margin = new Thickness(0, 0, 0, 14);
        _problem.Foreground = Brush.Parse("#FF9A8A"); _problem.FontSize = 12.5; _problem.TextWrapping = TextWrapping.Wrap; _problem.Margin = new Thickness(0, 2, 0, 8);
        _go.HorizontalAlignment = HorizontalAlignment.Stretch; _go.HorizontalContentAlignment = HorizontalAlignment.Center;
        _go.Background = Brush.Parse("#276B0D"); _go.Foreground = Brushes.White; _go.FontWeight = FontWeight.Bold; _go.FontSize = 14;
        _go.CornerRadius = new CornerRadius(5); _go.Padding = new Thickness(0, 9); _go.IsDefault = true;
        _go.Click += async (_, _) => await Go();
        _askText.Foreground = Brush.Parse("#80FFFFFF"); _askText.FontSize = 12; _askText.VerticalAlignment = VerticalAlignment.Center;
        _other.Background = Brushes.Transparent; _other.BorderThickness = new Thickness(0); _other.Foreground = Brush.Parse("#8BD968"); _other.FontSize = 12; _other.Padding = new Thickness(6, 2);
        _other.Cursor = new Cursor(StandardCursorType.Hand);
        _other.Click += (_, _) => { _making = !_making; Dress(); };

        Content = new StackPanel
        {
            Margin = new Thickness(26, 22, 26, 20),
            Children =
            {
                _title, _name, _pass, _again, _problem, _go,
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 14, 0, 0), Children = { _askText, _other } },
            },
        };
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        Opened += (_, _) => _name.Focus();
        Dress();
    }

    void Dress()
    {
        Title = _title.Text = _making ? "Create an account" : "Log in";
        _go.Content = _making ? "Create account" : "Log in";
        _again.IsVisible = _making;
        _askText.Text = _making ? "Already have an account?" : "New here?";
        _other.Content = _making ? "Log in" : "Create an account";
        Problem("");
    }

    void Problem(string text) { _problem.Text = text; _problem.IsVisible = text.Length > 0; }

    async Task Go()
    {
        if (_busy) return;
        string name = _name.Text ?? "", pass = _pass.Text ?? "";
        if (_making && pass != (_again.Text ?? "")) { Problem("The two passwords are not the same."); return; }
        _busy = true; _go.IsEnabled = false;
        bool making = _making;
        string? bad;
        try { bad = await Task.Run(() => making ? _owner.Api.Accounts.Create(name, pass) : _owner.Api.Accounts.Login(name, pass)); }
        catch (Exception e) { bad = "That did not work: " + e.Message; }
        _busy = false; _go.IsEnabled = true;
        if (bad is not null) { Problem(bad); return; }
        _owner.ShowAccount();
        _owner.SetStatus(making ? $"Account made. You are logged in as {_owner.Api.Accounts.Me?.Name}." : $"Logged in as {_owner.Api.Accounts.Me?.Name}.");
        Close();
    }

    static TextBox Box(string hint) => new()
    {
        Watermark = hint,
        FontSize = 14,
        Background = Brush.Parse("#0FFFFFFF"),
        Foreground = Brush.Parse("#E0FFFFFF"),
        BorderBrush = Brush.Parse("#26FFFFFF"),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(5),
        Padding = new Thickness(10, 8),
        Margin = new Thickness(0, 0, 0, 10),
    };
}
