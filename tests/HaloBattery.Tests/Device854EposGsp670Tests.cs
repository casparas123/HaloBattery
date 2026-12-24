using HaloBattery.Core.Abstractions;
using HaloBattery.Core.Config;
using HaloBattery.Core.Presentation;
using HaloBattery.Core.Providers;
using HaloBattery.Core.Providers.Generic;
using HaloBattery.Core.Transport;

namespace HaloBattery.Tests;

/// <summary>EPOS | Sennheiser GSP 670 on its GSA 70 dongle (#854). Two owners' Diagnostics list
/// 1395:0300 "EPOS GSA 70" with interface 5 carrying 000C:0001 and the vendor collection FFFF:0001.
/// The frames are from @Trollam's USB capture of EPOS Gaming Suite reading the battery (the suite
/// showed 60 %): one 107-byte output report (report id 1) <c>01 EB FE 01 00 04 00 05 00 04 00 A5 00 12
/// 00 03 00</c> + zeros, answered by a 107-byte input report whose route [7] is 04 (from the headset),
/// body length [9] 06, command 12/03 echoed at [13..16] and the value at [17..18] (3C 00 = 60). The
/// bytes after the declared body are leftovers of earlier, longer answers.</summary>
public sealed class Device854EposGsp670Tests
{
    private const ushort EposVid = 0x1395, DonglePid = 0x0300;
    private const string Product = "EPOS GSA 70";

    // The vendor app's battery query, byte for byte: report id 1, then the frame, zero padded to 107 bytes.
    private static readonly byte[] QueryPrefix =
        [0x01, 0xEB, 0xFE, 0x01, 0x00, 0x04, 0x00, 0x05, 0x00, 0x04, 0x00, 0xA5, 0x00, 0x12, 0x00, 0x03, 0x00];

    private static byte[] Frame(params byte[] prefix) { var frame = new byte[107]; prefix.CopyTo(frame, 0); return frame; }

    // The capture's answer (identical all four times). The brief's decode elides where the later tail
    // bytes (28 00 .. 7D 00 00 00 10 00) sit, so the frame keeps the decoded prefix and zeros after it.
    private static readonly byte[] Answer = Frame(
        0x01, 0xEB, 0xFE, 0x01, 0x00, 0x04, 0x00, 0x04, 0x00, 0x06, 0x00, 0x5C, 0x00, 0x12, 0x00, 0x03, 0x00,
        0x3C, 0x00, 0x02, 0x00, 0x06, 0x00, 0x16, 0x00, 0x01, 0x00, 0x00, 0x00, 0x0B, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x01, 0x00, 0x01, 0x00, 0x24, 0x00);

    /// <summary>Other answers from the same capture: none of them is the battery answer.</summary>
    public static TheoryData<string, byte[]> OtherCapturedAnswers => new()
    {
        { "dongle route, cmd 01/03", Frame(0x01, 0xEB, 0xFE, 0x01, 0x00, 0x04, 0x00, 0x00, 0x00, 0x0A, 0x00, 0xE5, 0x00, 0x01, 0x00, 0x03, 0x00, 0x03, 0x00, 0x0E, 0x00, 0x02, 0x00, 0x00) },
        { "headset route, cmd 01/03", Frame(0x01, 0xEB, 0xFE, 0x01, 0x00, 0x04, 0x00, 0x04, 0x00, 0x0A, 0x00, 0x59, 0x00, 0x01, 0x00, 0x03, 0x00, 0x03, 0x00, 0x02, 0x00, 0x06, 0x00, 0x16, 0x00, 0x01) },
        { "cmd 01/14, value 0x8a", Frame(0x01, 0xEB, 0xFE, 0x01, 0x00, 0x04, 0x00, 0x04, 0x00, 0x06, 0x00, 0x8D, 0x00, 0x01, 0x00, 0x14, 0x00, 0x8A, 0x00, 0x02, 0x00, 0x06, 0x00, 0x16, 0x00, 0x01) },
        { "cmd 0a/0c, value 0", Frame(0x01, 0xEB, 0xFE, 0x01, 0x00, 0x04, 0x00, 0x04, 0x00, 0x06, 0x00, 0x5A, 0x00, 0x0A, 0x00, 0x0C, 0x00, 0x00, 0x00, 0x02, 0x00, 0x06, 0x00, 0x16, 0x00, 0x01) },
        { "cmd 09/01, name GSP 670", Frame(0x01, 0xEB, 0xFE, 0x01, 0x00, 0x04, 0x00, 0x04, 0x00, 0x54, 0x00, 0x06, 0x00, 0x09, 0x00, 0x01, 0x00, 0x47, 0x00, 0x53, 0x00, 0x50, 0x00, 0x20, 0x00, 0x36, 0x00, 0x37, 0x00, 0x30, 0x00) },
    };

