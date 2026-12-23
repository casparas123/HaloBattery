using HaloBattery.Core.Abstractions;
using HaloBattery.Core.Providers.Generic;
using HaloBattery.Core.Transport;

namespace HaloBattery.Tests;

// #866: Perixx PERIBOARD-835 II on its 2.4 GHz receiver 04F2:2219 ("Perixx PB-735"). The collection
// layout is the reporter's Diagnostics (receiver if0 0001:0006 x2, if1 0001:0002 / FF00:0001 /
// 000C:0001 / 0001:0080 / FF01:0001, if2 FF05:0001; the keyboard's own Bluetooth id 04F2:2217 next
// to it). The request and the reply layout come from Perixx Console's battery read (facts only):
// 64 bytes on report id 0 = 0A 89 93, answered 09 89 .. with the level in byte 6. No captured reply
// exists yet; these replies are built from that layout.
public sealed class Device866PerixxTests
{
    private const ushort Chicony = 0x04F2, Receiver = 0x2219, Bluetooth = 0x2217;
    private const string Vendor = "2219-if2-ff05-0001";

    private static HidDeviceInfo Entry(string path, ushort pid, ushort page, ushort usage, int iface, string product = "Perixx PB-735") =>
        ScriptedHidTransport.Info(path, Chicony, pid, page, usage, iface, product);

    private static IEnumerable<HidDeviceInfo> ReporterLayout() =>
    [
        Entry("2217-ff07-0210", Bluetooth, 0xFF07, 0x0210, -1, "PB-835"),
        Entry("2217-ff0b-0101", Bluetooth, 0xFF0B, 0x0101, -1, "PB-835"),
        Entry("2219-if0-0001-0006", Receiver, 0x0001, 0x0006, 0),
        Entry("2219-if1-0001-0002", Receiver, 0x0001, 0x0002, 1),
        Entry("2219-if1-ff00-0001", Receiver, 0xFF00, 0x0001, 1),
        Entry("2219-if1-000c-0001", Receiver, 0x000C, 0x0001, 1),
        Entry("2219-if1-ff01-0001", Receiver, 0xFF01, 0x0001, 1),
        Entry(Vendor, Receiver, 0xFF05, 0x0001, 2),
    ];

    private static byte[] Reply(int level, byte first = 0x09, byte command = 0x89)
    {
        var r = new byte[64]; r[0] = first; r[1] = command; r[6] = (byte)level; return r;
    }

    private static GenericHidProtocolProvider Create(IHidTransport hid, IClock clock, IGenericHidReportCaps? caps = null) =>
        new("perixx", hid, clock, caps);

    [Fact]
    public void TheRequestIsPerixxConsolesBatteryReadOnReportIdZero()
    {
        byte[] packet = Create(new ScriptedHidTransport(), new ReceiverClock()).BuildRequest("battery");
        Assert.Equal(65, packet.Length);
        Assert.Equal(new byte[] { 0x00, 0x0A, 0x89, 0x93 }, packet[..4]);
        Assert.All(packet[4..], b => Assert.Equal(0, b));
    }

    [Fact]
    public void TheReplyNeedsItsHeaderAndALevelOf1To100AndSaysNothingAboutCharging()
    {
        var provider = Create(new ScriptedHidTransport(), new ReceiverClock());
        var good = provider.Parse("reply", Reply(57));
        Assert.Equal(((int?)57, false, false), (good?.Level, good?.Charging, good?.ChargingKnown));
        Assert.Equal(100, provider.Parse("reply", Reply(100))?.Level);
        Assert.Equal(1, provider.Parse("reply", Reply(1))?.Level);
        Assert.Null(provider.Parse("reply", Reply(0)));
        Assert.Null(provider.Parse("reply", Reply(101)));
        Assert.Null(provider.Parse("reply", Reply(57, first: 0x0A)));
        Assert.Null(provider.Parse("reply", Reply(57, command: 0x86)));
        Assert.Null(provider.Parse("reply", Reply(57)[..6]));
        Assert.Null(provider.Parse("reply", []));
    }

    [Fact]
    public async Task OnTheReportersLayoutOnlyTheReceiversFf05CollectionIsAskedAndTheLevelIsShown()
    {
        var clock = new ReceiverClock();
        var hid = new ScriptedHidTransport(ReporterLayout().ToArray()) { Clock = clock };
        var dev = new ScriptedHidDevice(Reply(33)); hid.ByPath[Vendor] = dev;
        var provider = Create(hid, clock);

        var status = Assert.Single(await provider.PollAsync());
        Assert.Equal(("perixx:2219", "Perixx PERIBOARD keyboard", (int?)33, false, true, "keyboard", "2.4 GHz receiver", false),
            (status.Key, status.Name, status.Level, status.Charging, status.Online, status.Kind, status.Via, status.ChargingKnown));
        Assert.Equal(new[] { Vendor }, hid.Opened);
        var write = Assert.Single(dev.Writes);
        Assert.Equal(new byte[] { 0x00, 0x0A, 0x89, 0x93 }, write[..4]);
        // Test build 3 adds the write's result to the sent line (was "... (65 bytes)" in build 2).
        Assert.Contains("[perixx] sent 000a89930000000000000000 (65 bytes) -> 65", provider.Diagnostics);
        Assert.Contains("[perixx] reply 098900000000210000000000 (64 bytes)", provider.Diagnostics);
    }

