using HaloBattery.Core.Providers.Generic;
using HaloBattery.Core.Providers.Vendors;
using HaloBattery.Core.Transport;
using static HaloBattery.Tests.BhFixtures;

namespace HaloBattery.Tests;

// #975: SCYROX V12M Ultra on its 2.4 GHz receiver 395a:000a. The reporter's Diagnostics (Halo
// 2.1.1) list the receiver below; the existing reader only asked 395a:0006. The card read
// 08 2E 00 .. 00 36 and its replies come from SCYROX's S-Center web driver and an owner's capture
// (ferloom/Wireless-Device-Battery-Monitor#1045). Values here are literals on purpose.
public sealed class Device975ScyroxV12MUltraTests
{
    private const string Product = "V12M Ultra RECEIVER";

    // One open receiver handle: input already waiting (Pending) is read first, before or after
    // the request, then the replies the request produced. Disposing ends the exchange, so the
    // next poll's open starts a fresh one.
    private sealed class Rx(BhFakeClock clock) : IHidDevice
    {
        private bool written;
        public Queue<byte[]> Pending { get; } = new();
        public Queue<byte[]> Replies { get; } = new();
        public List<byte[]> Sent { get; } = [];
        public int Write(ReadOnlySpan<byte> report) { written = true; Sent.Add(report.ToArray()); return report.Length; }
        public int SendFeatureReport(ReadOnlySpan<byte> report) { Sent.Add(report.ToArray()); return report.Length; }
        public byte[] GetFeatureReport(byte reportId, int length) => throw new InvalidOperationException("no feature reads");
        public byte[] Read(int length, int timeoutMilliseconds)
        {
            if (Pending.Count != 0) return Pending.Dequeue();
            if (written && Replies.Count != 0) return Replies.Dequeue();
            clock.UnixSeconds += timeoutMilliseconds / 1000.0;     // a real read blocks for its timeout
            return [];
        }
        public void SetNonBlocking(bool nonBlocking) { }
        public byte[]? GetReportDescriptor(int maximumLength = 4096) => null;
        public HidReportLengths? GetReportLengths() => null;
        public void Dispose() => written = false;
    }

    private sealed class Usb(params HidDeviceInfo[] infos) : IHidTransport
    {
        public IReadOnlyList<HidDeviceInfo> Infos { get; set; } = infos;
        public Dictionary<string, Rx> Devices { get; } = new(StringComparer.Ordinal);
        public List<string> Opened { get; } = [];
        public IReadOnlyList<HidDeviceInfo> Enumerate(ushort vendorId = 0, ushort productId = 0) => Infos.Where(d => d.VendorId == vendorId).ToArray();
        public IHidDevice OpenPath(byte[] path)
        {
            string name = System.Text.Encoding.ASCII.GetString(path);
            Opened.Add(name);
            return Devices.TryGetValue(name, out var device) ? device : throw new IOException("not a test device: " + name);
        }
    }

    private sealed class LengthCaps(HidReportLengths lengths) : IGenericHidReportCaps
    {
        public HidReportLengths? Get(byte[] path) => lengths;
    }

    private static HidDeviceInfo Ultra(string path, ushort page, ushort usage, int iface) => Info(0x395a, 0x000a, path, page, usage, iface, Product);

    // The reporter's six 395a:000a collections, in the order Diagnostics listed them.
    private static HidDeviceInfo[] ReporterLayout() =>
    [
        Ultra("if1-000c-0001", 0x000c, 0x0001, 1), Ultra("if1-0001-0080", 0x0001, 0x0080, 1), Ultra("if1-0001-0006", 0x0001, 0x0006, 1),
        Ultra("if2-ff00-0002", 0xff00, 0x0002, 2), Ultra("if2-000c-0001", 0x000c, 0x0001, 2), Ultra("if2-0001-0080", 0x0001, 0x0080, 2),
    ];

    // A 64-byte frame starting with the given bytes and a correct checksum at [63].
    private static byte[] F(params int[] head)
    {
        var frame = Pad(Bytes(head), 64);
        int sum = 0;
        for (int i = 0; i < 63; i++) sum += frame[i];
        frame[63] = (byte)(sum & 0xff);
        return frame;
    }

    private static byte[] CardRequest() { var r = new byte[64]; (r[0], r[1], r[63]) = (0x08, 0x2e, 0x36); return r; }

    private static (Usb Usb, Rx Rx, BhFakeClock Clock) Reporter(params byte[][] replies)
    {
        var clock = new BhFakeClock(); var rx = new Rx(clock);
        foreach (var reply in replies) rx.Replies.Enqueue(reply);
        var usb = new Usb(ReporterLayout()); usb.Devices["if2-ff00-0002"] = rx;
        return (usb, rx, clock);
    }

