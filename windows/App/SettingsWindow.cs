using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace SonoffDashboard;

/// Changes show in the main window while this is open; Cancel drops them.
sealed class SettingsWindow : Window
{
    static readonly (string Key, string Label)[] Fonts = [("font_base", "Body text"), ("font_title", "Page heading"), ("font_device", "Device names"), ("font_hero", "Big live numbers"), ("font_tile", "Tile numbers")];
    static readonly (string Key, string Label)[] Colours =
    [
        ("accent", "Accent (buttons, highlights)"), ("power", "Power"), ("current", "Current"), ("voltage", "Voltage"), ("on", "Switch “on”"), ("chart_bars", "Daily energy bars"),
        ("background", "Page background"), ("card", "Cards"), ("text", "Text"), ("muted", "Secondary text"),
    ];
    static readonly string[] Intervals = ["cloud_poll_interval", "tasmota_poll_interval", "name_sync_interval", "network_scan_interval"];

    readonly MainWindow page;
    readonly Settings draft;
    readonly TabControl tabs = new();
    readonly TextBlock error = Ui.Label("", colour: "Bad");
    readonly Dictionary<string, Action> build = [];
    readonly Dictionary<string, string> typed = [];   // numbers as they were typed
    bool autostart = StartWithWindows.IsOn;
    string appId, appSecret, redirect, tasmotaUser, tasmotaPassword;
    Secrets Saved => page.Engine.Store.Secrets;

    public SettingsWindow(MainWindow page, string pane)
    {
        this.page = page;
        page.Draft = draft = page.Engine.Store.Settings.Copy();
        (appId, appSecret, redirect, tasmotaUser, tasmotaPassword) = (Saved.AppId, Saved.AppSecret, Saved.RedirectUrl, Saved.TasmotaUser, Saved.TasmotaPassword);
        Owner = page; Title = "Settings"; Width = 760; Height = 720; MinWidth = 480; MinHeight = 420; ShowInTaskbar = false; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        this.Use(BackgroundProperty, "Panel").Use(ForegroundProperty, "Text").Use(FontSizeProperty, "Fsbase");

        Add("general", "General", General); Add("layout", "Layout", LayoutPane); Add("appearance", "Appearance", Appearance);
        Add("devices", "Devices", Devices); Add("connections", "Connections", Connections);
        tabs.SelectedItem = tabs.Items.Cast<TabItem>().First(t => (string)t.Tag == pane);

        var cancel = Ui.Button("Cancel", Close); cancel.IsCancel = true;
        var save = Ui.Button("Save", () => { if (Save()) Close(); }, true); save.IsDefault = true;
        var right = Ui.Row(8, cancel, save);
        DockPanel.SetDock(right, Dock.Right);
        var actions = new DockPanel { Children = { right, Ui.Button("Reset this tab", Reset) }, LastChildFill = false }.Margin(18, 10, 18, 16);
        error.Margin(18, 8, 18, 0); error.Visibility = Visibility.Collapsed;
        Grid.SetRow(error, 1); Grid.SetRow(actions, 2);
        Content = new Grid { RowDefinitions = { new(), new() { Height = GridLength.Auto }, new() { Height = GridLength.Auto } }, Children = { tabs.Margin(12, 12, 12), error, actions } };
        Theme.Changed += SwatchesChanged;
        Closed += (_, _) => Theme.Changed -= SwatchesChanged;
    }

