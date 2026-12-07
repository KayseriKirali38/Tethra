using System.Buffers.Binary;
using System.Diagnostics;

namespace Tethra.Protocol;

/// <summary>A received message. <see cref="Payload"/> is owned by the caller.</summary>
public readonly record struct Message(MessageType Type, byte Flags, byte[] Payload);

/// <summary>
/// Reads and writes framed messages on any ordered byte stream (TCP, RFCOMM, usbmux...).
/// Reads must come from one thread; writes are serialized internally and may come from any thread.
/// </summary>
public sealed class MessageStream(Stream stream) : IAsyncDisposable
{
    private readonly Stream _stream = stream;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly byte[] _readHeader = new byte[ProtocolConstants.HeaderSize];

    public long BytesRead { get; private set; }

    public async Task<Message> ReadAsync(CancellationToken ct = default)
    {
        await _stream.ReadExactlyAsync(_readHeader, ct).ConfigureAwait(false);
        var type = (MessageType)_readHeader[0];
        var flags = _readHeader[1];
        var length = BinaryPrimitives.ReadInt32LittleEndian(_readHeader.AsSpan(4));
        if (length < 0 || length > ProtocolConstants.MaxPayload)
            throw new ProtocolException($"Payload length {length} out of range");

        var payload = length == 0 ? [] : new byte[length];
        if (length > 0) await _stream.ReadExactlyAsync(payload, ct).ConfigureAwait(false);
        BytesRead += ProtocolConstants.HeaderSize + length;
        return new Message(type, flags, payload);
    }

    public Task WriteAsync(MessageType type, ReadOnlyMemory<byte> payload, byte flags = 0, CancellationToken ct = default) =>
        WriteAsync(type, flags, ReadOnlyMemory<byte>.Empty, payload, ct);

    /// <summary>Writes a message whose payload is <paramref name="prefix"/> followed by <paramref name="body"/>.</summary>
    public async Task WriteAsync(MessageType type, byte flags, ReadOnlyMemory<byte> prefix, ReadOnlyMemory<byte> body, CancellationToken ct = default)
    {
        var length = prefix.Length + body.Length;
        if (length > ProtocolConstants.MaxPayload) throw new ProtocolException("Payload too large");
        var header = new byte[ProtocolConstants.HeaderSize];
        header[0] = (byte)type;
        header[1] = flags;
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), length);

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _stream.WriteAsync(header, ct).ConfigureAwait(false);
            if (!prefix.IsEmpty) await _stream.WriteAsync(prefix, ct).ConfigureAwait(false);
            if (!body.IsEmpty) await _stream.WriteAsync(body, ct).ConfigureAwait(false);
            await _stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public Task WriteVideoAsync(uint configId, long captureUs, bool keyframe, ReadOnlyMemory<byte> annexB, CancellationToken ct = default)
    {
        var prefix = new byte[VideoHeader.HeaderSize];
        new VideoHeader(configId, captureUs).Write(prefix);
        return WriteAsync(MessageType.Video, keyframe ? ProtocolConstants.FlagKeyframe : (byte)0, prefix, annexB, ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _stream.DisposeAsync().ConfigureAwait(false);
        _writeLock.Dispose();
    }
}

/// <summary>Monotonic microsecond clock (QueryPerformanceCounter on Windows).</summary>
public static class MonoClock
{
    private static readonly double TicksToUs = 1_000_000.0 / Stopwatch.Frequency;
    public static long NowUs => (long)(Stopwatch.GetTimestamp() * TicksToUs);
}

/// <summary>
/// Estimates sender-clock minus receiver-clock from PING/PONG pairs, keeping the lowest-RTT sample
/// out of the last 16 (see docs/protocol.md).
/// </summary>
public sealed class ClockSync
{
    private readonly Queue<(long Rtt, long Offset)> _samples = new();
    private readonly Lock _lock = new();

    public bool HasEstimate { get; private set; }
    public long OffsetUs { get; private set; }
    public long RttUs { get; private set; }

    public void AddSample(Pong pong, long receivedAtUs)
    {
        var rtt = receivedAtUs - pong.ReceiverSendUs;
        if (rtt < 0) return;
        var offset = pong.SenderUs - (pong.ReceiverSendUs + rtt / 2);
        lock (_lock)
        {
            _samples.Enqueue((rtt, offset));
            while (_samples.Count > 16) _samples.Dequeue();
            var best = _samples.MinBy(s => s.Rtt);
            RttUs = best.Rtt;
            OffsetUs = best.Offset;
            HasEstimate = true;
        }
    }

    /// <summary>Converts a sender timestamp to the receiver's clock.</summary>
    public long ToReceiverUs(long senderUs) => senderUs - OffsetUs;
}
