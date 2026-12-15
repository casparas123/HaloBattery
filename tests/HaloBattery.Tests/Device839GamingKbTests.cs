using HaloBattery.Core.Abstractions;
using HaloBattery.Core.Providers;
using HaloBattery.Core.Providers.Vendors;
using HaloBattery.Core.Transport;
using static HaloBattery.Tests.BhFixtures;

namespace HaloBattery.Tests;

// #839: G-Lab Keyz Elite 300 WG on SinoWealth's "Gaming KB" receiver 258A:0150. Layout from the
// reporter's Diagnostics (interface 1 lists FF00:0001 twice, FF01:0001, FF02:0001 and FF02:0002; the
// product string has a trailing space). The reply is the M HUB 13 4A frame (MchoseKbFb40Tests' 47 %).
public sealed class Device839GamingKbTests
{
    private const string Product = "Gaming KB ";

    private static byte[] Reply(int level = 0x2f, int flags = 0x01)
    {
        var r = Pad(Bytes(0x13, 0x4a, 0x01, 0x00, 0x02, level, flags), 20);
        int sum = 0; for (int i = 0; i < 19; i++) sum += r[i]; r[19] = (byte)sum;
        return r;
    }

    // the link message owners' Battery Hub scans caught on this receiver: no level
    private static byte[] LinkPush() { var r = Pad(Bytes(0x13, 0x0a, 0x01, 0x00, 0x04, 0x02, 0x01), 20); r[19] = 0x25; return r; }

    private static HidDeviceInfo[] Layout(string by = "by", string product = Product, ushort pid = 0x0150) =>
    [
        Info(0x258a, pid, "kbd", 0x0001, 0x0006, 0, product),
        Info(0x258a, pid, "ff00a", 0xff00, 0x0001, 1, product),
        Info(0x258a, pid, "nkro", 0x0001, 0x000e, 1, product),
        Info(0x258a, pid, "ff00b", 0xff00, 0x0001, 1, product),
        Info(0x258a, pid, "ff01", 0xff01, 0x0001, 1, product),
        Info(0x258a, pid, "mouse", 0x0001, 0x0002, 1, product),
        Info(0x258a, pid, by, 0xff02, 0x0002, 1, product),
        Info(0x258a, pid, "sys", 0x0001, 0x0080, 1, product),
        Info(0x258a, pid, "consumer", 0x000c, 0x0001, 1, product),
        Info(0x258a, pid, "kbd1", 0x0001, 0x0006, 1, product),
        Info(0x258a, pid, "ff02a", 0xff02, 0x0001, 1, product),
    ];

    private static (BhFakeClock Clock, BhPathTransport Hid, BhScriptHid By, MchoseKbGamingKbProvider Provider) Setup(int output = 20, params byte[][][] replies)
    {
        var clock = new BhFakeClock(); var by = new BhScriptHid(clock, replies);
        var hid = new BhPathTransport(Layout(), new Dictionary<string, IHidDevice> { ["by"] = by });
        return (clock, hid, by, new MchoseKbGamingKbProvider(hid, clock, new BhBatch456Caps(new(output, output, 0))));
    }

    [Fact]
    public async Task TheReportersLayoutIsAskedOnlyOnTheTwentyByteCollectionAndReadsTheLevel()
    {
        var (_, hid, by, provider) = Setup(20, [Reply(0x4b, 0x00)]);
        var s = Assert.Single(await provider.PollAsync());
        Assert.Equal(("mchose_kb:258a0150", "Wireless keyboard (258A:0150 receiver)", 75, false, true, "keyboard"), (s.Key, s.Name, s.Level, s.Charging, s.ChargingKnown, s.Kind));
        Assert.True(s.Online); Assert.Equal("2.4 GHz receiver", s.Via); Assert.Equal("mchose_kb", s.Source);
        var expected = new byte[20]; expected[0] = 0x13; expected[1] = 0x4a; expected[2] = 0x01; expected[19] = 0x5e;
        Assert.Equal([expected], by.Sent);
        Assert.Equal(["by"], hid.Opened);
        Assert.Equal([(ushort)0x258a], hid.Enumerated);
        Assert.Contains("  reply: 13 4a 01 00 02 4b 00 00", provider.Diagnostics);
        Assert.Contains("  -> mchose_kb:258a0150: 75% flags=0x00", provider.Diagnostics);
    }

    [Fact]
    public async Task ChargingComesFromTheHighNibble()
    {
        var (_, _, _, provider) = Setup(20, [Reply(0x40, 0x10)]);
        var s = Assert.Single(await provider.PollAsync());
        Assert.Equal((64, true, true), (s.Level, s.Charging, s.ChargingKnown));
        (_, _, _, provider) = Setup(20, [Reply(0x40, 0x21)]);
        s = Assert.Single(await provider.PollAsync());
        Assert.Equal((64, false, false), (s.Level, s.Charging, s.ChargingKnown));
    }

