using System.IO.Pipelines;
using Tethra.Protocol;

namespace Tethra.Protocol.Tests;

public class ProtocolTests
{
    [Fact]
    public void Hello_RoundTrips_WithTurkishName()
    {
        var id = Enumerable.Range(0, 16).Select(i => (byte)i).ToArray();
        var h = new Hello(1, PeerRole.Sender, PeerPlatform.Android, ProtocolConstants.CapH264, id, "İlkay'ın Telefonu ışık");
        var back = Hello.Decode(h.Encode());
        Assert.Equal(h.DeviceName, back.DeviceName);
        Assert.Equal(id, back.DeviceId);
        Assert.Equal(PeerPlatform.Android, back.Platform);
    }

    [Fact]
    public void Hello_RejectsBadMagic()
    {
        var bytes = new Hello(1, PeerRole.Sender, PeerPlatform.Test, 1, new byte[16], "x").Encode();
        bytes[0] ^= 0xFF;
        Assert.Throws<ProtocolException>(() => Hello.Decode(bytes));
    }

    [Fact]
    public void Config_RoundTrips()
    {
        var c = new StreamConfig(7, StreamConfig.CodecH264, 1080, 2400, 90, 60, 8_000_000, [0, 0, 0, 1, 0x67, 1, 2, 0, 0, 0, 1, 0x68, 3]);
        var back = StreamConfig.Decode(c.Encode());
        Assert.Equal(c with { CodecData = back.CodecData }, back);
        Assert.Equal(c.CodecData, back.CodecData);
    }

    [Fact]
    public void Truncated_Payload_Throws()
    {
        var bytes = new StreamConfig(1, 1, 2, 3, 0, 30, 1, [1, 2, 3]).Encode();
        Assert.Throws<ProtocolException>(() => StreamConfig.Decode(bytes.AsSpan(0, bytes.Length - 2)));
    }

    [Fact]
    public async Task MessageStream_RoundTrips_VideoAndControl()
    {
        var pipe = new Pipe();
        await using var writer = new MessageStream(pipe.Writer.AsStream());
        await using var reader = new MessageStream(pipe.Reader.AsStream());

        var au = new byte[] { 0, 0, 0, 1, 0x65, 9, 9, 9 };
        await writer.WriteVideoAsync(3, 123_456_789, keyframe: true, au);
        await writer.WriteAsync(MessageType.Ping, new Ping(5, 42).Encode());

        var m1 = await reader.ReadAsync();
        Assert.Equal(MessageType.Video, m1.Type);
        Assert.Equal(ProtocolConstants.FlagKeyframe, m1.Flags);
        var vh = VideoHeader.Read(m1.Payload);
        Assert.Equal(3u, vh.ConfigId);
        Assert.Equal(123_456_789, vh.CaptureUs);
        Assert.Equal(au, m1.Payload[VideoHeader.HeaderSize..]);

        var m2 = await reader.ReadAsync();
        Assert.Equal(new Ping(5, 42), Ping.Decode(m2.Payload));
    }

    [Fact]
    public async Task MessageStream_RejectsOversizedLength()
    {
        var header = new byte[8];
        header[0] = (byte)MessageType.Video;
        BitConverter.GetBytes(ProtocolConstants.MaxPayload + 1).CopyTo(header, 4);
        await using var reader = new MessageStream(new MemoryStream(header));
        await Assert.ThrowsAsync<ProtocolException>(() => reader.ReadAsync());
    }

    [Fact]
    public void ClockSync_UsesLowestRttSample()
    {
        var sync = new ClockSync();
        // Sender clock is 1_000_000 µs ahead. Second sample has a slow, asymmetric return path.
        sync.AddSample(new Pong(1, 100, 100 + 1_000_000 + 50), 200);   // rtt 100, perfect
        sync.AddSample(new Pong(2, 1000, 1000 + 1_000_000 + 50), 3000); // rtt 2000, skewed
        Assert.Equal(100, sync.RttUs);
        Assert.Equal(1_000_000, sync.OffsetUs);
        Assert.Equal(5000, sync.ToReceiverUs(1_005_000));
    }
}
