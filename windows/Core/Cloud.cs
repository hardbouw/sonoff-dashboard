using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace SonoffDashboard;

/// The eWeLink (CoolKit) Open API v2, with the user's own OAuth2.0 app from dev.ewelink.cc. It supplies the
/// devices' names and keys, asks a POWR2 to stream readings over the LAN, and is the fallback for both
/// readings and switching.
public sealed class Cloud
{
    // The free developer tier allows about 50,000 calls a month; above that eWeLink stops answering (error 412)
    // and the devices stop streaming. This stays well under it, spread over the day.
    public const int DailyBudget = 1500;
    public const double StreamSeconds = 60, AskEvery = 180, BackoffLow = 600, BackoffHigh = 3600;

    readonly Store store;
    readonly Registry registry;
    readonly Action<Device, JsonObject, string> take;
    readonly Func<string, string> server;
    readonly string signInPage = "https://c2ccdn.coolkit.cc/oauth/index.html";
    readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 10_000_000 };
    readonly Dictionary<string, double> states = [], lastAsked = [], lastRead = [];
    readonly SemaphoreSlim refreshing = new(1);
    DateTime callsDay = Clock.Today;
    double blockedUntil, backoff, lastSync, nextRound;

    public bool SyncNow;
    public int CallsToday { get; private set; }
    public string Status { get; private set; } = "";
    Secrets Keys => store.Secrets;
    public bool Enabled => Keys.AppId != "" && Keys.AppSecret != "";
    public bool SignedIn => !string.IsNullOrEmpty(Keys.AccessToken);
    string Region => string.IsNullOrEmpty(Keys.Region) ? "eu" : Keys.Region;

    /// `server` gives the address for a region; only the tests replace it.
    public Cloud(Store store, Registry registry, Action<Device, JsonObject, string> take, Func<string, string>? server = null)
    {
        (this.store, this.registry, this.take) = (store, registry, take);
        this.server = server ?? (region => $"https://{region}-apia.coolkit.cc");
        if (server != null) signInPage = server(Region) + "/oauth/index.html";
        ResetStatus();
    }

    public void ResetStatus() => Status = !Enabled ? "not set up" : SignedIn ? "signed in" : "not signed in";

    // ---------------- calls ----------------

    public string Sign(string text) => Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(Keys.AppSecret), Encoding.UTF8.GetBytes(text)));

    async Task<JsonObject> Send(HttpMethod method, string url, string? body, string authorization)
    {
        using var m = new HttpRequestMessage(method, url);
        if (body != null) { m.Content = new StringContent(body, Encoding.UTF8); m.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json"); }
        m.Headers.Add("X-CK-Appid", Keys.AppId);
        m.Headers.TryAddWithoutValidation("Authorization", authorization);
        using var r = await http.SendAsync(m);
        return Json.Parse(await r.Content.ReadAsStringAsync());
    }

    static int ErrorOf(JsonObject answer) => (int)(Json.Number(answer["error"]) ?? 0);

    bool BudgetAllows()
    {
        var today = Clock.Today;
        if (today != callsDay) (callsDay, CallsToday) = (today, 0);
        return CallsToday < Math.Min(DailyBudget * (Clock.Now() - Clock.Unix(today)) / 86400 + 60, DailyBudget);
    }

    async Task<JsonObject> Call(HttpMethod method, string path, string? body = null, bool retry = true)
    {
        if (Clock.Now() < blockedUntil) throw new UserError(Status);
        BudgetAllows();   // starts a new day's count
        CallsToday++;
        string token = Keys.AccessToken ?? "";
        var a = await Send(method, server(Region) + path, body, "Bearer " + token);
        int error = ErrorOf(a);
        if (error is 401 or 402 && retry)
        {
            await Refresh(token);
            return await Call(method, path, body, false);
        }
        if (error == 412)
        {
            backoff = Math.Clamp(backoff * 2, BackoffLow, BackoffHigh);
            blockedUntil = Clock.Now() + backoff;
            Status = $"eWeLink's call limit was reached; paused until {Clock.Local(blockedUntil):t}";
            Log.Write("cloud: " + Status);
            throw new UserError(Status);
        }
        if (error != 0) throw new UserError($"eWeLink answered with error {error} {Json.Text(a["msg"])}".Trim());
        backoff = 0;
        return Json.Object(a["data"]) ?? [];
    }

    /// `used` is the token that was refused. When another call has renewed it meanwhile there is nothing to do.
    async Task Refresh(string used)
    {
        await refreshing.WaitAsync();
        try
        {
            if (Keys.AccessToken != used) return;
            var a = await Send(HttpMethod.Post, server(Region) + "/v2/user/refresh", new JsonObject { ["rt"] = Keys.RefreshToken ?? "" }.ToJsonString(), "Bearer " + used);
            if (ErrorOf(a) != 0 || Json.Text(a["data"]?["at"]) is not { } at)
            {
                SignOut("the sign-in has expired; connect your account again");
                throw new UserError("The eWeLink sign-in has expired. Connect your account again.");
            }
            Keys.AccessToken = at;
            Keys.RefreshToken = Json.Text(a["data"]?["rt"]) ?? Keys.RefreshToken;
            store.SaveSecrets();
        }
        finally { refreshing.Release(); }
    }

    // ---------------- sign-in ----------------

    /// eWeLink's own sign-in page. It sends the browser back to the redirect address with a code.
    public string SignInPage()
    {
        string state = Convert.ToHexString(RandomNumberGenerator.GetBytes(12));
        foreach (var old in states.Where(s => Clock.Now() - s.Value > 900).Select(s => s.Key).ToList()) states.Remove(old);
        states[state] = Clock.Now();
        string seq = ((long)(Clock.Now() * 1000)).ToString();
        var q = new (string, string)[]
        {
            ("state", state), ("clientId", Keys.AppId), ("authorization", Sign($"{Keys.AppId}_{seq}")), ("seq", seq), ("redirectUrl", Keys.RedirectUrl),
            ("nonce", RandomNumberGenerator.GetString("abcdefghijklmnopqrstuvwxyz0123456789", 8)), ("grantType", "authorization_code"), ("showQRCode", "false"),
        };
        return signInPage + "?" + string.Join('&', q.Select(p => p.Item1 + "=" + Uri.EscapeDataString(p.Item2)));
    }

    public async Task FinishSignIn(string code, string? region, string? state)
    {
        if (state == null || !states.Remove(state)) throw new UserError("This sign-in wasn't started here, or it took too long. Choose Connect again.");
        // The region becomes part of the server's name, so it must be one of eWeLink's.
        region = string.IsNullOrEmpty(region) ? Region : region;
        if (region is not ("eu" or "us" or "as" or "cn")) throw new UserError("eWeLink sent back an unknown region.");
        string body = new JsonObject { ["grantType"] = "authorization_code", ["code"] = code, ["redirectUrl"] = Keys.RedirectUrl }.ToJsonString();
        var a = await Send(HttpMethod.Post, server(region) + "/v2/user/oauth/token", body, "Sign " + Sign(body));
        if (ErrorOf(a) != 0 || Json.Text(a["data"]?["accessToken"]) is not { } at)
            throw new UserError($"eWeLink didn't accept the sign-in ({ErrorOf(a)} {Json.Text(a["msg"])}).");
        (Keys.AccessToken, Keys.RefreshToken, Keys.Region) = (at, Json.Text(a["data"]?["refreshToken"]), region);
        store.SaveSecrets();
        lastSync = nextRound = blockedUntil = 0;
        lastAsked.Clear();
        Status = "signed in";
    }

    public void SignOut(string status = "not signed in")
    {
        Keys.AccessToken = Keys.RefreshToken = Keys.Region = null;
        store.SaveSecrets();
        Status = status;
    }

    // ---------------- devices ----------------

    /// Every device in the account that measures power, with its name and key.
    public async Task Sync()
    {
        var data = await Call(HttpMethod.Get, "/v2/device/thing?num=0");
        foreach (var item in (data["thingList"] as JsonArray ?? []).Select(t => t?["itemData"]).OfType<JsonObject>())
        {
            var values = Json.Object(item["params"]) ?? [];
            int? uiid = (int?)Json.Number(Json.Object(item["extra"])?["uiid"]);
            if (uiid != 32 && !values.ContainsKey("power")) continue;   // 32 is the POWR2
            if (Json.Text(item["deviceid"]) is not { } id || !Json.IsDeviceId(id)) continue;
            var d = registry.Upsert(id, Json.Text(item["name"]), key: Json.Text(item["devicekey"]), uiid: uiid, model: Json.Text(item["productModel"]));
            // The list holds what the device last told eWeLink, which is older than what the LAN says.
            if (IsLanFresh(d)) continue;
            if (Json.Text(item["online"]) == "true") { take(d, values, "cloud"); d.LastError = null; }
            else { d.Online = false; d.LastError = "eWeLink says this device is offline."; }
        }
    }

    bool IsLanFresh(Device d) => d.Source == "lan" && Clock.Now() - d.LastUpdate < Math.Max(store.Settings["cloud_poll_interval"] * 2, 15);

    public Task Switch(Device d, string state) => Set(d, new JsonObject { ["switch"] = state });

    Task Set(Device d, JsonObject values) =>
        Call(HttpMethod.Post, "/v2/device/thing/status", new JsonObject { ["type"] = 1, ["id"] = d.Id, ["params"] = values }.ToJsonString());

    /// Called every second; does something when the interval has passed.
    public async Task Tick()
    {
        double t = Clock.Now();
        if (!Enabled || !SignedIn || t < blockedUntil || (t < nextRound && !SyncNow)) return;
        int interval = store.Settings["cloud_poll_interval"];
        nextRound = t + interval;
        try
        {
            if ((SyncNow || t - lastSync > store.Settings["name_sync_interval"]) && BudgetAllows())
            {
                SyncNow = false;
                await Sync();
                lastSync = t;
            }
            var ours = registry.Devices.Where(d => d is { IsTasmota: false, IsDemo: false, DeviceKey: not null, Uiid: 32 or null }).ToList();
            foreach (var d in ours)
            {
                t = Clock.Now();
                if (IsLanFresh(d)) continue;
                double asked = lastAsked.GetValueOrDefault(d.Id);
                if (t - asked >= AskEvery && BudgetAllows())
                {
                    // Asks the POWR2 to stream its readings over the LAN for a minute.
                    lastAsked[d.Id] = t;
                    await Set(d, new JsonObject { ["uiActive"] = (int)StreamSeconds });
                }
                else if (t - asked > 20 && t - lastRead.GetValueOrDefault(d.Id) >= AskEvery && BudgetAllows())
                {
                    // Still silent: it can't be reached here, so read it once from the cloud.
                    lastRead[d.Id] = t;
                    var a = await Call(HttpMethod.Get, $"/v2/device/thing/status?type=1&id={d.Id}&params={Uri.EscapeDataString("switch|power|voltage|current")}");
                    take(d, Json.Object(a["params"]) ?? [], "cloud");
                    d.LastError = null;
                }
            }
            Status = $"connected ({Region}), {ours.Count} metering device{(ours.Count == 1 ? "" : "s")}, {CallsToday} of {DailyBudget} calls used today";
        }
        catch (Exception e) when (e is UserError or HttpRequestException or OperationCanceledException or FormatException or IOException)
        {
            if (SignedIn && Clock.Now() >= blockedUntil) Status = e is UserError ? e.Message : "eWeLink can't be reached; trying again soon";
            Log.Write("cloud: " + e.Message);
            nextRound = Clock.Now() + Math.Max(interval, 15);
        }
    }
}
