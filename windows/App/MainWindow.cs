using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HBit.AboutKit;

namespace SonoffDashboard;

sealed class MainWindow : Window
{
    public static readonly (string Key, string Label, string Text)[] Layouts =
    [
        ("side", "Side by side", "Full panels next to each other."), ("stacked", "Stacked", "Full panels, one under the other, full width."),
        ("tabs", "One at a time", "Pick a device from the tabs."), ("compact", "Compact", "Small summary cards, good for many devices."),
    ];

    public readonly Engine Engine;
    public readonly HashSet<string> Busy = [];
    public bool Quitting;
    /// What the open Settings window is trying out; null when it is closed.
    public Settings? Draft;
    Settings Shown => Draft ?? Engine.Store.Settings;

    readonly TextBlock heading = Ui.Label("", "Fstitle", bold: true), found = Ui.Small(), toastText = Ui.Label("");
    readonly ComboBox layout = new() { VerticalAlignment = VerticalAlignment.Center };
    readonly Button scan;
    readonly WrapPanel tabs = new() { HorizontalAlignment = HorizontalAlignment.Center };
    readonly ContentControl view = new() { Focusable = false };
    readonly StackPanel account = Ui.Row(12);
    readonly Expander discovery;
    readonly Border toast;
    readonly DispatcherTimer tick = new() { Interval = TimeSpan.FromSeconds(1) }, toastEnd = new();
    List<DeviceView> views = [];
    string shape = "", selected = "";
    double dailyDrawn;
    CancellationTokenSource? signingIn;

    public MainWindow(Engine engine)
    {
        Engine = engine;
        Width = 1180; Height = 860; MinWidth = 420; MinHeight = 400;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Icon = BitmapFrame.Create(new Uri("pack://application:,,,/SonoffDashboard.ico"));
        this.Use(BackgroundProperty, "Bg").Use(ForegroundProperty, "Text").Use(FontSizeProperty, "Fsbase");

        foreach (var l in Layouts) layout.Items.Add(new ComboBoxItem { Content = l.Label, Tag = l.Key });
        layout.Name("Layout").ToolTip = "Layout";
        layout.SelectionChanged += (_, _) =>
        {
            if ((layout.SelectedItem as ComboBoxItem)?.Tag is not string key || key == Shown.Layout) return;
            Shown.Layout = key;
            if (Draft == null) Engine.Store.SaveSettings();
            Render();
        };
        scan = Ui.Button("Scan network", () => { discovery!.IsExpanded = true; _ = Engine.ScanNow(); Render(); });
        var buttons = Ui.Row(8, layout, scan, Ui.Button("Settings", () => OpenSettings()), Ui.Button("About", About));
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        heading.HorizontalAlignment = HorizontalAlignment.Center; heading.TextWrapping = TextWrapping.NoWrap; heading.TextTrimming = TextTrimming.CharacterEllipsis;

        // The heading is centred between two equal sides; in a narrow window it gets a row of its own.
        var head = new Grid { Margin = new Thickness(20, 12, 20, 12), ColumnDefinitions = { new() { Width = new GridLength(1, GridUnitType.Star) }, new() { Width = GridLength.Auto }, new() { Width = new GridLength(1, GridUnitType.Star) } }, RowDefinitions = { new() { Height = GridLength.Auto }, new() { Height = GridLength.Auto } }, Children = { heading, buttons } };
        void Arrange()
        {
            bool wide = ActualWidth > 1080;
            Grid.SetColumn(heading, wide ? 1 : 0); Grid.SetColumnSpan(heading, wide ? 1 : 3);
            Grid.SetColumn(buttons, wide ? 2 : 0); Grid.SetColumnSpan(buttons, wide ? 1 : 3); Grid.SetRow(buttons, wide ? 0 : 1);
            buttons.HorizontalAlignment = wide ? HorizontalAlignment.Right : HorizontalAlignment.Center;
            buttons.Margin = new Thickness(0, wide ? 0 : 10, 0, 0);
            heading.MaxWidth = Math.Max(200, ActualWidth - (wide ? 860 : 60));
        }
        SizeChanged += (_, _) => Arrange();
        var bar = new Border { Child = head, BorderThickness = new Thickness(0, 0, 0, 1) }.Use(Border.BackgroundProperty, "Panel").Use(Border.BorderBrushProperty, "Line");

        discovery = new Expander { Header = "Discovery and devices", Content = Discovery(), HorizontalAlignment = HorizontalAlignment.Stretch }.Use(FontSizeProperty, "Fsbase");
        var body = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false, Content = Ui.Column(0, tabs, view, discovery.Margin(0, 20)).Margin(20, 18, 20, 36) };
        toast = new Border { Child = toastText, Padding = new Thickness(16, 10, 16, 10), CornerRadius = new CornerRadius(10), MaxWidth = 560, Margin = new Thickness(16, 0, 16, 24), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, Visibility = Visibility.Collapsed };
        AutomationProperties.SetLiveSetting(toastText, AutomationLiveSetting.Assertive);
        toastEnd.Tick += (_, _) => { toastEnd.Stop(); toast.Visibility = Visibility.Collapsed; };
        Grid.SetRow(body, 1); Grid.SetRow(toast, 1);
        Content = new Grid { RowDefinitions = { new() { Height = GridLength.Auto }, new() }, Children = { bar, body, toast } };

