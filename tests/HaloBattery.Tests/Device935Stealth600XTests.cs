using System.Text;
using HaloBattery.Core.Providers.Vendors;
using HaloBattery.Core.Transport;
using Xunit;
using static HaloBattery.Tests.TurtleBeachTestWire;

namespace HaloBattery.Tests;

/// <summary>#935: the Turtle Beach Stealth 600X Gen 3 transmitter 10F5:223C. It gets only the GSI record ask
/// (and its fresh-token retry), the request an owner captured from Swarm II reading the sibling 2232
/// (krisgfx9/Wireless-Device-Battery-Monitor issue #243); never the SInf opener or the RACE 0x9942 CoAP tunnel.
/// The 2232 itself stays release-held.</summary>
public sealed class Device935Stealth600XTests
{
    // The reporter's Diagnostics (Halo 2.1.1), in this order:
    //   VID=10f5 PID=223c if=3 usage=000c:0001 'Turtle Beach Corp' 'Stealth 600X Gen 3'
    //   VID=10f5 PID=223c if=3 usage=ff13:0001 'Turtle Beach Corp' 'Stealth 600X Gen 3'
    private static HidDeviceInfo Collection(string path, int page, int pid = 0x223c) =>
        new(Encoding.UTF8.GetBytes(path), 0x10f5, (ushort)pid, "SN", 0, "Turtle Beach Corp", "Stealth 600X Gen 3", (ushort)page, 1, 3);

    // The GSI record text from the owner's capture on the 2232 (71 % in Swarm II, "250" 1 with the cable in).
    // Only the JSON was published, not the reports' RACE/CoAP header bytes, so the frames carry the JSON alone.
    private static string Record(string level, string charging) =>
        "{\"OR\":\"GSI\",\"KVP\":{\"200\":\"1\",\"210\":\"0\",\"220\":\"My Headset\",\"230\":\"1\",\"240\":\"" + level +
        "\",\"250\":\"" + charging + "\",\"260\":\"50\",\"270\":\"0\",\"280\":\"4\",\"290\":\"1\",\"2a0\":\"100\",\"2b0\":\"86\",\"2c0\":\"50\"}}";

    // GET /GSI with Observe, as Swarm II sends it, then the same ask with the fresh token.
    private static readonly byte[] GsiAsk = Convert.FromHexString(
        "061800055a140002994801441404000000000000006100534753490000000000000000000000000000000000000000000000000000000000000000000000");
    private static readonly byte[] GsiFreshAsk = Convert.FromHexString(
        "061800055a140002994801441101000000000000006100534753490000000000000000000000000000000000000000000000000000000000000000000000");

    [Theory]
    [InlineData("71", "0", 71, false)]
    [InlineData("82", "1", 82, true)]
    public async Task ReporterLayoutGetsOnlyTheGsiAskOnTheVendorCollectionAndReadsLevelAndCharging(string level, string charging, int expected, bool expectedCharging)
    {
        // The consumer collection comes FIRST, so a looser collection pick would open it instead.
        var consumer = Collection("223c-consumer", 0x000c); var vendor = Collection("223c-vendor", 0xff13);
        var steps = new List<TurtleBeachTestStep> { Enum(consumer, vendor), Open(vendor), Write(GsiAsk), Input() };
        steps.AddRange(Frames(Record(level, charging)).Select(frame => Input(frame))); steps.Add(Close());
        var f = new TurtleBeachTestFixture(steps); var p = f.Provider(); var r = Assert.Single(await p.PollAsync());
        Assert.Equal(("turtlebeach:stealth600x", "Turtle Beach Stealth 600X Gen 3", (int?)expected, expectedCharging, true, true),
            (r.Key, r.Name, r.Level, r.Charging, r.ChargingKnown, r.Online));
        Assert.Contains("    (asking GSI only, the request Swarm II sends this model)", p.Diagnostics);
        Assert.Contains("    GSI: 3 replies", p.Diagnostics);
        Assert.DoesNotContain(p.Diagnostics, line => line.Contains("not a known model", StringComparison.Ordinal) || line.Contains("release hold", StringComparison.Ordinal));
        Assert.Equal(new double[] { 60, 60, 60, 60 }, f.Clock.Delays); f.Complete();
    }

    [Fact]
    public async Task SilentTransmitterGetsGsiThenTheShortFreshRetryAndNoCoapTunnel()
    {
        // Headset switched off: the owner saw no fragment at all. After the 16 GSI reads only the 5-read fresh
        // ask follows; no SInf before it and no RACE 0x9942 enable after it.
        var vendor = Collection("223c-vendor", 0xff13); var steps = new List<TurtleBeachTestStep> { Enum(vendor), Open(vendor), Write(GsiAsk) };
        for (int i = 0; i < 16; i++) steps.Add(Input());
        steps.Add(Write(GsiFreshAsk)); for (int i = 0; i < 5; i++) steps.Add(Input()); steps.Add(Close());
        var f = new TurtleBeachTestFixture(steps); var r = Assert.Single(await f.Provider().PollAsync());
        Assert.Equal(("turtlebeach:stealth600x", (int?)null, true, false), (r.Key, r.Level, r.Online, r.ChargingKnown));
        Assert.Equal(21, f.Clock.Delays.Count); f.Complete();
    }

    [Fact]
    public async Task ReleaseHeld2232NextToThe223cIsStillNeverOpened()
    {
        var held = Collection("2232-vendor", 0xff13, 0x2232); var vendor = Collection("223c-vendor", 0xff13);
        var steps = new List<TurtleBeachTestStep> { Enum(held, vendor), Open(vendor), Write(GsiAsk) };
        steps.AddRange(Frames(Record("47", "0")).Select(frame => Input(frame))); steps.Add(Close());
        var f = new TurtleBeachTestFixture(steps); var p = f.Provider(); var r = Assert.Single(await p.PollAsync());
        Assert.Equal(("turtlebeach:stealth600x", (int?)47), (r.Key, r.Level));
        Assert.Contains("[TurtleBeach] pid=2232: release hold; not opening", p.Diagnostics); f.Complete();
    }
}
