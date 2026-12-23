using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Shapes;

namespace SonoffDashboard;

/// Asks for the change instead of making it: it moves when the device has switched. OnToggle is also
/// what a screen reader or voice control uses, which never raises Click.
sealed class PowerSwitch(Func<Task> pressed) : ToggleButton
{
    protected override void OnToggle() => Dispatcher.BeginInvoke(pressed);
}

/// One device on the page, as a full panel or a compact card. It is built once; Refresh puts the new
/// values in. Shape says when it has to be built again.
sealed class DeviceView
{
    public static readonly (string Key, string Label)[] Features =
    [
        ("controls", "On/off switch and lock"), ("info", "Info line (ID, IP, last update)"), ("live", "Live power, current and voltage"),
        ("peak_power", "Peak power"), ("peak_current", "Peak current"), ("surge", "Surge current"), ("power_factor", "Power factor"),
        ("today", "Today (kWh)"), ("since_reset", "Since reset (kWh)"), ("apparent", "Apparent power"), ("reactive", "Reactive power (Tasmota)"),
        ("device_meter", "Device energy meter (Tasmota)"), ("chart_live", "15-minute chart"), ("chart_daily", "Daily energy chart"),
    ];

    public static string Shape(Device d, Settings s) =>
        $"{d.Id}:{string.Concat(Features.Select(f => s.Shows(d.Id, f.Key) ? '1' : '0'))}{d.Reactive != null}{d.MeterTotal != null}";

    public readonly FrameworkElement Root;
    readonly MainWindow page;
    readonly Device d;
    readonly List<Action> updates = [];
    DailyChart? daily;
    TextBlock? dailySummary;

    public DeviceView(MainWindow page, Device device, Settings s, bool compact, bool title)
    {
        (this.page, d) = (page, device);
        Root = compact ? Compact(s) : Panel(s, title);
        Refresh();
        RefreshDaily();
    }

    public void Refresh() { foreach (var u in updates) u(); }

    public void RefreshDaily()
    {
        if (daily == null) return;
        var rows = page.Engine.Energy.Days(d.Id, 30);
        daily.Rows = rows;
        var known = rows.Where(r => r.Kwh != null).ToList();
        var full = known.Where(r => r.Hours >= 23).ToList();
        dailySummary!.Text = known.Count == 0 ? "no history yet"
            : $"{known.Sum(r => r.Kwh):F2} kWh recorded over {known.Count} day{(known.Count > 1 ? "s" : "")}" + (full.Count > 0 ? $" · {full.Average(r => r.Kwh):F2} kWh a day on fully recorded days" : "");
    }

    // ---------------- values ----------------

    static string N(double? v, int digits) => v is { } x ? x.ToString("F" + digits) : "—";
    public static string Ago(double? t)
    {
        if (t is not { } then) return "never";
        double s = Math.Round(Clock.Now() - then);
        return s < 2 ? "just now" : s < 60 ? $"{s} s ago" : s < 3600 ? $"{Math.Round(s / 60)} min ago" : $"{Math.Round(s / 3600)} h ago";
    }
    static string At(double? t, string before = "at ") => t is { } x ? before + Clock.Local(x).ToString("T") : "";

    T Live<T>(T e, Action<T> update) { updates.Add(() => update(e)); return e; }
    TextBlock Text(TextBlock t, Func<string> value) => Live(t, x => { var v = value(); if (x.Text != v) x.Text = v; });

    // ---------------- parts ----------------

    Border Tile(string label, string unit, Func<string> value, Func<string>? sub = null, string? colour = null)
    {
        string size = colour == null ? "Fstile" : "Fshero";
        var number = new Run();
        var u = new Run(unit == "" ? "" : " " + unit) { FontWeight = FontWeights.Medium };
        u.SetResourceReference(TextElement.FontSizeProperty, size + "Unit");
        u.SetResourceReference(TextElement.ForegroundProperty, "Muted");
        var big = new TextBlock { FontWeight = FontWeights.SemiBold, Inlines = { number, u } }
            .Use(TextBlock.FontSizeProperty, size).Use(TextBlock.ForegroundProperty, colour ?? "Text");
        Typography.SetNumeralAlignment(big, FontNumeralAlignment.Tabular);
        var card = Ui.Card(Ui.Column(2, Ui.Small(label), new Viewbox { Child = big, StretchDirection = StretchDirection.DownOnly, HorizontalAlignment = HorizontalAlignment.Left }, sub == null ? null : Text(Ui.Small(), sub)));
        updates.Add(() => { var v = value(); if (number.Text != v) { number.Text = v; AutomationProperties.SetName(big, $"{label} {v} {unit}".Trim()); } });
        return card;
    }

