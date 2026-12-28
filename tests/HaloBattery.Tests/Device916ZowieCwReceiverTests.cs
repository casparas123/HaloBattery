using HaloBattery.Core.Abstractions;
using HaloBattery.Core.Providers.Vendors;
using HaloBattery.Core.Transport;
using HaloBattery.Tests.Golden;
using Xunit;
using static HaloBattery.Tests.VendorMouseQueryWire;

namespace HaloBattery.Tests;

// #916: the EC-CW receiver (04A5:8006) reports no charging flag and hands back a cached voltage
// that changes only every few minutes. Halo infers charging from that voltage: a rise of 50 mV or
// more over the trough counts after it has held 120 s (or a later, still higher value confirms
// it), and it ends at 20 mV or more below the peak. Values are the reporter's own `00 A5 03`
// replies (issuecomment-8133770688), driven through the real Poll with a scripted transport and
// an injected monotonic clock. Literal values on purpose (never the production constants).
public sealed class Device916ZowieCwReceiverTests
{
    private sealed record PollAt(double At, HidReplayStep[] Script);
    private sealed record Seen(IReadOnlyList<DeviceStatus> Rows, string[] Diagnostics)
    {
        public bool? Charging => Rows.Count == 0 ? null : Assert.Single(Rows).Charging;
        public string Line(string key) => Assert.Single(Diagnostics, d => d.StartsWith("[" + key + "]", StringComparison.Ordinal));
    }

    private static PollAt Cw(double at, int mv, byte level, string path = "a", bool cable = false)
    {
        var d = VendorMouseQueryWire.Cw(path, cable); var s = new List<HidReplayStep> { Enum(0x04a5, d) }; CwRead(s, d, CwReply(mv, level)); return new(at, s.ToArray());
    }
    private static PollAt Unplugged(double at) => new(at, [Enum(0x04a5)]);
    private static PollAt EnumerationFails(double at) => new(at, [Enum(0x04a5) with { Failure = new IOException("enumeration failed") }]);
    private static PollAt Dw(double at, int mv)
    {
        var c = VendorMouseQueryWire.Dw(); var r = VendorMouseQueryWire.Dw("r", true); var s = new List<HidReplayStep> { Enum(0x04a5, c, r) }; DwRead(s, c, r, DwReply(mv)); return new(at, s.ToArray());
    }

    private static async Task<List<Seen>> Run(params PollAt[] polls)
    {
        var t = new VendorMouseQueryTransport(polls.SelectMany(p => p.Script));
        foreach (var d in polls.SelectMany(p => p.Script).SelectMany(s => s.Devices))
        {
            if (d.ProductId is 0x8005 or 0x8006) t.Caps.Set(d, output: 65);
            else if (d.UsagePage == 0xff03) t.Caps.Set(d, output: 16);
            else t.Caps.Set(d, input: 16);
        }
        double now = 0; var provider = new ZowieProvider(t, t.Clock, t.Caps, () => now); var seen = new List<Seen>();
        foreach (var poll in polls) { now = poll.At; seen.Add(new(await provider.PollAsync(), provider.Diagnostics.ToArray())); }
        t.Complete(); return seen;
    }

