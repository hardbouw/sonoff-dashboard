using System.Globalization;
using System.Text;

namespace SonoffDashboard;

/// Every reading, in readings\<device id>\<yyyy-MM>.csv (local time), written every few seconds.
public sealed class ReadingLog(string folder)
{
    const string Header = "time,unix,power_w,voltage_v,current_a,switch,source\n";
    const int Tail = 2_000_000;   // far more than 15 minutes of readings
    Dictionary<string, StringBuilder> waiting = [];

    string FileOf(string id, double t) => Path.Combine(folder, id, Clock.Local(t).ToString("yyyy-MM", CultureInfo.InvariantCulture) + ".csv");

    public void Add(Device d)
    {
        double t = d.LastUpdate ?? Clock.Now();
        string path = FileOf(d.Id, t);
        if (!waiting.TryGetValue(path, out var b)) waiting[path] = b = new();
        b.Append(CultureInfo.InvariantCulture, $"{Clock.Local(t):yyyy-MM-dd HH:mm:ss},{t:F2},{d.Power:0.######},{d.Voltage:0.######},{d.Current:0.######},{d.Switch},{d.Source}\n");
    }

    public void Flush()
    {
        var all = waiting; waiting = [];
        foreach (var (path, lines) in all)
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (!File.Exists(path)) lines.Insert(0, Header);
                File.AppendAllText(path, lines.ToString());
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log.Write($"readings not written: {e.Message}");
                if (lines.ToString().StartsWith(Header, StringComparison.Ordinal)) lines.Remove(0, Header.Length);
                if (lines.Length < 5_000_000) waiting[path] = lines;   // try again next time
            }
    }

    /// Readings since `since`, to fill the chart again after a restart.
    public List<Reading> Recent(string id, double since)
    {
        var found = new List<Reading>();
        foreach (var path in new[] { FileOf(id, since), FileOf(id, Clock.Now()) }.Distinct())
        {
            if (!File.Exists(path)) continue;
            using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            f.Seek(Math.Max(0, f.Length - Tail), SeekOrigin.Begin);
            using var r = new StreamReader(f);
            while (r.ReadLine() is { } line)
            {
                var p = line.Split(',');
                if (p.Length >= 5 && Num(p[1]) is { } t && t >= since) found.Add(new(t, Num(p[2]), Num(p[3]), Num(p[4])));
            }
        }
        return found;
        static double? Num(string s) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : null;
    }
}
