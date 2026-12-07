using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.MediaFoundation;
using static Vortice.Direct3D11.D3D11;

namespace Tethra.Media;

/// <summary>
/// One D3D11 device shared by the hardware decoder and the presenter, so decoded textures never
/// leave the GPU. Multithread protection is on because decode and present run on different threads.
/// </summary>
public sealed class D3DContext : IDisposable
{
    private static int _mfStarted;

    public ID3D11Device Device { get; }
    public ID3D11DeviceContext Context { get; }
    public ID3D11VideoDevice VideoDevice { get; }
    public ID3D11VideoContext VideoContext { get; }
    public IMFDXGIDeviceManager DeviceManager { get; }
    public bool IsHardware { get; }

    public D3DContext()
    {
        if (Interlocked.Exchange(ref _mfStarted, 1) == 0) MediaFactory.MFStartup(false).CheckError();

        FeatureLevel[] levels = [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1];
        var flags = DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport;

        var hr = D3D11CreateDevice(null, DriverType.Hardware, flags, levels, out ID3D11Device device, out ID3D11DeviceContext context);
        IsHardware = hr.Success;
        if (hr.Failure)
            D3D11CreateDevice(null, DriverType.Warp, DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport, levels, out device, out context).CheckError();

        Device = device!;
        Context = context!;

        using (var mt = Device.QueryInterface<ID3D11Multithread>())
            mt.SetMultithreadProtected(true);

        VideoDevice = Device.QueryInterface<ID3D11VideoDevice>();
        VideoContext = Context.QueryInterface<ID3D11VideoContext>();

        DeviceManager = MediaFactory.MFCreateDXGIDeviceManager();
        DeviceManager.ResetDevice(Device).CheckError();
    }

    public void Dispose()
    {
        DeviceManager.Dispose();
        VideoContext.Dispose();
        VideoDevice.Dispose();
        Context.Dispose();
        Device.Dispose();
    }
}