        tick.Tick += (_, _) => { Theme.Apply(Shown); if (IsVisible && WindowState != WindowState.Minimized) Render(); Ticked?.Invoke(); };
        tick.Start();
        IsVisibleChanged += (_, _) => { if (IsVisible) Render(); };
        Theme.Apply(Shown);
        Render();
    }

    /// Every second, also while the window is closed.
    public event Action? Ticked;

    // ---------------- the page ----------------

    public void Render()
    {
        var s = Shown;
        Theme.Apply(s);
        Title = s.Title; heading.Text = "⚡ " + s.Title;
        if ((layout.SelectedItem as ComboBoxItem)?.Tag as string != s.Layout) layout.SelectedIndex = Array.FindIndex(Layouts, l => l.Key == s.Layout);
        var all = Engine.Registry.Devices;
        var list = all.Where(d => s.Shows(d.Id, "visible")).ToList();
        bool oneAtATime = s.Layout == "tabs" && list.Count > 1;
        if (list.Count > 0 && list.All(d => d.Id != selected)) selected = list[0].Id;

        string now = $"{s.Layout}|{s["columns"]}|{(oneAtATime ? selected : "")}|{all.Count}|{string.Join('|', list.Select(d => DeviceView.Shape(d, s)))}";
        bool build = now != shape;
        if (build) { shape = now; Build(s, list, oneAtATime, all.Count > 0); }
        else foreach (var v in views) v.Refresh();
        if (oneAtATime) foreach (var (tab, d) in tabs.Children.Cast<RadioButton>().Zip(list)) tab.Content = d.Power is { } p ? $"{d.Name}   {p:F0} W" : d.Name;
        if (Clock.Now() - dailyDrawn > 60) { dailyDrawn = Clock.Now(); if (!build) foreach (var v in views) v.RefreshDaily(); }
        RenderDiscovery();
    }

    void Build(Settings s, List<Device> list, bool oneAtATime, bool any)
    {
        tabs.Children.Clear();
        if (oneAtATime)
            foreach (var d in list)
            {
                var t = new RadioButton { IsChecked = d.Id == selected, Margin = new Thickness(6, 0, 10, 14) };
                t.Checked += (_, _) => { selected = d.Id; Render(); };
                tabs.Children.Add(t);
            }
        if (list.Count == 0) { views = []; view.Content = Empty(any); return; }
        if (s.Layout == "compact")
        {
            views = [.. list.Select(d => new DeviceView(this, d, s, true, true))];
            view.Content = Grid(260, 14, s["columns"], false, true);
        }
        else if (oneAtATime || list.Count == 1)
        {
            views = [new DeviceView(this, list.First(d => d.Id == selected), s, false, true)];
            view.Content = views[0].Root;
        }
        else
        {
            views = [.. list.Select(d => new DeviceView(this, d, s, false, true))];
            view.Content = Grid(520, 20, s.Layout == "stacked" ? 1 : s["columns"], true, false);
        }
        FitGrid Grid(double min, double gap, int columns, bool stretch, bool sameHeight)
        {
            var g = new FitGrid { MinColumn = min, Gap = gap, Columns = columns, Stretch = stretch, SameHeight = sameHeight };
            foreach (var v in views) g.Children.Add(v.Root);
            return g;
        }
    }

    Border Empty(bool hidden)
    {
        var p = Ui.Column(8, Ui.Label(hidden ? "All devices are hidden" : "No devices yet", "Fsdevice", bold: true).Centre(),
            Ui.Label(hidden ? "Turn them back on in Settings, under Devices." : "Looking for Sonoff devices with eWeLink or Tasmota firmware on your network. Make sure the device has power and is on the same Wi-Fi, or add it by its IP address under “Discovery and devices”.", colour: "Muted").Centre(),
            hidden ? null : Ui.Button("Try it with a simulated device", () => { Engine.Store.Settings.Demo = true; Engine.ReplaceSettings(Engine.Store.Settings); Render(); }).Centre().Margin(0, 10));
        foreach (var t in p.Children.OfType<TextBlock>()) { t.TextAlignment = TextAlignment.Center; t.MaxWidth = 560; }
        return Ui.Card(p, 40);
    }

    // ---------------- discovery ----------------

    StackPanel Discovery()
    {
        (TextBox Box, StackPanel Field) Field(string label, double width) { var b = new TextBox { Width = width }.Name(label); return (b, Ui.Column(4, Ui.Small(label), b).Margin(0, 0, 10, 10)); }
        var id = Field("eWeLink Device ID (empty for Tasmota)", 260); var name = Field("Name (optional)", 180); var ip = Field("IP address", 160); var key = Field("Device key (optional)", 200);
        var add = Ui.Button("Add device", () => { }, true).Margin(0, 0, 0, 10);
        add.VerticalAlignment = VerticalAlignment.Bottom;
        async void Add()
        {
            if (!add.IsEnabled) return;
            add.IsEnabled = false;
            try
            {
                var d = await Engine.Add(id.Box.Text, name.Box.Text, ip.Box.Text, key.Box.Text);
                foreach (var b in new[] { id.Box, name.Box, ip.Box, key.Box }) b.Text = "";
                selected = d.Id;
                Say($"{d.Name} was added");
                Render();
            }
            catch (UserError e) { Say(e.Message, true); }
            finally { add.IsEnabled = true; }
        }
        add.Click += (_, _) => Add();
        foreach (var b in new[] { id.Box, name.Box, ip.Box, key.Box }) b.KeyDown += (_, e) => { if (e.Key == Key.Enter) Add(); };
        return Ui.Column(12, found, account,
            Ui.Small("Devices are added by themselves when they are found on your network or in your eWeLink account. To add one by hand: for Tasmota enter only its IP address; for stock eWeLink firmware enter its Device ID (eWeLink app → device → settings)."),
            new WrapPanel { Children = { id.Field, name.Field, ip.Field, key.Field, add } });
    }

    string accountState = "";

    void RenderDiscovery()
    {
        var (lan, cloud) = (Engine.Lan, Engine.Cloud);
        scan.Content = lan.Scanning ? "Scanning…" : "Scan network";
        var lines = new List<string>
        {
            $"This computer: {(Engine.LocalAddress == "" ? "…" : Engine.LocalAddress)}   ·   Announcements heard: {lan.Heard}   ·   Network scan: {(lan.Scanning ? "busy…" : lan.LastScan == null ? "not yet" : DeviceView.Ago(lan.LastScan))}",
        };
        lines.AddRange(Engine.Registry.Candidates.Values);
        found.Text = string.Join("\n", lines);
        string now = $"{cloud.Status}|{cloud.SignedIn}|{signingIn != null}";
        if (now == accountState) return;
        accountState = now;
        account.Children.Clear();
        account.Children.Add(Ui.Small("eWeLink account: " + (signingIn != null ? "finish signing in in your browser…" : cloud.Status)));
        account.Children.Add((signingIn != null ? Ui.Link("Cancel", () => signingIn?.Cancel()) : cloud.SignedIn ? Ui.Link("Disconnect", () => { cloud.SignOut(); Render(); }) : Ui.Link("Connect", ConnectAccount)).Margin(12));
    }

    // ---------------- actions ----------------

    public async Task Turn(Device d, bool on)
    {
        if (Busy.Contains(d.Id) || (!on && !Ui.Ask(this, $"Turn off {d.Name}?", "Whatever is plugged into it will lose power.", "Turn off"))) return;
        Busy.Add(d.Id); Render();
        try { string how = await Engine.Switch(d, on); Say($"{d.Name} was turned {(on ? "on" : "off")} ({how})"); }
        catch (UserError e) { Say(e.Message, true); }
        finally { Busy.Remove(d.Id); Render(); }
    }

    public void ToggleLock(Device d) { Engine.Lock(d, !d.Locked); Render(); }

    public async void ConnectAccount()
    {
        if (!Engine.Cloud.Enabled) { OpenSettings("connections"); return; }
        if (signingIn != null) return;
        using var stop = signingIn = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        try
        {
            using var listener = new SignInListener(Engine.Store.Secrets.RedirectUrl);
            Shell.Open(Engine.Cloud.SignInPage());
            Say("Sign in to eWeLink in your browser");
            Render();
            await listener.Wait(q => Engine.Cloud.FinishSignIn(q.GetValueOrDefault("code", ""), q.GetValueOrDefault("region"), q.GetValueOrDefault("state")), stop.Token);
            Engine.Cloud.SyncNow = true;
            Say("Your eWeLink account is connected");
            Open();
        }
        catch (OperationCanceledException) { Say("The eWeLink sign-in was stopped"); }
        catch (UserError e) { Say(e.Message, true); }
        catch (Exception e) when (e is System.Net.Http.HttpRequestException or FormatException) { Say("eWeLink can't be reached. Try again.", true); }
        finally { signingIn = null; Render(); }
    }

    void OpenSettings(string pane = "general") { new SettingsWindow(this, pane).ShowDialog(); Draft = null; Render(); }

    void About() => AboutWindow.Show(this, System.Reflection.Assembly.GetExecutingAssembly().GetName().Version!.ToString(3), Theme.ForAbout());

    public void Say(string text, bool bad = false)
    {
        toastText.Text = text;
        toast.Use(Border.BackgroundProperty, bad ? "Bad" : "Text");
        if (bad) toastText.Foreground = Brushes.White; else toastText.Use(TextBlock.ForegroundProperty, "Bg");
        toast.Visibility = Visibility.Visible;
        toastEnd.Stop(); toastEnd.Interval = TimeSpan.FromSeconds(bad ? 8 : 4); toastEnd.Start();
    }

    // ---------------- window ----------------

    public void Open()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Shell.SetForegroundWindow(new System.Windows.Interop.WindowInteropHelper(this).Handle);
    }

    /// Raised when closing only puts the window away.
    public event Action? PutAway;

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (Quitting) return;
        if (Engine.Store.Settings.KeepRunning) { e.Cancel = true; Hide(); PutAway?.Invoke(); }
        else Application.Current.Shutdown();
    }
}
