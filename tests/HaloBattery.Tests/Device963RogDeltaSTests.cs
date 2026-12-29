using HaloBattery.Core.Abstractions;
using HaloBattery.Core.Providers.Generic;
using HaloBattery.Core.Providers.Vendors;
using HaloBattery.Core.Transport;
using HaloBattery.Tests.Golden;
using static HaloBattery.Tests.AsusTestWire;

namespace HaloBattery.Tests;

/// <summary>
/// #963: the ASUS ROG Delta S Wireless on its 2.4 GHz receiver (0B05:1A31). Only the FF00:0001
/// vendor collection is opened; the request is 00 12 07 in a 65-byte packet (report id 0) and the
/// answer 12 07 00 00 xx LL carries the level at byte 5 of the data (mstfemre/riasdelta @d1e00cb1).
/// FF AA = headset off; FE and 0 = no level; no charging is ever asked or known. Strict replays:
/// every open, write and read is pinned, so any other frame (a 12 08) fails the test.
/// </summary>
public sealed class Device963RogDeltaSTests
{
    private const string Id = "deltas";

    // The reporter's Diagnostics: VID=0b05 PID=1a31 if=3 usage=000c:0001 and if=4 usage=ff00:0001.
    private static HidDeviceInfo Col(int iface, int page, int usage, int col = 0, int pid = 0x1a31, string instance = "ds") =>
        Info(pid, iface, page, usage, $@"\\?\hid#vid_0b05&pid_{pid:x4}&mi_{iface:00}{(col > 0 ? $"&col{col:00}" : "")}#8&{instance}&0&000{iface}#{{guid}}",
            "ROG DELTA S WIRELESS");
    private static HidDeviceInfo[] Reporter(string instance = "ds") => [Col(3, 0x000c, 1, instance: instance), Col(4, 0xff00, 1, instance: instance)];
    private static HidDeviceInfo Ff00(HidDeviceInfo[] layout) => layout[1];

    private static readonly byte[] Request = [0, 0x12, 7, .. new byte[62]];
    private static byte[] Answer(int level, bool reportId = false)
    { var frame = Packet(64, 0x12, 7, 0, 0, 5, (byte)level); return reportId ? [0, .. frame] : frame; }
    // FF AA with a leftover byte where a level would sit: it must never be read as 75 %.
    private static byte[] HeadsetOff(bool reportId = false)
    { var frame = Packet(64, 0xff, 0xaa, 0, 0, 0, 0x4b); return reportId ? [0, .. frame] : frame; }
    private static readonly byte[]?[] Silent = [null, null, null, null];

    private static void Begin(List<HidReplayStep> steps, HidDeviceInfo info, string id = Id)
    { steps.Add(Open(info, id)); steps.Add(Read(65, 1, id: id)); }
    private static void Query(List<HidReplayStep> steps, byte[]?[] reads, string id = Id)
    { steps.Add(Write(Request, id)); foreach (var r in reads) steps.Add(Read(65, 300, r, id)); }
    private static void Exchange(List<HidReplayStep> steps, HidDeviceInfo info, byte[]?[] reads, string id = Id)
    { Begin(steps, info, id); Query(steps, reads, id); steps.Add(Close(id)); }
    private static void FailedWrite(List<HidReplayStep> steps, HidDeviceInfo info, bool throws = true, string id = Id)
    {
        Begin(steps, info, id);
        steps.Add(throws
            ? new HidReplayStep(HidReplayOperation.Write) { DeviceId = id, Request = Request, Failure = new IOException("timed out") }
            : Write(Request, id) with { Result = -1 });
        steps.Add(Close(id));
    }

    private static async Task<(DeviceStatus Status, string Diagnostics)> PollOne(List<HidReplayStep> steps, IGenericHidReportCaps? caps = null)
    {
        var test = new AsusTestTransport(steps); var provider = test.Provider(caps);
        var status = Assert.Single(await provider.PollAsync());
        test.Complete();
        return (status, string.Join("\n", provider.Diagnostics));
    }

