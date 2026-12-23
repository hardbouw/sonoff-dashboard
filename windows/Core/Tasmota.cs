using System.Text.Json.Nodes;

namespace SonoffDashboard;

/// Tasmota's HTTP commands: http://<ip>/cm?cmnd=Status%200
public sealed class Tasmota(Registry registry, Secrets secrets, Action<Device, JsonObject, string> take)
{
    static readonly HttpClient Http = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(3) })
        { MaxResponseContentBufferSize = 200_000 };
    static readonly (string From, string To)[] Energy =
        [("Power", "power"), ("Voltage", "voltage"), ("Current", "current"), ("ApparentPower", "apparent"), ("ReactivePower", "reactive"),
         ("Factor", "factor"), ("Today", "today"), ("Yesterday", "yesterday"), ("Total", "total")];

    readonly HashSet<string> asks = [];   // hosts that asked for the password and took it

    static async Task<JsonObject> Send(string ip, int port, string query, double seconds)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        using var r = await Http.GetAsync($"http://{ip}:{port}/cm?{query}", stop.Token);
        return Json.Parse(await r.Content.ReadAsStringAsync(stop.Token));
    }

    /// The password only goes to a host that asks for it the way Tasmota does, never to everything that is scanned.
    public async Task<JsonObject> Query(string ip, int port, string command, double seconds = 3)
    {
        string query = "cmnd=" + Uri.EscapeDataString(command), host = $"{ip}:{port}";
        string login = $"user={Uri.EscapeDataString(secrets.TasmotaUser)}&password={Uri.EscapeDataString(secrets.TasmotaPassword)}&";
        if (secrets.TasmotaPassword == "" || !asks.Remove(host))
        {
            var open = await Send(ip, port, query, seconds);
            if (Json.Text(open["WARNING"]) is not { } warning || !warning.Contains("user=", StringComparison.OrdinalIgnoreCase)) return open;
        }
        if (secrets.TasmotaPassword != "")
        {
            var answer = await Send(ip, port, login + query, seconds);
            if (answer["WARNING"] == null) { asks.Add(host); return answer; }   // forgotten again when it stops answering
            throw new UserError($"Tasmota at {ip} didn't accept the password in Settings → Connections.");
        }
        throw new UserError($"Tasmota at {ip} has a web password. Enter it in Settings → Connections.");
    }

    /// The device, when Tasmota answers there; matched by MAC address, so one with a new IP isn't added twice.
    public async Task<Device?> Identify(string ip, int port = 80)
    {
        JsonObject st;
        try { st = await Query(ip, port, "Status 0", 2.5); }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or FormatException or IOException or InvalidOperationException) { return null; }
        if (st["StatusNET"] is not JsonObject net) return null;
        string mac = new([.. (Json.Text(net["Mac"]) ?? "").Where(char.IsAsciiHexDigit).Take(12)]);
        var status = Json.Object(st["Status"]);
        string? name = Json.Text(status?["DeviceName"]) ?? (status?["FriendlyName"] is JsonArray { Count: > 0 } a ? Json.Text(a[0]) : null);
        var d = registry.Upsert("tasmota-" + (mac != "" ? mac.ToLowerInvariant() : ip.Replace('.', '-').Replace(':', '-')), name, ip, port,
            model: $"Tasmota {Json.Text(Json.Object(st["StatusFWR"])?["Version"])}".Trim(), tasmota: true);
        Apply(d, st);
        return d;
    }

    public void Apply(Device d, JsonObject st)
    {
        d.Online = true; d.LastSeen = Clock.Now();
        var sts = Json.Object(st["StatusSTS"]);
        if (Json.Text(sts?["POWER"] ?? sts?["POWER1"]) is { } on) d.Switch = on.ToLowerInvariant();
        if (Json.Object(st["StatusSNS"])?["ENERGY"] is not JsonObject energy)
        {
            d.LastError = "Tasmota is running, but it isn't reporting energy readings. In its web page go to Configuration → Module and choose “Sonoff Pow R2 (43)”.";
            return;
        }
        var values = new JsonObject();
        foreach (var (from, to) in Energy)
        {
            var v = energy[from];
            if (v is JsonArray list) v = list.Count > 0 ? list[0] : null;   // meters with several channels
            if (v != null) values[to] = v.DeepClone();
        }
        d.LastError = null;
        take(d, values, "tasmota");
    }

    /// Status 8 is only the sensors; every tenth time Status 0 also reads whether it is on.
    public async Task Poll(Device d, int round)
    {
        try { Apply(d, await Query(d.Ip!, d.Port, round % 10 == 0 ? "Status 0" : "Status 8")); }
        catch (UserError e) { d.Online = false; d.LastError = e.Message; }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or FormatException or IOException)
        {
            d.Online = false;
            d.LastError = $"Tasmota at {d.Ip} isn't answering. Check that it has power and Wi-Fi. If its IP address changed, the next network scan finds it again.";
        }
    }

    public async Task Switch(Device d, string state)
    {
        var a = await Query(d.Ip!, d.Port, "Power " + (state == "on" ? "On" : "Off"));
        if (!state.Equals(Json.Text(a["POWER"] ?? a["POWER1"]), StringComparison.OrdinalIgnoreCase)) throw new UserError("unexpected answer from Tasmota");
    }
}
