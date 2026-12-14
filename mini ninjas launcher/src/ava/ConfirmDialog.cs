using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace MiniNinjas.Ava;

/// <summary>
/// "Are you sure?" before something that can't be taken back with one click: unfriend, block (the author 2026-12-14: "add a "are
/// you sure you want too unfriend" and block when you click too unfriend or block someone"), ban, turning the server off.
/// </summary>
internal sealed class ConfirmDialog : Window
{
    bool _yes;

    ConfirmDialog(string question, string words, string yes)
    {
        Title = "Are you sure?";
        Width = 380;
        SizeToContent = SizeToContent.Height;
        Background = Brush.Parse("#14161A");
        FontFamily = new FontFamily("Segoe UI");
        RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        CanResize = false;
        ShowInTaskbar = false;

        var no = new Button
        {
            Content = "Cancel", Background = Brush.Parse("#1FFFFFFF"), Foreground = Brush.Parse("#E0FFFFFF"), FontSize = 13.5,
            CornerRadius = new CornerRadius(5), Padding = new Thickness(18, 8), IsCancel = true,
        };
        var ok = new Button
        {
            Content = yes.Replace("_", "__"), Background = Brush.Parse("#8B2A20"), Foreground = Brushes.White, FontWeight = FontWeight.Bold,
            FontSize = 13.5, CornerRadius = new CornerRadius(5), Padding = new Thickness(18, 8),
        };
        no.Click += (_, _) => Close();
        ok.Click += (_, _) => { _yes = true; Close(); };
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        Opened += (_, _) => no.Focus();     // (Enter doesn't do it by mistake)

        Content = new StackPanel
        {
            Margin = new Thickness(24, 20, 24, 18),
            Children =
            {
                new TextBlock { Text = question, Foreground = Brushes.White, FontSize = 16, FontWeight = FontWeight.Bold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) },
                new TextBlock { Text = words, Foreground = Brush.Parse("#B0FFFFFF"), FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 18) },
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8, Children = { no, ok } },
            },
        };
    }

    /// <summary>Ask; true when they pressed <paramref name="yes"/>.</summary>
    public static async Task<bool> Ask(Window owner, string question, string words, string yes)
    {
        var d = new ConfirmDialog(question, words, yes);
        await d.ShowDialog(owner);
        return d._yes;
    }

    /// <summary>The ones for a friend: unfriend.</summary>
    public static Task<bool> Unfriend(Window owner, string name) => Ask(owner,
        $"Are you sure you want to unfriend {name}?",
        "You won't be friends any more, and you won't see when they're online. You can ask again later.", "Unfriend");

    /// <summary>Block.</summary>
    public static Task<bool> Block(Window owner, string name) => Ask(owner,
        $"Are you sure you want to block {name}?",
        "They can't find you, see your profile or ask you to be friends, and if you're friends you stop being friends. You can unblock them later.",
        "Block");
}
