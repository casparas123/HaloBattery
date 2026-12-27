using System.Text;
using HaloBattery.Core.Abstractions;
using HaloBattery.Core.Providers;
using HaloBattery.Core.Providers.Generic;
using HaloBattery.Core.Providers.Vendors;
using HaloBattery.Core.Transport;

namespace HaloBattery.Tests;

// #808: IO by Red Square Type 84 Magnetic Pro on its 2.4 GHz receiver 0C45:FEFE. The HID list is the
// reporter's Diagnostics file; the exchange is the GetInfo read of ashuuya/caelestia-io-type84 @6c86a22b,
// the same request and reply Halo already reads from the EWEADN X87 and GANSS GS3075T on this receiver id.
// Timings and offsets are asserted as literals (300 s, 30 s, bytes 25/26), never through the constants.
public sealed class IoType84Tests
{
    private const string Product = "Type 84 Magnetic Pro BL 2.4G";
    private const string Target = "t84-3-ff60-0061";

    private static HidDeviceInfo Info(string tag, int iface, ushort page, ushort usage, string product = Product, ushort pid = 0xfefe) =>
        ScriptedHidTransport.Info($"{tag}-{iface}-{page:x4}-{usage:x4}", 0x0c45, pid, page, usage, iface, product);

    // The reporter's receiver, every collection in the order of the Diagnostics file.
    private static HidDeviceInfo[] Receiver(string product = Product, string tag = "t84") =>
    [
        Info(tag, 0, 0x0001, 0x0006, product), Info(tag, 1, 0x0001, 0x0002, product),
        Info(tag, 2, 0x000c, 0x0001, product), Info(tag, 2, 0x0001, 0x0080, product), Info(tag, 2, 0x0001, 0x0006, product),
        Info(tag, 2, 0x0001, 0x000e, product), Info(tag, 2, 0xffff, 0x0001, product),
        Info(tag, 3, 0xff60, 0x0061, product), Info(tag, 4, 0xff59, 0x0061, product),
    ];

    // Near misses enumerated BEFORE the reporter's receiver: readers take the first match, so each half of
    // the collection gate needs a wrong collection ahead of the right one.
    private static HidDeviceInfo[] NearMisses() =>
    [
        .. Receiver("2.4G Dongle", "x87"),                     // the EWEADN X87's receiver: same layout, other product string
        Info("t84a", 2, 0xff60, 0x0061),                       // FF60:0061 of a Type 84 on another interface
        Info("t84b", 3, 0xff59, 0x0061),                       // FF59 stream node, interface 3
        Info("t84c", 3, 0xff60, 0x0062),                       // other usage
        Info("t84d", 3, 0xff60, 0x0061, pid: 0xfdfd),          // other receiver id
    ];

    private static HidDeviceInfo[] Layout() => [.. NearMisses(), .. Receiver()];

    private static byte[] Reply(int level, int charge = 0)
    {
        var r = new byte[32];
        r[0] = 0x55; r[1] = 0x10; r[2] = 0x18; r[6] = 0x01;
        r[25] = (byte)level; r[26] = (byte)charge;
        return r;
    }

    // The receiver is drained before the request; an empty first read ends the drain.
    private static ScriptedHidDevice Device(params byte[][] replies) => new([[], .. replies]);

    private sealed record Rig(ScriptedHidTransport Hid, ReceiverClock Clock, MchoseFakeActivity Gate, IoType84Provider Provider);

    private static Rig Make(HidDeviceInfo[]? infos = null, bool active = true, IGenericHidReportCaps? caps = null)
    {
        var clock = new ReceiverClock();
        var hid = new ScriptedHidTransport(infos ?? Layout()) { Clock = clock };
        var gate = new MchoseFakeActivity { IsActive = active };
        return new(hid, clock, gate, new IoType84Provider(hid, clock, gate, caps));
    }

