using System.Globalization;
using HaloBattery.Core.Abstractions;
using HaloBattery.Core.Providers.Vendors;
using HaloBattery.Core.Transport;
using HaloBattery.Tests.Golden;
using static HaloBattery.Tests.AsusTestWire;

namespace HaloBattery.Tests;

/// <summary>
/// #963 test build 2: every poll's Diagnostics keep the ROG Delta S receiver's last 12 exchanges
/// (clock time, open, drained frames, write result and time, every frame received, outcome, exchange
/// and poll time), newest last, and say when the receiver was missing from the vendor's HID list.
/// The reporter's test build 1 answer was 12 07 with level byte 0 (12 07 00 00 00 00 ...). Strict
/// replays: the level behaviour and the single 00 12 07 request are unchanged.
/// </summary>
public sealed class Device963RogDeltaSHistoryTests
{
    private const string Header = "    recent exchanges (newest last):";
    private static readonly byte[] Request = [0, 0x12, 7, .. new byte[62]];
    // The reporter's answer from test build 1: 12 07, then zeros (level byte 0).
    private static byte[] ReporterAnswer() => Packet(64, 0x12, 7);
    private static byte[] Answer(int level) => Packet(64, 0x12, 7, 0, 0, 5, (byte)level);
    private static byte[] HeadsetOff() => Packet(64, 0xff, 0xaa);

    private static HidDeviceInfo[] Receiver(string instance = "ds") =>
    [
        Info(0x1a31, 3, 0x000c, 1, $@"\\?\hid#vid_0b05&pid_1a31&mi_03#8&{instance}&0&0003#{{guid}}", "ROG DELTA S WIRELESS"),
        Info(0x1a31, 4, 0xff00, 1, $@"\\?\hid#vid_0b05&pid_1a31&mi_04#8&{instance}&0&0004#{{guid}}", "ROG DELTA S WIRELESS")
    ];

    private static void Exchange(List<HidReplayStep> steps, HidDeviceInfo[] layout, params byte[]?[] reads)
    {
        steps.Add(Enumerate(layout)); steps.Add(Open(layout[1], "ds")); steps.Add(Read(65, 1, id: "ds"));
        steps.Add(Write(Request, "ds")); foreach (var r in reads) steps.Add(Read(65, 300, r, "ds")); steps.Add(Close("ds"));
    }
    private static void FailedWrite(List<HidReplayStep> steps, HidDeviceInfo[] layout)
    {
        steps.Add(Enumerate(layout)); steps.Add(Open(layout[1], "ds")); steps.Add(Read(65, 1, id: "ds"));
        steps.Add(new HidReplayStep(HidReplayOperation.Write) { DeviceId = "ds", Request = Request, Failure = new IOException("timed out") });
        steps.Add(Close("ds"));
    }

    /// <summary>Local clock time of the test clock (1000 s after the epoch plus the poll's start).</summary>
    private static string At(long seconds) =>
        DateTimeOffset.FromUnixTimeMilliseconds((1000 + seconds) * 1000).ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    private static string[] History(string diagnostics)
    {
        var lines = diagnostics.Split('\n');
        int at = Array.IndexOf(lines, Header);
        Assert.True(at >= 0, "no history header in:\n" + diagnostics);
        return lines.Skip(at + 1).TakeWhile(line => line.StartsWith("      ", StringComparison.Ordinal)).Select(line => line[6..]).ToArray();
    }

