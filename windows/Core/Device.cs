using System.Text.Json.Nodes;

namespace SonoffDashboard;

public readonly record struct Reading(double T, double? Power, double? Voltage, double? Current);

/// One switch: its details, its last readings and what is worked out from them.
public sealed class Device(string id)
{
    public const int LanPort = 8081;
    public const double HistorySeconds = 15 * 60;
    /// Longest gap between two readings that still counts towards kWh.
    public const double MaxEnergyGap = 300;

    public readonly string Id = id;
    public string Name = $"Sonoff {id}";
    public bool IsTasmota, Locked, Online, Encrypted;
    public bool IsDemo => Id.StartsWith("demo", StringComparison.Ordinal);
    public string? Ip, DeviceKey, Model, Source, LastError, Switch;
    public int Port = LanPort;
    public int? Uiid;
    public double? LastUpdate, LastSeen;
    internal string? LastTxt;   // the last LAN message, to skip repeats of it

    public double? Power, Voltage, Current, MeterApparent, Reactive, MeterFactor, MeterToday, MeterYesterday, MeterTotal,
        PeakPower, PeakPowerT, PeakCurrent, PeakCurrentT, Surge, SurgeT, MinVoltage, MaxVoltage;
    public double EnergyWh, StatsSince = Clock.Now();
    public int Samples;
    public readonly List<Reading> History = [];
    Reading? previous;

    public void ResetStats()
    {
        Power = Voltage = Current = MeterApparent = Reactive = MeterFactor = MeterToday = MeterYesterday = MeterTotal = null;
        PeakPower = PeakPowerT = PeakCurrent = PeakCurrentT = Surge = SurgeT = MinVoltage = MaxVoltage = null;
        EnergyWh = 0; Samples = 0; StatsSince = Clock.Now(); History.Clear(); previous = null;
    }

    public bool IsLive => Online && LastSeen is { } t && Clock.Now() - t <= 300;
    public double? Apparent => MeterApparent ?? (Voltage is > 0 && Current is { } i ? Voltage * i : null);
    public double? PowerFactor => MeterFactor ?? (Voltage is > 0 && Current is { } i && Power is { } p && Voltage * i > 1 ? Math.Clamp(p / (Voltage.Value * i), 0, 1) : null);

    /// Takes a message's values. Returns the energy used since the reading before (for the daily
    /// history), or null when there is none; `logged` says whether it held a power reading at all.
    public (double From, double To, double Wh)? Take(JsonObject values, string source, out bool logged)
    {
        double t = Clock.Now();
        if (Json.Text(values["switch"]) is { } s) Switch = s.ToLowerInvariant();
        Online = true; Source = source; LastUpdate = LastSeen = t;
        MeterApparent = Json.Number(values["apparent"]) ?? MeterApparent;
        Reactive = Json.Number(values["reactive"]) ?? Reactive;
        MeterFactor = Json.Number(values["factor"]) ?? MeterFactor;
        MeterToday = Json.Number(values["today"]) ?? MeterToday;
        MeterYesterday = Json.Number(values["yesterday"]) ?? MeterYesterday;
        MeterTotal = Json.Number(values["total"]) ?? MeterTotal;

        double? p = Json.Number(values["power"]), v = Json.Number(values["voltage"]), i = Json.Number(values["current"]);
        logged = p != null || v != null || i != null;
        if (!logged) return null;
        Power = p ?? Power; Voltage = v ?? Voltage; Current = i ?? Current;
        Samples++;
        if (Power is { } pw && !(pw <= PeakPower)) (PeakPower, PeakPowerT) = (pw, t);
        if (Current is { } cu && !(cu <= PeakCurrent)) (PeakCurrent, PeakCurrentT) = (cu, t);
        if (Voltage is { } vo and > 0) { MinVoltage = Math.Min(MinVoltage ?? vo, vo); MaxVoltage = Math.Max(MaxVoltage ?? vo, vo); }

        (double, double, double)? used = null;
        if (previous is { } last)
        {
            double dt = t - last.T;
            if (dt is > 0 and <= MaxEnergyGap && last.Power is { } before && Power is { } nowP)
            {
                double wh = (before + nowP) / 2 * dt / 3600;
                EnergyWh += wh;
                used = (last.T, t, wh);
            }
            if (last.Current is { } ci && Current is { } cn && cn - ci is var step and > 0 && !(step <= Surge)) (Surge, SurgeT) = (step, t);
        }
        var r = new Reading(t, Power, Voltage, Current);
        previous = r;
        History.Add(r);
        int old = History.FindIndex(h => h.T >= t - HistorySeconds);
        if (old > 0) History.RemoveRange(0, old);
        return used;
    }
}
