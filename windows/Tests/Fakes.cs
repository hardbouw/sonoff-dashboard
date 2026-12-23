using System.Net;
using System.Net.Sockets;
using System.Text;
using SonoffDashboard;

[assembly: Xunit.CollectionBehavior(DisableTestParallelization = true)]   // the clock is shared

/// Not encryption: only shows whether something went through the box.
sealed class FakeBox : ISecretBox
{
    public byte[] Protect(byte[] d) => [.. d.Select(b => (byte)(b ^ 0x5A))];
    public byte[] Unprotect(byte[] d) => Protect(d);
}

/// A clock the test moves, and an empty data folder.
abstract class Sandbox : IDisposable
{
    public double T = Clock.Unix(new DateTime(2026, 6, 10, 12, 0, 0));
    public readonly string Folder = Directory.CreateTempSubdirectory("sonoff").FullName;
    readonly Func<double> real = Clock.Now;
    protected Sandbox() => Clock.Now = () => T;
    public Store NewStore() => new(Folder, new FakeBox());
    public virtual void Dispose() { Clock.Now = real; Directory.Delete(Folder, true); }
}

/// A small web server on 127.0.0.1 standing in for a device or for eWeLink.
sealed class FakeServer : IDisposable
{
    readonly HttpListener listener = new();
    public readonly int Port;
    public readonly List<(string Method, string Path, string Query, string Body, string? Auth)> Seen = [];

    public FakeServer(Func<HttpListenerRequest, string, string> answer)
    {
        using (var s = new TcpListener(IPAddress.Loopback, 0)) { s.Start(); Port = ((IPEndPoint)s.LocalEndpoint).Port; }
        listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
        listener.Start();
        _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    var c = await listener.GetContextAsync();
                    string body = await new StreamReader(c.Request.InputStream).ReadToEndAsync();
                    lock (Seen) Seen.Add((c.Request.HttpMethod, c.Request.Url!.AbsolutePath, WebUtility.UrlDecode(c.Request.Url.Query), body, c.Request.Headers["Authorization"]));
                    var b = Encoding.UTF8.GetBytes(answer(c.Request, body));
                    c.Response.OutputStream.Write(b);
                    c.Response.Close();
                }
            }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException) { }
        });
    }
    public void Dispose() => listener.Close();
}
