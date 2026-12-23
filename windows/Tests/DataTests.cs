using System.Text.Json.Nodes;
using SonoffDashboard;
using Xunit;

public class DataTests
{
    sealed class Box : Sandbox;
    static JsonObject V(double p, double v, double i) => new() { ["power"] = p, ["voltage"] = v, ["current"] = i };

    [Fact] public void Readings_give_peaks_surge_and_energy()
    {
        using var box = new Box(); var d = new Device("x1");
        d.Take(V(100, 230, 1), "lan", out _);
        box.T += 60; var used = d.Take(V(300, 225, 4), "lan", out _);
        Assert.Equal(200 * 60 / 3600.0, used!.Value.Wh, 6);
        box.T += 60; d.Take(V(50, 240, 0.5), "lan", out _);
        Assert.Equal((300, 4, 3, 225, 240, 3), (d.PeakPower, d.PeakCurrent, d.Surge, d.MinVoltage, d.MaxVoltage, d.Samples));
        Assert.Equal(120, d.Apparent); Assert.Equal(50 / 120.0, d.PowerFactor!.Value, 6);
        double before = d.EnergyWh;
        box.T += 301; Assert.Null(d.Take(V(1000, 230, 5), "lan", out _));   // too long ago to count
        Assert.Equal(before, d.EnergyWh);
        box.T += 900; d.Take(V(1, 230, 1), "lan", out _);
        Assert.Equal(2, d.History.Count);   // 15 minutes
        d.ResetStats(); Assert.Null(d.PeakPower); Assert.Equal(0, d.EnergyWh);
        box.T += 301; Assert.False(d.IsLive);
    }

    [Fact] public void A_switch_message_alone_is_not_a_reading()
    {
        using var box = new Box(); var d = new Device("x1");
        d.Take(new() { ["switch"] = "off" }, "lan", out bool logged);
        Assert.False(logged); Assert.Equal(("off", 0), (d.Switch, d.Samples));
    }

    [Fact] public void Energy_across_midnight_is_shared_between_the_days()
    {
        using var box = new Box(); var log = new EnergyLog(Path.Combine(box.Folder, "e.json"));
        double midnight = Clock.Unix(new DateTime(2026, 6, 10));
        log.Add("x", midnight - 60, midnight + 180, 8);
        var days = log.Days("x", 3);
        Assert.Equal([null, 0.002, 0.006], days.Select(d => d.Kwh));
        Assert.Equal(180 / 3600.0, days[2].Hours, 6);
        log.Save();
        Assert.Equal(0.006, new EnergyLog(Path.Combine(box.Folder, "e.json")).Today("x").Kwh);
    }

    [Fact] public void Imports_the_eWeLink_apps_history()
    {
        using var box = new Box(); var log = new EnergyLog(Path.Combine(box.Folder, "e.json"));
        var r = log.Import("x", "\ufeffDate,kWh,Cost\r\n2026/06/07,0,0\r\n2026/06/08,2.5,1\r\n2026/06/09,3,1\r\ntotal,5.5,2\r\n2026/06/10,1,0\r\n");
        Assert.Equal((3, new DateOnly(2026, 6, 8), 6.5), (r.Days, r.First!.Value, r.Kwh));
        Assert.Equal([null, 2.5, 3, 1], log.Days("x", 4).Select(d => d.Kwh));
        log.Add("x", box.T - 3600, box.T, 1500);
        Assert.Equal((1.5, false), (log.Today("x").Kwh, log.Today("x").FromApp));   // today: the higher
        Assert.Throws<UserError>(() => log.Import("x", "hello,world"));
        Assert.Throws<UserError>(() => log.Import("x", "2026/06/08,99999"));
        Assert.Throws<UserError>(() => log.Import("x", "Date,kWh"));
    }

    [Fact] public void Old_days_are_dropped_and_a_broken_file_is_kept_aside()
    {
        using var box = new Box(); string path = Path.Combine(box.Folder, "e.json");
        File.WriteAllText(path, """{"x":{"2024-01-01":{"wh":5,"sec":5},"2026-06-09":{"wh":1000,"sec":86400}}}""");   // as the Mac version writes it
        var log = new EnergyLog(path); Assert.Equal(1, log.Days("x", 2)[0].Kwh);
        log.Add("x", box.T - 1, box.T, 1); log.Save();
        Assert.DoesNotContain("2024", File.ReadAllText(path));
        File.WriteAllText(path, "{broken");
        Assert.Null(new EnergyLog(path).Today("x").Kwh);
        Assert.Single(Directory.GetFiles(box.Folder, "*unreadable*"));
    }