    [Fact]
    public void CardRequestAndOwnerFramesMatchTheCapturedBytes()
    {
        Assert.Equal(CardRequest(), ScyroxProvider.MakeCardRequest());
        var asleep = new byte[64]; (asleep[0], asleep[1], asleep[3], asleep[63]) = (0x08, 0x2a, 0x01, 0x33);   // owner's asleep frame
        Assert.True(ScyroxProvider.IsValidFrame(asleep));
        Assert.Equal(ScyroxProvider.UltraFrameKind.LinkLost, ScyroxProvider.ParseUltra(asleep).Kind);
        Assert.Equal(new ScyroxProvider.UltraFrame(ScyroxProvider.UltraFrameKind.Reading, 100, false), ScyroxProvider.ParseUltra(F(0x08, 0x2e, 0, 0, 0x64, 0, 1)));
        Assert.Equal(new ScyroxProvider.UltraFrame(ScyroxProvider.UltraFrameKind.Level, 40), ScyroxProvider.ParseUltra(F(0x08, 0x0e, 0, 1, 0x28)));
        Assert.Equal(new ScyroxProvider.UltraFrame(ScyroxProvider.UltraFrameKind.Power, Charging: true), ScyroxProvider.ParseUltra(F(0x08, 0x20, 0, 1, 1)));
        Assert.Equal(ScyroxProvider.UltraFrameKind.Ignored, ScyroxProvider.ParseUltra(F(0x08, 0x2a, 0, 1, 1)).Kind);  // link up: no reading
        Assert.Equal(ScyroxProvider.UltraFrameKind.Ignored, ScyroxProvider.ParseUltra(F(0x08, 0x2e, 0, 0, 0x64, 0, 1)[..63]).Kind);
    }