    // Each write takes 4 ms and each 300 ms read 20 ms on the test clock, so the times are exact.
    private sealed class Timed(AsusTestTransport inner) : IHidTransport
    {
        public Action? AfterWaitedRead { get; set; }
        private AsusTestClock Clock => inner.Clock;
        public AsusProvider Provider() => new(this, inner.Clock);
        public IReadOnlyList<HidDeviceInfo> Enumerate(ushort vendorId = 0, ushort productId = 0) => inner.Enumerate(vendorId, productId);
        public IHidDevice OpenPath(byte[] path) => new Device(inner.OpenPath(path), this);
        private sealed class Device(IHidDevice device, Timed owner) : IHidDevice
        {
            public int Write(ReadOnlySpan<byte> report) { owner.Clock.Milliseconds += 4; return device.Write(report); }
            public int SendFeatureReport(ReadOnlySpan<byte> report) => device.SendFeatureReport(report);
            public byte[] GetFeatureReport(byte id, int length) => device.GetFeatureReport(id, length);
            public byte[] Read(int length, int timeoutMilliseconds)
            {
                var result = device.Read(length, timeoutMilliseconds);
                if (timeoutMilliseconds == 300) { owner.Clock.Milliseconds += 20; owner.AfterWaitedRead?.Invoke(); }
                return result;
            }
            public void SetNonBlocking(bool value) => device.SetNonBlocking(value);
            public byte[]? GetReportDescriptor(int maximumLength = 4096) => device.GetReportDescriptor(maximumLength);
            public HidReportLengths? GetReportLengths() => device.GetReportLengths();
            public void Dispose() => device.Dispose();
        }
    }

    private static async Task<List<(DeviceStatus? Status, string Diagnostics)>> Run(List<HidReplayStep> steps, int polls, Action<Timed>? setup = null)
    {
        var test = new AsusTestTransport(steps); var timed = new Timed(test); setup?.Invoke(timed);
        var provider = timed.Provider(); var seen = new List<(DeviceStatus?, string)>();
        for (int poll = 0; poll < polls; poll++)
        {
            test.Clock.Milliseconds = poll * 15_000L;
            var result = await provider.PollAsync();
            seen.Add((result.SingleOrDefault(), string.Join("\n", provider.Diagnostics)));
        }
        test.Complete();
        return seen;
    }

    [Fact]
    public async Task ThreeReporterAnswersThenFfAaThenAFailedWriteShowNewestLastWithTheirOutcomes()
    {
        var layout = Receiver(); var steps = new List<HidReplayStep>();
        for (int i = 0; i < 3; i++) Exchange(steps, layout, ReporterAnswer());
        Exchange(steps, layout, HeadsetOff());
        FailedWrite(steps, layout);
        var seen = await Run(steps, 5);
        Assert.All(seen, poll => Assert.Equal(("asus:rog-delta-s-wireless", (int?)null, true), (poll.Status!.Key, poll.Status.Level, poll.Status.Online)));
        string zero = "read 12 07 00 00 00 00 00 00 ... (56 zero bytes)";
        Assert.Equal(new[]
        {
            $"{At(0)} open ok; drained 0; write 65 bytes in 4 ms; {zero}; outcome 0 = no level; 24 ms (asus poll 24 ms)",
            $"{At(15)} open ok; drained 0; write 65 bytes in 4 ms; {zero}; outcome 0 = no level; 24 ms (asus poll 24 ms)",
            $"{At(30)} open ok; drained 0; write 65 bytes in 4 ms; {zero}; outcome 0 = no level; 24 ms (asus poll 24 ms)",
            $"{At(45)} open ok; drained 0; write 65 bytes in 4 ms; read ff aa 00 00 00 00 00 00 ... (56 zero bytes); outcome FF AA headset off; 24 ms (asus poll 24 ms)",
            $"{At(60)} open ok; drained 0; write failed (timed out) in 4 ms; outcome write failed; 4 ms (asus poll 4 ms)",
        }, History(seen[4].Diagnostics));
        // the first poll already prints its own exchange; the existing per-poll lines stay
        Assert.Single(History(seen[0].Diagnostics));
        Assert.Contains("    battery reply: 12 07 00 00 00 00 00 00 00 00 00 00 00 00 00 00", seen[0].Diagnostics);
        Assert.Contains("    no level (FE: the headset hasn't reported yet; 0 or above 100: none)", seen[0].Diagnostics);
        Assert.Contains("    exchange 24 ms; asus poll 24 ms so far", seen[0].Diagnostics);
        Assert.Contains("    FF AA: headset off", seen[3].Diagnostics);
        Assert.Contains("    write failed: timed out", seen[4].Diagnostics);
        Assert.Contains("    exchange 4 ms; asus poll 4 ms so far", seen[4].Diagnostics);
    }

