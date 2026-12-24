using System.Security.Cryptography;
using HaloBattery.Core.Abstractions;
using HaloBattery.Core.Providers.Vendors;
using HaloBattery.Core.Transport;
using HaloBattery.Tests.Golden;
using Xunit;
using static HaloBattery.Tests.ReceiverPushWire;

namespace HaloBattery.Tests;

// #929: the Remotto MadMouse ships on the EWEADN X23 Pro's receiver (04F3:026F, product
// string 'MadMouse') with a 136-byte feature collection (if1 000A:0000 0/0/136, two owners'
// dumps in krisgfx9/Wireless-Device-Battery-Monitor#1453). The reader accepts exactly 136 next
// to 32, sizes its one GET feature 5 to the collection, and names the icon by product string.
public sealed class Device929MadMouseTests
{
    private static string Key(HidDeviceInfo info) => "eweadn_ydx:" + Convert.ToHexString(SHA1.HashData(EndgameWeProvider.ReceiverPath(info.Path))).ToLowerInvariant()[..12];

    private static HidDeviceInfo Mad(HidDeviceInfo info, string? product = "MadMouse") => info with { Product = product };

    // The reporter's HID list: if0 0001:0002, if1 000C:0001, 0001:0080, 000A:0000, 0001:0006,
    // 000A:0000. Only the two 000A:0000 collections on interface 1 are ever opened. The
    // feature (136) collection is enumerated FIRST.
    private static (HidDeviceInfo Feature, HidDeviceInfo Input, HidDeviceInfo[] All) Reporter(string? product = "MadMouse")
    {
        var feature = Mad(Ydx(collection: 4), product); var input = Mad(Ydx(collection: 6), product);
        HidDeviceInfo Other(string path, int page, int usage, int iface) => Info(0x04f3, 0x026f, path, page, usage, iface, product);
        return (feature, input, [Other("mouse0", 1, 2, 0), Other("consumer", 0xc, 1, 1), Other("system", 1, 0x80, 1), feature, Other("keyboard", 1, 6, 1), input]);
    }

    private static void MadSetup(List<HidReplayStep> s, HidDeviceInfo feature, HidDeviceInfo input, int featureLength = 136)
    {
        s.Add(Open(feature, "f")); s.Add(Lengths(feature: featureLength, id: "f"));
        s.Add(Open(input, "i")); s.Add(Lengths(input: 32, id: "i"));
        s.Add(Nonblock(true, "i")); s.Add(Read(32, 0, id: "i")); s.Add(Nonblock(false, "i"));
        s.Add(Feature(5, 136, new byte[136], "f"));
    }

    private static EweadnYdxProvider Provider(ReceiverPushTransport t) => new(t, t.Clock, monotonicSeconds: () => t.Clock.Milliseconds / 1000d);

    [Theory]
    [InlineData(0, 80, false)]
    [InlineData(1, 80, true)]
    [InlineData(2, 100, false)]
    public async Task ReporterLayoutSendsOneGetFeatureFiveOf136BytesAndReadsInputFour(byte charge, int level, bool charging)
    {
        var (feature, input, all) = Reporter();
        var s = new List<HidReplayStep> { Enum(0x04f3, all) };
        MadSetup(s, feature, input);
        s.Add(Read(32, 100, YdxStatus(0x50, charge), "i"));
        s.Add(Close("f")); s.Add(Close("i"));
        var t = new ReceiverPushTransport(s); var p = Provider(t);
        var r = Assert.Single(await p.PollAsync());
        Assert.Equal(("Remotto MadMouse", level, charging, true, true, true, "mouse"), (r.Name, r.Level, r.Charging, r.Online, r.ChargingKnown, r.WakeOnInput, r.Kind));
        Assert.Equal(Key(feature), r.Key);
        Assert.StartsWith("eweadn_ydx:", r.Key);
        Assert.Equal(Key(input), r.Key);
        t.Complete();
    }

    [Fact]
    public async Task ReporterLayoutDiagnosticsPrintEachCollectionsLengthsAndRole()
    {
        var (feature, input, all) = Reporter();
        var s = new List<HidReplayStep> { Enum(0x04f3, all) };
        MadSetup(s, feature, input);
        s.Add(Read(32, 100, YdxStatus(0x50), "i"));
        s.Add(Close("f")); s.Add(Close("i"));
        var t = new ReceiverPushTransport(s); var p = Provider(t);
        await p.PollAsync();
        Assert.Equal(new[]
        {
            "[EWEADN YDX] Remotto MadMouse 04f3:026f (2 collections)",
            "  collection 1: in/out/feature 0/0/136 -> feature",
            "  collection 2: in/out/feature 32/0/0 -> input",
            "  input 04: 04 01 00 01 50 00 00 00 01 11",
        }, p.Diagnostics);
        t.Complete();
    }

    [Theory]
    [InlineData(64)]
    [InlineData(135)]
    [InlineData(137)]
    [InlineData(33)]
    public async Task OtherFeatureLengthsStayUnsupportedAndSendNothing(int length)
    {
        var (feature, input, all) = Reporter();
        // Opened, classified, closed: no drain, no GET feature 5, the input side never opened.
        var t = new ReceiverPushTransport([Enum(0x04f3, all), Open(feature, "f"), Lengths(feature: length, id: "f"), Close("f")]);
        var p = Provider(t);
        var r = Assert.Single(await p.PollAsync());
        Assert.Equal(("Remotto MadMouse", (int?)null, false), (r.Name, r.Level, r.Online));
        Assert.Contains($"  collection 1: in/out/feature 0/0/{length} -> unsupported", p.Diagnostics);
        Assert.Contains("  ambiguous or unsupported report contracts", p.Diagnostics);
        Assert.Empty(p.SnapshotState().Last);
        t.Complete();
    }

