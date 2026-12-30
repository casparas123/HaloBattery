using HaloBattery.Core.Abstractions;
using HaloBattery.Core.Providers;
using HaloBattery.Core.Providers.Vendors.Controllers;
using HaloBattery.Core.Transport;

namespace HaloBattery.Tests;

// #945: BEITONG KP40E (Kunpeng 40 Elite) receiver 20bc:5195, "BTP-KP40E XINPUT DONGLE". The frames
// come from the owner's own hidapi probes of this receiver: the plain 02 15 request answered
// 02 15 4c 00 50 01 00 f0 0f ... (76 %, on battery; an earlier run read 4d = 77 %), later
// 02 15 5d 00 50 01 00 90 06 08 ... (93 %), 02 15 60 00 50 (96 %) and 02 15 5f 00 50 (95 %), with
// 02 21 / 02 25 80 80 80 80 state frames streamed in between. On a wall adapter the 2.4 GHz link
// stays up on 20bc:5195 and it answered 02 15 64 00 51 01 00 90 06 08 ... (100 %, charging), 20 s
// later 02 15 64 00 51 01 01 90 06 08 ..., and unplugged 02 15 5f 00 50 01 00 90 06 08 ... (95 %); while
// charging it also interleaved 02 55 01 00 02 01 ..., 02 18 01 00 02 01 ... and 02 21 00 10 70 ...
// (meaning unknown, skipped like every frame that isn't 02 15). The collection list is Halo's own
// enumeration from test build 1's Diagnostics: the vendor collection is 00ff:0003 (the issue body's
// "ff00:0003" had the page bytes swapped, so test build 1 looked on the wrong page and read nothing).
// With the USB cable in, 20bc:5195 disappears and the pad enumerates as its own wired id 20bc:5194
// ("BTP-KP40E XINPUT WIRED", same layout), which answered 02 15 64 00 51 05 00 90 06 08 ... (100 %,
// byte 4 = 51 = charging, the KP40D's on-charger value); just before, on battery: 02 15 5d 00 50.
public sealed class Device945BeitongKp40eTests
{
    private static byte[] H(string text) => Convert.FromHexString(text.Replace(" ", ""));
    private static byte[] Frame(string head) { var r = new byte[64]; H(head).CopyTo(r, 0); return r; }

    private sealed class Source(ControllerSnapshot snapshot) : IControllerSnapshotSource
    {
        public ControllerSnapshot Snapshot = snapshot;
        public Task<ControllerSnapshot> ReadAsync(CancellationToken token) => Task.FromResult(Snapshot);
    }

    // One XInput slot that XInput calls wired and full, plus Windows.Gaming.Input's 1000/1000
    // placeholder for the same identity: what the owner's PC shows for this pad.
    private static Source OneWiredPad(ushort pid = 0x5195) =>
        new(new([new(0, true, 1, 0)], [new(0x20BC, pid, "Xbox 360 Controller for Windows", false, "Discharging", 1000, 1000)]));

    private static HidDeviceInfo Col(string path, ushort page, ushort usage, int iface, string manufacturer = "BEITONG", string product = "BTP-KP40E XINPUT DONGLE", ushort pid = 0x5195) =>
        new(System.Text.Encoding.ASCII.GetBytes(path), 0x20BC, pid, null, 0, manufacturer, product, page, usage, iface);

    // Halo's enumeration of 20bc:5195 from the owner's test build 1 Diagnostics, in that order.
    private static HidDeviceInfo[] ReporterLayout() =>
    [
        Col("vendor", 0x00FF, 0x0003, 1),
        Col("mouse", 0x0001, 0x0002, 1),
        Col("keyboard", 0x0001, 0x0006, 1),
        Col("gamepad", 0x0001, 0x0005, 0, "Microsoft", "Controller (BTP-KP40E XINPUT DONGLE)"),
    ];

    // The owner's enumeration of the wired id 20bc:5194 (USB cable in), in his order.
    private static HidDeviceInfo[] WiredLayout() =>
    [
        Col("wired-vendor", 0x00FF, 0x0003, 1, product: "BTP-KP40E XINPUT WIRED", pid: 0x5194),
        Col("wired-mouse", 0x0001, 0x0002, 1, product: "BTP-KP40E XINPUT WIRED", pid: 0x5194),
        Col("wired-keyboard", 0x0001, 0x0006, 1, product: "BTP-KP40E XINPUT WIRED", pid: 0x5194),
        Col("wired-gamepad", 0x0001, 0x0005, 0, "Microsoft", "Controller (BTP-KP40E XINPUT WIRED)", 0x5194),
    ];

