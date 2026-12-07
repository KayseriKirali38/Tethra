using System.Globalization;
using System.Net.Sockets;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Microsoft.Windows.ApplicationModel.Resources;
using Tethra.Media;
using Tethra.Media.Transports;
using Tethra.Protocol;

namespace Tethra.App;

public sealed partial class MainWindow : Window
{
    private readonly AppOptions _options;
    private readonly ResourceLoader _strings = new();
    private readonly DispatcherQueue _ui;
    private readonly CancellationTokenSource _cts = new();
    private readonly D3DContext _d3d;
    private readonly VideoPresenter _presenter;
    private readonly StreamWriter? _statsLog;
    private readonly AppSettings _settings;

    public MainWindow(AppOptions options, AppSettings settings)
    {
        _options = options;
        _settings = settings;
        InitializeComponent();
        _ui = DispatcherQueue.GetForCurrentThread();

        Title = _strings.GetString("AppTitle");
        AppWindow.SetIcon("Assets/Tethra.ico");
        // XamlRoot isn't ready yet, so read the monitor DPI from the window itself.
        var scale = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96.0;
        if (scale <= 0) scale = 1.0;
        AppWindow.Resize(new Windows.Graphics.SizeInt32((int)(1100 * scale), (int)(720 * scale)));

        _d3d = new D3DContext();
        _presenter = new VideoPresenter(_d3d);
        SwapChainPanelInterop.SetSwapChain(VideoPanel, _presenter.SwapChainPointer);
        VideoPanel.SizeChanged += (_, _) => UpdatePresenterSize();
        VideoPanel.CompositionScaleChanged += (_, _) => UpdatePresenterSize();

        if (options.StatsLog != null)
        {
            _statsLog = new StreamWriter(options.StatsLog, append: false) { AutoFlush = true };
            _statsLog.WriteLine("time,link,width,height,fps,skipped,mbps,latency_p50_ms,latency_p95_ms,rtt_ms,hw_decode");
        }
        if (options.ShowStats) StatsPanel.Visibility = Visibility.Visible;
        if (options.Fullscreen) SetFullscreen(true);

        Closed += OnClosed;
        _ = ConnectLoopAsync(_cts.Token);
    }

    private void UpdatePresenterSize()
    {
        var w = (int)Math.Round(VideoPanel.ActualWidth * VideoPanel.CompositionScaleX);
        var h = (int)Math.Round(VideoPanel.ActualHeight * VideoPanel.CompositionScaleY);
        if (w > 0 && h > 0) _presenter.Resize(w, h, VideoPanel.CompositionScaleX, VideoPanel.CompositionScaleY);
    }

