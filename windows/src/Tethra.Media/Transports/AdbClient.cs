using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Text;

namespace Tethra.Media.Transports;

public sealed record AdbDevice(string Serial, string State, string? Model)
{
    public bool IsReady => State == "device";
}

/// <summary>
/// Minimal client for the adb server's host protocol (127.0.0.1:5037), the same protocol the
/// adb command uses. Opening "localabstract:tethra" on a device gives a direct byte stream to the
/// phone's Tethra service over USB, with no port forwarding to clean up.
/// Protocol: request = 4 hex digits length + ASCII payload; reply = "OKAY" or "FAIL" + 4 hex + message.
/// </summary>
public sealed class AdbClient(string? adbPath)
{
    private const int Port = 5037;

    /// <summary>adb.exe we may start: explicit path, bundled copy, Android SDK, or PATH.</summary>
    public static string? FindAdb()
    {
        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "adb", "adb.exe"),
        };
        if (Environment.GetEnvironmentVariable("ANDROID_HOME") is { Length: > 0 } home)
            candidates.Add(Path.Combine(home, "platform-tools", "adb.exe"));
        candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Android", "Sdk", "platform-tools", "adb.exe"));
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            candidates.Add(Path.Combine(dir.Trim(), "adb.exe"));
        return candidates.FirstOrDefault(File.Exists);
    }

    /// <summary>Makes sure an adb server is running. An existing server (any version) is reused, never killed.</summary>
    public async Task<bool> EnsureServerAsync(CancellationToken ct)
    {
        if (await CanConnectAsync(ct)) return true;
        if (adbPath == null) return false;

        using var p = Process.Start(new ProcessStartInfo(adbPath, "start-server")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        });
        if (p == null) return false;
        await p.WaitForExitAsync(ct);
        return await CanConnectAsync(ct);
    }

    private static async Task<bool> CanConnectAsync(CancellationToken ct)
    {
        try
        {
            using var c = new TcpClient();
            using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
            t.CancelAfter(500);
            await c.ConnectAsync("127.0.0.1", Port, t.Token);
            return true;
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException)
        {
            return false;
        }
    }

    public async Task<IReadOnlyList<AdbDevice>> ListDevicesAsync(CancellationToken ct)
    {
        using var client = await ConnectAsync(ct);
        var s = client.GetStream();
        await SendAsync(s, "host:devices-l", ct);
        await ExpectOkayAsync(s, ct);
        var body = await ReadHexStringAsync(s, ct);

        var list = new List<AdbDevice>();
        foreach (var line in body.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;
            var model = parts.FirstOrDefault(p => p.StartsWith("model:", StringComparison.Ordinal))?[6..].Replace('_', ' ');
            list.Add(new AdbDevice(parts[0], parts[1], model));
        }
        return list;
    }

    /// <summary>Opens a stream to an abstract-namespace socket on the device. Throws if nothing listens there.</summary>
    public async Task<(TcpClient Client, Stream Stream)> OpenLocalAbstractAsync(string serial, string name, CancellationToken ct)
    {
        var client = await ConnectAsync(ct);
        try
        {
            client.NoDelay = true;
            client.ReceiveBufferSize = 1 << 20;
            var s = client.GetStream();
            await SendAsync(s, "host:transport:" + serial, ct);
            await ExpectOkayAsync(s, ct);
            await SendAsync(s, "localabstract:" + name, ct);
            await ExpectOkayAsync(s, ct);
            return (client, s);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static async Task<TcpClient> ConnectAsync(CancellationToken ct)
    {
        var c = new TcpClient { NoDelay = true };
        try
        {
            await c.ConnectAsync("127.0.0.1", Port, ct);
            return c;
        }
        catch
        {
            c.Dispose();
            throw;
        }
    }

    private static Task SendAsync(Stream s, string request, CancellationToken ct)
    {
        var payload = Encoding.ASCII.GetBytes(request);
        var msg = Encoding.ASCII.GetBytes(payload.Length.ToString("x4", CultureInfo.InvariantCulture)).Concat(payload).ToArray();
        return s.WriteAsync(msg, ct).AsTask();
    }

    private static async Task ExpectOkayAsync(Stream s, CancellationToken ct)
    {
        var status = new byte[4];
        await s.ReadExactlyAsync(status, ct);
        var text = Encoding.ASCII.GetString(status);
        if (text == "OKAY") return;
        if (text == "FAIL") throw new AdbException(await ReadHexStringAsync(s, ct));
        throw new AdbException("Unexpected adb reply: " + text);
    }

    private static async Task<string> ReadHexStringAsync(Stream s, CancellationToken ct)
    {
        var len = new byte[4];
        await s.ReadExactlyAsync(len, ct);
        var n = int.Parse(Encoding.ASCII.GetString(len), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        var buf = new byte[n];
        await s.ReadExactlyAsync(buf, ct);
        return Encoding.UTF8.GetString(buf);
    }
}

public sealed class AdbException(string message) : Exception(message);
