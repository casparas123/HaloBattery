using HaloBattery.Core.Providers.Vendors;
using HaloBattery.Core.Transport;
using HaloBattery.Tests.Golden;
using Xunit;
using static HaloBattery.Tests.KeyboardTransactionsWire;

namespace HaloBattery.Tests;

// URX Core M1 on its 2.4 GHz receiver (3151:5045, product "2.4G Wireless Mouse"), read by the
// MonsGeek F7 reader from the receiver's mouse slot. Facts: URX HUB chunk 0s25bu4t8dp9f.js
// (buildReceiverGetStatus = f7 + zeros; parseReceiverStatus: payload byte 2 mouse level, byte 4
// mouse offline == 1). The collection layout is the reporter's Diagnostics.
public sealed class Device802UrxCoreM1Tests
{
    private const string Product = "2.4G Wireless Mouse";

    // Reporter's six collections, each with its own path; only if2 ffff:0002 is the config channel.
    private static HidDeviceInfo[] ReporterLayout() =>
    [
        Info(0x3151, 0x5045, "if0-mouse", 0x0001, 0x0002, 0, Product) with { Manufacturer = "      " },
        Info(0x3151, 0x5045, "if1-consumer", 0x000c, 0x0001, 1, Product) with { Manufacturer = "      " },
        Info(0x3151, 0x5045, "if1-system", 0x0001, 0x0080, 1, Product) with { Manufacturer = "      " },
        Info(0x3151, 0x5045, "if1-keyboard", 0x0001, 0x0006, 1, Product) with { Manufacturer = "      " },
        Info(0x3151, 0x5045, "if1-vendor", 0xffff, 0x0001, 1, Product) with { Manufacturer = "      " },
        Info(0x3151, 0x5045, "if2-config", 0xffff, 0x0002, 2, Product) with { Manufacturer = "      " },
    ];

    // Literal request: report id 0, F7, zero padding to 65 bytes, no checksum byte.
    private static byte[] Request() { var r = new byte[65]; r[1] = 0xf7; return r; }

    // hidapi buffer of the receiver status: [0] report id, [1] data ready, [2] keyboard level,
    // [3] mouse level, [4] keyboard offline, [5] mouse offline, [6] ready to send, [7] connected
    // devices, [8] USB mode. A mouse-only receiver: keyboard slot empty and offline.
    private static byte[] Reply(byte mouse, byte mouseOffline = 0, byte keyboard = 0, byte keyboardOffline = 1, byte connected = 2) =>
        Packet(65, 0, 0, keyboard, mouse, keyboardOffline, mouseOffline, 1, connected, 0);

    private static void Ask(List<HidReplayStep> s, HidDeviceInfo d, byte[] reply) { s.Add(Open(d)); s.Add(new(HidReplayOperation.SendFeatureReport) { DeviceId = "a", Request = Request(), Result = 65 }); s.Add(Feature(reply)); s.Add(Close()); }

    [Fact]
    public async Task ReporterLayoutAsksOnlyTheConfigCollectionOnceAndReadsTheMouseSlot()
    {
        var layout = ReporterLayout(); var s = new List<HidReplayStep> { Enum(0x3151, layout) }; Ask(s, layout[5], Reply(73));
        var t = new KeyboardTransactionsTransport(s); var p = new MonsgeekProvider(t, t.Clock);
        var row = Assert.Single(await p.PollAsync());
        Assert.Equal("monsgeek:5045", row.Key); Assert.Equal("2.4G Wireless Mouse", row.Name); Assert.Equal(73, row.Level);
        Assert.True(row.Online); Assert.False(row.Asleep); Assert.Equal("mouse", row.Kind); Assert.Equal("monsgeek", row.Source);
        Assert.False(row.Charging); Assert.False(row.ChargingKnown);
        Assert.Contains(p.Diagnostics, d => d.Contains("answer (attempt 1): 000000490100010200000000", StringComparison.Ordinal));
        Assert.Equal(new double[] { 20 }, t.Clock.Delays); t.Complete();
    }

    [Fact]
    public void RequestIsThePlainF7StatusWithoutChecksum()
    {
        var expected = new byte[65]; expected[1] = 0xf7;
        Assert.Equal(expected, MonsgeekProvider.MakeRequest(0x5045)); Assert.Equal(0, MonsgeekProvider.MakeRequest(0x5045)[8]);
        Assert.Equal(("2.4G Wireless Mouse", "mouse"), MonsgeekProvider.Dongles[0x5045]);
    }

