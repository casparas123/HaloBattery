using System.IO.Ports;
using System.Runtime.CompilerServices;
using HaloBattery.Core.Transport;

namespace HaloBattery.Core.Providers.Vendors;

// EPOS | Sennheiser GSP 370 (#913): the dongle's CDC ACM settings port (interfaces 4+5), which
// Windows presents as a COM port. Discovery reuses the Sony INZONE adapter's SetupAPI listing
// (present Ports-class devices, COM name and USB VID/PID; nothing is opened while listing), called
// unchanged. Open refuses any port that is not 1395:009A at that moment, also for direct callers.
public sealed record EposGsp370Port(string Device, ushort? Vid, ushort? Pid);
public interface IEposGsp370SerialConnection : IDisposable
{
    void ResetInputBuffer();
    /// <summary>Bytes written; a write timeout throws IOException.</summary>
    int Write(ReadOnlySpan<byte> data);
    /// <summary>Up to <paramref name="count"/> bytes; empty after the read timeout.</summary>
    byte[] Read(int count);
}
public interface IEposGsp370SerialTransport
{
    bool Available => true;
    IReadOnlyList<EposGsp370Port> Ports();
    IEposGsp370SerialConnection Open(string device, int baudRate, int readTimeoutMilliseconds, int writeTimeoutMilliseconds);
}
public interface IEposGsp370PortDiscovery { IReadOnlyList<EposGsp370Port> Ports(); }

public sealed class EposGsp370SerialTransport : IEposGsp370SerialTransport
{
    private readonly IEposGsp370PortDiscovery discovery;
    private readonly Func<string, int, int, int, IEposGsp370SerialConnection> open;
    public EposGsp370SerialTransport(IEposGsp370PortDiscovery? discovery = null, Func<string, int, int, int, IEposGsp370SerialConnection>? openConnection = null)
    { this.discovery = discovery ?? new WindowsDiscovery(); open = openConnection ?? OpenNative; }
    public static IEposGsp370SerialTransport FromTransport(IHidTransport? transport)
    {
        if (transport is IEposGsp370SerialTransport supplied) return supplied;
        if (transport is null || transport is HidApiNative native && NativeApi(native) is PInvokeHidApi) return new EposGsp370SerialTransport();
        // Never replace an injected HID fake or an opaque caller cache with real COM discovery.
        return new Unavailable();
    }
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "api")]
    private static extern ref IHidApi NativeApi(HidApiNative transport);
    public IReadOnlyList<EposGsp370Port> Ports() => discovery.Ports();
    public IEposGsp370SerialConnection Open(string device, int baudRate, int readTimeoutMilliseconds, int writeTimeoutMilliseconds)
    {
        // Recheck identity immediately before activation, including direct callers of this adapter.
        if (!discovery.Ports().Any(p => EposGsp370Provider.IsDongle(p.Vid, p.Pid) && string.Equals(p.Device, device, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Not an EPOS GSP 370 serial port.");
        return open(device, baudRate, readTimeoutMilliseconds, writeTimeoutMilliseconds);
    }
    private static IEposGsp370SerialConnection OpenNative(string device, int baud, int readTimeout, int writeTimeout)
    {
        var port = CreatePort(device, baud, readTimeout, writeTimeout);
        try { port.Open(); return new Connection(port); } catch { port.Dispose(); throw; }
    }
    /// <summary>The unopened port: 8N1, no flow control. DTR and RTS are asserted as a Linux tty open
    /// does (both sources open the port that way); SerialPort leaves them low otherwise, and a CDC ACM
    /// device may hold its output until the host raises DTR.</summary>
    internal static SerialPort CreatePort(string device, int baud, int readTimeout, int writeTimeout) =>
        new(device, baud, Parity.None, 8, StopBits.One)
        {
            Handshake = Handshake.None, DtrEnable = true, RtsEnable = true,
            ReadTimeout = readTimeout, WriteTimeout = writeTimeout,
        };
    private sealed class WindowsDiscovery : IEposGsp370PortDiscovery
    {
        private readonly SonyInzoneWindowsPortDiscovery ports = new();
        public IReadOnlyList<EposGsp370Port> Ports() => ports.Ports().Select(p => new EposGsp370Port(p.Device, p.Vid, p.Pid)).ToArray();
    }
    private sealed class Connection(SerialPort port) : IEposGsp370SerialConnection
    {
        private readonly object gate = new(); private bool disposed;
        public void ResetInputBuffer() { lock (gate) { ObjectDisposedException.ThrowIf(disposed, this); port.DiscardInBuffer(); } }
        public int Write(ReadOnlySpan<byte> data)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this); byte[] copy = data.ToArray();
                try { port.Write(copy, 0, copy.Length); return copy.Length; } catch (TimeoutException e) { throw new IOException("EPOS GSP 370 serial write timed out.", e); }
            }
        }
        public byte[] Read(int count)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this); if (count <= 0) return [];
                var buffer = new byte[count];
                try { int n = port.Read(buffer, 0, count); return buffer[..n]; } catch (TimeoutException) { return []; }
            }
        }
        public void Dispose() { lock (gate) { if (disposed) return; disposed = true; port.Dispose(); } }
    }
    private sealed class Unavailable : IEposGsp370SerialTransport
    {
        public bool Available => false;
        public IReadOnlyList<EposGsp370Port> Ports() => [];
        public IEposGsp370SerialConnection Open(string device, int baudRate, int readTimeoutMilliseconds, int writeTimeoutMilliseconds) => throw new IOException("EPOS GSP 370 serial backend unavailable.");
    }
}
