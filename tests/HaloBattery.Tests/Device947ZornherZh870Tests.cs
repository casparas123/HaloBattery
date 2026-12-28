using System.Text;
using HaloBattery.Core.Abstractions;
using HaloBattery.Core.Presentation;
using HaloBattery.Core.Providers;
using HaloBattery.Core.Providers.Generic;
using HaloBattery.Core.Providers.Vendors;
using HaloBattery.Core.Scheduling;
using HaloBattery.Core.Transport;
using NSubstitute;

namespace HaloBattery.Tests;

/// <summary>ZORNHER ZH870 on its 2.4 GHz receiver (#947): 05AC:024F "ZH870 2.4G Wireless Receiver", the reporter's
/// layout (if0 0001:0006, if1 0001:0002, if2 0001:000E/0001:0006/FFFF:0001/000C:0001/0001:0080, if3 FF60:0061,
/// if4 FF59:0061). Unverified: the reader sends the GS3104T-PRO's read-only device-info request (00 AA 10 18 + zeros,
/// 33 bytes) on interface 3 FF60:0061 only, and only after typing on that receiver's keyboard.</summary>
public sealed class Device947ZornherZh870Tests
{
    private const string Product = "ZH870 2.4G Wireless Receiver";
    private const string Guid = "#{4d1e55b2-f16f-11cf-88cb-001111000030}";

    /// <summary>A Windows-shaped HID path: each interface has its own device instance.</summary>
    private static string PathOf(string unit, int iface, int col = 0) =>
        $@"\\?\hid#vid_05ac&pid_024f&mi_{iface:00}{(col == 0 ? "" : $"&col{col:00}")}#8&{unit}{iface}&0&0000{Guid}";

    private static HidDeviceInfo Entry(string unit, int iface, int col, ushort page, ushort usage, string product = Product, ushort vid = 0x05AC, ushort pid = 0x024F) =>
        ScriptedHidTransport.Info(PathOf(unit, iface, col), vid, pid, page, usage, iface, product);

    /// <summary>The reporter's collection list (#947 Diagnostics), in that order.</summary>
    private static HidDeviceInfo[] ReporterLayout(string product = Product, string unit = "2c3f4e1") =>
    [
        Entry(unit, 0, 0, 0x0001, 0x0006, product),
        Entry(unit, 1, 0, 0x0001, 0x0002, product),
        Entry(unit, 2, 1, 0x0001, 0x000E, product), Entry(unit, 2, 2, 0x0001, 0x0006, product), Entry(unit, 2, 3, 0xFFFF, 0x0001, product),
        Entry(unit, 2, 4, 0x000C, 0x0001, product), Entry(unit, 2, 5, 0x0001, 0x0080, product),
        Entry(unit, 3, 0, 0xFF60, 0x0061, product),
        Entry(unit, 4, 0, 0xFF59, 0x0061, product)
    ];

    private static string If3(string unit = "2c3f4e1") => PathOf(unit, 3);
    private static string If4(string unit = "2c3f4e1") => PathOf(unit, 4);
    private static string[] Keyboards(string unit = "2c3f4e1") => [PathOf(unit, 0), PathOf(unit, 2, 2)];

    /// <summary>A 32-byte reply in the GS3104T-PRO capture's shape with byte 25 = 0x40 (64 %) and byte 26 = charge.</summary>
    private static byte[] Reply(byte level = 0x40, byte charge = 0x00) =>
    [
        0x55, 0x10, 0x18, 0x00, 0x00, 0x00, 0x00, 0x00, 0x40, 0x00, 0x00, 0x0C, 0xAC, 0x05, 0x4F, 0x02,
        0x08, 0x01, 0xFF, 0xFF, 0x06, 0x00, 0x01, 0x00, 0x02, level, charge, 0x00, 0x00, 0x00, 0x00, 0x00
    ];

    private static readonly byte[] WireRequest =
    [
        0x00, 0xAA, 0x10, 0x18, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00
    ];

