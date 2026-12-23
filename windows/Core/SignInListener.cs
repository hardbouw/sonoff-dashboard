using System.Net;
using System.Net.Sockets;
using System.Text;

namespace SonoffDashboard;

/// Waits on 127.0.0.1 for the browser to come back from eWeLink's sign-in page. It is only open while
/// someone is signing in, and only this computer can reach it.
public sealed class SignInListener : IDisposable
{
    readonly TcpListener listener;
    readonly string path;

    public SignInListener(string redirectUrl)
    {
        var u = Check(redirectUrl);
        path = u.AbsolutePath;
        listener = new TcpListener(IPAddress.Loopback, u.Port);
        try { listener.Start(); }
        catch (SocketException) { throw new UserError($"Port {u.Port} is in use by another program. Close it, or change the Redirect URL here and on dev.ewelink.cc."); }
    }

    public static Uri Check(string redirectUrl) =>
        Uri.TryCreate(redirectUrl, UriKind.Absolute, out var u) && u is { Scheme: "http", Host: "127.0.0.1" or "localhost" }
            ? u : throw new UserError("The Redirect URL must start with http://127.0.0.1: and a port number.");

    /// Runs `finish` with the values eWeLink sent back, and tells the browser how it went.
    public async Task Wait(Func<Dictionary<string, string>, Task> finish, CancellationToken stop)
    {
        while (true)
        {
            using var c = await listener.AcceptTcpClientAsync(stop);
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
                limit.CancelAfter(5000);
                var s = c.GetStream();
                var request = await ReadHead(s, limit.Token);
                var first = request.Split('\n')[0].Trim().Split(' ');
                if (first.Length < 2 || first[0] != "GET" || !Uri.TryCreate("http://127.0.0.1" + first[1], UriKind.Absolute, out var u) || u.AbsolutePath != path)
                {
                    await Answer(s, "404 Not Found", "Nothing here", "", stop);
                    continue;
                }
                var values = u.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=', 2))
                    .GroupBy(p => p[0]).ToDictionary(g => g.Key, g => Uri.UnescapeDataString((g.First().ElementAtOrDefault(1) ?? "").Replace('+', ' ')));
                try { await finish(values); }
                catch (Exception e)
                {
                    await Answer(s, "400 Bad Request", "The sign-in didn't work", e is UserError ? e.Message : "eWeLink can't be reached. Try again.", stop);
                    throw;
                }
                await Answer(s, "200 OK", "Your eWeLink account is connected", "You can close this page and go back to Sonoff Dashboard.", stop);
                return;
            }
            catch (Exception e) when (e is IOException || (e is OperationCanceledException && !stop.IsCancellationRequested)) { }   // a browser that hung up
        }
    }

    static async Task<string> ReadHead(NetworkStream s, CancellationToken stop)
    {
        var b = new byte[16384];
        int n = 0;
        while (n < b.Length)
        {
            int r = await s.ReadAsync(b.AsMemory(n), stop);
            if (r == 0) break;
            n += r;
            if (b.AsSpan(0, n).IndexOf("\r\n\r\n"u8) >= 0) break;
        }
        return Encoding.ASCII.GetString(b, 0, n);
    }

    static async Task Answer(NetworkStream s, string status, string title, string text, CancellationToken stop)
    {
        string html = $"<!doctype html><meta charset=utf-8><title>Sonoff Dashboard</title><body style=\"font:16px 'Segoe UI',sans-serif;max-width:32em;margin:15vh auto;padding:0 1em\"><h1 style=\"font-size:1.4em\">{WebUtility.HtmlEncode(title)}</h1><p>{WebUtility.HtmlEncode(text)}";
        var body = Encoding.UTF8.GetBytes(html);
        await s.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n"), stop);
        await s.WriteAsync(body, stop);
        await s.FlushAsync(stop);
    }

    public void Dispose() => listener.Stop();
}