    [Fact]
    public async Task UnknownLengthsPrintUnknownAndStayUnsupported()
    {
        var (feature, input, all) = Reporter();
        var t = new ReceiverPushTransport([Enum(0x04f3, all), Open(feature, "f"), new(HidReplayOperation.GetReportLengths) { DeviceId = "f", ReportLengths = null }, Close("f")]);
        var p = Provider(t);
        Assert.Single(await p.PollAsync());
        Assert.Equal(new[] { "[EWEADN YDX] Remotto MadMouse 04f3:026f (2 collections)", "  collection 1: in/out/feature unknown -> unsupported", "  ambiguous or unsupported report contracts" }, p.Diagnostics);
        t.Complete();
    }

    [Fact]
    public async Task TwoFeature136CollectionsAreAmbiguousAndSendNothing()
    {
        var a = Mad(Ydx(collection: 4)); var b = Mad(Ydx(collection: 6));
        var t = new ReceiverPushTransport([Enum(0x04f3, a, b), Open(a, "a"), Lengths(feature: 136, id: "a"), Open(b, "b"), Lengths(feature: 136, id: "b"), Close("a"), Close("b")]);
        var p = Provider(t);
        var r = Assert.Single(await p.PollAsync());
        Assert.Null(r.Level); Assert.False(r.Online);
        Assert.Equal(new[] { "[EWEADN YDX] Remotto MadMouse 04f3:026f (2 collections)", "  collection 1: in/out/feature 0/0/136 -> feature", "  collection 2: in/out/feature 0/0/136 -> feature", "  ambiguous or unsupported report contracts" }, p.Diagnostics);
        t.Complete();
    }

    [Fact]
    public async Task X23ProLayoutKeepsGetFeatureFiveOf32BytesAndItsName()
    {
        // Another product string on the same receiver: unchanged trace (Feature(5, 32)) and name.
        var i = Mad(Ydx(), "Wireless Receiver"); var f = Mad(Ydx(collection: 4), "Wireless Receiver");
        var s = new List<HidReplayStep> { Enum(0x04f3, i, f) };
        s.Add(Open(i, "i")); s.Add(Lengths(input: 32, id: "i")); s.Add(Open(f, "f")); s.Add(Lengths(feature: 32, id: "f"));
        s.Add(Nonblock(true, "i")); s.Add(Read(32, 0, id: "i")); s.Add(Nonblock(false, "i"));
        s.Add(Feature(5, 32, new byte[32], "f"));
        s.Add(Read(32, 100, YdxStatus(0x50), "i"));
        s.Add(Close("i")); s.Add(Close("f"));
        var t = new ReceiverPushTransport(s); var p = Provider(t);
        var r = Assert.Single(await p.PollAsync());
        Assert.Equal(("EWEADN X23 Pro", 80, true), (r.Name, r.Level, r.Online));
        Assert.Equal(Key(i), r.Key);
        Assert.Equal(new[]
        {
            "[EWEADN YDX] X23 Pro 04f3:026f (2 collections)",
            "  collection 1: in/out/feature 32/0/0 -> input",
            "  collection 2: in/out/feature 0/0/32 -> feature",
            "  input 04: 04 01 00 01 50 00 00 00 01 11",
        }, p.Diagnostics);
        t.Complete();
    }

    [Theory]
    [InlineData("MadMouse", "Remotto MadMouse")]
    [InlineData(" madmouse ", "Remotto MadMouse")]
    [InlineData("MADMOUSE", "Remotto MadMouse")]
    [InlineData("MadMouse Neo", "EWEADN X23 Pro")]
    [InlineData("Mad Mouse", "EWEADN X23 Pro")]
    [InlineData("", "EWEADN X23 Pro")]
    [InlineData(null, "EWEADN X23 Pro")]
    public void NameComesOnlyFromTheExactMadMouseProductString(string? product, string expected)
    {
        Assert.Equal(expected, EweadnYdxProvider.DisplayName([Mad(Ydx(), product), Mad(Ydx(collection: 4), product)]));
    }

    [Fact]
    public async Task DeferredMadMouseKeepsItsKeyAndUsesTheMadMouseName()
    {
        var (feature, input, all) = Reporter();
        var t = new ReceiverPushTransport([Enum(0x04f3, all), Enum(0x04f3, all)]);
        int calls = 0;
        // First Now() sets the deadline, every later one is past it: deferred, nothing opened.
        var p = new EweadnYdxProvider(t, t.Clock, monotonicSeconds: () => calls++ == 0 ? 0 : 2);
        var fresh = Assert.Single(await p.PollAsync());
        Assert.Equal(("Remotto MadMouse", true, false), (fresh.Name, fresh.PollingStale, fresh.Online));
        Assert.Equal(Key(feature), fresh.Key);
        // A cached reading under the old name (e.g. from before) is shown under the new name.
        p.RestoreState(new(0, new Dictionary<string, DeviceStatus> { { Key(feature), new(Key(feature), "EWEADN X23 Pro", 55, false, true, "eweadn_ydx", Kind: "mouse") } }));
        calls = 0;
        var cached = Assert.Single(await p.PollAsync());
        Assert.Equal(("Remotto MadMouse", 55, true, false), (cached.Name, cached.Level, cached.PollingStale, cached.Online));
        t.Complete();
    }
}
