using System.Diagnostics;
using SharpGen.Runtime;
using Tethra.Protocol;

namespace Tethra.Media;

public sealed record ReceiverStats(
    int Width, int Height, ushort Rotation, double Fps, long Skipped, double Mbps,
    double LatencyP50Ms, double LatencyP95Ms, double RttMs, bool HardwareDecode, string RemoteName);

/// <summary>
/// Runs one connection on the receiver side: handshake, clock sync, decode, present, stats.
/// Transport-agnostic: give it any connected <see cref="Stream"/>.
/// </summary>
public sealed class PairingDeclinedException() : Exception("Pairing declined on the PC");

public sealed class ReceiverSession(Stream transport, D3DContext d3d, VideoPresenter presenter, Hello localHello)
{
    private readonly MessageStream _io = new(transport);
    private readonly ClockSync _clock = new();
    private readonly Lock _latLock = new();
    private List<double> _latencies = new();

    private H264Decoder? _decoder;
    private StreamConfig? _config;
    private bool _needCsd, _waitingForKey;
    private long _lastKeyRequestUs;
    private uint _framesReceived;
    private long _bytesAtLastStats;
    private long _presentedAtLastStats, _skippedAtLastStats;

    public Hello? Remote { get; private set; }

    /// <summary>False forces the CPU decode path (testing / broken GPU drivers).</summary>
    public bool AllowHardwareDecode { get; init; } = true;
    /// <summary>Ask for (and require) the 6-digit pairing code. Off only for the local test source.</summary>
    public bool RequirePairing { get; init; } = true;
    /// <summary>Is this phone in our paired list?</summary>
    public Func<Hello, bool>? IsPaired { get; init; }
    /// <summary>Show the code and ask the user; cancelled if the phone goes away first.</summary>
    public Func<Hello, int, CancellationToken, Task<bool>>? ConfirmPairing { get; init; }
    /// <summary>Accepted now, or known and connected again.</summary>
    public Action<Hello>? Paired { get; init; }

    public event Action<StreamConfig>? ConfigChanged;
    public event Action<ReceiverStats>? Stats;

