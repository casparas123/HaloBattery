using HaloBattery.Core.Abstractions;
using HaloBattery.Core.Providers.Generic;
using HaloBattery.Core.Providers.Vendors.Shared;
using HaloBattery.Core.Transport;

namespace HaloBattery.Core.Providers.Vendors;

// providers/scyrox.py (#576); BatteryHub 1.1.1 src/drivers/scyrox.cpp
// (GPL-3.0-or-later; protocol reference only), from late-autumn-gif/mousedock (MIT)
// and BrimDeck. Only the profile read 08 01 00 .. 00 09 is written to the V12M
// receiver 395a:0006 (ff00:0002); no setting is changed. Only the active profile
// frame is accepted; the 08 01 frame with [3]=0 ends the stream. No charging field.
//
// V12M Ultra receiver 395a:000a (ff00:0002, 64-byte reports, report id 8): only the device
// card read 08 2E 00 .. 00 36 is written; no setting is changed. Facts from SCYROX's own
// WebHID driver S-Center (gaming.scyrox.net, protocol.js?v=1.0.43, app.js?v=1.0.62) and an
// owner's capture in ferloom/Wireless-Device-Battery-Monitor#1045 (repo at 0b52cbf7); no
// code copied. Every frame is 64 bytes, [0] = 08, [63] = sum([0..62]) & 0xFF; anything else
// is ignored. The card [1] = 2E carries battery [4], USB power [5] == 1 and mouse link
// [6] == 1. The receiver can also send 0E (battery [4]), 20 (USB power [4] == 1) and 2A
// ([4] == 0: mouse link lost). The mouse on its own cable (395a:0009) is never opened.
// Halo has not seen the V12M Ultra on hardware yet.
public sealed class ScyroxProvider : IDeviceProvider
{
    public const ushort VendorId = 0x395a, ProductId = 0x0006, UltraProductId = 0x000a;
    public const int ReportLength = 64, ReadTimeoutMs = 100;
    /// <summary>Shortest Windows report lengths the exchange fits in: the profile frame is parsed
    /// as a whole 64-byte report and the request ends with 09 at byte 63. Longer is accepted.
    /// The V12M Ultra card read has the same 64-byte shape (checksum at byte 63).</summary>
    public const int MinInputLength = ReportLength, MinOutputLength = ReportLength;
    public const double AsleepKeepSeconds = 1800;
    public const string Key = "scyrox:v12m", ModelName = "Scyrox V12M";
    public const string UltraKey = "scyrox:v12m-ultra", UltraModelName = "Scyrox V12M Ultra";
    public const byte ReportId = 0x08, CardCommand = 0x2e, BatteryCommand = 0x0e, PowerCommand = 0x20, LinkCommand = 0x2a;
    private readonly IHidTransport transport;
    private readonly Func<double> monotonic;
    private readonly IGenericHidReportCaps? caps;
    private readonly bool nativeWriteErrorsAsNegative;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly List<string> diagnostics = [];
    // Last reading per receiver key (each receiver model keeps its own asleep hold), with the
    // HID path it came from: another path is another receiver (or a replug) and starts over.
    private readonly Dictionary<string, Held> held = new(StringComparer.Ordinal);
    private sealed record Held(int Level, double When, byte[] Path);
    public string Name => "scyrox";
    public IReadOnlyList<string> Diagnostics => diagnostics.ToArray();
    /// <summary>Python DEADLINE_S (1.5 s); its test widens it to prove the early stop.
    /// The V12M Ultra card exchange uses the same window.</summary>
    public double DeadlineSeconds { get; init; } = 1.5;

    /// <param name="monotonicSeconds">Reply deadlines and the asleep hold window (default: a stopwatch, or the injected test clock).</param>
    public ScyroxProvider(IHidTransport transport, IClock? clock = null, IGenericHidReportCaps? caps = null, bool? nativeWriteErrorsAsNegative = null,
        Func<double>? monotonicSeconds = null)
    {
        this.transport = transport; monotonic = ProviderMonotonic.Resolve(monotonicSeconds, clock); this.caps = caps ?? BatteryHubHid.DefaultCaps(transport);
        this.nativeWriteErrorsAsNegative = nativeWriteErrorsAsNegative ?? transport is HidApiNative;
    }

