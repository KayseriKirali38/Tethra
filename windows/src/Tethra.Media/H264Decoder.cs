using System.Runtime.InteropServices;
using SharpGen.Runtime;
using Vortice.Direct3D11;
using Vortice.MediaFoundation;

namespace Tethra.Media;

/// <summary>
/// A decoded picture. Either a GPU texture (hardware path) or NV12 bytes (software fallback).
/// The receiver owns it and must dispose it.
/// </summary>
public sealed class DecodedFrame : IDisposable
{
    /// <summary>Visible size (the decoded surface may be taller, e.g. 1088 for 1080p).</summary>
    public required int Width { get; init; }
    public required int Height { get; init; }
    public int SurfaceWidth { get; init; }
    public int SurfaceHeight { get; init; }
    public required long CaptureUs { get; init; }
    public required uint ConfigId { get; init; }

    /// <summary>Hardware path: texture (often a texture array) plus the slice to read.</summary>
    public ID3D11Texture2D? Texture { get; init; }
    public uint Subresource { get; init; }

    /// <summary>Software path: tightly described NV12 image.</summary>
    public byte[]? Nv12 { get; init; }
    public int Stride { get; init; }

    internal IMFSample? Sample { get; init; }

    public void Dispose()
    {
        Texture?.Dispose();
        Sample?.Dispose();
    }
}

/// <summary>
/// Media Foundation H.264 decoder in low-latency mode, bound to our D3D11 device when possible.
/// Synchronous MFT: <see cref="Decode"/> pushes one access unit and returns any frames that came out.
/// </summary>
public sealed class H264Decoder : IDisposable
{
    private readonly IMFTransform _mft;
    private readonly bool _d3d;
    private readonly uint _configId;
    private readonly int _dispW, _dispH;
    private bool _providesSamples;
    private int _outW, _outH, _outStride;

    public bool IsHardwareAccelerated => _d3d;