    private static readonly byte[] RequestHead = [0x00, 0xaa, 0x10, 0x18, 0x00, 0x00, 0x00, 0x01];

    [Fact]
    public async Task TheReportersReceiverIsAskedOnceOnItsInterface3ControlCollection()
    {
        var rig = Make();
        var device = Device(Reply(0x4b, 0)); rig.Hid.ByPath[Target] = device;

        var status = Assert.Single(await rig.Provider.PollAsync());

        Assert.Equal(("io_type84:fefe", "IO Type 84 Magnetic Pro", (int?)75, false, true, "keyboard", true, true),
            (status.Key, status.Name, status.Level, status.Charging, status.Online, status.Kind, status.ChargingKnown, status.WakeOnInput));
        Assert.Equal(Target, Assert.Single(rig.Hid.Opened));
        var write = Assert.Single(device.Writes);
        Assert.Equal(33, write.Length);
        Assert.Equal(RequestHead, write[..8]);
        Assert.All(write[8..], value => Assert.Equal(0, value));
        Assert.Empty(device.Features);
        Assert.Equal(write, IoType84Provider.Request());
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]   // GS3075T: full on the cable
    [InlineData(2, true)]   // GS3075T: charging
    [InlineData(0x80, true)]
    public async Task AnyNonZeroChargeByteIsCharging(int charge, bool charging)
    {
        var rig = Make();
        rig.Hid.ByPath[Target] = Device(Reply(80, charge));
        var status = Assert.Single(await rig.Provider.PollAsync());
        Assert.Equal(((int?)80, charging, true, true), (status.Level, status.Charging, status.ChargingKnown, status.Online));
    }

    [Fact]
    public async Task TheLevelIsByte25AndTheChargeByte26()
    {
        var rig = Make();
        var reply = Reply(42, 0); reply[24] = 99; reply[27] = 1;
        rig.Hid.ByPath[Target] = Device(reply);
        var status = Assert.Single(await rig.Provider.PollAsync());
        Assert.Equal(((int?)42, false), (status.Level, status.Charging));
        Assert.Equal((42, false), IoType84Provider.ParseInfo(reply));
        Assert.Equal((0, false), IoType84Provider.ParseInfo(Reply(0)));
        Assert.Equal((100, true), IoType84Provider.ParseInfo(Reply(100, 2)));
    }

    [Fact]
    public async Task A33ByteReadWithReportIdZeroIsParsedTheSame()
    {
        var rig = Make();
        rig.Hid.ByPath[Target] = Device([0x00, .. Reply(64, 2)]);
        var status = Assert.Single(await rig.Provider.PollAsync());
        Assert.Equal(((int?)64, true), (status.Level, status.Charging));
        Assert.Equal((64, true), IoType84Provider.ParseInfo([0x00, .. Reply(64, 2)]));
    }

    public static TheoryData<string, byte[]> BadReplies() => new()
    {
        { "header 0", Patch(Reply(64), 0, 0x56) },
        { "header 1 (another command)", Patch(Reply(64), 1, 0x11) },
        { "header 2", Patch(Reply(64), 2, 0x19) },
        { "level 101", Reply(101) },
        { "level 255", Reply(255) },
        { "26 bytes", Reply(64)[..26] },
        { "report id then short", [0x00, .. Reply(64)[..25]] },
    };

    private static byte[] Patch(byte[] reply, int offset, byte value) { reply[offset] = value; return reply; }

    [Theory]
    [MemberData(nameof(BadReplies))]
    public async Task OnlyA551018ReplyWithAPlausibleLevelCounts(string why, byte[] reply)
    {
        _ = why;
        var rig = Make();
        var device = Device(reply); rig.Hid.ByPath[Target] = device;
        var status = Assert.Single(await rig.Provider.PollAsync());
        Assert.Equal(((int?)null, false, false, false), (status.Level, status.Online, status.Charging, status.ChargingKnown));
        Assert.Single(device.Writes);
        Assert.Null(IoType84Provider.ParseInfo(reply));
        Assert.Contains("  -> no reply of the expected shape within 1500 ms", rig.Provider.Diagnostics);
        Assert.Empty(rig.Gate.Held);
    }