    public static byte[] MakeRequest() { var r = new byte[ReportLength]; r[0] = 0x08; r[1] = 0x01; r[63] = 0x09; return r; }

    /// <summary>scyrox._frame: the report without a leading 0x00 before 0x08.</summary>
    public static ReadOnlySpan<byte> Frame(ReadOnlySpan<byte> report) =>
        report.Length > 1 && report[0] == 0 && report[1] == 0x08 ? report[1..] : report;

    /// <summary>True for the profile-stream terminator (or our own request echoed back).</summary>
    public static bool IsStreamEnd(ReadOnlySpan<byte> report)
    {
        var b = Frame(report);
        return b.Length >= ReportLength && b[0] == 0x08 && b[1] == 0x01 && b[3] == 0;
    }

    /// <summary>Battery percent from the active profile frame, or null.</summary>
    public static int? ParseProfile(ReadOnlySpan<byte> report)
    {
        var b = Frame(report);
        if (b.Length < ReportLength || b[0] != 0x08 || b[1] != 0x01) return null;
        if (b[3] == 0) return null;                         // end of the profile stream
        if (b[62] == 1 || b[4] > 3 || b[4] != b[5] || b[7] is < 1 or > 5) return null;
        int level = b[20];
        return level <= 100 ? level : null;
    }

    /// <summary>V12M Ultra frame checksum: the low byte of the sum of bytes 0..62.</summary>
    public static byte Checksum(ReadOnlySpan<byte> frame)
    {
        int sum = 0;
        for (int i = 0; i < ReportLength - 1; i++) sum += frame[i];
        return (byte)sum;
    }

    /// <summary>The V12M Ultra device card read: 08 2E 00 .. 00 36.</summary>
    public static byte[] MakeCardRequest()
    {
        var r = new byte[ReportLength]; r[0] = ReportId; r[1] = CardCommand; r[63] = Checksum(r); return r;
    }

    /// <summary>A V12M Ultra frame the vendor driver accepts: 64 bytes, report id 08, checksum at 63.</summary>
    public static bool IsValidFrame(ReadOnlySpan<byte> report) =>
        report.Length >= ReportLength && report[0] == ReportId && report[63] == Checksum(report);

    public enum UltraFrameKind { Ignored, Reading, Level, Power, LinkLost }

    /// <summary>One V12M Ultra frame: a card with the link up and a level 0..100 is a Reading
    /// (level and charging); a card with [6] == 0 or 2A with [4] == 0 is LinkLost; 0E is a
    /// Level only; 20 is Power only. Invalid frames, out-of-range levels, other link values and
    /// other commands are Ignored.</summary>
    public readonly record struct UltraFrame(UltraFrameKind Kind, int? Level = null, bool? Charging = null);

    public static UltraFrame ParseUltra(ReadOnlySpan<byte> report)
    {
        if (!IsValidFrame(report)) return default;
        switch (report[1])
        {
            case CardCommand when report[6] == 0: return new(UltraFrameKind.LinkLost);
            case CardCommand when report[6] == 1 && report[4] <= 100: return new(UltraFrameKind.Reading, report[4], report[5] == 1);
            case LinkCommand when report[4] == 0: return new(UltraFrameKind.LinkLost);
            case BatteryCommand when report[4] <= 100: return new(UltraFrameKind.Level, report[4]);
            case PowerCommand: return new(UltraFrameKind.Power, Charging: report[4] == 1);
            default: return default;
        }
    }

    public HidDeviceInfo? Pick(IReadOnlyList<HidDeviceInfo> infos, CancellationToken token = default) => Pick(infos, ProductId, token);

