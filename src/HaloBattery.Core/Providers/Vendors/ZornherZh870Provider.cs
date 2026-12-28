using System.ComponentModel;
using HaloBattery.Core.Abstractions;
using HaloBattery.Core.Providers.Vendors.Shared;
using HaloBattery.Core.Transport;

namespace HaloBattery.Core.Providers.Vendors;

/// <summary>ZORNHER ZH870 keyboard on its 2.4 GHz receiver (#947): 05AC:024F (Apple's vendor id reused by the Sonix
/// receiver, shared with the GANSS GS3104T-PRO, AULA F108 Pro, Lofree Flow and MCHOSE receivers), product string
/// "ZH870 2.4G Wireless Receiver". Unverified in Halo: no ZORNHER keyboard has answered it yet.
/// <para>The request is the GS3104T-PRO's read-only Huafenda device-info exchange, byte for byte
/// (gs3104t.json "status" exchange and "reply" parser; docs/protocols.md, GANSS GS3104T-PRO): output report
/// <c>00 AA 10 18</c> + zeros (33 bytes with report id 0) on the interface-3 FF60:0061 collection, then 32-byte input
/// reads of 100 ms until 750 ms have passed; a reply <c>55 10 ..</c> (at byte 0, or byte 1 after a leading report id)
/// carries the level at byte 25 (1..100) and the charge state at byte 26. Facts only from myfinder-device-battery
/// (wushuai0802, AGPL-3.0) engine/providers/aula_keyboard.py: the sibling ZORNHER ZH980 on the same receiver id
/// ("2.4G Dongle") answers GET_DEVICE_INFO AA 10 18 00 with the level at reply byte 25, marked there as awaiting
/// hardware verification. Only a receiver whose product string contains "ZH870" (trimmed, any case) is opened, and
/// only its FF60:0061 collection on interface 3; the FF59:0061 notification collection (interface 4) is never written.</para>
/// <para>Charge byte: 1 or 2 = on the cable (GS3104T/GS3075T rule), 0 = on battery; unconfirmed on this model. Any
/// other value leaves charging unknown (the GS3104T reads it as "not charging"), the conservative choice for an
/// unverified board.</para>
/// <para>The keyboard itself answers through the receiver, so asking can keep it awake. Typing gate, the MCHOSE K99
/// pattern (<see cref="MchoseK99Provider"/>) per receiver: a receiver is asked only within 10 s of a key on its own
/// keyboard collections (0001:0006 on the same USB receiver), at most every 300 s after an answer and 30 s after a
/// miss; otherwise its last level is held as a paused row, never fresh. With two or more ZH870 receivers each one's
/// keyboard collections are paired through <see cref="IHidTransport.PhysicalParentOf"/>; a receiver Windows can't
/// place is not asked. One receiver holds the plain key; any other gets its collection's instance appended.</para></summary>
public sealed class ZornherZh870Provider : IBackgroundDeviceProvider, IDisposable
{
    public const ushort VendorId = 0x05ac, ProductId = 0x024f, VendorPage = 0xff60, VendorUsage = 0x0061;
    public const int VendorInterface = 3, RequestLength = 33, ReadLength = 32, ReadTimeoutMs = 100, DeadlineMs = 750;
    public const string Marker = "ZH870", DisplayName = "ZORNHER ZH870", Key = "zornher_zh870:024f", Via = "2.4 GHz receiver";

    private sealed class Receiver(string id, byte[] path, IKeyboardActivityGate gate)
    {
        public string Id { get; } = id;
        public byte[] Path { get; } = path;
        public IKeyboardActivityGate Gate { get; } = gate;
        public (int Level, bool Charging, bool ChargingKnown)? Last;
        public double? Fresh, Tried;
        public long Readings;
    }