    [Theory]
    [InlineData(new byte[] { 0, 0, 0, 73, 1, 0, 1, 2, 0 }, 73, false)]
    [InlineData(new byte[] { 0, 1, 0, 100, 1, 0, 1, 2, 0 }, 100, false)]
    [InlineData(new byte[] { 0, 0, 0, 1, 1, 0 }, 1, false)]
    [InlineData(new byte[] { 0, 0, 0, 73, 1, 1, 1, 2, 0 }, null, true)]
    [InlineData(new byte[] { 0, 0, 0, 0, 1, 1, 0, 0, 0 }, null, true)]
    public void MouseSlotDecodesLevelAndOffline(byte[] reply, int? level, bool offline) =>
        Assert.Equal<(int?, bool)?>((level, offline), MonsgeekProvider.ParseMouseStatus(reply));

    [Theory]
    [InlineData(new byte[] { 0, 0, 0, 0, 1, 0, 1, 2, 0 })]         // online with level 0
    [InlineData(new byte[] { 0, 0, 0, 101, 1, 0, 1, 2, 0 })]       // above 100
    [InlineData(new byte[] { 0, 0, 0, 0xe4, 1, 0, 1, 2, 0 })]      // bit 7 set: no charging flag in URX HUB
    [InlineData(new byte[] { 0, 0, 0, 73, 1, 2, 1, 2, 0 })]        // unknown link value
    [InlineData(new byte[] { 0, 0, 0, 0, 0, 0, 0, 0, 0 })]         // empty status
    [InlineData(new byte[] { 0, 0, 0, 73, 1 })]                    // too short for the link byte
    public void NonStatusRepliesAreRejected(byte[] reply) => Assert.Null(MonsgeekProvider.ParseMouseStatus(reply));

    [Fact]
    public void KeyboardParserRejectsAMouseOnlyReplySoTheMouseNeedsItsOwnPath() =>
        Assert.Null(MonsgeekProvider.ParseStatus(Reply(73)));

    [Fact]
    public async Task FullLevelStaysNotCharging()
    {
        var layout = ReporterLayout(); var s = new List<HidReplayStep> { Enum(0x3151, layout) }; Ask(s, layout[5], Reply(100));
        var t = new KeyboardTransactionsTransport(s); var row = Assert.Single(await new MonsgeekProvider(t, t.Clock).PollAsync());
        Assert.Equal(100, row.Level); Assert.False(row.Charging); Assert.False(row.ChargingKnown); Assert.False(row.Full); t.Complete();
    }

    [Fact]
    public async Task OfflineAnswerKeepsTheLastLevelAsleepBelowFiveMinutesThenNothing()
    {
        var layout = ReporterLayout(); var s = new List<HidReplayStep> { Enum(0x3151, layout) }; Ask(s, layout[5], Reply(64));
        s.Add(Enum(0x3151, layout)); Ask(s, layout[5], Reply(64, mouseOffline: 1));
        s.Add(Enum(0x3151, layout)); Ask(s, layout[5], Reply(0, mouseOffline: 1));
        var t = new KeyboardTransactionsTransport(s); var p = new MonsgeekProvider(t, t.Clock);
        Assert.Equal(64, Assert.Single(await p.PollAsync()).Level);
        t.Clock.Milliseconds = 299000;
        var grey = Assert.Single(await p.PollAsync());
        Assert.Equal("monsgeek:5045", grey.Key); Assert.Equal(64, grey.Level); Assert.False(grey.Online); Assert.True(grey.Asleep); Assert.Equal("mouse", grey.Kind); Assert.False(grey.Charging);
        Assert.Contains(p.Diagnostics, d => d.Contains("mouse offline", StringComparison.Ordinal));
        t.Clock.Milliseconds = 300010; Assert.Empty(await p.PollAsync()); t.Complete();
    }

    [Fact]
    public async Task OfflineAnswerWithoutAnEarlierReadingShowsNothingAndIsNotAskedAgain()
    {
        var a = Info(0x3151, 0x5045, "first", product: Product); var b = Info(0x3151, 0x5045, "second", product: Product);
        var s = new List<HidReplayStep> { Enum(0x3151, a, b) }; Ask(s, a, Reply(80, mouseOffline: 1));
        var t = new KeyboardTransactionsTransport(s); Assert.Empty(await new MonsgeekProvider(t, t.Clock).PollAsync()); t.Complete();
    }