    /// <summary>
    /// Finds a phone and keeps the stream running, reconnecting forever.
    /// Default: Android over USB via adb. With --connect host:port: plain TCP (the test source).
    /// </summary>
    private async Task ConnectLoopAsync(CancellationToken ct)
    {
        var hello = new Hello(ProtocolConstants.Version, PeerRole.Receiver, PeerPlatform.Windows,
            ProtocolConstants.CapH264 | ProtocolConstants.CapAckFlow | ProtocolConstants.CapPairing,
            _settings.DeviceIdBytes, Environment.MachineName);
        var adb = new AdbClient(AdbClient.FindAdb());
        var bluetooth = new BluetoothRfcommClient();

        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var link = await TryConnectAsync(adb, bluetooth, ct);
                if (link == null)
                {
                    _ui.TryEnqueue(OnIdle);
                    await Task.Delay(700, ct);
                    continue;
                }

                var session = new ReceiverSession(link.Stream, _d3d, _presenter, hello)
                {
                    AllowHardwareDecode = !_options.NoHwDecode,
                    RequirePairing = link.Kind != LinkKind.Test,
                    IsPaired = h => _settings.IsPaired(Convert.ToHexStringLower(h.DeviceId)),
                    Paired = h => _settings.RememberPaired(Convert.ToHexStringLower(h.DeviceId), h.DeviceName),
                    ConfirmPairing = ConfirmPairingAsync,
                };
                session.ConfigChanged += cfg => _ui.TryEnqueue(() => OnStreaming(session.Remote, link.Kind));
                session.Stats += s => _ui.TryEnqueue(() => OnStats(s, link.Kind));

                using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var watcher = link.Kind == LinkKind.Bluetooth && _settings.Connection == ConnectionMode.Auto
                    ? WatchForCableAsync(adb, sessionCts)
                    : Task.CompletedTask;
                try
                {
                    await session.RunAsync(sessionCts.Token);
                }
                finally
                {
                    sessionCts.Cancel();
                    await watcher.ContinueWith(_ => { });
                }
            }
            catch (PairingDeclinedException)
            {
                // The phone stops sharing when declined, so this won't ask again on its own.
            }
            catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException or ProtocolException or EndOfStreamException)
            {
                // Not connected / connection lost: fall through to idle and retry.
            }
            catch (Exception ex)
            {
                Log.Write("Session failed", ex);
            }

            if (_pendingCable != null) continue; // switching to the cable: no idle flash, no delay
            _ui.TryEnqueue(OnIdle);
            try { await Task.Delay(500, ct); } catch (OperationCanceledException) { }
        }
    }

    private enum LinkKind { Cable, Bluetooth, Test }

    private sealed record Link(LinkKind Kind, Stream Stream, IDisposable Owner) : IDisposable
    {
        public void Dispose()
        {
            Stream.Dispose();
            Owner.Dispose();
        }
    }

    private bool _adbStarted;
    private long _nextBluetoothScan;

    /// <summary>Cable first (it's faster); Bluetooth only when no cable phone is sharing.</summary>
    private async Task<Link?> TryConnectAsync(AdbClient adb, BluetoothRfcommClient bluetooth, CancellationToken ct)
    {
        if (_options.Host != null)
        {
            var client = new TcpClient { NoDelay = true, ReceiveBufferSize = 1 << 20 };
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(1500);
                await client.ConnectAsync(_options.Host, _options.Port, timeout.Token);
                return new Link(LinkKind.Test, client.GetStream(), client);
            }
            catch (Exception e) when (e is SocketException or OperationCanceledException)
            {
                client.Dispose();
                return null;
            }
        }

        if (Interlocked.Exchange(ref _pendingCable, null) is { } cable) return cable;

        var mode = _settings.Connection;
        if (mode != ConnectionMode.Bluetooth && await TryAdbAsync(adb, ct) is { } usb)
            return new Link(LinkKind.Cable, usb.Stream, usb.Client);

        // A Bluetooth service lookup pages the phone, so don't do it on every pass.
        if (mode != ConnectionMode.Cable && Environment.TickCount64 >= _nextBluetoothScan)
        {
            _nextBluetoothScan = Environment.TickCount64 + 3000;
            if (await bluetooth.TryConnectAsync(ct) is { } bt) return new Link(LinkKind.Bluetooth, bt.Stream, bt);
        }
        return null;
    }

    private Link? _pendingCable;

    /// <summary>
    /// While streaming over Bluetooth, look for the phone on the cable every 3 s. The phone hands
    /// the stream to a cable connection itself; we only have to open it and end the Bluetooth one.
    /// </summary>
    private async Task WatchForCableAsync(AdbClient adb, CancellationTokenSource session)
    {
        var ct = session.Token;
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(3000, ct);
            if (await TryAdbAsync(adb, ct) is { } usb)
            {
                Log.Write("Cable found while on Bluetooth: switching");
                _pendingCable = new Link(LinkKind.Cable, usb.Stream, usb.Client);
                session.Cancel();
                return;
            }
        }
    }

    private async Task<(TcpClient Client, Stream Stream)?> TryAdbAsync(AdbClient adb, CancellationToken ct)
    {
        if (!_adbStarted)
        {
            _adbStarted = await adb.EnsureServerAsync(ct);
            if (!_adbStarted) return null;
        }
        IReadOnlyList<AdbDevice> devices;
        try { devices = await adb.ListDevicesAsync(ct); }
        catch (SocketException) { _adbStarted = false; return null; } // adb server went away

        foreach (var d in devices.Where(d => d.IsReady))
        {
            try
            {
                return await adb.OpenLocalAbstractAsync(d.Serial, ProtocolConstants.AdbSocketName, ct);
            }
            catch (AdbException)
            {
                // Phone connected but not sharing yet ("connection refused"): keep waiting.
            }
        }
        return null;
    }

    private void OnStreaming(Hello? remote, LinkKind kind)
    {
        IdlePanel.Visibility = Visibility.Collapsed;
        VideoHost.Visibility = Visibility.Visible;
        StatusPill.Visibility = Visibility.Visible;
        TransportIcon.Glyph = kind == LinkKind.Bluetooth ? "" : ""; // Bluetooth / cable
        var key = kind == LinkKind.Bluetooth ? "StatusConnectedBluetooth" : "StatusConnectedCable";
        StatusText.Text = string.Format(CultureInfo.CurrentCulture, _strings.GetString(key), remote?.DeviceName ?? "");
        UpdatePresenterSize();
    }

    private void OnIdle()
    {
        _presenter.Clear();
        VideoHost.Visibility = Visibility.Collapsed;
        StatusPill.Visibility = Visibility.Collapsed;
        IdlePanel.Visibility = Visibility.Visible;
    }

    private void OnStats(ReceiverStats s, LinkKind kind)
    {
        StatsText.Text = string.Format(CultureInfo.InvariantCulture,
            "{0}x{1}  rot {2}°\n{3:F0} fps  ({4} skipped)\n{5:F2} Mbps\nlatency p50 {6:F1} ms  p95 {7:F1} ms\nrtt {8:F1} ms\ndecode {9}",
            s.Width, s.Height, s.Rotation, s.Fps, s.Skipped, s.Mbps, s.LatencyP50Ms, s.LatencyP95Ms, s.RttMs,
            s.HardwareDecode ? "GPU" : "CPU");

        _statsLog?.WriteLine(string.Format(CultureInfo.InvariantCulture,
            "{0:O},{10},{1},{2},{3:F1},{4},{5:F3},{6:F2},{7:F2},{8:F2},{9}",
            DateTime.UtcNow, s.Width, s.Height, s.Fps, s.Skipped, s.Mbps, s.LatencyP50Ms, s.LatencyP95Ms, s.RttMs, s.HardwareDecode, kind));
    }

    private void SetFullscreen(bool on) =>
        AppWindow.SetPresenter(on ? AppWindowPresenterKind.FullScreen : AppWindowPresenterKind.Default);

    private bool IsFullscreen => AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;

    private void OnToggleFullscreen(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        SetFullscreen(!IsFullscreen);
        args.Handled = true;
    }

    private void OnExitFullscreen(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (IsFullscreen) SetFullscreen(false);
        args.Handled = true;
    }

    private void OnToggleStats(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        StatsPanel.Visibility = StatsPanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        args.Handled = true;
    }

    private void OnVideoDoubleTapped(object sender, DoubleTappedRoutedEventArgs e) => SetFullscreen(!IsFullscreen);

    private void OnClosed(object sender, WindowEventArgs args)
    {
        _cts.Cancel();
        _presenter.Dispose();
        _d3d.Dispose();
        _statsLog?.Dispose();
        // Pending WinRT Bluetooth lookups otherwise keep the process alive for ~10 s after the
        // window is gone, which also blocks "Restart now". Everything worth saving is saved.
        Environment.Exit(0);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);
}
