using System.Text.Json.Nodes;
using SonoffDashboard;
using Xunit;

static class Vectors { public const string Data = "6Yq3biBz1pFS/93rFOnb9woNPL+sr49qtZFEqqBdxxDGZNO/3KZguem18K/zWlOnffZ57vUygYVPG0B0kL8/4cX42st2H6uq9vyqFLA//Xw=", Iv = "AAECAwQFBgcICQoLDA0ODw==", Key = "made-up-key-1234", Signature = "vgkTisRMsecUDYMglZp1w/FCLhhUJ7HQ4GvGhz4Uqzc="; }

public class ProtocolTests
{
    sealed class Box : Sandbox;

    // Made with OpenSSL, not with this code.
    [Fact] public void Decrypts_what_a_device_sends()
    {
        var o = LanCrypto.Decrypt(Vectors.Data, Vectors.Iv, Vectors.Key);
        Assert.Equal(("on", 812.4, 231.05, 3.58), (Json.Text(o["switch"]), Json.Number(o["power"]), Json.Number(o["voltage"]), Json.Number(o["current"])));
    }

    [Fact] public void Encrypts_the_same_way()
    {
        var iv = Convert.FromBase64String(Vectors.Iv);
        var o = new JsonObject { ["switch"] = "on", ["power"] = "812.40", ["voltage"] = "231.05", ["current"] = "3.58" };
        Assert.Equal((Vectors.Data, Vectors.Iv), LanCrypto.Encrypt(o, Vectors.Key, iv));
        Assert.NotEqual(LanCrypto.Encrypt(o, Vectors.Key).Data, LanCrypto.Encrypt(o, Vectors.Key).Data);
    }

    static Dictionary<string, string> Txt(string id = "1000made01", string seq = "1", string data = Vectors.Data) =>
        new() { ["id"] = id, ["type"] = "enhanced_plug", ["encrypt"] = "true", ["seq"] = seq, ["iv"] = Vectors.Iv, ["data1"] = data[..20], ["data2"] = data[20..] };

    [Fact] public void An_announcement_becomes_a_reading_once_the_key_is_known()
    {
        using var box = new Box(); var e = new Engine(box.NewStore());
        e.Lan.Take(new("x", Txt(), "10.0.0.5", 8081));
        var d = Assert.Single(e.Registry.Devices);
        Assert.Contains("encrypted", d.LastError); Assert.Null(d.Power);
        e.Registry.Upsert(d.Id, key: Vectors.Key);
        e.Lan.Take(new("x", Txt(), "10.0.0.5", 8081));
        Assert.Equal((812.4, "on", "lan", null), (d.Power, d.Switch, d.Source, d.LastError));
        Assert.Equal(1, d.Samples);
        e.Lan.Take(new("x", Txt(), "10.0.0.5", 8081));   // Windows repeats itself
        Assert.Equal(1, d.Samples);
        e.Lan.Take(new("x", Txt(seq: "2"), "10.0.0.9", 8081));
        Assert.Equal((2, "10.0.0.9"), (d.Samples, d.Ip));
    }

    [Fact] public void A_wrong_key_or_rubbish_is_an_error_not_a_crash()
    {
        using var box = new Box(); var e = new Engine(box.NewStore());
        e.Registry.Upsert("1000made01", key: "another-key");
        e.Lan.Take(new("x", Txt(), "10.0.0.5", 8081));
        e.Lan.Take(new("x", Txt(seq: "2", data: "this is not base64 at all, no"), "10.0.0.5", 8081));
        Assert.Contains("can't be decoded", e.Registry.Devices[0].LastError);
        e.Lan.Take(new("x", new() { ["id"] = "1000made02", ["data1"] = "[1,2" }, "10.0.0.6", 8081));
        Assert.Contains("can't be decoded", e.Registry.Devices[1].LastError);
    }

    [Theory, InlineData("../../evil"), InlineData(""), InlineData("a b"), InlineData("C:\\x"), InlineData("abc\n")]
    public void Ids_that_could_be_paths_are_refused(string id)
    {
        using var box = new Box(); var e = new Engine(box.NewStore());
        e.Lan.Take(new("x", Txt(id), "10.0.0.5", 8081));
        Assert.Empty(e.Registry.Devices);
        Assert.Throws<UserError>(() => e.Registry.Upsert(id));
    }

    [Fact] public void Other_addresses_are_ignored_when_limited()
    {
        using var box = new Box(); var e = new Engine(box.NewStore(), new HashSet<string> { "10.0.0.5" });
        e.Lan.Take(new("x", Txt(), "10.0.0.6", 8081));
        e.Lan.Take(new("x", Txt(), null, 0));
        Assert.Empty(e.Registry.Devices);
    }