    TextBlock Heading()
    {
        var dot = new Ellipse { Width = 9, Height = 9, Margin = new Thickness(0, 2, 8, 0) };
        updates.Add(() => dot.SetResourceReference(Shape_Fill, d.IsLive ? "Ok" : d.LastError != null ? "Warn" : "Muted"));
        var name = new Run();
        var t = Ui.Label("", "Fsdevice", bold: true).Centre();
        updates.Add(() => { name.Text = d.Name; t.Name(d.Name + (d.IsLive ? "" : ", not live")); });
        t.Inlines.Add(new InlineUIContainer(dot) { BaselineAlignment = BaselineAlignment.Center });
        t.Inlines.Add(name);
        t.TextAlignment = TextAlignment.Center;
        return t;
    }
    static readonly DependencyProperty Shape_Fill = System.Windows.Shapes.Shape.FillProperty;

    StackPanel Controls()
    {
        var toggle = new PowerSwitch(() => page.Turn(d, d.Switch != "on"));
        toggle.SetResourceReference(FrameworkElement.StyleProperty, "PowerSwitch");
        var state = Ui.Label("", bold: true); state.MinWidth = 30;
        var locker = Ui.Button("", () => page.ToggleLock(d));
        updates.Add(() =>
        {
            bool on = d.Switch == "on", known = d.Switch is "on" or "off", busy = page.Busy.Contains(d.Id);
            toggle.IsChecked = on;
            toggle.IsEnabled = known && !d.Locked && !busy;
            toggle.ToolTip = on ? "Turn off" : "Turn on";
            toggle.Name(d.Name + " power");
            state.Text = busy ? "…" : known ? on ? "On" : "Off" : "—";
            string text = d.Locked ? "🔒 Locked" : "🔓 Lock";
            if (!text.Equals(locker.Content)) locker.Content = text;
            locker.ToolTip = d.Locked ? "Unlock to allow switching" : "Lock it, so it can't be switched by accident";
            locker.Name((d.Locked ? "Unlock " : "Lock ") + d.Name);
        });
        return Ui.Row(10, toggle, state, locker).Centre().Margin(0, 6, 0, 2);
    }

