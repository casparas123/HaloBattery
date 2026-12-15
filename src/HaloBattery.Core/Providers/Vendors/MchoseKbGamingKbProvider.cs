using HaloBattery.Core.Abstractions;
using HaloBattery.Core.Providers.Generic;
using HaloBattery.Core.Providers.Vendors.Shared;
using HaloBattery.Core.Transport;

namespace HaloBattery.Core.Providers.Vendors;

/// <summary>Keyboards on SinoWealth's "Gaming KB" 2.4 GHz receiver 258A:0150 (#839: G-Lab Keyz Elite
/// 300 WG; also sold with BASIKE and Royal Kludge keyboards). Facts only (no code copied) from Battery
/// Hub (battery-hub/battery-hub, MIT) at 458c3bf3, src/main/hid/drivers/compx.js and its issue #89:
/// Royal Kludge's own RK Keyboard Software V4.6 lists this receiver and reads it with the 20-byte
/// report-0x13 battery frame 13 4A 01 .. on FF02:0002, answered 13 4A 01 00 02 &lt;level&gt; &lt;state&gt;
/// .. &lt;sum&gt;, the same frame as MCHOSE's M HUB (<see cref="MchoseKbProvider"/>); owners' scans of
/// 258A:0150 caught the receiver's 13 0A 01 00 04 02 01 link push in that framing. Not confirmed on
/// hardware by Battery Hub or Halo. 258A is SinoWealth's vendor id and other boards under it take
/// flash writes on their command channel, so only this product id, only the interface-1 FF02:0002
/// collection, only with Windows reporting the 20-byte output report and only with the receiver's
/// "Gaming KB" product string gets the frame. A separate class (same Settings family as mchose_kb)
/// so the MCHOSE keyboard reader's pinned enumeration stays unchanged. A silent receiver keeps its
/// last level greyed as asleep, tied to the collection it was read from.</summary>
public sealed class MchoseKbGamingKbProvider : IDeviceProvider
{
    public const ushort VendorId = 0x258a, ProductId = 0x0150;
    public const string Product = "Gaming KB";
    public const string Key = "mchose_kb:258a0150", DisplayName = "Wireless keyboard (258A:0150 receiver)";
    public const double AsleepKeepSeconds = 1800;
    private readonly IHidTransport transport;
    private readonly MchoseKbProvider reader;
    private readonly CompXProtocol compx;
    private readonly Func<double> monotonic;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly List<string> diagnostics = [];
    private (int Level, double When, byte[] Path)? last;
    public string Name => "mchose_kb";
    public IReadOnlyList<string> Diagnostics => diagnostics.ToArray();

    public MchoseKbGamingKbProvider(IHidTransport transport, IClock? clock = null, IGenericHidReportCaps? caps = null, Func<double>? monotonicSeconds = null)
    {
        this.transport = transport ?? throw new ArgumentNullException(nameof(transport));
        reader = new MchoseKbProvider(transport, clock, caps); compx = new CompXProtocol(caps);
        monotonic = ProviderMonotonic.Resolve(monotonicSeconds, clock);
    }

    private static bool IsGamingKb(HidDeviceInfo d) => string.Equals(d.Product?.Trim(), Product, StringComparison.OrdinalIgnoreCase);

    /// <summary>The battery collection of a "Gaming KB" receiver on this id, or null.</summary>
    public HidDeviceInfo? Pick(IReadOnlyList<HidDeviceInfo> infos, CancellationToken token = default)
    {
        foreach (var d in infos.Where(d => d.VendorId == VendorId && d.ProductId == ProductId && d.InterfaceNumber == 1 && d.UsagePage == 0xff02 && d.Usage == 2))
        {
            if (!IsGamingKb(d)) { diagnostics.Add($"[Gaming KB 258a:0150] product '{d.Product}' is not '{Product}'; nothing sent"); continue; }
            int? length = compx.OutputLength(d.Path, token);
            if (length == MchoseKbProvider.ReportSize) return d;
            diagnostics.Add($"[Gaming KB 258a:0150] output={(length?.ToString() ?? "unknown")} is not the {MchoseKbProvider.ReportSize}-byte report; nothing sent");
        }
        return null;
    }

    public async Task<IReadOnlyList<DeviceStatus>> PollAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            diagnostics.Clear(); cancellationToken.ThrowIfCancellationRequested(); IReadOnlyList<HidDeviceInfo> infos;
            try { infos = transport.Enumerate(VendorId); }
            catch (Exception e) when (e is not OperationCanceledException) { diagnostics.Add("enumerate: " + e.Message); return []; }
            cancellationToken.ThrowIfCancellationRequested();
            var d = Pick(infos, cancellationToken);
            if (last is { } held && (d is null || !held.Path.AsSpan().SequenceEqual(d.Path)))
            {
                last = null; diagnostics.Add("[Gaming KB 258a:0150] receiver gone or at another path: held level dropped");
            }
            if (d is null) return [];
            diagnostics.Add("[Gaming KB 258a:0150] sent 13 4A 01");
            var trace = new List<string>();
            var got = await reader.ReadAsync(d.Path, cancellationToken, trace).ConfigureAwait(false);
            diagnostics.AddRange(trace);
            cancellationToken.ThrowIfCancellationRequested();
            if (got is { } reading)
            {
                bool? charging = MchoseKbProvider.ParseCharging(reading.Flags);
                last = (reading.Level, monotonic(), d.Path.ToArray());
                diagnostics.Add($"  -> {Key}: {reading.Level}% flags=0x{reading.Flags:x2}");
                return [new(Key, DisplayName, reading.Level, charging ?? false, true, Name, Kind: "keyboard", Via: "2.4 GHz receiver", WakeOnInput: true, ChargingKnown: charging.HasValue)];
            }
            if (last is { } old && monotonic() - old.When <= AsleepKeepSeconds)
                return [new(Key, DisplayName, old.Level, false, false, Name, Kind: "keyboard", Via: "2.4 GHz receiver", WakeOnInput: true, ChargingKnown: false, Asleep: true)];
            last = null;
            return [];
        }
        finally { gate.Release(); }
    }
}
