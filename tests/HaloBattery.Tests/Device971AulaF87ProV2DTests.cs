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

/// <summary>AULA F87 Pro V2D on its 2.4 GHz receiver (#971): the shared Sonix id 0C45:FEFE, product "AULA F87ProV2D
/// Dongle", in the layout three other owners' auto-filed dumps show (if0 0001:0006, if1 0001:0002, if2 000C:0001 /
/// 0001:0080 / 0001:0006 / 0001:000E / FFFF:0001, if3 FF60:0061 33/33, if4 FF59:0061 65/65). Unverified: the reader sends
/// the Huafenda device-info request (00 AA 10 18 00 + zeros, 33 bytes) on interface 3 FF60:0061 only, only after typing
/// on that receiver's keyboard, and reads the level only (byte 25 of a 55 10 18 00 00 reply).</summary>
public sealed class Device971AulaF87ProV2DTests
{
    private const string Product = "AULA F87ProV2D Dongle";
    private const string Guid = "#{4d1e55b2-f16f-11cf-88cb-001111000030}";

    /// <summary>A Windows-shaped HID path: each interface has its own device instance.</summary>
    private static string PathOf(string unit, int iface, int col = 0) =>
        $@"\\?\hid#vid_0c45&pid_fefe&mi_{iface:00}{(col == 0 ? "" : $"&col{col:00}")}#8&{unit}{iface}&0&0000{Guid}";

    private static HidDeviceInfo Entry(string unit, int iface, int col, ushort page, ushort usage, string? product = Product, ushort vid = 0x0C45, ushort pid = 0xFEFE) =>
        ScriptedHidTransport.Info(PathOf(unit, iface, col), vid, pid, page, usage, iface, product);

    /// <summary>The owners' collection list (ferloom #943, krisgfx9 #1365, fuyue521 #597), in that order.</summary>
    private static HidDeviceInfo[] OwnerLayout(string? product = Product, string unit = "2c3f4e1") =>
    [
        Entry(unit, 0, 0, 0x0001, 0x0006, product),
        Entry(unit, 1, 0, 0x0001, 0x0002, product),
        Entry(unit, 2, 1, 0x000C, 0x0001, product), Entry(unit, 2, 2, 0x0001, 0x0080, product), Entry(unit, 2, 3, 0x0001, 0x0006, product),
        Entry(unit, 2, 4, 0x0001, 0x000E, product), Entry(unit, 2, 5, 0xFFFF, 0x0001, product),
        Entry(unit, 3, 0, 0xFF60, 0x0061, product),
        Entry(unit, 4, 0, 0xFF59, 0x0061, product)
    ];

    private static string If3(string unit = "2c3f4e1") => PathOf(unit, 3);
    private static string If4(string unit = "2c3f4e1") => PathOf(unit, 4);
    private static string[] Keyboards(string unit = "2c3f4e1") => [PathOf(unit, 0), PathOf(unit, 2, 3)];

    /// <summary>The contributor capture (X-Battery aula_hfd.rs test vector): byte 24 = 02, byte 25 = 0x30 (48 %).</summary>
    private static readonly byte[] Capture =
    [
        0x55, 0x10, 0x18, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x12, 0xA6, 0x38, 0x11, 0x27,
        0x66, 0x01, 0x00, 0x00, 0x66, 0x01, 0x00, 0x00, 0x02, 0x30, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00
    ];