    private readonly IHidTransport transport;
    private readonly Func<double> monotonic;
    private readonly Func<IKeyboardActivityGate> gateFactory;
    private readonly TimeSpan watchInterval;
    private readonly SemaphoreSlim pollGate = new(1, 1), watchGate = new(1, 1), wakeSignal = new(0, 1);
    private readonly CancellationTokenSource lifetime = new();
    private readonly object lifecycle = new();
    private readonly List<string> diagnostics = [];
    private readonly Dictionary<string, Receiver> receivers = new(StringComparer.Ordinal);
    private readonly HashSet<string> suffixed = new(StringComparer.Ordinal);
    private string? plainReceiver;
    private bool watching, disposed;
    private IReadOnlyList<DeviceStatus> published = [];
    public string Name => "zornher_zh870";
    public IReadOnlyList<string> Diagnostics => diagnostics.ToArray();
    public TimeSpan BackgroundStallTimeout => TimeSpan.FromMinutes(3);

    public ZornherZh870Provider(IHidTransport transport, IClock? clock = null, Func<IKeyboardActivityGate>? activityFactory = null,
        Func<double>? monotonicSeconds = null, TimeSpan? watchInterval = null)
    {
        ArgumentNullException.ThrowIfNull(transport); this.transport = transport;
        monotonic = ProviderMonotonic.Resolve(monotonicSeconds, clock);
        gateFactory = activityFactory ?? (() => new KeyboardActivityGate(monotonic));
        this.watchInterval = watchInterval ?? TimeSpan.FromSeconds(60);
        if (this.watchInterval <= TimeSpan.Zero || this.watchInterval > TimeSpan.FromMinutes(1)) throw new ArgumentOutOfRangeException(nameof(watchInterval));
    }

    /// <summary>The GS3104T-PRO's request: report id 0, AA 10 18, zeros to 33 bytes.</summary>
    public static byte[] Request() { var packet = new byte[RequestLength]; packet[1] = 0xaa; packet[2] = 0x10; packet[3] = 0x18; return packet; }

    /// <summary>The GS3104T-PRO's reply rule (at least 27 bytes; 55 10 at byte 0 or 1; level 1..100 at +25; charge at
    /// +26), except that a charge byte other than 0, 1 or 2 leaves charging unknown.</summary>
    public static (int Level, bool Charging, bool ChargingKnown)? Parse(ReadOnlySpan<byte> reply)
    {
        if (reply.Length < 27) return null;
        for (int at = 0; at <= 1; at++)
        {
            if (reply[at] != 0x55 || reply[at + 1] != 0x10 || at + 26 >= reply.Length) continue;
            int level = reply[at + 25];
            if (level is < 1 or > 100) continue;
            byte charge = reply[at + 26];
            return (level, charge is 1 or 2, charge <= 2);
        }
        return null;
    }

    public static bool IsZh870(HidDeviceInfo info) => info.VendorId == VendorId && info.ProductId == ProductId &&
        info.Product is { } product && product.Trim().Contains(Marker, StringComparison.OrdinalIgnoreCase);

    public static bool IsVendorCollection(HidDeviceInfo info) => IsZh870(info) && info.InterfaceNumber == VendorInterface &&
        info.UsagePage == VendorPage && info.Usage == VendorUsage;

    private static bool IsIo(Exception error) => error is IOException or ArgumentException or Win32Exception;
    private void Note(string message) { if (diagnostics.Count < 64) diagnostics.Add(message); }

    public async Task<IReadOnlyList<DeviceStatus>> PollAsync(CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
        await pollGate.WaitAsync(linked.Token).ConfigureAwait(false); bool scoped = false;
        try
        {
            lock (lifecycle) { ObjectDisposedException.ThrowIf(disposed, this); if (watching) return published.ToArray(); scoped = true; }
            return await PollCore(linked.Token).ConfigureAwait(false);
        }
        finally { if (scoped) CloseGates(); pollGate.Release(); }
    }

    private void CloseGates() { foreach (var receiver in receivers.Values) try { receiver.Gate.Close(); } catch (Exception) { } }

