using HaloBattery.Core.Abstractions;
using HaloBattery.Core.Providers.Generic;
using HaloBattery.Core.Providers.Vendors.Shared;
using HaloBattery.Core.Transport;

namespace HaloBattery.Core.Providers.Vendors;

// #808: IO by Red Square Type 84 Magnetic Pro on its 2.4 GHz receiver 0C45:FEFE (product string
// "Type 84 Magnetic Pro BL 2.4G"; the manufacturer string is a localized Windows placeholder, so
// only the product string is matched). Protocol facts only, no code or comments taken, from
// ashuuya/caelestia-io-type84 @6c86a22bbfe6f1672168b84087a00cd277b2c4f2 (GPL-3.0-or-later), a
// Linux configurator written for this keyboard:
//   daemon/HidDiscovery.cpp   control collection = usage page FF60 (interface 3 on the receiver);
//                             FF59 is a stream node for sleep/wake notifications - never written here
//   daemon/ProtocolIds.h/.cpp 32-byte packets, GetInfo = 0x10, battery = payload[17] (0..100),
//                             charging = payload[18] != 0
//   daemon/HidTransport.cpp   request AA <cmd> <len> <addr lo> <addr hi> 00 <last> 00 + payload,
//                             reply 55 <cmd> ..., payload from byte 8; 55 FC 04 / 55 FC 06 = keyboard
//                             asleep; A6 FF 01 = receiver woke up
//   daemon/Daemon.cpp         polls every 300 s while awake so HID traffic doesn't keep the keyboard
//                             from reaching its firmware sleep
// So a one-chunk GetInfo is AA 10 18 00 00 00 01 00 (sent with report id 0 as 33 bytes) and the
// reply carries the level at byte 25 and the charge byte at 26. The same exchange on this receiver
// id already reads in Halo for the EWEADN X87 (eweadn_x87.json, #816) and the GANSS GS3075T
// (gs3075t.json, #379). Unverified on a Type 84 in Halo.
//
// Every question counts as activity for the keyboard, so (like the Lofree Hyzen, #884) it is asked
// only at the first poll after a key was pressed on one of the receiver's keyboard collections or
// while typing in the last 10 s, at most once per 300 s after a reading and 30 s after a question
// that got no reading. In between the last level is shown greyed; before the first reading after
// Halo starts there is no level. The activity gate (Raw Input device names only, never key
// contents) is created the first time the receiver is seen.
public sealed class IoType84Provider : IDeviceProvider, IDisposable
{
    public const string Key = "io_type84:fefe", ModelName = "IO Type 84 Magnetic Pro", ProductMarker = "Type 84";
    public const ushort VendorId = 0x0c45, ProductId = 0xfefe;
    public const int Interface = 3, ReportLength = 33, ReplyDeadlineMs = 1500, ReadTimeoutMs = 100, DrainMax = 4, DrainTimeoutMs = 10, TraceBytes = 12;
    public const double FreshSeconds = 300, RetrySeconds = 30;
    private readonly IHidTransport transport;
    private readonly IGenericHidReportCaps? caps;
    private readonly Func<double> monotonic;
    private readonly bool nativeWriteErrorsAsNegative;
    private readonly IKeyboardActivityGate? injectedActivity;
    private readonly Func<IKeyboardActivityGate> createActivity;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly object lifecycle = new();
    private readonly List<string> diagnostics = [];
    private IKeyboardActivityGate? activity;
    private bool ownsActivity, disposed;
    private (int Level, bool Charging, double When)? last;
    private double? tried;
    // The last question's request, replies and result, repeated on later polls so a Diagnostics file
    // saved between two questions still shows what happened.
    private (double When, string[] Lines)? lastExchange;
    // Set by the gate's Wake (the first key after a reading's hold or a quiet spell), cleared when the
    // receiver is asked: one key pressed between two polls is enough.
    private int woke;
    public string Name => "io_type84";
    public IReadOnlyList<string> Diagnostics => diagnostics.ToArray();
    /// <summary>Null until the receiver has been seen once.</summary>
    public IKeyboardActivityGate? Activity { get { lock (lifecycle) return activity; } }