    [Fact]
    public async Task OtherFramesAreIgnoredUntilTheAnswer()
    {
        var rig = Make();
        byte[] wake = [0xa6, 0xff, 0x01, .. new byte[29]];
        var device = Device(wake, Patch(Reply(33), 1, 0x11), Reply(57)); rig.Hid.ByPath[Target] = device;
        Assert.Equal(57, Assert.Single(await rig.Provider.PollAsync()).Level);
        Assert.Single(device.Writes);
        Assert.Contains("  reply a6ff01000000000000000000 (32 bytes)", rig.Provider.Diagnostics);
    }

    [Fact]
    public async Task TheReceiverIsWaitedForUpToOneAndAHalfSeconds()
    {
        var rig = Make();
        var device = new ScriptedHidDevice(); rig.Hid.ByPath[Target] = device;
        await rig.Provider.PollAsync();
        // one empty drain read of 10 ms, then 100 ms reads until 1.5 s have passed
        Assert.Equal((33, 10), device.ReadCalls[0]);
        Assert.InRange(device.ReadCalls.Skip(1).Sum(call => call.Timeout), 1500, 1501);
        Assert.All(device.ReadCalls.Skip(1).SkipLast(1), call => Assert.Equal((33, 100), call));
    }

    [Fact]
    public async Task StaleReportsAreDrainedBeforeTheRequest()
    {
        var rig = Make();
        // a stale answer and a stale sleep notice; the drain stops at the first empty read
        var device = new ScriptedHidDevice(Reply(12), [0x55, 0xfc, 0x04, .. new byte[29]], [], Reply(64)); rig.Hid.ByPath[Target] = device;
        Assert.Equal(64, Assert.Single(await rig.Provider.PollAsync()).Level);
        Assert.Single(device.Writes);
        Assert.Equal(new[] { (33, 10), (33, 10), (33, 10) }, device.ReadCalls.Take(3).Select(call => (call.Length, call.Timeout)));
        Assert.Contains("  stale 551018000000010000000000 (32 bytes)", rig.Provider.Diagnostics);
    }

    [Fact]
    public async Task TheDrainStopsAfterFourReports()
    {
        var rig = Make();
        var device = new ScriptedHidDevice(Reply(1), Reply(2), Reply(3), Reply(4), Reply(64)); rig.Hid.ByPath[Target] = device;
        Assert.Equal(64, Assert.Single(await rig.Provider.PollAsync()).Level);
        Assert.Equal(4, device.ReadCalls.Count(call => call.Timeout == 10));
    }

    [Theory]
    [InlineData(0x04)]
    [InlineData(0x06)]
    public async Task ASleepNoticeKeepsTheLastLevelGreyed(int code)
    {
        var rig = Make();
        rig.Hid.ByPath[Target] = Device(Reply(61, 2));
        Assert.Equal(61, Assert.Single(await rig.Provider.PollAsync()).Level);
        double readAt = rig.Clock.Now;
        rig.Clock.Now = readAt + 300.5;
        var device = Device([0x55, 0xfc, (byte)code, .. new byte[29]], Reply(20)); rig.Hid.ByPath[Target] = device;

        var asleep = Assert.Single(await rig.Provider.PollAsync());

        Assert.Equal(((int?)61, false, true, false, false, false), (asleep.Level, asleep.Online, asleep.Asleep, asleep.Charging, asleep.ChargingKnown, asleep.PollingPaused));
        Assert.Single(device.Writes);
        Assert.Single(device.Reads);   // the 55 10 18 behind the notice was not read
        Assert.Contains("  -> the receiver says the keyboard is asleep", rig.Provider.Diagnostics);
        Assert.True(IoType84Provider.IsAsleep([0x00, 0x55, 0xfc, (byte)code, .. new byte[29]]));
    }