    private sealed class FixedCaps(HidReportLengths? lengths) : IGenericHidReportCaps
    { public HidReportLengths? Get(byte[] path) => lengths; }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReporterLayoutOpensOnlyFf00AndReadsTheLevelAtByte5(bool reportId)
    {
        var layout = Reporter();
        var steps = new List<HidReplayStep> { Enumerate(layout) };
        Exchange(steps, Ff00(layout), [Answer(0x4b, reportId)]);
        var (status, text) = await PollOne(steps);
        Assert.Equal(("asus:rog-delta-s-wireless", "ROG Delta S Wireless", "headset", "asus"), (status.Key, status.Name, status.Kind, status.Source));
        Assert.Equal((75, false, false, true), (status.Level, status.Charging, status.ChargingKnown, status.Online));
        Assert.Contains("[ASUS] ROG Delta S Wireless pid=1a31 usage=ff00:0001", text);
        Assert.Contains(reportId ? "    battery reply: 00 12 07 00 00 05 4b 00" : "    battery reply: 12 07 00 00 05 4b 00 00", text);
        Assert.Contains("  -> 75%", text);
    }

    [Fact]
    public void RequestIs00_12_07PaddedTo65Bytes()
    {
        var request = AsusProvider.DeltaSRequest();
        Assert.Equal(65, request.Length);
        Assert.Equal(new byte[] { 0, 0x12, 7 }, request[..3]);
        Assert.All(request[3..], value => Assert.Equal(0, value));
    }

