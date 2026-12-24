using System.ComponentModel;
using HaloBattery.Core.Abstractions;
using HaloBattery.Core.Providers.Vendors.Shared;

namespace HaloBattery.Core.Providers.Vendors;

// EPOS | Sennheiser GSP 370 (#913): wireless headset on the 1395:009A dongle. The dongle has no
// battery read over HID (interface 3 is consumer control only, never opened here); the EPOS Gaming
// Suite talks to it over the dongle's CDC ACM serial port (interfaces 4+5, a COM port on Windows).
// Facts only, no code, from three sources that agree:
//   kaffeewolf/HeadsetControl branch add-gsp370-support @ e9231bf2677382b1254aa082240e2c6a015ae101,
//     lib/devices/sennheiser_gsp370.hpp (GPL-3.0; command bytes captured from the Gaming Suite,
//     tested on Linux),
//   NasirA1991/gsp370-tray @ eaf6ae491db5fa5d6300b75996695a714afc5fe5, docs/protocol.md (MIT; the
//     #913 reporter's project, hardware check returned battery=84),
//   hiyufan/eposctl @ 783d8166f49ed9f198f6c5efeef90415b5576ec6 (MIT; same framing, model untested).
// Serial 921600 8N1, no flow control. Command 01 <opcode> FC <len> <params>; reply
// 04 0E <len> 01 <opcode> FC <status> <values>, len counting the bytes after it. Battery: send
// 01 9C FC 00, reply 04 0E 05 01 9C FC 00 <0..100>. Status 00 = success, 0C = headset switched off
// or out of range, anything else = failure. The dongle also sends unrelated events (04 E9 00,
// 04 E8 00); the reader scans for the battery reply's header and skips the rest, and parses a
// reply only once all of its bytes have arrived. No charging flag is known, so charging is unknown.
// Read-only: this reader sends exactly one frame, the battery query, and only to a port whose USB
// id is 1395:009A at that moment. Never the sidetone commands (A0/A1/A2), never any other opcode
// (unknown opcodes could reach the firmware-update path). EPOS's config also lists 1395:00AB as a
// GSP 370; it has no owner to test it, so it is not read.
// The port is exclusive on Windows (the Gaming Suite can't open it while Halo holds it, and Halo
// gets "access denied" while the suite holds it), so the reader opens it at most once a minute and
// reports the cached reading in between. Unverified in Halo.
public sealed class EposGsp370Provider : IDeviceProvider
{
    public const ushort VendorId = 0x1395, ProductId = 0x009a;
    public const string Key = "epos:009a", DisplayName = "EPOS GSP 370", Via = "2.4 GHz receiver";
    public const byte BatteryOpcode = 0x9c, StatusOk = 0x00, StatusHeadsetOff = 0x0c;
    public const int BaudRate = 921600, ReadTimeoutMilliseconds = 100, WriteTimeoutMilliseconds = 500;
    public const int SettleMilliseconds = 500, GapMilliseconds = 100, ReplyTimeoutMilliseconds = 1500;
    /// <summary>At most one serial read per minute (the port is exclusive).</summary>
    public const double ReadIntervalSeconds = 60;
    /// <summary>A failed read keeps the last level greyed for this long, then the icon goes.</summary>
    public const double RetainSeconds = 300;
    private const int TraceBytes = 32;

    public enum BatteryResult { Incomplete, Level, HeadsetOff, Failed, Invalid }

    private readonly IEposGsp370SerialTransport serial;
    private readonly IClock clock;
    private readonly Func<double> monotonic;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly List<string> diagnostics = [];
    private int? lastLevel;      // the last good level, shown live or greyed
    private double lastGoodAt;   // poll time of that reading
    private bool live;           // the latest read gave that level
    private double? lastReadAt;  // poll time of the latest serial read (any outcome)
    public string Name => "epos_gsp370";
    public IReadOnlyList<string> Diagnostics => diagnostics.ToArray();

