using Tethra.Protocol;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Devices.Enumeration;
using Windows.Networking.Sockets;

namespace Tethra.Media.Transports;

/// <summary>
/// Finds a paired phone that is currently offering the Tethra RFCOMM service and connects to it.
/// Only paired devices whose Bluetooth class is "phone" are queried, so headphones, mice etc.
/// are never paged.
/// </summary>
public sealed class BluetoothRfcommClient
{
    private static readonly RfcommServiceId ServiceId = RfcommServiceId.FromUuid(ProtocolConstants.RfcommServiceId);

    public sealed record Connection(StreamSocket Socket, Stream Stream, string DeviceName) : IDisposable
    {
        public void Dispose()
        {
            Stream.Dispose();
            Socket.Dispose();
        }
    }

    public async Task<Connection?> TryConnectAsync(CancellationToken ct)
    {
        DeviceInformationCollection paired;
        try
        {
            paired = await DeviceInformation.FindAllAsync(BluetoothDevice.GetDeviceSelectorFromPairingState(true)).AsTask(ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return null; // no Bluetooth radio / turned off
        }

        foreach (var info in paired)
        {
            ct.ThrowIfCancellationRequested();
            using var device = await BluetoothDevice.FromIdAsync(info.Id).AsTask(ct);
            if (device == null || device.ClassOfDevice.MajorClass != BluetoothMajorClass.Phone) continue;

            // Uncached: the service only exists while the phone is sharing.
            var result = await device.GetRfcommServicesForIdAsync(ServiceId, BluetoothCacheMode.Uncached).AsTask(ct);
            if (result.Error != BluetoothError.Success || result.Services.Count == 0)
            {
                Log.Write($"Bluetooth: {device.Name} has no Tethra service right now ({result.Error}, {device.ConnectionStatus})");
                continue;
            }
            Log.Write($"Bluetooth: found Tethra on {device.Name}, connecting");

            var service = result.Services[0];
            var socket = new StreamSocket();
            try
            {
                await socket.ConnectAsync(service.ConnectionHostName, service.ConnectionServiceName,
                    SocketProtectionLevel.BluetoothEncryptionAllowNullAuthentication).AsTask(ct);
                // Buffer size 0: no extra buffering layer between us and the radio.
                var stream = new DuplexStream(socket.InputStream.AsStreamForRead(0), socket.OutputStream.AsStreamForWrite(0));
                return new Connection(socket, stream, device.Name);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                Log.Write($"RFCOMM connect to {device.Name} failed", e);
                socket.Dispose();
            }
        }
        return null;
    }
}

/// <summary>Joins a read stream and a write stream into one bidirectional Stream.</summary>
public sealed class DuplexStream(Stream input, Stream output) : Stream
{
    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => input.Read(buffer, offset, count);
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => input.ReadAsync(buffer, ct);
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => input.ReadAsync(buffer, offset, count, ct);
    public override void Write(byte[] buffer, int offset, int count) => output.Write(buffer, offset, count);
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => output.WriteAsync(buffer, ct);
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => output.WriteAsync(buffer, offset, count, ct);
    public override void Flush() => output.Flush();
    public override Task FlushAsync(CancellationToken ct) => output.FlushAsync(ct);
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            input.Dispose();
            output.Dispose();
        }
        base.Dispose(disposing);
    }
}
