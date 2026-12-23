using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace SonoffDashboard;

/// Unix time in seconds. Tests replace Now.
public static class Clock
{
    public static Func<double> Now = () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
    public static DateTime Local(double t) => DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Round(t * 1000)).LocalDateTime;
    public static double Unix(DateTime local) => new DateTimeOffset(local).ToUnixTimeMilliseconds() / 1000.0;
    public static DateTime Today => Local(Now()).Date;
}

/// A message meant for the user.
public sealed class UserError(string message) : Exception(message);

public static partial class Json
{
    /// A number that may arrive as text ("230.10"), as eWeLink sends it.
    public static double? Number(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        double d;
        if (v.TryGetValue<string>(out var s)) { if (!double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) return null; }
        else if (v.TryGetValue<bool>(out _)) return null;
        else if (!double.TryParse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out d)) return null;
        return double.IsFinite(d) ? d : null;
    }

    public static string? Text(JsonNode? n) => n is JsonValue v ? v.TryGetValue<string>(out var s) ? s : v.ToJsonString() : null;
    public static JsonObject? Object(JsonNode? n) => n as JsonObject;

    public static JsonObject Parse(string text)
    {
        try { return JsonNode.Parse(text) as JsonObject ?? throw new FormatException("the answer isn't a JSON object"); }
        catch (System.Text.Json.JsonException) { throw new FormatException("the answer isn't JSON"); }
    }

    /// Ids come from the network and become folder names, so nothing but plain characters is let through.
    public static bool IsDeviceId(string? id) => id != null && DeviceId().IsMatch(id);
    [GeneratedRegex(@"\A[A-Za-z0-9_-]{1,64}\z")] private static partial Regex DeviceId();
}

public static class Files
{
    /// Written next to the file and then swapped in, so a crash can't leave half a file.
    public static void Write(string path, byte[] data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + ".tmp";
        File.WriteAllBytes(tmp, data);
        File.Move(tmp, path, true);
    }
    public static void Write(string path, string text) => Write(path, System.Text.Encoding.UTF8.GetBytes(text));

    /// Reads a file with `parse`. One that can't be read is kept under another name, never overwritten.
    public static T? Read<T>(string path, Func<byte[], T> parse) where T : class
    {
        if (!File.Exists(path)) return null;
        try { return parse(File.ReadAllBytes(path)); }
        catch (Exception e) when (e is not (IOException or UnauthorizedAccessException))
        {
            Log.Write($"{Path.GetFileName(path)} can't be read ({e.Message}); kept as a copy");
            File.Move(path, $"{path}.unreadable-{DateTime.Now:yyyyMMdd-HHmmss}", true);
            return null;
        }
    }
}

public static class Log
{
    static readonly object Gate = new();
    public static string? File;
    public static void Write(string line)
    {
        if (File == null) return;
        lock (Gate)
            try
            {
                if (new FileInfo(File) is { Exists: true, Length: > 1_000_000 }) System.IO.File.Move(File, File + ".old", true);
                System.IO.File.AppendAllText(File, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line}\r\n");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