    [Fact] public async Task Switching_over_the_LAN_sends_an_encrypted_command()
    {
        using var box = new Box();
        using var s = new FakeServer((_, _) => """{"seq":1,"error":0}""");
        var e = new Engine(box.NewStore());
        var d = e.Registry.Upsert("1000made01", ip: "127.0.0.1", port: s.Port, key: Vectors.Key);
        Assert.Equal("over your network", await e.Switch(d, false));
        var (_, path, _, body, _) = Assert.Single(s.Seen);
        var sent = Json.Parse(body);
        Assert.Equal("/zeroconf/switch", path);
        Assert.Equal("1000made01", Json.Text(sent["deviceid"]));
        Assert.Equal("""{"switch":"off"}""", LanCrypto.Decrypt(Json.Text(sent["data"])!, Json.Text(sent["iv"])!, Vectors.Key).ToJsonString());
        e.Lock(d, true);
        await Assert.ThrowsAsync<UserError>(() => e.Switch(d, true));
        Assert.Single(s.Seen);
    }

    // ---------------- Tasmota ----------------

    const string Status0 = """{"Status":{"DeviceName":"Test heater","FriendlyName":["Other"]},"StatusFWR":{"Version":"14.2.0(tasmota)"},"StatusNET":{"Mac":"AA:BB:CC:00:11:22"},"StatusSNS":{"ENERGY":{"Total":12.5,"Yesterday":1.2,"Today":0.4,"Power":[1500,2],"ApparentPower":1510,"ReactivePower":60,"Factor":0.99,"Voltage":229,"Current":6.55}},"StatusSTS":{"POWER":"ON"}}""";

    [Fact] public async Task Tasmota_is_recognised_read_and_matched_by_MAC()
    {
        using var box = new Box(); using var s = new FakeServer((_, _) => Status0);
        var e = new Engine(box.NewStore());
        e.Registry.Upsert("tasmota-aabbcc001122", name: "Old name", ip: "10.0.0.77", tasmota: true);
        var d = await e.Add("", "", $"127.0.0.1:{s.Port}", "");
        Assert.Single(e.Registry.Devices);
        Assert.Equal(("tasmota-aabbcc001122", "Test heater", "Tasmota 14.2.0(tasmota)", "on", "127.0.0.1"), (d.Id, d.Name, d.Model, d.Switch, d.Ip));
        Assert.Equal((1500, 229, 6.55, 1510, 60, 0.99, 12.5), (d.Power, d.Voltage, d.Current, d.Apparent, d.Reactive, d.PowerFactor, d.MeterTotal));
    }

    [Fact] public async Task Tasmota_without_a_meter_says_what_to_do()
    {
        using var box = new Box(); using var s = new FakeServer((_, _) => """{"StatusNET":{"Mac":"AA:BB:CC:00:11:22"},"StatusSNS":{}}""");
        var d = await new Engine(box.NewStore()).Add("", "Mine", $"127.0.0.1:{s.Port}", "");
        Assert.Contains("Sonoff Pow R2 (43)", d.LastError); Assert.Equal("Mine", d.Name);
    }

    [Fact] public async Task The_Tasmota_password_only_goes_where_it_is_asked_for()
    {
        using var box = new Box(); var store = box.NewStore(); store.Secrets.TasmotaPassword = "p&ss word";
        using var router = new FakeServer((_, _) => "<html>a router</html>");
        using var locked = new FakeServer((r, _) => r.QueryString["password"] == "p&ss word" && r.QueryString["user"] == "admin" ? Status0 : """{"WARNING":"Need user=<username>&password=<password>"}""");
        var e = new Engine(store);
        await Assert.ThrowsAsync<UserError>(() => e.Add("", "", $"127.0.0.1:{router.Port}", ""));
        Assert.DoesNotContain(router.Seen, r => r.Query.Contains("password"));
        Assert.Equal(1500, (await e.Add("", "", $"127.0.0.1:{locked.Port}", "")).Power);
        int before = locked.Seen.Count;
        await e.Tasmota.Poll(e.Registry.Devices[0], 1);
        Assert.Equal(before + 1, locked.Seen.Count);   // it doesn't have to ask every time
        store.Secrets.TasmotaPassword = "";
        Assert.Contains("web password", (await Assert.ThrowsAsync<UserError>(() => e.Add("", "", $"127.0.0.1:{locked.Port}", ""))).Message);
    }