    void Add(string key, string title, Func<UIElement> content)
    {
        var t = new TabItem { Header = title, Tag = key };
        build[key] = () => t.Content = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false, Content = new Border { Padding = new Thickness(10, 14, 16, 14), Child = content() } };
        build[key]();
        tabs.Items.Add(t);
    }

    void Preview() => page.Render();

    // ---------------- parts ----------------

    static TextBlock Group(string text) => Ui.Label(text, "Fssmall", "Muted", true).Margin(0, 10, 0, 0);
    static StackPanel Field(string label, UIElement control, string? hint = null) { ((FrameworkElement)control).Name(label); return Ui.Column(4, Ui.Label(label, bold: true), control, hint == null ? null : Ui.Small(hint)); }

    static TextBox Text(string value, Action<string> changed, double width = double.NaN, int max = 200)
    {
        var t = new TextBox { Text = value, MaxLength = max };
        if (!double.IsNaN(width)) { t.Width = width; t.HorizontalAlignment = HorizontalAlignment.Left; }
        t.TextChanged += (_, _) => changed(t.Text);
        return t;
    }

    static PasswordBox Secret(string value, Action<string> changed) { var p = new PasswordBox { Password = value }; p.PasswordChanged += (_, _) => changed(p.Password); return p; }

    static ComboBox Choice(string value, IEnumerable<(string Key, string Label)> items, Action<string> changed)
    {
        var c = new ComboBox { Width = 240, HorizontalAlignment = HorizontalAlignment.Left };
        foreach (var (k, l) in items) c.Items.Add(new ComboBoxItem { Content = l, Tag = k, IsSelected = k == value });
        c.SelectionChanged += (_, _) => { if (c.SelectedItem is ComboBoxItem { Tag: string k }) changed(k); };
        return c;
    }

    // ---------------- tabs ----------------

    UIElement General()
    {
        StackPanel Seconds(string key, string label, string hint)
        {
            var r = Settings.Numbers[key];
            var box = Text(typed.GetValueOrDefault(key) ?? draft[key].ToString(), t => typed[key] = t, 120, 6).Name(label);
            return Ui.Column(4, Ui.Label(label, bold: true), Ui.Row(8, box, Ui.Label("seconds")), Ui.Small($"{hint} Default {r.Default} ({r.Low} to {r.High})."));
        }
        return Ui.Column(14,
            Field("Heading", Text(draft.Title, t => { draft.Title = t; Preview(); }, max: 60), "Shown at the top of the window and in its title."),
            Group("When the dashboard is closed"),
            Ui.Column(2, Ui.Check("Keep running in the notification area", draft.KeepRunning, on => draft.KeepRunning = on), Ui.Small("Energy is only recorded while the app is running.")),
            Ui.Check("Start with Windows, without opening the window", autostart, on => autostart = on),
            Group("Refresh intervals"),
            Seconds("cloud_poll_interval", "eWeLink cloud readings", "Only used when a device isn't sending its readings over your network."),
            Seconds("tasmota_poll_interval", "Tasmota readings", "How often devices with Tasmota are read."),
            Seconds("name_sync_interval", "Device names from eWeLink", "How soon new names from the eWeLink app show up. Scan network also fetches them."),
            Seconds("network_scan_interval", "Network scan for new devices", "Devices that announce themselves are found at once."));
    }

    UIElement LayoutPane()
    {
        var options = Ui.Column(12);
        foreach (var (key, label, text) in MainWindow.Layouts)
        {
            var r = new RadioButton { GroupName = "layout", IsChecked = draft.Layout == key, Content = Ui.Column(2, Ui.Label(label, bold: true), Ui.Small(text)) }.Name(label);
            r.Checked += (_, _) => { draft.Layout = key; Preview(); };
            options.Children.Add(r.Margin(0, 0, 0, 8));
        }
        return Ui.Column(14, Group("Layout"), options, Field("Columns", Choice(draft["columns"].ToString(), [("0", "Automatic (as many as fit)"), ("1", "1"), ("2", "2"), ("3", "3"), ("4", "4")],
            k => { draft.Values["columns"] = int.Parse(k, CultureInfo.InvariantCulture); Preview(); }), "For the Side by side and Compact layouts. A narrow window always has one."));
    }

    readonly Dictionary<string, (Border Swatch, TextBlock State)> swatches = [];

    UIElement Appearance()
    {
        var fonts = Ui.Column(10);
        foreach (var (key, label) in Fonts)
        {
            var r = Settings.Numbers[key];
            var size = Ui.Label($"{draft[key]}"); size.Width = 34; size.TextAlignment = TextAlignment.Right;
            var slider = new Slider { Minimum = r.Low, Maximum = r.High, Value = draft[key], IsSnapToTickEnabled = true, TickFrequency = 1, Width = 300, VerticalAlignment = VerticalAlignment.Center }.Name(label);
            slider.ValueChanged += (_, _) => { draft.Values[key] = (int)slider.Value; size.Text = $"{draft[key]}"; Preview(); };
            var name = Ui.Label(label); name.Width = 150;
            fonts.Children.Add(Ui.Row(8, name, slider, size));
        }
        swatches.Clear();
        var colours = new FitGrid { MinColumn = 300, Gap = 10 };
        foreach (var (key, label) in Colours)
        {
            var swatch = new Border { Width = 34, Height = 22, CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1) }.Use(Border.BorderBrushProperty, "Muted");
            var state = Ui.Small();
            swatches[key] = (swatch, state);
            var pick = Ui.Button("", () => Pick(key)).Name("Choose the colour for " + label); pick.Content = swatch; pick.Padding = new Thickness(6);
            var back = Ui.Button("Default", () => { draft.Colours.Remove(key); Preview(); SwatchesChanged(); }).Name("Default colour for " + label);
            DockPanel.SetDock(back, Dock.Right);
            colours.Children.Add(new DockPanel { Children = { back, Ui.Row(10, pick, Ui.Column(0, Ui.Label(label), state)) } });
        }
        SwatchesChanged();
        return Ui.Column(14, Group("Theme"), Choice(draft.Theme, [("auto", "Follow Windows"), ("light", "Light"), ("dark", "Dark")], k => { draft.Theme = k; Preview(); }).Name("Theme"),
            Group("Font sizes"), fonts, Group("Colours"), Ui.Small("Choose a colour to use instead of the theme's. Default goes back to the theme's own, which differs between light and dark."), colours);
    }

    void SwatchesChanged()
    {
        foreach (var (key, (swatch, state)) in swatches) { swatch.Background = new SolidColorBrush(Theme.Parse(Theme.Hex(key))); state.Text = draft.Colours.ContainsKey(key) ? "your own" : "default"; }
    }

    void Pick(string key)
    {
        var c = Theme.Parse(Theme.Hex(key));
        using var dialog = new System.Windows.Forms.ColorDialog { Color = System.Drawing.Color.FromArgb(c.R, c.G, c.B), FullOpen = true, AnyColor = true };
        if (dialog.ShowDialog(new Win32Owner(this)) != System.Windows.Forms.DialogResult.OK) return;
        draft.Colours[key] = $"#{dialog.Color.R:x2}{dialog.Color.G:x2}{dialog.Color.B:x2}";
        Preview(); SwatchesChanged();
    }

    sealed class Win32Owner(Window w) : System.Windows.Forms.IWin32Window { public nint Handle { get; } = new System.Windows.Interop.WindowInteropHelper(w).Handle; }

    UIElement Devices()
    {
        var p = Ui.Column(14, Ui.Small("Choose what each device shows. Hidden devices keep recording their energy history."),
            Ui.Check("Show a simulated device (to try the app)", draft.Demo, on => { draft.Demo = on; page.Engine.ShowDemo(on); Preview(); build["devices"](); }));
        if (page.Engine.Registry.Devices.Count == 0) p.Children.Add(Ui.Small("No devices found yet.").Margin(0, 14));
        foreach (var d in page.Engine.Registry.Devices.ToList())
        {
            var grid = new FitGrid { MinColumn = 250, Gap = 6 };
            grid.IsEnabled = draft.Shows(d.Id, "visible");
            foreach (var (key, label) in DeviceView.Features) grid.Children.Add(Ui.Check(label, draft.Shows(d.Id, key), on => { draft.Show(d.Id, key, on); Preview(); }));
            void All(bool on) { foreach (var (key, _) in DeviceView.Features) draft.Show(d.Id, key, on); Preview(); build["devices"](); }
            p.Children.Add(Ui.Card(Ui.Column(10, Ui.Label(d.Name, bold: true),
                new WrapPanel { Children = { Ui.Check("Show this device", draft.Shows(d.Id, "visible"), on => { draft.Show(d.Id, "visible", on); grid.IsEnabled = on; Preview(); }).Margin(0, 0, 14), Ui.Button("All on", () => All(true)), Ui.Button("All off", () => All(false)).Margin(8), d.IsDemo ? new TextBlock() : Ui.Button("Remove…", () => Remove(d)).Margin(8) } },
                grid)).Margin(0, 14));
        }
        return p;
    }

    void Remove(Device d)
    {
        if (!Ui.Ask(this, $"Remove {d.Name}?", "It disappears from the dashboard now, also if you cancel Settings. Its recorded energy history is kept. If it is still on your network or in your eWeLink account, it will be found again; hide it instead if you don't want to see it.", "Remove")) return;
        page.Engine.Registry.Remove(d.Id);
        Preview(); build["devices"]();
    }

    UIElement Connections()
    {
        bool signedIn = page.Engine.Cloud.SignedIn;
        var connect = Ui.Button(signedIn ? "Disconnect" : "Save and connect account", () =>
        {
            if (signedIn) { page.Engine.Cloud.SignOut(); build["connections"](); return; }
            if (appId.Trim() == "" || appSecret.Trim() == "") { Fail("Enter the APPID and the APP SECRET first."); return; }
            if (!Save()) return;
            Close();
            page.Dispatcher.BeginInvoke(page.ConnectAccount);
        });
        connect.HorizontalAlignment = HorizontalAlignment.Left;
        return Ui.Column(14, Group("eWeLink account (stock firmware)"),
            Ui.Small("Stock firmware encrypts its readings with a key that only eWeLink has. To get it, make a free app of your own at dev.ewelink.cc (type OAuth2.0, Standard Role), register the Redirect URL below there, and copy its APPID and APP SECRET here. You sign in on eWeLink's own page; this app never sees your password."),
            Ui.Link("Open dev.ewelink.cc", () => { try { Shell.Open("https://dev.ewelink.cc"); } catch (UserError e) { Fail(e.Message); } }),
            Field("APPID", Text(appId, t => appId = t)), Field("APP SECRET", Secret(appSecret, t => appSecret = t)),
            Field("Redirect URL", Text(redirect, t => redirect = t), "Exactly as you registered it. It must stay on 127.0.0.1; change only the port if another program uses it."),
            connect, Ui.Small("Now: " + page.Engine.Cloud.Status),
            Group("Tasmota"), Ui.Small("Only needed when you set a web admin password in Tasmota."),
            Field("User", Text(tasmotaUser, t => tasmotaUser = t, 240)), Field("Password", Secret(tasmotaPassword, t => tasmotaPassword = t)),
            Ui.Small("The keys, passwords and sign-in are encrypted for your Windows account."));
    }

    // ---------------- buttons ----------------

    void Fail(string text) { error.Text = text; error.Visibility = Visibility.Visible; }

    void Reset()
    {
        var fresh = new Settings();
        string pane = (string)((TabItem)tabs.SelectedItem).Tag;
        switch (pane)
        {
            case "general": draft.Title = fresh.Title; draft.KeepRunning = fresh.KeepRunning; autostart = false; typed.Clear(); foreach (var k in Intervals) draft.Values[k] = fresh[k]; break;
            case "layout": draft.Layout = fresh.Layout; draft.Values["columns"] = 0; break;
            case "appearance": draft.Theme = fresh.Theme; draft.Colours.Clear(); foreach (var (k, _) in Fonts) draft.Values[k] = fresh[k]; break;
            case "devices": draft.Features.Clear(); draft.Demo = false; page.Engine.ShowDemo(false); break;
            case "connections": (appId, appSecret, redirect, tasmotaUser, tasmotaPassword) = ("", "", Secrets.DefaultRedirect, "admin", ""); break;
        }
        Preview(); build[pane]();
    }

    bool Save()
    {
        try
        {
            foreach (var (key, text) in typed) draft.Values[key] = int.TryParse(text.Trim(), out int n) ? n : -1;
            draft.Check();
            SignInListener.Check(redirect.Trim());
            StartWithWindows.Set(autostart);
            bool otherApp = appId.Trim() != Saved.AppId;
            (Saved.AppId, Saved.AppSecret, Saved.RedirectUrl, Saved.TasmotaUser, Saved.TasmotaPassword) = (appId.Trim(), appSecret.Trim(), redirect.Trim(), tasmotaUser.Trim(), tasmotaPassword);
            page.Engine.Store.SaveSecrets();
            if (otherApp && page.Engine.Cloud.SignedIn) page.Engine.Cloud.SignOut();
            if (!page.Engine.Cloud.SignedIn) page.Engine.Cloud.ResetStatus();
            page.Engine.ReplaceSettings(draft.Copy());
            page.Say("Settings saved");
            return true;
        }
        catch (Exception e) when (e is UserError or System.IO.IOException or UnauthorizedAccessException) { Fail(e.Message); return false; }
    }

    protected override void OnClosed(EventArgs e) { base.OnClosed(e); page.Engine.ShowDemo(page.Engine.Store.Settings.Demo); }
}