    public async Task RunAsync(CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        presenter.FramePresented += OnPresented;
        try
        {
            await _io.WriteAsync(MessageType.Hello, localHello.Encode(), ct: cts.Token);
            using (var hsTimeout = CancellationTokenSource.CreateLinkedTokenSource(cts.Token))
            {
                hsTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                var first = await _io.ReadAsync(hsTimeout.Token);
                if (first.Type != MessageType.Hello) throw new ProtocolException("Expected HELLO");
                Remote = Hello.Decode(first.Payload);
                if (Remote.Role != PeerRole.Sender) throw new ProtocolException("Peer is not a sender");
                _ackFlow = (Remote.Capabilities & ProtocolConstants.CapAckFlow) != 0 &&
                           (localHello.Capabilities & ProtocolConstants.CapAckFlow) != 0;
            }

            if (RequirePairing) await PairAsync(Remote, cts.Token);

            var pinger = PingLoopAsync(cts.Token);
            var stats = StatsLoopAsync(cts.Token);
            try
            {
                await ReadLoopAsync(cts.Token);
            }
            finally
            {
                cts.Cancel();
                await Task.WhenAll(pinger.ContinueWith(_ => { }), stats.ContinueWith(_ => { }));
            }
        }
        finally
        {
            presenter.FramePresented -= OnPresented;
            presenter.ToLocalClock = null;
            _decoder?.Dispose();
            _decoder = null;
            await _io.DisposeAsync();
        }
    }

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var msg = _pendingRead != null ? await _pendingRead : await _io.ReadAsync(ct);
            _pendingRead = null;
            switch (msg.Type)
            {
                case MessageType.Config:
                    OnConfig(StreamConfig.Decode(msg.Payload));
                    break;
                case MessageType.Video:
                    if (_ackFlow) await SendAckAsync(ct); // ack first: lets the sender refill the link while we decode
                    await OnVideoAsync(msg, ct);
                    break;
                case MessageType.Pong:
                    _clock.AddSample(Pong.Decode(msg.Payload), MonoClock.NowUs);
                    if (presenter.ToLocalClock == null && _clock.HasEstimate)
                        presenter.ToLocalClock = s => _clock.ToReceiverUs(s);
                    break;
                case MessageType.Bye:
                    return;
                default:
                    break; // unknown / not for us: ignore (forward compatible)
            }
        }
    }

    private void OnConfig(StreamConfig cfg)
    {
        if (cfg.Codec != StreamConfig.CodecH264) throw new ProtocolException($"Unsupported codec {cfg.Codec}");
        _decoder?.Dispose();
        _decoder = new H264Decoder(d3d, cfg.Width, cfg.Height, cfg.Fps, cfg.ConfigId, AllowHardwareDecode);
        _config = cfg;
        _needCsd = cfg.CodecData.Length > 0;
        _waitingForKey = true;
        ConfigChanged?.Invoke(cfg);
    }

    private async Task OnVideoAsync(Message msg, CancellationToken ct)
    {
        _framesReceived++;
        if (_decoder == null || _config == null || msg.Payload.Length < VideoHeader.HeaderSize) return;
        var header = VideoHeader.Read(msg.Payload);
        if (header.ConfigId != _config.ConfigId) return; // stale frame from before a rotation

        var key = (msg.Flags & ProtocolConstants.FlagKeyframe) != 0;
        if (_waitingForKey && !key)
        {
            await RequestKeyframeAsync(ct);
            return;
        }
        _waitingForKey = false;

        var data = msg.Payload.AsSpan(VideoHeader.HeaderSize);
        byte[]? joined = null;
        if (_needCsd && key)
        {
            joined = new byte[_config.CodecData.Length + data.Length];
            _config.CodecData.CopyTo(joined, 0);
            data.CopyTo(joined.AsSpan(_config.CodecData.Length));
            _needCsd = false;
        }

        List<DecodedFrame> frames;
        try
        {
            ReadOnlySpan<byte> au = joined != null ? joined : data;
            frames = _decoder.Decode(au, header.CaptureUs, key);
        }
        catch (SharpGenException ex)
        {
            Log.Write("Decode failed; rebuilding decoder", ex);
            OnConfig(_config);
            await RequestKeyframeAsync(ct);
            return;
        }

        // Present only the newest frame; anything older is already out of date.
        for (var i = 0; i < frames.Count - 1; i++) frames[i].Dispose();
        if (frames.Count > 0) presenter.Submit(frames[^1]);
    }

    private bool _ackFlow;
    private Task<Message>? _pendingRead;

    /// <summary>docs/protocol.md "Pairing". Nothing is streamed until this returns.</summary>
    private async Task PairAsync(Hello remote, CancellationToken ct)
    {
        if ((remote.Capabilities & ProtocolConstants.CapPairing) == 0)
            throw new ProtocolException("Phone app is too old to pair");

        var known = IsPaired?.Invoke(remote) ?? false;
        await _io.WriteAsync(MessageType.PairStatus, new[] { known ? (byte)1 : (byte)0 }, ct: ct);
        var status = await ReadUntilAsync(MessageType.PairStatus, TimeSpan.FromSeconds(5), ct);
        var phoneKnows = status.Payload.Length > 0 && status.Payload[0] != 0;
        if (known && phoneKnows)
        {
            Paired?.Invoke(remote);
            return;
        }

        var req = await ReadUntilAsync(MessageType.PairRequest, TimeSpan.FromSeconds(5), ct);
        if (req.Payload.Length < 4) throw new ProtocolException("Short PAIR_REQUEST");
        var code = (int)(System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(req.Payload) % 1_000_000);

        // While the user decides, keep reading so a phone that stops sharing closes the dialog.
        using var ask = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ask.CancelAfter(TimeSpan.FromSeconds(60));
        _pendingRead = _io.ReadAsync(ct);
        _ = _pendingRead.ContinueWith(t =>
        {
            if (t.IsFaulted || t.IsCanceled || t.Result.Type == MessageType.Bye) ask.Cancel();
        }, TaskScheduler.Default);

        var accepted = false;
        try
        {
            accepted = ConfirmPairing != null && await ConfirmPairing(remote, code, ask.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        if (_pendingRead.IsCompleted && (_pendingRead.IsFaulted || _pendingRead.IsCanceled || _pendingRead.Result.Type == MessageType.Bye))
            throw new EndOfStreamException("Phone left during pairing");

        await _io.WriteAsync(MessageType.PairResult, new[] { accepted ? (byte)1 : (byte)0 }, ct: ct);
        if (!accepted)
        {
            await _io.WriteAsync(MessageType.Bye, new[] { ProtocolConstants.ByePairingDeclined }, ct: ct);
            throw new PairingDeclinedException();
        }
        Paired?.Invoke(remote);
    }

    private async Task<Message> ReadUntilAsync(MessageType type, TimeSpan timeout, CancellationToken ct)
    {
        using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
        t.CancelAfter(timeout);
        while (true)
        {
            var m = await _io.ReadAsync(t.Token);
            if (m.Type == type) return m;
            if (m.Type == MessageType.Bye) throw new EndOfStreamException("Phone said BYE");
        }
    }

    private Task SendAckAsync(CancellationToken ct)
    {
        var buf = new byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(buf, _io.BytesRead);
        return _io.WriteAsync(MessageType.Ack, buf, ct: ct);
    }

    private async Task RequestKeyframeAsync(CancellationToken ct)
    {
        var now = MonoClock.NowUs;
        if (now - _lastKeyRequestUs < 300_000) return;
        _lastKeyRequestUs = now;
        await _io.WriteAsync(MessageType.RequestKeyframe, ReadOnlyMemory<byte>.Empty, ct: ct);
    }

    private async Task PingLoopAsync(CancellationToken ct)
    {
        uint id = 0;
        while (!ct.IsCancellationRequested)
        {
            await _io.WriteAsync(MessageType.Ping, new Ping(++id, MonoClock.NowUs).Encode(), ct: ct);
            await Task.Delay(id < 8 ? 100 : 1000, ct); // fast start, then once per second
        }
    }

    private void OnPresented(long latencyUs)
    {
        if (latencyUs < 0) return;
        lock (_latLock) _latencies.Add(latencyUs / 1000.0);
    }

    private async Task StatsLoopAsync(CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(1000, ct);
            var secs = sw.Elapsed.TotalSeconds;
            sw.Restart();

            List<double> lat;
            lock (_latLock) { lat = _latencies; _latencies = new(); }
            lat.Sort();
            double P(double q) => lat.Count == 0 ? double.NaN : lat[Math.Min(lat.Count - 1, (int)(q * lat.Count))];

            var bytes = _io.BytesRead;
            var presented = presenter.PresentedCount;
            var skipped = presenter.SkippedCount;
            var cfg = _config;

            var stats = new ReceiverStats(
                cfg?.Width ?? 0, cfg?.Height ?? 0, cfg?.Rotation ?? 0,
                (presented - _presentedAtLastStats) / secs,
                skipped - _skippedAtLastStats,
                (bytes - _bytesAtLastStats) * 8 / secs / 1_000_000,
                P(0.5), P(0.95), _clock.RttUs / 1000.0,
                _decoder?.IsHardwareAccelerated ?? false,
                Remote?.DeviceName ?? "");

            var report = new ReceiverReport(
                _framesReceived, (uint)(presented - _presentedAtLastStats), (uint)(skipped - _skippedAtLastStats),
                double.IsNaN(stats.LatencyP50Ms) ? 0 : (uint)stats.LatencyP50Ms, (uint)(bytes - _bytesAtLastStats));

            _bytesAtLastStats = bytes;
            _presentedAtLastStats = presented;
            _skippedAtLastStats = skipped;

            Stats?.Invoke(stats);
            await _io.WriteAsync(MessageType.Report, report.Encode(), ct: ct);
        }
    }
}
