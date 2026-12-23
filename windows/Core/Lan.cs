using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace SonoffDashboard;

/// One device's mDNS announcement: its TXT record, and where it is.
public sealed record Announcement(string Instance, Dictionary<string, string> Txt, string? Ip, int Port);

/// Stock eWeLink firmware on the local network: its announcements, its commands, and the network scan.
public sealed class Lan(Registry registry, Tasmota tasmota, Action<Device, JsonObject, string> take, IReadOnlySet<string>? only)
{
    static readonly HttpClient Http = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
        { Timeout = TimeSpan.FromSeconds(5), MaxResponseContentBufferSize = 200_000 };

    public int Heard { get; private set; }
    public bool Scanning { get; private set; }
    public double? LastScan { get; private set; }

    public void Take(Announcement a)
    {
        if (only != null && (a.Ip == null || !only.Contains(a.Ip))) return;
        if (!a.Txt.TryGetValue("id", out var id) || !Json.IsDeviceId(id)) return;
        var d = registry.Upsert(id, ip: a.Ip, port: a.Port, model: a.Txt.GetValueOrDefault("type"));
        d.Encrypted = a.Txt.GetValueOrDefault("encrypt") is "true" or "True";
        d.Online = true; d.LastSeen = Clock.Now();
        string data = string.Concat(Enumerable.Range(1, 4).Select(n => a.Txt.GetValueOrDefault($"data{n}")));
        if (data == "") return;
        // Windows hands over the same announcement several times; a reading counts once.
        string seen = $"{a.Txt.GetValueOrDefault("seq")}|{a.Txt.GetValueOrDefault("iv")}|{d.DeviceKey}|{data}";
        if (seen == d.LastTxt) return;
        d.LastTxt = seen;
        Heard++;
        try
        {
            JsonObject values;
            if (!d.Encrypted) values = Json.Parse(data);
            else if (d.DeviceKey == null)
            {
                d.LastError = "Found on your network, but its readings are encrypted. Connect your eWeLink account so the dashboard can get the device's key.";
                return;
            }
            else values = LanCrypto.Decrypt(data, a.Txt.GetValueOrDefault("iv", ""), d.DeviceKey);
            d.LastError = null;
            take(d, values, "lan");
        }
        catch (Exception e) when (e is FormatException or CryptographicException or ArgumentException)
        {
            d.LastError = "Its readings on the network can't be decoded" + (d.Encrypted ? ". The device's key may have changed: connect your eWeLink account again, or press Scan network." : ".");
        }
    }

    public static async Task Switch(Device d, string state)
    {
        var (data, iv) = LanCrypto.Encrypt(new JsonObject { ["switch"] = state }, d.DeviceKey!);
        var body = new JsonObject { ["sequence"] = ((long)(Clock.Now() * 1000)).ToString(), ["deviceid"] = d.Id, ["selfApikey"] = "123", ["iv"] = iv, ["encrypt"] = true, ["data"] = data };
        using var r = await Http.PostAsync($"http://{d.Ip}:{d.Port}/zeroconf/switch", new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"));
        var answer = Json.Parse(await r.Content.ReadAsStringAsync());
        if (Json.Number(answer["error"]) is not (null or 0)) throw new UserError($"the device answered with error {Json.Text(answer["error"])}");
    }

    // ---------------- scan ----------------

    /// Port 8081 is stock eWeLink firmware; port 80 may be Tasmota.
    public async Task Scan(IEnumerable<string> addresses)
    {
        if (Scanning) return;
        Scanning = true;
        try
        {
            using var turn = new SemaphoreSlim(128);
            var known = registry.Devices.Select(d => d.Ip).ToHashSet();
            async Task<bool> IsOpen(string ip, int port)
            {
                await turn.WaitAsync();
                try
                {
                    using var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                    using var stop = new CancellationTokenSource(800);
                    await s.ConnectAsync(IPAddress.Parse(ip), port, stop.Token);
                    return true;
                }
                catch (Exception e) when (e is SocketException or OperationCanceledException) { return false; }
                finally { turn.Release(); }
            }
            async Task Look(string ip)
            {
                if (await IsOpen(ip, Device.LanPort)) 
                {
                    if (!known.Contains(ip)) registry.Candidates[ip] = $"{ip}: an eWeLink device that hasn't said who it is yet. Wait for its announcement, or add it below with its Device ID.";
                    return;
                }
                if (!await IsOpen(ip, 80)) return;
                try { await tasmota.Identify(ip); }
                catch (UserError e) { if (!known.Contains(ip)) registry.Candidates[ip] = e.Message; }
            }
            await Task.WhenAll((only ?? addresses).Select(Look));
            LastScan = Clock.Now();
        }
        finally { Scanning = false; }
    }

    /// All 254 addresses of this computer's own network.
    public static IEnumerable<string> Neighbours(string ip)
    {
        if (!IPAddress.TryParse(ip, out var a) || IPAddress.IsLoopback(a) || a.AddressFamily != AddressFamily.InterNetwork) return [];
        string start = ip[..(ip.LastIndexOf('.') + 1)];
        return Enumerable.Range(1, 254).Select(n => start + n);
    }

    /// This computer's address on the home network: the one Windows routes by, unless that is a VPN.
    public static string LocalAddress()
    {
        string routed = "127.0.0.1";
        try
        {
            using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            s.Connect("10.255.255.255", 1);   // sends nothing
            routed = ((IPEndPoint)s.LocalEndPoint!).Address.ToString();
        }
        catch (SocketException) { }
        try
        {
            var home = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n is { OperationalStatus: OperationalStatus.Up, NetworkInterfaceType: NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.GigabitEthernet })
                .Select(n => n.GetIPProperties()).Where(p => p.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)))
                .SelectMany(p => p.UnicastAddresses).Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork).Select(u => u.Address.ToString()).ToList();
            if (home.Count > 0 && !home.Contains(routed)) return home[0];
        }
        catch (NetworkInformationException) { }
        return routed;
    }
}