    [Fact]
    public async Task DongleRemovedKeepsTheLastLevelGreyButNotAsleep()
    {
        var layout = ReporterLayout(); var s = new List<HidReplayStep> { Enum(0x3151, layout) }; Ask(s, layout[5], Reply(41)); s.Add(Enum(0x3151));
        var t = new KeyboardTransactionsTransport(s); var p = new MonsgeekProvider(t, t.Clock); await p.PollAsync();
        var grey = Assert.Single(await p.PollAsync()); Assert.Equal(41, grey.Level); Assert.False(grey.Online); Assert.False(grey.Asleep); Assert.Equal("mouse", grey.Kind); t.Complete();
    }

    [Fact]
    public async Task NonStatusReplyIsAskedAgainUpToThreeTimes()
    {
        var layout = ReporterLayout(); var s = new List<HidReplayStep> { Enum(0x3151, layout), Open(layout[5]) };
        foreach (var reply in new[] { new byte[65], Reply(0), Reply(101) }) { s.Add(new(HidReplayOperation.SendFeatureReport) { DeviceId = "a", Request = Request(), Result = 65 }); s.Add(Feature(reply)); }
        s.Add(Close()); s.Add(Enum(0x3151, layout)); s.Add(Open(layout[5]));
        s.Add(new(HidReplayOperation.SendFeatureReport) { DeviceId = "a", Request = Request(), Result = 65 }); s.Add(Feature(new byte[65]));
        s.Add(new(HidReplayOperation.SendFeatureReport) { DeviceId = "a", Request = Request(), Result = 65 }); s.Add(Feature(Reply(58))); s.Add(Close());
        var t = new KeyboardTransactionsTransport(s); var p = new MonsgeekProvider(t, t.Clock);
        Assert.Empty(await p.PollAsync()); Assert.Contains(p.Diagnostics, d => d.Contains("no 0xF7 answer", StringComparison.Ordinal));
        Assert.Equal(58, Assert.Single(await p.PollAsync()).Level); t.Complete();
    }

    [Fact]
    public async Task KeyboardReceiverKeepsTheKeyboardSlotNextToTheMouseReceiver()
    {
        var kb = Info(0x3151, 0x5026, "kb"); var mouse = Info(0x3151, 0x5045, "ms", product: Product);
        var s = new List<HidReplayStep> { Enum(0x3151, kb, mouse) };
        F7Query(s, kb, MonsReply(54, kind: 3, mouse: 88));
        Ask(s, mouse, Reply(37, keyboard: 91, keyboardOffline: 0, connected: 3));
        var t = new KeyboardTransactionsTransport(s); var rows = await new MonsgeekProvider(t, t.Clock).PollAsync();
        Assert.Equal(2, rows.Count);
        Assert.Equal(("monsgeek:5026", 54, "keyboard"), (rows[0].Key, rows[0].Level, rows[0].Kind));
        Assert.Equal(("monsgeek:5045", 37, "mouse"), (rows[1].Key, rows[1].Level, rows[1].Kind)); t.Complete();
    }

    [Fact]
    public async Task OtherRongyuanIdsAndOtherCollectionsAreNeverOpened()
    {
        var t = new KeyboardTransactionsTransport([Enum(0x3151,
            Info(0x3151, 0x5043, "wired-core-m1", product: "URX Core M1"),
            Info(0x3151, 0x503c, "bt-core-m1", 0xff55, 0x0202, -1),
            Info(0x3151, 0x5031, "other-mouse-dongle"), Info(0x3151, 0x402d, "aj159"), Info(0x3151, 0x4011, "royuan"), Info(0x3151, 0x5046, "neighbour-pid"),
            Info(0x3151, 0x5045, "vendor-if1", 0xffff, 0x0001, 1, Product), Info(0x3151, 0x5045, "mouse-if0", 0x0001, 0x0002, 0, Product),
            Info(0x36b0, 0x5045, "foreign-vendor", product: Product))]);
        Assert.Empty(await new MonsgeekProvider(t, t.Clock).PollAsync()); t.Complete();
        Assert.Equal(new ushort[] { 0x5006, 0x5026, 0x5045 }, MonsgeekProvider.Dongles.Keys.Order().ToArray());
    }
}