    private sealed class Rig
    {
        public readonly ReceiverClock Clock = new();
        public readonly ScriptedHidTransport Hid;
        public readonly List<MchoseFakeActivity> Gates = [];
        public bool Active = true;
        public readonly ZornherZh870Provider Provider;
        public Rig(params HidDeviceInfo[] layout)
        {
            Hid = new ScriptedHidTransport(layout) { Clock = Clock };
            Provider = new ZornherZh870Provider(Hid, Clock, () => { var gate = new MchoseFakeActivity { IsActive = Active }; Gates.Add(gate); return gate; });
        }
        public ScriptedHidDevice Answer(params byte[][] replies) { var device = new ScriptedHidDevice(replies); Hid.Next.Enqueue(device); return device; }
    }

    private static string Text(byte[] path) => Encoding.ASCII.GetString(path);

    [Fact]
    public async Task TheReportersLayoutIsAskedOnInterface3Ff60OnlyAndReads64Percent()
    {
        var rig = new Rig(ReporterLayout());
        var device = rig.Answer(Reply());

        var status = Assert.Single(await rig.Provider.PollAsync());

        Assert.Equal([If3()], rig.Hid.Opened);
        Assert.Equal(WireRequest, Assert.Single(device.Writes));
        Assert.Empty(device.Features);
        Assert.All(device.ReadCalls, call => Assert.Equal((32, 100), call));
        Assert.Equal(("zornher_zh870:024f", "ZORNHER ZH870", (int?)64, false, true, true), (status.Key, status.Name, status.Level, status.Charging, status.ChargingKnown, status.Online));
        Assert.Equal(("keyboard", "2.4 GHz receiver", "zornher_zh870", false), (status.Kind, status.Via, status.Source, status.PollingPaused));
        var gate = Assert.Single(rig.Gates);
        Assert.Equal(Keyboards(), gate.Configured.Select(Text));
        Assert.Equal([300d], gate.Held);
        Assert.Contains(rig.Provider.Diagnostics, line => line == "[zornher_zh870] sent 00aa10180000000000000000 (33 bytes)");
        Assert.Contains(rig.Provider.Diagnostics, line => line == "[zornher_zh870] reply 55101800000000004000000c (32 bytes)");
        Assert.Contains(rig.Provider.Diagnostics, line => line == "[zornher_zh870] read: 64%");
    }

    [Fact]
    public async Task AReplyWithALeadingReportIdIsReadTheSame()
    {
        var rig = new Rig(ReporterLayout());
        rig.Answer([0x00, .. Reply()]);
        Assert.Equal(64, Assert.Single(await rig.Provider.PollAsync()).Level);
    }

    [Theory]
    [InlineData(0x00, false, true)]   // on battery (the GS3104T capture)
    [InlineData(0x01, true, true)]    // full on the cable
    [InlineData(0x02, true, true)]    // charging
    [InlineData(0x03, false, false)]  // undocumented: unknown, not "not charging"
    [InlineData(0xFF, false, false)]
    public async Task ChargeByte26FollowsTheGs3104tRuleAndAnUndocumentedValueStaysUnknown(byte charge, bool charging, bool known)
    {
        Assert.Equal((64, charging, known), ZornherZh870Provider.Parse(Reply(0x40, charge)));
        var rig = new Rig(ReporterLayout());
        rig.Answer(Reply(0x40, charge));
        var status = Assert.Single(await rig.Provider.PollAsync());
        Assert.Equal(((int?)64, charging, known), (status.Level, status.Charging, status.ChargingKnown));
    }

    private static byte[][] NotALevel(string what) => what switch
    {
        "silence" => [],
        "short" => [Reply()[..26]],
        "other command" => [[0x55, 0x11, .. Reply()[2..]]],
        "not a 55 frame" => [[0xAA, .. Reply()[1..]]],
        "level 0" => [Reply(0x00)],
        "level 101" => [Reply(0x65)],
        _ => throw new ArgumentOutOfRangeException(nameof(what))
    };