    private static byte[] AnswerWith(params (int Offset, byte Value)[] changes)
    {
        var frame = Answer.ToArray();
        foreach (var (offset, value) in changes) frame[offset] = value;
        return frame;
    }

    /// <summary>Frames that carry 3C 00 at [17] but are not the headset's battery answer: the value sits
    /// outside the declared body, comes from the dongle or the request route, answers another command,
    /// or is not a percentage.</summary>
    public static TheoryData<string, byte[]> NotABatteryAnswer => new()
    {
        { "body length 4: [17] is a leftover", AnswerWith((9, 0x04)) },
        { "dongle route 00", AnswerWith((7, 0x00)) },
        { "request route 05", AnswerWith((7, 0x05)) },
        { "command 12/04", AnswerWith((15, 0x04)) },
        { "command class 01/03", AnswerWith((13, 0x01)) },
        { "value high byte 01", AnswerWith((18, 0x01)) },
        { "level 101", AnswerWith((17, 101)) },
        { "report id 02", AnswerWith((0, 0x02)) },
        { "no EB FE magic", AnswerWith((1, 0x00)) },
    };

    private static HidDeviceInfo Entry(int iface, ushort page, ushort usage, string product = Product, ushort vid = EposVid, ushort pid = DonglePid) =>
        ScriptedHidTransport.Info($"path-{vid:x4}-{pid:x4}-{iface}-{page:x4}-{usage:x4}", vid, pid, page, usage, iface, product);

    /// <summary>The reporters' layout (#854 Diagnostics): 000C:0001 is listed before FFFF:0001.</summary>
    private static HidDeviceInfo[] ReporterLayout(string product = Product) =>
        [Entry(5, 0x000C, 0x0001, product), Entry(5, 0xFFFF, 0x0001, product)];

    private const string VendorPath = "path-1395-0300-5-ffff-0001";

    private static GenericHidProtocolProvider Provider(IHidTransport hid, IClock clock, IGenericHidReportCaps? caps = null) =>
        new("epos", hid, clock, caps);

    private static void AssertQuery(byte[] write)
    {
        Assert.Equal(107, write.Length);
        Assert.Equal(new byte[] { 0x01, 0xEB, 0xFE, 0x01, 0x00, 0x04, 0x00, 0x05, 0x00, 0x04, 0x00, 0xA5, 0x00, 0x12, 0x00, 0x03, 0x00 }, write[..17]);
        Assert.All(write[17..], b => Assert.Equal(0, b));
    }

    [Fact]
    public async Task ReadsTheCapturedAnswerOnTheVendorCollectionOnly()
    {
        var clock = new ReceiverClock();
        var hid = new ScriptedHidTransport(ReporterLayout()) { Clock = clock };
        var device = new ScriptedHidDevice(Answer);
        hid.Next.Enqueue(device);
        var provider = Provider(hid, clock);

        var status = Assert.Single(await provider.PollAsync());

        Assert.Equal([VendorPath], hid.Opened);
        AssertQuery(Assert.Single(device.Writes));
        Assert.Equal(QueryPrefix, device.Writes[0][..17]);
        Assert.Empty(device.Features);
        Assert.Equal((107, 100), device.ReadCalls[0]);
        Assert.Equal(("epos:0300", "EPOS GSP 670", "headset"), (status.Key, status.Name, status.Kind));
        Assert.Equal((60, false, false, true, false), (status.Level, status.Charging, status.ChargingKnown, status.Online, status.Asleep));
        Assert.Equal(1, device.Closed);
        Assert.Equal(
        [
            "[epos] sent 01ebfe0100040005000400a50012000300000000 (107 bytes)",
            "[epos] reply 01ebfe01000400040006005c00120003003c0002 (107 bytes)",
            "[epos] read: 60%"
        ], provider.Diagnostics);
    }

    [Fact]
    public async Task OtherAnswersOfTheSessionAreSkippedAndTheBatteryAnswerStillRead()
    {
        var clock = new ReceiverClock();
        var hid = new ScriptedHidTransport(ReporterLayout()) { Clock = clock };
        var device = new ScriptedHidDevice([.. OtherCapturedAnswers.Select(row => (byte[])row[1]), Answer]);
        hid.Next.Enqueue(device);

        var status = Assert.Single(await Provider(hid, clock).PollAsync());

        Assert.Equal(60, status.Level);
        AssertQuery(Assert.Single(device.Writes));
        Assert.Equal(6, device.ReadCalls.Count);
    }

