// Tethra test source: pretends to be a phone. Listens on TCP, speaks the real protocol, and streams
// an H.264 test pattern with a big millisecond counter (for photo-based glass-to-glass checks).
//
// Usage: Tethra.TestSender [--port 27183] [--size 1280x720] [--fps 60] [--bitrate 6000000]
//                          [--rotate-every <seconds>] [--throttle-kbps <n>] [--gop <frames>]
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Tethra.Media;
using Tethra.Protocol;

var opts = Options.Parse(args);
timeBeginPeriod(1);

var listener = new TcpListener(IPAddress.Loopback, opts.Port);
listener.Start();
Console.WriteLine($"Test source listening on 127.0.0.1:{opts.Port}  ({opts.Width}x{opts.Height} @ {opts.Fps} fps, {opts.Bitrate / 1000} kbps)");

while (true)
{
    using var client = await listener.AcceptTcpClientAsync();
    client.NoDelay = true;
    Console.WriteLine($"Receiver connected from {client.Client.RemoteEndPoint}");
    try
    {
        await RunSession(client.GetStream(), opts);
    }
    catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
    {
        Console.WriteLine($"Receiver gone: {ex.Message}");
    }
}

static async Task RunSession(Stream net, Options o)
{
    Stream stream = o.ThrottleKbps > 0 ? new ThrottledStream(net, o.ThrottleKbps * 1000 / 8) : net;
    var io = new MessageStream(stream);
    using var cts = new CancellationTokenSource();

    var hello = new Hello(ProtocolConstants.Version, PeerRole.Sender, PeerPlatform.Test, ProtocolConstants.CapH264,
        Guid.NewGuid().ToByteArray(), "Test source");
    await io.WriteAsync(MessageType.Hello, hello.Encode());
    var peer = await io.ReadAsync();
    if (peer.Type != MessageType.Hello) throw new ProtocolException("Expected HELLO");
    Console.WriteLine($"Peer: {Hello.Decode(peer.Payload).DeviceName}");

    var forceKey = 0;
    var reader = Task.Run(async () =>
    {
        while (!cts.IsCancellationRequested)
        {
            var m = await io.ReadAsync(cts.Token);
            switch (m.Type)
            {
                case MessageType.Ping:
                    var ping = Ping.Decode(m.Payload);
                    await io.WriteAsync(MessageType.Pong, new Pong(ping.Id, ping.ReceiverSendUs, MonoClock.NowUs).Encode());
                    break;
                case MessageType.RequestKeyframe:
                    Interlocked.Exchange(ref forceKey, 1);
                    break;
                case MessageType.Report:
                    var r = ReceiverReport.Decode(m.Payload);
                    Console.WriteLine($"  receiver: {r.FramesPresented} fps shown, {r.FramesSkipped} skipped, p50 {r.LatencyMsP50} ms, {r.BytesReceived * 8 / 1000} kbps");
                    break;
                case MessageType.Bye:
                    cts.Cancel();
                    return;
            }
        }
    });

    uint configId = 0;
    var (w, h) = (o.Width, o.Height);
    ushort rotation = 0;
    var frameUs = 1_000_000L / o.Fps;
    var rotateAt = o.RotateEverySec > 0 ? Stopwatch.GetTimestamp() + o.RotateEverySec * Stopwatch.Frequency : long.MaxValue;
    long frameNo = 0;

    try
    {
        while (!cts.IsCancellationRequested && !reader.IsCompleted)
        {
            configId++;
            using var encoder = new H264Encoder(w, h, o.Fps, o.Bitrate, o.Gop > 0 ? o.Gop : o.Fps * 2);
            var pattern = new TestPattern(w, h);
            var configSent = false;
            var next = MonoClock.NowUs;

            while (!cts.IsCancellationRequested && !reader.IsCompleted)
            {
                if (Stopwatch.GetTimestamp() >= rotateAt)
                {
                    rotateAt = Stopwatch.GetTimestamp() + o.RotateEverySec * Stopwatch.Frequency;
                    (w, h) = (h, w);
                    rotation = (ushort)(rotation == 0 ? 90 : 0);
                    Console.WriteLine($"Rotating to {w}x{h}");
                    break; // new encoder + new CONFIG, same connection
                }

                WaitUntil(next);
                next += frameUs;
                if (MonoClock.NowUs - next > frameUs * 4) next = MonoClock.NowUs; // fell behind: don't burst

                var captureUs = MonoClock.NowUs;
                var nv12 = pattern.Render(frameNo++, captureUs);
                if (Interlocked.Exchange(ref forceKey, 0) == 1 || !configSent) encoder.ForceKeyframe();

                foreach (var f in encoder.Encode(nv12, captureUs))
                {
                    if (!configSent)
                    {
                        if (!f.Keyframe) continue;
                        var cfg = new StreamConfig(configId, StreamConfig.CodecH264, (ushort)w, (ushort)h, rotation,
                            (ushort)o.Fps, (uint)o.Bitrate, H264Encoder.ExtractCsd(f.AnnexB));
                        await io.WriteAsync(MessageType.Config, cfg.Encode());
                        configSent = true;
                    }
                    await io.WriteVideoAsync(configId, f.CaptureUs, f.Keyframe, f.AnnexB);
                }
            }
        }
    }
    finally
    {
        cts.Cancel();
        try { await reader; } catch { }
    }
}

static void WaitUntil(long targetUs)
{
    while (true)
    {
        var left = targetUs - MonoClock.NowUs;
        if (left <= 0) return;
        if (left > 1500) Thread.Sleep(1);
        else Thread.SpinWait(50);
    }
}

[DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint ms);

sealed record Options(int Port, int Width, int Height, int Fps, int Bitrate, int RotateEverySec, int ThrottleKbps, int Gop)
{
    public static Options Parse(string[] a)
    {
        string Get(string k, string d) { var i = Array.IndexOf(a, k); return i >= 0 && i + 1 < a.Length ? a[i + 1] : d; }
        var size = Get("--size", "1280x720").Split('x');
        return new Options(
            int.Parse(Get("--port", ProtocolConstants.DefaultPort.ToString())),
            int.Parse(size[0]), int.Parse(size[1]),
            int.Parse(Get("--fps", "60")),
            int.Parse(Get("--bitrate", "6000000")),
            int.Parse(Get("--rotate-every", "0")),
            int.Parse(Get("--throttle-kbps", "0")),
            int.Parse(Get("--gop", "0")));
    }
}

/// <summary>Simulates a slow link (e.g. Bluetooth) by pacing writes.</summary>
sealed class ThrottledStream(Stream inner, int bytesPerSecond) : Stream
{
    private long _sentUs = MonoClock.NowUs;
    public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() => inner.Flush();
    public override int Read(byte[] b, int o, int c) => inner.Read(b, o, c);
    public override ValueTask<int> ReadAsync(Memory<byte> m, CancellationToken ct = default) => inner.ReadAsync(m, ct);
    public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
    public override void SetLength(long v) => throw new NotSupportedException();
    public override void Write(byte[] b, int o, int c) => WriteAsync(b.AsMemory(o, c)).AsTask().GetAwaiter().GetResult();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> m, CancellationToken ct = default)
    {
        _sentUs = Math.Max(_sentUs, MonoClock.NowUs) + m.Length * 1_000_000L / bytesPerSecond;
        var wait = _sentUs - MonoClock.NowUs;
        if (wait > 1000) await Task.Delay(TimeSpan.FromMicroseconds(wait), ct);
        await inner.WriteAsync(m, ct);
    }
}
