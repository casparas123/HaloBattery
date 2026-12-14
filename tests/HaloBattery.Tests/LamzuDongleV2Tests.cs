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

    // #766: the reporter's "LAMZU Orbital 8K Dongle" (37B0:0048, the LM20 receiver) lists the
    // same collections; only interface 2's ffff:0000 is opened, under its own icon.
    private static HidDeviceInfo[] Orbital() =>
    [
        Info(0x37b0, 0x0048, "o-if0", 0x0001, 0x02, 0, "LAMZU Orbital 8K Dongle"),
        Info(0x37b0, 0x0048, "o-if1a", 0x000c, 0x01, 1, "LAMZU Orbital 8K Dongle"),
        Info(0x37b0, 0x0048, "o-if1b", 0x0001, 0x80, 1, "LAMZU Orbital 8K Dongle"),
        Info(0x37b0, 0x0048, "o-if1c", 0xffa0, 0x01, 1, "LAMZU Orbital 8K Dongle"),
        Info(0x37b0, 0x0048, "o-if1d", 0xffff, 0x01, 1, "LAMZU Orbital 8K Dongle"),
        Info(0x37b0, 0x0048, "o-if1e", 0x0001, 0x06, 1, "LAMZU Orbital 8K Dongle"),
        Info(0x37b0, 0x0048, "o-if2", 0xffff, 0x00, 2, "LAMZU Orbital 8K Dongle"),
    ];

    [Fact]
    public async Task OrbitalDongleIsReadOnItsInterfaceTwoCollectionUnderItsOwnIcon()
    {
        var o = Orbital(); var s = new List<HidReplayStep> { Enum(0x37b0, o) }; MayaQuery(s, o[6], AuroraReply(71, 1));
        var t = new AuroraMouseTransport(s); var r = Assert.Single(await new LamzuDongleV2Provider(t, t.Clock).PollAsync());
        Assert.Equal(("lamzu:37b00048", "LAMZU Orbital 8K Dongle", (int?)71, true, true, "mouse"), (r.Key, r.Name, r.Level, r.Charging, r.Online, r.Kind)); t.Complete();
    }

    [Fact]
    public async Task BothReceiversGetTheirOwnIconAndAsleepHold()
    {
        var d = Dongle(); var o = Orbital(); HidDeviceInfo[] all = [.. d, .. o];
        var s = new List<HidReplayStep> { Enum(0x37b0, all) }; MayaQuery(s, d[5], AuroraReply(60)); MayaQuery(s, o[6], AuroraReply(40));
        s.Add(Enum(0x37b0, all)); MayaQuery(s, d[5], AuroraReply(59)); MayaQuery(s, o[6], null);
        var t = new AuroraMouseTransport(s); var p = new LamzuDongleV2Provider(t, t.Clock);
        Assert.Equal(["lamzu:37b0002e", "lamzu:37b00048"], (await p.PollAsync()).Select(r => r.Key));
        var second = await p.PollAsync();
        Assert.Equal((59, true, false), (second.Single(r => r.Key == "lamzu:37b0002e").Level ?? -1, second.Single(r => r.Key == "lamzu:37b0002e").Online, second.Single(r => r.Key == "lamzu:37b0002e").Asleep));
        Assert.Equal((40, false, true), (second.Single(r => r.Key == "lamzu:37b00048").Level ?? -1, second.Single(r => r.Key == "lamzu:37b00048").Online, second.Single(r => r.Key == "lamzu:37b00048").Asleep));
        t.Complete();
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
    // #766: with the cable in, the reporter's mouse also enumerates as 37B0:0044 "LAMZU Maya X V2"
    // (same ffff:0000 on interface 2) next to the Orbital dongle, which then gets no a1 reply.
    private static HidDeviceInfo[] MayaXCable() =>
    [
        Info(0x37b0, 0x0044, "c-if0", 0x0001, 0x02, 0, "LAMZU Maya X V2"),
        Info(0x37b0, 0x0044, "c-if1a", 0x0001, 0x06, 1, "LAMZU Maya X V2"),
        Info(0x37b0, 0x0044, "c-if1b", 0xffa0, 0x01, 1, "LAMZU Maya X V2"),
        Info(0x37b0, 0x0044, "c-if1c", 0xffff, 0x01, 1, "LAMZU Maya X V2"),
        Info(0x37b0, 0x0044, "c-if2", 0xffff, 0x00, 2, "LAMZU Maya X V2"),
    ];

    [Fact]
    public async Task MayaXV2CableWinsAndKeepsTheOrbitalIcon()
    {
        var o = Orbital(); var c = MayaXCable(); HidDeviceInfo[] all = [.. o, .. c];
        var s = new List<HidReplayStep> { Enum(0x37b0, all) }; MayaQuery(s, c[4], AuroraReply(96, 1));
        var t = new AuroraMouseTransport(s); var r = Assert.Single(await new LamzuDongleV2Provider(t, t.Clock).PollAsync());
        Assert.Equal(("lamzu:37b00048", "LAMZU Maya X V2 (wired)", (int?)96, true, true), (r.Key, r.Name, r.Level, r.Charging, r.Online)); t.Complete();
    }

    [Theory]
    [InlineData(0x0044)] [InlineData(0x0050)] [InlineData(0x0052)] [InlineData(0x0056)] [InlineData(0x0058)] [InlineData(0x005a)]
    public void Lm20CablesShareTheOrbitalKeyAndTheThornCableKeepsItsOwn(int pid)
    {
        Assert.Equal("lamzu:37b00048", LamzuDongleV2Provider.KeyFor((ushort)pid));
        Assert.True(LamzuDongleV2Provider.IsCable((ushort)pid));
        Assert.Equal("lamzu:37b0002e", LamzuDongleV2Provider.KeyFor(0x0040));
    }
}
