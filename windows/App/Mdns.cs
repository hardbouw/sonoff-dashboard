using System.Net;
using System.Runtime.InteropServices;

namespace SonoffDashboard;

/// Listens for Sonoff devices with Windows' own mDNS service (dnsapi.dll). That service already has
/// its firewall rule, so this app needs none and Windows asks no questions.
/// Stock devices push every reading as a new TXT record, so each instance that is found gets its own
/// standing TXT query. `Heard` is raised on a worker thread.
public sealed class Mdns : IDisposable
{
    public const string ServiceType = "_ewelink._tcp.local";
    const ushort TypeA = 1, TypePtr = 12, TypeTxt = 16, TypeSrv = 33;

    public event Action<Announcement>? Heard;

    [StructLayout(LayoutKind.Sequential)]
    struct Request
    {
        public uint Version, RefCount;
        public nint Query;
        public ushort QueryType;
        public ulong QueryOptions;
        public uint InterfaceIndex;
        public nint Callback, Context;
        public int AnswerReceived;
        public uint ResendCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Result { public uint Version; public int Status; public ulong Options; public nint Records; public nint Reserved; }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate void QueryCallback(nint context, nint handle, nint result);

    [DllImport("dnsapi.dll")] static extern int DnsStartMulticastQuery(ref Request request, nint handle);
    [DllImport("dnsapi.dll")] static extern int DnsStopMulticastQuery(nint handle);
    [DllImport("dnsapi.dll")] static extern void DnsFree(nint data, int type);

    sealed record Standing(nint Handle, nint Name);

    readonly object gate = new();
    readonly QueryCallback callback;       // kept alive for as long as Windows can call it
    readonly Dictionary<string, Standing> queries = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, (string Host, int Port)> services = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, string> hosts = new(StringComparer.OrdinalIgnoreCase);
    bool stopped;

    public Mdns() => callback = OnResult;

    /// Returns a Windows error number, 0 when it is listening.
    public int Start()
    {
        try { return Ask(ServiceType, TypePtr); }
        catch (EntryPointNotFoundException) { return 50; }   // Windows 10 before version 2004: "not supported"
    }

    int Ask(string name, ushort type)
    {
        lock (gate)
        {
            if (stopped || queries.ContainsKey(name)) return 0;
            var handle = Marshal.AllocHGlobal(1024);   // MDNS_QUERY_HANDLE is about 550 bytes
            Marshal.Copy(new byte[1024], 0, handle, 1024);
            var text = Marshal.StringToHGlobalUni(name);
            var request = new Request { Version = 1, Query = text, QueryType = type, Callback = Marshal.GetFunctionPointerForDelegate(callback) };
            int error = DnsStartMulticastQuery(ref request, handle);
            if (error != 0) { Marshal.FreeHGlobal(handle); Marshal.FreeHGlobal(text); return error; }
            queries[name] = new(handle, text);
            return 0;
        }
    }

    void OnResult(nint context, nint handle, nint result)
    {
        try
        {
            var r = Marshal.PtrToStructure<Result>(result);
            if (r.Records == 0) return;
            var texts = new List<(string Name, Dictionary<string, string> Txt)>();
            var found = new List<string>();
            lock (gate)
            {
                if (stopped) return;
                for (var p = r.Records; p != 0; p = Marshal.ReadIntPtr(p))
                {
                    string name = Text(Marshal.ReadIntPtr(p, 8));
                    nint data = p + 32;
                    switch ((ushort)Marshal.ReadInt16(p, 16))
                    {
                        case TypePtr when name.Equals(ServiceType, StringComparison.OrdinalIgnoreCase): found.Add(Text(Marshal.ReadIntPtr(data))); break;
                        case TypeSrv: services[name] = (Text(Marshal.ReadIntPtr(data)), (ushort)Marshal.ReadInt16(data, 12)); break;
                        case TypeA: hosts[name] = new IPAddress((uint)Marshal.ReadInt32(data)).ToString(); break;
                        case TypeTxt: texts.Add((name, ReadTxt(data))); break;
                    }
                }
            }
            DnsFree(r.Records, 1);
            foreach (var name in found.Concat(texts.Select(t => t.Name)).Where(IsOurs)) { Ask(name, TypeTxt); FindService(name); }
            foreach (var (name, txt) in texts.Where(t => IsOurs(t.Name)))
            {
                var (ip, port) = Where(name);
                Heard?.Invoke(new(name, txt, ip, port));
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException) { Failed?.Invoke(e); }   // never throw into Windows
    }

    public event Action<Exception>? Failed;

    readonly HashSet<string> finding = [];

    /// An announcement without an SRV record says nothing about where the device is: ask Windows.
    void FindService(string name)
    {
        lock (gate) { if (services.ContainsKey(name) || !finding.Add(name)) return; }
        _ = Task.Run(async () =>
        {
            await Task.Delay(300);   // it may still follow in its own packet
            bool known;
            lock (gate) known = services.ContainsKey(name);
            if (!known) Query(name, TypeSrv);
            lock (gate) finding.Remove(name);
        });
    }

    [DllImport("dnsapi.dll", CharSet = CharSet.Unicode, EntryPoint = "DnsQuery_W")]
    static extern int DnsQuery(string name, ushort type, uint options, nint extra, out nint records, nint reserved);

    void Query(string name, ushort type)
    {
        if (DnsQuery(name, type, 0, 0, out var records, 0) != 0 || records == 0) return;
        lock (gate)
            for (var p = records; p != 0; p = Marshal.ReadIntPtr(p))
            {
                string n = Text(Marshal.ReadIntPtr(p, 8));
                ushort t = (ushort)Marshal.ReadInt16(p, 16);
                if (t == TypeSrv) services[n] = (Text(Marshal.ReadIntPtr(p, 32)), (ushort)Marshal.ReadInt16(p, 44));
                else if (t == TypeA) hosts[n] = new IPAddress((uint)Marshal.ReadInt32(p, 32)).ToString();
            }
        DnsFree(records, 1);
    }

    (string? Ip, int Port) Where(string instance)
    {
        (string Host, int Port) s;
        lock (gate)
        {
            if (!services.TryGetValue(instance, out s)) return (null, 0);
            if (hosts.TryGetValue(s.Host, out var ip)) return (ip, s.Port);
        }
        Query(s.Host, TypeA);
        lock (gate) return (hosts.GetValueOrDefault(s.Host), s.Port);
    }

    static bool IsOurs(string name) => name.EndsWith("." + ServiceType, StringComparison.OrdinalIgnoreCase);
    static string Text(nint p) => Marshal.PtrToStringUni(p) ?? "";

    static Dictionary<string, string> ReadTxt(nint data)
    {
        var txt = new Dictionary<string, string>();
        int n = Marshal.ReadInt32(data);
        for (int i = 0; i < n; i++)
        {
            string s = Text(Marshal.ReadIntPtr(data, 8 + i * 8));
            int eq = s.IndexOf('=');
            if (eq > 0) txt.TryAdd(s[..eq], s[(eq + 1)..]);
        }
        return txt;
    }

    public void Dispose()
    {
        List<Standing> all;
        lock (gate) { if (stopped) return; stopped = true; all = [.. queries.Values]; queries.Clear(); }
        foreach (var q in all) { DnsStopMulticastQuery(q.Handle); Marshal.FreeHGlobal(q.Handle); Marshal.FreeHGlobal(q.Name); }
    }
}