    public EposGsp370Provider(IEposGsp370SerialTransport? serial = null, IClock? clock = null, Func<double>? monotonicSeconds = null)
    {
        this.serial = serial ?? new EposGsp370SerialTransport(); this.clock = clock ?? new SystemClock();
        monotonic = ProviderMonotonic.Resolve(monotonicSeconds, clock);
    }

    /// <summary>The only USB id this reader opens.</summary>
    public static bool IsDongle(ushort? vid, ushort? pid) => vid == VendorId && pid == ProductId;

    /// <summary>The battery query 01 9C FC 00, the only frame this reader ever sends.</summary>
    public static byte[] BatteryCommand() => [0x01, BatteryOpcode, 0xfc, 0x00];

    /// <summary>Scans <paramref name="received"/> for the first complete battery reply
    /// (04 0E len 01 9C FC status values) and interprets it. Other bytes (events, replies to other
    /// opcodes) are skipped; a reply whose bytes have not all arrived yet is Incomplete.</summary>
    public static (BatteryResult Result, int? Level, byte? Status) ParseBattery(ReadOnlySpan<byte> received)
    {
        for (int i = 0; i + 6 < received.Length; i++)
        {
            if (received[i] != 0x04 || received[i + 1] != 0x0e || received[i + 3] != 0x01 || received[i + 4] != BatteryOpcode || received[i + 5] != 0xfc) continue;
            int length = received[i + 2];
            if (length < 4) continue;
            int end = i + 3 + length;
            if (end > received.Length) return (BatteryResult.Incomplete, null, null);
            byte status = received[i + 6];
            var values = received[(i + 7)..end];
            if (status == StatusHeadsetOff) return (BatteryResult.HeadsetOff, null, status);
            if (status != StatusOk) return (BatteryResult.Failed, null, status);
            if (values.Length != 1 || values[0] > 100) return (BatteryResult.Invalid, values.Length == 1 ? values[0] : null, status);
            return (BatteryResult.Level, values[0], status);
        }
        return (BatteryResult.Incomplete, null, null);
    }