    /// <param name="activity">A gate owned by the caller (never disposed here).</param>
    /// <param name="activityFactory">Builds the gate this provider owns, the first time the receiver
    /// is seen; defaults to the shared Raw Input <see cref="KeyboardActivityGate"/>.</param>
    public IoType84Provider(IHidTransport transport, IClock? clock = null, IKeyboardActivityGate? activity = null, IGenericHidReportCaps? caps = null,
        bool? nativeWriteErrorsAsNegative = null, Func<double>? monotonicSeconds = null, Func<IKeyboardActivityGate>? activityFactory = null)
    {
        ArgumentNullException.ThrowIfNull(transport);
        this.transport = transport; monotonic = ProviderMonotonic.Resolve(monotonicSeconds, clock);
        this.caps = caps ?? BatteryHubHid.DefaultCaps(transport);
        this.nativeWriteErrorsAsNegative = nativeWriteErrorsAsNegative ?? transport is HidApiNative;
        injectedActivity = activity;
        createActivity = activityFactory ?? (() => new KeyboardActivityGate(monotonic));
    }

    /// <summary>The one-chunk GetInfo with the last-packet flag, behind report id 0: 00 AA 10 18 00 00 00 01, zero-padded to 33 bytes.</summary>
    public static byte[] Request() { var r = new byte[ReportLength]; r[1] = 0xaa; r[2] = 0x10; r[3] = 0x18; r[7] = 0x01; return r; }

    private static ReadOnlySpan<byte> Payload(ReadOnlySpan<byte> report) => report.Length == ReportLength && report[0] == 0 ? report[1..] : report;

    /// <summary>Level (byte 25) and charging (byte 26 non-zero) of a 55 10 18 reply, or null for any other report.</summary>
    public static (int Level, bool Charging)? ParseInfo(ReadOnlySpan<byte> report)
    {
        var r = Payload(report);
        return r.Length >= 27 && r[0] == 0x55 && r[1] == 0x10 && r[2] == 0x18 && r[25] <= 100 ? (r[25], r[26] != 0) : null;
    }

    /// <summary>The receiver's "keyboard asleep" notification, 55 FC 04 or 55 FC 06.</summary>
    public static bool IsAsleep(ReadOnlySpan<byte> report)
    {
        var r = Payload(report);
        return r.Length >= 3 && r[0] == 0x55 && r[1] == 0xfc && r[2] is 0x04 or 0x06;
    }

    private static bool IsType84(string? product) => (product ?? "").Trim().Contains(ProductMarker, StringComparison.OrdinalIgnoreCase);

    /// <summary>The control collection: the receiver id, interface 3, FF60:0061 and a product string naming the Type 84.</summary>
    public static bool IsTarget(HidDeviceInfo d) =>
        d.VendorId == VendorId && d.ProductId == ProductId && d.InterfaceNumber == Interface && d.UsagePage == 0xff60 && d.Usage == 0x61 && IsType84(d.Product);

    /// <summary>The receiver's keyboard collections (0001:0006 on any interface) whose typing allows a question.</summary>
    public static IEnumerable<HidDeviceInfo> KeyboardCollections(IEnumerable<HidDeviceInfo> infos) =>
        infos.Where(d => d.VendorId == VendorId && d.ProductId == ProductId && d.UsagePage == 0x0001 && d.Usage == 0x0006 && IsType84(d.Product));

    private static string Hex(ReadOnlySpan<byte> data) => Convert.ToHexString(data[..Math.Min(TraceBytes, data.Length)]).ToLowerInvariant();

