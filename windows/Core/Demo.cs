using System.Globalization;
using System.Text.Json.Nodes;

namespace SonoffDashboard;

/// A simulated POWR2 with a kettle on it, to try the app without a device.
public sealed class Demo(Random random)
{
    public const string Id = "demo-powr2", Name = "Demo POWR2 (simulated)";
    readonly double start = Clock.Now();
    double kettleUntil;

    public JsonObject Next(bool on)
    {
        double now = Clock.Now(), t = now - start, volts = 230 + 3 * Math.Sin(t / 37) + Between(-1.5, 1.5);
        if (!on) { kettleUntil = 0; return Values("off", 0, volts, 0); }
        double watts = 120 + 25 * Math.Sin(t / 20) + Between(-4, 4), inrush = 0;
        if (kettleUntil < now && random.NextDouble() < 0.03) { kettleUntil = now + Between(8, 20); inrush = Between(3, 6); }
        bool kettle = kettleUntil > now;
        if (kettle) { watts += 2000 + Between(-30, 30); volts -= 6; }
        return Values("on", watts, volts, watts / (volts * (kettle ? 0.97 : 0.82)) + inrush);
    }

    double Between(double a, double b) => a + (b - a) * random.NextDouble();
    static JsonObject Values(string on, double p, double v, double i) => new()
        { ["switch"] = on, ["power"] = F(p), ["voltage"] = F(v), ["current"] = F(i) };
    static string F(double d) => d.ToString("F2", CultureInfo.InvariantCulture);
}