    private static readonly byte[] Reply76 = Frame("02 15 4c 00 50 01 00 f0 0f");
    private static readonly byte[] State21 = Frame("02 21");
    private static readonly byte[] State25 = Frame("02 25 80 80 80 80");

    private static async Task<(DeviceStatus Status, ScriptedHidTransport Hid, ScriptedHidDevice Device)> Poll(byte[][] replies, HidDeviceInfo[]? layout = null, ushort pid = 0x5195)
    {
        var clock = new ReceiverClock();
        var hid = new ScriptedHidTransport(layout ?? ReporterLayout()) { Clock = clock };
        var device = new ScriptedHidDevice([[], .. replies]);   // the first empty read ends the drain
        hid.Next.Enqueue(device);
        var status = Assert.Single(await new ControllerProvider(OneWiredPad(pid), hid, clock).PollAsync());
        return (status, hid, device);
    }

    [Fact]
    public async Task ReportersEnumerationAndFramesRead76PercentOnBattery()
    {
        var (status, hid, device) = await Poll([State21, State25, State21, Reply76]);
        Assert.Equal(("BEITONG KP40E", (int?)76, false, true), (status.Name, status.Level, status.Charging, status.ChargingKnown));
        Assert.Equal(new[] { "vendor" }, hid.Opened);
        var write = Assert.Single(device.Writes);
        Assert.Equal(64, write.Length);
        Assert.Equal(new byte[] { 0x02, 0x15 }, write[..2]);
        Assert.All(write[2..], b => Assert.Equal(0, b));
        Assert.Equal(1, device.Closed);
    }

    [Theory]
    [InlineData("02 15 5d 00 50 01 00 90 06 08", 93)]   // the owner's frame with test build 1 on the PC
    [InlineData("02 15 60 00 50", 96)]                   // the same day, earlier
    [InlineData("02 15 5f 00 50", 95)]
    public async Task TheOwnersLaterFramesReadTheirLevelOnBattery(string reply, int level)
    {
        var (status, hid, device) = await Poll([State21, State25, Frame(reply)]);
        Assert.Equal(("BEITONG KP40E", (int?)level, false, true), (status.Name, status.Level, status.Charging, status.ChargingKnown));
        Assert.Equal(new[] { "vendor" }, hid.Opened);
        Assert.Single(device.Writes);
    }

    [Fact]
    public async Task TheEarlierRunsLevelAndTheChargerValueAreRead()
    {
        var (earlier, _, _) = await Poll([State25, Frame("02 15 4d 00 50 01 00 f0 0f")]);
        Assert.Equal(("BEITONG KP40E", (int?)77, false, true), (earlier.Name, earlier.Level, earlier.Charging, earlier.ChargingKnown));
        var (charger, _, _) = await Poll([State21, State25, Frame("02 15 4c 00 51 01 00 f0 0f")]);
        Assert.Equal(("BEITONG KP40E", (int?)76, true, true), (charger.Name, charger.Level, charger.Charging, charger.ChargingKnown));
    }

    [Theory]
    [InlineData(0x50, false, true)]
    [InlineData(0x51, true, true)]
    [InlineData(0x52, false, false)]   // not a known KP40D/KP40E value: level kept, charging unknown
    [InlineData(0x00, false, false)]   // the KP70 nibble rule would call this "on battery"
    [InlineData(0x01, false, false)]   // ... and this "charging"
    [InlineData(0x41, false, false)]   // low nibble 1, high nibble wrong
    [InlineData(0xFF, false, false)]
    public void OnlyTheExactKp40dChargeValuesSetTheChargingState(int charge, bool charging, bool known)
    {
        var frame = Frame("02 15 4c 00"); frame[4] = (byte)charge;
        var got = BeitongBatteryReader.ParseReceiverReply(frame, 0x5195)!;
        Assert.Equal((76, charging, known, "BEITONG KP40E"), (got.Level, got.Charging, got.ChargingKnown, got.Name));
    }

    [Fact]
    public void LevelAbove100AndTheAllZeroEchoAreNotReadings()
    {
        Assert.Null(BeitongBatteryReader.ParseReceiverReply(Frame("02 15 65 00 50"), 0x5195));
        Assert.Equal(100, BeitongBatteryReader.ParseReceiverReply(Frame("02 15 64 00 50"), 0x5195)!.Level);
        Assert.Null(BeitongBatteryReader.ParseReceiverReply(Frame("02 15"), 0x5195));
        Assert.Equal(0, BeitongBatteryReader.ParseReceiverReply(Frame("02 15 00 00 50"), 0x5195)!.Level);
    }