    [Theory]
    [MemberData(nameof(OtherCapturedAnswers))]
    public async Task AnotherCapturedAnswerAloneGivesNoLevel(string what, byte[] frame)
    {
        _ = what;
        var clock = new ReceiverClock();
        var hid = new ScriptedHidTransport(ReporterLayout()) { Clock = clock };
        var device = new ScriptedHidDevice(frame);
        hid.Next.Enqueue(device);
        var provider = Provider(hid, clock);

        Assert.Null(provider.Parse("reply", frame));
        Assert.Empty(await provider.PollAsync());
        // Both attempts send the same single query; nothing else is ever written.
        Assert.Equal(2, device.Writes.Count);
        Assert.All(device.Writes, AssertQuery);
        Assert.Equal(20, device.ReadCalls.Count);
    }

    [Theory]
    [MemberData(nameof(NotABatteryAnswer))]
    public async Task AFrameThatIsNotTheBatteryAnswerGivesNoLevel(string what, byte[] frame)
    {
        _ = what;
        var clock = new ReceiverClock();
        var hid = new ScriptedHidTransport(ReporterLayout()) { Clock = clock };
        hid.Next.Enqueue(new ScriptedHidDevice(frame));
        var provider = Provider(hid, clock);

        Assert.Null(provider.Parse("reply", frame));
        Assert.Empty(await provider.PollAsync());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(60)]
    [InlineData(100)]
    public void TheValueIsReadAsAPercentage(int level)
    {
        var provider = Provider(new ScriptedHidTransport(), new ReceiverClock());
        var reading = provider.Parse("reply", AnswerWith((17, (byte)level)));
        Assert.Equal(level, reading?.Level);
        Assert.False(reading?.ChargingKnown);
        Assert.False(reading?.Charging);
    }

    [Fact]
    public void ATruncatedAnswerGivesNoLevel()
    {
        var provider = Provider(new ScriptedHidTransport(), new ReceiverClock());
        Assert.Equal(60, provider.Parse("reply", Answer[..19])?.Level);
        Assert.Null(provider.Parse("reply", Answer[..18]));
        Assert.Null(provider.Parse("reply", []));
    }

    [Theory]
    [InlineData("EPOS GTW 270 Hybrid")]
    [InlineData("EPOS BTD 800")]
    [InlineData("Sennheiser")]
    [InlineData("")]
    public async Task AnotherEposProductStringIsNeverOpened(string product)
    {
        var clock = new ReceiverClock();
        var hid = new ScriptedHidTransport(ReporterLayout(product)) { Clock = clock };
        var device = new ScriptedHidDevice(Answer);
        hid.Next.Enqueue(device);
        Assert.Empty(await Provider(hid, clock).PollAsync());
        Assert.Empty(hid.Opened);
        Assert.Empty(device.Writes);
    }

    [Fact]
    public async Task TheProductMarkerMatchesIgnoringCase()
    {
        var clock = new ReceiverClock();
        var hid = new ScriptedHidTransport(ReporterLayout("Epos gsa 70")) { Clock = clock };
        hid.Next.Enqueue(new ScriptedHidDevice(Answer));
        Assert.Equal(60, Assert.Single(await Provider(hid, clock).PollAsync()).Level);
        Assert.Equal([VendorPath], hid.Opened);
    }

    [Fact]
    public async Task OtherCollectionsInterfacesAndIdsAreNeverOpened()
    {
        var clock = new ReceiverClock();
        var hid = new ScriptedHidTransport(
            Entry(5, 0x000C, 0x0001),                  // the dongle's consumer collection
            Entry(3, 0xFFFF, 0x0001),                  // the vendor collection on another interface
            Entry(4, 0xFFFF, 0x0001),
            Entry(5, 0xFF00, 0x0001),                  // another vendor page on interface 5
            Entry(5, 0xFFFF, 0x0002),                  // another usage
            Entry(5, 0xFFFF, 0x0001, pid: 0x0301),     // a neighbouring EPOS id
            Entry(5, 0xFFFF, 0x0001, vid: 0x1394))     // another vendor
        { Clock = clock };
        var device = new ScriptedHidDevice(Answer);
        hid.Next.Enqueue(device);
        Assert.Empty(await Provider(hid, clock).PollAsync());
        Assert.Empty(hid.Opened);
        Assert.Empty(device.Writes);
    }