    // Placed on the stand, then the reporter's first-seen values (00:30:47 = 0 s, UTC+8):
    // 3935 x5 (off, then on the stand ~5 min), 00:38:52 3994, 00:39:54 4026 (62 s later, higher: confirms).
    [Fact]
    public async Task ReporterLongTestShowsChargingAtTheHigherConfirmationAndKeepsItWhileTheVoltageClimbs()
    {
        var seen = await Run(Cw(0, 3935, 60), Cw(60, 3935, 60), Cw(180, 3935, 60), Cw(300, 3935, 60), Cw(459, 3935, 60),
            Cw(485, 3994, 75), Cw(545, 3994, 75), Cw(547, 4026, 80),
            Cw(856, 4122, 95), Cw(1227, 4149, 95), Cw(1535, 4184, 100), Cw(1721, 4191, 100), Cw(2214, 4194, 100));
        Assert.Equal(new bool?[] { false, false, false, false, false, false, false, true, true, true, true, true, true }, seen.Select(s => s.Charging));
        // The level on the stand is inflated by the charging voltage; the mapping is unchanged.
        Assert.Equal(new int?[] { 60, 60, 60, 60, 60, 75, 75, 80, 95, 95, 100, 100, 100 }, seen.Select(s => Assert.Single(s.Rows).Level));
        Assert.All(seen, s => { var r = Assert.Single(s.Rows); Assert.Equal("zowie:8006", r.Key); Assert.True(r.ChargingKnown); Assert.True(r.Online); });
        Assert.Equal("[zowie:8006] 60% charging=False mv=3935 trough=3935 peak=- no rise of 50 mV yet", seen[0].Line("zowie:8006"));
        Assert.Equal("[zowie:8006] 75% charging=False mv=3994 trough=3935 peak=- rise=3994 held 0 s of 120", seen[5].Line("zowie:8006"));
        Assert.Equal("[zowie:8006] 75% charging=False mv=3994 trough=3935 peak=- rise=3994 held 60 s of 120", seen[6].Line("zowie:8006"));
        Assert.Equal("[zowie:8006] 80% charging=True mv=4026 trough=3935 peak=4026 charging until a value <= 4006", seen[7].Line("zowie:8006"));
        Assert.Equal("[zowie:8006] 100% charging=True mv=4194 trough=3935 peak=4194 charging until a value <= 4174", seen[12].Line("zowie:8006"));
    }

    [Fact]
    public async Task ARiseThatOnlyHoldsShowsChargingAtOneHundredTwentySecondsNotBefore()
    {
        var seen = await Run(Cw(0, 3935, 60), Cw(485, 3994, 75), Cw(545, 3994, 75), Cw(604, 3994, 75), Cw(605, 3994, 75), Cw(700, 3994, 75));
        Assert.Equal(new bool?[] { false, false, false, false, true, true }, seen.Select(s => s.Charging));
        Assert.Equal("[zowie:8006] 75% charging=False mv=3994 trough=3935 peak=- rise=3994 held 119 s of 120", seen[3].Line("zowie:8006"));
    }

    // Off the stand the reporter saw 70 -> 75 -> 70 % within ~80 s.
    [Fact]
    public async Task AFiftyFiveMillivoltBumpThatRevertsWithinEightySecondsNeverShowsCharging()
    {
        var seen = await Run(Cw(0, 3935, 60), Cw(60, 3935, 60), Cw(120, 3990, 70), Cw(170, 3990, 70), Cw(200, 3935, 60), Cw(260, 3935, 60), Cw(400, 3935, 60));
        Assert.All(seen, s => Assert.False(s.Charging));
        Assert.Equal("[zowie:8006] 60% charging=False mv=3935 trough=3935 peak=- no rise of 50 mV yet", seen[4].Line("zowie:8006"));
    }

    [Fact]
    public async Task ASecondRiseAfterARevertedBumpWaitsItsOwnFullHold()
    {
        var seen = await Run(Cw(0, 3935, 60), Cw(120, 3990, 70), Cw(200, 3935, 60), Cw(420, 3990, 70), Cw(539, 3990, 70), Cw(540, 3990, 70));
        Assert.Equal(new bool?[] { false, false, false, false, false, true }, seen.Select(s => s.Charging));
    }

    [Fact]
    public async Task LeavingTheStandEndsChargingAtTheFirstValueTwentyMillivoltsBelowThePeak()
    {
        var seen = await Run(Cw(0, 3935, 60), Cw(60, 3994, 75), Cw(120, 4026, 80), Cw(600, 4194, 100), Cw(700, 4175, 100), Cw(800, 4170, 100), Cw(900, 4170, 100));
        Assert.Equal(new bool?[] { false, false, true, true, true, false, false }, seen.Select(s => s.Charging));
        Assert.Equal("[zowie:8006] 100% charging=False mv=4170 trough=4170 peak=- no rise of 50 mV yet", seen[5].Line("zowie:8006"));
    }

    [Fact]
    public async Task FirstSampleIsNeverChargingEvenNearFull()
    {
        var seen = await Run(Cw(0, 4191, 100), Cw(60, 4194, 100));
        Assert.Equal(new bool?[] { false, false }, seen.Select(s => s.Charging));
    }