    [Fact]
    public async Task ALevelAbove100IsSkippedAndTheEchoIsSkipped()
    {
        var (rejected, _, _) = await Poll([Frame("02 15 65 00 50 01 00 f0 0f")]);
        Assert.Null(rejected.Level);
        var (afterEcho, _, device) = await Poll([Frame("02 15"), State25, Reply76]);
        Assert.Equal(76, afterEcho.Level);
        Assert.Single(device.Writes);
    }

    [Theory]
    [InlineData("02 25 80 80 80 80")]   // the owner's streamed state frame
    [InlineData("02 21")]                // the owner's other state frame
    [InlineData("02 25 40 40 40 40")]   // a state frame whose byte 2 would be a plausible 64 %
    [InlineData("02 21 4c 00 50")]       // a level-shaped frame with the wrong command byte
    [InlineData("03 15 4c 00 50")]       // wrong report id
    [InlineData("02 55 01 00 02 01")]    // interleaved while charging on the receiver, meaning unknown
    [InlineData("02 18 01 00 02 01")]    // ditto
    [InlineData("02 21 00 10 70")]       // ditto
    public void FramesOtherThanThe0215ReplyAreNeverReadings(string head) =>
        Assert.Null(BeitongBatteryReader.ParseReceiverReply(Frame(head), 0x5195));

    [Fact]
    public async Task AStateFrameShapedLikeALevelIsSkippedUntilThe0215Reply()
    {
        var (status, _, _) = await Poll([Frame("02 25 40 40 40 40"), Frame("02 21 30 00 50"), Reply76]);
        Assert.Equal(("BEITONG KP40E", (int?)76), (status.Name, status.Level));
    }

    [Fact]
    public async Task TheReceiverOnAWallAdapterShowsChargingThenClearsOnUnplug()
    {
        var clock = new ReceiverClock();
        var hid = new ScriptedHidTransport(ReporterLayout()) { Clock = clock };
        var provider = new ControllerProvider(OneWiredPad(0x5195), hid, clock);
        async Task<DeviceStatus> Next(byte[] reply)
        {
            hid.Next.Enqueue(new ScriptedHidDevice([], reply));   // the first empty read ends the drain
            return Assert.Single(await provider.PollAsync());
        }

        var charging = await Next(Frame("02 15 64 00 51 01 00 90 06 08"));
        var later = await Next(Frame("02 15 64 00 51 01 01 90 06 08"));
        var unplugged = await Next(Frame("02 15 5f 00 50 01 00 90 06 08"));
        Assert.Equal(("xinput:0", "BEITONG KP40E", (int?)100, true, true), (charging.Key, charging.Name, charging.Level, charging.Charging, charging.ChargingKnown));
        Assert.Equal(("xinput:0", "BEITONG KP40E", (int?)100, true, true), (later.Key, later.Name, later.Level, later.Charging, later.ChargingKnown));
        Assert.Equal(("xinput:0", "BEITONG KP40E", (int?)95, false, true), (unplugged.Key, unplugged.Name, unplugged.Level, unplugged.Charging, unplugged.ChargingKnown));
    }

    [Fact]
    public async Task FramesInterleavedWhileChargingAreSkippedUntilThe0215Reply()
    {
        var (status, _, device) = await Poll([Frame("02 55 01 00 02 01"), Frame("02 18 01 00 02 01"), Frame("02 21 00 10 70"), Frame("02 15 64 00 51 01 00 90 06 08")]);
        Assert.Equal(("BEITONG KP40E", (int?)100, true, true), (status.Name, status.Level, status.Charging, status.ChargingKnown));
        Assert.Single(device.Writes);
    }

    [Fact]
    public async Task TwoVendorCollectionsOn00ffAreNotRead()
    {
        var (status, hid, _) = await Poll([Reply76], [.. ReporterLayout(), Col("vendor2", 0x00FF, 0x0003, 1)]);
        Assert.Null(status.Level);
        Assert.Empty(hid.Opened);
    }

