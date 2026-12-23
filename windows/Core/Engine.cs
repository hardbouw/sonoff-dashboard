using System.Text.Json.Nodes;

namespace SonoffDashboard;

/// Everything behind the window. All of it runs on one thread (the window's); only the waiting for the
/// network happens elsewhere.
public sealed class Engine
{
    public readonly Store Store;
    public readonly Registry Registry;
    public readonly EnergyLog Energy;
    public readonly ReadingLog Readings;
    public readonly Tasmota Tasmota;
    public readonly Lan Lan;
    public readonly Cloud Cloud;
    readonly IReadOnlySet<string>? only;
    readonly CancellationTokenSource stop = new();
    readonly HashSet<string> polling = [];
    Demo? demo;
    double lastScanStart;
    public string LocalAddress { get; private set; } = "";

    /// The computer moved to another network: listening has to start again.
    public event Action? NetworkChanged;

    /// `only`: look at these addresses and nowhere else. `cloudServer` is for the tests.
    public Engine(Store store, IReadOnlySet<string>? only = null, Func<string, string>? cloudServer = null)
    {
        Store = store; this.only = only;
        Registry = new(store);
        Energy = new(store.PathOf("energy_history.json"));
        Readings = new(store.PathOf("readings"));
        Tasmota = new(Registry, store.Secrets, Take);
        Lan = new(Registry, Tasmota, Take, only);
        Cloud = new(store, Registry, Take, cloudServer);
        foreach (var d in Registry.Devices)
            try { d.History.AddRange(Readings.Recent(d.Id, Clock.Now() - Device.HistorySeconds)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Write(e.Message); }
        ShowDemo(store.Settings.Demo);
    }

    public void Take(Device d, JsonObject values, string source)
    {
        var used = d.Take(values, source, out bool logged);
        if (d.IsDemo || !logged) return;
        if (used is { } u) Energy.Add(d.Id, u.From, u.To, u.Wh);
        Readings.Add(d);
    }

    public void ShowDemo(bool on)
    {
        if (on == (demo != null)) return;
        demo = on ? new Demo(new Random()) : null;
        if (!on) { Registry.Remove(Demo.Id); return; }
        var d = Registry.Upsert(Demo.Id, Demo.Name, model: "enhanced_plug", uiid: 32);
        d.Switch = "on";
    }

    // ---------------- the loops ----------------

    public void Start()
    {
        _ = Every(1, async () => { TickDemo(); await Cloud.Tick(); });
        _ = Every(1, () => { PollTasmota(); return Task.CompletedTask; });
        _ = Every(5, () => { Readings.Flush(); return Task.CompletedTask; });
        _ = Every(60, () => { Energy.Save(); return Task.CompletedTask; });
        _ = Every(15, ScanWhenDue);
    }

    async Task Every(double seconds, Func<Task> work)
    {
        while (!stop.IsCancellationRequested)
        {
            try { await work(); }
            catch (Exception e) when (e is not OutOfMemoryException) { Log.Write(e.ToString()); }
            try { await Task.Delay(TimeSpan.FromSeconds(seconds), stop.Token); } catch (OperationCanceledException) { }
        }
    }

    void TickDemo()
    {
        if (demo != null && Registry.Find(Demo.Id) is { } d) Take(d, demo.Next(d.Switch != "off"), "demo");
    }

    readonly Dictionary<string, (double Next, int Round)> turns = [];

    /// Each device has its own turn, so one that doesn't answer doesn't hold up the others.
    void PollTasmota()
    {
        foreach (var d in Registry.Devices.Where(d => d is { IsTasmota: true, Ip: not null }).ToList())
        {
            if (only != null && !only.Contains(d.Ip!)) continue;
            var (next, round) = turns.GetValueOrDefault(d.Id);
            if (Clock.Now() < next || !polling.Add(d.Id)) continue;
            turns[d.Id] = (Clock.Now() + Store.Settings["tasmota_poll_interval"] - 0.05, round + 1);
            _ = Poll(d, round);
        }
        async Task Poll(Device d, int round) { try { await Tasmota.Poll(d, round); } catch (Exception e) when (e is not OutOfMemoryException) { Log.Write(e.ToString()); } finally { polling.Remove(d.Id); } }
    }

    async Task ScanWhenDue()
    {
        string ip = await Task.Run(Lan.LocalAddress);
        bool moved = ip != LocalAddress, first = LocalAddress == "";
        if (!moved && Clock.Now() - lastScanStart <= Store.Settings["network_scan_interval"]) return;
        LocalAddress = ip;
        if (moved && !first) { Registry.Candidates.Clear(); NetworkChanged?.Invoke(); }
        await Scan();
    }

    public async Task Scan()
    {
        lastScanStart = Clock.Now();
        if (LocalAddress == "") LocalAddress = await Task.Run(Lan.LocalAddress);
        await Lan.Scan(Lan.Neighbours(LocalAddress));
    }

    public Task ScanNow() { Cloud.SyncNow = true; return Scan(); }

    // ---------------- what the user does ----------------

    /// Without a Device ID it is a Tasmota device at this address.
    public async Task<Device> Add(string id, string name, string address, string key)
    {
        id = id.Trim(); name = name.Trim(); address = address.Trim(); key = key.Trim();
        string host = address; int port = 0;
        if (address != "")
        {
            if (address.LastIndexOf(':') is > 0 and var colon) { host = address[..colon]; if (!int.TryParse(address[(colon + 1)..], out port) || port is < 1 or > 65535) throw new UserError("The number after the colon must be a port."); }
            if (Uri.CheckHostName(host) is not (UriHostNameType.IPv4 or UriHostNameType.Dns)) throw new UserError("That isn't an IP address.");
        }
        if (id != "") return Registry.Upsert(id, name, address == "" ? null : host, port == 0 ? null : port, key);
        if (address == "") throw new UserError("Enter an IP address (Tasmota) or a Device ID (eWeLink).");
        var d = await Tasmota.Identify(host, port == 0 ? 80 : port) ?? throw new UserError($"No Tasmota device answered at {address}.");
        return Registry.Upsert(d.Id, name);
    }

    public void Lock(Device d, bool locked) { d.Locked = locked; if (!d.IsDemo) Registry.Save(); }

    /// Turns the device on or off, over the network first. Returns how it was done.
    public async Task<string> Switch(Device d, bool on)
    {
        string state = on ? "on" : "off";
        if (d.Locked) throw new UserError($"{d.Name} is locked. Unlock it first.");
        if (d.IsDemo) { d.Switch = state; return "simulated"; }
        var problems = new List<string>();
        if (d.IsTasmota)
        {
            if (await Try(() => Tasmota.Switch(d, state), $"Tasmota at {d.Ip} doesn't answer")) return "via Tasmota";
        }
        else
        {
            if (d is { DeviceKey: not null, Ip: not null } && await Try(() => Lan.Switch(d, state), $"it can't be reached on your network at {d.Ip}")) return "over your network";
            if (Cloud.SignedIn && await Try(() => Cloud.Switch(d, state), "eWeLink can't be reached")) return "via eWeLink";
            if (problems.Count == 0) problems.Add("there is no way to reach it yet: it needs its device key or an eWeLink connection");
        }
        throw new UserError($"{d.Name} couldn't be turned {state}: {string.Join("; ", problems)}.");

        async Task<bool> Try(Func<Task> how, string problem)
        {
            try { await how(); d.Switch = state; return true; }
            catch (UserError e) { problems.Add(e.Message.TrimEnd('.')); }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException or FormatException or IOException) { problems.Add(problem); }
            return false;
        }
    }

    public void ReplaceSettings(Settings s) { Store.Settings = s; Store.SaveSettings(); ShowDemo(s.Demo); }

    public void Stop() { stop.Cancel(); Readings.Flush(); Energy.Save(); }
}
