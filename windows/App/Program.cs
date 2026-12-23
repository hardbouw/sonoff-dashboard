using System.IO;
using System.IO.Pipes;
using System.Windows;

namespace SonoffDashboard;

/// One dashboard per user: a second start brings the running one forward and leaves.
///   --background       start in the notification area, without the window
///   --demo             with the simulated POWR2
///   --only 10.0.0.5,…  look at these addresses only, instead of the whole network
///   --data <folder>    keep the data somewhere else
static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        string? After(string name) { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
        string folder = After("--data") is { } d ? Path.GetFullPath(d) : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Sonoff Dashboard");
        string channel = "SonoffDashboard-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(folder.ToLowerInvariant())))[..16];
        bool background = args.Contains("--background");
        using var one = new Mutex(true, channel, out bool first);
        if (!first) { if (!background) BringForward(channel); return 0; }

        MainWindow? window = null;
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.DispatcherUnhandledException += (_, e) => { Log.Write(e.Exception.ToString()); window?.Say(e.Exception.Message, true); e.Handled = window != null; };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Styles.xaml") });

        Directory.CreateDirectory(folder);
        Log.File = Path.Combine(folder, "log.txt");
        var store = new Store(folder, new Dpapi());
        if (args.Contains("--demo")) store.Settings.Demo = true;
        var only = After("--only")?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToHashSet();
#if TESTHOOKS
        var cloud = Environment.GetEnvironmentVariable("SONOFF_TEST_CLOUD") is { } url ? (Func<string, string>)(_ => url) : null;
#else
        Func<string, string>? cloud = null;
#endif
        var engine = new Engine(store, only, cloud);
        Mdns? mdns = null;
        void Listen()
        {
            mdns?.Dispose();
            mdns = new Mdns();
            mdns.Heard += a => app.Dispatcher.BeginInvoke(() => engine.Lan.Take(a));
            mdns.Failed += e => Log.Write("mDNS: " + e);
            if (mdns.Start() is var error and not 0) Log.Write($"mDNS isn't available (error {error}); the network scan still works");
        }
        engine.NetworkChanged += Listen;
        Tray? tray = null;
        app.Startup += (_, _) =>
        {
            window = new MainWindow(engine);
            app.MainWindow = window;
            tray = new Tray(window);
            if (!background) window.Open();
            engine.Start();
            Listen();
            WaitForOthers(channel, window);
        };
        app.SessionEnding += (_, _) => engine.Stop();
        app.Run();
        tray?.Dispose();
        mdns?.Dispose();
        engine.Stop();
        return 0;
    }

    static void BringForward(string channel)
    {
        try
        {
            using var p = new NamedPipeClientStream(".", channel, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            Shell.AllowSetForegroundWindow(-1);
            p.Connect(3000);
        }
        catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException) { }
    }

    static async void WaitForOthers(string channel, MainWindow window)
    {
        while (true)
            try
            {
                using var p = new NamedPipeServerStream(channel, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await p.WaitForConnectionAsync();
                window.Open();
            }
            catch (IOException) { await Task.Delay(500); }
    }
}