    [Fact]
    public async Task TheLinkPushAloneIsNoReadingAndIsTraced()
    {
        var (_, _, by, provider) = Setup(20, [LinkPush()], [LinkPush()], [LinkPush()]);
        Assert.Empty(await provider.PollAsync());
        Assert.Equal(3, by.Sent.Count);
        Assert.Contains("  reply: 13 0a 01 00 04 02 01 00", provider.Diagnostics);
        Assert.Contains("  no 13 4A battery reply to 3 requests", provider.Diagnostics);
    }

    [Theory]
    [InlineData(17)]
    [InlineData(64)]
    [InlineData(0)]
    public async Task AnyOtherOutputLengthGetsNothing(int output)
    {
        var (_, hid, _, provider) = Setup(output, [Reply()]);
        Assert.Empty(await provider.PollAsync());
        Assert.Empty(hid.Opened);
        Assert.Contains(provider.Diagnostics, l => l.Contains("is not the 20-byte report; nothing sent", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("SINOWEALTH Wired Keyboard")]
    [InlineData("")]
    public async Task AnotherProductStringOnTheIdGetsNothing(string product)
    {
        var clock = new BhFakeClock();
        var hid = new BhPathTransport(Layout(product: product), new Dictionary<string, IHidDevice> { ["by"] = new BhScriptHid(clock, [Reply()]) });
        Assert.Empty(await new MchoseKbGamingKbProvider(hid, clock, new BhBatch456Caps(new(20, 20, 0))).PollAsync());
        Assert.Empty(hid.Opened);
    }

    [Fact]
    public async Task OnlyTheFf02Usage2CollectionIsAskedEvenWhenFf02Usage1IsListedFirst()
    {
        var clock = new BhFakeClock(); var by = new BhScriptHid(clock, [Reply()]);
        var layout = Layout().OrderBy(d => d.Usage == 0x0002 && d.UsagePage == 0xff02 ? 1 : 0).ToArray();
        var hid = new BhPathTransport(layout, new Dictionary<string, IHidDevice> { ["by"] = by, ["ff02a"] = new BhScriptHid(clock, [Reply(0x10)]) });
        var s = Assert.Single(await new MchoseKbGamingKbProvider(hid, clock, new BhBatch456Caps(new(20, 20, 0))).PollAsync());
        Assert.Equal(47, s.Level);
        Assert.Equal(["by"], hid.Opened);
    }

    [Fact]
    public async Task AnotherSinoWealthProductIdIsNeverOpened()
    {
        var clock = new BhFakeClock();
        var hid = new BhPathTransport(Layout(pid: 0x0151), new Dictionary<string, IHidDevice> { ["by"] = new BhScriptHid(clock, [Reply()]) });
        Assert.Empty(await new MchoseKbGamingKbProvider(hid, clock, new BhBatch456Caps(new(20, 20, 0))).PollAsync());
        Assert.Empty(hid.Opened);
    }

    [Fact]
    public async Task ASilentReceiverKeepsItsLevelGreyedAtTheSamePathThenLetsGo()
    {
        var (clock, hid, _, provider) = Setup(20, [Reply(0x33, 0x00)]);
        Assert.True(Assert.Single(await provider.PollAsync()).Online);
        hid.Devices = new Dictionary<string, IHidDevice> { ["by"] = new BhScriptHid(clock) };
        var kept = Assert.Single(await provider.PollAsync());
        Assert.Equal((51, false, true, false), (kept.Level, kept.Online, kept.Asleep, kept.ChargingKnown));
        clock.UnixSeconds += 1801;
        Assert.Empty(await provider.PollAsync());
    }

    [Fact]
    public async Task AReceiverAtAnotherPathDoesNotInheritTheOldLevel()
    {
        var (clock, hid, _, provider) = Setup(20, [Reply(0x33, 0x00)]);
        Assert.Single(await provider.PollAsync());
        var b = new BhScriptHid(clock);
        hid.Infos = Layout(by: "other"); hid.Devices = new Dictionary<string, IHidDevice> { ["other"] = b };
        Assert.Empty(await provider.PollAsync());
        Assert.NotEmpty(b.Sent);
    }

    [Fact]
    public async Task TheMchoseKeyboardReaderItselfLeavesTheGamingKbReceiverAlone()
    {
        var clock = new BhFakeClock();
        var hid = new BhPathTransport(Layout(), new Dictionary<string, IHidDevice> { ["by"] = new BhScriptHid(clock, [Reply()]) });
        Assert.Empty(await new MchoseKbProvider(hid, clock, new BhBatch456Caps(new(20, 20, 0))).PollAsync());
        Assert.DoesNotContain((ushort)0x258a, hid.Enumerated);
    }

    [Fact]
    public void TheRegistryAdmitsTheReader()
    {
        var providers = ProviderRegistry.Create(new() { BluetoothEnabled = false }, new ScriptedHidTransport());
        Assert.Single(providers.OfType<MchoseKbGamingKbProvider>());
    }
}
