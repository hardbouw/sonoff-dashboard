using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace SonoffDashboard;

abstract class Chart : FrameworkElement
{
    protected const double Top = 12, Bottom = 24;
    readonly ToolTip tip = new() { Placement = System.Windows.Controls.Primitives.PlacementMode.Relative };

    protected Chart(double height)
    {
        Height = height; ClipToBounds = true; tip.PlacementTarget = this;
        MouseLeave += (_, _) => tip.IsOpen = false;
        Unloaded += (_, _) => tip.IsOpen = false;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var p = e.GetPosition(this);
        var text = At(p.X);
        tip.Content = text; tip.HorizontalOffset = p.X + 14; tip.VerticalOffset = p.Y + 18; tip.IsOpen = text != null;
    }
    protected abstract string? At(double x);

    protected FormattedText Write(string s, Brush b) => new(s, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 11, b, VisualTreeHelper.GetDpi(this).PixelsPerDip);
    protected void Text(DrawingContext g, string s, double x, double y, double align)
    {
        var t = Write(s, Theme.Brush("Muted"));
        g.DrawText(t, new Point(x - t.Width * align, y - t.Height / 2));
    }
    protected static void Line(DrawingContext g, double x1, double x2, double y)
    {
        y = Math.Floor(y) + .5;
        g.DrawLine(new Pen(Theme.Brush("Line"), 1), new Point(x1, y), new Point(x2, y));
    }
}

/// Power (left scale) and current (right scale) over the last 15 minutes.
sealed class LiveChart(Device device) : Chart(260)
{
    const double Side = 50;
    double X(double t, double now) => Side + (t - now + Device.HistorySeconds) / Device.HistorySeconds * (ActualWidth - 2 * Side);

    protected override void OnRender(DrawingContext g)
    {
        double w = ActualWidth, h = ActualHeight, now = Clock.Now();
        g.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));
        if (w < 2 * Side + 20) return;
        var points = device.History.Where(r => r.T >= now - Device.HistorySeconds).ToList();
        double maxP = Math.Max(10, points.Max(r => r.Power) ?? 0) * 1.1, maxI = Math.Max(0.1, points.Max(r => r.Current) ?? 0) * 1.1;
        for (int k = 0; k <= 4; k++)
        {
            double y = Top + k * (h - Top - Bottom) / 4;
            Line(g, Side, w - Side, y);
            Text(g, (maxP * (1 - k / 4.0)).ToString("F0"), Side - 7, y, 1);
            Text(g, (maxI * (1 - k / 4.0)).ToString(maxI < 2 ? "F2" : "F1"), w - Side + 7, y, 0);
        }
        for (int m = 15; m >= 0; m -= 5) Text(g, m > 0 ? $"−{m} min" : "now", X(now - m * 60, now), h - 9, .5);
        if (points.Count < 2) { Text(g, "waiting for readings…", w / 2, h / 2, .5); return; }
        void Curve(Func<Reading, double?> value, double max, string colour)
        {
            var s = new StreamGeometry();
            using (var c = s.Open())
            {
                bool started = false;
                foreach (var r in points)
                {
                    if (value(r) is not { } v) continue;
                    var p = new Point(X(r.T, now), h - Bottom - v / max * (h - Top - Bottom));
                    if (started) c.LineTo(p, true, true); else { c.BeginFigure(p, false, false); started = true; }
                }
            }
            s.Freeze();
            g.DrawGeometry(null, new Pen(Theme.Brush(colour), 2) { LineJoin = PenLineJoin.Round }, s);
        }
        Curve(r => r.Power, maxP, "Power");
        Curve(r => r.Current, maxI, "Current");
    }

    protected override string? At(double x)
    {
        double now = Clock.Now(), t = (x - Side) / Math.Max(1, ActualWidth - 2 * Side) * Device.HistorySeconds + now - Device.HistorySeconds;
        if (t < now - Device.HistorySeconds || t > now || device.History.Count == 0) return null;
        var r = device.History.MinBy(r => Math.Abs(r.T - t));
        return Math.Abs(r.T - t) > 30 ? null : $"{Clock.Local(r.T):T}\n{r.Power:F1} W · {r.Current:F2} A · {r.Voltage:F1} V";
    }
}

/// kWh for each of the last 30 days.
sealed class DailyChart : Chart
{
    const double Left = 46, Right = 10;
    List<EnergyLog.Row> rows = [];
    public DailyChart() : base(200) { }
    public List<EnergyLog.Row> Rows { set { rows = value; InvalidateVisual(); } }
    double Slot => (ActualWidth - Left - Right) / Math.Max(1, rows.Count);

    protected override void OnRender(DrawingContext g)
    {
        double w = ActualWidth, h = ActualHeight;
        g.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));
        if (w < 120 || rows.Count == 0) return;
        double max = Math.Max(0.1, rows.Max(r => r.Kwh) ?? 0) * 1.15, bar = Math.Max(2, Slot * .7);
        double Y(double v) => h - Bottom - v / max * (h - Top - Bottom);
        for (int k = 0; k <= 4; k++) { double v = max * k / 4; Line(g, Left, w - Right, Y(v)); Text(g, v.ToString(max < 2 ? "F2" : "F1"), Left - 7, Y(v), 1); }
        for (int i = 0; i < rows.Count; i++)
        {
            double x = Left + i * Slot + (Slot - bar) / 2;
            if (i % 5 == (rows.Count - 1) % 5) Text(g, i == rows.Count - 1 ? "today" : rows[i].Date.Day.ToString(), x + bar / 2, h - 9, .5);
            if (rows[i].Kwh is not { } kwh) continue;
            g.PushOpacity(rows[i].Hours >= 23 ? 1 : .4);
            g.DrawRectangle(Theme.Brush("Bars"), null, new Rect(x, Y(kwh), bar, h - Bottom - Y(kwh)));
            g.Pop();
        }
        if (rows.All(r => r.Kwh == null)) Text(g, "the history starts recording now…", w / 2, h / 2, .5);
    }

    protected override string? At(double x)
    {
        int i = (int)Math.Floor((x - Left) / Slot);
        if (i < 0 || i >= rows.Count) return null;
        var r = rows[i];
        return $"{r.Date:D}\n" + (r.Kwh is not { } k ? "nothing recorded" : r.FromApp ? $"{k:F3} kWh (from the eWeLink app)" : $"{k:F3} kWh ({r.Hours:F1} of 24 hours recorded)");
    }
}
