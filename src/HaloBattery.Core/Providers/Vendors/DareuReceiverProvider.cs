using HaloBattery.Core.Abstractions;
using HaloBattery.Core.Transport;

namespace HaloBattery.Core.Providers.Vendors;

// #727: DAREU's "USB 2.4G Receiver" 260D:0042, the keyboard receiver of the DAREU EK75 Pro and
// of the Husky Nomadic (HTG800), which ships with the same receiver and the same HID layout.
// DAREU's own web driver (dr.dareu.com 1.3.26, products/0042/0042.json: Type 2 dongle, FwType 0
// -> TgDongleHidDevice in js/device/tgdevice.js) talks to it with 64-byte feature reports on the
// consumer collection 000C:0001 (interface 3, the one with a 65-byte feature report):
//   request  <target> <size> <class> <command> 00 ...   target = slot << 4, command | 0x80 = get
//   reply    byte 0 low nibble 2 = answered, then the header again, payload from byte 6
//   slot 0, class 00 command A0 (DEV_CMD_WIRELESS_CONNECT_STATUS): [6] count, then three bytes
//     per slot from [7]: status (1 = connected), product id (big endian)
//   slot n, class 07 command 80 (PWR_CMD_BAT_STATUS): [6] status (1 or 2 = charging, as DAREU's
//     own battery page reads it), [7] the level in percent
// DAREU's driver uses report ID 0 for FwType 0. TaskbarVitals (GPL-3.0, src/drivers/dareu.cpp)
// reads the same exchange with report ID 0A and confirmed that on the EK75 Pro's cable (260D:0046),
// so report ID 0 is tried first and 0A when Windows refuses it or nothing answers. Only these two
// reads are sent; the receiver's other collections are never opened.
public sealed class DareuReceiverProvider(IHidTransport transport, IClock? clock = null) : IDeviceProvider
{
    public const ushort VendorId = 0x260d, ReceiverPid = 0x0042;
    public const string Key = "dareu:260d0042", DisplayName = "DAREU keyboard (2.4 GHz)";
    public const byte ClassDevice = 0x00, ConnectStatus = 0xa0, ClassPower = 0x07, BatteryStatus = 0x80;
    private static readonly byte[] ReportIds = [0x00, 0x0a];
    private readonly IClock clock = clock ?? new SystemClock();
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly List<string> diagnostics = [];
    private (int Level, bool Charging, double When)? last;
    private byte? reportId;
    public string Name => "dareu";
    public IReadOnlyList<string> Diagnostics => diagnostics.ToArray();

    public static byte[] MakeRequest(byte reportId, int slot, byte size, byte cls, byte command)
    {
        var r = new byte[65]; r[0] = reportId; r[1] = (byte)(slot << 4); r[2] = size; r[3] = cls; r[4] = command; return r;
    }

    // The reply without its report-ID byte, when it answers this class and command.
    public static byte[]? Answer(ReadOnlySpan<byte> reply, byte cls, byte command)
    {
        if (reply.Length < 12) return null;
        var g = reply[1..];
        return (g[0] & 0x0f) == 2 && g[2] == cls && g[3] == command ? g.ToArray() : null;
    }

    // Slots (1-based) whose status is 1 (connected), with the product id each reports.
    public static IReadOnlyList<(int Slot, ushort Pid)> ConnectedSlots(ReadOnlySpan<byte> g)
    {
        var slots = new List<(int, ushort)>(); int count = Math.Min((int)g[6], 5);
        for (int i = 0; i < count && 9 + 3 * i < g.Length; i++)
            if (g[7 + 3 * i] == 1) slots.Add((i + 1, (ushort)(g[8 + 3 * i] << 8 | g[9 + 3 * i])));
        return slots;
    }

    public static (int Level, bool Charging)? ParseBattery(ReadOnlySpan<byte> g) =>
        g.Length < 8 || g[7] is 0 or > 100 ? null : (g[7], g[6] is 1 or 2);