    [Fact]
    public async Task ASilentReceiverShowsNothingAtFirstAndKeepsALastLevelGreyedForFiveMinutes()
    {
        var clock = new ReceiverClock();
        var hid = new ScriptedHidTransport(ReporterLayout().ToArray()) { Clock = clock };
        hid.ByPath[Vendor] = new ScriptedHidDevice();
        var provider = Create(hid, clock);
        Assert.Empty(await provider.PollAsync());

        hid.ByPath[Vendor] = new ScriptedHidDevice(Reply(48));
        Assert.Equal(48, Assert.Single(await provider.PollAsync()).Level);

        hid.ByPath[Vendor] = new ScriptedHidDevice();
        clock.Now += 60;
        var asleep = Assert.Single(await provider.PollAsync());
        Assert.Equal(((int?)48, false, true), (asleep.Level, asleep.Online, asleep.Asleep));

        hid.ByPath[Vendor] = new ScriptedHidDevice();
        clock.Now += 300;
        Assert.Empty(await provider.PollAsync());
    }

    [Theory]
    [InlineData("usage", 0xFF05, 0x0002, 2, "Perixx PB-735")]
    [InlineData("page", 0xFF01, 0x0001, 2, "Perixx PB-735")]
    [InlineData("interface", 0xFF05, 0x0001, 1, "Perixx PB-735")]
    [InlineData("product", 0xFF05, 0x0001, 2, "Chicony 2.4G Receiver")]
    public async Task ANearMissCollectionListedFirstIsNeverOpened(string why, int page, int usage, int iface, string product)
    {
        var clock = new ReceiverClock();
        var hid = new ScriptedHidTransport(Entry("near-miss", Receiver, (ushort)page, (ushort)usage, iface, product)) { Clock = clock };
        hid.ByPath["near-miss"] = new ScriptedHidDevice(Reply(33));
        Assert.Empty(await Create(hid, clock).PollAsync());
        Assert.True(hid.Opened.Count == 0, why);
    }

    [Fact]
    public async Task WindowsReportLengthsOf65WithTheReportIdByteAreAskedOnTheReceiver()
    {
        // #866 test build 1: Windows lists a 64-byte report on report id 0 as 65 bytes (HidP caps count the
        // id byte). The definition asked for exactly 64, so the receiver was skipped without a Diagnostics line.
        var clock = new ReceiverClock();
        var hid = new ScriptedHidTransport(Entry(Vendor, Receiver, 0xFF05, 0x0001, 2)) { Clock = clock };
        hid.ByPath[Vendor] = new ScriptedHidDevice(Reply(33));
        var provider = Create(hid, clock, new FixedCaps(new HidReportLengths(65, 65, 0)));
        Assert.Equal(33, Assert.Single(await provider.PollAsync()).Level);
        // Test build 3 adds the write's result to the sent line (was "... (65 bytes)" in build 2).
        Assert.Contains("[perixx] sent 000a89930000000000000000 (65 bytes) -> 65", provider.Diagnostics);
    }

    [Theory]
    [InlineData(64, 64)]
    [InlineData(33, 33)]
    [InlineData(65, 33)]
    public async Task AKnownReportLengthOtherThan65IsNeverOpened(int input, int output)
    {
        var clock = new ReceiverClock();
        var hid = new ScriptedHidTransport(Entry(Vendor, Receiver, 0xFF05, 0x0001, 2)) { Clock = clock };
        hid.ByPath[Vendor] = new ScriptedHidDevice(Reply(33));
        Assert.Empty(await Create(hid, clock, new FixedCaps(new HidReportLengths(input, output, 0))).PollAsync());
        Assert.Empty(hid.Opened);
    }

    [Fact]
    public async Task TheKeyboardsBluetoothIdIsLeftToWindows()
    {
        var clock = new ReceiverClock();
        var hid = new ScriptedHidTransport(Entry("bt-ff05", Bluetooth, 0xFF05, 0x0001, 2, "PB-835")) { Clock = clock };
        Assert.Empty(await Create(hid, clock).PollAsync());
        Assert.Empty(hid.Opened);
    }

    private sealed class FixedCaps(HidReportLengths lengths) : IGenericHidReportCaps
    {
        public HidReportLengths? Get(byte[] path) => lengths;
    }
}
