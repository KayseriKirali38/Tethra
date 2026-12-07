using System.Buffers.Binary;
using System.Text;

namespace Tethra.Protocol;

/// <summary>Message type byte. Values are fixed by docs/protocol.md.</summary>
public enum MessageType : byte
{
    Hello = 0x01,
    Config = 0x02,
    Video = 0x03,
    Ping = 0x10,
    Pong = 0x11,
    RequestKeyframe = 0x12,
    SetTarget = 0x13,
    Report = 0x14,
    Ack = 0x15,
    PairStatus = 0x20,
    PairRequest = 0x21,
    PairResult = 0x22,
    Bye = 0x7F,
}

public enum PeerRole : byte { Sender = 1, Receiver = 2 }

public enum PeerPlatform : byte { Android = 1, Ios = 2, Windows = 3, Test = 4 }

public static class ProtocolConstants
{
    public const uint Magic = 0x48544554; // "TETH" little-endian
    public const ushort Version = 1;
    public const int HeaderSize = 8;
    public const int MaxPayload = 8 * 1024 * 1024;
    public const int DefaultPort = 27183;
    public const byte FlagKeyframe = 0x01;
    public const uint CapH264 = 0x01;
    public const uint CapAckFlow = 0x100;
    public const uint CapPairing = 0x200;

    /// <summary>BYE reasons.</summary>
    public const byte ByeNormal = 0, ByeVersion = 2, ByePairingDeclined = 3;
    public const string AdbSocketName = "tethra";
    public static readonly Guid RfcommServiceId = new("5e7a7e7a-0001-4c3e-9b1d-7e7a7e7a0001");
}

public sealed record Hello(
    ushort Version,
    PeerRole Role,
    PeerPlatform Platform,
    uint Capabilities,
    byte[] DeviceId,
    string DeviceName)
{
    public byte[] Encode()
    {
        var w = new PayloadWriter(64);
        w.U32(ProtocolConstants.Magic);
        w.U16(Version);
        w.U8((byte)Role);
        w.U8((byte)Platform);
        w.U32(Capabilities);
        if (DeviceId.Length != 16) throw new ArgumentException("DeviceId must be 16 bytes");
        w.Bytes(DeviceId);
        w.Str(DeviceName);
        return w.ToArray();
    }

    public static Hello Decode(ReadOnlySpan<byte> p)
    {
        var r = new PayloadReader(p);
        if (r.U32() != ProtocolConstants.Magic) throw new ProtocolException("Bad magic in HELLO");
        return new Hello(r.U16(), (PeerRole)r.U8(), (PeerPlatform)r.U8(), r.U32(), r.Bytes(16).ToArray(), r.Str());
    }
}

public sealed record StreamConfig(
    uint ConfigId,
    byte Codec,
    ushort Width,
    ushort Height,
    ushort Rotation,
    ushort Fps,
    uint Bitrate,
    byte[] CodecData)
{
    public const byte CodecH264 = 1;

    public byte[] Encode()
    {
        var w = new PayloadWriter(32 + CodecData.Length);
        w.U32(ConfigId); w.U8(Codec); w.U16(Width); w.U16(Height); w.U16(Rotation);
        w.U16(Fps); w.U32(Bitrate); w.U32((uint)CodecData.Length); w.Bytes(CodecData);
        return w.ToArray();
    }

    public static StreamConfig Decode(ReadOnlySpan<byte> p)
    {
        var r = new PayloadReader(p);
        var id = r.U32(); var codec = r.U8(); var wd = r.U16(); var ht = r.U16(); var rot = r.U16();
        var fps = r.U16(); var br = r.U32(); var len = (int)r.U32();
        return new StreamConfig(id, codec, wd, ht, rot, fps, br, r.Bytes(len).ToArray());
    }
}

/// <summary>Header of a VIDEO message; the Annex B data follows at <see cref="HeaderSize"/>.</summary>
public readonly record struct VideoHeader(uint ConfigId, long CaptureUs)
{
    public const int HeaderSize = 12;

    public void Write(Span<byte> dst)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(dst, ConfigId);
        BinaryPrimitives.WriteInt64LittleEndian(dst[4..], CaptureUs);
    }

    public static VideoHeader Read(ReadOnlySpan<byte> src) =>
        new(BinaryPrimitives.ReadUInt32LittleEndian(src), BinaryPrimitives.ReadInt64LittleEndian(src[4..]));
}