    [Theory]
    [InlineData(0x05)]
    [InlineData(0x00)]
    public void OtherNoticesAreNotSleep(int code) => Assert.False(IoType84Provider.IsAsleep([0x55, 0xfc, (byte)code]));

    [Fact]
    public async Task ASleepNoticeBeforeAnyReadingShowsNoLevel()
    {
        var rig = Make();
        rig.Hid.ByPath[Target] = Device([0x55, 0xfc, 0x06]);
        var status = Assert.Single(await rig.Provider.PollAsync());
        Assert.Equal(((int?)null, false, false), (status.Level, status.Online, status.Asleep));
    }

    [Fact]
    public async Task AnIdleKeyboardIsNeverAskedAndShowsNoLevelBeforeTheFirstReading()
    {
        var rig = Make(active: false);
        var status = Assert.Single(await rig.Provider.PollAsync());
        Assert.Equal(("io_type84:fefe", (int?)null, false, false, true, true, false),
            (status.Key, status.Level, status.Online, status.Charging, status.PollingPaused, status.WakeOnInput, status.ChargingKnown));
        Assert.Empty(rig.Hid.Opened);
        Assert.Equal(1, rig.Gate.Starts);
        Assert.Contains(rig.Provider.Diagnostics, line => line.Contains("waiting for typing", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AFailedListenerStartAsksNothing()
    {
        var rig = Make();
        rig.Gate.StartResult = false;
        Assert.True(Assert.Single(await rig.Provider.PollAsync()).PollingPaused);
        Assert.Empty(rig.Hid.Opened);
    }

    [Fact]
    public async Task TheGateWatchesBothKeyboardCollectionsOfTheReceiverAndNothingElse()
    {
        var rig = Make(active: false);
        await rig.Provider.PollAsync();
        Assert.Equal(["t84-0-0001-0006", "t84-2-0001-0006"], rig.Gate.Configured.Select(path => Encoding.ASCII.GetString(path)));
    }

    [Fact]
    public async Task OneKeySinceTheLastPollAsksOnce()
    {
        var rig = Make(active: false);
        Assert.Null(Assert.Single(await rig.Provider.PollAsync()).Level);       // idle: not asked
        Assert.Empty(rig.Hid.Opened);
        rig.Gate.Signal();                                                       // a key pressed between polls
        rig.Hid.ByPath[Target] = Device(Reply(93));
        var read = Assert.Single(await rig.Provider.PollAsync());
        Assert.Equal(((int?)93, true), (read.Level, read.Online));
        var after = Assert.Single(await rig.Provider.PollAsync());              // the wake was used up
        Assert.Equal(((int?)93, false, true, false), (after.Level, after.Online, after.PollingPaused, after.Charging));
        Assert.Single(rig.Hid.Opened);
    }

    [Fact]
    public async Task AReadingIsKeptForFiveMinutesThenAskedAgainWhileTyping()
    {
        var rig = Make();
        rig.Hid.ByPath[Target] = Device(Reply(69, 1));
        Assert.Equal(69, Assert.Single(await rig.Provider.PollAsync()).Level);
        double readAt = rig.Clock.Now;
        Assert.Equal([300.0], rig.Gate.Held);

        rig.Clock.Now = readAt + 299.5;                                          // typing, inside 300 s: not asked, live
        var cached = Assert.Single(await rig.Provider.PollAsync());
        Assert.Equal(((int?)69, true, true, true), (cached.Level, cached.Online, cached.Charging, cached.ChargingKnown));
        Assert.Single(rig.Hid.Opened);

        rig.Gate.IsActive = false;                                               // idle: greyed, not asked
        var idle = Assert.Single(await rig.Provider.PollAsync());
        Assert.Equal(((int?)69, false, true, false), (idle.Level, idle.Online, idle.PollingPaused, idle.Charging));

        rig.Gate.IsActive = true; rig.Clock.Now = readAt + 300.5;                // typing after 300 s: asked again
        rig.Hid.ByPath[Target] = Device(Reply(68));
        var again = Assert.Single(await rig.Provider.PollAsync());
        Assert.Equal(((int?)68, true, false), (again.Level, again.Online, again.Charging));
        Assert.Equal(2, rig.Hid.Opened.Count);
        Assert.Equal([300.0, 300.0], rig.Gate.Held);
    }

    [Fact]
    public async Task AnIdleKeyboardIsNotAskedAfterFiveMinutesEither()
    {
        var rig = Make();
        rig.Hid.ByPath[Target] = Device(Reply(69));
        await rig.Provider.PollAsync();
        rig.Gate.IsActive = false; rig.Clock.Now += 3600;
        var idle = Assert.Single(await rig.Provider.PollAsync());
        Assert.Equal(((int?)69, false, true), (idle.Level, idle.Online, idle.PollingPaused));
        Assert.Single(rig.Hid.Opened);
    }

    [Fact]
    public async Task AnUnansweredQuestionIsRetriedOnlyAfterThirtySecondsAndOnlyWhileTyping()
    {
        var rig = Make();
        double askedAt = rig.Clock.Now;
        rig.Hid.ByPath[Target] = new ScriptedHidDevice();                        // silent
        var silent = Assert.Single(await rig.Provider.PollAsync());
        Assert.Equal(((int?)null, false, false), (silent.Level, silent.Online, silent.PollingPaused));
        Assert.Empty(rig.Gate.Held);

        rig.Clock.Now = askedAt + 29.5;                                          // typing, inside 30 s: not asked
        Assert.Null(Assert.Single(await rig.Provider.PollAsync()).Level);
        Assert.Contains("  the last question got no reading: next one after 30 s", rig.Provider.Diagnostics);
        Assert.Single(rig.Hid.Opened);

        rig.Clock.Now = askedAt + 30.5; rig.Gate.IsActive = false;               // after 30 s but idle: not asked
        Assert.True(Assert.Single(await rig.Provider.PollAsync()).PollingPaused);
        Assert.Single(rig.Hid.Opened);

        rig.Gate.IsActive = true;                                                // after 30 s and typing: asked
        rig.Hid.ByPath[Target] = Device(Reply(55));
        Assert.Equal(55, Assert.Single(await rig.Provider.PollAsync()).Level);
        Assert.Equal(2, rig.Hid.Opened.Count);
    }

    [Fact]
    public async Task UnpluggingTheReceiverStopsListeningAndForgetsTheLevel()
    {
        var rig = Make();
        rig.Hid.ByPath[Target] = Device(Reply(61));
        Assert.Equal(61, Assert.Single(await rig.Provider.PollAsync()).Level);
        var devices = rig.Hid.Devices.ToArray(); rig.Hid.Devices.Clear();
        Assert.Empty(await rig.Provider.PollAsync());
        Assert.Equal(1, rig.Gate.Closes);
        rig.Hid.Devices.AddRange(devices); rig.Gate.IsActive = false;
        var back = Assert.Single(await rig.Provider.PollAsync());              // plugged back in: the old 61 % is gone
        Assert.Equal(((int?)null, true), (back.Level, back.PollingPaused));
        Assert.DoesNotContain(rig.Provider.Diagnostics, line => line.Contains("last question", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AFailedEnumerationForgetsNothing()
    {
        var clock = new ReceiverClock();
        var inner = new ScriptedHidTransport(Layout()) { Clock = clock };
        inner.ByPath[Target] = Device(Reply(61));
        var hid = new FailingTransport(inner);
        var gate = new MchoseFakeActivity();
        var provider = new IoType84Provider(hid, clock, gate);
        Assert.Equal(61, Assert.Single(await provider.PollAsync()).Level);
        hid.Fail = true;
        Assert.Empty(await provider.PollAsync());
        Assert.Equal(0, gate.Closes);
        hid.Fail = false; gate.IsActive = false;
        Assert.Equal(61, Assert.Single(await provider.PollAsync()).Level);
    }

    private sealed class FailingTransport(ScriptedHidTransport inner) : IHidTransport
    {
        public bool Fail;
        public IReadOnlyList<HidDeviceInfo> Enumerate(ushort vendorId = 0, ushort productId = 0) => Fail ? throw new IOException("enumeration failed") : inner.Enumerate(vendorId, productId);
        public IHidDevice OpenPath(byte[] path) => inner.OpenPath(path);
    }

    [Theory]
    [InlineData("2.4G Dongle")]             // EWEADN X87 (with its FF59 sibling)
    [InlineData("X66 2.4G")]                // ATTACKSHARK X66
    [InlineData("AJAZZ AK980 PRO 2.4G")]    // AJAZZ AK980 PRO
    [InlineData("GS3075T 2.4G")]            // GANSS GS3075T
    public async Task OtherBoardsOnTheSameReceiverIdAreLeftAlone(string product)
    {
        var rig = Make(Receiver(product, "other"));
        Assert.Empty(await rig.Provider.PollAsync());
        Assert.Empty(rig.Hid.Opened);
        Assert.Equal((0, 0), (rig.Gate.Starts, rig.Gate.Configured.Length));
        Assert.Null(rig.Provider.Activity);
    }

    [Theory]
    [InlineData("type 84 magnetic pro bl 2.4g")]
    [InlineData("  Type 84 Magnetic Pro BL 2.4G  ")]
    public void TheProductStringIsMatchedTrimmedAndCaseInsensitive(string product) =>
        Assert.True(IoType84Provider.IsTarget(Info("p", 3, 0xff60, 0x0061, product)));

    [Fact]
    public async Task TheReportersLayoutGetsExactlyOneReader()
    {
        // Every other reader in the app, polled on the reporter's receiver (and the near misses), opens nothing
        // and shows nothing; the Type 84 reader asks its interface-3 collection.
        var presence = NSubstitute.Substitute.For<IHidPresenceSource>();
        NSubstitute.SubstituteExtensions.Returns(presence.InterfacePaths(), new HashSet<string>());
        var clock = new ReceiverClock();
        var hid = new ScriptedHidTransport(Layout()) { Clock = clock };
        var providers = ProviderRegistry.Create(new() { BluetoothEnabled = false }, new HidEnumerationCache(hid, presence));
        Assert.Single(providers.OfType<IoType84Provider>());
        foreach (var provider in providers.Where(p => p is not IoType84Provider and not IBackgroundDeviceProvider))
        {
            var statuses = await provider.PollAsync();
            Assert.DoesNotContain(statuses, s => s.Kind == "keyboard");
        }
        Assert.Empty(hid.Opened);

        var rig = Make();
        rig.Hid.ByPath[Target] = Device(Reply(75));
        Assert.Equal(75, Assert.Single(await rig.Provider.PollAsync()).Level);
        Assert.Equal(Target, Assert.Single(rig.Hid.Opened));
    }

    [Fact]
    public void TheReaderIsRegisteredUnderItsOwnFamilyNextToTheX66()
    {
        var names = ProviderRegistry.AdmittedNames.ToList();
        Assert.Equal(names.IndexOf("attackshark_x66") + 1, names.IndexOf("io_type84"));
        Assert.Contains("io_type84", HaloBattery.Core.Presentation.SettingsParityCatalog.FamilyNames);
    }

    private sealed class FixedCaps(HidReportLengths? lengths) : IGenericHidReportCaps
    {
        public HidReportLengths? Get(byte[] path) => lengths;
    }

    [Fact]
    public async Task TheWindowsReportLengthsOfTheReceiverAreAccepted()
    {
        // ferloom/Wireless-Device-Battery-Monitor #664 / krisgfx9 #2323: interface 3 FF60:0061 is 33/33/0.
        var rig = Make(caps: new FixedCaps(new(33, 33, 0)));
        rig.Hid.ByPath[Target] = Device(Reply(75));
        Assert.Equal(75, Assert.Single(await rig.Provider.PollAsync()).Level);
    }

    [Theory]
    [InlineData(33, 9)]
    [InlineData(9, 33)]
    public async Task AShorterReportIsNeverAsked(int input, int output)
    {
        var rig = Make(caps: new FixedCaps(new(input, output, 0)));
        Assert.Empty(await rig.Provider.PollAsync());
        Assert.Empty(rig.Hid.Opened);
        Assert.Contains(rig.Provider.Diagnostics, line => line.Contains("report lengths shorter than 33 bytes", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UnknownReportLengthsAreAsked()
    {
        var rig = Make(caps: new FixedCaps(null));
        rig.Hid.ByPath[Target] = Device(Reply(75));
        Assert.Equal(75, Assert.Single(await rig.Provider.PollAsync()).Level);
    }

    [Fact]
    public async Task TheExchangeIsWrittenToDiagnosticsAndRepeatedUntilTheNextQuestion()
    {
        var rig = Make();
        rig.Hid.ByPath[Target] = Device(Reply(0x4b));
        await rig.Provider.PollAsync();
        string[] exchange =
        [
            "  sent 00aa10180000000100000000 (33 bytes) -> 33",
            "  reply 551018000000010000000000 (32 bytes)",
            "  -> 75%, charge byte 00 (on battery)",
        ];
        Assert.Equal(["[IO Type 84] 0c45:fefe iface=3 \"Type 84 Magnetic Pro BL 2.4G\"", .. exchange], rig.Provider.Diagnostics);
        rig.Clock.Now += 120;
        await rig.Provider.PollAsync();
        Assert.Contains("  last question 120 s ago:", rig.Provider.Diagnostics);
        Assert.Contains("    sent 00aa10180000000100000000 (33 bytes) -> 33", rig.Provider.Diagnostics);
        Assert.Contains("    -> 75%, charge byte 00 (on battery)", rig.Provider.Diagnostics);
    }

    [Fact]
    public async Task TheGateIsCreatedOnlyOnceTheReceiverIsSeenAndDisposedOnlyIfOwned()
    {
        var clock = new ReceiverClock();
        var hid = new ScriptedHidTransport() { Clock = clock };
        var created = new List<MchoseFakeActivity>();
        var provider = new IoType84Provider(hid, clock, activityFactory: () => { var gate = new MchoseFakeActivity { IsActive = false }; created.Add(gate); return gate; });
        Assert.Empty(await provider.PollAsync());
        Assert.Empty(created);                                     // no receiver: no listener
        hid.Devices.AddRange(Layout());
        await provider.PollAsync(); await provider.PollAsync();
        var owned = Assert.Single(created);
        Assert.Equal(1, owned.Subscribers);
        provider.Dispose();
        Assert.Equal((1, 0), (owned.Disposals, owned.Subscribers));

        var rig = Make(active: false);
        await rig.Provider.PollAsync();
        Assert.Equal(1, rig.Gate.Subscribers);
        rig.Provider.Dispose();
        Assert.Equal((0, 0), (rig.Gate.Disposals, rig.Gate.Subscribers));   // an injected gate is unsubscribed, not disposed
    }

    [Fact]
    public async Task NothingIsEverWrittenToTheStreamNode()
    {
        var rig = Make();
        rig.Hid.ByPath[Target] = Device(Reply(75));
        await rig.Provider.PollAsync();
        rig.Clock.Now += 301; rig.Hid.ByPath[Target] = new ScriptedHidDevice();
        await rig.Provider.PollAsync();
        Assert.All(rig.Hid.Opened, path => Assert.Equal(Target, path));
    }
}