    [Fact] public void Readings_are_written_and_fill_the_chart_again()
    {
        using var box = new Box(); var store = box.NewStore(); var e = new Engine(store);
        var d = e.Registry.Upsert("x1", key: "k");
        for (int i = 0; i < 40; i++) { box.T += 60; e.Take(d, V(100 + i, 230.25, 0.5), "lan"); }
        e.Stop();
        string csv = File.ReadAllText(Path.Combine(box.Folder, "readings", "x1", "2026-06.csv"));
        Assert.StartsWith("time,unix,power_w,voltage_v,current_a,switch,source\n2026-06-10 12:01:00,", csv);
        Assert.Contains(",139,230.25,0.5,,lan\n", csv);
        var again = new Engine(box.NewStore()).Registry.Find("x1")!;
        Assert.Equal(16, again.History.Count); Assert.Equal(139, again.History[^1].Power);
        Assert.Equal(d.EnergyWh / 1000, new Engine(box.NewStore()).Energy.Today("x1").Kwh!.Value, 9);
    }

    [Fact] public void Settings_survive_and_bad_values_fall_back()
    {
        using var box = new Box(); var s = box.NewStore();
        s.Settings.Title = "Home"; s.Settings.Values["font_hero"] = 60; s.Settings.Colours["power"] = "#ff0000"; s.Settings.Show("x1", "surge", false);
        s.SaveSettings(); var back = box.NewStore().Settings;
        Assert.Equal(("Home", 60, "#ff0000", false, true), (back.Title, back["font_hero"], back.Colours["power"], back.Shows("x1", "surge"), back.Shows("x1", "live")));
        back = Settings.FromJson(Json.Parse("""{"title":"","font_hero":9999,"theme":"pink","colors":{"power":"red"},"device_features":{"../x":{"live":false}}}"""));
        Assert.Equal((Settings.DefaultTitle, 40, "auto", 0, 0), (back.Title, back["font_hero"], back.Theme, back.Colours.Count, back.Features.Count));
        back.Values["cloud_poll_interval"] = 1; Assert.Contains("between 2 and 300", Assert.Throws<UserError>(back.Check).Message);
    }

    [Fact] public void Secrets_are_only_in_the_protected_file()
    {
        using var box = new Box(); var s = box.NewStore();
        s.Secrets.AppSecret = "made-up-secret"; s.Secrets.AccessToken = "made-up-token"; s.Secrets.TasmotaPassword = "made-up-pass";
        s.SaveSecrets(); s.SaveSettings(); new Registry(s).Upsert("x1", key: "made-up-devicekey");
        foreach (var f in Directory.GetFiles(box.Folder)) Assert.DoesNotContain("made-up", System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(f)));
        Assert.Equal("made-up-token", box.NewStore().Secrets.AccessToken);
    }

    [Fact] public void Devices_from_the_Mac_version_are_read()
    {
        using var box = new Box();
        File.WriteAllText(Path.Combine(box.Folder, "devices.json"), """[{"id":"1000made01","kind":"ewelink","name":"Freezer","ip":"10.0.0.5","port":8081,"devicekey":"k1","uiid":32,"model":null,"locked":true}]""");
        var d = new Registry(box.NewStore()).Find("1000made01")!;
        Assert.Equal(("Freezer", true, "k1", 32, false), (d.Name, d.Locked, d.DeviceKey, d.Uiid, d.IsTasmota));
        Assert.DoesNotContain("k1", File.ReadAllText(Path.Combine(box.Folder, "devices.json")));
        Assert.Equal("k1", new Registry(box.NewStore()).Find("1000made01")!.DeviceKey);
    }

    [Fact] public async Task The_demo_switches_and_is_never_saved()
    {
        using var box = new Box(); var e = new Engine(box.NewStore()); e.ShowDemo(true);
        var d = e.Registry.Find(Demo.Id)!; var demo = new Demo(new Random(1));
        e.Take(d, demo.Next(true), "demo"); Assert.InRange(d.Power!.Value, 90, 2300);
        await e.Switch(d, false); e.Take(d, demo.Next(false), "demo"); Assert.Equal((0, "off"), (d.Power, d.Switch));
        e.Registry.Upsert("x1"); e.Stop();
        Assert.DoesNotContain("demo", File.ReadAllText(Path.Combine(box.Folder, "devices.json")));
        Assert.False(Directory.Exists(Path.Combine(box.Folder, "readings", Demo.Id)));
        e.ShowDemo(false); Assert.Null(e.Registry.Find(Demo.Id));
    }
}
