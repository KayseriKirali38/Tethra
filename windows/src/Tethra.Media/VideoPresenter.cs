using System.Numerics;
using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using Vortice;
using Tethra.Protocol;

namespace Tethra.Media;

/// <summary>
/// Presents decoded frames on a composition swap chain (for a XAML SwapChainPanel).
/// Low-latency rules: flip model, max frame latency 1, waitable swap chain, and only the newest
/// frame is drawn at each vsync. Older undrawn frames are counted as skipped and released.
/// Scaling keeps the aspect ratio (letterbox/pillarbox) and is done by the GPU video processor,
/// which also converts NV12 to BGRA.
/// </summary>
public sealed class VideoPresenter : IDisposable
{
    private readonly D3DContext _ctx;
    private readonly IDXGISwapChain2 _swap;
    private readonly IntPtr _waitable;
    private readonly Thread _thread;
    private readonly AutoResetEvent _wake = new(false);
    private readonly Lock _lock = new();
    private volatile bool _running = true;

    private DecodedFrame? _pending;
    private DecodedFrame? _current;
    private bool _resizePending = true;
    private int _reqW = 64, _reqH = 64;
    private float _scaleX = 1, _scaleY = 1;
    private int _bufW = 64, _bufH = 64;

    private ID3D11VideoProcessorEnumerator? _vpEnum;
    private ID3D11VideoProcessor? _vp;
    private ID3D11VideoProcessorOutputView? _outView;
    private (int inW, int inH, int outW, int outH) _vpKey;
    private ID3D11Texture2D? _uploadTex;

    private long _presented, _skipped;

    /// <summary>Converts a sender capture timestamp to this machine's clock. Null until known.</summary>
    public Func<long, long>? ToLocalClock { get; set; }

    /// <summary>Raised on the render thread after each present with the frame's latency in Âµs (or -1).</summary>
    public event Action<long>? FramePresented;

    public long PresentedCount => Interlocked.Read(ref _presented);
    public long SkippedCount => Interlocked.Read(ref _skipped);

    /// <summary>Native IDXGISwapChain pointer for ISwapChainPanelNative::SetSwapChain.</summary>
    public IntPtr SwapChainPointer => _swap.NativePointer;

