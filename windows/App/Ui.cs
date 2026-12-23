using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace SonoffDashboard;

/// Small builders for what the windows are made of. Colours and sizes are resource names (Theme.cs).
static class Ui
{
    public static T Use<T>(this T e, DependencyProperty p, string resource) where T : FrameworkElement { e.SetResourceReference(p, resource); return e; }
    public static T Margin<T>(this T e, double l, double t = 0, double r = 0, double b = 0) where T : FrameworkElement { e.Margin = new Thickness(l, t, r, b); return e; }
    public static T Name<T>(this T e, string name) where T : FrameworkElement { AutomationProperties.SetName(e, name); return e; }
    public static T Centre<T>(this T e) where T : FrameworkElement { e.HorizontalAlignment = HorizontalAlignment.Center; return e; }

    public static TextBlock Label(string text, string size = "Fsbase", string colour = "Text", bool bold = false)
    {
        var t = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal };
        return t.Use(TextBlock.FontSizeProperty, size).Use(TextBlock.ForegroundProperty, colour);
    }
    public static TextBlock Small(string text = "") => Label(text, "Fssmall", "Muted");

    public static Button Button(string text, Action click, bool accent = false)
    {
        var b = new Button { Content = text, VerticalAlignment = VerticalAlignment.Center };
        b.Use(Control.FontSizeProperty, "Fsbase");
        if (accent) b.SetResourceReference(FrameworkElement.StyleProperty, "AccentButtonStyle");
        b.Click += (_, _) => click();
        return b;
    }

    public static TextBlock Link(string text, Action click)
    {
        var h = new Hyperlink(new Run(text));
        h.SetResourceReference(TextElement.ForegroundProperty, "Accent");
        h.Click += (_, _) => click();
        return new TextBlock(h) { VerticalAlignment = VerticalAlignment.Center }.Use(TextBlock.FontSizeProperty, "Fssmall");
    }

    public static CheckBox Check(string text, bool on, Action<bool> changed)
    {
        var c = new CheckBox { Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap }, IsChecked = on };
        c.Name(text).Checked += (_, _) => changed(true);
        c.Unchecked += (_, _) => changed(false);   // not Click: a screen reader doesn't raise it
        return c;
    }

    public static StackPanel Stack(Orientation o, double gap, params UIElement?[] items)
    {
        var p = new StackPanel { Orientation = o };
        foreach (var i in items.OfType<FrameworkElement>())
        {
            var m = i.Margin;
            if (p.Children.Count > 0) i.Margin = o == Orientation.Horizontal ? new(m.Left + gap, m.Top, m.Right, m.Bottom) : new(m.Left, m.Top + gap, m.Right, m.Bottom);
            p.Children.Add(i);
        }
        return p;
    }
    public static StackPanel Row(double gap, params UIElement?[] items) => Stack(Orientation.Horizontal, gap, items);
    public static StackPanel Column(double gap, params UIElement?[] items) => Stack(Orientation.Vertical, gap, items);

    public static Border Card(UIElement? child, double padding = 16) => new Border { Child = child, Padding = new Thickness(padding, padding - 2, padding, padding - 2), CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(1) }
        .Use(Border.BackgroundProperty, "Panel").Use(Border.BorderBrushProperty, "Line");

    /// A question with a named answer instead of Yes and No.
    public static bool Ask(Window owner, string title, string text, string yes)
    {
        var w = new Window { Owner = owner, Title = title, Width = 420, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false };
        w.Use(Control.BackgroundProperty, "Panel");
        var ok = Button(yes, () => w.DialogResult = true, true);
        var no = Button("Cancel", () => w.DialogResult = false);
        no.IsCancel = no.IsDefault = true;   // Enter must not cut the power
        w.Content = Column(20, Column(8, Label(title, "Fsdevice", bold: true), Label(text)), new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Children = { ok, no.Margin(8) } }).Margin(22, 18, 22, 20);
        w.Loaded += (_, _) => no.Focus();
        return w.ShowDialog() == true;
    }
}

/// Equal columns, as many as fit (or a fixed number); each row is as high as its highest item.
sealed class FitGrid : Panel
{
    public double MinColumn = 150, Gap = 12;
    public int Columns;
    public bool Stretch = true;   // few items share the whole width
    public bool SameHeight = true;

    (int Count, double Width) Split(double width)
    {
        int n = Columns > 0 && width > 760 ? Columns : Math.Max(1, (int)((width + Gap) / (MinColumn + Gap)));
        if (Stretch && Columns == 0) n = Math.Clamp(n, 1, Math.Max(1, InternalChildren.Count));
        return (n, Math.Max(0, (width - Gap * (n - 1)) / n));
    }

    protected override Size MeasureOverride(Size size)
    {
        double width = double.IsInfinity(size.Width) ? 800 : size.Width, y = 0;
        var (n, w) = Split(width);
        for (int i = 0; i < InternalChildren.Count; i += n)
        {
            double h = 0;
            for (int j = i; j < Math.Min(i + n, InternalChildren.Count); j++) { InternalChildren[j].Measure(new Size(w, double.PositiveInfinity)); h = Math.Max(h, InternalChildren[j].DesiredSize.Height); }
            y += h + (i > 0 ? Gap : 0);
        }
        return new Size(width, y);
    }

    protected override Size ArrangeOverride(Size size)
    {
        double y = 0;
        var (n, w) = Split(size.Width);
        for (int i = 0; i < InternalChildren.Count; i += n)
        {
            var row = InternalChildren.Cast<UIElement>().Skip(i).Take(n).ToList();
            double h = row.Max(c => c.DesiredSize.Height);
            for (int j = 0; j < row.Count; j++) row[j].Arrange(new Rect(j * (w + Gap), y, w, SameHeight ? h : row[j].DesiredSize.Height));
            y += h + Gap;
        }
        return size;
    }
}
