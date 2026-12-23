using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace SonoffDashboard;

/// Encrypted for this Windows user on this computer (DPAPI).
sealed class Dpapi : ISecretBox
{
    static readonly byte[] Purpose = "Sonoff Dashboard"u8.ToArray();
    public byte[] Protect(byte[] data) => ProtectedData.Protect(data, Purpose, DataProtectionScope.CurrentUser);
    public byte[] Unprotect(byte[] data) => ProtectedData.Unprotect(data, Purpose, DataProtectionScope.CurrentUser);
}

static class StartWithWindows
{
    const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run", Name = "Sonoff Dashboard";
    static string Command => $"\"{Environment.ProcessPath}\" --background";

    public static bool IsOn { get { using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(Key); return k?.GetValue(Name) is string s && s.Equals(Command, StringComparison.OrdinalIgnoreCase); } }

    public static void Set(bool on)
    {
        using var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(Key);
        if (on) k.SetValue(Name, Command); else k.DeleteValue(Name, false);
    }
}

static class Shell
{
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] public static extern bool AllowSetForegroundWindow(int process);

    /// Opens a web page in the user's own browser.
    public static void Open(string url)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true })?.Dispose(); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or FileNotFoundException) { throw new UserError("Windows couldn't open your browser."); }
    }
}
