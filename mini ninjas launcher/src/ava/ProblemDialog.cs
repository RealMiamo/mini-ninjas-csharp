using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace MiniNinjas.Ava;

/// <summary>
/// "Something went wrong", big enough to be seen, with a button that copies it for a report.
/// </summary>
/// <remarks>
/// ⚠ THE STATUS LINE IS NOT ENOUGH. A launch that failed left one grey line at the bottom of the
/// window, which nobody sees: the report that came back was "it stops working".
/// </remarks>
internal sealed class ProblemDialog : Window
{
    public ProblemDialog(string title, string text)
    {
        Title = title;
        Width = 600;
        SizeToContent = SizeToContent.Height;
        MaxHeight = 560;
        Background = Brush.Parse("#14161A");
        FontFamily = new FontFamily("Segoe UI");
        RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        CanResize = false;

        var root = new StackPanel { Margin = new Thickness(22) };
        root.Children.Add(new TextBlock
        {
            Text = title,
            Foreground = Brushes.White,
            FontSize = 18,
            FontWeight = FontWeight.Bold,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10),
        });
        root.Children.Add(new ScrollViewer
        {
            MaxHeight = 380,
            Content = new SelectableTextBlock
            {
                Text = text,
                Foreground = Brush.Parse("#E0FFFFFF"),
                FontSize = 13.5,
                TextWrapping = TextWrapping.Wrap,
            },
        });

        var copy = Make("Copy", "#12FFFFFF");
        copy.Click += async (_, _) =>
        {
            try
            {
                if (Clipboard is { } c) { await c.SetTextAsync(title + "\n\n" + text); copy.Content = "Copied"; }
            }
            catch { }
        };
        var ok = Make("OK", "#276B0D");
        ok.Click += (_, _) => Close();
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 18, 0, 0),
        };
        row.Children.Add(copy);
        row.Children.Add(ok);
        root.Children.Add(row);
        Content = root;
    }

    static Button Make(string text, string back) => new()
    {
        Content = text,
        Background = Brush.Parse(back),
        Foreground = Brushes.White,
        BorderBrush = Brush.Parse("#21FFFFFF"),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(5),
        Padding = new Thickness(16, 6),
        Margin = new Thickness(8, 0, 0, 0),
        MinWidth = 86,
        HorizontalContentAlignment = HorizontalAlignment.Center,
    };
}