public readonly record struct Ping(uint Id, long ReceiverSendUs)
{
    public byte[] Encode() { var w = new PayloadWriter(12); w.U32(Id); w.I64(ReceiverSendUs); return w.ToArray(); }
    public static Ping Decode(ReadOnlySpan<byte> p) { var r = new PayloadReader(p); return new(r.U32(), r.I64()); }
}

public readonly record struct Pong(uint Id, long ReceiverSendUs, long SenderUs)
{
    public byte[] Encode() { var w = new PayloadWriter(20); w.U32(Id); w.I64(ReceiverSendUs); w.I64(SenderUs); return w.ToArray(); }
    public static Pong Decode(ReadOnlySpan<byte> p) { var r = new PayloadReader(p); return new(r.U32(), r.I64(), r.I64()); }
}

public readonly record struct SetTarget(uint Bitrate, ushort MaxFps, ushort MaxSize)
{
    public byte[] Encode() { var w = new PayloadWriter(8); w.U32(Bitrate); w.U16(MaxFps); w.U16(MaxSize); return w.ToArray(); }
    public static SetTarget Decode(ReadOnlySpan<byte> p) { var r = new PayloadReader(p); return new(r.U32(), r.U16(), r.U16()); }
}

public readonly record struct ReceiverReport(
    uint FramesReceived, uint FramesPresented, uint FramesSkipped, uint LatencyMsP50, uint BytesReceived)
{
    public byte[] Encode()
    {
        var w = new PayloadWriter(20);
        w.U32(FramesReceived); w.U32(FramesPresented); w.U32(FramesSkipped); w.U32(LatencyMsP50); w.U32(BytesReceived);
        return w.ToArray();
    }

    public static ReceiverReport Decode(ReadOnlySpan<byte> p)
    {
        var r = new PayloadReader(p);
        return new(r.U32(), r.U32(), r.U32(), r.U32(), r.U32());
    }
}

public class ProtocolException(string message) : Exception(message);

internal sealed class PayloadWriter(int capacity)
{
    private byte[] _buf = new byte[Math.Max(capacity, 16)];
    private int _pos;

    private Span<byte> Take(int n)
    {
        if (_pos + n > _buf.Length) Array.Resize(ref _buf, Math.Max(_buf.Length * 2, _pos + n));
        var s = _buf.AsSpan(_pos, n);
        _pos += n;
        return s;
    }

    public void U8(byte v) => Take(1)[0] = v;
    public void U16(ushort v) => BinaryPrimitives.WriteUInt16LittleEndian(Take(2), v);
    public void U32(uint v) => BinaryPrimitives.WriteUInt32LittleEndian(Take(4), v);
    public void I64(long v) => BinaryPrimitives.WriteInt64LittleEndian(Take(8), v);
    public void Bytes(ReadOnlySpan<byte> b) => b.CopyTo(Take(b.Length));

    public void Str(string s)
    {
        var bytes = Encoding.UTF8.GetBytes(s);
        if (bytes.Length > ushort.MaxValue) throw new ArgumentException("String too long");
        U16((ushort)bytes.Length);
        Bytes(bytes);
    }

    public byte[] ToArray() => _buf.AsSpan(0, _pos).ToArray();
}

internal ref struct PayloadReader(ReadOnlySpan<byte> data)
{
    private readonly ReadOnlySpan<byte> _d = data;
    private int _pos;

    private ReadOnlySpan<byte> Take(int n)
    {
        if (n < 0 || _pos + n > _d.Length) throw new ProtocolException("Truncated payload");
        var s = _d.Slice(_pos, n);
        _pos += n;
        return s;
    }

    public byte U8() => Take(1)[0];
    public ushort U16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
    public uint U32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
    public long I64() => BinaryPrimitives.ReadInt64LittleEndian(Take(8));
    public ReadOnlySpan<byte> Bytes(int n) => Take(n);
    public string Str() => Encoding.UTF8.GetString(Take(U16()));
}
