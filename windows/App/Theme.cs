using System.Windows;
using System.Windows.Media;
using HBit.AboutKit;

namespace SonoffDashboard;

/// The colours and font sizes everything is drawn with, as application resources: the light or dark
/// set, with the user's own on top. Controls refer to them by name, so a change shows at once.
static class Theme
{
    static readonly (string Key, string Light, string Dark)[] Colours =
    [
        ("Bg", "#f5f6f8", "#0f1115"), ("Panel", "#ffffff", "#171a21"), ("Text", "#16181d", "#e8eaee"), ("Muted", "#5f6672", "#9aa1ad"),
        ("Line", "#e5e7eb", "#262b35"), ("Accent", "#2563eb", "#60a5fa"), ("Power", "#f59e0b", "#fbbf24"), ("Current", "#2563eb", "#60a5fa"),
        ("Volt", "#10b981", "#34d399"), ("Ok", "#16a34a", "#22c55e"), ("Warn", "#d97706", "#d97706"), ("Bad", "#dc2626", "#dc2626"),
    ];
    // A setting's name -> the resource it changes.
    static readonly Dictionary<string, string> Resource = new()
    {
        ["accent"] = "Accent", ["power"] = "Power", ["current"] = "Current", ["voltage"] = "Volt", ["on"] = "On", ["chart_bars"] = "Bars",
        ["background"] = "Bg", ["card"] = "Panel", ["text"] = "Text", ["muted"] = "Muted",
    };

    public static event Action? Changed;
    public static Brush Brush(string key) => (Brush)Application.Current.Resources[key];
    public static Color Colour(string key) => ((SolidColorBrush)Brush(key)).Color;
    public static string Hex(string setting) { var c = Colour(Resource[setting]); return $"#{c.R:x2}{c.G:x2}{c.B:x2}"; }
    public static Color Parse(string hex) => (Color)ColorConverter.ConvertFromString(hex);

    static Color Mix(Color a, Color b, double part) => Color.FromRgb((byte)(a.R * part + b.R * (1 - part)), (byte)(a.G * part + b.G * (1 - part)), (byte)(a.B * part + b.B * (1 - part)));
    static bool IsDark(Color c) => 0.299 * c.R + 0.587 * c.G + 0.114 * c.B < 128;

    static string applied = "";

    public static void Apply(Settings s)
    {
        bool dark = s.Theme == "dark" || (s.Theme == "auto" && AboutTheme.SystemIsDark());
        string now = dark + s.ToJson().ToJsonString();
        if (now == applied) return;
        applied = now;
        var r = Application.Current.Resources;
        var c = Colours.ToDictionary(x => x.Key, x => Parse(dark ? x.Dark : x.Light));
        foreach (var (key, resource) in Resource)
            if (s.Colours.TryGetValue(key, out var own)) c[resource] = Parse(own);
        c.TryAdd("On", c["Ok"]);
        c.TryAdd("Bars", c["Accent"]);
        c["Track"] = Mix(c["Muted"], c["Panel"], 0.45);
        c["Device"] = Mix(c["Panel"], c["Bg"], 0.45);
        c["WarnFill"] = Mix(c["Warn"], c["Panel"], 0.12);
        c["OnAccent"] = IsDark(c["Accent"]) ? Colors.White : Parse("#101318");
        // Windows' own controls follow the page: light ones on a light page, whatever the theme setting says.
        var mode = IsDark(c["Panel"]) ? ThemeMode.Dark : ThemeMode.Light;
        if (Application.Current.ThemeMode != mode) Application.Current.ThemeMode = mode;
        foreach (var (key, colour) in c) r[key] = Frozen(colour);
        foreach (var k in new[] { "AccentFillColorDefaultBrush", "AccentButtonBackground", "AccentTextFillColorPrimaryBrush", "CheckBoxCheckBackgroundFillChecked", "RadioButtonOuterEllipseCheckedStroke", "SliderTrackValueFill", "SliderThumbBackground" })
            r[k] = Frozen(c["Accent"]);
        r["AccentFillColorSecondaryBrush"] = Frozen(Mix(c["Accent"], c["Panel"], 0.9));
        r["AccentFillColorTertiaryBrush"] = Frozen(Mix(c["Accent"], c["Panel"], 0.8));
        r["TextOnAccentFillColorPrimaryBrush"] = r["TextOnAccentFillColorSecondaryBrush"] = Frozen(c["OnAccent"]);
        foreach (var f in new[] { "base", "title", "device", "hero", "tile" }) r["Fs" + f] = (double)s["font_" + f];
        r["FsheroUnit"] = Math.Max(12, s["font_hero"] * .35);
        r["FstileUnit"] = Math.Max(12, s["font_tile"] * .5);
        r["Fssmall"] = Math.Max(12, s["font_base"] - 2.0);
        Changed?.Invoke();
    }

    static SolidColorBrush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
    public static AboutTheme ForAbout() => new(Colour("Bg"), Colour("Text"), Colour("Accent"));
}