    /// <summary>First ff00:0002 collection of the given receiver id whose input and output reports fit 64 bytes.</summary>
    public HidDeviceInfo? Pick(IReadOnlyList<HidDeviceInfo> infos, ushort productId, CancellationToken token = default)
    {
        return infos.FirstOrDefault(d => d.ProductId == productId && d.UsagePage == 0xff00 && d.Usage == 0x0002
            && BatteryHubHid.Fits(caps, d, HidReportField.Input, MinInputLength, token)
            && BatteryHubHid.Fits(caps, d, HidReportField.Output, MinOutputLength, token));
    }

    private async Task<T> Guarded<T>(Func<T> operation, CancellationToken token)
    {
        await gate.WaitAsync(token).ConfigureAwait(false); var before = held.ToArray();
        try { token.ThrowIfCancellationRequested(); var result = operation(); token.ThrowIfCancellationRequested(); return result; }
        catch { held.Clear(); foreach (var pair in before) held[pair.Key] = pair.Value; throw; } finally { gate.Release(); }
    }

    private static void Drain(IHidDevice device, CancellationToken token)
    {
        for (int i = 0; i < 4; i++) { token.ThrowIfCancellationRequested(); if (device.Read(ReportLength, 30).Length == 0) break; }
    }

    private int? Query(byte[] path, CancellationToken token)
    {
        IHidDevice device;
        token.ThrowIfCancellationRequested();
        try { device = transport.OpenPath(path); }
        catch (Exception e) when (BatteryHubHid.IsIo(e)) { diagnostics.Add("  open: " + e.Message); return null; }
        try
        {
            Drain(device, token);
            token.ThrowIfCancellationRequested(); BatteryHubHid.Write(device, MakeRequest(), nativeWriteErrorsAsNegative);
            double deadline = monotonic() + DeadlineSeconds;
            while (monotonic() < deadline)
            {
                token.ThrowIfCancellationRequested(); var reply = device.Read(ReportLength, ReadTimeoutMs); token.ThrowIfCancellationRequested();
                if (reply.Length == 0) continue;
                diagnostics.Add("  reply: " + VendorHid.Hex(reply, 24));
                if (ParseProfile(reply) is int level) return level;
                if (IsStreamEnd(reply)) break;              // no active profile in this stream
            }
            diagnostics.Add("  no active profile frame");
            return null;
        }
        catch (Exception e) when (BatteryHubHid.IsIo(e)) { diagnostics.Add("  query: " + e.Message); return null; }
        finally { BatteryHubHid.Close(device); }
    }

    private readonly record struct UltraReading(int Level, bool Charging, bool ChargingKnown);

    // V12M Ultra exchange. Drain, write the card read once, then read until the deadline:
    // - a card with the link up and a level 0..100 is the reading (charging = [5] == 1, known): stop;
    // - a card with [6] == 0 or 2A with [4] == 0 means the mouse is asleep or off: stop, no reading
    //   (also after a 0E level: the link-lost frame is the newer news);
    // - a 0E level is kept; once a 20 frame has also arrived (either order) that is the reading,
    //   with the 20 frame's charging state: stop; a 0E level alone is published at the deadline
    //   with charging unknown;
    // - our own request echoed back, invalid frames and everything else are ignored.
    private UltraReading? QueryUltra(byte[] path, CancellationToken token)
    {
        IHidDevice device;
        token.ThrowIfCancellationRequested();
        try { device = transport.OpenPath(path); }
        catch (Exception e) when (BatteryHubHid.IsIo(e)) { diagnostics.Add("  open: " + e.Message); return null; }
        try
        {
            Drain(device, token);
            token.ThrowIfCancellationRequested();
            var request = MakeCardRequest();
            int sent = BatteryHubHid.Write(device, request, nativeWriteErrorsAsNegative);
            diagnostics.Add($"  sent card request -> {sent}");
            if (sent < 0) return null;
            int? level = null; bool? charging = null;
            double deadline = monotonic() + DeadlineSeconds;
            while (monotonic() < deadline)
            {
                token.ThrowIfCancellationRequested(); var reply = device.Read(ReportLength, ReadTimeoutMs); token.ThrowIfCancellationRequested();
                if (reply.Length == 0) continue;
                diagnostics.Add("  reply: " + VendorHid.Hex(reply, 24));
                if (reply.AsSpan().SequenceEqual(request)) continue;        // our own request echoed back
                var frame = ParseUltra(reply);
                switch (frame.Kind)
                {
                    case UltraFrameKind.Reading: return new(frame.Level!.Value, frame.Charging!.Value, true);
                    case UltraFrameKind.LinkLost: diagnostics.Add("  link lost (mouse asleep or off)"); return null;
                    case UltraFrameKind.Level: level = frame.Level; break;
                    case UltraFrameKind.Power: charging = frame.Charging; break;
                }
                if (level is int both && charging is bool power) return new(both, power, true);
            }
            if (level is int only) { diagnostics.Add("  battery report only, no card reply"); return new(only, false, false); }
            diagnostics.Add("  no card reply");
            return null;
        }
        catch (Exception e) when (BatteryHubHid.IsIo(e)) { diagnostics.Add("  query: " + e.Message); return null; }
        finally { BatteryHubHid.Close(device); }
    }