    private static byte[] With(byte[] frame, params (int At, byte Value)[] changes)
    {
        var copy = frame.ToArray();
        foreach (var (at, value) in changes) copy[at] = value;
        return copy;
    }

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
        public readonly AulaF87ProV2DProvider Provider;
        public Rig(params HidDeviceInfo[] layout)
        {
            Hid = new ScriptedHidTransport(layout) { Clock = Clock };
            Provider = new AulaF87ProV2DProvider(Hid, Clock, () => { var gate = new MchoseFakeActivity { IsActive = Active }; Gates.Add(gate); return gate; });
        }
        public ScriptedHidDevice Answer(params byte[][] replies) { var device = new ScriptedHidDevice(replies); Hid.Next.Enqueue(device); return device; }
    }

    private static string Text(byte[] path) => Encoding.ASCII.GetString(path);

    [Fact]
    public async Task AfterAKeyTheOwnersLayoutIsAskedOnInterface3Ff60OnlyAndTheCaptureReads48Percent()
    {
        var rig = new Rig(OwnerLayout());
        var device = rig.Answer(Capture);

        var status = Assert.Single(await rig.Provider.PollAsync());

        Assert.Equal([If3()], rig.Hid.Opened);
        Assert.Equal(WireRequest, Assert.Single(device.Writes));
        Assert.Equal(33, device.Writes[0].Length);
        Assert.Empty(device.Features);
        Assert.All(device.ReadCalls, call => Assert.Equal((32, 100), call));
        Assert.Equal(("aula:f87prov2d", "AULA F87 Pro V2D", (int?)48, false, false, true), (status.Key, status.Name, status.Level, status.Charging, status.ChargingKnown, status.Online));
        Assert.Equal(("keyboard", "2.4 GHz receiver", "aula_f87prov2d", false), (status.Kind, status.Via, status.Source, status.PollingPaused));
        var gate = Assert.Single(rig.Gates);
        Assert.Equal(Keyboards(), gate.Configured.Select(Text));
        Assert.Equal([300d], gate.Held);
        Assert.Contains(rig.Provider.Diagnostics, line => line == "[AULA F87 Pro V2D] 0c45:fefe \"AULA F87ProV2D Dongle\" (aula:f87prov2d): 2 keyboard collection(s) watched for typing");
        Assert.Contains(rig.Provider.Diagnostics, line => line == "[aula_f87prov2d] sent 00aa10180000000000000000 (33 bytes)");
        Assert.Contains(rig.Provider.Diagnostics, line => line == "[aula_f87prov2d] reply 551018000000000000000012 (32 bytes)");
        Assert.Contains(rig.Provider.Diagnostics, line => line == "[aula_f87prov2d] read: 48% (no charging field)");
    }

    [Fact]
    public void TheRequestIsAa101800PaddedTo33BytesWithReportId0()
    {
        Assert.Equal(WireRequest, AulaF87ProV2DProvider.Request());
        Assert.Equal((48, false, false), AulaF87ProV2DProvider.Parse(Capture));
    }

    [Fact]
    public async Task AReplyWithALeadingReportIdIsReadTheSame()
    {
        var rig = new Rig(OwnerLayout());
        rig.Answer([0x00, .. Capture]);
        Assert.Equal(48, Assert.Single(await rig.Provider.PollAsync()).Level);
        Assert.Equal((48, false, false), AulaF87ProV2DProvider.Parse([0x00, .. Capture]));
    }

    [Theory]
    [InlineData(0x01, 0x00)]
    [InlineData(0x02, 0x01)]
    [InlineData(0x02, 0x02)]
    [InlineData(0x00, 0x01)]
    [InlineData(0x00, 0x02)]
    [InlineData(0x01, 0x02)]
    public async Task Bytes24And26NeverMakeItCharging(byte byte24, byte byte26)
    {
        var frame = With(Capture, (24, byte24), (26, byte26));
        Assert.Equal((48, false, false), AulaF87ProV2DProvider.Parse(frame));
        var rig = new Rig(OwnerLayout());
        rig.Answer(frame);
        var status = Assert.Single(await rig.Provider.PollAsync());
        Assert.Equal(((int?)48, false, false, true), (status.Level, status.Charging, status.ChargingKnown, status.Online));
    }

    [Theory]
    [InlineData(0x64, 100)]
    [InlineData(0x00, 0)]
    [InlineData(0x01, 1)]
    public void TheLevelIsByte25FromZeroTo100(byte value, int level) =>
        Assert.Equal(level, AulaF87ProV2DProvider.Parse(With(Capture, (25, value)))?.Level);

    private static byte[][] NotALevel(string what) => what switch
    {
        "silence" => [],
        "other page 55 10 13" => [With(Capture, (2, 0x13))],
        "echo 55 10 18 01 00" => [With(Capture, (3, 0x01))],
        "echo 55 10 18 00 01" => [With(Capture, (4, 0x01))],
        "other command 55 11" => [With(Capture, (1, 0x11))],
        "the request aa 10 18" => [With(Capture, (0, 0xAA))],
        "level 101" => [With(Capture, (25, 0x65))],
        "level 255" => [With(Capture, (25, 0xFF))],
        "short 25 bytes" => [Capture[..25]],
        "empty" => [[]],
        _ => throw new ArgumentOutOfRangeException(nameof(what))
    };

    [Theory]
    [InlineData("silence")]
    [InlineData("other page 55 10 13")]
    [InlineData("echo 55 10 18 01 00")]
    [InlineData("echo 55 10 18 00 01")]
    [InlineData("other command 55 11")]
    [InlineData("the request aa 10 18")]
    [InlineData("level 101")]
    [InlineData("level 255")]
    [InlineData("short 25 bytes")]
    [InlineData("empty")]
    public async Task AWrongEchoALevelOver100OrSilenceIsNotAReading(string what)
    {
        foreach (var frame in NotALevel(what)) Assert.Null(AulaF87ProV2DProvider.Parse(frame));
        var rig = new Rig(OwnerLayout());
        var device = rig.Answer(NotALevel(what));
        var status = Assert.Single(await rig.Provider.PollAsync());
        Assert.Equal(((int?)null, false, false), (status.Level, status.Online, status.PollingPaused));
        Assert.Single(device.Writes);
        Assert.Empty(rig.Gates[0].Held);
        Assert.Contains(rig.Provider.Diagnostics, line => line == "[aula_f87prov2d] no reply of the expected shape within 750 ms");
        // one write per question, and the next poll inside 30 s doesn't ask again
        rig.Clock.Now += 29;
        Assert.Null(Assert.Single(await rig.Provider.PollAsync()).Level);
        Assert.Single(rig.Hid.Opened);
    }

    [Fact]
    public async Task AStaleReplyWithAnotherEchoIsSkippedAndTheRightOneInTheSameBudgetIsTaken()
    {
        var rig = new Rig(OwnerLayout());
        var device = rig.Answer(With(Capture, (2, 0x13), (25, 0x10)), With(Capture, (3, 0x01), (25, 0x11)), Capture);
        Assert.Equal(48, Assert.Single(await rig.Provider.PollAsync()).Level);
        Assert.Single(device.Writes);
        Assert.Equal(3, device.ReadCalls.Count);
    }

    [Fact]
    public async Task WithoutTypingNothingIsSentAndTheRowIsPaused()
    {
        var rig = new Rig(OwnerLayout()) { Active = false };
        var status = Assert.Single(await rig.Provider.PollAsync());
        Assert.Empty(rig.Hid.Opened);
        Assert.Equal(("aula:f87prov2d", (int?)null, false, true, false), (status.Key, status.Level, status.Online, status.PollingPaused, status.ChargingKnown));
        var gate = Assert.Single(rig.Gates);
        Assert.Equal(Keyboards(), gate.Configured.Select(Text));
        Assert.Equal(1, gate.Starts); Assert.True(gate.Closes > 0);
        Assert.Contains(rig.Provider.Diagnostics, line => line == "  queries paused: waiting for keyboard activity");
    }

    [Fact]
    public async Task TheLastLevelIsHeldAsAPausedRowWhileNobodyTypesAndIsNotAskedAgain()
    {
        var rig = new Rig(OwnerLayout());
        rig.Answer(Capture);
        Assert.Equal(48, Assert.Single(await rig.Provider.PollAsync()).Level);
        rig.Gates[0].IsActive = false;
        rig.Clock.Now += 400;
        var held = Assert.Single(await rig.Provider.PollAsync());
        Assert.Equal(((int?)48, false, true, false, false), (held.Level, held.Online, held.PollingPaused, held.Charging, held.ChargingKnown));
        Assert.Single(rig.Hid.Opened);
    }

    [Fact]
    public async Task SilenceAfterAReadingKeepsTheLastLevelGreyed()
    {
        var rig = new Rig(OwnerLayout());
        rig.Answer(Capture);
        Assert.Equal(48, Assert.Single(await rig.Provider.PollAsync()).Level);
        rig.Clock.Now += 301;
        rig.Answer();
        var silent = Assert.Single(await rig.Provider.PollAsync());
        Assert.Equal(((int?)48, false, false), (silent.Level, silent.Online, silent.PollingPaused));
        Assert.Equal(2, rig.Hid.Opened.Count);
    }

    [Fact]
    public async Task WhileTypingAnAnswerIsReusedFor300SecondsThenAskedAgain()
    {
        var rig = new Rig(OwnerLayout());
        rig.Answer(Capture);
        await rig.Provider.PollAsync();
        rig.Clock.Now += 299;
        var cached = Assert.Single(await rig.Provider.PollAsync());
        Assert.Equal((48, true), (cached.Level, cached.Online));
        Assert.Single(rig.Hid.Opened);
        rig.Clock.Now += 2;
        rig.Answer(With(Capture, (25, 0x2F)));
        Assert.Equal(47, Assert.Single(await rig.Provider.PollAsync()).Level);
        Assert.Equal(2, rig.Hid.Opened.Count);
    }

    /// <summary>The real activity gate: nothing is asked until a key on this receiver's own keyboard collection (Raw
    /// Input names it with the keyboard class GUID); a key on another keyboard doesn't count; 10 s after the key the
    /// receiver is left alone again.</summary>
    [Fact]
    public async Task AKeyOnTheReceiversOwnKeyboardLetsTheQuestionThrough()
    {
        var clock = new ReceiverClock();
        var hid = new ScriptedHidTransport(OwnerLayout()) { Clock = clock };
        var listener = new Listener();
        using var provider = new AulaF87ProV2DProvider(hid, clock, () => new KeyboardActivityGate(() => clock.Now, listener));

        Assert.True(Assert.Single(await provider.PollAsync()).PollingPaused);
        listener.Observe!(1, @"\\?\HID#VID_046D&PID_C31C&MI_00#7&aaaa&0&0000#{884b96c3-56ef-11d1-bc8c-00a0c91ec0da}");
        Assert.True(Assert.Single(await provider.PollAsync()).PollingPaused);
        Assert.Empty(hid.Opened);

        listener.Observe!(1, @"\\?\HID#VID_0C45&PID_FEFE&MI_00#8&2C3F4E10&0&0000#{884b96c3-56ef-11d1-bc8c-00a0c91ec0da}");
        hid.Next.Enqueue(new ScriptedHidDevice(Capture));
        var read = Assert.Single(await provider.PollAsync());
        Assert.Equal((48, true, false), (read.Level, read.Online, read.PollingPaused));
        Assert.Equal([If3()], hid.Opened);

        clock.Now += 400; // fresh window over, and the key was long ago
        var held = Assert.Single(await provider.PollAsync());
        Assert.Equal(((int?)48, true), (held.Level, held.PollingPaused));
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
        var rig = new Rig(OwnerLayout()) { Active = false };
        rig.Answer(Capture);
        using var cancel = new CancellationTokenSource();
        var first = new TaskCompletionSource<BackgroundDeviceUpdate>(TaskCreationOptions.RunContinuationsAsynchronously);
        var measured = new TaskCompletionSource<BackgroundDeviceUpdate>(TaskCreationOptions.RunContinuationsAsynchronously);
        var watch = rig.Provider.WatchAsync(update => { if (update.FreshKeys.Count == 0) first.TrySetResult(update); else measured.TrySetResult(update); }, cancel.Token);
        var paused = await first.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(Assert.Single(paused.Statuses).PollingPaused);
        Assert.Empty(rig.Hid.Opened);
        rig.Gates[0].IsActive = true; rig.Gates[0].Signal();
        var fresh = await measured.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(48, Assert.Single(fresh.Statuses).Level);
        Assert.Equal(["aula:f87prov2d"], fresh.FreshKeys);
        cancel.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => watch);
        Assert.True(rig.Gates[0].Closes > 0);
    }

    /// <summary>Through the real coordinator: the paused row is never a fresh reading; after a key the answer is.</summary>
    [Fact]
    public async Task ThroughTheCoordinatorOnlyAnAnsweredRoundIsFresh()
    {
        var rig = new Rig(OwnerLayout()) { Active = false };
        rig.Answer(Capture);
        using var polling = new PollingCoordinator([new(rig.Provider)], new Seconds());
        await Until(async () => { await polling.PollOnceAsync(force: true); return polling.Snapshot.Statuses.Count == 1; });
        var paused = polling.Snapshot;
        Assert.True(Assert.Single(paused.Statuses).PollingPaused);
        Assert.DoesNotContain("aula:f87prov2d", paused.FreshKeys);
        Assert.Empty(rig.Hid.Opened);

        rig.Gates[0].IsActive = true; rig.Gates[0].Signal();
        await Until(() => Task.FromResult(polling.Snapshot.Statuses is [{ Level: 48 }]));
        Assert.Contains("aula:f87prov2d", polling.Snapshot.FreshKeys);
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
    public async Task TwoReceiversGetTheirOwnKeyGateAndKeyboards()
    {
        var rig = new Rig([.. OwnerLayout(unit: "aaaa"), .. OwnerLayout(unit: "bbbb")]);
        foreach (var info in rig.Hid.Devices)
            rig.Hid.Parents[Text(info.Path)] = Text(info.Path).Contains("&aaaa", StringComparison.Ordinal) ? @"USB\VID_0C45&PID_FEFE\5&A&0&1" : @"USB\VID_0C45&PID_FEFE\5&B&0&2";
        rig.Hid.ByPath[If3("aaaa")] = new ScriptedHidDevice(Capture);
        rig.Hid.ByPath[If3("bbbb")] = new ScriptedHidDevice(With(Capture, (25, 0x21)));

        var statuses = await rig.Provider.PollAsync();

        Assert.Equal([("aula:f87prov2d", (int?)48), ("aula:f87prov2d:8&bbbb3&0", (int?)33)], statuses.Select(s => (s.Key, s.Level)));
        Assert.Equal([If3("aaaa"), If3("bbbb")], rig.Hid.Opened);
        Assert.Equal(2, rig.Gates.Count);
        Assert.Equal(Keyboards("aaaa"), rig.Gates[0].Configured.Select(Text));
        Assert.Equal(Keyboards("bbbb"), rig.Gates[1].Configured.Select(Text));

        // the second receiver keeps its own key and held level while only the first one's keyboard types
        rig.Gates[1].IsActive = false; rig.Clock.Now += 400;
        rig.Hid.ByPath[If3("aaaa")] = new ScriptedHidDevice(With(Capture, (25, 0x2F)));
        statuses = await rig.Provider.PollAsync();
        Assert.Equal([("aula:f87prov2d", (int?)47, false), ("aula:f87prov2d:8&bbbb3&0", (int?)33, true)], statuses.Select(s => (s.Key, s.Level, s.PollingPaused)));
        Assert.Equal(3, rig.Hid.Opened.Count);
    }

    [Fact]
    public async Task TwoReceiversWindowsCantPlaceAreNotAsked()
    {
        var rig = new Rig([.. OwnerLayout(unit: "aaaa"), .. OwnerLayout(unit: "bbbb")]);
        var statuses = await rig.Provider.PollAsync();
        Assert.Equal(2, statuses.Count);
        Assert.All(statuses, s => Assert.True(s.PollingPaused));
        Assert.Empty(rig.Hid.Opened);
        Assert.Contains(rig.Provider.Diagnostics, line => line == "  Windows didn't say which keyboard collections belong to this receiver; not asking it");
    }

    [Fact]
    public async Task AReceiverWithoutItsInterface3Ff60CollectionOpensNothing()
    {
        var rig = new Rig(OwnerLayout().Where(d => Text(d.Path) != If3()).ToArray());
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
            Entry("1114", 3, 0, 0xFF60, 0x0062),   // interface 3, other usage
            Entry("1115", 3, 0, 0xFF68, 0x0061),   // interface 3, other page
            .. OwnerLayout()
        ];
        var rig = new Rig(layout);
        rig.Answer(Capture);
        Assert.Equal(48, Assert.Single(await rig.Provider.PollAsync()).Level);
        Assert.Equal([If3()], rig.Hid.Opened);
        Assert.DoesNotContain(If4(), rig.Hid.Opened);
    }

    [Theory]
    [InlineData("  aula f87prov2d dongle  ")]
    [InlineData("AULA F87PROV2D DONGLE")]
    public async Task TheProductStringMatchesInAnyCaseAfterTrimming(string product)
    {
        var rig = new Rig(OwnerLayout(product));
        rig.Answer(Capture);
        var status = Assert.Single(await rig.Provider.PollAsync());
        Assert.Equal(("aula:f87prov2d", "AULA F87 Pro V2D", (int?)48), (status.Key, status.Name, status.Level));
    }

    [Fact]
    public async Task TheSameProductOnAnotherIdIsNotOpened()
    {
        var rig = new Rig(
            Entry("2221", 3, 0, 0xFF60, 0x0061, pid: 0xFEFC),
            Entry("2222", 3, 0, 0xFF60, 0x0061, vid: 0x05AC, pid: 0x024F),
            Entry("2223", 3, 0, 0xFF60, 0x0061, pid: 0xFEF9));
        Assert.Empty(await rig.Provider.PollAsync());
        Assert.Empty(rig.Hid.Opened);
    }

    [Theory]
    [InlineData("2.4G Dongle")]              // EWEADN X87 (eweadn_x87.json) and other generic boards
    [InlineData("AULA F87ProV2C Dongle")]    // the V2C's string (its own receiver is 0C45:FEFC)
    [InlineData("AULA F87ProV2D")]           // part of the string only
    [InlineData("AULA F87ProV2D Dongle Pro")]
    [InlineData("AULA F108ProV2 Dongle")]
    [InlineData("GS3075T")]                  // GANSS GS3075T (gs3075t.json)
    [InlineData("X66 2.4G")]                 // ATTACKSHARK X66
    [InlineData("AJAZZ AK980 PRO 2.4G")]     // AJAZZ AK980 PRO
    [InlineData("")]
    [InlineData(null)]
    public async Task TheReaderNeverOpensOrWatchesAnotherReceiverOnTheSharedId(string? product)
    {
        HidDeviceInfo[] layout =
        [
            .. OwnerLayout(product),
            ScriptedHidTransport.Info("other-ff02", 0x0C45, 0xFEFE, 0xFF02, 0x0002, 1, product)
        ];
        var rig = new Rig(layout);
        Assert.Empty(await rig.Provider.PollAsync());
        Assert.Empty(rig.Hid.Opened);
        Assert.Empty(rig.Gates);
    }

    /// <summary>Every other reader on 0C45:FEFE next to an F87 Pro V2D receiver listed first: none of them opens an F87
    /// Pro V2D collection, and the F87 Pro V2D reader opens only its own interface-3 collection, never theirs.</summary>
    [Fact]
    public async Task TheExistingReadersNeverClaimTheF87ProV2DReceiverAndItNeverClaimsTheirs()
    {
        static HidDeviceInfo Other(string path, int iface, ushort page, ushort usage, string product) =>
            ScriptedHidTransport.Info(path, 0x0C45, 0xFEFE, page, usage, iface, product);
        var mine = OwnerLayout();
        HidDeviceInfo[] layout =
        [
            .. mine,
            Other("gs3075t-ff60", 3, 0xFF60, 0x0061, "GS3075T"),
            Other("x87-ff60", 3, 0xFF60, 0x0061, "2.4G Dongle"), Other("x87-ff59", 4, 0xFF59, 0x0061, "2.4G Dongle"),
            Other("x66-ff60", 3, 0xFF60, 0x0061, "X66 2.4G"),
            Other("ak980-ff60", 3, 0xFF60, 0x0061, "AJAZZ AK980 PRO 2.4G")
        ];
        var clock = new ReceiverClock();

        var rig = new Rig(layout);
        rig.Answer(Capture);
        Assert.Equal(48, Assert.Single(await rig.Provider.PollAsync()).Level);
        Assert.Equal([If3()], rig.Hid.Opened);

        var gs = new ScriptedHidTransport(layout) { Clock = clock };
        await new GenericHidProtocolProvider("gs3075t", gs, clock).PollAsync();
        Assert.Equal(["gs3075t-ff60"], gs.Opened);

        var x87 = new ScriptedHidTransport(layout) { Clock = clock };
        // the X87 reader asks only a "2.4G Dongle" FF60 collection whose own receiver also lists FF59 on interface 4
        x87.Parents["x87-ff60"] = x87.Parents["x87-ff59"] = @"USB\VID_0C45&PID_FEFE\5&X87&0&3";
        foreach (var info in mine) x87.Parents[Text(info.Path)] = @"USB\VID_0C45&PID_FEFE\5&V2D&0&1";
        await new GenericHidProtocolProvider("eweadn_x87", x87, clock).PollAsync();
        Assert.Equal(["x87-ff60"], x87.Opened);

        var shark = new ScriptedHidTransport(layout) { Clock = clock };
        await new AttackSharkX66Provider(shark, clock).PollAsync();
        Assert.Equal(["x66-ff60", "ak980-ff60"], shark.Opened);

        // and on the F87 Pro V2D receiver alone, none of them (nor the V2C's aula.json reader) opens anything
        foreach (var (name, poll) in new (string, Func<ScriptedHidTransport, Task>)[]
        {
            ("gs3075t", t => new GenericHidProtocolProvider("gs3075t", t, clock).PollAsync()),
            ("eweadn_x87", t => new GenericHidProtocolProvider("eweadn_x87", t, clock).PollAsync()),
            ("aula", t => new GenericHidProtocolProvider("aula", t, clock).PollAsync()),
            ("attackshark_x66", t => new AttackSharkX66Provider(t, clock).PollAsync()),
        })
        {
            var alone = new ScriptedHidTransport(mine) { Clock = clock };
            await poll(alone);
            Assert.True(alone.Opened.Count == 0, name + " opened " + string.Join(", ", alone.Opened));
        }
    }

    /// <summary>The request is the GS3104T-PRO's device-info packet byte for byte (gs3104t.json "status" exchange).</summary>
    [Fact]
    public void TheRequestIsTheGs3104tPacket()
    {
        var exchange = Assert.Single(GenericHidDefinitions.Get("gs3104t").Exchanges);
        var packet = new byte[exchange.Packet.Length];
        ProtocolJson.DecodeHex(exchange.Packet.Prefix).CopyTo(packet, 0);
        Assert.Equal(packet, AulaF87ProV2DProvider.Request());
        Assert.Equal((32, 100, 750), (AulaF87ProV2DProvider.ReadLength, AulaF87ProV2DProvider.ReadTimeoutMs, AulaF87ProV2DProvider.DeadlineMs));
    }

    [Fact]
    public void IsRegisteredAsItsOwnSettingsFamilyAfterTheEweadnX87()
    {
        var names = ProviderRegistry.AdmittedNames.ToList();
        Assert.Equal(names.IndexOf("eweadn_x87") + 1, names.IndexOf("aula_f87prov2d"));
        Assert.Contains("aula_f87prov2d", SettingsParityCatalog.FamilyNames);
        var providers = ProviderRegistry.Create(new(), Substitute.For<IHidTransport>());
        Assert.Single(providers.OfType<AulaF87ProV2DProvider>());
        Assert.Single(providers, p => p.Name == "aula_f87prov2d");
        foreach (var provider in providers.OfType<IDisposable>()) provider.Dispose();
    }
}
