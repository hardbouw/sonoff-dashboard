namespace SonoffDashboard;

/// The devices that are known, and hosts that look like one but haven't said who they are.
public sealed class Registry
{
    public readonly List<Device> Devices;
    public readonly Dictionary<string, string> Candidates = [];   // ip -> what is known about it
    readonly Store store;

    public Registry(Store store) 
    {
        this.store = store;
        Devices = store.LoadDevices();
        // A file copied from the Mac version has the keys in it: move them to the encrypted one now.
        if (Devices.Any(d => d.DeviceKey != null && !store.Secrets.DeviceKeys.ContainsKey(d.Id))) Save();
    }

    public Device? Find(string id) => Devices.Find(d => d.Id == id);
    public void Save() => store.SaveDevices(Devices);

    /// Adds the device or updates it: what is null stays as it was. Saves only when something changed.
    public Device Upsert(string id, string? name = null, string? ip = null, int? port = null, string? key = null, int? uiid = null, string? model = null, bool tasmota = false)
    {
        if (!Json.IsDeviceId(id)) throw new UserError("That isn't a valid Device ID.");
        var d = Find(id);
        bool changed = d == null;
        if (d == null) { Devices.Add(d = new Device(id)); Log.Write($"added device {id}"); }
        void Set<T>(ref T field, T? value) where T : class { if (!string.IsNullOrEmpty(value as string) && !value.Equals(field)) { field = value!; changed = true; } }
        Set(ref d.Name!, name); Set(ref d.Ip!, ip); Set(ref d.DeviceKey!, key); Set(ref d.Model!, model);
        if (port is > 0 && d.Port != port) { d.Port = port.Value; changed = true; }
        if (uiid != null && d.Uiid != uiid) { d.Uiid = uiid; changed = true; }
        if (tasmota && !d.IsTasmota) { d.IsTasmota = true; changed = true; }
        if (d.Ip != null) Candidates.Remove(d.Ip);
        if (changed && !d.IsDemo) Save();
        return d;
    }

    public void Remove(string id) { Devices.RemoveAll(d => d.Id == id); if (!id.StartsWith("demo", StringComparison.Ordinal)) Save(); }
}