    [Fact]
    public async Task UnpluggedReceiverStartsTheTrendOver()
    {
        var seen = await Run(Cw(0, 3935, 60), Cw(60, 3994, 75), Cw(120, 4026, 80), Unplugged(180), Cw(240, 4030, 80));
        Assert.Equal(new bool?[] { false, false, true, null, false }, seen.Select(s => s.Charging));
        Assert.Equal("[zowie:8006] 80% charging=False mv=4030 trough=4030 peak=- no rise of 50 mV yet", seen[4].Line("zowie:8006"));
    }

    [Fact]
    public async Task AFailedEnumerationKeepsTheTrend()
    {
        var seen = await Run(Cw(0, 3935, 60), Cw(60, 3994, 75), Cw(120, 4026, 80), EnumerationFails(180), Cw(240, 4030, 80));
        Assert.Equal(new bool?[] { false, false, true, null, true }, seen.Select(s => s.Charging));
        Assert.Contains("enumerate: enumeration failed", seen[3].Diagnostics);
    }

    [Fact]
    public async Task ANewReceiverPathStartsTheTrendOver()
    {
        var seen = await Run(Cw(0, 3935, 60), Cw(60, 3994, 75), Cw(120, 4026, 80), Cw(180, 4030, 80, "b"), Cw(240, 4030, 80, "b"));
        Assert.Equal(new bool?[] { false, false, true, false, false }, seen.Select(s => s.Charging));
    }

    [Fact]
    public async Task ZeroMillivoltsIsNotLinkedAndStartsTheTrendOver()
    {
        var seen = await Run(Cw(0, 3935, 60), Cw(60, 3994, 75), Cw(120, 4026, 80), Cw(180, 0, 100), Cw(240, 4030, 80));
        Assert.Equal(new bool?[] { false, false, true, null, false }, seen.Select(s => s.Charging));
        Assert.Contains("  CW 0 mV: mouse not linked, charging trend reset", seen[3].Diagnostics);
    }

    [Fact]
    public async Task CableStaysChargingWithNoTrend()
    {
        var seen = await Run(Cw(0, 3935, 60, cable: true), Cw(60, 4194, 100, cable: true), Cw(120, 4100, 90, cable: true));
        Assert.All(seen, s => { var r = Assert.Single(s.Rows); Assert.Equal("zowie:8005", r.Key); Assert.True(r.Charging); Assert.Equal("USB cable", r.Via); });
        Assert.Equal("[zowie:8005] 60% charging=True mv=3935", seen[0].Line("zowie:8005"));
    }

    // The DW/U2 rule is unchanged: a 50 mV rise is charging at once, with no hold.
    [Fact]
    public async Task DwReceiverStillChargesAtOnceOnAFiftyMillivoltRise()
    {
        var seen = await Run(Dw(0, 3900), Dw(0, 3950), Dw(0, 3940), Dw(0, 3930));
        Assert.Equal(new bool?[] { false, true, true, false }, seen.Select(s => s.Charging));
        Assert.Equal("[zowie:800a] 52% charging=False mv=3900", seen[0].Line("zowie:800a"));
    }

    [Fact]
    public async Task CancelledReadRestoresTheReceiverTrend()
    {
        var d = VendorMouseQueryWire.Cw(); var s = new List<HidReplayStep>(); CwRead(s, d, CwReply(3935, 60)); CwRead(s, d, CwReply(3994, 75));
        var t = new VendorMouseQueryTransport(s); t.Caps.Set(d, output: 65); double now = 0; var p = new ZowieProvider(t, t.Clock, t.Caps, () => now);
        Assert.Equal((60, false, 3935), await p.ReadCwAsync(d));
        now = 485; using var token = new CancellationTokenSource(); t.AfterClose = token.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => p.ReadCwAsync(d, token.Token));
        var cw = Assert.IsType<ZowieCwTrend>(p.SnapshotState().CwTrend);
        Assert.Equal((false, 3935, 3935, (double?)null, 3935), (cw.Charging, cw.Peak, cw.Trough, cw.RiseSince, cw.RiseTop));
        t.Complete();
    }
}
