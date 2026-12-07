using System.Globalization;

namespace Tethra.App;

/// <summary>Command-line options (mostly for testing and measurement).</summary>
public sealed record AppOptions(string? Host, int Port, string? StatsLog, bool Fullscreen, bool ShowStats, bool NoHwDecode)
{
    public static AppOptions Parse(string[] args)
    {
        string? Get(string key)
        {
            var i = Array.FindIndex(args, a => string.Equals(a, key, StringComparison.OrdinalIgnoreCase));
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }
        bool Has(string key) => args.Any(a => string.Equals(a, key, StringComparison.OrdinalIgnoreCase));

        string? host = null; // null = find phones over USB (adb)
        var port = Protocol.ProtocolConstants.DefaultPort;
        if (Get("--connect") is { } ep)
        {
            var parts = ep.Split(':');
            host = parts[0];
            if (parts.Length > 1) port = int.Parse(parts[1], CultureInfo.InvariantCulture);
        }
        return new AppOptions(host, port, Get("--stats-log"), Has("--fullscreen"), Has("--stats"), Has("--no-hw-decode"));
    }
}