    [Fact] public async Task Tasmota_switches_and_a_silent_one_is_offline()
    {
        using var box = new Box(); var s = new FakeServer((r, _) => r.QueryString["cmnd"] == "Power Off" ? """{"POWER":"OFF"}""" : Status0);
        var e = new Engine(box.NewStore());
        var d = await e.Add("", "", $"127.0.0.1:{s.Port}", "");
        Assert.Equal("via Tasmota", await e.Switch(d, false)); Assert.Equal("off", d.Switch);
        s.Dispose();
        await e.Tasmota.Poll(d, 1);
        Assert.False(d.IsLive); Assert.Contains("isn't answering", d.LastError);
        await Assert.ThrowsAsync<UserError>(() => e.Switch(d, true)); Assert.Equal("off", d.Switch);
    }

    [Fact] public async Task A_scan_lists_what_it_cannot_add_yet()
    {
        using var box = new Box();
        using var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Parse("127.0.0.4"), Device.LanPort); l.Start();
        var e = new Engine(box.NewStore(), new HashSet<string> { "127.0.0.4", "127.0.0.5" });
        await e.Scan();
        Assert.Contains("hasn't said who it is", Assert.Single(e.Registry.Candidates).Value);
        Assert.NotNull(e.Lan.LastScan); Assert.False(e.Lan.Scanning);
        e.Registry.Upsert("1000made01", ip: "127.0.0.4");
        Assert.Empty(e.Registry.Candidates);
    }

    [Fact] public void Neighbours_are_this_network_only()
    {
        var n = Lan.Neighbours("192.168.7.20").ToList();
        Assert.Equal((254, "192.168.7.1", "192.168.7.254"), (n.Count, n[0], n[^1]));
        Assert.Empty(Lan.Neighbours("127.0.0.1"));
    }

    // ---------------- eWeLink cloud ----------------

    static Store Account(Box box, string? token = "good")
    {
        var s = box.NewStore();
        (s.Secrets.AppId, s.Secrets.AppSecret, s.Secrets.AccessToken, s.Secrets.RefreshToken) = ("made-up-app", "made-up-secret", token, "renew");
        return s;
    }
    static Cloud NewCloud(Store s, Registry r, FakeServer server) => new(s, r, (d, v, from) => d.Take(v, from, out _), region => $"http://127.0.0.1:{server.Port}/{region}");
    const string Things = """{"error":0,"data":{"thingList":[{"itemData":{"deviceid":"1000made01","name":"Geyser","devicekey":"key-1","online":true,"extra":{"uiid":32},"params":{"switch":"on","power":"100.00","voltage":"230.00","current":"0.50"}}},{"itemData":{"deviceid":"1000made02","name":"Plain switch","extra":{"uiid":1},"params":{"switch":"on"}}},{"itemData":{"deviceid":"1000made03","name":"Pool","devicekey":"key-3","online":false,"extra":{"uiid":32}}}]}}""";

    [Fact] public void Signs_as_eWeLink_asks()
    {
        using var box = new Box(); var s = Account(box);
        Assert.Equal(Vectors.Signature, new Cloud(s, new Registry(s), (_, _, _) => { }).Sign("made-up-app_1700000000000"));
    }

    [Fact] public async Task Sync_takes_metering_devices_with_names_and_keys()
    {
        using var box = new Box(); using var s = new FakeServer((_, _) => Things);
        var store = Account(box); var r = new Registry(store);
        await NewCloud(store, r, s).Sync();
        Assert.Equal(["Geyser", "Pool"], r.Devices.Select(d => d.Name));
        Assert.Equal(("key-1", 100, "cloud"), (r.Devices[0].DeviceKey, r.Devices[0].Power, r.Devices[0].Source));
        Assert.Contains("offline", r.Devices[1].LastError);
        Assert.Equal("Bearer good", s.Seen[0].Auth);
        Assert.DoesNotContain("key-1", File.ReadAllText(store.PathOf("devices.json")));
        Assert.Equal("key-1", new Registry(box.NewStore()).Find("1000made01")!.DeviceKey);
    }

    [Fact] public async Task Sync_leaves_live_LAN_readings_alone()
    {
        using var box = new Box(); using var s = new FakeServer((_, _) => Things);
        var store = Account(box); var r = new Registry(store);
        var d = r.Upsert("1000made01"); d.Take(new() { ["power"] = "2000" }, "lan", out _);
        await NewCloud(store, r, s).Sync();
        Assert.Equal((2000, "lan", 1, "Geyser", "key-1"), (d.Power, d.Source, d.Samples, d.Name, d.DeviceKey));
        box.T += 60; await NewCloud(store, r, s).Sync();
        Assert.Equal((100, "cloud"), (d.Power, d.Source));
    }

    [Fact] public async Task An_old_token_is_renewed_once_and_kept()
    {
        using var box = new Box();
        using var s = new FakeServer((q, _) => q.Url!.AbsolutePath.EndsWith("/refresh") ? """{"error":0,"data":{"at":"new","rt":"renew2"}}"""
            : q.Headers["Authorization"] == "Bearer new" ? Things : """{"error":401,"msg":"expired"}""");
        var store = Account(box, "old"); var c = NewCloud(store, new Registry(store), s);
        await Task.WhenAll(c.Sync(), c.Sync());
        Assert.Single(s.Seen, r => r.Path.EndsWith("/refresh"));
        Assert.Equal(("new", "renew2"), (box.NewStore().Secrets.AccessToken, box.NewStore().Secrets.RefreshToken));
    }

    [Fact] public async Task A_refused_renewal_signs_out()
    {
        using var box = new Box(); using var s = new FakeServer((_, _) => """{"error":401,"msg":"no"}""");
        var store = Account(box); var c = NewCloud(store, new Registry(store), s);
        await Assert.ThrowsAsync<UserError>(c.Sync);
        Assert.False(c.SignedIn); Assert.Null(box.NewStore().Secrets.RefreshToken);
    }

    [Fact] public async Task The_call_limit_pauses_the_cloud()
    {
        using var box = new Box(); using var s = new FakeServer((_, _) => """{"error":412,"msg":"invoke too much"}""");
        var store = Account(box); var c = NewCloud(store, new Registry(store), s);
        await c.Tick(); await c.Tick(); box.T += 500; await c.Tick();
        Assert.Single(s.Seen); Assert.Contains("paused", c.Status);
        box.T += 101; await c.Tick();
        Assert.Equal(2, s.Seen.Count);
        box.T += 1100; await c.Tick(); Assert.Equal(2, s.Seen.Count);   // twice as long this time
    }

    [Fact] public async Task Asks_for_streaming_then_reads_the_cloud_only_when_the_LAN_stays_silent()
    {
        using var box = new Box();
        using var s = new FakeServer((q, _) => q.Url!.AbsolutePath.EndsWith("/thing") ? Things : q.HttpMethod == "POST" ? """{"error":0,"data":{}}""" : """{"error":0,"data":{"params":{"switch":"off","power":"7"}}}""");
        var store = Account(box); var r = new Registry(store); var c = NewCloud(store, r, s);
        r.Upsert("1000made03", key: "key-3");
        await c.Tick();
        Assert.Equal(2, s.Seen.Count(q => q.Body.Contains("\"uiActive\":60")));
        r.Find("1000made01")!.Take(new() { ["power"] = "5" }, "lan", out _);
        box.T += 21; r.Find("1000made01")!.Take(new() { ["power"] = "6" }, "lan", out _);
        await c.Tick();
        var read = Assert.Single(s.Seen, q => q.Path.EndsWith("/status") && q.Method == "GET");
        Assert.Contains("id=1000made03", read.Query);
        Assert.Equal((6, 7), (r.Find("1000made01")!.Power, r.Find("1000made03")!.Power));
    }

    [Fact] public async Task Signing_in_goes_through_the_browser_and_back()
    {
        using var box = new Box();
        using var s = new FakeServer((_, _) => """{"error":0,"data":{"accessToken":"A","refreshToken":"R"}}""");
        var store = Account(box, null); store.Secrets.RedirectUrl = "http://127.0.0.1:18765/oauth/callback";
        var c = NewCloud(store, new Registry(store), s);
        string state = c.SignInPage().Split("state=")[1].Split('&')[0];
        await Assert.ThrowsAsync<UserError>(() => c.FinishSignIn("code", "eu", "someone-elses-state"));
        await Assert.ThrowsAsync<UserError>(() => c.FinishSignIn("code", "evil.example/", state));
        state = c.SignInPage().Split("state=")[1].Split('&')[0];
        using (var l = new SignInListener(store.Secrets.RedirectUrl))
        {
            var wait = l.Wait(q => c.FinishSignIn(q["code"], q.GetValueOrDefault("region"), q.GetValueOrDefault("state")), new CancellationTokenSource(10000).Token);
            using var browser = new HttpClient();
            Assert.Equal(404, (int)(await browser.GetAsync("http://127.0.0.1:18765/favicon.ico")).StatusCode);
            Assert.Contains("is connected", await browser.GetStringAsync($"http://127.0.0.1:18765/oauth/callback?code=abc&region=us&state={state}"));
            await wait;
        }
        Assert.Equal(("A", "us"), (store.Secrets.AccessToken, store.Secrets.Region));
        var (_, path, _, body, auth) = Assert.Single(s.Seen);
        Assert.Equal("/us/v2/user/oauth/token", path); Assert.Equal("Sign " + c.Sign(body), auth);
    }

    [Theory, InlineData("http://0.0.0.0:8765/x"), InlineData("https://127.0.0.1/x"), InlineData("http://example.com:8765/"), InlineData("rubbish")]
    public void Sign_in_only_comes_back_to_this_computer(string url) => Assert.Throws<UserError>(() => SignInListener.Check(url));
}