    public async Task<IReadOnlyList<DeviceStatus>> PollAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return await Poll(cancellationToken).ConfigureAwait(false); }
        finally { gate.Release(); }
    }

    private async Task<IReadOnlyList<DeviceStatus>> Poll(CancellationToken token)
    {
        diagnostics.Clear(); token.ThrowIfCancellationRequested();
        if (!serial.Available) { diagnostics.Add("[EPOS GSP 370] serial transport is unavailable"); return []; }
        IReadOnlyList<EposGsp370Port> ports;
        try { ports = serial.Ports(); }
        catch (Exception e) when (e is not OperationCanceledException) { diagnostics.Add($"[EPOS GSP 370] port list: {e.Message}"); return Current(monotonic()); }
        var dongles = ports.Where(p => IsDongle(p.Vid, p.Pid)).ToArray();
        if (dongles.Length == 0) { lastLevel = null; live = false; lastReadAt = null; return []; }   // unplugged: forget it
        var port = dongles[0];
        double now = monotonic();
        diagnostics.Add($"[EPOS GSP 370] {port.Device} {VendorId:x4}:{ProductId:x4}" + (dongles.Length > 1 ? $" ({dongles.Length} dongles; reading this one only)" : ""));
        if (lastReadAt is double readAt && now - readAt < ReadIntervalSeconds)
        {
            diagnostics.Add($"  read {now - readAt:0} s ago; reusing that result (one read a minute)");
            return Current(now);
        }
        var (result, level, failure) = await Exchange(port.Device, token).ConfigureAwait(false);
        lastReadAt = now;
        switch (result)
        {
            case BatteryResult.Level:
                lastLevel = level; lastGoodAt = now; live = true;
                diagnostics.Add($"  {level}%");
                break;
            case BatteryResult.HeadsetOff:
                // Switched off or out of range: no icon (like other headsets that report "off").
                lastLevel = null; live = false;
                diagnostics.Add($"  headset off (status {StatusHeadsetOff:x2})");
                break;
            default:
                live = false;
                diagnostics.Add("  " + failure);
                break;
        }
        return Current(now);
    }

    /// <summary>The cached reading at <paramref name="now"/>: live after a good read, greyed for up
    /// to <see cref="RetainSeconds"/> after it when later reads failed, otherwise nothing.</summary>
    private IReadOnlyList<DeviceStatus> Current(double now)
    {
        if (lastLevel is not int level) return [];
        if (live) return [new(Key, DisplayName, level, false, true, Name, Kind: "headset", Via: Via, ChargingKnown: false)];
        if (now - lastGoodAt <= RetainSeconds)
        {
            diagnostics.Add($"  keeping the last level ({level}%) greyed, read {now - lastGoodAt:0} s ago (up to {RetainSeconds:0} s)");
            return [new(Key, DisplayName, level, false, false, Name, Kind: "headset", Via: Via, ChargingKnown: false, Asleep: true)];
        }
        diagnostics.Add($"  last level is older than {RetainSeconds:0} s; not shown");
        lastLevel = null;
        return [];
    }

    /// <summary>One read: open, settle, flush input, gap, the battery query, then input until a
    /// complete battery reply or the reply deadline. The port is closed in every case.</summary>
    private async Task<(BatteryResult Result, int? Level, string Failure)> Exchange(string device, CancellationToken token)
    {
        try
        {
            using var connection = serial.Open(device, BaudRate, ReadTimeoutMilliseconds, WriteTimeoutMilliseconds);
            await clock.DelayAsync(TimeSpan.FromMilliseconds(SettleMilliseconds), token).ConfigureAwait(false);
            connection.ResetInputBuffer();
            await clock.DelayAsync(TimeSpan.FromMilliseconds(GapMilliseconds), token).ConfigureAwait(false);
            byte[] command = BatteryCommand();
            int written = connection.Write(command);
            diagnostics.Add($"  sent {Hex(command)}");
            if (written != command.Length) return (BatteryResult.Failed, null, "incomplete serial write");
            var received = new List<byte>();
            double deadline = monotonic() + ReplyTimeoutMilliseconds / 1000.0;
            var parsed = (Result: BatteryResult.Incomplete, Level: (int?)null, Status: (byte?)null);
            while (monotonic() < deadline)
            {
                token.ThrowIfCancellationRequested();
                byte[] chunk = connection.Read(64);
                if (chunk.Length == 0) continue;
                received.AddRange(chunk);
                parsed = ParseBattery(received.ToArray());
                if (parsed.Result != BatteryResult.Incomplete) break;
            }
            diagnostics.Add(received.Count == 0 ? "  received nothing" : $"  received {Hex(received.Take(TraceBytes))} ({received.Count} bytes)");
            return parsed.Result switch
            {
                BatteryResult.Incomplete => (parsed.Result, null, $"no reply within {ReplyTimeoutMilliseconds} ms"),
                BatteryResult.Failed => (parsed.Result, null, $"status {parsed.Status:x2}"),
                BatteryResult.Invalid => (parsed.Result, null, parsed.Level is int raw ? $"battery value {raw} is out of range" : "unexpected reply length"),
                _ => (parsed.Result, parsed.Level, ""),
            };
        }
        catch (UnauthorizedAccessException e)
        { return (BatteryResult.Failed, null, $"port busy: {e.Message} (close the EPOS Gaming Suite, which holds the same port)"); }
        catch (Exception e) when (e is IOException or ArgumentException or InvalidOperationException or TimeoutException or Win32Exception)
        { return (BatteryResult.Failed, null, $"serial: {e.Message}"); }
    }

    private static string Hex(IEnumerable<byte> data) => string.Join(" ", data.Select(b => b.ToString("x2")));
}
