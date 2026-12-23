using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SonoffDashboard;

/// kWh per day for each device, added up from the readings. "sec" is how much of the day was measured.
/// "app_wh" is the device's own figure, from the eWeLink app's CSV export. Same file as the Mac version's.
public sealed class EnergyLog
{
    public sealed class Day { public double Wh, Sec; public double? AppWh; }
    public sealed record Row(DateOnly Date, double? Kwh, double Hours, bool FromApp);
    public sealed record Imported(int Days, DateOnly? First, DateOnly? Last, double Kwh);
    const int KeepDays = 400;

    readonly string path;
    readonly Dictionary<string, Dictionary<DateOnly, Day>> data;
    bool dirty;

    public EnergyLog(string path)
    {
        this.path = path;
        data = Files.Read(path, Parse) ?? [];
    }

    static Dictionary<string, Dictionary<DateOnly, Day>> Parse(byte[] bytes)
    {
        var all = new Dictionary<string, Dictionary<DateOnly, Day>>();
        foreach (var (id, days) in Json.Parse(Encoding.UTF8.GetString(bytes)))
        {
            var d = all[id] = [];
            foreach (var (day, rec) in days!.AsObject())
                d[DateOnly.ParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture)] =
                    new Day { Wh = Json.Number(rec!["wh"]) ?? 0, Sec = Json.Number(rec["sec"]) ?? 0, AppWh = Json.Number(rec["app_wh"]) };
        }
        return all;
    }

    Day Of(string id, DateOnly day)
    {
        if (!data.TryGetValue(id, out var days)) data[id] = days = [];
        if (!days.TryGetValue(day, out var d)) days[day] = d = new Day();
        dirty = true;
        return d;
    }

    /// Energy used between two readings; one that crosses midnight is shared between the days.
    public void Add(string id, double from, double to, double wh)
    {
        if (to <= from) return;
        DateOnly a = DateOnly.FromDateTime(Clock.Local(from)), b = DateOnly.FromDateTime(Clock.Local(to));
        if (a == b) { var d = Of(id, b); d.Wh += wh; d.Sec += to - from; return; }
        double midnight = Clock.Unix(b.ToDateTime(TimeOnly.MinValue)), part = (midnight - from) / (to - from);
        var first = Of(id, a); first.Wh += wh * part; first.Sec += midnight - from;
        var second = Of(id, b); second.Wh += wh * (1 - part); second.Sec += to - midnight;
    }

    Row Resolve(string id, DateOnly day)
    {
        if (!data.TryGetValue(id, out var days) || !days.TryGetValue(day, out var d)) return new(day, null, 0, false);
        double? live = d.Sec > 0 ? d.Wh / 1000 : null;
        double hours = d.Sec / 3600;
        if (d.AppWh is not { } appWh) return new(day, live, hours, false);
        var today = Clock.Today;
        // The device's own figure counts for finished days; for today, whichever is higher.
        if (day < DateOnly.FromDateTime(today)) return new(day, appWh / 1000, 24, true);
        if (live >= appWh / 1000) return new(day, live, hours, false);
        return new(day, appWh / 1000, Math.Max(hours, (Clock.Now() - Clock.Unix(today)) / 3600), true);
    }

    public Row Today(string id) => Resolve(id, DateOnly.FromDateTime(Clock.Today));
    public List<Row> Days(string id, int n) => [.. Enumerable.Range(1 - n, n).Select(i => Resolve(id, DateOnly.FromDateTime(Clock.Today).AddDays(i)))];

    /// The eWeLink app's History CSV: date,kwh,cost with "total" lines. Zero days before the first use are skipped.
    public Imported Import(string id, string csv)
    {
        var rows = new List<(DateOnly Day, double Kwh)>();
        foreach (var line in csv.TrimStart('\ufeff').Split('\n'))
        {
            var p = line.Split(',').Select(x => x.Trim()).ToArray();
            if (p.Length < 2 || p[0].ToLowerInvariant() is "date" or "total" or "") continue;
            if (!DateOnly.TryParseExact(p[0].Replace('/', '-'), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                || !double.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double kwh))
                throw new UserError($"This line isn't a day and its kWh: {(line.Length > 60 ? line[..60] : line).Trim()}");
            if (!(kwh >= 0 && kwh <= 1000)) throw new UserError($"{day:yyyy-MM-dd} says {kwh} kWh, which can't be right.");
            rows.Add((day, kwh));
        }
        if (rows.Count == 0) throw new UserError("There are no days in this file. Is it the History CSV from the eWeLink app?");
        rows = [.. rows.OrderBy(r => r.Day).SkipWhile(r => r.Kwh == 0)];
        foreach (var (day, kwh) in rows) Of(id, day).AppWh = kwh * 1000;
        Save();
        return new(rows.Count, rows.Count > 0 ? rows[0].Day : null, rows.Count > 0 ? rows[^1].Day : null, rows.Sum(r => r.Kwh));
    }

    public void Save()
    {
        if (!dirty) return;
        var oldest = DateOnly.FromDateTime(Clock.Today).AddDays(-KeepDays);
        var all = new JsonObject();
        foreach (var (id, days) in data.OrderBy(d => d.Key, StringComparer.Ordinal))
        {
            foreach (var old in days.Keys.Where(k => k < oldest).ToList()) days.Remove(old);
            var o = new JsonObject();
            foreach (var (day, d) in days.OrderBy(d => d.Key))
            {
                var rec = new JsonObject { ["wh"] = d.Wh, ["sec"] = d.Sec };
                if (d.AppWh is { } a) rec["app_wh"] = a;
                o[day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)] = rec;
            }
            all[id] = o;
        }
        Files.Write(path, all.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        dirty = false;
    }
}