    [Fact]
    public async Task ReporterLayoutOpensOnlyTheVendorCollectionAndWritesOnlyTheCardRead()
    {
        var (usb, rx, clock) = Reporter(F(0x08, 0x2e, 0, 0, 0x64, 0, 1));
        var provider = new ScyroxProvider(usb, clock);
        var s = Assert.Single(await provider.PollAsync());
        Assert.Equal(["if2-ff00-0002"], usb.Opened);
        var sent = Assert.Single(rx.Sent);
        Assert.Equal(64, sent.Length);
        Assert.Equal(CardRequest(), sent);
        Assert.Equal(("scyrox:v12m-ultra", "Scyrox V12M Ultra", "scyrox", "mouse"), (s.Key, s.Name, s.Source, s.Kind));
        Assert.Equal((100, false, true, true, false), (s.Level, s.Charging, s.ChargingKnown, s.Online, s.Asleep));
        Assert.Contains("[Scyrox] pid=000a iface=2 product=V12M Ultra RECEIVER", provider.Diagnostics);
        Assert.Contains(provider.Diagnostics, line => line.StartsWith("  reply: 08 2e 00 00 64 00 01", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(0xff00, 0x0001)]
    [InlineData(0x000c, 0x0001)]
    [InlineData(0xff00, 0x0000)]
    [InlineData(0xff01, 0x0002)]
    public async Task ANearMissCollectionListedFirstIsNeverOpened(int page, int usage)
    {
        var (usb, rx, clock) = Reporter(F(0x08, 0x2e, 0, 0, 0x50, 0, 1));
        usb.Infos = [Ultra("near-miss", (ushort)page, (ushort)usage, 2), .. ReporterLayout()];
        usb.Devices["near-miss"] = new Rx(clock);
        var s = Assert.Single(await new ScyroxProvider(usb, clock).PollAsync());
        Assert.Equal(["if2-ff00-0002"], usb.Opened);
        Assert.Equal([CardRequest()], rx.Sent);
        Assert.Equal(80, s.Level);
    }

    [Theory]
    [InlineData(64, 64, true)]
    [InlineData(65, 65, true)]
    [InlineData(63, 65, false)]
    [InlineData(65, 63, false)]
    public void ReportLengthsShorterThan64AreRefused(int input, int output, bool picked)
    {
        var provider = new ScyroxProvider(new Usb(), caps: new LengthCaps(new(input, output, 0)));
        Assert.Equal(picked, provider.Pick(ReporterLayout(), 0x000a) is not null);
    }

    [Fact]
    public async Task CardWithUsbPowerIsCharging()
    {
        var (usb, _, clock) = Reporter(F(0x08, 0x2e, 0, 0, 0x37, 1, 1));
        var s = Assert.Single(await new ScyroxProvider(usb, clock).PollAsync());
        Assert.Equal((55, true, true, true), (s.Level, s.Charging, s.ChargingKnown, s.Online));
    }

    [Fact]
    public async Task CardWithABadChecksumIsIgnored()
    {
        var bad = F(0x08, 0x2e, 0, 0, 0x4d, 1, 1); bad[63] ^= 0x01;
        var (usb, _, clock) = Reporter(bad, F(0x08, 0x2e, 0, 0, 0x32, 0, 1));
        var s = Assert.Single(await new ScyroxProvider(usb, clock).PollAsync());
        Assert.Equal((50, false), (s.Level, s.Charging));

        var (alone, _, clock2) = Reporter(bad);
        var provider = new ScyroxProvider(alone, clock2);
        Assert.Empty(await provider.PollAsync());
        Assert.Contains("  no card reply", provider.Diagnostics);
    }

    [Fact]
    public async Task CardLevelAbove100IsIgnored()
    {
        var (usb, _, clock) = Reporter(F(0x08, 0x2e, 0, 0, 0x65, 0, 1), F(0x08, 0x2e, 0, 0, 0x32, 0, 1));
        var s = Assert.Single(await new ScyroxProvider(usb, clock).PollAsync());
        Assert.Equal(50, s.Level);
    }

    [Fact]
    public async Task BatteryReportAbove100IsIgnored()
    {
        var (usb, _, clock) = Reporter(F(0x08, 0x0e, 0, 1, 0x65));
        var provider = new ScyroxProvider(usb, clock);
        Assert.Empty(await provider.PollAsync());
        Assert.Contains("  no card reply", provider.Diagnostics);
    }

    [Fact]
    public async Task CardWithAnUnknownLinkValueIsNotAReading()
    {
        var (usb, _, clock) = Reporter(F(0x08, 0x2e, 0, 0, 0x5a, 0, 2));
        Assert.Empty(await new ScyroxProvider(usb, clock).PollAsync());
    }

    [Fact]
    public async Task OwnersOlderSequenceLinkUpThenBatteryReportIs40PercentWithChargingUnknown()
    {
        var (usb, _, clock) = Reporter(F(0x08, 0x2a, 0, 1, 1), F(0x08, 0x0e, 0, 1, 0x28));
        var provider = new ScyroxProvider(usb, clock);
        var s = Assert.Single(await provider.PollAsync());
        Assert.Equal((40, false, false, true), (s.Level, s.Charging, s.ChargingKnown, s.Online));
        Assert.Contains("  battery report only, no card reply", provider.Diagnostics);
    }

    [Fact]
    public async Task BatteryReportPlusPowerReportIsAReadingWithChargingAndStopsEarly()
    {
        var (usb, rx, clock) = Reporter(F(0x08, 0x0e, 0, 1, 0x28), F(0x08, 0x20, 0, 1, 1));
        rx.Replies.Enqueue(F(0x08, 0x2e, 0, 0, 0x0a, 0, 1));    // would be read without the early stop
        var s = Assert.Single(await new ScyroxProvider(usb, clock) { DeadlineSeconds = 30 }.PollAsync());
        Assert.Equal((40, true, true), (s.Level, s.Charging, s.ChargingKnown));
        Assert.Single(rx.Replies);
    }

    [Fact]
    public async Task EchoedRequestIsSkippedNotReadAsLinkLost()
    {
        var (usb, _, clock) = Reporter(CardRequest(), F(0x08, 0x2e, 0, 0, 0x3c, 0, 1));
        var s = Assert.Single(await new ScyroxProvider(usb, clock).PollAsync());
        Assert.Equal((60, true), (s.Level, s.Online));
    }

    [Fact]
    public async Task InputPendingBeforeTheRequestIsDrainedNotParsed()
    {
        var (usb, rx, clock) = Reporter(F(0x08, 0x2e, 0, 0, 0x46, 0, 1));
        rx.Pending.Enqueue(F(0x08, 0x2e, 0, 0, 0x14, 0, 1));
        var s = Assert.Single(await new ScyroxProvider(usb, clock).PollAsync());
        Assert.Equal(70, s.Level);
    }

    [Theory]
    [InlineData(0x2a, 0, 1, 0)]       // owner's asleep frame 08 2A 00 01 00 .. 33
    [InlineData(0x2e, 0, 0, 0x50)]    // card: link down ([6] == 0), level byte ignored
    public async Task LinkLostAfterAReadingKeepsTheLastLevelGreyed(int command, int index, int length, int level)
    {
        var (usb, rx, clock) = Reporter(F(0x08, 0x2e, 0, 0, 0x64, 0, 1));
        var provider = new ScyroxProvider(usb, clock) { DeadlineSeconds = 30 };
        Assert.Equal(100, Assert.Single(await provider.PollAsync()).Level);
        rx.Replies.Enqueue(command == 0x2a ? F(0x08, command, index, length, level) : F(0x08, command, index, length, level, 0, 0));
        rx.Replies.Enqueue(F(0x08, 0x2e, 0, 0, 0x0a, 0, 1));    // never reached: link lost stops the read
        double before = clock.UnixSeconds;
        var s = Assert.Single(await provider.PollAsync());
        Assert.Equal(("scyrox:v12m-ultra", 100, false, true, true, false, false), (s.Key, s.Level, s.Online, s.Asleep, s.WakeOnInput, s.Charging, s.ChargingKnown));
        Assert.Contains("  link lost (mouse asleep or off)", provider.Diagnostics);
        Assert.Contains("[Scyrox] pid=000a iface=2 product=V12M Ultra RECEIVER", provider.Diagnostics);
        Assert.True(clock.UnixSeconds - before < 1);
        Assert.Single(rx.Replies);
    }

    [Fact]
    public async Task LinkLostWithNoEarlierReadingShowsNoRow()
    {
        var (usb, _, clock) = Reporter(F(0x08, 0x2a, 0, 1, 0));
        var provider = new ScyroxProvider(usb, clock);
        Assert.Empty(await provider.PollAsync());
        Assert.Contains("  link lost (mouse asleep or off)", provider.Diagnostics);
    }

    [Fact]
    public async Task AsleepHoldEndsAfter1800Seconds()
    {
        var (usb, rx, clock) = Reporter(F(0x08, 0x2e, 0, 0, 0x2d, 0, 1));
        var provider = new ScyroxProvider(usb, clock);
        Assert.Equal(45, Assert.Single(await provider.PollAsync()).Level);
        double read = clock.UnixSeconds;
        clock.UnixSeconds = read + 1799.9;
        rx.Replies.Enqueue(F(0x08, 0x2a, 0, 1, 0));
        var held = Assert.Single(await provider.PollAsync());
        Assert.Equal((45, false, true), (held.Level, held.Online, held.Asleep));
        clock.UnixSeconds = read + 1800.5;
        rx.Replies.Enqueue(F(0x08, 0x2a, 0, 1, 0));
        Assert.Empty(await provider.PollAsync());
        rx.Replies.Enqueue(F(0x08, 0x2a, 0, 1, 0));
        Assert.Empty(await provider.PollAsync());          // the expired hold is gone, not revived
    }

    [Fact]
    public async Task NoAnswerAfterAReadingAlsoKeepsTheLevelGreyed()
    {
        var (usb, _, clock) = Reporter(F(0x08, 0x2e, 0, 0, 0x2d, 0, 1));
        var provider = new ScyroxProvider(usb, clock);
        await provider.PollAsync();
        var s = Assert.Single(await provider.PollAsync());
        Assert.Equal((45, false, true), (s.Level, s.Online, s.Asleep));
        Assert.Contains("  no card reply", provider.Diagnostics);
    }

    [Fact]
    public async Task UnpluggedOrMovedReceiverDropsItsHold()
    {
        var (usb, rx, clock) = Reporter(F(0x08, 0x2e, 0, 0, 0x2d, 0, 1));
        var provider = new ScyroxProvider(usb, clock);
        await provider.PollAsync();
        usb.Infos = [];
        Assert.Empty(await provider.PollAsync());
        usb.Infos = ReporterLayout();
        rx.Replies.Enqueue(F(0x08, 0x2a, 0, 1, 0));
        Assert.Empty(await provider.PollAsync());          // unplugged in between: nothing held

        rx.Replies.Enqueue(F(0x08, 0x2e, 0, 0, 0x2d, 0, 1));
        await provider.PollAsync();
        var other = new Rx(clock); other.Replies.Enqueue(F(0x08, 0x2a, 0, 1, 0));
        usb.Devices["other-port"] = other;
        usb.Infos = [Ultra("other-port", 0xff00, 0x0002, 2)];
        Assert.Empty(await provider.PollAsync());          // another receiver (path) in the same poll
    }

    [Fact]
    public async Task V12MAndV12MUltraReceiversTogetherKeepTheirOwnRowsAndHolds()
    {
        var clock = new BhFakeClock();
        var v12m = new Rx(clock); var ultra = new Rx(clock);
        var usb = new Usb([Info(0x395a, 0x0006, "v12m", 0xff00, 0x0002, 2, "V12M"), .. ReporterLayout()]);
        usb.Devices["v12m"] = v12m; usb.Devices["if2-ff00-0002"] = ultra;
        var provider = new ScyroxProvider(usb, clock);

        v12m.Replies.Enqueue(Profile(55)); ultra.Replies.Enqueue(F(0x08, 0x2e, 0, 0, 0x50, 0, 1));
        var first = await provider.PollAsync();
        Assert.Equal([("scyrox:v12m", 55, true), ("scyrox:v12m-ultra", 80, true)], first.Select(s => (s.Key, s.Level!.Value, s.Online)));
        var profileRead = new byte[64]; (profileRead[0], profileRead[1], profileRead[63]) = (0x08, 0x01, 0x09);
        Assert.Equal([profileRead], v12m.Sent);
        Assert.Equal([CardRequest()], ultra.Sent);

        v12m.Replies.Enqueue(Profile(60)); ultra.Replies.Enqueue(F(0x08, 0x2a, 0, 1, 0));
        var second = await provider.PollAsync();          // Ultra asleep: only its row greys, with its own level
        Assert.Equal([("scyrox:v12m", 60, true), ("scyrox:v12m-ultra", 80, false)], second.Select(s => (s.Key, s.Level!.Value, s.Online)));

        ultra.Replies.Enqueue(F(0x08, 0x2e, 0, 0, 0x46, 1, 1));
        var third = await provider.PollAsync();           // V12M silent: only its row greys, with its own level
        Assert.Equal([("scyrox:v12m", 60, false), ("scyrox:v12m-ultra", 70, true)], third.Select(s => (s.Key, s.Level!.Value, s.Online)));
        Assert.True(third[1].Charging);
        Assert.Equal(3, v12m.Sent.Count);
        Assert.All(v12m.Sent, sent => Assert.Equal(profileRead, sent));
        Assert.All(ultra.Sent, sent => Assert.Equal(CardRequest(), sent));
    }

    private static byte[] Profile(int level)
    {
        var b = new byte[64];
        (b[0], b[1], b[3], b[4], b[5], b[7], b[20]) = (0x08, 0x01, 1, 2, 2, 3, (byte)level);
        return b;
    }

    [Fact]
    public async Task OnlyTheFirstListedV12MUltraReceiverIsAsked()
    {
        var (usb, _, clock) = Reporter(F(0x08, 0x2e, 0, 0, 0x50, 0, 1));
        var second = new Rx(clock); second.Replies.Enqueue(F(0x08, 0x2e, 0, 0, 0x14, 0, 1));
        usb.Devices["second-ff00-0002"] = second;
        usb.Infos = [.. ReporterLayout(), Ultra("second-ff00-0002", 0xff00, 0x0002, 2)];
        var s = Assert.Single(await new ScyroxProvider(usb, clock).PollAsync());
        Assert.Equal(80, s.Level);
        Assert.Equal(["if2-ff00-0002"], usb.Opened);
        Assert.Empty(second.Sent);
    }

    [Fact]
    public async Task MouseOnItsCable0009IsNeverOpened()
    {
        var (usb, _, clock) = Reporter(F(0x08, 0x2e, 0, 0, 0x50, 0, 1));
        var cable = new Rx(clock); cable.Replies.Enqueue(F(0x08, 0x2e, 0, 0, 0x14, 0, 1));
        usb.Devices["cable-ff00-0000"] = cable; usb.Devices["cable-ff00-0002"] = cable;
        usb.Infos = [Info(0x395a, 0x0009, "cable-ff00-0002", 0xff00, 0x0002, 2, "V12M Ultra"),
            Info(0x395a, 0x0009, "cable-ff00-0000", 0xff00, 0x0000, 1, "V12M Ultra"), .. ReporterLayout()];
        var s = Assert.Single(await new ScyroxProvider(usb, clock).PollAsync());
        Assert.Equal((80, "scyrox:v12m-ultra"), (s.Level, s.Key));
        Assert.Equal(["if2-ff00-0002"], usb.Opened);
        Assert.Empty(cable.Sent);

        usb.Infos = usb.Infos.Where(d => d.ProductId == 0x0009).ToArray();
        usb.Opened.Clear();
        Assert.Empty(await new ScyroxProvider(usb, clock).PollAsync());
        Assert.Empty(usb.Opened);
    }
}
