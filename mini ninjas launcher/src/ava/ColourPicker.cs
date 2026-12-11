using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace MiniNinjas.Ava;

/// <summary>Any colour, picked with the mouse: how strong and how light in the square, which colour in the strip under it.</summary>
internal sealed class ColourPicker : Control
{
    const double Strip = 18, Gap = 10, Dot = 7;

    double _hue, _strong = 1, _light = 1;
    int _on;                // what is being dragged: 1 the square, 2 the strip

    /// <summary>Another colour was picked; true once the mouse lets go of it.</summary>
    public event Action<Color, bool>? Picked;

    public Color Colour
    {
        get => new HsvColor(1, _hue, _strong, _light).ToRgb();
        set
        {
            if (value == Colour) return;
            var c = value.ToHsv();
            // (a grey has no colour and black has nothing: the strip and the square stay where they were)
            if (c.V > 0) { if (c.S > 0) _hue = c.H; _strong = c.S; }
            _light = c.V;
            InvalidateVisual();
        }
    }

    public ColourPicker() => Cursor = new Cursor(StandardCursorType.Cross);

    Rect Square => new(0, 0, Bounds.Width, Math.Max(1, Bounds.Height - Strip - Gap));
    Rect Colours => new(0, Bounds.Height - Strip, Bounds.Width, Strip);

    static LinearGradientBrush Fade(bool down, params Color[] colours)
    {
        var b = new LinearGradientBrush { StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = down ? new RelativePoint(0, 1, RelativeUnit.Relative) : new RelativePoint(1, 0, RelativeUnit.Relative) };
        for (int i = 0; i < colours.Length; i++) b.GradientStops.Add(new GradientStop(colours[i], i / (double)(colours.Length - 1)));
        return b;
    }

    static readonly IBrush White = Fade(false, Color.FromArgb(255, 255, 255, 255), Color.FromArgb(0, 255, 255, 255)), Dark = Fade(true, Color.FromArgb(0, 0, 0, 0), Color.FromArgb(255, 0, 0, 0)),
        Rainbow = Fade(false, [.. Enumerable.Range(0, 7).Select(i => new HsvColor(1, i * 60 % 360, 1, 1).ToRgb())]);
    static readonly IPen Edge = new Pen(Brush.Parse("#33FFFFFF")), Ring = new Pen(Brushes.White, 2), Shade = new Pen(Brush.Parse("#90000000"), 4);

    public override void Render(DrawingContext g)
    {
        var s = Square; var c = Colours;
        g.DrawRectangle(new SolidColorBrush(new HsvColor(1, _hue, 1, 1).ToRgb()), null, s, 6, 6);
        g.DrawRectangle(White, null, s, 6, 6);
        g.DrawRectangle(Dark, Edge, s, 6, 6);
        g.DrawRectangle(Rainbow, Edge, c, 6, 6);
        void At(double x, double y, Color fill)
        {
            var p = new Point(x, y);
            g.DrawEllipse(null, Shade, p, Dot, Dot);
            g.DrawEllipse(new SolidColorBrush(fill), Ring, p, Dot, Dot);
        }
        At(s.X + _strong * s.Width, s.Y + (1 - _light) * s.Height, Colour);
        At(c.X + _hue / 360 * c.Width, c.Center.Y, new HsvColor(1, _hue, 1, 1).ToRgb());
    }

    void Take(Point p, bool done)
    {
        var s = Square;
        if (_on == 1) (_strong, _light) = (Math.Clamp(p.X / s.Width, 0, 1), 1 - Math.Clamp(p.Y / s.Height, 0, 1));
        else _hue = Math.Clamp(p.X / s.Width, 0, 0.9999) * 360;
        InvalidateVisual();
        Picked?.Invoke(Colour, done);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var p = e.GetPosition(this);
        _on = p.Y < Square.Bottom + Gap / 2 ? 1 : 2;
        e.Pointer.Capture(this);
        e.Handled = true;
        Take(p, false);
    }

    protected override void OnPointerMoved(PointerEventArgs e) { if (_on != 0) Take(e.GetPosition(this), false); }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (_on == 0) return;
        Take(e.GetPosition(this), true);
        _on = 0;
        e.Pointer.Capture(null);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        if (_on == 0) return;
        _on = 0;
        Picked?.Invoke(Colour, true);
    }
}