    public VideoPresenter(D3DContext ctx)
    {
        _ctx = ctx;
        using var dxgiDevice = ctx.Device.QueryInterface<IDXGIDevice>();
        using var adapter = dxgiDevice.GetAdapter();
        using var factory = adapter.GetParent<IDXGIFactory2>();

        var desc = new SwapChainDescription1
        {
            Width = (uint)_bufW,
            Height = (uint)_bufH,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            BufferUsage = Usage.RenderTargetOutput,
            BufferCount = 2,
            Scaling = Scaling.Stretch,
            SwapEffect = SwapEffect.FlipSequential,
            AlphaMode = AlphaMode.Ignore,
            Flags = SwapChainFlags.FrameLatencyWaitableObject,
        };
        using (var sc1 = factory.CreateSwapChainForComposition(ctx.Device, desc))
            _swap = sc1.QueryInterface<IDXGISwapChain2>();

        _swap.MaximumFrameLatency = 1;
        _waitable = _swap.FrameLatencyWaitableObject;

        _thread = new Thread(RenderLoop) { IsBackground = true, Name = "Tethra render", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    /// <summary>Hands a frame to the presenter. Takes ownership.</summary>
    public void Submit(DecodedFrame frame)
    {
        DecodedFrame? dropped;
        lock (_lock)
        {
            dropped = _pending;
            _pending = frame;
        }
        if (dropped != null)
        {
            dropped.Dispose();
            Interlocked.Increment(ref _skipped);
        }
        _wake.Set();
    }

    /// <summary>Panel size in physical pixels plus its DPI scale (call from the UI thread on SizeChanged / CompositionScaleChanged).</summary>
    public void Resize(int pixelWidth, int pixelHeight, float scaleX, float scaleY)
    {
        lock (_lock)
        {
            _reqW = Math.Max(1, pixelWidth);
            _reqH = Math.Max(1, pixelHeight);
            _scaleX = scaleX <= 0 ? 1 : scaleX;
            _scaleY = scaleY <= 0 ? 1 : scaleY;
            _resizePending = true;
        }
        _wake.Set();
    }

    /// <summary>Clears the screen (e.g. on disconnect).</summary>
    public void Clear()
    {
        DecodedFrame? p;
        lock (_lock) { p = _pending; _pending = null; _clearPending = true; }
        p?.Dispose();
        _wake.Set();
    }

    private bool _clearPending;

    private void RenderLoop()
    {
        while (_running)
        {
            _wake.WaitOne(250);
            if (!_running) break;

            // Only take the swap chain's "ready" signal when we are certain to present afterwards:
            // every wait must be paired with a Present, or the waitable runs dry and each later
            // wait stalls for the full timeout. (Work is only ever added, never removed, by other threads.)
            lock (_lock)
                if (_pending == null && !_resizePending && !_clearPending) continue;

            // Wait until the swap chain can accept a frame (never queue more than one).
            WaitForSingleObjectEx(_waitable, 1000, true);

            DecodedFrame? frame;
            bool resize, clear;
            int w, h; float sx, sy;
            lock (_lock)
            {
                frame = _pending; _pending = null;
                resize = _resizePending; _resizePending = false;
                clear = _clearPending; _clearPending = false;
                w = _reqW; h = _reqH; sx = _scaleX; sy = _scaleY;
            }

            var ok = true;
            try
            {
                if (resize) ApplyResize(w, h, sx, sy);
                if (clear) { _current?.Dispose(); _current = null; }
                if (frame != null) { _current?.Dispose(); _current = frame; }
                Draw(_current);
            }
            catch (Exception ex)
            {
                Log.Write("Render error", ex);
                ok = false;
            }

            // Always present after taking the waitable signal (see above), even if drawing failed.
            try { _swap.Present(1, PresentFlags.None); }
            catch (Exception ex) { Log.Write("Present error", ex); ok = false; }
            if (!ok) continue;

            if (frame != null)
            {
                Interlocked.Increment(ref _presented);
                var conv = ToLocalClock;
                var latency = conv == null ? -1 : MonoClock.NowUs - conv(frame.CaptureUs);
                FramePresented?.Invoke(latency);
            }
        }
    }

    private void ApplyResize(int w, int h, float sx, float sy)
    {
        if (w != _bufW || h != _bufH)
        {
            _outView?.Dispose(); _outView = null;
            _ctx.Context.ClearState();
            _ctx.Context.Flush();
            _swap.ResizeBuffers(2, (uint)w, (uint)h, Format.B8G8R8A8_UNorm, SwapChainFlags.FrameLatencyWaitableObject).CheckError();
            _bufW = w; _bufH = h;
        }
        // Buffer is in physical pixels; undo the panel's DPI scale so it maps 1:1 to the screen.
        _swap.MatrixTransform = Matrix3x2.CreateScale(1f / sx, 1f / sy);
    }

    private void Draw(DecodedFrame? frame)
    {
        using var back = _swap.GetBuffer<ID3D11Texture2D>(0);

        if (frame == null)
        {
            using var rtv = _ctx.Device.CreateRenderTargetView(back);
            _ctx.Context.ClearRenderTargetView(rtv, new Color4(0, 0, 0, 1));
            return;
        }

        ID3D11Texture2D input;
        uint slice;
        int surfW = frame.SurfaceWidth > 0 ? frame.SurfaceWidth : frame.Width;
        int surfH = frame.SurfaceHeight > 0 ? frame.SurfaceHeight : frame.Height;

        if (frame.Texture != null)
        {
            input = frame.Texture;
            slice = frame.Subresource;
        }
        else
        {
            input = Upload(frame, surfW, surfH);
            slice = 0;
        }

        EnsureProcessor(surfW, surfH, back);

        var vc = _ctx.VideoContext;
        var inDesc = new VideoProcessorInputViewDescription
        {
            FourCC = 0,
            ViewDimension = VideoProcessorInputViewDimension.Texture2D,
            Texture2D = new Texture2DVideoProcessorInputView { MipSlice = 0, ArraySlice = slice },
        };
        using var inView = _ctx.VideoDevice.CreateVideoProcessorInputView(input, _vpEnum!, inDesc);

        var dest = Letterbox(frame.Width, frame.Height, _bufW, _bufH);
        vc.VideoProcessorSetStreamSourceRect(_vp!, 0, true, new RawRect(0, 0, frame.Width, frame.Height));
        vc.VideoProcessorSetStreamDestRect(_vp!, 0, true, dest);
        vc.VideoProcessorSetOutputTargetRect(_vp!, true, new RawRect(0, 0, _bufW, _bufH));

        var stream = new VideoProcessorStream { Enable = true, InputSurface = inView };
        vc.VideoProcessorBlt(_vp!, _outView!, 0, 1, [stream]).CheckError();
    }

    private ID3D11Texture2D Upload(DecodedFrame frame, int w, int h)
    {
        if (_uploadTex == null || _uploadTex.Description.Width != w || _uploadTex.Description.Height != h)
        {
            _uploadTex?.Dispose();
            _uploadTex = null;
            // The video processor only accepts input views on textures it could have decoded into;
            // a shader-resource-only NV12 texture is rejected with E_INVALIDARG.
            foreach (var bind in new[] { BindFlags.Decoder, BindFlags.RenderTarget | BindFlags.ShaderResource })
            {
                try
                {
                    _uploadTex = _ctx.Device.CreateTexture2D(new Texture2DDescription
                    {
                        Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1, Format = Format.NV12,
                        SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default,
                        BindFlags = bind,
                    });
                    break;
                }
                catch (SharpGen.Runtime.SharpGenException ex)
                {
                    Log.Write($"NV12 upload texture with {bind} not supported", ex);
                }
            }
            if (_uploadTex == null) throw new InvalidOperationException("No usable NV12 upload texture");
        }
        var data = frame.Nv12!;
        unsafe
        {
            fixed (byte* p = data)
                _ctx.Context.UpdateSubresource(_uploadTex, 0, null, (IntPtr)p, (uint)frame.Stride, (uint)(frame.Stride * h));
        }
        return _uploadTex;
    }

    private void EnsureProcessor(int inW, int inH, ID3D11Texture2D back)
    {
        var key = (inW, inH, _bufW, _bufH);
        if (_vp != null && _vpKey == key && _outView != null) return;

        _outView?.Dispose(); _vp?.Dispose(); _vpEnum?.Dispose();

        var content = new VideoProcessorContentDescription
        {
            InputFrameFormat = VideoFrameFormat.Progressive,
            InputWidth = (uint)inW, InputHeight = (uint)inH,
            OutputWidth = (uint)_bufW, OutputHeight = (uint)_bufH,
            Usage = VideoUsage.PlaybackNormal,
        };
        _vpEnum = _ctx.VideoDevice.CreateVideoProcessorEnumerator(content);
        _vp = _ctx.VideoDevice.CreateVideoProcessor(_vpEnum, 0);
        _outView = _ctx.VideoDevice.CreateVideoProcessorOutputView(back, _vpEnum, new VideoProcessorOutputViewDescription
        {
            ViewDimension = VideoProcessorOutputViewDimension.Texture2D,
            Texture2D = new Texture2DVideoProcessorOutputView { MipSlice = 0 },
        });
        _vpKey = key;

        var vc = _ctx.VideoContext;
        vc.VideoProcessorSetStreamFrameFormat(_vp, 0, VideoFrameFormat.Progressive);
        vc.VideoProcessorSetStreamAutoProcessingMode(_vp, 0, false);
        // Phones encode BT.709 limited range for HD content.
        vc.VideoProcessorSetStreamColorSpace(_vp, 0, new VideoProcessorColorSpace { YCbCr_Matrix = 1, Nominal_Range = 1 });
        vc.VideoProcessorSetOutputColorSpace(_vp, new VideoProcessorColorSpace { RGB_Range = 0 });
        vc.VideoProcessorSetOutputBackgroundColor(_vp, false, new VideoColor { Rgba = new VideoColorRgba { R = 0, G = 0, B = 0, A = 1 } });
    }

    /// <summary>Largest rectangle with the source aspect ratio that fits, centered.</summary>
    public static RawRect Letterbox(int srcW, int srcH, int dstW, int dstH)
    {
        if (srcW <= 0 || srcH <= 0) return new RawRect(0, 0, dstW, dstH);
        var scale = Math.Min((double)dstW / srcW, (double)dstH / srcH);
        var w = (int)Math.Round(srcW * scale);
        var h = (int)Math.Round(srcH * scale);
        var x = (dstW - w) / 2;
        var y = (dstH - h) / 2;
        return new RawRect(x, y, x + w, y + h);
    }

    public void Dispose()
    {
        _running = false;
        _wake.Set();
        _thread.Join(2000);
        lock (_lock) { _pending?.Dispose(); _pending = null; }
        _current?.Dispose();
        _outView?.Dispose(); _vp?.Dispose(); _vpEnum?.Dispose(); _uploadTex?.Dispose();
        _swap.Dispose();
        _wake.Dispose();
    }

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObjectEx(IntPtr handle, uint ms, bool alertable);
}