    [Fact]
    public async Task FeEventFramesSilenceAndAnOutOfRangeByteEachGetTheirOwnOutcome()
    {
        var layout = Receiver(); var steps = new List<HidReplayStep>();
        Exchange(steps, layout, Answer(0xfe));
        Exchange(steps, layout, Packet(64, 0x02, 0x01, 0x05), null, Answer(0x4b));
        Exchange(steps, layout, null, null, null, null);
        Exchange(steps, layout, Answer(0xc8));
        var seen = await Run(steps, 4);
        Assert.Equal(new int?[] { null, 75, null, null }, seen.Select(poll => poll.Status!.Level));
        var history = History(seen[3].Diagnostics);
        Assert.Equal(4, history.Length);
        Assert.EndsWith("read 12 07 00 00 05 fe 00 00 ... (56 zero bytes); outcome FE = not reported yet; 24 ms (asus poll 24 ms)", history[0]);
        Assert.EndsWith("read 02 01 05 00 00 00 00 00 ... (56 zero bytes) (event frame); read 12 07 00 00 05 4b 00 00 ... (56 zero bytes); 1 silent read; outcome level 75; 64 ms (asus poll 64 ms)", history[1]);
        Assert.EndsWith("write 65 bytes in 4 ms; 4 silent reads; outcome no answer; 84 ms (asus poll 84 ms)", history[2]);
        Assert.EndsWith("outcome C8 = no level (above 100); 24 ms (asus poll 24 ms)", history[3]);
    }

    [Fact]
    public void OutcomeLabelsForZeroFeAndALevelDiffer()
    {
        Assert.Equal("0 = no level", AsusProvider.DeltaSOutcome(new(false, null), 0));
        Assert.Equal("FE = not reported yet", AsusProvider.DeltaSOutcome(new(false, null), 0xfe));
        Assert.Equal("level 1", AsusProvider.DeltaSOutcome(new(false, 1), 1));
        Assert.Equal("FF AA headset off", AsusProvider.DeltaSOutcome(new(true, null), -1));
        Assert.Equal("12 07 00 00 00 00 00 00 ... (56 zero bytes)", AsusProvider.DeltaSFrame(ReporterAnswer()));
        Assert.Equal("00 12 07 00 00 00 00 00 ... (57 zero bytes)", AsusProvider.DeltaSFrame([0, .. ReporterAnswer()]));
        Assert.Equal("12 07 00 00 00 05 4b 00 00 01", AsusProvider.DeltaSFrame([0x12, 7, 0, 0, 0, 5, 0x4b, 0, 0, 1]));
    }

    [Fact]
    public async Task ThirteenPollsKeepOnlyTheLastTwelve()
    {
        var layout = Receiver(); var steps = new List<HidReplayStep>();
        for (int level = 1; level <= 13; level++) Exchange(steps, layout, Answer(level));
        var seen = await Run(steps, 13);
        var history = History(seen[12].Diagnostics);
        Assert.Equal(12, history.Length);
        Assert.StartsWith(At(15) + " ", history[0]);
        Assert.Contains("outcome level 2;", history[0]);
        Assert.Contains("outcome level 13;", history[11]);
        Assert.DoesNotContain(seen[12].Diagnostics.Split('\n'), line => line.Contains("outcome level 1;", StringComparison.Ordinal));
        Assert.Equal(11, History(seen[10].Diagnostics).Length);
    }