    Border Banner()
    {
        var text = Text(Ui.Label(""), () => d.LastError ?? "");
        var connect = Ui.Button("Connect eWeLink account", page.ConnectAccount, true).Margin(0, 8);
        connect.HorizontalAlignment = HorizontalAlignment.Left;
        var b = new Border { CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1), Padding = new Thickness(14, 10, 14, 10), Margin = new Thickness(0, 6, 0, 4), Child = Ui.Column(0, text, connect) }
            .Use(Border.BackgroundProperty, "WarnFill").Use(Border.BorderBrushProperty, "Warn");
        updates.Add(() =>
        {
            b.Visibility = d.LastError == null ? Visibility.Collapsed : Visibility.Visible;
            connect.Visibility = d is { IsTasmota: false, Encrypted: true, DeviceKey: null } && !page.Engine.Cloud.SignedIn ? Visibility.Visible : Visibility.Collapsed;
        });
        return b;
    }

    TextBlock Info() => Text(Ui.Small().Centre().Margin(0, 4, 0, 8), () => string.Join("   ·   ", new[]
    {
        d.Source switch { "lan" => "Local network", "cloud" => "eWeLink cloud", "tasmota" => "Tasmota", "demo" => "Simulated", _ => "" }, "ID " + d.Id, d.Ip == null ? "" : "IP " + d.Ip,
        "Updated " + Ago(d.LastUpdate), !d.Encrypted ? "" : d.DeviceKey != null ? "device key ✓" : "device key missing",
    }.Where(x => x != "")));

    static TextBlock Section(string text) => Ui.Label(text, "Fssmall", "Muted", true);
    static FitGrid Tiles(double min, bool stretch, IEnumerable<UIElement?> tiles)
    {
        var g = new FitGrid { MinColumn = min, Stretch = stretch };
        foreach (var t in tiles.OfType<UIElement>()) g.Children.Add(t);
        return g;
    }

    // ---------------- the two forms ----------------

    FrameworkElement Panel(Settings s, bool title)
    {
        bool F(string k) => s.Shows(d.Id, k);
        var p = new StackPanel();
        if (title) p.Children.Add(Heading());
        if (F("controls")) p.Children.Add(Controls());
        p.Children.Add(Banner());
        if (F("info")) p.Children.Add(Info());
        if (F("live")) p.Children.Add(Tiles(150, true,
        [
            Tile("Live power", "W", () => N(d.Power, 1), () => d.Apparent is { } va ? $"{va:F0} VA apparent" : "", "Power"),
            Tile("Current", "A", () => N(d.Current, 2), () => "", "Current"),
            Tile("Voltage", "V", () => N(d.Voltage, 1), () => d.MinVoltage == null ? "" : $"min {d.MinVoltage:F1} · max {d.MaxVoltage:F1}", "Volt"),
        ]).Margin(0, 6));
        var stats = new UIElement?[]
        {
            F("peak_power") ? Tile("Peak power", "W", () => N(d.PeakPower, 1), () => At(d.PeakPowerT)) : null,
            F("peak_current") ? Tile("Peak current", "A", () => N(d.PeakCurrent, 2), () => At(d.PeakCurrentT)) : null,
            F("surge") ? Tile("Surge current", "A", () => d.Surge == null ? "—" : "+" + N(d.Surge, 2), () => d.SurgeT == null ? "biggest jump between readings" : At(d.SurgeT, "biggest jump, at ")) : null,
            F("power_factor") ? Tile("Power factor", "", () => N(d.PowerFactor, 2), () => "real ÷ apparent power") : null,
            F("today") ? Tile("Today", "kWh", () => N(page.Engine.Energy.Today(d.Id).Kwh, 3), () => page.Engine.Energy.Today(d.Id) is { Hours: > 0 } r ? $"{r.Hours:F1} h recorded today" : d.IsDemo ? "not recorded for the simulation" : "nothing recorded today yet") : null,
            F("since_reset") ? Tile("Since reset", "kWh", () => N(d.EnergyWh / 1000, 3), () => At(d.StatsSince, "since ")) : null,
            F("apparent") ? Tile("Apparent power", "VA", () => N(d.Apparent, 0), () => d.IsTasmota ? "reported by the device" : "voltage × current") : null,
            F("reactive") && d.Reactive != null ? Tile("Reactive power", "var", () => N(d.Reactive, 0), () => "reported by the device") : null,
        }.Where(x => x != null).ToList();
        if (stats.Count > 0)
        {
            bool resets = F("peak_power") || F("peak_current") || F("surge") || F("since_reset");
            p.Children.Add(Ui.Row(12, Text(Section(""), () => $"{At(d.StatsSince, "Since ")} ({d.Samples} reading{(d.Samples == 1 ? "" : "s")})"), resets ? Ui.Button("Reset peaks", () => { d.ResetStats(); Refresh(); }) : null).Centre().Margin(0, 18, 0, 8));
            p.Children.Add(Tiles(150, false, stats));
        }
        if (F("device_meter") && d.MeterTotal != null)
        {
            p.Children.Add(Section("Device energy meter").Centre().Margin(0, 18, 0, 8));
            p.Children.Add(Tiles(150, false,
                [Tile("Today", "kWh", () => N(d.MeterToday, 3)), Tile("Yesterday", "kWh", () => N(d.MeterYesterday, 3)), Tile("Total", "kWh", () => N(d.MeterTotal, 2), () => "kept on the device")]));
        }
        if (F("chart_live"))
        {
            var chart = Live(new LiveChart(d), c => c.InvalidateVisual()).Name("Power and current over the last 15 minutes");
            p.Children.Add(Ui.Card(Ui.Column(8, new WrapPanel { Children = { Ui.Label("Last 15 minutes", bold: true), Key("Power", "Power (W)"), Key("Current", "Current (A)") } }, chart)).Margin(0, 12));
        }
        if (F("chart_daily"))
        {
            daily = new DailyChart().Name("Energy used per day");
            dailySummary = Ui.Small().Margin(14);
            p.Children.Add(Ui.Card(Ui.Column(8, new WrapPanel { Children = { Ui.Label("Daily energy, last 30 days", bold: true), dailySummary } }, daily,
                d.IsDemo ? Ui.Small("The simulated device isn't recorded.") : Ui.Column(4, Ui.Small("Recorded while this app is running, plus any history you import from the eWeLink app. Faded bars are days that weren't recorded completely. Point at a bar for details."),
                    Ui.Link("Import the eWeLink app's CSV…", Import)))).Margin(0, 12));
        }
        return title ? new Border { Child = p, Padding = new Thickness(16), CornerRadius = new CornerRadius(18), BorderThickness = new Thickness(1) }
            .Use(Border.BackgroundProperty, "Device").Use(Border.BorderBrushProperty, "Line") : p;
    }

    static StackPanel Key(string colour, string text) => Ui.Row(6, new Rectangle { Width = 12, Height = 3, RadiusX = 1.5, RadiusY = 1.5, VerticalAlignment = VerticalAlignment.Center }.Use(Shape_Fill, colour), Ui.Small(text)).Margin(16);

    FrameworkElement Compact(Settings s)
    {
        bool F(string k) => s.Shows(d.Id, k);
        var p = new StackPanel();
        p.Children.Add(Heading());
        if (F("controls")) p.Children.Add(Controls());
        if (F("live"))
        {
            var power = new Run(); var unit = new Run(" W"); unit.SetResourceReference(TextElement.FontSizeProperty, "FsheroUnit"); unit.SetResourceReference(TextElement.ForegroundProperty, "Muted");
            var big = new TextBlock { Inlines = { power, unit }, FontWeight = FontWeights.SemiBold }.Use(TextBlock.FontSizeProperty, "Fshero").Use(TextBlock.ForegroundProperty, "Power").Centre();
            updates.Add(() => { power.Text = N(d.Power, 1); big.Name($"Live power {power.Text} W"); });
            p.Children.Add(big);
            p.Children.Add(Ui.Row(14, Text(Ui.Label("", colour: "Current", bold: true), () => N(d.Current, 2) + " A"), Text(Ui.Label("", colour: "Volt", bold: true), () => N(d.Voltage, 1) + " V"),
                F("power_factor") ? Text(Ui.Label(""), () => d.PowerFactor is { } f ? $"PF {f:F2}" : "") : null).Centre());
        }
        if (F("today")) p.Children.Add(Text(Ui.Small().Centre().Margin(0, 6), () => $"Today {N(page.Engine.Energy.Today(d.Id).Kwh, 3)} kWh"));
        if (F("peak_power")) p.Children.Add(Text(Ui.Small().Centre().Margin(0, 2), () => d.PeakPower == null ? "" : $"Peak {d.PeakPower:F0} W {At(d.PeakPowerT)}"));
        p.Children.Add(Live(Ui.Label("", "Fssmall", "Warn").Margin(0, 4), t => { t.Text = d.LastError ?? ""; t.TextAlignment = TextAlignment.Center; t.Visibility = d.LastError == null ? Visibility.Collapsed : Visibility.Visible; }));
        if (F("info")) p.Children.Add(Text(Ui.Small().Centre().Margin(0, 2), () => "Updated " + Ago(d.LastUpdate)));
        return Ui.Card(p);
    }

    void Import()
    {
        var pick = new Microsoft.Win32.OpenFileDialog { Title = $"eWeLink history for {d.Name}", Filter = "CSV files|*.csv|All files|*.*" };
        if (pick.ShowDialog(page) != true) return;
        try
        {
            if (new FileInfo(pick.FileName).Length > 5_000_000) throw new UserError("This file is too big to be the History CSV from the eWeLink app.");
            var r = page.Engine.Energy.Import(d.Id, File.ReadAllText(pick.FileName));
            page.Say(r.Days == 0 ? "This file only has days without use." : $"Imported {r.Days} days for {d.Name}: {r.First:d} to {r.Last:d}, {r.Kwh:F2} kWh");
            RefreshDaily();
        }
        catch (Exception e) when (e is UserError or IOException or UnauthorizedAccessException) { page.Say("Not imported. " + e.Message, true); }
    }
}
