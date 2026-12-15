using System.ComponentModel;
using HaloBattery.Core.Abstractions;
using HaloBattery.Core.Transport;

namespace HaloBattery.Core.Providers.Vendors;

// Immutable providers/monsgeek.py + test_device_pr352_monsgeek.py. Named wire
// source: MonsGeek Driver v4 index.bc699543.js ___dongleCheck24GStatusByF7.
// Config FFFF:0002 only, keyboard link/type gate; checksum only gen2 PID5006.
// Mouse dongles (kind "mouse") take the same F7 status and read its mouse slot instead.
// 3151:5045 (URX Core M1, product "2.4G Wireless Mouse"): URX HUB (hub.urx.co.in) chunk
// 0s25bu4t8dp9f.js lists it as a "rongyuan" 2.4G mouse on FFFF:0002 and polls
// buildReceiverGetStatus (F7, no checksum) every 2 s; parseReceiverStatus reads, after the
// report id, mouseBattery at byte 2 and mouseDisconnected (== 1) at byte 4. No charging
// field. The id is also on the GearHub/Attack Shark receiver list, so the icon keeps the
// dongle's own (brandless) product string.
public sealed class MonsgeekProvider : IDeviceProvider
{
    public static IReadOnlyDictionary<ushort, (string Name, string Kind)> Dongles { get; } = new Dictionary<ushort, (string, string)>
    { [0x5026] = ("MonsGeek FUN60 Pro", "keyboard"), [0x5006] = ("Attack Shark X820 Ultra", "keyboard"), [0x5045] = ("2.4G Wireless Mouse", "mouse") };
    private readonly IHidTransport transport;
    private readonly IClock clock;
    private readonly bool nativeWriteErrorsAsNegative;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly List<string> diagnostics = [];
    private readonly Dictionary<string, (int Level, string Name, double When)> last = new(StringComparer.Ordinal);
    public string Name => "monsgeek";
    public IReadOnlyList<string> Diagnostics => diagnostics.ToArray();
    public MonsgeekProvider(IHidTransport transport, IClock? clock = null, bool? nativeWriteErrorsAsNegative = null)
    { this.transport = transport; this.clock = clock ?? new SystemClock(); this.nativeWriteErrorsAsNegative = nativeWriteErrorsAsNegative ?? transport is HidApiNative; }
    public IReadOnlyDictionary<string, (int Level, string Name, double When)> SnapshotLast() => new Dictionary<string, (int, string, double)>(last, StringComparer.Ordinal);
    public static byte[] MakeRequest(int? pid = null) { var r = new byte[65]; r[1] = 0xf7; if (pid == 0x5006) r[8] = 8; return r; }
    public static (int Level, int Mouse, int Kind)? ParseStatus(ReadOnlySpan<byte> r) => r.Length < 9 || r[7] is not (1 or 3) || r[4] != 0 || r[2] > 100 ? null : (r[2], r[3], r[7]);
    /// <summary>Mouse slot of the F7 status (hidapi buffer, report id at 0): r[3] level,
    /// r[5] 0 = online, 1 = offline/asleep. Null = not a status answer: another link value
    /// or an online level outside 1-100 (an all-zero reply included). Offline carries no level.</summary>
    public static (int? Level, bool Offline)? ParseMouseStatus(ReadOnlySpan<byte> r)
    {
        if (r.Length < 6) return null;
        if (r[5] == 1) return (null, true);
        return r[5] == 0 && r[3] is >= 1 and <= 100 ? (r[3], false) : null;
    }
    private static string KindOf(string key) => ushort.TryParse(key.AsSpan("monsgeek:".Length), System.Globalization.NumberStyles.HexNumber, null, out var pid) && Dongles.TryGetValue(pid, out var model) ? model.Kind : "keyboard";
    private static bool IsIo(Exception e) => e is IOException or ArgumentException or Win32Exception;
    private static string Strip(string s) { int first = 0, end = s.Length; static bool Space(char c) => char.IsWhiteSpace(c) || c is >= '\u001c' and <= '\u001f'; while (first < end && Space(s[first])) first++; while (end > first && Space(s[end - 1])) end--; return s[first..end]; }
    private async Task<T> Guarded<T>(Func<Task<T>> operation, CancellationToken token)
    {
        await gate.WaitAsync(token).ConfigureAwait(false); var before = SnapshotLast();
        try { token.ThrowIfCancellationRequested(); var result = await operation().ConfigureAwait(false); token.ThrowIfCancellationRequested(); return result; }
        catch { last.Clear(); foreach (var item in before) last[item.Key] = item.Value; throw; } finally { gate.Release(); }
    }
    public Task<(int Level, int Mouse, int Kind)?> QueryAsync(byte[] path, ushort pid, CancellationToken cancellationToken = default) => Guarded(() => Query(path, pid, cancellationToken), cancellationToken);
    public Task<IReadOnlyList<DeviceStatus>> PollAsync(CancellationToken cancellationToken = default) => Guarded(() => Poll(cancellationToken), cancellationToken);
    private async Task<(int Level, int Mouse, int Kind)?> Query(byte[] path, ushort pid, CancellationToken token) =>
        await Exchange(path, pid, r => ParseStatus(r) is not null, token).ConfigureAwait(false) is { } reply ? ParseStatus(reply) : null;
    private async Task<byte[]?> Exchange(byte[] path, ushort pid, Func<byte[], bool> accept, CancellationToken token)
    {
        IHidDevice? dev = null;
        try
        {
            try { token.ThrowIfCancellationRequested(); dev = transport.OpenPath(path); token.ThrowIfCancellationRequested(); }
            catch (Exception e) when (e is IOException or ArgumentException or Win32Exception) { diagnostics.Add("    open: " + e.Message); return null; }
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    token.ThrowIfCancellationRequested();
                    try { dev.SendFeatureReport(MakeRequest(pid)); } catch (IOException) when (nativeWriteErrorsAsNegative) { }
                    token.ThrowIfCancellationRequested();
                }
                catch (Exception e) when (IsIo(e)) { diagnostics.Add("    send: " + e.Message); return null; }
                token.ThrowIfCancellationRequested(); await clock.DelayAsync(TimeSpan.FromSeconds(.02), token).ConfigureAwait(false); token.ThrowIfCancellationRequested();
                byte[] reply;
                try { token.ThrowIfCancellationRequested(); reply = dev.GetFeatureReport(0, 65); token.ThrowIfCancellationRequested(); }
                catch (Exception e) when (IsIo(e)) { continue; }
                if (accept(reply)) { diagnostics.Add($"    answer (attempt {attempt + 1}): " + Convert.ToHexString(reply.AsSpan(0, Math.Min(12, reply.Length)))); return reply; }
            }
            diagnostics.Add("    no 0xF7 answer"); return null;
        }
        finally { if (dev is not null) try { dev.Dispose(); } catch { } }
    }
    private async Task<IReadOnlyList<DeviceStatus>> Poll(CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); diagnostics.Clear(); IReadOnlyList<HidDeviceInfo> infos;
        try { infos = transport.Enumerate(0x3151); } catch (Exception e) when (e is not OperationCanceledException) { diagnostics.Add("enumerate: " + e.Message); return []; }
        token.ThrowIfCancellationRequested(); var output = new List<DeviceStatus>(); var seen = new HashSet<string>(StringComparer.Ordinal); var offline = new HashSet<string>(StringComparer.Ordinal);
        foreach (var d in infos)
        {
            if (d.VendorId != 0x3151 || !Dongles.TryGetValue(d.ProductId, out var model)) continue;
            string product = Strip(d.Product ?? ""), name = product.Length != 0 ? product : model.Name, key = $"monsgeek:{d.ProductId:x4}";
            if (seen.Contains(key) || offline.Contains(key) || d.UsagePage != 0xffff || d.Usage != 2) continue;
            diagnostics.Add($"[MonsGeek] pid={d.ProductId:x4} product='{product}' iface={d.InterfaceNumber} usage=ffff:{d.Usage:x4}");
            if (model.Kind == "mouse")
            {
                var answer = await Exchange(d.Path, d.ProductId, r => ParseMouseStatus(r) is not null, token).ConfigureAwait(false); token.ThrowIfCancellationRequested();
                if (answer is null || ParseMouseStatus(answer) is not { } mouse) continue;
                if (mouse.Offline || mouse.Level is not int level) { offline.Add(key); diagnostics.Add($"  -> {key}: receiver reports the mouse offline (asleep or off)"); continue; }
                seen.Add(key); diagnostics.Add($"  -> {key}: mouse {level}%");
                double at = clock.UnixSeconds; token.ThrowIfCancellationRequested(); last[key] = (level, name, at);
                output.Add(new(key, name, level, false, true, Name, Kind: "mouse", ChargingKnown: false));
                continue;
            }
            var got = await Query(d.Path, d.ProductId, token).ConfigureAwait(false); token.ThrowIfCancellationRequested(); if (got is not { } reading) continue;
            seen.Add(key); diagnostics.Add($"  -> {key}: {reading.Level}% (device type {reading.Kind})");
            double when = clock.UnixSeconds; token.ThrowIfCancellationRequested(); last[key] = (reading.Level, name, when);
            output.Add(new(key, name, reading.Level, false, true, Name, Kind: "keyboard", ChargingKnown: false));
        }
        double now = clock.UnixSeconds; token.ThrowIfCancellationRequested();
        foreach (var item in last)
        {
            if (seen.Contains(item.Key) || now - item.Value.When >= 300) continue;
            output.Add(new(item.Key, item.Value.Name, item.Value.Level, false, false, Name, Kind: KindOf(item.Key), ChargingKnown: false, Asleep: offline.Contains(item.Key)));
        }
        token.ThrowIfCancellationRequested(); return output;
    }
}