    [Fact]
    public async Task UnplugClearsTheHistoryAndTheNextFilesSayWhenTheReceiverWasMissing()
    {
        var layout = Receiver(); var steps = new List<HidReplayStep>();
        Exchange(steps, layout, ReporterAnswer());
        Exchange(steps, layout, ReporterAnswer());
        steps.Add(Enumerate());                              // t=30: not in the HID list
        steps.Add(Enumerate());                              // t=45: still not
        Exchange(steps, layout, Answer(60));                 // t=60: back
        var seen = await Run(steps, 5);
        Assert.Equal(2, History(seen[1].Diagnostics).Length);
        Assert.Null(seen[2].Status);
        Assert.Contains($"[ASUS] ROG Delta S Wireless: 0b05:1a31 not in this poll's HID list (missing since {At(30)}); no icon until it is listed again", seen[2].Diagnostics);
        Assert.Contains($"(missing since {At(30)})", seen[3].Diagnostics);
        Assert.DoesNotContain(Header, seen[2].Diagnostics);
        var history = History(seen[4].Diagnostics);
        Assert.Contains("outcome level 60;", Assert.Single(history));
        Assert.Contains($"    receiver last missing from the HID list: {At(30)} to {At(60)} (its icon was gone and its exchanges were cleared)", seen[4].Diagnostics);
        Assert.Equal(60, seen[4].Status!.Level);
    }

    [Fact]
    public async Task AReceiverNeverSeenInThisSessionGetsNoMissingLine()
    {
        var seen = await Run([Enumerate()], 1);
        Assert.Null(seen[0].Status);
        Assert.DoesNotContain("Delta S", seen[0].Diagnostics);
    }

    // Only the first FF00:0001 collection is asked (one receiver per poll), so the history belongs to
    // that receiver path: a direct swap to another receiver starts with that receiver's own exchanges.
    [Fact]
    public async Task ADirectSwapToAnotherReceiverStartsItsOwnHistory()
    {
        var a = Receiver("a"); var b = Receiver("b"); var steps = new List<HidReplayStep>();
        Exchange(steps, a, Answer(40));
        Exchange(steps, a, Answer(41));
        Exchange(steps, b, Answer(90));                      // A gone and B present in one poll
        var seen = await Run(steps, 3);
        Assert.Equal(2, History(seen[1].Diagnostics).Length);
        Assert.Contains("outcome level 90;", Assert.Single(History(seen[2].Diagnostics)));
        Assert.DoesNotContain("receiver last missing", seen[2].Diagnostics);
    }

    [Fact]
    public async Task APollCutShortMidExchangeIsRecordedAndTheNextPollShowsIt()
    {
        var layout = Receiver(); var steps = new List<HidReplayStep>();
        Exchange(steps, layout, ReporterAnswer());           // cancelled right after this read returns
        Exchange(steps, layout, ReporterAnswer());
        var test = new AsusTestTransport(steps); var timed = new Timed(test); var provider = timed.Provider();
        using var stop = new CancellationTokenSource();
        timed.AfterWaitedRead = () => { stop.Cancel(); timed.AfterWaitedRead = null; };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.PollAsync(stop.Token));
        test.Clock.Milliseconds = 15_000;
        var status = Assert.Single(await provider.PollAsync());
        test.Complete();
        Assert.Equal(("asus:rog-delta-s-wireless", (int?)null, true), (status.Key, status.Level, status.Online));
        var history = History(string.Join("\n", provider.Diagnostics));
        Assert.Equal(2, history.Length);
        Assert.Equal($"{At(0)} open ok; drained 0; write 65 bytes in 4 ms; outcome poll cut short after 24 ms; 24 ms (asus poll 24 ms)", history[0]);
        Assert.Contains("outcome 0 = no level;", history[1]);
    }

    [Fact]
    public async Task BackingOffIsAnEntryWithoutAnOpen()
    {
        var layout = Receiver(); var steps = new List<HidReplayStep>();
        for (int i = 0; i < 3; i++) FailedWrite(steps, layout);
        steps.Add(Enumerate(layout));                        // t=45: left alone
        var seen = await Run(steps, 4);
        var history = History(seen[3].Diagnostics);
        Assert.Equal(4, history.Length);
        Assert.EndsWith("outcome write failed (3 in a row: backing off 300 s); 4 ms (asus poll 4 ms)", history[2]);
        Assert.Equal($"{At(45)} outcome backing off (3 writes failed; next try in 285 s); 0 ms (asus poll 0 ms)", history[3]);
    }
}