    [Theory]
    [InlineData("silence")]
    [InlineData("short")]
    [InlineData("other command")]
    [InlineData("not a 55 frame")]
    [InlineData("level 0")]
    [InlineData("level 101")]
    public async Task SilenceAShortReplyOrAnotherCommandGivesNoLevel(string what)
    {
        var rig = new Rig(ReporterLayout());
        var device = rig.Answer(NotALevel(what));
        var status = Assert.Single(await rig.Provider.PollAsync());
        Assert.Equal(((int?)null, false, false), (status.Level, status.Online, status.PollingPaused));
        Assert.Single(device.Writes);
        Assert.Empty(rig.Gates[0].Held);
        Assert.Contains(rig.Provider.Diagnostics, line => line == "[zornher_zh870] no reply of the expected shape within 750 ms");
        // the next poll inside 30 s doesn't ask again
        rig.Clock.Now += 29;
        Assert.Null(Assert.Single(await rig.Provider.PollAsync()).Level);
        Assert.Single(rig.Hid.Opened);
    }

    [Fact]
    public async Task TheLevelIsByte25NotItsNeighbours()
    {
        // byte 24 is 0x02 and byte 26 is 0x00 in this frame: a reader one byte off gets 2 % or nothing
        var frame = Reply(0x40); Assert.Equal(0x02, frame[24]); Assert.Equal(0x00, frame[26]);
        Assert.Equal(64, ZornherZh870Provider.Parse(frame)?.Level);
        var rig = new Rig(ReporterLayout());
        rig.Answer(frame);
        Assert.Equal(64, Assert.Single(await rig.Provider.PollAsync()).Level);
    }

    [Fact]
    public async Task WithoutRecentTypingNothingIsAskedAndTheRowIsPaused()
    {
        var rig = new Rig(ReporterLayout()) { Active = false };
        var status = Assert.Single(await rig.Provider.PollAsync());
        Assert.Empty(rig.Hid.Opened);
        Assert.Equal(("zornher_zh870:024f", (int?)null, false, true, false), (status.Key, status.Level, status.Online, status.PollingPaused, status.ChargingKnown));
        var gate = Assert.Single(rig.Gates);
        Assert.Equal(1, gate.Starts); Assert.True(gate.Closes > 0);
        Assert.Contains(rig.Provider.Diagnostics, line => line == "  queries paused: waiting for keyboard activity");
    }

    [Fact]
    public async Task TheLastLevelIsHeldAsAPausedRowWhileNobodyTypesAndIsNotAskedAgain()
    {
        var rig = new Rig(ReporterLayout());
        rig.Answer(Reply(0x40, 0x02));
        Assert.Equal(64, Assert.Single(await rig.Provider.PollAsync()).Level);
        rig.Gates[0].IsActive = false;
        rig.Clock.Now += 400;
        var held = Assert.Single(await rig.Provider.PollAsync());
        Assert.Equal(((int?)64, false, true, false, false), (held.Level, held.Online, held.PollingPaused, held.Charging, held.ChargingKnown));
        Assert.Single(rig.Hid.Opened);
    }

    [Fact]
    public async Task WhileTypingAnAnswerIsReusedFor300SecondsThenAskedAgain()
    {
        var rig = new Rig(ReporterLayout());
        rig.Answer(Reply(0x40));
        await rig.Provider.PollAsync();
        rig.Clock.Now += 299;
        var cached = Assert.Single(await rig.Provider.PollAsync());
        Assert.Equal((64, true), (cached.Level, cached.Online));
        Assert.Single(rig.Hid.Opened);
        rig.Clock.Now += 2;
        rig.Answer(Reply(0x3F));
        Assert.Equal(63, Assert.Single(await rig.Provider.PollAsync()).Level);
        Assert.Equal(2, rig.Hid.Opened.Count);
    }

    /// <summary>The real activity gate: nothing is asked until a key on this receiver's own keyboard collection (Raw
    /// Input names it with the keyboard class GUID); a key on another keyboard doesn't count; 10 s after the key the
    /// receiver is left alone again.</summary>
    [Fact]
    public async Task AKeyOnTheReceiversOwnKeyboardLetsTheQuestionThrough()
    {
        var clock = new ReceiverClock();
        var hid = new ScriptedHidTransport(ReporterLayout()) { Clock = clock };
        var listener = new Listener();
        using var provider = new ZornherZh870Provider(hid, clock, () => new KeyboardActivityGate(() => clock.Now, listener));

        Assert.True(Assert.Single(await provider.PollAsync()).PollingPaused);
        listener.Observe!(1, @"\\?\HID#VID_046D&PID_C31C&MI_00#7&aaaa&0&0000#{884b96c3-56ef-11d1-bc8c-00a0c91ec0da}");
        Assert.True(Assert.Single(await provider.PollAsync()).PollingPaused);
        Assert.Empty(hid.Opened);

        listener.Observe!(1, @"\\?\HID#VID_05AC&PID_024F&MI_00#8&2C3F4E10&0&0000#{884b96c3-56ef-11d1-bc8c-00a0c91ec0da}");
        hid.Next.Enqueue(new ScriptedHidDevice(Reply()));
        var read = Assert.Single(await provider.PollAsync());
        Assert.Equal((64, true, false), (read.Level, read.Online, read.PollingPaused));
        Assert.Equal([If3()], hid.Opened);

        clock.Now += 400; // fresh window over, and the key was long ago
        var held = Assert.Single(await provider.PollAsync());
        Assert.Equal(((int?)64, true), (held.Level, held.PollingPaused));
        Assert.Single(hid.Opened);
    }

