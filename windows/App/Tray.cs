using System.Windows;
using Forms = System.Windows.Forms;

namespace SonoffDashboard;

/// The icon in the notification area.
sealed class Tray : IDisposable
{
    readonly Forms.NotifyIcon icon;
    readonly MainWindow window;

    public Tray(MainWindow window)
    {
        this.window = window;
        using var s = Application.GetResourceStream(new Uri("pack://application:,,,/SonoffDashboard.ico")).Stream;
        icon = new Forms.NotifyIcon { Icon = new System.Drawing.Icon(s, Forms.SystemInformation.SmallIconSize), Text = "Sonoff Dashboard", Visible = true, ContextMenuStrip = new Forms.ContextMenuStrip() };
        icon.ContextMenuStrip.Items.Add("Open Sonoff Dashboard", null, (_, _) => window.Open());
        icon.ContextMenuStrip.Items.Add(new Forms.ToolStripSeparator());
        icon.ContextMenuStrip.Items.Add("Quit (stops recording)", null, (_, _) => Quit());
        icon.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) window.Open(); };
        icon.BalloonTipClicked += (_, _) => window.Open();
        window.Ticked += Update;
        window.PutAway += Hint;
        Update();
    }

    void Update()
    {
        var live = window.Engine.Registry.Devices.Where(d => d.IsLive && d.Power != null).ToList();
        string text = live.Count == 0 ? "Sonoff Dashboard" : $"Sonoff Dashboard: {live.Sum(d => d.Power):F0} W";
        if (icon.Text != text) icon.Text = text;
    }

    void Hint()
    {
        var store = window.Engine.Store;
        if (store.Settings.TrayHintShown) return;
        store.Settings.TrayHintShown = true;
        store.SaveSettings();
        icon.ShowBalloonTip(8000, "Still recording", "Sonoff Dashboard keeps running here. Right-click the icon to quit; you can change this in Settings.", Forms.ToolTipIcon.None);
    }

    void Quit() { window.Quitting = true; Application.Current.Shutdown(); }

    public void Dispose() { icon.Visible = false; icon.Dispose(); }
}