    /// <summary>Near-miss collections of the same dongle (same VID/PID and product string) are
    /// enumerated before the right one, so each half of the collection gate is needed on its own.</summary>
    [Fact]
    public async Task NearMissCollectionsListedFirstAreNotUsed()
    {
        var clock = new ReceiverClock();
        var hid = new ScriptedHidTransport(
            Entry(5, 0xFFFF, 0x0002), Entry(5, 0xFF00, 0x0001), Entry(4, 0xFFFF, 0x0001), Entry(5, 0x000C, 0x0001),
            Entry(5, 0xFFFF, 0x0001))
        { Clock = clock };
        var device = new ScriptedHidDevice(Answer);
        hid.Next.Enqueue(device);

        Assert.Equal(60, Assert.Single(await Provider(hid, clock).PollAsync()).Level);
        Assert.Equal([VendorPath], hid.Opened);
        AssertQuery(Assert.Single(device.Writes));
    }

    [Fact]
    public async Task WindowsReportLengthsOf107IncludingTheReportIdAreAccepted()
    {
        var clock = new ReceiverClock();
        var hid = new ScriptedHidTransport(ReporterLayout()) { Clock = clock };
        var device = new ScriptedHidDevice(Answer);
        hid.Next.Enqueue(device);
        Assert.Equal(60, Assert.Single(await Provider(hid, clock, new FixedCaps(107, 107)).PollAsync()).Level);
        Assert.Equal([VendorPath], hid.Opened);
        AssertQuery(Assert.Single(device.Writes));
    }

    [Theory]
    [InlineData(65, 65)]
    [InlineData(106, 107)]
    [InlineData(107, 64)]
    public async Task OtherReportLengthsAreNeverOpened(int input, int output)
    {
        var clock = new ReceiverClock();
        var hid = new ScriptedHidTransport(ReporterLayout()) { Clock = clock };
        Assert.Empty(await Provider(hid, clock, new FixedCaps(input, output)).PollAsync());
        Assert.Empty(hid.Opened);
    }

    /// <summary>No answer (headset off, or the Gaming Suite took it): the last level stays, greyed as
    /// asleep with charging unknown, from the first miss until 300 s after it was read, then the icon goes.</summary>
    [Fact]
    public async Task NoAnswerKeepsTheLastLevelGreyedFor300SecondsThenOmitsIt()
    {
        var clock = new ReceiverClock { Now = 1000 };
        // No clock on the transport: reads take no fake time, so the bound is exact.
        var hid = new ScriptedHidTransport(ReporterLayout());
        hid.Next.Enqueue(new ScriptedHidDevice(Answer));
        var provider = Provider(hid, clock);
        Assert.Equal(60, Assert.Single(await provider.PollAsync()).Level);

        foreach (double at in new[] { 1001.0, 1299.0 })
        {
            clock.Now = at;
            var silent = new ScriptedHidDevice();
            hid.Next.Enqueue(silent);
            var kept = Assert.Single(await provider.PollAsync());
            Assert.Equal(("epos:0300", 60, false, true, false, false), (kept.Key, kept.Level, kept.Online, kept.Asleep, kept.Charging, kept.ChargingKnown));
            Assert.Equal(2, silent.Writes.Count);
        }

        clock.Now = 1300;
        hid.Next.Enqueue(new ScriptedHidDevice());
        Assert.Empty(await provider.PollAsync());
        Assert.Contains("[epos] no reply of the expected shape", provider.Diagnostics);
    }

    [Fact]
    public async Task NoAnswerWithNothingReadBeforeShowsNothing()
    {
        var clock = new ReceiverClock();
        var hid = new ScriptedHidTransport(ReporterLayout()) { Clock = clock };
        hid.Next.Enqueue(new ScriptedHidDevice());
        Assert.Empty(await Provider(hid, clock).PollAsync());
    }

    [Fact]
    public void IsItsOwnFamilyOnByDefault()
    {
        Assert.Equal([0x1395], GenericHidDefinitions.Get("epos").VendorIds);
        Assert.Contains("epos", GenericHidDefinitions.Names);
        var names = ProviderRegistry.AdmittedNames.ToList();
        Assert.Equal(names.IndexOf("hid_battery") - 1, names.IndexOf("epos"));
        Assert.Contains("epos", SettingsParityCatalog.FamilyNames);
        Assert.False(ProviderPolicy.IsOptIn("epos"));
    }

    private sealed class FixedCaps(int input, int output) : IGenericHidReportCaps
    {
        public HidReportLengths? Get(byte[] path) => new(input, output, 0);
    }
}
