using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace SonoffDashboard;

/// What the user can change; kept in settings.json with the same names as the Mac version.
public sealed partial class Settings
{
    public sealed record Range(int Default, int Low, int High);

    public static readonly IReadOnlyDictionary<string, Range> Numbers = new Dictionary<string, Range>
    {
        // refresh intervals (seconds)
        ["cloud_poll_interval"] = new(5, 2, 300), ["tasmota_poll_interval"] = new(2, 1, 300),
        ["name_sync_interval"] = new(3600, 300, 86400), ["network_scan_interval"] = new(300, 60, 86400),
        ["columns"] = new(0, 0, 4),   // 0 = as many as fit
        // font sizes
        ["font_base"] = new(14, 11, 22), ["font_title"] = new(19, 14, 44), ["font_device"] = new(18, 12, 40),
        ["font_hero"] = new(40, 20, 96), ["font_tile"] = new(28, 14, 64),
    };
    public static readonly string[] Layouts = ["side", "stacked", "tabs", "compact"], Themes = ["auto", "light", "dark"],
        ColourKeys = ["accent", "power", "current", "voltage", "on", "chart_bars", "background", "card", "text", "muted"];
    public const string DefaultTitle = "POWR2 Energy Monitor";

    public string Title = DefaultTitle, Layout = "side", Theme = "auto";
    public bool KeepRunning = true, Demo, TrayHintShown;
    public Dictionary<string, int> Values = Numbers.ToDictionary(n => n.Key, n => n.Value.Default);
    public Dictionary<string, string> Colours = [];                       // missing = the theme's own
    public Dictionary<string, Dictionary<string, bool>> Features = [];    // device id -> feature -> shown; missing = shown

    public int this[string key] => Values[key];
    public bool Shows(string device, string feature) => !Features.TryGetValue(device, out var f) || !f.TryGetValue(feature, out bool on) || on;

    public void Show(string device, string feature, bool on)
    {
        if (!Features.TryGetValue(device, out var f)) Features[device] = f = [];
        f[feature] = on;
    }

    public Settings Copy() => FromJson(ToJson());

    /// Throws a UserError for the first value that isn't allowed.
    public void Check()
    {
        Title = Title.Trim();
        if (Title.Length is < 1 or > 60) throw new UserError("The heading must be 1 to 60 characters.");
        foreach (var (key, v) in Values)
            if (v < Numbers[key].Low || v > Numbers[key].High)
                throw new UserError($"{Names.GetValueOrDefault(key, key)} must be between {Numbers[key].Low} and {Numbers[key].High}.");
    }

    static readonly Dictionary<string, string> Names = new()
    {
        ["cloud_poll_interval"] = "eWeLink cloud readings", ["tasmota_poll_interval"] = "Tasmota readings",
        ["name_sync_interval"] = "Device names from eWeLink", ["network_scan_interval"] = "Network scan for new devices",
    };

    public static bool IsColour(string? c) => c != null && Hex().IsMatch(c);
    [GeneratedRegex(@"\A#[0-9a-fA-F]{6}\z")] private static partial Regex Hex();

    public JsonObject ToJson()
    {
        var o = new JsonObject { ["title"] = Title, ["layout"] = Layout, ["theme"] = Theme, ["keep_running"] = KeepRunning, ["demo"] = Demo, ["tray_hint_shown"] = TrayHintShown };
        foreach (var (k, v) in Values) o[k] = v;
        o["colors"] = new JsonObject(Colours.Select(c => KeyValuePair.Create(c.Key, (JsonNode?)c.Value)));
        o["device_features"] = new JsonObject(Features.Select(d => KeyValuePair.Create(d.Key,
            (JsonNode?)new JsonObject(d.Value.Select(f => KeyValuePair.Create(f.Key, (JsonNode?)f.Value))))));
        return o;
    }

    /// Values that aren't allowed are left at their default.
    public static Settings FromJson(JsonObject o)
    {
        var s = new Settings();
        if (Json.Text(o["title"])?.Trim() is { Length: >= 1 and <= 60 } title) s.Title = title;
        if (Json.Text(o["layout"]) is { } l && Layouts.Contains(l)) s.Layout = l;
        if (Json.Text(o["theme"]) is { } t && Themes.Contains(t)) s.Theme = t;
        s.KeepRunning = Bool(o["keep_running"]) ?? true;
        s.Demo = Bool(o["demo"]) ?? false;
        s.TrayHintShown = Bool(o["tray_hint_shown"]) ?? false;
        foreach (var (k, r) in Numbers)
            if (Json.Number(o[k]) is { } n && n >= r.Low && n <= r.High) s.Values[k] = (int)n;
        if (o["colors"] is JsonObject colours)
            foreach (var (k, v) in colours)
                if (ColourKeys.Contains(k) && Json.Text(v) is { } c && IsColour(c)) s.Colours[k] = c.ToLowerInvariant();
        if (o["device_features"] is JsonObject devices)
            foreach (var (id, features) in devices)
                if (Json.IsDeviceId(id) && features is JsonObject f)
                    foreach (var (k, v) in f)
                        if (Bool(v) is { } on) s.Show(id, k, on);
        return s;
    }

    static bool? Bool(JsonNode? n) => n?.GetValueKind() switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null };
}