    [Fact]
    public async Task OnlyThe00ffUsage3CollectionIsOpened()
    {
        // Near misses listed first: FF00:0003 (the swapped page from the issue body, which test build 1
        // asked for) and 00FF with another usage.
        HidDeviceInfo[] layout = [Col("ff00page", 0xFF00, 0x0003, 1), Col("00ffusage1", 0x00FF, 0x0001, 1), .. ReporterLayout()];
        var (status, hid, _) = await Poll([Reply76], layout);
        Assert.Equal(76, status.Level);
        Assert.Equal(new[] { "vendor" }, hid.Opened);
        var (none, onlyNearMiss, _) = await Poll([Reply76], [Col("ff00page", 0xFF00, 0x0003, 1), Col("00ffusage1", 0x00FF, 0x0001, 1), Col("gamepad", 0x0001, 0x0005, 0)]);
        Assert.Null(none.Level);
        Assert.Empty(onlyNearMiss.Opened);
    }

    [Fact]
    public async Task TheCablesLayoutAndChargingFrameReadChargingAt100()
    {
        var (status, hid, device) = await Poll([Frame("02 15 64 00 51 05 00 90 06 08")], WiredLayout(), 0x5194);
        Assert.Equal(("xinput:0", "BEITONG KP40E", (int?)100, true, true), (status.Key, status.Name, status.Level, status.Charging, status.ChargingKnown));
        Assert.Equal(new[] { "wired-vendor" }, hid.Opened);
        var write = Assert.Single(device.Writes);
        Assert.Equal(64, write.Length);
        Assert.Equal(new byte[] { 0x02, 0x15 }, write[..2]);
        Assert.All(write[2..], b => Assert.Equal(0, b));
    }

    [Theory]
    [InlineData(0x50, false, true)]
    [InlineData(0x51, true, true)]
    [InlineData(0x00, false, false)]   // the KP70 nibble rule would call this "on battery"
    [InlineData(0x01, false, false)]   // ... and this "charging"
    public void TheCableUsesTheExactKp40dChargeValuesToo(int charge, bool charging, bool known)
    {
        var frame = Frame("02 15 64 00"); frame[4] = (byte)charge;
        var got = BeitongBatteryReader.ParseReceiverReply(frame, 0x5194)!;
        Assert.Equal((100, charging, known, "BEITONG KP40E"), (got.Level, got.Charging, got.ChargingKnown, got.Name));
    }

    [Fact]
    public async Task OnlyTheCables00ffUsage3CollectionIsOpened()
    {
        // Near misses listed first: FF00:0003 and 00FF:0001 on the cable id, and the receiver id's own
        // 00FF:0003 collection (the cable is read on its own id only).
        HidDeviceInfo[] layout =
        [
            Col("wired-ff00page", 0xFF00, 0x0003, 1, pid: 0x5194),
            Col("wired-00ffusage1", 0x00FF, 0x0001, 1, pid: 0x5194),
            Col("receiver-vendor", 0x00FF, 0x0003, 1, pid: 0x5195),
            .. WiredLayout(),
        ];
        var (status, hid, _) = await Poll([Frame("02 15 64 00 51 05 00 90 06 08")], layout, 0x5194);
        Assert.Equal((int?)100, status.Level);
        Assert.Equal(new[] { "wired-vendor" }, hid.Opened);
        var (none, onlyNearMiss, _) = await Poll([Frame("02 15 64 00 51 05 00 90 06 08")], layout[..3], 0x5194);
        Assert.Null(none.Level);
        Assert.Empty(onlyNearMiss.Opened);
    }

    [Fact]
    public async Task ReceiverThenCableThenReceiverKeepOneIconAndFollowCharging()
    {
        var clock = new ReceiverClock();
        var hid = new ScriptedHidTransport(ReporterLayout()) { Clock = clock };
        var source = OneWiredPad(0x5195);
        var provider = new ControllerProvider(source, hid, clock);
        async Task<DeviceStatus> Next(byte[] reply)
        {
            hid.Next.Enqueue(new ScriptedHidDevice([], reply));   // the first empty read ends the drain
            return Assert.Single(await provider.PollAsync());
        }

        var receiver = await Next(Frame("02 15 5d 00 50 01 00 90 06 08"));
        hid.Devices.Clear(); hid.Devices.AddRange(WiredLayout()); source.Snapshot = OneWiredPad(0x5194).Snapshot;
        var cable = await Next(Frame("02 15 64 00 51 05 00 90 06 08"));
        hid.Devices.Clear(); hid.Devices.AddRange(ReporterLayout()); source.Snapshot = OneWiredPad(0x5195).Snapshot;
        var back = await Next(Frame("02 15 5d 00 50 01 00 90 06 08"));

        Assert.Equal(("xinput:0", "BEITONG KP40E", (int?)93, false, true), (receiver.Key, receiver.Name, receiver.Level, receiver.Charging, receiver.ChargingKnown));
        Assert.Equal(("xinput:0", "BEITONG KP40E", (int?)100, true, true), (cable.Key, cable.Name, cable.Level, cable.Charging, cable.ChargingKnown));
        Assert.Equal(("xinput:0", "BEITONG KP40E", (int?)93, false, true), (back.Key, back.Name, back.Level, back.Charging, back.ChargingKnown));
        Assert.Equal(new[] { "vendor", "wired-vendor", "vendor" }, hid.Opened);
    }