    private Task<IReadOnlyList<DeviceStatus>> PollCore(CancellationToken token)
    {
        diagnostics.Clear(); token.ThrowIfCancellationRequested(); IReadOnlyList<HidDeviceInfo> infos;
        try { infos = transport.Enumerate(VendorId); }
        catch (Exception error) when (error is not OperationCanceledException) { Note("enumerate: " + error.Message); return Task.FromResult<IReadOnlyList<DeviceStatus>>([]); }
        token.ThrowIfCancellationRequested();
        var mine = infos.Where(IsZh870).ToArray();
        var present = mine.Where(IsVendorCollection).DistinctBy(info => Convert.ToHexString(info.Path)).ToArray();
        var presentIds = present.Select(info => Convert.ToHexString(info.Path)).ToHashSet(StringComparer.Ordinal);
        foreach (var gone in receivers.Values.Where(receiver => !presentIds.Contains(receiver.Id)).ToArray())
        {
            Forget(gone); Note($"[{DisplayName}] receiver gone: its held level is dropped");
        }
        if (present.Length == 0) return Task.FromResult<IReadOnlyList<DeviceStatus>>([]);
        foreach (var info in present)
        {
            string id = Convert.ToHexString(info.Path);
            if (receivers.ContainsKey(id)) continue;
            var gate = gateFactory(); gate.Wake += RequestBackgroundRefresh;
            receivers[id] = new Receiver(id, info.Path.ToArray(), gate);
        }
        AssignKeys(present.Select(info => Convert.ToHexString(info.Path)).ToArray());
        var keyboards = mine.Where(info => info.UsagePage == 1 && info.Usage == 6).DistinctBy(info => Convert.ToHexString(info.Path)).ToArray();
        var parents = new Dictionary<string, string?>(StringComparer.Ordinal);
        string? Parent(byte[] path)
        {
            string id = Convert.ToHexString(path);
            if (parents.TryGetValue(id, out var known)) return known;
            string? parent;
            try { parent = transport.PhysicalParentOf(path); } catch (Exception error) when (IsIo(error)) { parent = null; }
            return parents[id] = string.IsNullOrWhiteSpace(parent) ? null : parent.ToUpperInvariant();
        }
        var saved = receivers.Values.ToDictionary(r => r.Id, r => (r.Last, r.Fresh, r.Tried, r.Readings), StringComparer.Ordinal);
        var held = new List<IKeyboardActivityGate>(); var output = new List<DeviceStatus>();
        try
        {
            foreach (var info in present)
            {
                token.ThrowIfCancellationRequested();
                var receiver = receivers[Convert.ToHexString(info.Path)]; string key = KeyOf(receiver.Id);
                IEnumerable<HidDeviceInfo> own = keyboards;
                if (present.Length > 1)
                {
                    string? parent = Parent(receiver.Path);
                    own = parent is null ? [] : keyboards.Where(k => Parent(k.Path) == parent).ToArray();
                }
                var paths = own.Select(k => k.Path).ToArray();
                Note($"[{DisplayName}] {VendorId:x4}:{ProductId:x4} \"{info.Product}\" ({key}): {paths.Length} keyboard collection(s) watched for typing");
                receiver.Gate.Configure(paths); token.ThrowIfCancellationRequested();
                if (paths.Length == 0)
                {
                    Note("  Windows didn't say which keyboard collections belong to this receiver; not asking it");
                    output.Add(IdleStatus(receiver, true)); continue;
                }
                if (!receiver.Gate.Start(token) || !receiver.Gate.Active())
                {
                    token.ThrowIfCancellationRequested(); Note("  queries paused: waiting for keyboard activity"); output.Add(IdleStatus(receiver, true)); continue;
                }
                double now = monotonic();
                if (receiver.Fresh is double at && now - at is >= 0 and < 300) { Note("  cached: next query after fresh interval"); output.Add(Status(receiver)); continue; }
                if (receiver.Tried is double attempt && now - attempt is >= 0 and < 30) { Note("  last query failed; retrying later"); output.Add(IdleStatus(receiver, false)); continue; }
                receiver.Tried = now; var got = Ask(receiver.Path, token); token.ThrowIfCancellationRequested();
                if (got is null) { Note("  no answer (keyboard asleep, off or not this exchange)"); output.Add(IdleStatus(receiver, false)); continue; }
                receiver.Last = got; receiver.Fresh = monotonic(); receiver.Readings++;
                receiver.Gate.Hold(300); held.Add(receiver.Gate); token.ThrowIfCancellationRequested();
                output.Add(Status(receiver));
            }
            return Task.FromResult<IReadOnlyList<DeviceStatus>>(output);
        }
        catch (OperationCanceledException)
        {
            foreach (var receiver in receivers.Values)
                if (saved.TryGetValue(receiver.Id, out var before)) (receiver.Last, receiver.Fresh, receiver.Tried, receiver.Readings) = before;
                else (receiver.Last, receiver.Fresh, receiver.Tried, receiver.Readings) = (null, null, null, 0);
            foreach (var gate in held) try { gate.Hold(0); } catch (Exception) { }
            throw;
        }
    }