    public H264Decoder(D3DContext ctx, int width, int height, int fps, uint configId, bool allowHardware = true)
    {
        _configId = configId;
        _dispW = width; _dispH = height;
        _mft = new IMFTransform(Native.CreateInstance(Native.CLSID_MSH264DecoderMFT, Native.IID_IMFTransform));

        var attrs = _mft.Attributes;
        attrs.Set(Native.MF_LOW_LATENCY, 1u);
        Native.CodecApiSet(_mft.NativePointer, Native.CODECAPI_AVLowLatencyMode, true);

        if (allowHardware && ctx.IsHardware && attrs.GetUInt32(Native.MF_SA_D3D11_AWARE, out var aware).Success && aware != 0)
        {
            try
            {
                _mft.ProcessMessage(TMessageType.MessageSetD3DManager, (UIntPtr)(ulong)ctx.DeviceManager.NativePointer);
                _d3d = true;
            }
            catch (SharpGenException)
            {
                _d3d = false; // falls back to system-memory output
            }
        }
        attrs.Dispose();

        using (var input = MediaFactory.MFCreateMediaType())
        {
            input.Set(Native.MF_MT_MAJOR_TYPE, Native.MFMediaType_Video);
            input.Set(Native.MF_MT_SUBTYPE, Native.MFVideoFormat_H264);
            MediaFactory.MFSetAttributeSize(input, Native.MF_MT_FRAME_SIZE, (uint)width, (uint)height);
            MediaFactory.MFSetAttributeRatio(input, Native.MF_MT_FRAME_RATE, (uint)Math.Max(fps, 1), 1);
            input.Set(Native.MF_MT_INTERLACE_MODE, 2u); // progressive
            _mft.SetInputType(0, input, 0);
        }

        SelectOutputType();
        _mft.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, UIntPtr.Zero);
        _mft.ProcessMessage(TMessageType.MessageNotifyStartOfStream, UIntPtr.Zero);
    }

    private void SelectOutputType()
    {
        for (var i = 0; ; i++)
        {
            IMFMediaType type;
            try { type = _mft.GetOutputAvailableType(0, i); }
            catch (SharpGenException) { throw new InvalidOperationException("H.264 decoder offers no NV12 output"); }

            using (type)
            {
                if (type.GetGUID(Native.MF_MT_SUBTYPE) != Native.MFVideoFormat_NV12) continue;
                _mft.SetOutputType(0, type, 0);
                MediaFactory.MFGetAttributeSize(type, Native.MF_MT_FRAME_SIZE, out var w, out var h);
                _outW = (int)w; _outH = (int)h;
                _outStride = type.GetUInt32(Native.MF_MT_DEFAULT_STRIDE, out var stride).Success ? (int)stride : _outW;
                break;
            }
        }
        var info = _mft.GetOutputStreamInfo(0);
        _providesSamples = (info.Flags & (Native.MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | Native.MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES)) != 0;
    }

    /// <summary>Feeds one Annex B access unit; returns 0..n decoded frames.</summary>
    public List<DecodedFrame> Decode(ReadOnlySpan<byte> annexB, long captureUs, bool keyframe)
    {
        var frames = new List<DecodedFrame>(1);
        using var sample = CreateInputSample(annexB, captureUs, keyframe);

        try
        {
            _mft.ProcessInput(0, sample, 0);
        }
        catch (SharpGenException e) when (e.ResultCode.Code == Native.MF_E_NOTACCEPTING)
        {
            Drain(frames);
            _mft.ProcessInput(0, sample, 0);
        }
        Drain(frames);
        return frames;
    }

    private static IMFSample CreateInputSample(ReadOnlySpan<byte> data, long captureUs, bool keyframe)
    {
        var buffer = MediaFactory.MFCreateMemoryBuffer(data.Length);
        buffer.Lock(out var ptr, out _, out _);
        unsafe { data.CopyTo(new Span<byte>((void*)ptr, data.Length)); }
        buffer.Unlock();
        buffer.CurrentLength = data.Length;

        var sample = MediaFactory.MFCreateSample();
        sample.AddBuffer(buffer);
        buffer.Dispose();
        sample.SampleTime = captureUs * 10; // 100 ns units; comes back out on the decoded frame
        if (keyframe) sample.Set(Native.MFSampleExtension_CleanPoint, 1u);
        return sample;
    }

    private void Drain(List<DecodedFrame> frames)
    {
        while (true)
        {
            var output = new OutputDataBuffer { StreamID = 0 };
            if (!_providesSamples)
            {
                var info = _mft.GetOutputStreamInfo(0);
                var s = MediaFactory.MFCreateSample();
                var b = MediaFactory.MFCreateMemoryBuffer(Math.Max(info.Size, _outStride * _outH * 3 / 2));
                s.AddBuffer(b);
                b.Dispose();
                output.Sample = s;
            }

            var hr = _mft.ProcessOutput(ProcessOutputFlags.None, 1, ref output, out _);
            output.Events?.Dispose();

            if (hr.Code == Native.MF_E_TRANSFORM_NEED_MORE_INPUT)
            {
                if (!_providesSamples) output.Sample?.Dispose();
                return;
            }
            if (hr.Code == Native.MF_E_TRANSFORM_STREAM_CHANGE)
            {
                if (!_providesSamples) output.Sample?.Dispose();
                SelectOutputType();
                continue;
            }
            hr.CheckError();

            if (output.Sample is { } sample) frames.Add(Wrap(sample));
        }
    }

    private DecodedFrame Wrap(IMFSample sample)
    {
        var captureUs = sample.SampleTime / 10;
        using var buffer = sample.GetBufferByIndex(0);

        if (_d3d)
        {
            using var dxgi = buffer.QueryInterfaceOrNull<IMFDXGIBuffer>();
            if (dxgi != null)
            {
                var texPtr = dxgi.GetResource(Native.IID_ID3D11Texture2D);
                return new DecodedFrame
                {
                    Width = _dispW, Height = _dispH, SurfaceWidth = _outW, SurfaceHeight = _outH, CaptureUs = captureUs, ConfigId = _configId,
                    Texture = new ID3D11Texture2D(texPtr), Subresource = dxgi.SubresourceIndex,
                    Sample = sample, // keeps the decoder's surface alive until presented
                };
            }
        }

        // Software path: copy NV12 out and release the MF sample right away.
        buffer.Lock(out var ptr, out _, out var len);
        var bytes = new byte[len];
        Marshal.Copy(ptr, bytes, 0, len);
        buffer.Unlock();
        sample.Dispose();
        var stride = _outStride > 0 ? _outStride : _outW;
        return new DecodedFrame
        {
            Width = _dispW, Height = _dispH, SurfaceWidth = _outW, SurfaceHeight = _outH, CaptureUs = captureUs, ConfigId = _configId, Nv12 = bytes, Stride = stride,
        };
    }

    public void Dispose()
    {
        try { _mft.ProcessMessage(TMessageType.MessageNotifyEndStreaming, UIntPtr.Zero); } catch (SharpGenException) { }
        _mft.Dispose();
    }
}
