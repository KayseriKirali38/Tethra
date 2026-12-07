using System.Runtime.InteropServices;
using Vortice.MediaFoundation;

namespace Tethra.Media;

public readonly record struct EncodedFrame(byte[] AnnexB, bool Keyframe, long CaptureUs);

/// <summary>
/// Media Foundation H.264 encoder (software MFT), configured like the phone senders:
/// baseline profile (no B-frames), CBR, low-latency mode, fixed GOP, keyframe on demand.
/// Used by the Windows test source.
/// </summary>
public sealed class H264Encoder : IDisposable
{
    private readonly IMFTransform _mft;
    private readonly int _width, _height, _fps;
    private bool _forceKey;

    public H264Encoder(int width, int height, int fps, int bitrate, int gopFrames)
    {
        _width = width; _height = height; _fps = fps;
        var unk = Native.CreateInstance(Native.CLSID_MSH264EncoderMFT, Native.IID_IMFTransform);
        _mft = new IMFTransform(unk);

        Native.CodecApiSet(_mft.NativePointer, Native.CODECAPI_AVLowLatencyMode, true);
        Native.CodecApiSet(_mft.NativePointer, Native.CODECAPI_AVEncCommonRateControlMode, 0u); // CBR
        Native.CodecApiSet(_mft.NativePointer, Native.CODECAPI_AVEncCommonMeanBitRate, (uint)bitrate);
        Native.CodecApiSet(_mft.NativePointer, Native.CODECAPI_AVEncMPVDefaultBPictureCount, 0u);
        Native.CodecApiSet(_mft.NativePointer, Native.CODECAPI_AVEncMPVGOPSize, (uint)gopFrames);

        using (var output = MediaFactory.MFCreateMediaType())
        {
            output.Set(Native.MF_MT_MAJOR_TYPE, Native.MFMediaType_Video);
            output.Set(Native.MF_MT_SUBTYPE, Native.MFVideoFormat_H264);
            output.Set(Native.MF_MT_AVG_BITRATE, (uint)bitrate);
            MediaFactory.MFSetAttributeSize(output, Native.MF_MT_FRAME_SIZE, (uint)width, (uint)height);
            MediaFactory.MFSetAttributeRatio(output, Native.MF_MT_FRAME_RATE, (uint)fps, 1);
            MediaFactory.MFSetAttributeRatio(output, Native.MF_MT_PIXEL_ASPECT_RATIO, 1, 1);
            output.Set(Native.MF_MT_INTERLACE_MODE, 2u);
            output.Set(Native.MF_MT_MPEG2_PROFILE, 66u); // baseline
            _mft.SetOutputType(0, output, 0);
        }
        using (var input = MediaFactory.MFCreateMediaType())
        {
            input.Set(Native.MF_MT_MAJOR_TYPE, Native.MFMediaType_Video);
            input.Set(Native.MF_MT_SUBTYPE, Native.MFVideoFormat_NV12);
            MediaFactory.MFSetAttributeSize(input, Native.MF_MT_FRAME_SIZE, (uint)width, (uint)height);
            MediaFactory.MFSetAttributeRatio(input, Native.MF_MT_FRAME_RATE, (uint)fps, 1);
            MediaFactory.MFSetAttributeRatio(input, Native.MF_MT_PIXEL_ASPECT_RATIO, 1, 1);
            input.Set(Native.MF_MT_INTERLACE_MODE, 2u);
            _mft.SetInputType(0, input, 0);
        }

        _mft.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, UIntPtr.Zero);
        _mft.ProcessMessage(TMessageType.MessageNotifyStartOfStream, UIntPtr.Zero);
    }

    public void ForceKeyframe() => _forceKey = true;

    public List<EncodedFrame> Encode(byte[] nv12, long captureUs)
    {
        if (_forceKey)
        {
            Native.CodecApiSet(_mft.NativePointer, Native.CODECAPI_AVEncVideoForceKeyFrame, 1u);
            _forceKey = false;
        }

        using var buffer = MediaFactory.MFCreateMemoryBuffer(nv12.Length);
        buffer.Lock(out var ptr, out _, out _);
        Marshal.Copy(nv12, 0, ptr, nv12.Length);
        buffer.Unlock();
        buffer.CurrentLength = nv12.Length;

        using var sample = MediaFactory.MFCreateSample();
        sample.AddBuffer(buffer);
        sample.SampleTime = captureUs * 10;
        sample.SampleDuration = 10_000_000L / _fps;

        _mft.ProcessInput(0, sample, 0);

        var result = new List<EncodedFrame>(1);
        while (true)
        {
            var info = _mft.GetOutputStreamInfo(0);
            using var outBuf = MediaFactory.MFCreateMemoryBuffer(Math.Max(info.Size, _width * _height * 2));
            using var outSample = MediaFactory.MFCreateSample();
            outSample.AddBuffer(outBuf);
            var db = new OutputDataBuffer { StreamID = 0, Sample = outSample };
            var hr = _mft.ProcessOutput(ProcessOutputFlags.None, 1, ref db, out _);
            db.Events?.Dispose();
            if (hr.Code == Native.MF_E_TRANSFORM_NEED_MORE_INPUT) break;
            hr.CheckError();

            outBuf.Lock(out var op, out _, out var len);
            var bytes = new byte[len];
            Marshal.Copy(op, bytes, 0, len);
            outBuf.Unlock();

            var key = Native.EnumerateNals(bytes).Any(n => n.Type == 5);
            result.Add(new EncodedFrame(bytes, key, outSample.SampleTime / 10));
        }
        return result;
    }

    /// <summary>Extracts SPS+PPS (with 4-byte start codes) from a keyframe, for CONFIG.</summary>
    public static byte[] ExtractCsd(byte[] annexB)
    {
        using var ms = new MemoryStream();
        foreach (var (off, len, type) in Native.EnumerateNals(annexB))
        {
            if (type != 7 && type != 8) continue;
            ms.Write([0, 0, 0, 1]);
            ms.Write(annexB, off, len);
        }
        return ms.ToArray();
    }

    public void Dispose()
    {
        try { _mft.ProcessMessage(TMessageType.MessageNotifyEndStreaming, UIntPtr.Zero); } catch { }
        _mft.Dispose();
    }
}
