using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace PlainCare.UI;

/// <param name="JoinsPrevious">False where the line must break: a restart, or no readings for a while.</param>
/// <param name="Tip">Text of the box under the mouse.</param>
public sealed record ChartPoint(DateTime Time, double Value, bool JoinsPrevious, string Tip);

/// <summary>One value over time: a line, an optional limit, and a crosshair with the values under the mouse.</summary>
public sealed class HistoryChart : FrameworkElement
{
    private const double Left = 52, Right = 12, Top = 14, Bottom = 24;

    private IReadOnlyList<ChartPoint> _samples = Array.Empty<ChartPoint>();
    private DateTime _to = DateTime.Now;
    private TimeSpan _span = TimeSpan.FromHours(24);
    private double? _limit;
    private string _limitLabel = "";
    private double? _mouseX;

    public void Show(IEnumerable<ChartPoint> samples, DateTime to, TimeSpan span, double? limit = null, string limitLabel = "")
    {
        _limit = limit;
        _limitLabel = limitLabel;
        _to = to;
        _span = span;
        _samples = samples.Where(s => s.Time >= to - span && s.Time <= to).ToList();
        InvalidateVisual();
    }

    protected override void OnMouseMove(MouseEventArgs e) { _mouseX = e.GetPosition(this).X; InvalidateVisual(); }
    protected override void OnMouseLeave(MouseEventArgs e) { _mouseX = null; InvalidateVisual(); }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth - Left - Right, h = ActualHeight - Top - Bottom;
        if (w < 50 || h < 30) return;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize)); // the whole area takes the mouse

        Brush text = Res("TextBrush"), muted = Res("MutedBrush"), line = Res("LineBrush"), accent = Res("AccentBrush"), crit = Res("CritBrush");
        double top = Math.Max(_samples.Count == 0 ? 1 : _samples.Max(s => s.Value), _limit ?? 1) * 1.1;
        double step = NiceStep(top / 5), max = Math.Ceiling(top / step) * step;
        var from = _to - _span;
        double X(DateTime t) => Left + w * ((t - from) / _span);
        double Y(double v) => Top + h * (1 - v / max);

        // Grid and axes
        var grid = new Pen(line, 1);
        for (double v = 0; v <= max; v += step)
        {
            dc.DrawLine(grid, new Point(Left, Y(v)), new Point(Left + w, Y(v)));
            var t = Label(v.ToString("N0", ByteSize.Culture), muted);
            dc.DrawText(t, new Point(Left - 8 - t.Width, Y(v) - t.Height / 2));
        }
        bool days = _span > TimeSpan.FromDays(2);
        var tick = days ? _to.Date : _to.Date.AddHours(_to.Hour / 4 * 4);
        for (; tick >= from; tick = days ? tick.AddDays(-1) : tick.AddHours(-4))
        {
            var t = Label(tick.ToString(days ? "ddd dd/MM" : "HH:mm", ByteSize.Culture), muted);
            double x = X(tick) - t.Width / 2;
            if (x >= Left - 10 && x + t.Width <= ActualWidth) dc.DrawText(t, new Point(x, Top + h + 6));
        }

        // Limit
        if (_limit is { } limit)
        {
            double ly = Y(limit);
            dc.DrawLine(new Pen(crit, 1) { DashStyle = DashStyles.Dash }, new Point(Left, ly), new Point(Left + w, ly));
            dc.DrawText(Label(_limitLabel, text), new Point(Left + 6, ly - 17));
        }

        if (_samples.Count == 0)
        {
            var t = Label("Δεν υπάρχουν ακόμη μετρήσεις για αυτό το διάστημα.", muted);
            dc.DrawText(t, new Point(Left + (w - t.Width) / 2, Top + h / 2));
            return;
        }

        // Line, broken where the points say so
        var geo = new StreamGeometry();
        var singles = new List<Point>();
        using (var g = geo.Open())
        {
            for (int i = 0; i < _samples.Count; i++)
            {
                var p = new Point(X(_samples[i].Time), Y(_samples[i].Value));
                if (i > 0 && _samples[i].JoinsPrevious) g.LineTo(p, true, true);
                else
                {
                    g.BeginFigure(p, false, false);
                    if (i == _samples.Count - 1 || !_samples[i + 1].JoinsPrevious) singles.Add(p);
                }
            }
        }
        dc.DrawGeometry(null, new Pen(accent, 2) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, geo);
        foreach (var p in singles) dc.DrawEllipse(accent, null, p, 2, 2);
        var last = _samples[^1];
        dc.DrawEllipse(accent, new Pen(Brushes.White, 2), new Point(X(last.Time), Y(last.Value)), 5, 5);

        // Crosshair and values
        if (_mouseX is not { } mx) return;
        var hit = _samples.MinBy(s => Math.Abs(X(s.Time) - mx))!;
        var hp = new Point(X(hit.Time), Y(hit.Value));
        dc.DrawLine(new Pen(muted, 1), new Point(hp.X, Top), new Point(hp.X, Top + h));
        dc.DrawEllipse(accent, new Pen(Brushes.White, 2), hp, 5, 5);
        var tip = Label(hit.Time.ToString("dd/MM HH:mm", ByteSize.Culture) + "\n" + hit.Tip, text);
        double bw = tip.Width + 16, bh = tip.Height + 12;
        double bx = hp.X + 12 + bw > ActualWidth ? hp.X - 12 - bw : hp.X + 12;
        double by = Math.Clamp(hp.Y - bh / 2, 0, Top + h - bh);
        dc.DrawRoundedRectangle(Brushes.White, new Pen(line, 1), new Rect(bx, by, bw, bh), 6, 6);
        dc.DrawText(tip, new Point(bx + 8, by + 6));
    }

    /// <summary>1, 2 or 5 times a power of ten.</summary>
    private static double NiceStep(double raw)
    {
        double p = Math.Pow(10, Math.Floor(Math.Log10(raw)));
        return raw <= p ? p : raw <= 2 * p ? 2 * p : raw <= 5 * p ? 5 * p : 10 * p;
    }

    private Brush Res(string key) => (Brush)FindResource(key);

    private FormattedText Label(string s, Brush brush) =>
        new(s, ByteSize.Culture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 11.5, brush,
            VisualTreeHelper.GetDpi(this).PixelsPerDip);
}
