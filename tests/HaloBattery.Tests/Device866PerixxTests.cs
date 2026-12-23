using System.Text.Json;
using System.Text.Json.Nodes;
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

    // ---- Test build 3 (last probe). Build 2's Diagnostics (2026-12-22): the request was sent twice and not one
    // input report came back on FF05:0001 within 2 x 500 ms. Build 3 traces each write's result, listens 2 s per
    // attempt and also reads (never writes) interface 1's vendor collections FF00:0001 and FF01:0001 of the same
    // receiver. ----

    private const string Ff00 = "2219-if1-ff00-0001", Ff01 = "2219-if1-ff01-0001";
    private const string UsbReceiver = @"USB\VID_04F2&PID_2219\6&1A2B3C&0&3", OtherUsbReceiver = @"USB\VID_04F2&PID_2219\6&9F8E7D&0&4";

    private static string Ascii(byte[] path) => System.Text.Encoding.ASCII.GetString(path);

    // The reporter's layout, with every receiver collection on one composite USB device.
    private static ScriptedHidTransport OneReceiver(ReceiverClock clock)
    {
        var hid = new ScriptedHidTransport(ReporterLayout().ToArray()) { Clock = clock };
        foreach (var info in hid.Devices.Where(info => info.ProductId == Receiver)) hid.Parents[Ascii(info.Path)] = UsbReceiver;
        return hid;
    }

    [Fact]
    public async Task EachWriteIsTracedWithWhatTheWriteReturned()
    {
        var clock = new ReceiverClock();
        var hid = OneReceiver(clock);
        hid.ByPath[Vendor] = new ScriptedHidDevice(Reply(33));
        var provider = Create(hid, clock);
        Assert.Equal(33, Assert.Single(await provider.PollAsync()).Level);
        Assert.Contains("[perixx] sent 000a89930000000000000000 (65 bytes) -> 65", provider.Diagnostics);
    }

    [Fact]
    public async Task ARefusedWriteIsTracedAsMinusOneAndThePollStillEndsWithTheNoReplyLine()
    {
        var clock = new ReceiverClock();
        var hid = OneReceiver(clock);
        var vendor = new ScriptedHidDevice { WriteResult = -1 }; hid.ByPath[Vendor] = vendor;
        var provider = Create(hid, clock);
        Assert.Empty(await provider.PollAsync());
        Assert.Equal(2, vendor.Writes.Count);
        Assert.Equal(2, provider.Diagnostics.Count(line => line == "[perixx] sent 000a89930000000000000000 (65 bytes) -> -1"));
        Assert.Contains("[perixx] no reply of the expected shape within 2 x 2000 ms", provider.Diagnostics);
    }

    [Theory]
    [InlineData(Ff00, "FF00:0001")]
    [InlineData(Ff01, "FF01:0001")]
    public async Task ABatteryReplyOnAnInterface1VendorCollectionIsTheReadingAndNamesTheCollection(string path, string label)
    {
        var clock = new ReceiverClock();
        var hid = OneReceiver(clock);
        var vendor = new ScriptedHidDevice(); hid.ByPath[Vendor] = vendor;
        hid.ByPath[path] = new ScriptedHidDevice(Reply(75));
        var provider = Create(hid, clock);

        var status = Assert.Single(await provider.PollAsync());
        Assert.Equal(("perixx:2219", (int?)75, true, "2.4 GHz receiver"), (status.Key, status.Level, status.Online, status.Via));
        Assert.Contains($"[perixx] {label} report 0989000000004b0000000000 (64 bytes)", provider.Diagnostics);
        Assert.Contains($"[perixx] read: 75% on {label}", provider.Diagnostics);
        Assert.Single(vendor.Writes);
    }

    [Fact]
    public async Task AReplyOnFf05After500MsButWithinTwoSecondsIsRead()
    {
        // Each FF05 read waits 200 ms on the fake clock; the reply is the 8th read, 1.6 s after the only request.
        // Build 2 listened 5 x 100 ms per attempt and would have sent the request again first.
        var clock = new ReceiverClock();
        var hid = OneReceiver(clock);
        var vendor = new ScriptedHidDevice([], [], [], [], [], [], [], Reply(61)); hid.ByPath[Vendor] = vendor;
        var provider = Create(hid, clock);
        double start = clock.Now;

        Assert.Equal(61, Assert.Single(await provider.PollAsync()).Level);
        Assert.Single(vendor.Writes);
        Assert.Equal(8, vendor.ReadCalls.Count);
        Assert.All(vendor.ReadCalls, call => Assert.Equal(200, call.Timeout));
        Assert.Equal(1.6, clock.Now - start, 6);
        Assert.Contains("[perixx] read: 61% on FF05:0001", provider.Diagnostics);
    }

    [Fact]
    public async Task AReportOnFf00ThatIsNotABatteryReplyIsTracedButNotRead()
    {
        var clock = new ReceiverClock();
        var hid = OneReceiver(clock);
        hid.ByPath[Vendor] = new ScriptedHidDevice();
        hid.ByPath[Ff00] = new ScriptedHidDevice(Reply(75, first: 0x0A));
        var provider = Create(hid, clock);

        Assert.Empty(await provider.PollAsync());
        Assert.Contains("[perixx] FF00:0001 report 0a89000000004b0000000000 (64 bytes)", provider.Diagnostics);
        Assert.DoesNotContain(provider.Diagnostics, line => line.Contains("read:", StringComparison.Ordinal));
        Assert.Contains("[perixx] no reply of the expected shape within 2 x 2000 ms", provider.Diagnostics);
    }

    [Fact]
    public async Task TheListenCollectionsAreOnlyReadNeverWritten()
    {
        var clock = new ReceiverClock();
        var hid = OneReceiver(clock);
        var vendor = new ScriptedHidDevice(); hid.ByPath[Vendor] = vendor;
        var ff00 = new ScriptedHidDevice(); hid.ByPath[Ff00] = ff00;
        var ff01 = new ScriptedHidDevice(); hid.ByPath[Ff01] = ff01;
        var provider = Create(hid, clock);

        Assert.Empty(await provider.PollAsync());
        Assert.Equal(new[] { Vendor, Ff00, Ff01 }, hid.Opened);
        Assert.Equal(2, vendor.Writes.Count);
        Assert.All(vendor.Writes, write => Assert.Equal(new byte[] { 0x00, 0x0A, 0x89, 0x93 }, write[..4]));
        foreach (var listen in new[] { ff00, ff01 })
        {
            Assert.Empty(listen.Writes); Assert.Empty(listen.Features);
            Assert.NotEmpty(listen.ReadCalls);
            Assert.All(listen.ReadCalls, call => Assert.Equal(0, call.Timeout));
            Assert.Equal(1, listen.Closed);
        }
        Assert.Contains("[perixx] listening on FF00:0001", provider.Diagnostics);
        Assert.Contains("[perixx] listening on FF01:0001", provider.Diagnostics);
    }

    [Fact]
    public async Task TheListenCollectionsOfAnotherReceiverWithTheSameIdListedFirstAreNeverOpened()
    {
        var clock = new ReceiverClock();
        var hid = new ScriptedHidTransport(
            Entry("b-if1-ff00-0001", Receiver, 0xFF00, 0x0001, 1), Entry("b-if1-ff01-0001", Receiver, 0xFF01, 0x0001, 1),
            Entry(Ff00, Receiver, 0xFF00, 0x0001, 1), Entry(Ff01, Receiver, 0xFF01, 0x0001, 1), Entry(Vendor, Receiver, 0xFF05, 0x0001, 2)) { Clock = clock };
        hid.Parents["b-if1-ff00-0001"] = hid.Parents["b-if1-ff01-0001"] = OtherUsbReceiver;
        hid.Parents[Ff00] = hid.Parents[Ff01] = hid.Parents[Vendor] = UsbReceiver;
        hid.ByPath["b-if1-ff00-0001"] = new ScriptedHidDevice(Reply(75));
        hid.ByPath["b-if1-ff01-0001"] = new ScriptedHidDevice(Reply(75));
        hid.ByPath[Vendor] = new ScriptedHidDevice();

        Assert.Empty(await Create(hid, clock).PollAsync());
        Assert.Equal(new[] { Vendor, Ff00, Ff01 }, hid.Opened);
    }

    [Fact]
    public async Task AReceiverWithoutItsOwnInterface1CollectionsDoesNotListenOnAnotherReceivers()
    {
        var clock = new ReceiverClock();
        var hid = new ScriptedHidTransport(
            Entry("b-if1-ff00-0001", Receiver, 0xFF00, 0x0001, 1), Entry("b-if1-ff01-0001", Receiver, 0xFF01, 0x0001, 1),
            Entry(Vendor, Receiver, 0xFF05, 0x0001, 2)) { Clock = clock };
        hid.Parents["b-if1-ff00-0001"] = hid.Parents["b-if1-ff01-0001"] = OtherUsbReceiver;
        hid.Parents[Vendor] = UsbReceiver;
        hid.ByPath["b-if1-ff00-0001"] = new ScriptedHidDevice(Reply(75));
        hid.ByPath[Vendor] = new ScriptedHidDevice();
        var provider = Create(hid, clock);

        Assert.Empty(await provider.PollAsync());
        Assert.Equal(new[] { Vendor }, hid.Opened);
        Assert.Contains("[perixx] FF00:0001: only on another USB receiver; not listening there", provider.Diagnostics);
    }

    [Fact]
    public async Task WhenWindowsCannotNameTheReceiverNothingIsListenedTo()
    {
        var clock = new ReceiverClock();
        var hid = new ScriptedHidTransport(ReporterLayout().ToArray()) { Clock = clock };
        hid.ByPath[Vendor] = new ScriptedHidDevice();
        hid.ByPath[Ff00] = new ScriptedHidDevice(Reply(75));
        var provider = Create(hid, clock);

        Assert.Empty(await provider.PollAsync());
        Assert.Equal(new[] { Vendor }, hid.Opened);
        Assert.Contains("[perixx] FF00:0001: Windows didn't say which USB receiver the FF05:0001 collection belongs to; not listening there", provider.Diagnostics);
    }

    [Fact]
    public async Task AListenCollectionWhoseReceiverIsUnknownIsNotListenedTo()
    {
        var clock = new ReceiverClock();
        var hid = OneReceiver(clock);
        hid.Parents.Remove(Ff00);
        hid.ByPath[Vendor] = new ScriptedHidDevice();
        hid.ByPath[Ff00] = new ScriptedHidDevice(Reply(75));
        var provider = Create(hid, clock);

        Assert.Empty(await provider.PollAsync());
        Assert.Equal(new[] { Vendor, Ff01 }, hid.Opened);
        Assert.Contains("[perixx] FF00:0001: Windows didn't say which USB receiver it belongs to; not listening there", provider.Diagnostics);
    }

    [Fact]
    public async Task AListenCollectionThatCannotBeOpenedOnlyWritesANoteAndFf05IsStillRead()
    {
        var clock = new ReceiverClock();
        var hid = OneReceiver(clock);
        hid.OpenErrors[Ff00] = new IOException("Access is denied.");
        hid.ByPath[Vendor] = new ScriptedHidDevice(Reply(33));
        var provider = Create(hid, clock);

        Assert.Equal(33, Assert.Single(await provider.PollAsync()).Level);
        Assert.Contains("[perixx] FF00:0001: open: Access is denied.; not listening there", provider.Diagnostics);
        Assert.Contains("[perixx] listening on FF01:0001", provider.Diagnostics);
        Assert.Contains("[perixx] read: 33% on FF05:0001", provider.Diagnostics);
    }

    [Fact]
    public void TheExchangeListensTwoSecondsPerAttemptOnInterface1sTwoVendorCollections()
    {
        var exchange = Assert.Single(GenericHidDefinitions.Get("perixx").Exchanges);
        Assert.Equal((2, (int?)2000, 200, true, true), (exchange.Attempts, exchange.DeadlineMs, exchange.ReadTimeoutMs, exchange.MonotonicDeadline, exchange.TraceReplies));
        Assert.Equal(new[] { (1, 0xFF00, 1), (1, 0xFF01, 1) }, exchange.Listen.Select(listen => (listen.Interface, listen.Page, listen.Usage)));
    }

    private static JsonObject PerixxJson() => JsonNode.Parse(File.ReadAllText(Path.Combine(ProviderContractTests.FindRepository(),
        "src", "HaloBattery.Core", "Providers", "Definitions", "perixx.json")))!.AsObject();

    [Fact]
    public void TheShippedDefinitionPassesTheLoader() => Assert.Equal("perixx", ProtocolJson.Deserialize(PerixxJson().ToJsonString()).Name);

    [Theory]
    [InlineData("""{"interface":1,"page":65282,"usage":1,"write":true}""")]
    [InlineData("""{"interface":1,"page":65536,"usage":1}""")]
    [InlineData("""{"interface":256,"page":65282,"usage":1}""")]
    [InlineData("""{"interface":1,"page":65282,"usage":-1}""")]
    [InlineData("""{"page":65282,"usage":1}""")]
    [InlineData("""{"interface":1,"page":"65282","usage":1}""")]
    [InlineData("""{"interface":1,"page":65281,"usage":1}""")]
    public void ABadListenEntryIsRejected(string entry)
    {
        var root = PerixxJson();
        root["exchanges"]![0]!["listen"]!.AsArray().Add(JsonNode.Parse(entry));
        Assert.Throws<JsonException>(() => ProtocolJson.Deserialize(root.ToJsonString()));
    }

    [Fact]
    public void MoreThanFourListenCollectionsAreRejected()
    {
        var root = PerixxJson();
        var listen = root["exchanges"]![0]!["listen"]!.AsArray();
        for (int page = 0xFF02; page <= 0xFF04; page++) listen.Add(JsonNode.Parse($$"""{"interface":1,"page":{{page}},"usage":1}"""));
        Assert.Throws<JsonException>(() => ProtocolJson.Deserialize(root.ToJsonString()));
    }

    [Theory]
    [InlineData("traceReplies")]
    [InlineData("readKind")]
    [InlineData("charging")]
    public void ListeningNeedsTracedInputReadsInTheBindingsOwnExchange(string change)
    {
        var root = PerixxJson();
        var exchange = root["exchanges"]![0]!.AsObject();
        switch (change)
        {
            case "traceReplies": exchange["traceReplies"] = false; break;
            case "readKind": exchange["readKind"] = "getFeature"; break;
            case "charging": root["groups"]![0]!["optionalChargingExchange"] = "battery"; break;
        }
        var error = Assert.Throws<JsonException>(() => ProtocolJson.Deserialize(root.ToJsonString()));
        Assert.Equal(change == "charging" ? "A charging exchange cannot listen." : "Listening needs input reads and traceReplies.", error.Message);
    }

    private sealed class FixedCaps(HidReportLengths lengths) : IGenericHidReportCaps
    {
        public HidReportLengths? Get(byte[] path) => lengths;
    }
}