    [Fact]
    public void Kp40eIdentity()
    {
        Assert.True(BeitongBatteryReader.IsSupported(0x5195));
        Assert.True(BeitongBatteryReader.IsSupported(0x5194));
        Assert.False(BeitongBatteryReader.IsSupported(0x5196));
        Assert.False(BeitongBatteryReader.IsSupported(0x5193));
        Assert.Equal("BEITONG KP40E", BeitongBatteryReader.ModelName(0x5195));
        Assert.Equal("BEITONG KP40E", BeitongBatteryReader.ModelName(0x5194));
        Assert.Equal(BeitongBatteryReader.RequestFor(0x5195), BeitongBatteryReader.RequestFor(0x5194));
        var request = BeitongBatteryReader.RequestFor(0x5195);
        Assert.Equal(64, request.Length);
        Assert.Equal(new byte[] { 0x02, 0x15 }, request[..2]);
        Assert.All(request[2..], b => Assert.Equal(0, b));
    }

    [Fact]
    public async Task Kp40dKp20AndKp70AreUnaffected()
    {
        Assert.Equal("BEITONG KP40D", BeitongBatteryReader.ModelName(0x515C));
        Assert.Equal("BEITONG KP20", BeitongBatteryReader.ModelName(0x5128));
        Assert.Equal("BEITONG KP70", BeitongBatteryReader.ModelName(0x5130));
        Assert.True(BeitongBatteryReader.IsSupported(0x515C) && BeitongBatteryReader.IsSupported(0x5128) && BeitongBatteryReader.IsSupported(0x5130));
        Assert.Equal(new byte[] { 0x02, 0xAD }, BeitongBatteryReader.RequestFor(0x5128)[..2]);
        Assert.Equal(new byte[] { 0x02, 0x15 }, BeitongBatteryReader.RequestFor(0x5130)[..2]);

        // KP70 keeps its low-nibble rule: 00 = on battery (known), 01 = charging, 51 = charging.
        var kp70Zero = BeitongBatteryReader.ParseReceiverReply(Frame("02 15 4c 00 00"), 0x5130)!;
        Assert.Equal((76, false, true, "BEITONG KP70"), (kp70Zero.Level, kp70Zero.Charging, kp70Zero.ChargingKnown, kp70Zero.Name));
        var kp70One = BeitongBatteryReader.ParseReceiverReply(Frame("02 15 4c 00 01"), 0x5130)!;
        Assert.Equal((true, true), (kp70One.Charging, kp70One.ChargingKnown));
        var kp70Fifty = BeitongBatteryReader.ParseReceiverReply(Reply76, 0x5130)!;
        Assert.Equal((76, false, true), (kp70Fifty.Level, kp70Fifty.Charging, kp70Fifty.ChargingKnown));

        // KP20 still needs its cipher; the KP40E's plain reply means nothing to it.
        Assert.Null(BeitongBatteryReader.ParseReceiverReply(Reply76, 0x5128));
        // The KP40D has its own 64-byte parser and path; the receiver-reply parser does not take it.
        Assert.Null(BeitongBatteryReader.ParseReceiverReply(Reply76, 0x515C));
        var kp40d = BeitongBatteryReader.ParseReply(Reply76)!;
        Assert.Equal((76, false, "BEITONG KP40D"), (kp40d.Level, kp40d.Charging, kp40d.Name));
        Assert.Null(BeitongBatteryReader.ParseReply(Frame("02 15 4c 00 52")));

        // The KP70 is still read on its own 00FF:0003 collection.
        var (kp70Read, hid, _) = await Poll([Reply76], [Col("vendor", 0x00FF, 0x0003, 1, pid: 0x5130), Col("gamepad", 0x0001, 0x0005, 0, pid: 0x5130)], 0x5130);
        Assert.Equal(("BEITONG KP70", (int?)76), (kp70Read.Name, kp70Read.Level));
        Assert.Equal(new[] { "vendor" }, hid.Opened);
    }
}
