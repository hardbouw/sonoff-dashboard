using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SonoffDashboard;

/// Encrypts for this Windows user (DPAPI in the app, a stand-in in the tests).
public interface ISecretBox { byte[] Protect(byte[] data); byte[] Unprotect(byte[] data); }

/// Everything secret, in one encrypted file (secrets.dat): the eWeLink app's keys, the sign-in tokens,
/// the devices' keys and the Tasmota password.
public sealed class Secrets
{
    public string AppId = "", AppSecret = "", RedirectUrl = DefaultRedirect, TasmotaUser = "admin", TasmotaPassword = "";
    public string? AccessToken, RefreshToken, Region;
    public Dictionary<string, string> DeviceKeys = [];
    public const string DefaultRedirect = "http://127.0.0.1:8765/oauth/callback";

    internal JsonObject ToJson() => new()
    {
        ["appid"] = AppId, ["appsecret"] = AppSecret, ["redirect_url"] = RedirectUrl, ["tasmota_user"] = TasmotaUser, ["tasmota_password"] = TasmotaPassword,
        ["at"] = AccessToken, ["rt"] = RefreshToken, ["region"] = Region,
        ["devicekeys"] = new JsonObject(DeviceKeys.Select(k => KeyValuePair.Create(k.Key, (JsonNode?)k.Value))),
    };

    internal static Secrets FromJson(JsonObject o)
    {
        var s = new Secrets
        {
            AppId = Json.Text(o["appid"]) ?? "", AppSecret = Json.Text(o["appsecret"]) ?? "", RedirectUrl = Json.Text(o["redirect_url"]) ?? DefaultRedirect,
            TasmotaUser = Json.Text(o["tasmota_user"]) ?? "admin", TasmotaPassword = Json.Text(o["tasmota_password"]) ?? "",
            AccessToken = Json.Text(o["at"]), RefreshToken = Json.Text(o["rt"]), Region = Json.Text(o["region"]),
        };
        if (o["devicekeys"] is JsonObject keys)
            foreach (var (id, key) in keys)
                if (Json.Text(key) is { } k) s.DeviceKeys[id] = k;
        return s;
    }
}

/// The user's data folder.
public sealed class Store
{
    public readonly string Folder;
    readonly ISecretBox box;
    public Settings Settings;
    public readonly Secrets Secrets;

    static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    public Store(string folder, ISecretBox box)
    {
        Folder = folder; this.box = box;
        Directory.CreateDirectory(folder);
        Settings = Files.Read(PathOf("settings.json"), b => Settings.FromJson(Json.Parse(Encoding.UTF8.GetString(b)))) ?? new Settings();
        Secrets = Files.Read(PathOf("secrets.dat"), b => Secrets.FromJson(Json.Parse(Encoding.UTF8.GetString(box.Unprotect(b))))) ?? new Secrets();
    }

    public string PathOf(string name) => Path.Combine(Folder, name);
    public void SaveSettings() => Files.Write(PathOf("settings.json"), Settings.ToJson().ToJsonString(Indented));
    public void SaveSecrets() => Files.Write(PathOf("secrets.dat"), box.Protect(Encoding.UTF8.GetBytes(Secrets.ToJson().ToJsonString())));

    /// devices.json never holds a device's key; that is in secrets.dat.
    public void SaveDevices(IEnumerable<Device> devices)
    {
        bool keys = false;
        var list = new JsonArray();
        foreach (var d in devices.Where(d => !d.IsDemo))
        {
            list.Add(new JsonObject
            {
                ["id"] = d.Id, ["kind"] = d.IsTasmota ? "tasmota" : "ewelink", ["name"] = d.Name, ["ip"] = d.Ip, ["port"] = d.Port,
                ["uiid"] = d.Uiid, ["model"] = d.Model, ["locked"] = d.Locked,
            });
            if (d.DeviceKey != null && Secrets.DeviceKeys.GetValueOrDefault(d.Id) != d.DeviceKey) { Secrets.DeviceKeys[d.Id] = d.DeviceKey; keys = true; }
        }
        if (keys) SaveSecrets();
        Files.Write(PathOf("devices.json"), list.ToJsonString(Indented));
    }

    public List<Device> LoadDevices()
    {
        var list = Files.Read(PathOf("devices.json"), b => JsonNode.Parse(b) as JsonArray ?? throw new FormatException("not a list")) ?? [];
        var devices = new List<Device>();
        foreach (var o in list.OfType<JsonObject>())
        {
            if (Json.Text(o["id"]) is not { } id || !Json.IsDeviceId(id)) continue;
            devices.Add(new Device(id)
            {
                IsTasmota = Json.Text(o["kind"]) == "tasmota", Name = Json.Text(o["name"]) ?? $"Sonoff {id}", Ip = Json.Text(o["ip"]),
                Port = (int)(Json.Number(o["port"]) ?? Device.LanPort), Uiid = (int?)Json.Number(o["uiid"]), Model = Json.Text(o["model"]),
                Locked = Json.Text(o["locked"]) == "true",
                DeviceKey = Secrets.DeviceKeys.GetValueOrDefault(id) ?? Json.Text(o["devicekey"]),   // the second: a file from the Mac version
            });
        }
        return devices;
    }
}
