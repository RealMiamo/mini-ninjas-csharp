using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace MiniNinjas.Studio.Ava;

/// <summary>A sound drawn over its length, a lane for each channel, and where it is being played. A click or a drag goes there.</summary>
sealed class WaveView : Control
{
    /// <summary>The lowest and highest sample in each of many equal pieces, channel by channel.</summary>
    public sealed record Peaks(short[][] Low, short[][] High)
    {
        public static Peaks Of(short[] pcm, int channels)
        {
            int all = pcm.Length / channels, n = Math.Min(all, 4000);
            var low = new short[channels][]; var high = new short[channels][];
            for (int c = 0; c < channels; c++)
            {
                low[c] = new short[n]; high[c] = new short[n];
                for (int i = 0; i < n; i++)
                {
                    int from = (int)((long)i * all / n), to = Math.Max(from + 1, (int)((long)(i + 1) * all / n));
                    short lo = short.MaxValue, hi = short.MinValue;
                    for (int k = from; k < to; k++) { var s = pcm[k * channels + c]; if (s < lo) lo = s; if (s > hi) hi = s; }
                    low[c][i] = lo; high[c][i] = hi;
                }
            }
            return new(low, high);
        }
    }

    static readonly IBrush Ground = Brush.Parse("#15120D"), Rest = Brush.Parse("#6F6350"), Played = Brush.Parse("#D24B2C"), Middle = Brush.Parse("#2B2318");
    static readonly IPen Edge = new Pen(Brush.Parse("#392F22")), Head = new Pen(Brush.Parse("#F3A488"), 1.5);

    Peaks? _peaks;
    readonly List<Geometry> _lanes = [];
    Size _lanesFor;
    double _at;
    bool _dragging;

    /// <summary>Someone wants to be there (0 to 1), and whether they let go of it there or are still dragging.</summary>
    public event Action<double, bool>? Wanted;

    /// <summary>Where it is, 0 to 1.</summary>
    public double At { get => _at; set { value = Math.Clamp(value, 0, 1); if (Math.Abs(value - _at) < 1e-6) return; _at = value; InvalidateVisual(); } }

    public WaveView() { ClipToBounds = true; Cursor = new Cursor(StandardCursorType.Hand); }

    public void Show(Peaks? peaks) { _peaks = peaks; _lanes.Clear(); _at = 0; InvalidateVisual(); }

    public override void Render(DrawingContext g)
    {
        var all = new Rect(Bounds.Size);
        g.DrawRectangle(Ground, Edge, all.Deflate(0.5), 6, 6);
        if (_peaks is null || all.Width < 4 || all.Height < 4) return;
        if (_lanes.Count == 0 || _lanesFor != all.Size) Lanes(all);
        int n = _peaks.Low.Length;
        for (int c = 0; c < n; c++) { double y = Math.Round(all.Height * (c + 0.5) / n); g.FillRectangle(Middle, new Rect(1, y, all.Width - 2, 1)); }
        double x = all.Width * _at;
        using (g.PushClip(new Rect(x, 0, Math.Max(0, all.Width - x), all.Height))) foreach (var l in _lanes) g.DrawGeometry(Rest, null, l);
        using (g.PushClip(new Rect(0, 0, x, all.Height))) foreach (var l in _lanes) g.DrawGeometry(Played, null, l);
        double h = Math.Clamp(x, 1, all.Width - 1);
        g.DrawLine(Head, new Point(h, 2), new Point(h, all.Height - 2));
    }

    /// <summary>Each lane's shape: along the highest samples and back along the lowest, a pixel thick where it is silent.</summary>
    void Lanes(Rect all)
    {
        _lanes.Clear();
        _lanesFor = all.Size;
        int lanes = _peaks!.Low.Length;
        for (int c = 0; c < lanes; c++)
        {
            var (low, high) = (_peaks.Low[c], _peaks.High[c]);
            if (low.Length == 0) continue;
            double half = all.Height / lanes / 2, mid = half * (2 * c + 1), room = half - 3;
            int points = (int)Math.Min(all.Width, low.Length);
            (double Top, double Bottom) Y(int i)
            {
                int from = (int)((long)i * low.Length / points), to = Math.Max(from + 1, (int)((long)(i + 1) * low.Length / points));
                short lo = low[from], hi = high[from];
                for (int k = from + 1; k < to; k++) { if (low[k] < lo) lo = low[k]; if (high[k] > hi) hi = high[k]; }
                double top = mid - hi / 32768.0 * room, bottom = mid - lo / 32768.0 * room;
                return bottom - top < 1 ? ((top + bottom) / 2 - 0.5, (top + bottom) / 2 + 0.5) : (top, bottom);
            }
            double X(int i) => points == 1 ? i : all.Width * i / (points - 1);
            var g = new StreamGeometry();
            using (var s = g.Open())
            {
                s.BeginFigure(new Point(0, Y(0).Top), true);
                for (int i = 1; i < points; i++) s.LineTo(new Point(X(i), Y(i).Top));
                if (points == 1) s.LineTo(new Point(all.Width, Y(0).Top));
                if (points == 1) s.LineTo(new Point(all.Width, Y(0).Bottom));
                for (int i = points - 1; i >= 0; i--) s.LineTo(new Point(X(i), Y(i).Bottom));
                s.EndFigure(true);
            }
            _lanes.Add(g);
        }
    }

    void Want(PointerEventArgs e, bool done) { if (_peaks is not null && Bounds.Width > 0) Wanted?.Invoke(Math.Clamp(e.GetPosition(this).X / Bounds.Width, 0, 1), done); }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        _dragging = true;
        e.Pointer.Capture(this);
        e.Handled = true;
        Want(e, false);
    }

    protected override void OnPointerMoved(PointerEventArgs e) { base.OnPointerMoved(e); if (_dragging) Want(e, false); }
    protected override void OnPointerReleased(PointerReleasedEventArgs e) { base.OnPointerReleased(e); if (!_dragging) return; _dragging = false; e.Pointer.Capture(null); Want(e, true); }
    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e) { base.OnPointerCaptureLost(e); if (!_dragging) return; _dragging = false; Wanted?.Invoke(_at, true); }
}
