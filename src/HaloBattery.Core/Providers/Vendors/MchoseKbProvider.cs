using System.ComponentModel;
using HaloBattery.Core.Abstractions;
using HaloBattery.Core.Providers.Generic;
using HaloBattery.Core.Providers.Vendors.Shared;
using HaloBattery.Core.Transport;

namespace HaloBattery.Core.Providers.Vendors;

/// <summary>Exact M HUB K87/G98 Pro output protocol from providers/mchose_kb.py and
/// tests/test_device_pr352_mchose_kb.py. Manufacturer main-DQZs6ZzX.js SHA256
/// 61588300659c7802018831d78a98af1dfd7967d70a8d286bfbd3e4d424173227.
/// The 19-byte command body receives its checksum before HIDAPI: only 20-byte
/// replies/requests are sourced. No 19-byte wired exception is implemented.
/// MCHOSE G75 Pro on the shared Compx receiver 3554:FA09 (Python 494617d8 #612, 938b6da3 #636):
/// the same interface-1 FF02:0002 collection and the same getBattery frame, measured on a
/// G75 Pro (13 4A 01 00 02 2F 01 .. 90 = 47 %); the 0x4A command and its level byte on this
/// receiver were first published by baigegege/halobattery-mchose-zh (providers/compx.py).
/// The id is shared with AULA / LEOBOG keyboards that take the 17-byte Compx frame, so the
/// frame is sent only when Windows reports the 20-byte output report, a silent FA09 receiver
/// gets no placeholder icon, and the icon is named after the receiver.
/// 3554:FB40 is the same BY keyboard receiver layout per BatteryHub 1.1.4 src/drivers/aula.cpp
/// (kReceivers, 1f964ae1, GPL-3.0, protocol reference only; untested there and in Halo). It is
/// shared with IO by Red Square mice that take 17-byte Compx frames, so it gets the same
/// 20-byte output gate and no placeholder as FA09.
/// #937: the Redragon Ucal Pro (K673 Pro) on the same FA09 receiver and 20-byte collection does not
/// answer 13 4A. Its owner's captures show it answering the read-only identity query
/// 13 05 01 00 .. 19 with 13 05 01 00 0A 03 00 00 00 00 BA .. F0 (model bytes 5-10) and pushing a
/// battery notification 13 0A 01 00 04 05 LL FF .. SS (level byte 6, cable bit 0x10 of byte 7,
/// additive checksum over bytes 0-18), not after every request. Sources, facts only:
/// mmaatteusz/redragon-k673-pro-protocol docs/protocol.md and k673.py @5875b97c (no licence; the
/// owner's hardware captures) and ferloom/Wireless-Device-Battery-Monitor src/drivers/aula.rs
/// @3b206260 (BatteryHub 3.0, GPL-3.0; confirmed on the owner's keyboard). Both ask only a
/// "2.4G Wireless Receiver" on interface 1 FF02:0002 with 20-byte reports, and identify the keyboard
/// by the model bytes, never by the shared id alone.</summary>
public sealed class MchoseKbProvider(IHidTransport transport, IClock? clock = null, IGenericHidReportCaps? caps = null) : IDeviceProvider
{
    public const ushort Vendor = 0x41e4;
    public const int ReportSize = 20;
    /// <summary>#937: the tray name of a receiver whose identity reply names a K673 Pro.</summary>
    public const string K673Name = "Redragon Ucal Pro (K673 Pro)";
    /// <summary>#937: how long a receiver that left the identity query unanswered is not asked it again,
    /// and how long a K673 Pro that answers its identity without a battery notification keeps its last level live.</summary>
    public const double K673RetrySeconds = 300;
    /// <summary>#937: how long one identity exchange listens: about the sources' 0.6 s for an unknown receiver and
    /// their 1.3 s resend interval for an identified K673 Pro (set off the 100 ms read steps).</summary>
    private const double IdentifySeconds = .55, K673ReadSeconds = 1.25;
    private readonly IHidTransport transport = transport ?? throw new ArgumentNullException(nameof(transport));
    private readonly IClock clock = clock ?? new SystemClock();
    private readonly Func<double> monotonic = ProviderMonotonic.Resolve(null, clock);
    private readonly CompXProtocol compx = new(caps);
    private readonly SemaphoreSlim pollGate = new(1, 1);
    private readonly List<string> diagnostics = [];
    private readonly Dictionary<string, (int Level, string Name)> retained = new(StringComparer.Ordinal);
    /// <summary>#937: per FA09 collection path, what its identity query said (see K673Identity).</summary>
    private readonly Dictionary<string, K673Identity> identities = new(StringComparer.Ordinal);
    /// <summary>#937: per FA09 collection path, the last K673 battery notification and when it came.</summary>
    private readonly Dictionary<string, (int Level, int Flags, double When)> k673Last = new(StringComparer.Ordinal);
    /// <summary>K673: identified as a K673 Pro; otherwise another model answered (RetryAt infinite) or nothing
    /// answered (asked again at RetryAt, monotonic seconds).</summary>
    private sealed record K673Identity(bool K673, double RetryAt);
    public string Name => "mchose_kb";
    public IReadOnlyList<string> Diagnostics => diagnostics.ToArray();
    /// <summary>mchose_kb.py PRODUCTS: (vendor id, product id) to tray name.</summary>
    public static IReadOnlyDictionary<(ushort Vid, ushort Pid), string> Products { get; } = new Dictionary<(ushort, ushort), string>
    { [(Vendor, 0x2001)] = "MCHOSE K87", [(Vendor, 0x2004)] = "MCHOSE G98 Pro", [(0x3554, 0xfa09)] = "Compx 2.4 GHz keyboard", [(0x3554, 0xfb40)] = "Compx 2.4 GHz keyboard" };
    /// <summary>mchose_kb.py PLACEHOLDER: receivers that keep a "no reading yet" icon while silent.</summary>
    public static bool HasPlaceholder(ushort vid, ushort pid) => vid == Vendor && pid is 0x2001 or 0x2004;
    /// <summary>mchose_kb.py SHARED: written to only when Windows reports the 20-byte output report.</summary>
    public static bool IsShared(ushort vid, ushort pid) => vid == 0x3554 && pid is 0xfa09 or 0xfb40;
    /// <summary>mchose_kb.py VENDORS, sorted as Python sorts them.</summary>
    public static IReadOnlyList<ushort> Vendors { get; } = Products.Keys.Select(id => id.Vid).Distinct().Order().ToArray();
    /// <summary>mchose_kb.py _key: MCHOSE's own ids keep their original keys.</summary>
    public static string Key(int vid, int pid) => vid == Vendor ? $"mchose_kb:{pid:x4}" : $"mchose_kb:{vid:x4}{pid:x4}";
    public static byte[] Request()
    {
        var result = new byte[20]; result[0] = 0x13; result[1] = 0x4a; result[2] = 1; result[19] = 0x5e; return result;
    }
    /// <summary>#937: the read-only identity query, 13 05 01 00, zeros, additive checksum 19.</summary>
    public static byte[] IdentityRequest()
    {
        var result = new byte[20]; result[0] = 0x13; result[1] = 5; result[2] = 1; result[19] = 0x19; return result;
    }
    public static (int Level, int Flags)? ParseReply(ReadOnlySpan<byte> reply)
    {
        if (reply.Length != 20 || reply[0] != 0x13 || reply[1] != 0x4a || reply[2] != 1 || reply[3] != 0) return null;
        int sum = 0; foreach (byte value in reply[..19]) sum += value;
        if ((sum & 0xff) != reply[19] || reply[5] > 100) return null;
        return (reply[5], reply[6]);
    }
    private static bool Checksum(ReadOnlySpan<byte> reply)
    {
        int sum = 0; foreach (byte value in reply[..19]) sum += value; return (sum & 0xff) == reply[19];
    }
    /// <summary>#937: the six model bytes (5-10) of an identity reply 13 05 01 00 .., or null; an all-zero model is no answer.</summary>
    public static byte[]? ParseIdentity(ReadOnlySpan<byte> reply)
    {
        if (reply.Length != 20 || reply[0] != 0x13 || reply[1] != 5 || reply[2] != 1 || reply[3] != 0 || !Checksum(reply)) return null;
        var model = reply[5..11].ToArray(); return model.Any(b => b != 0) ? model : null;
    }
    /// <summary>#937: the K673 Pro's model bytes in its identity reply.</summary>
    public static bool IsK673(ReadOnlySpan<byte> model) => model.SequenceEqual(K673Model);
    private static ReadOnlySpan<byte> K673Model => [3, 0, 0, 0, 0, 0xba];
    private static ReadOnlySpan<byte> K673BatteryPrefix => [0x13, 0x0a, 1, 0, 4, 5];
    /// <summary>#937: a K673 battery notification 13 0A 01 00 04 05 LL FF .. SS: (level 0-100, flags byte); other
    /// 0A subtypes, bad checksums and levels over 100 are null.</summary>
    public static (int Level, int Flags)? ParseK673Battery(ReadOnlySpan<byte> reply)
    {
        if (reply.Length != 20 || !reply[..6].SequenceEqual(K673BatteryPrefix) || !Checksum(reply) || reply[6] > 100) return null;
        return (reply[6], reply[7]);
    }
    /// <summary>#937: bit 0x10 of the flags byte is cable power (01 on battery, 11 / 10 with the cable).</summary>
    public static bool K673Cable(int flags) => (flags & 0x10) != 0;
    public static bool? ParseCharging(int flags) => ((flags >> 4) & 15) switch { 0 => false, 1 => true, _ => null };
    private static bool IsIo(Exception error) => error is IOException or ArgumentException or Win32Exception;
    /// <summary>#937: an FA09 control the sources ask the identity query on (interface 1 FF02:0002 is checked by the
    /// caller, the 20-byte output report by the shared-id gate): the receiver's product string must be
    /// "2.4G Wireless Receiver".</summary>
    private static bool K673Candidate(HidDeviceInfo info) => info.VendorId == 0x3554 && info.ProductId == 0xfa09 &&
        string.Equals(info.Product?.Trim(), "2.4G Wireless Receiver", StringComparison.OrdinalIgnoreCase);
    public Task<(int Level, int Flags)?> ReadAsync(byte[] path, CancellationToken token = default) => Guarded(() => ReadCore(path, token), token);
    public Task<IReadOnlyList<DeviceStatus>> PollAsync(CancellationToken cancellationToken = default) => Guarded(() => PollCore(cancellationToken), cancellationToken);
    private async Task<T> Guarded<T>(Func<T> operation, CancellationToken token)
    {
        await pollGate.WaitAsync(token).ConfigureAwait(false);
        var snapshot = new Dictionary<string, (int Level, string Name)>(retained, StringComparer.Ordinal);
        var identitySnapshot = new Dictionary<string, K673Identity>(identities, StringComparer.Ordinal);
        var k673Snapshot = new Dictionary<string, (int Level, int Flags, double When)>(k673Last, StringComparer.Ordinal);
        try { token.ThrowIfCancellationRequested(); var result = operation(); token.ThrowIfCancellationRequested(); return result; }
        catch (OperationCanceledException)
        {
            retained.Clear(); foreach (var pair in snapshot) retained.Add(pair.Key, pair.Value);
            identities.Clear(); foreach (var pair in identitySnapshot) identities.Add(pair.Key, pair.Value);
            k673Last.Clear(); foreach (var pair in k673Snapshot) k673Last.Add(pair.Key, pair.Value);
            throw;
        }
        finally { pollGate.Release(); }
    }
    private IReadOnlyList<DeviceStatus> PollCore(CancellationToken token)
    {
        diagnostics.Clear(); var infos = new List<HidDeviceInfo>();
        foreach (ushort vendor in Vendors)
        {
            token.ThrowIfCancellationRequested();
            try { infos.AddRange(transport.Enumerate(vendor)); }
            catch (Exception error) when (error is not OperationCanceledException) { diagnostics.Add($"enumerate {vendor:x4}: " + error.Message); }
        }
        token.ThrowIfCancellationRequested(); var result = new List<DeviceStatus>(); var seen = new HashSet<string>(StringComparer.Ordinal);
        var k673Paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var info in infos)
        {
            token.ThrowIfCancellationRequested();
            if (!Products.TryGetValue((info.VendorId, info.ProductId), out string? name) ||
                info.UsagePage != 0xff02 || info.Usage != 2 || info.InterfaceNumber != 1) continue;
            string key = Key(info.VendorId, info.ProductId); if (seen.Contains(key)) continue;
            if (IsShared(info.VendorId, info.ProductId) && compx.OutputLength(info.Path, token) is var length && length != ReportSize)
            {
                diagnostics.Add($"[MCHOSE-KB] {info.VendorId:x4}:{info.ProductId:x4} output={(length?.ToString() ?? "None")} is not the {ReportSize}-byte report; not an MCHOSE receiver, nothing sent");
                continue;
            }
            bool k673Candidate = K673Candidate(info); string path = Convert.ToHexString(info.Path);
            if (k673Candidate) k673Paths.Add(path);
            if (k673Candidate && identities.TryGetValue(path, out var identity) && identity.K673)
            {
                // #937: a receiver whose identity reply named a K673 Pro gets the identity query only, never 13 4A.
                diagnostics.Add($"[MCHOSE-KB] {info.VendorId:x4}:{info.ProductId:x4} {K673Name}: identity query only (13 05)");
                if (ReadK673(info, path, key, true, token) is { } known) { seen.Add(key); result.Add(known); }
                continue;
            }
            var got = ReadCore(info.Path, token);
            if (got is null)
            {
                if (k673Candidate && (!identities.TryGetValue(path, out var asked) || monotonic() >= asked.RetryAt))
                {
                    diagnostics.Add($"[MCHOSE-KB] {info.VendorId:x4}:{info.ProductId:x4} no reply to 13 4A; asking the read-only identity query (13 05)");
                    if (ReadK673(info, path, key, false, token) is { } found) { seen.Add(key); result.Add(found); }
                }
                continue;
            }
            token.ThrowIfCancellationRequested(); bool? charging = ParseCharging(got.Value.Flags);
            seen.Add(key); retained[key] = (got.Value.Level, name);
            result.Add(new(key, name, got.Value.Level, charging ?? false, true, Name, Kind: "keyboard", WakeOnInput: true, ChargingKnown: charging.HasValue));
            diagnostics.Add($"  -> {key}: {got.Value.Level}% (flags 0x{got.Value.Flags:x2})");
        }
        // #937: a receiver that left (unplugged, or another USB path) starts over.
        foreach (string gone in identities.Keys.Where(path => !k673Paths.Contains(path)).ToArray()) { identities.Remove(gone); k673Last.Remove(gone); }
        // Python intentionally adds offline statuses only when NO model answered.
        // Its ASLEEP_KEEP constant is not used; the per-model level cache is indefinite.
        // Only MCHOSE's own receivers get a placeholder; the shared Compx one keeps a known level.
        if (seen.Count == 0)
        foreach (var (vid, pid) in infos.Select(info => (info.VendorId, info.ProductId)).Where(Products.ContainsKey).Distinct().Order())
        {
            string key = Key(vid, pid);
            if (retained.TryGetValue(key, out var saved)) result.Add(new(key, saved.Name, saved.Level, false, false, Name, Kind: "keyboard", WakeOnInput: true));
            else if (HasPlaceholder(vid, pid)) result.Add(new(key, Products[(vid, pid)], null, false, false, Name, Kind: "keyboard", WakeOnInput: true));
        }
        token.ThrowIfCancellationRequested(); return result;
    }
    /// <summary>#937: one identity query on an FA09 control, then its frames for up to 1.25 s (0.55 s while the model is
    /// unknown and nothing identified it yet). Identity and battery frames may come in either order; a battery
    /// notification counts only from a receiver identified as a K673 Pro (now or on an earlier poll).</summary>
    private DeviceStatus? ReadK673(HidDeviceInfo info, string path, string key, bool known, CancellationToken token)
    {
        IHidDevice? device = null; byte[]? model = null; (int Level, int Flags)? battery = null;
        try
        {
            token.ThrowIfCancellationRequested(); device = transport.OpenPath(info.Path); token.ThrowIfCancellationRequested();
            try { device.SetNonBlocking(true); } catch (Exception error) when (error is not OperationCanceledException) { }
            try
            {
                int sent = device.Write(IdentityRequest()); token.ThrowIfCancellationRequested();
                if (sent != 20) { diagnostics.Add($"    identity write refused/short ({sent})"); return null; }
            }
            catch (Exception error) when (IsIo(error)) { diagnostics.Add("    identity write: " + error.Message); return null; }
            double start = monotonic();
            while (true)
            {
                token.ThrowIfCancellationRequested(); double elapsed = monotonic() - start;
                bool k673 = known || (model is not null && IsK673(model));
                if (elapsed >= K673ReadSeconds || (!k673 && elapsed >= IdentifySeconds) || (k673 && battery is not null)) break;
                byte[] reply;
                try { reply = device.Read(20, 100); }
                catch (Exception error) when (IsIo(error)) { break; }
                token.ThrowIfCancellationRequested(); if (reply.Length == 0) continue;
                if (ParseIdentity(reply) is { } named) { model = named; if (!IsK673(named)) break; }
                if (ParseK673Battery(reply) is { } level) battery = level;
            }
        }
        catch (Exception error) when (IsIo(error)) { diagnostics.Add("    open/read: " + error.Message); return null; }
        finally { if (device is not null) try { device.Dispose(); } catch (Exception) { } }
        token.ThrowIfCancellationRequested(); double now = monotonic();
        if (model is not null && !IsK673(model))
        {
            identities[path] = new(false, double.PositiveInfinity); k673Last.Remove(path);
            diagnostics.Add($"    identity {Convert.ToHexString(model)}: not a K673 Pro; only 13 4A from now on");
            return null;
        }
        if (model is null && !known)
        {
            identities[path] = new(false, now + K673RetrySeconds);
            diagnostics.Add($"    no identity reply; asked again in {K673RetrySeconds:0} s at the earliest");
            return null;
        }
        identities[path] = new(true, double.PositiveInfinity);
        if (model is not null && !known) diagnostics.Add($"    identity {Convert.ToHexString(model)}: {K673Name}");
        if (battery is { } reading)
        {
            k673Last[path] = (reading.Level, reading.Flags, now); retained[key] = (reading.Level, K673Name);
            diagnostics.Add($"  -> {key}: {reading.Level}% (K673 battery notification, flags 0x{reading.Flags:x2})");
            return new(key, K673Name, reading.Level, K673Cable(reading.Flags), true, Name, Kind: "keyboard", WakeOnInput: true, ChargingKnown: true);
        }
        // The keyboard pushes its battery notification after most identity requests, not all of them: one that
        // answered its identity this poll is awake and linked, so a recent level stays live instead of greying.
        if (model is not null && k673Last.TryGetValue(path, out var last) && now - last.When <= K673RetrySeconds)
        {
            diagnostics.Add($"    identity answered without a battery notification; keeping {last.Level}% from {now - last.When:0} s ago");
            return new(key, K673Name, last.Level, K673Cable(last.Flags), true, Name, Kind: "keyboard", WakeOnInput: true, ChargingKnown: true);
        }
        diagnostics.Add(model is null ? "    no answer (asleep, or out of range)" : "    identity answered without a battery notification; no recent level to show");
        return null;
    }
    private (int Level, int Flags)? ReadCore(byte[] path, CancellationToken token)
    {
        IHidDevice? device = null;
        try
        {
            token.ThrowIfCancellationRequested(); device = transport.OpenPath(path); token.ThrowIfCancellationRequested();
            try { device.SetNonBlocking(true); } catch (Exception error) when (error is not OperationCanceledException) { }
            for (int attempt = 0; attempt < 3; attempt++)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    int sent = device.Write(Request()); token.ThrowIfCancellationRequested();
                    if (sent != 20) { diagnostics.Add($"    write refused/short ({sent})"); return null; }
                }
                catch (Exception error) when (IsIo(error)) { diagnostics.Add("    write: " + error.Message); return null; }
                double deadline = clock.UnixSeconds + .15;
                while (clock.UnixSeconds < deadline)
                {
                    token.ThrowIfCancellationRequested(); byte[] reply;
                    try { reply = device.Read(20, 100); }
                    catch (Exception error) when (IsIo(error)) { break; }
                    token.ThrowIfCancellationRequested(); if (reply.Length == 0) continue;
                    var parsed = ParseReply(reply); if (parsed is not null) return parsed;
                }
            }
            return null;
        }
        catch (Exception error) when (IsIo(error)) { diagnostics.Add("    open/read: " + error.Message); return null; }
        finally { if (device is not null) try { device.Dispose(); } catch (Exception) { } }
    }
}
