using HaloBattery.Core.Providers.Vendors;
using HaloBattery.Core.Transport;
using HaloBattery.Tests.Golden;
using Xunit;
using static HaloBattery.Tests.AuroraMouseWire;

namespace HaloBattery.Tests;

// #725: LAMZU 8K Dongle V2 (37B0:002E), shared by the Maya M and Thorn V2 (54H20) in
// LAMZU's own model table, read with the Maya X / WLmouse Aurora feature exchange.
public sealed class LamzuDongleV2Tests
{
    // The reporter's whole receiver from the #725 diagnostics: the battery collection is the
    // ffff:0000 one on interface 2; interface 1 also carries ffa0:0001 and ffff:0001.
    private static HidDeviceInfo[] Dongle(string prefix = "") =>
    [
        Info(0x37b0, 0x002e, prefix + "if1a", 0x0001, 0x06, 1, "LAMZU 8K Dongle V2 Dongle"),
        Info(0x37b0, 0x002e, prefix + "if1b", 0x000c, 0x01, 1, "LAMZU 8K Dongle V2 Dongle"),
        Info(0x37b0, 0x002e, prefix + "if1c", 0x0001, 0x80, 1, "LAMZU 8K Dongle V2 Dongle"),
        Info(0x37b0, 0x002e, prefix + "if1d", 0xffa0, 0x01, 1, "LAMZU 8K Dongle V2 Dongle"),
        Info(0x37b0, 0x002e, prefix + "if1e", 0xffff, 0x01, 1, "LAMZU 8K Dongle V2 Dongle"),
        Info(0x37b0, 0x002e, prefix + "if2", 0xffff, 0x00, 2, "LAMZU 8K Dongle V2 Dongle"),
    ];

    [Fact]
    public async Task ReceiverIsReadOnlyOnItsInterfaceTwoCollectionUnderANeutralName()
    {
        var d = Dongle(); var s = new List<HidReplayStep> { Enum(0x37b0, d) }; MayaQuery(s, d[5], AuroraReply(60));
        var t = new AuroraMouseTransport(s); var r = Assert.Single(await new LamzuDongleV2Provider(t, t.Clock).PollAsync());
        Assert.Equal(("lamzu:37b0002e", "LAMZU 8K Dongle V2", (int?)60, false, true, "mouse"), (r.Key, r.Name, r.Level, r.Charging, r.Online, r.Kind)); t.Complete();
    }

    [Fact]
    public async Task ThornV2CableWinsAndKeepsTheReceiversIcon()
    {
        var d = Dongle(); var cable = Info(0x37b0, 0x0040, "cable", 0xffff, 0x00, 2, "LAMZU THORN V2"); var s = new List<HidReplayStep> { Enum(0x37b0, [.. d, cable]) };
        MayaQuery(s, cable, AuroraReply(88, 1)); var t = new AuroraMouseTransport(s); var r = Assert.Single(await new LamzuDongleV2Provider(t, t.Clock).PollAsync());
        Assert.Equal(("lamzu:37b0002e", "LAMZU Thorn V2 (wired)", (int?)88, true), (r.Key, r.Name, r.Level, r.Charging)); t.Complete();
    }

    [Fact]
    public async Task SilentReceiverKeepsTheLastReadingAsleepBelowThreeHundredSeconds()
    {
        var d = Dongle(); var s = new List<HidReplayStep> { Enum(0x37b0, d) }; MayaQuery(s, d[5], AuroraReply(55)); s.Add(Enum(0x37b0, d)); MayaQuery(s, d[5], null);
        s.Add(Enum(0x37b0, d)); MayaQuery(s, d[5], null);
        var t = new AuroraMouseTransport(s); var p = new LamzuDongleV2Provider(t, t.Clock); await p.PollAsync();
        var kept = Assert.Single(await p.PollAsync()); Assert.Equal((55, false, true), (kept.Level ?? -1, kept.Online, kept.Asleep));
        t.Clock.Milliseconds += 300000; Assert.Empty(await p.PollAsync()); t.Complete();
    }

    [Fact]
    public async Task TachiAndOtherLamzuIdsAreNeverOpened()
    {
        // The Tachi (37B0:000C) stays with its own held reader; other 37B0 ids aren't claimed.
        var t = new AuroraMouseTransport([Enum(0x37b0, Tachi(), Info(0x37b0, 0x0032, "thorn-v2-other-receiver"), Info(0x37b0, 0x002c, "maya-m-cable"))]);
        Assert.Empty(await new LamzuDongleV2Provider(t, t.Clock).PollAsync()); t.Complete();
    }

    [Fact]
    public async Task AReplyFromAnotherExchangeIsLoggedOnce()
    {
        var d = Dongle(); var other = AuroraReply(); other[6] = 0x08; var s = new List<HidReplayStep> { Enum(0x37b0, d), Open(d[5]), Send(), Feature(other) };
        for (int i = 0; i < 9; i++) s.Add(Feature(other)); s.Add(Close());
        var t = new AuroraMouseTransport(s); var p = new LamzuDongleV2Provider(t, t.Clock); Assert.Empty(await p.PollAsync());
        Assert.Single(p.Diagnostics, line => line.StartsWith("    other reply: ", StringComparison.Ordinal)); t.Complete();
    }
}