    // Keys follow the receiver, not its place in the list: one receiver holds the plain key (so a lone receiver's key,
    // settings and history stay the same), every other one gets its collection's instance appended and keeps it while the
    // app runs. The plain key moves to another receiver only while no receiver has been suffixed.
    private void AssignKeys(IReadOnlyList<string> present)
    {
        if (plainReceiver is null || (suffixed.Count == 0 && !present.Contains(plainReceiver)))
            plainReceiver = present.FirstOrDefault(id => !suffixed.Contains(id)) ?? plainReceiver;
        foreach (var id in present) if (id != plainReceiver) suffixed.Add(id);
    }

    private string KeyOf(string id) => id == plainReceiver ? Key
        : $"{Key}:{HyperXProvider.Stinger2Receiver(receivers.TryGetValue(id, out var receiver) ? receiver.Path : Convert.FromHexString(id))}";

    private void Forget(Receiver receiver)
    {
        receivers.Remove(receiver.Id); receiver.Gate.Wake -= RequestBackgroundRefresh;
        try { receiver.Gate.Configure([]); receiver.Gate.Close(); } catch (Exception) { }
        try { receiver.Gate.Dispose(); } catch (Exception) { }
    }

    private DeviceStatus Status(Receiver receiver)
    {
        var value = receiver.Last ?? throw new InvalidOperationException("No ZH870 reading is cached.");
        return new(KeyOf(receiver.Id), DisplayName, value.Level, value.Charging, true, Name, Kind: "keyboard", Via: Via,
            WakeOnInput: true, ChargingKnown: value.ChargingKnown);
    }

    private DeviceStatus IdleStatus(Receiver receiver, bool paused) => new(KeyOf(receiver.Id), DisplayName, receiver.Last?.Level, false, false, Name,
        Kind: "keyboard", WakeOnInput: true, ChargingKnown: false, PollingPaused: paused);