    public Task<IReadOnlyList<DeviceStatus>> PollAsync(CancellationToken cancellationToken = default) =>
        Guarded(() => Poll(cancellationToken), cancellationToken);

    private IReadOnlyList<DeviceStatus> Poll(CancellationToken token)
    {
        diagnostics.Clear(); token.ThrowIfCancellationRequested(); IReadOnlyList<HidDeviceInfo> infos;
        try { infos = transport.Enumerate(VendorId); }
        catch (Exception e) when (e is not OperationCanceledException) { diagnostics.Add("enumerate: " + e.Message); return []; }
        token.ThrowIfCancellationRequested();
        var rows = new List<DeviceStatus>(2);
        if (Receiver(infos, ProductId, Key, token) is { } v12m)
        {
            if (Query(v12m.Path, token) is int level)
            {
                token.ThrowIfCancellationRequested();
                held[Key] = new(level, monotonic(), v12m.Path);
                rows.Add(new(Key, ModelName, level, false, true, "scyrox", Kind: "mouse", ChargingKnown: false));
            }
            else if (Hold(Key, ModelName) is { } kept) rows.Add(kept);
        }
        if (Receiver(infos, UltraProductId, UltraKey, token) is { } ultra)
        {
            if (QueryUltra(ultra.Path, token) is { } reading)
            {
                token.ThrowIfCancellationRequested();
                held[UltraKey] = new(reading.Level, monotonic(), ultra.Path);
                rows.Add(new(UltraKey, UltraModelName, reading.Level, reading.Charging, true, "scyrox", Kind: "mouse", ChargingKnown: reading.ChargingKnown));
            }
            else if (Hold(UltraKey, UltraModelName) is { } kept) rows.Add(kept);
        }
        return rows;
    }

    // Picks the receiver's collection and writes its header line; drops that key's hold when the
    // receiver is gone from this (successful) enumeration or now sits on another HID path.
    private HidDeviceInfo? Receiver(IReadOnlyList<HidDeviceInfo> infos, ushort productId, string key, CancellationToken token)
    {
        if (Pick(infos, productId, token) is not { } d) { held.Remove(key); return null; }
        if (held.TryGetValue(key, out var old) && !old.Path.AsSpan().SequenceEqual(d.Path)) held.Remove(key);
        diagnostics.Add($"[Scyrox] pid={productId:x4} iface={d.InterfaceNumber} product={d.Product}");
        return d;
    }

    // The last reading, greyed as asleep, for up to AsleepKeepSeconds; after that the row goes.
    private DeviceStatus? Hold(string key, string name)
    {
        if (held.TryGetValue(key, out var old) && monotonic() - old.When <= AsleepKeepSeconds)
            return new(key, name, old.Level, false, false, "scyrox", Kind: "mouse", WakeOnInput: true, ChargingKnown: false, Asleep: true);
        held.Remove(key);
        return null;
    }
}