    private IKeyboardActivityGate Gate()
    {
        lock (lifecycle)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (activity is not null) return activity;
            activity = injectedActivity ?? createActivity(); ownsActivity = injectedActivity is null;
            activity.Wake += OnWake;
            return activity;
        }
    }

    // Must not do I/O: the gate raises Wake from its Raw Input listener.
    private void OnWake() => Volatile.Write(ref woke, 1);

    public void Dispose()
    {
        IKeyboardActivityGate? created; bool owned;
        lock (lifecycle) { if (disposed) return; disposed = true; created = activity; owned = ownsActivity; activity = null; }
        if (created is null) return;
        created.Wake -= OnWake;
        if (owned) created.Dispose();
    }

    public async Task<IReadOnlyList<DeviceStatus>> PollAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var savedLast = last; var savedTried = tried; var savedExchange = lastExchange; int savedWoke = Volatile.Read(ref woke);
        try { cancellationToken.ThrowIfCancellationRequested(); var result = Poll(cancellationToken); cancellationToken.ThrowIfCancellationRequested(); return result; }
        catch { last = savedLast; tried = savedTried; lastExchange = savedExchange; Volatile.Write(ref woke, savedWoke); throw; }
        finally { gate.Release(); }
    }

    private void Forget()
    {
        IKeyboardActivityGate? current; lock (lifecycle) current = activity;
        current?.Close(); last = null; tried = null; lastExchange = null; Volatile.Write(ref woke, 0);
    }

    private DeviceStatus Live((int Level, bool Charging, double When) value) =>
        new(Key, ModelName, value.Level, value.Charging, true, Name, Kind: "keyboard", WakeOnInput: true);

    private DeviceStatus Idle(bool paused, bool asleep = false) =>
        new(Key, ModelName, last?.Level, false, false, Name, Kind: "keyboard", WakeOnInput: true, ChargingKnown: false, PollingPaused: paused, Asleep: asleep && last is not null);

    private void RepeatLastExchange()
    {
        if (lastExchange is not { } previous) return;
        diagnostics.Add($"  last question {Math.Max(0, monotonic() - previous.When):F0} s ago:");
        foreach (var line in previous.Lines) diagnostics.Add("  " + line);
    }

    private IReadOnlyList<DeviceStatus> Poll(CancellationToken token)
    {
        diagnostics.Clear(); IReadOnlyList<HidDeviceInfo> infos;
        try { infos = transport.Enumerate(VendorId); }
        catch (Exception e) when (e is not OperationCanceledException) { diagnostics.Add("enumerate: " + e.Message); return []; }   // nothing known, nothing forgotten
        token.ThrowIfCancellationRequested();
        var candidates = infos.Where(IsTarget).GroupBy(d => Convert.ToHexString(d.Path)).Select(g => g.First()).ToArray();
        HidDeviceInfo? target = null;
        foreach (var d in candidates)
        {
            if (BatteryHubHid.Fits(caps, d, HidReportField.Output, ReportLength, token) && BatteryHubHid.Fits(caps, d, HidReportField.Input, ReportLength, token)) { target = d; break; }
            diagnostics.Add($"[IO Type 84] {VendorId:x4}:{ProductId:x4} iface={d.InterfaceNumber}: report lengths shorter than {ReportLength} bytes, not asked");
        }
        if (target is null) { Forget(); return []; }
        diagnostics.Add($"[IO Type 84] {VendorId:x4}:{ProductId:x4} iface={target.InterfaceNumber} \"{(target.Product ?? "").Trim()}\"");
        foreach (var other in candidates.Where(d => !ReferenceEquals(d, target))) diagnostics.Add($"  another Type 84 receiver (iface={other.InterfaceNumber}) is not asked: one receiver is read at a time");

        var activityGate = Gate();
        // Typing on any of the receiver's keyboard collections counts (Raw Input names them by the same path).
        activityGate.Configure(KeyboardCollections(infos).Select(d => d.Path)); token.ThrowIfCancellationRequested();
        if (!activityGate.Start(token) || !(activityGate.Active() || Volatile.Read(ref woke) == 1))
        {
            diagnostics.Add("  not asked: waiting for typing on the keyboard, so it can sleep in between"); RepeatLastExchange(); return [Idle(true)];
        }
        double now = monotonic();
        if (last is { } held && now - held.When is >= 0 and < FreshSeconds)
        {
            Volatile.Write(ref woke, 0); diagnostics.Add($"  asked {now - held.When:F0} s ago: next question after {FreshSeconds:F0} s"); RepeatLastExchange(); return [Live(held)];
        }
        if (tried is double attempt && now - attempt is >= 0 and < RetrySeconds)
        {
            diagnostics.Add($"  the last question got no reading: next one after {RetrySeconds:F0} s"); RepeatLastExchange(); return [Idle(false)];
        }
        tried = now; Volatile.Write(ref woke, 0);
        var exchange = new List<string>();
        var (reading, asleep) = Query(target.Path, exchange, token); token.ThrowIfCancellationRequested();
        diagnostics.AddRange(exchange); lastExchange = (monotonic(), exchange.ToArray());
        if (reading is { } value)
        {
            last = (value.Level, value.Charging, monotonic()); tried = null; activityGate.Hold(FreshSeconds);
            return [Live(last.Value)];
        }
        return [Idle(false, asleep)];
    }

    private ((int Level, bool Charging)? Reading, bool Asleep) Query(byte[] path, List<string> lines, CancellationToken token)
    {
        IHidDevice device;
        try { device = transport.OpenPath(path); }
        catch (Exception e) when (BatteryHubHid.IsIo(e)) { lines.Add("  open: " + e.Message); return (null, false); }
        try
        {
            token.ThrowIfCancellationRequested();
            // Stale input reports (an old answer, a sleep notification) would otherwise be read as this question's answer.
            for (int drained = 0; drained < DrainMax; drained++)
            {
                var stale = device.Read(ReportLength, DrainTimeoutMs); token.ThrowIfCancellationRequested();
                if (stale.Length == 0) break;
                lines.Add($"  stale {Hex(stale)} ({stale.Length} bytes)");
            }
            var request = Request();
            int sent = BatteryHubHid.Write(device, request, nativeWriteErrorsAsNegative); token.ThrowIfCancellationRequested();
            lines.Add($"  sent {Hex(request)} ({request.Length} bytes) -> {sent}");
            if (sent < 0) return (null, false);
            double deadline = monotonic() + ReplyDeadlineMs / 1000.0; int traced = 0;
            for (int reads = 0; reads < 64; reads++)
            {
                int left = (int)Math.Ceiling((deadline - monotonic()) * 1000);
                if (left <= 0) break;
                var reply = device.Read(ReportLength, Math.Min(left, ReadTimeoutMs)); token.ThrowIfCancellationRequested();
                if (reply.Length == 0) continue;
                // Other frames (e.g. the receiver's A6 FF 01 wake notice) are ignored; at most 8 are traced.
                bool answer = ParseInfo(reply) is not null || IsAsleep(reply);
                if (answer || traced < 8) lines.Add($"  reply {Hex(reply)} ({reply.Length} bytes)");
                if (!answer) traced++;
                if (ParseInfo(reply) is { } info)
                {
                    lines.Add($"  -> {info.Level}%, charge byte {Payload(reply)[26]:x2} ({(info.Charging ? "charging" : "on battery")})");
                    return (info, false);
                }
                if (IsAsleep(reply)) { lines.Add("  -> the receiver says the keyboard is asleep"); return (null, true); }
            }
            lines.Add($"  -> no reply of the expected shape within {ReplyDeadlineMs} ms");
            return (null, false);
        }
        catch (Exception e) when (BatteryHubHid.IsIo(e)) { lines.Add("  query: " + e.Message); return (null, false); }
        finally { BatteryHubHid.Close(device); }
    }
}