    [Theory]
    [InlineData(0xfe)]
    [InlineData(0)]
    [InlineData(101)]
    [InlineData(0xff)]
    public async Task FeZeroOrOutOfRangeKeepsTheIconWithoutALevel(int raw)
    {
        var layout = Reporter();
        var steps = new List<HidReplayStep> { Enumerate(layout) };
        Exchange(steps, Ff00(layout), [Answer(raw)]);
        var (status, text) = await PollOne(steps);
        Assert.Equal(("asus:rog-delta-s-wireless", (int?)null, false, false, true), (status.Key, status.Level, status.Charging, status.ChargingKnown, status.Online));
        Assert.Contains($"    battery reply: 12 07 00 00 05 {raw:x2}", text);
        Assert.Contains("    no level (FE: the headset hasn't reported yet; 0 or above 100: none)", text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FfAaIsHeadsetOffAndEndsTheRead(bool reportId)
    {
        var layout = Reporter();
        var steps = new List<HidReplayStep> { Enumerate(layout) };
        // nothing is read after FF AA (a strict replay: another read would fail)
        Exchange(steps, Ff00(layout), [HeadsetOff(reportId)]);
        var (status, text) = await PollOne(steps);
        Assert.Equal(("asus:rog-delta-s-wireless", (int?)null, false, true), (status.Key, status.Level, status.ChargingKnown, status.Online));
        Assert.Contains("    FF AA: headset off", text);
        Assert.DoesNotContain("battery reply", text);
    }

    [Fact]
    public async Task PushedAndUnrelatedReportsAreSkippedThenTheAnswerIsRead()
    {
        var layout = Reporter();
        var steps = new List<HidReplayStep> { Enumerate(layout) };
        // a volume report, a 12 00 (firmware) frame and a Delta II style CC frame, then the answer
        Exchange(steps, Ff00(layout), [Packet(64, 0x02, 0x01, 0x05), Packet(64, 0x12, 0x00, 1, 2), Packet(64, 0xcc, 0x12, 7, 0, 0, 5, 0x30), null, Answer(42)]);
        var (status, text) = await PollOne(steps);
        Assert.Equal(42, status.Level);
        Assert.Contains("    event frame skipped: 02 01 05 00", text);
        Assert.Contains("    event frame skipped: 12 00 01 02", text);
        Assert.Contains("    event frame skipped: cc 12 07 00 00 05 30", text);
    }

    [Fact]
    public async Task NoAnswerAfterFourSilentReadsKeepsTheIconWithoutALevel()
    {
        var layout = Reporter();
        var steps = new List<HidReplayStep> { Enumerate(layout) };
        Exchange(steps, Ff00(layout), Silent);
        var (status, text) = await PollOne(steps);
        Assert.Equal(("asus:rog-delta-s-wireless", (int?)null, true), (status.Key, status.Level, status.Online));
        Assert.Contains("    no answer", text);
    }

    [Fact]
    public async Task NearMissCollectionsListedFirstAreNeverOpened()
    {
        // same page other usage, other page same usage and the consumer collection, all before the right one
        var right = Col(4, 0xff00, 1, col: 4);
        HidDeviceInfo[] layout = [Col(4, 0xff00, 2, col: 1), Col(4, 0xff01, 1, col: 2), Col(3, 0x000c, 1, col: 3), right];
        var steps = new List<HidReplayStep> { Enumerate(layout) };
        Exchange(steps, right, [Answer(61)]);
        var (status, _) = await PollOne(steps);
        Assert.Equal(61, status.Level);
    }

    [Fact]
    public async Task WithoutAnFf00Usage1CollectionNothingIsOpenedAndTheIconStays()
    {
        HidDeviceInfo[] layout = [Col(3, 0x000c, 1), Col(4, 0xff00, 2)];
        var (status, text) = await PollOne([Enumerate(layout)]);
        Assert.Equal(("asus:rog-delta-s-wireless", (int?)null), (status.Key, status.Level));
        Assert.Contains("[ASUS] ROG Delta S Wireless pid=1a31: no ff00:0001 collection with 65-byte reports", text);
    }

    [Fact]
    public async Task WindowsReportLengthsOf65AreRead()
    {
        var layout = Reporter();
        var steps = new List<HidReplayStep> { Enumerate(layout) };
        Exchange(steps, Ff00(layout), [Answer(90)]);
        var (status, _) = await PollOne(steps, new FixedCaps(new(65, 65, 0)));
        Assert.Equal(90, status.Level);
    }

    [Theory]
    [InlineData(64, 65)]
    [InlineData(65, 64)]
    [InlineData(33, 33)]
    public async Task OtherReportLengthsAreNeverOpened(int input, int output)
    {
        var (status, text) = await PollOne([Enumerate(Reporter())], new FixedCaps(new(input, output, 0)));
        Assert.Equal(("asus:rog-delta-s-wireless", (int?)null), (status.Key, status.Level));
        Assert.Contains($"  ROG Delta S Wireless ff00:0001 input={input} output={output}: not 65-byte reports; skipped", text);
    }

    // The same PC has an ASUS ROG STRIX SCOPE II keyboard (0B05:1AB3); its layout here is a near miss
    // with the Delta S's own FF00:0001 collection.
    private static HidDeviceInfo[] StrixScopeIi() =>
        [Info(0x1ab3, 1, 0xff00, 1, @"\\?\hid#vid_0b05&pid_1ab3&mi_01#8&kb&0&0001#{guid}", "ROG STRIX SCOPE II"),
         Info(0x1ab3, 2, 0xff01, 1, @"\\?\hid#vid_0b05&pid_1ab3&mi_02#8&kb&0&0002#{guid}", "ROG STRIX SCOPE II")];
    private static HidDeviceInfo DeltaIiFf00() => Info(0x1afa, 3, 0xff00, 1, @"\\?\hid#vid_0b05&pid_1afa&mi_03&col04#8&d2&0&0004#{guid}", "ROG DELTA II (2.4GHz)");

    [Fact]
    public async Task StrixScopeIiDeltaIiAndNeighbouringPidsAloneGetNoDeltaSFrame()
    {
        var deltaIi = DeltaIiFf00();
        var steps = new List<HidReplayStep>
        {
            Enumerate([.. StrixScopeIi(), deltaIi, Col(4, 0xff00, 1, pid: 0x1a30, instance: "a"), Col(4, 0xff00, 1, pid: 0x1a32, instance: "b")]),
            // the Delta II gets only its own CC 12 07 / CC 12 08 exchange
            Open(deltaIi, "d2"), Read(64, 1, id: "d2"),
            Write(Packet(64, 0xcc, 0x12, 7), "d2"), Read(64, 300, Packet(64, 0xcc, 0x12, 7, 0, 0, 5, 50), "d2"),
            Write(Packet(64, 0xcc, 0x12, 8), "d2"), Read(64, 300, Packet(64, 0xcc, 0x12, 8, 0, 0, 0), "d2"),
            Close("d2")
        };
        var test = new AsusTestTransport(steps); var provider = test.Provider();
        var status = Assert.Single(await provider.PollAsync());
        test.Complete();
        Assert.Equal(("asus:rog-delta-ii", 50), (status.Key, status.Level));
        Assert.DoesNotContain("Delta S", string.Join("\n", provider.Diagnostics));
    }

    [Fact]
    public async Task DeltaSNextToTheStrixScopeIiAndADeltaIiKeepsItsOwnIcon()
    {
        var deltaIi = DeltaIiFf00(); var layout = Reporter();
        var steps = new List<HidReplayStep>
        {
            Enumerate([.. StrixScopeIi(), deltaIi, .. layout]),
            Open(deltaIi, "d2"), Read(64, 1, id: "d2"),
            Write(Packet(64, 0xcc, 0x12, 7), "d2"), Read(64, 300, Packet(64, 0xcc, 0x12, 7, 0, 0, 5, 50), "d2"),
            Write(Packet(64, 0xcc, 0x12, 8), "d2"), Read(64, 300, Packet(64, 0xcc, 0x12, 8, 0, 0, 1), "d2"),
            Close("d2")
        };
        Exchange(steps, Ff00(layout), [Answer(33)]);
        var test = new AsusTestTransport(steps);
        var result = (await test.Provider().PollAsync()).ToDictionary(status => status.Key);
        test.Complete();
        Assert.Equal(2, result.Count);
        Assert.Equal((50, true, true), (result["asus:rog-delta-ii"].Level, result["asus:rog-delta-ii"].Charging, result["asus:rog-delta-ii"].ChargingKnown));
        Assert.Equal((33, false, false), (result["asus:rog-delta-s-wireless"].Level, result["asus:rog-delta-s-wireless"].Charging, result["asus:rog-delta-s-wireless"].ChargingKnown));
    }

    [Fact]
    public async Task ThreeFailedWritesInARowLeaveTheReceiverAloneFor300Seconds()
    {
        var layout = Reporter(); var ff00 = Ff00(layout);
        var steps = new List<HidReplayStep>();
        steps.Add(Enumerate(layout)); FailedWrite(steps, ff00);                 // t=0
        steps.Add(Enumerate(layout)); FailedWrite(steps, ff00, throws: false);  // t=15
        steps.Add(Enumerate(layout)); FailedWrite(steps, ff00);                 // t=30: third in a row
        steps.Add(Enumerate(layout));                                           // t=45: not opened
        steps.Add(Enumerate(layout));                                           // t=329: still not
        steps.Add(Enumerate(layout)); Exchange(steps, ff00, [Answer(50)]);      // t=330: asked once more
        var test = new AsusTestTransport(steps); var provider = test.Provider();
        var diagnostics = new List<string>();
        async Task<DeviceStatus> At(long seconds)
        {
            test.Clock.Milliseconds = seconds * 1000;
            var status = Assert.Single(await provider.PollAsync());
            diagnostics.Add(string.Join("\n", provider.Diagnostics));
            return status;
        }
        Assert.Null((await At(0)).Level);
        Assert.Null((await At(15)).Level);
        Assert.Null((await At(30)).Level);
        var skipped = await At(45);
        Assert.Equal(("asus:rog-delta-s-wireless", (int?)null, true), (skipped.Key, skipped.Level, skipped.Online));
        Assert.Null((await At(329)).Level);
        Assert.Equal(50, (await At(330)).Level);
        test.Complete();
        Assert.Contains("    write failed: timed out", diagnostics[0]);
        Assert.Contains("    write failed: returned -1 of 65 bytes", diagnostics[1]);
        Assert.Contains("    3 writes in a row failed: not asking this receiver for 300 s", diagnostics[2]);
        Assert.DoesNotContain("writes in a row failed", diagnostics[1]);
        Assert.Contains("    not asking: the last 3 writes failed; next try in 285 s (replugging the receiver helps)", diagnostics[3]);
        Assert.Contains("[ASUS] ROG Delta S Wireless pid=1a31 usage=ff00:0001", diagnostics[3]);
    }

    [Fact]
    public async Task AWriteThatGetsThroughResetsTheFailureCount()
    {
        var layout = Reporter(); var ff00 = Ff00(layout);
        var steps = new List<HidReplayStep>();
        steps.Add(Enumerate(layout)); FailedWrite(steps, ff00);
        steps.Add(Enumerate(layout)); FailedWrite(steps, ff00);
        steps.Add(Enumerate(layout)); Exchange(steps, ff00, Silent);   // the write goes through: no answer is no hang
        steps.Add(Enumerate(layout)); FailedWrite(steps, ff00);
        steps.Add(Enumerate(layout)); FailedWrite(steps, ff00);
        steps.Add(Enumerate(layout)); Exchange(steps, ff00, [Answer(70)]);
        var test = new AsusTestTransport(steps); var provider = test.Provider();
        DeviceStatus? last = null;
        for (int poll = 0; poll < 6; poll++) { test.Clock.Milliseconds = poll * 15_000L; last = Assert.Single(await provider.PollAsync()); }
        test.Complete();
        Assert.Equal(70, last!.Level);
    }

    [Fact]
    public async Task AReplugStartsWithoutTheFailedWrites()
    {
        var layout = Reporter(); var ff00 = Ff00(layout);
        var steps = new List<HidReplayStep>();
        for (int i = 0; i < 3; i++) { steps.Add(Enumerate(layout)); FailedWrite(steps, ff00); }
        steps.Add(Enumerate());                                           // unplugged
        steps.Add(Enumerate(layout)); Exchange(steps, ff00, [Answer(64)]); // back: asked at once
        var test = new AsusTestTransport(steps); var provider = test.Provider();
        for (int poll = 0; poll < 3; poll++) { test.Clock.Milliseconds = poll * 15_000L; Assert.Single(await provider.PollAsync()); }
        test.Clock.Milliseconds = 45_000; Assert.Empty(await provider.PollAsync());
        test.Clock.Milliseconds = 60_000;
        Assert.Equal(64, Assert.Single(await provider.PollAsync()).Level);
        test.Complete();
    }

    [Fact]
    public async Task OnlyThe1207QueryIsEverSentAndChargingIsNeverKnown()
    {
        var layout = Reporter(); var ff00 = Ff00(layout);
        var steps = new List<HidReplayStep>();
        // a level, the same answer on the cable (no charging signal), FF AA, FE, a failed write, silence
        foreach (var reads in new[] { new byte[]?[] { Answer(80) }, [Answer(80)], [HeadsetOff()], [Answer(0xfe)], Silent })
        { steps.Add(Enumerate(layout)); Exchange(steps, ff00, reads); }
        steps.Add(Enumerate(layout)); FailedWrite(steps, ff00);
        Assert.All(steps.Where(step => step.Operation is HidReplayOperation.Write or HidReplayOperation.SendFeatureReport or HidReplayOperation.SetOutputReport),
            step => Assert.Equal(AsusProvider.DeltaSRequest(), step.Request));
        var test = new AsusTestTransport(steps); var provider = test.Provider();
        var seen = new List<DeviceStatus>();
        for (int poll = 0; poll < 6; poll++) { test.Clock.Milliseconds = poll * 15_000L; seen.Add(Assert.Single(await provider.PollAsync())); }
        test.Complete();
        Assert.Equal(new int?[] { 80, 80, null, null, null, null }, seen.Select(status => status.Level));
        Assert.All(seen, status => Assert.Equal((false, false, false), (status.Charging, status.ChargingKnown, status.Full)));
    }

    [Fact]
    public void ParserReadsByte5OfTheDataWithOrWithoutTheReportId()
    {
        var frame = Answer(42); frame[4] = 0x63; frame[6] = 0x64;
        Assert.Equal(new AsusProvider.DeltaSReply(false, 42), AsusProvider.ParseDeltaSReply(frame));
        Assert.Equal(new AsusProvider.DeltaSReply(false, 42), AsusProvider.ParseDeltaSReply([0, .. frame]));
        Assert.Equal(new AsusProvider.DeltaSReply(false, 1), AsusProvider.ParseDeltaSReply(Answer(1)));
        Assert.Equal(new AsusProvider.DeltaSReply(false, 100), AsusProvider.ParseDeltaSReply(Answer(100)));
        Assert.Equal(new AsusProvider.DeltaSReply(false, null), AsusProvider.ParseDeltaSReply(Answer(0)));
        Assert.Equal(new AsusProvider.DeltaSReply(false, null), AsusProvider.ParseDeltaSReply([0x12, 7, 0, 0, 5])); // echo without the level byte
        Assert.Equal(new AsusProvider.DeltaSReply(true, null), AsusProvider.ParseDeltaSReply(HeadsetOff()));
        Assert.Equal(new AsusProvider.DeltaSReply(true, null), AsusProvider.ParseDeltaSReply(HeadsetOff(reportId: true)));
        Assert.Null(AsusProvider.ParseDeltaSReply(Packet(64, 0xcc, 0x12, 7, 0, 0, 5, 42))); // a Delta II frame
        Assert.Null(AsusProvider.ParseDeltaSReply(Packet(64, 0x12, 8, 0, 0, 1)));          // another field
        Assert.Null(AsusProvider.ParseDeltaSReply([]));
    }
}