    /// <summary>One GS3104T-PRO exchange on the FF60:0061 collection, written to Diagnostics as
    /// <c>[zornher_zh870] sent/reply/read</c> lines.</summary>
    private (int Level, bool Charging, bool ChargingKnown)? Ask(byte[] path, CancellationToken token)
    {
        IHidDevice? device = null; int traced = 0;
        void Trace(string what, byte[] bytes)
        {
            if (traced++ < 8) Note($"[{Name}] {what} {Convert.ToHexString(bytes.AsSpan(0, Math.Min(bytes.Length, 12))).ToLowerInvariant()} ({bytes.Length} bytes)");
        }
        try
        {
            token.ThrowIfCancellationRequested(); device = transport.OpenPath(path); token.ThrowIfCancellationRequested();
            var packet = Request(); int sent;
            try { sent = device.Write(packet); }
            catch (Exception error) when (IsIo(error)) { Note("send: " + error.Message); return null; }
            Trace("sent", packet);
            if (sent < 0) return null;
            double deadline = monotonic() + DeadlineMs / 1000.0;
            while (monotonic() < deadline)
            {
                token.ThrowIfCancellationRequested(); byte[] reply;
                try { reply = device.Read(ReadLength, ReadTimeoutMs); }
                catch (Exception error) when (IsIo(error)) { Note("reply: " + error.Message); return null; }
                token.ThrowIfCancellationRequested();
                if (reply.Length != 0) Trace("reply", reply);
                if (Parse(reply) is { } got)
                {
                    Note($"[{Name}] read: {got.Level}%{(got.Charging ? " charging" : "")}{(got.ChargingKnown ? "" : " (charge byte unknown)")}");
                    return got;
                }
            }
            Note($"[{Name}] no reply of the expected shape within {DeadlineMs} ms");
            return null;
        }
        catch (Exception error) when (IsIo(error)) { Note("read/open: " + error.Message); return null; }
        finally { if (device is not null) try { device.Dispose(); } catch (Exception) { } }
    }

    public void RequestBackgroundRefresh()
    {
        lock (lifecycle) { if (disposed || !watching) return; }
        try { wakeSignal.Release(); } catch (SemaphoreFullException) { }
    }

    public async Task WatchAsync(Action<BackgroundDeviceUpdate> publish, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(publish);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
        if (!await watchGate.WaitAsync(0, linked.Token).ConfigureAwait(false)) throw new InvalidOperationException("ZH870 already has an activity watch lease.");
        bool admitted = false;
        try
        {
            await pollGate.WaitAsync(linked.Token).ConfigureAwait(false);
            try { lock (lifecycle) { ObjectDisposedException.ThrowIf(disposed, this); watching = true; admitted = true; } }
            finally { pollGate.Release(); }
            while (true)
            {
                linked.Token.ThrowIfCancellationRequested(); await pollGate.WaitAsync(linked.Token).ConfigureAwait(false);
                IReadOnlyList<DeviceStatus> values; HashSet<string> fresh;
                try
                {
                    var before = receivers.Values.ToDictionary(r => r.Id, r => r.Readings, StringComparer.Ordinal);
                    values = await PollCore(linked.Token).ConfigureAwait(false);
                    // Only a receiver that answered in this round is fresh; held and paused rows never are.
                    fresh = receivers.Values.Where(r => r.Readings != before.GetValueOrDefault(r.Id))
                        .Select(r => KeyOf(r.Id)).ToHashSet(StringComparer.Ordinal);
                    lock (lifecycle) published = values.ToArray();
                }
                finally { pollGate.Release(); }
                linked.Token.ThrowIfCancellationRequested();
                publish(new(values, fresh));
                // The coordinator owns this long-lived lease and schedules no PollAsync while it is active. A 60 s
                // topology/paused heartbeat keeps stall health; typing (Wake) or an explicit refresh wakes it sooner.
                await wakeSignal.WaitAsync(watchInterval, linked.Token).ConfigureAwait(false);
            }
        }
        finally
        {
            if (admitted)
            {
                await pollGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try { CloseGates(); lock (lifecycle) watching = false; }
                finally { pollGate.Release(); }
            }
            watchGate.Release();
        }
    }

    public void Close() => CloseGates();

    public void Dispose()
    {
        lock (lifecycle) { if (disposed) return; disposed = true; }
        lifetime.Cancel();
        foreach (var receiver in receivers.Values.ToArray()) { receiver.Gate.Wake -= RequestBackgroundRefresh; try { receiver.Gate.Dispose(); } catch (Exception) { } }
    }
}