    private async Task<byte[]?> Query(IHidDevice device, byte id, int slot, byte size, byte cls, byte command, CancellationToken token)
    {
        int sent;
        try { sent = device.SendFeatureReport(MakeRequest(id, slot, size, cls, command)); }
        catch (Exception e) when (VendorHid.IsIo(e)) { diagnostics.Add($"    report {id:x2}: send refused ({e.Message})"); return null; }
        if (sent < 0) { diagnostics.Add($"    report {id:x2}: send refused"); return null; }
        await clock.DelayAsync(TimeSpan.FromMilliseconds(50), token).ConfigureAwait(false);
        byte[] reply = [];
        for (int attempt = 0; attempt < 15; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try { reply = device.GetFeatureReport(id, 65); }
            catch (Exception e) when (VendorHid.IsIo(e)) { diagnostics.Add($"    report {id:x2}: read failed ({e.Message})"); return null; }
            if (Answer(reply, cls, command) is { } answer) return answer;
            await clock.DelayAsync(TimeSpan.FromMilliseconds(20), token).ConfigureAwait(false);
        }
        diagnostics.Add($"    report {id:x2}: no answer to {cls:x2}/{command:x2}" + (reply.Length > 0 ? ", last reply " + VendorHid.Hex(reply, 12) : ""));
        return null;
    }

    private async Task<(int Level, bool Charging)?> Read(byte[] path, CancellationToken token)
    {
        IHidDevice? device = null;
        try
        {
            device = transport.OpenPath(path); token.ThrowIfCancellationRequested();
            foreach (byte id in reportId is { } known ? [known] : ReportIds)
            {
                if (await Query(device, id, 0, 7, ClassDevice, ConnectStatus, token).ConfigureAwait(false) is not { } list) continue;
                reportId = id;
                var slots = ConnectedSlots(list);
                diagnostics.Add($"    report {id:x2}: {list[6]} slot(s); connected: " + (slots.Count == 0 ? "none (keyboard off or asleep)" : string.Join(", ", slots.Select(s => $"slot {s.Slot} pid {s.Pid:x4}"))));
                foreach (var (slot, _) in slots)
                {
                    if (await Query(device, id, slot, 3, ClassPower, BatteryStatus, token).ConfigureAwait(false) is not { } battery) continue;
                    diagnostics.Add("    battery: " + VendorHid.Hex(battery, 10));
                    if (ParseBattery(battery) is { } reading) return reading;
                }
                return null;
            }
            return null;
        }
        catch (Exception e) when (VendorHid.IsIo(e)) { diagnostics.Add("    open: " + e.Message); return null; }
        finally { if (device is not null) try { device.Dispose(); } catch { } }
    }

    public async Task<IReadOnlyList<DeviceStatus>> PollAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false); var before = (last, reportId);
        try { return await Poll(cancellationToken).ConfigureAwait(false); }
        catch { (last, reportId) = before; throw; }
        finally { gate.Release(); }
    }

    private async Task<IReadOnlyList<DeviceStatus>> Poll(CancellationToken token)
    {
        diagnostics.Clear(); token.ThrowIfCancellationRequested(); IReadOnlyList<HidDeviceInfo> infos;
        try { infos = transport.Enumerate(VendorId); } catch (Exception e) when (e is not OperationCanceledException) { diagnostics.Add("enumerate: " + e.Message); return []; }
        var receiver = infos.Where(d => d.ProductId == ReceiverPid).ToArray();
        if (receiver.Length == 0) { last = null; reportId = null; return []; }
        diagnostics.Add($"[DAREU receiver] pid=260d:0042 '{(receiver[0].Product ?? "").Trim()}'");
        var command = receiver.FirstOrDefault(d => d.InterfaceNumber == 3 && d.UsagePage == 0x000c && d.Usage == 0x0001);
        if (command is null) { diagnostics.Add("  no interface 3 000c:0001 collection: nothing sent"); return []; }
        if (await Read(command.Path, token).ConfigureAwait(false) is { } reading)
        {
            last = (reading.Level, reading.Charging, clock.UnixSeconds);
            return [new(Key, DisplayName, reading.Level, reading.Charging, true, Name, Kind: "keyboard")];
        }
        token.ThrowIfCancellationRequested();
        return last is { } old && clock.UnixSeconds - old.When < 300 ? [new(Key, DisplayName, old.Level, old.Charging, false, Name, Kind: "keyboard", Asleep: true)] : [];
    }
}