    private sealed class Listener : IKeyboardActivityListener
    {
        public Action<int, string>? Observe;
        public bool Start(Action<int, string> observe, CancellationToken token = default) { token.ThrowIfCancellationRequested(); Observe = observe; return true; }
        public void Close() { }
        public void Dispose() { }
    }

    [Fact]
    public async Task TheWatchPublishesPausedThenAFreshReadingAfterAKey()
    {
        var rig = new Rig(ReporterLayout()) { Active = false };
        rig.Answer(Reply());
        using var cancel = new CancellationTokenSource();
        var first = new TaskCompletionSource<BackgroundDeviceUpdate>(TaskCreationOptions.RunContinuationsAsynchronously);
        var measured = new TaskCompletionSource<BackgroundDeviceUpdate>(TaskCreationOptions.RunContinuationsAsynchronously);
        var watch = rig.Provider.WatchAsync(update => { if (update.FreshKeys.Count == 0) first.TrySetResult(update); else measured.TrySetResult(update); }, cancel.Token);
        var paused = await first.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(Assert.Single(paused.Statuses).PollingPaused);
        Assert.Empty(rig.Hid.Opened);
        rig.Gates[0].IsActive = true; rig.Gates[0].Signal();
        var fresh = await measured.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(64, Assert.Single(fresh.Statuses).Level);
        Assert.Equal(["zornher_zh870:024f"], fresh.FreshKeys);
        cancel.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => watch);
        Assert.True(rig.Gates[0].Closes > 0);
    }

    /// <summary>Through the real coordinator: the paused row is never a fresh reading; after a key the answer is.</summary>
    [Fact]
    public async Task ThroughTheCoordinatorOnlyAnAnsweredRoundIsFresh()
    {
        var rig = new Rig(ReporterLayout()) { Active = false };
        rig.Answer(Reply());
        using var polling = new PollingCoordinator([new(rig.Provider)], new Seconds());
        await Until(async () => { await polling.PollOnceAsync(force: true); return polling.Snapshot.Statuses.Count == 1; });
        var paused = polling.Snapshot;
        Assert.True(Assert.Single(paused.Statuses).PollingPaused);
        Assert.DoesNotContain("zornher_zh870:024f", paused.FreshKeys);
        Assert.Empty(rig.Hid.Opened);

        rig.Gates[0].IsActive = true; rig.Gates[0].Signal();
        await Until(() => Task.FromResult(polling.Snapshot.Statuses is [{ Level: 64 }]));
        Assert.Contains("zornher_zh870:024f", polling.Snapshot.FreshKeys);
        Assert.Equal([If3()], rig.Hid.Opened);
    }

    private static async Task Until(Func<Task<bool>> condition)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!await condition().WaitAsync(deadline.Token)) await Task.Delay(5, deadline.Token);
    }

    private sealed class Seconds : TimeProvider
    {
        public long Now = 1000;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Now;
    }

    [Fact]
    public async Task TwoZh870ReceiversGetTheirOwnKeyGateAndKeyboards()
    {
        var rig = new Rig([.. ReporterLayout(unit: "aaaa"), .. ReporterLayout(unit: "bbbb")]);
        foreach (var info in rig.Hid.Devices)
            rig.Hid.Parents[Text(info.Path)] = Text(info.Path).Contains("&aaaa", StringComparison.Ordinal) ? @"USB\VID_05AC&PID_024F\5&A&0&1" : @"USB\VID_05AC&PID_024F\5&B&0&2";
        rig.Hid.ByPath[If3("aaaa")] = new ScriptedHidDevice(Reply(0x40));
        rig.Hid.ByPath[If3("bbbb")] = new ScriptedHidDevice(Reply(0x21));

        var statuses = await rig.Provider.PollAsync();

        Assert.Equal([("zornher_zh870:024f", (int?)64), ("zornher_zh870:024f:8&bbbb3&0", (int?)33)], statuses.Select(s => (s.Key, s.Level)));
        Assert.Equal([If3("aaaa"), If3("bbbb")], rig.Hid.Opened);
        Assert.Equal(2, rig.Gates.Count);
        Assert.Equal(Keyboards("aaaa"), rig.Gates[0].Configured.Select(Text));
        Assert.Equal(Keyboards("bbbb"), rig.Gates[1].Configured.Select(Text));

        // the second receiver keeps its own key and held level while only the first one's keyboard types
        rig.Gates[1].IsActive = false; rig.Clock.Now += 400;
        rig.Hid.ByPath[If3("aaaa")] = new ScriptedHidDevice(Reply(0x3F));
        statuses = await rig.Provider.PollAsync();
        Assert.Equal([("zornher_zh870:024f", (int?)63, false), ("zornher_zh870:024f:8&bbbb3&0", (int?)33, true)], statuses.Select(s => (s.Key, s.Level, s.PollingPaused)));
        Assert.Equal(3, rig.Hid.Opened.Count);
    }

    [Fact]
    public async Task TwoReceiversWindowsCantPlaceAreNotAsked()
    {
        var rig = new Rig([.. ReporterLayout(unit: "aaaa"), .. ReporterLayout(unit: "bbbb")]);
        var statuses = await rig.Provider.PollAsync();
        Assert.Equal(2, statuses.Count);
        Assert.All(statuses, s => Assert.True(s.PollingPaused));
        Assert.Empty(rig.Hid.Opened);
        Assert.Contains(rig.Provider.Diagnostics, line => line == "  Windows didn't say which keyboard collections belong to this receiver; not asking it");
    }

    [Fact]
    public async Task AZh870ReceiverWithoutItsInterface3Ff60CollectionOpensNothing()
    {
        var rig = new Rig(ReporterLayout().Where(d => Text(d.Path) != If3()).ToArray());
        Assert.Empty(await rig.Provider.PollAsync());
        Assert.Empty(rig.Hid.Opened);
        Assert.Empty(rig.Gates);
    }

    [Fact]
    public async Task NearMissCollectionsListedFirstAreNeverOpened()
    {
        HidDeviceInfo[] layout =
        [
            Entry("1111", 4, 0, 0xFF59, 0x0061),   // the notification collection
            Entry("1112", 4, 0, 0xFF60, 0x0061),   // the right page/usage on interface 4
            Entry("1113", 2, 0, 0xFF60, 0x0061),   // ... on interface 2
            Entry("1114", 3, 0, 0xFF60, 0x0001),   // interface 3, other usage
            Entry("1115", 3, 0, 0xFF61, 0x0061),   // interface 3, other page
            .. ReporterLayout()
        ];
        var rig = new Rig(layout);
        rig.Answer(Reply());
        Assert.Equal(64, Assert.Single(await rig.Provider.PollAsync()).Level);
        Assert.Equal([If3()], rig.Hid.Opened);
        Assert.DoesNotContain(If4(), rig.Hid.Opened);
    }

    [Fact]
    public async Task TheProductMarkerMatchesInAnyCaseAfterTrimming()
    {
        var rig = new Rig(ReporterLayout("  zh870 2.4g wireless receiver  "));
        rig.Answer(Reply());
        var status = Assert.Single(await rig.Provider.PollAsync());
        Assert.Equal(("zornher_zh870:024f", "ZORNHER ZH870", (int?)64), (status.Key, status.Name, status.Level));
    }

    [Fact]
    public async Task TheSameProductOnAnotherIdIsNotOpened()
    {
        var rig = new Rig(
            Entry("2221", 3, 0, 0xFF60, 0x0061, vid: 0x0C45, pid: 0xFEFE),
            Entry("2222", 3, 0, 0xFF60, 0x0061, pid: 0x0250));
        Assert.Empty(await rig.Provider.PollAsync());
        Assert.Empty(rig.Hid.Opened);
    }

    [Theory]
    [InlineData("GS3104T-PRO 2.4G")]        // GANSS GS3104T-PRO: same id, same FF60:0061 collection, its own reader
    [InlineData("F108Pro Dongle")]          // AULA F108 Pro
    [InlineData("2.4G Wireless Receiver")]  // Lofree Flow Lite84 (a substring of the ZH870's string)
    [InlineData("2.4G Dongle")]             // generic Sonix string (the ZORNHER ZH980 per myfinder-device-battery)
    [InlineData("MCHOSE K87")]
    [InlineData("")]
    public async Task TheZh870ReaderNeverOpensOrWatchesAnotherReceiverOnTheSharedId(string product)
    {
        HidDeviceInfo[] layout =
        [
            .. ReporterLayout(product),
            ScriptedHidTransport.Info("other-ff02", 0x05AC, 0x024F, 0xFF02, 0x0002, 1, product),
            ScriptedHidTransport.Info("other-ff04", 0x05AC, 0x024F, 0xFF04, 0x0002, 1, product)
        ];
        var rig = new Rig(layout);
        Assert.Empty(await rig.Provider.PollAsync());
        Assert.Empty(rig.Hid.Opened);
        Assert.Empty(rig.Gates);
    }

    /// <summary>Every other reader on 05AC:024F next to a ZH870 receiver listed first, with report sizes that fit
    /// their frames on every ZH870 collection: none of them opens a ZH870 collection, and the ZH870 reader opens only
    /// its own interface-3 collection, never theirs.</summary>
    [Fact]
    public async Task TheExistingReadersNeverClaimTheZh870ReceiverAndItNeverClaimsTheirs()
    {
        static HidDeviceInfo Other(string path, int iface, ushort page, ushort usage, string product) =>
            ScriptedHidTransport.Info(path, 0x05AC, 0x024F, page, usage, iface, product);
        var zh870 = ReporterLayout();
        HidDeviceInfo[] layout =
        [
            .. zh870,
            Other("gs3104t-ff60", 3, 0xFF60, 0x0061, "GS3104T-PRO 2.4G"),
            Other("aula-ff60", 3, 0xFF60, 0x0061, "F108Pro Dongle"),
            Other("lofree-ff02", 1, 0xFF02, 0x0002, "2.4G Wireless Receiver"),
            Other("dongle-ff60", 3, 0xFF60, 0x0061, "2.4G Dongle"),
            Other("mchose-feature", 1, 0xFF04, 0x0002, "MCHOSE K87"), Other("mchose-by", 1, 0xFF02, 0x0002, "MCHOSE K87")
        ];
        var mine = zh870.Select(d => Text(d.Path)).ToHashSet();
        IGenericHidReportCaps Fits(int size) => new SizeCaps(path => mine.Contains(path) ? size
            : path switch { "aula-ff60" or "gs3104t-ff60" or "dongle-ff60" => 33, "lofree-ff02" => 17, "mchose-by" => 20, _ => 0 });
        var clock = new ReceiverClock();

        var rig = new Rig(layout);
        rig.Answer(Reply());
        Assert.Equal(64, Assert.Single(await rig.Provider.PollAsync()).Level);
        Assert.Equal([If3()], rig.Hid.Opened);

        var gs = new ScriptedHidTransport(layout) { Clock = clock };
        await new GenericHidProtocolProvider("gs3104t", gs, clock).PollAsync();
        Assert.Equal(["gs3104t-ff60"], gs.Opened);

        var aula = new ScriptedHidTransport(layout) { Clock = clock };
        await new AulaF108Provider(aula, clock, Fits(33)).PollAsync();
        Assert.Equal(["aula-ff60"], aula.Opened);

        var lofree = new ScriptedHidTransport(layout) { Clock = clock };
        await new LofreeProvider(lofree, clock, Fits(17)).PollAsync();
        Assert.Equal(["lofree-ff02"], lofree.Opened);

        var mchose = new ScriptedHidTransport(layout) { Clock = clock };
        await new MchoseKbAppleProvider(mchose, clock, Fits(20)).PollAsync();
        Assert.Equal(["mchose-by"], mchose.Opened);

        // and on the ZH870 receiver alone, none of them opens anything
        foreach (var (name, poll) in new (string, Func<ScriptedHidTransport, Task>)[]
        {
            ("gs3104t", t => new GenericHidProtocolProvider("gs3104t", t, clock).PollAsync()),
            ("aula_f108", t => new AulaF108Provider(t, clock, Fits(33)).PollAsync()),
            ("lofree", t => new LofreeProvider(t, clock, Fits(17)).PollAsync()),
            ("mchose_kb", t => new MchoseKbAppleProvider(t, clock, Fits(20)).PollAsync()),
        })
        {
            var alone = new ScriptedHidTransport(zh870) { Clock = clock };
            await poll(alone);
            Assert.True(alone.Opened.Count == 0, name + " opened " + string.Join(", ", alone.Opened));
        }
    }

    private sealed class SizeCaps(Func<string, int> size) : IGenericHidReportCaps
    {
        public HidReportLengths? Get(byte[] path) { int n = size(Encoding.ASCII.GetString(path)); return new(n, n, 0); }
    }

    /// <summary>The ZH870 sends the GS3104T-PRO's exchange byte for byte: the packet, lengths and timings of
    /// gs3104t.json's "status" exchange, and the same reading as its "reply" parser on every frame (charging known
    /// differs only for an undocumented charge byte, on purpose).</summary>
    [Fact]
    public void TheExchangeIsTheGs3104tTwin()
    {
        var definition = GenericHidDefinitions.Get("gs3104t");
        var exchange = Assert.Single(definition.Exchanges);
        var packet = new byte[exchange.Packet.Length];
        ProtocolJson.DecodeHex(exchange.Packet.Prefix).CopyTo(packet, 0);
        Assert.Equal(packet, ZornherZh870Provider.Request());
        Assert.Equal(WireRequest, ZornherZh870Provider.Request());
        Assert.Equal((HidSendKind.Output, HidReadKind.Input, 0, 1, false), (exchange.SendKind, exchange.ReadKind, exchange.DrainMax, exchange.Attempts, exchange.SetBlocking));
        Assert.Equal((exchange.ReadLength, exchange.ReadTimeoutMs, exchange.DeadlineMs),
            (ZornherZh870Provider.ReadLength, ZornherZh870Provider.ReadTimeoutMs, (int?)ZornherZh870Provider.DeadlineMs));
        Assert.Equal((32, 100, 750), (ZornherZh870Provider.ReadLength, ZornherZh870Provider.ReadTimeoutMs, ZornherZh870Provider.DeadlineMs));

        var parser = definition.Parsers.Single(p => p.Id == exchange.Parser);
        List<byte[]> frames = [Reply(), [0x00, .. Reply()], Reply()[..26], Reply()[..27], [0x00, .. Reply()[..26]], Reply(0x00), Reply(0x01), Reply(0x64), Reply(0x65), [0x55, 0x11, .. Reply()[2..]], []];
        for (int charge = 0; charge <= 3; charge++) frames.Add(Reply(0x40, (byte)charge));
        foreach (var frame in frames)
        {
            var twin = HidReplyDecoder.Parse(parser, frame);
            var mine = ZornherZh870Provider.Parse(frame);
            Assert.Equal(twin?.Level, mine?.Level);
            Assert.Equal(twin?.Charging, mine?.Charging);
        }
    }

    [Fact]
    public void IsRegisteredAsItsOwnSettingsFamilyAfterTheGs3104t()
    {
        var names = ProviderRegistry.AdmittedNames.ToList();
        Assert.Equal(names.IndexOf("gs3104t") + 1, names.IndexOf("zornher_zh870"));
        Assert.Contains("zornher_zh870", SettingsParityCatalog.FamilyNames);
        var providers = ProviderRegistry.Create(new(), Substitute.For<IHidTransport>());
        Assert.Single(providers.OfType<ZornherZh870Provider>());
        Assert.Single(providers, p => p.Name == "zornher_zh870");
        foreach (var provider in providers.OfType<IDisposable>()) provider.Dispose();
    }
}
