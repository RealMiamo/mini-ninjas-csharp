using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace MiniNinjas.Ava;

/// <summary>
/// The Settings box: the game folder, who you are, and the mod-thumbnail switch.
/// </summary>
/// <remarks>
/// ⚠ THE FOLDER PICKER LIVES HERE, NOT IN THE BACKEND. Avalonia's picker is asynchronous and
/// <see cref="MiniNinjas.Launcher.ILauncherHost.PickFolder"/> is not — blocking the UI thread on
/// it deadlocks, because the dialog needs that thread to run. The HTML interface routed browsing
/// through the backend; here the window does its own, which is what an async picker requires.
/// <para>
/// ⚠ Nothing is written until Save. The page's box behaves the same way, and a settings dialog
/// that saves as you type has no Cancel worth the name.
/// </para>
/// </remarks>
internal sealed class SettingsDialog : Window
{
    readonly MainWindow _owner;
    readonly TextBox _path = new();
    readonly TextBox _author = new();
    readonly CheckBox _thumbs = new();

    public SettingsDialog(MainWindow owner)
    {
        _owner = owner;
        Title = "Settings";
        Width = 560;
        Height = 330;
        Background = Brush.Parse("#14161A");
        RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        CanResize = false;
        Content = Build();
    }

    Control Build()
    {
        var root = new StackPanel { Margin = new Thickness(20) };

        root.Children.Add(Label("Game folder"));
        _path.Text = _owner.GamePath;
        _path.Watermark = "Path to game folder…";
        Style(_path);

        var auto = Small("Auto", () =>
        {
            var found = _owner.Api.auto_detect()?.ToString() ?? "";
            if (found.Length > 0) _path.Text = found;
            else _owner.SetStatus("No Mini Ninjas install found — use Browse.");
        });
        var browse = Small("Browse", async () =>
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Pick the Mini Ninjas folder (the one with ninja.exe)",
                AllowMultiple = false,
            });
            var picked = folders.FirstOrDefault()?.TryGetLocalPath();
            if (!string.IsNullOrEmpty(picked)) _path.Text = picked;
        });

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), Margin = new Thickness(0, 0, 0, 16) };
        row.Children.Add(_path);
        Grid.SetColumn(auto, 1);
        Grid.SetColumn(browse, 2);
        row.Children.Add(auto);
        row.Children.Add(browse);
        root.Children.Add(row);

        root.Children.Add(Label("Your name on mods you export"));
        _author.Text = _owner.Config["author_name"]?.ToString() ?? "";
        _author.Watermark = "Leave blank to stay anonymous";
        _author.MaxLength = 64;
        Style(_author);
        _author.Margin = new Thickness(0, 0, 0, 16);
        root.Children.Add(_author);

        bool thumbsOn = _owner.Config["show_mod_thumbs"] is not JsonValue tv
                        || !tv.TryGetValue<bool>(out var t) || t;
        _thumbs.Content = "Show mod thumbnail images";
        _thumbs.IsChecked = thumbsOn;
        _thumbs.Foreground = Brush.Parse("#E0FFFFFF");
        _thumbs.Margin = new Thickness(0, 0, 0, 20);
        root.Children.Add(_thumbs);

        var save = Small("Save", Save);
        save.Background = Brush.Parse("#276B0D");
        save.Foreground = Brushes.White;
        var cancel = Small("Cancel", Close);
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        buttons.Children.Add(cancel);
        buttons.Children.Add(save);
        root.Children.Add(buttons);

        return root;
    }

    void Save()
    {
        var game = (_path.Text ?? "").Trim();
        if (game.Length > 0 && !File.Exists(Path.Combine(game, "ninja.exe")))
        {
            _owner.SetStatus("That folder has no ninja.exe in it — nothing was saved.");
            return;
        }
        _owner.Config["game_path"] = game;
        _owner.Config["author_name"] = (_author.Text ?? "").Trim();
        _owner.Config["show_mod_thumbs"] = _thumbs.IsChecked == true;
        _owner.SaveConfig();
        _owner.LoadState();
        _owner.RefreshTab();
        _owner.SetStatus("Settings saved.");
        Close();
    }

    static TextBlock Label(string text) => new()
    {
        Text = text,
        Foreground = Brush.Parse("#66FFFFFF"),
        FontSize = 11,
        FontWeight = FontWeight.Bold,
        Margin = new Thickness(0, 0, 0, 6),
    };

    static void Style(TextBox t)
    {
        t.Background = Brush.Parse("#2E000000");
        t.Foreground = Brush.Parse("#E0FFFFFF");
        t.BorderBrush = Brush.Parse("#17FFFFFF");
        t.CornerRadius = new CornerRadius(5);
    }

    static Button Small(string text, Action onClick)
    {
        var b = new Button
        {
            Content = text,
            Background = Brush.Parse("#12FFFFFF"),
            Foreground = Brush.Parse("#CCFFFFFF"),
            BorderBrush = Brush.Parse("#21FFFFFF"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(16, 6),
            Margin = new Thickness(8, 0, 0, 0),
            MinWidth = 86,
            HorizontalContentAlignment = HorizontalAlignment.Center,
        };
        b.Click += (_, _) => onClick();
        return b;
    }

    static Button Small(string text, Func<Task> onClick)
    {
        var b = Small(text, () => { });
        b.Click += async (_, _) => await onClick();
        return b;
    }
}
