using HaloBattery.Core.Providers.Generic;
using HaloBattery.Core.Providers.Vendors;
using HaloBattery.Core.Transport;
using HaloBattery.Tests.Golden;
using static HaloBattery.Tests.MchoseTestWire;

namespace HaloBattery.Tests;

// #937: Redragon Ucal Pro (K673 Pro) on the shared Compx receiver 3554:FA09. The reporter's file lists the receiver
// as 'CX' / '2.4G Wireless Receiver' with the interface-1 FF02:0002 collection whose output report is 20 bytes.
// Frames are the owner's hardware captures from mmaatteusz/redragon-k673-pro-protocol @5875b97c
// (docs/protocol.md, captures/battery-session.csv, tests/test_protocol.py), also used by BatteryHub 3.0's
// src/drivers/aula.rs @3b206260 tests. Frames marked synthetic are built here for one rejection or another model.
public sealed class RedragonK673Tests
{
    private static readonly byte[] IdentityRequestWire = Convert.FromHexString("1305010000000000000000000000000000000019");
    private static readonly byte[] IdentityReply = Convert.FromHexString("130501000A0300000000BA00001000000000" + "00F0");
    private static readonly byte[] Battery100 = Convert.FromHexString("130A0100040564010000000000000000000000" + "8C");
    private static readonly byte[] Battery99 = Convert.FromHexString("130A0100040563010000000000000000000000" + "8B");
    private static readonly byte[] Battery98 = Convert.FromHexString("130A0100040562010000000000000000000000" + "8A");
    // test_historical_cable_fixtures: 100 % with flags 11 (cable).
    private static readonly byte[] Battery100Cable = Convert.FromHexString("130A0100040564110000000000000000000000" + "9C");
    // test_reject_invalid: the unrelated 0A subtype 07.
    private static readonly byte[] Subtype07 = Convert.FromHexString("130A0100040700000000000000000000000000" + "29");

    private static HidDeviceInfo Receiver(int pid = 0xfa09, string product = "2.4G Wireless Receiver") =>
        Info(0x3554, pid, 0xff02, 2, 1, "k673-1-ff02-02", product);
    private sealed class Lengths(int? output) : IGenericHidReportCaps
    {
        public HidReportLengths? Get(byte[] path) => output is int value ? new(20, value, 0) : null;
    }
    private static MchoseKbProvider Provider(MchoseTestTransport test) => new(test, test.Clock, new Lengths(20));
    private static List<HidReplayStep> Enumerated(HidDeviceInfo info, params HidDeviceInfo[] mchose) => [Enumerate(0x3554, info), Enumerate(0x41e4, mchose)];
    /// <summary>The 13 4A query left unanswered (three tries), then the read-only identity query.</summary>
    private static List<HidReplayStep> SilentThenIdentity(HidDeviceInfo info) =>
        [Open(info), Mode(), .. KbSilent(), Close(), Open(info), Mode(), Send(IdentityRequestWire)];
    private static List<HidReplayStep> IdentityOnly(HidDeviceInfo info) => [Open(info), Mode(), Send(IdentityRequestWire)];
    private static List<HidReplayStep> SilentOnly(HidDeviceInfo info) => [Open(info), Mode(), .. KbSilent(), Close()];
    private static IEnumerable<HidReplayStep> Empty(int count) => Enumerable.Range(0, count).Select(_ => Read(20, 100));
    private static byte[] Frame(params byte[] head)
    {
        var frame = new byte[20]; head.CopyTo(frame, 0); frame[19] = (byte)(frame[..19].Sum(b => b) & 255); return frame;
    }

    [Fact]
    public void WireFramesMatchTheOwnersCaptures()
    {
        Assert.Equal(IdentityRequestWire, MchoseKbProvider.IdentityRequest());
        var model = MchoseKbProvider.ParseIdentity(IdentityReply); Assert.NotNull(model);
        Assert.Equal(new byte[] { 0x03, 0, 0, 0, 0, 0xba }, model); Assert.True(MchoseKbProvider.IsK673(model));
        Assert.Null(MchoseKbProvider.ParseK673Battery(IdentityReply)); Assert.Null(MchoseKbProvider.ParseIdentity(Battery100));
        Assert.Equal((100, 0x01), MchoseKbProvider.ParseK673Battery(Battery100));
        Assert.Equal((99, 0x01), MchoseKbProvider.ParseK673Battery(Battery99));
        Assert.Equal((98, 0x01), MchoseKbProvider.ParseK673Battery(Battery98));
        Assert.Equal((100, 0x11), MchoseKbProvider.ParseK673Battery(Battery100Cable));
        Assert.Null(MchoseKbProvider.ParseK673Battery(Subtype07));
        // The K673 ignores the BY 13 4A read: its notification is not a 13 4A reply, and that reply is not a notification.
        Assert.Null(MchoseKbProvider.ParseReply(Battery100)); Assert.Null(MchoseKbProvider.ParseK673Battery(KbReply(100)));
    }

    [Theory]
    [InlineData(0x01, false)] [InlineData(0x00, false)] [InlineData(0x11, true)] [InlineData(0x10, true)]
    public void CableIsBitSixteenOfTheFlags(int flags, bool cable) => Assert.Equal(cable, MchoseKbProvider.K673Cable(flags));

    [Fact]
    public void BrokenOrForeignFramesAreRejected()
    {
        for (int length = 0; length < 20; length++) { Assert.Null(MchoseKbProvider.ParseK673Battery(Battery98[..length])); Assert.Null(MchoseKbProvider.ParseIdentity(IdentityReply[..length])); }
        Assert.Null(MchoseKbProvider.ParseK673Battery([.. Battery98, 0])); Assert.Null(MchoseKbProvider.ParseIdentity([.. IdentityReply, 0]));
        foreach (int index in new[] { 0, 1, 2, 3, 4, 5, 19 }) { var bad = Battery98.ToArray(); bad[index] ^= 1; Assert.Null(MchoseKbProvider.ParseK673Battery(bad)); }
        foreach (int index in new[] { 0, 1, 2, 3, 19 }) { var bad = IdentityReply.ToArray(); bad[index] ^= 1; Assert.Null(MchoseKbProvider.ParseIdentity(bad)); }
        Assert.Null(MchoseKbProvider.ParseK673Battery(Frame(0x13, 0x0a, 1, 0, 4, 5, 101, 1)));   // synthetic: over 100
        Assert.Equal((100, 1), MchoseKbProvider.ParseK673Battery(Frame(0x13, 0x0a, 1, 0, 4, 5, 100, 1)));
        Assert.Null(MchoseKbProvider.ParseIdentity(Frame(0x13, 5, 1, 0, 0x0a)));   // synthetic: all-zero model
        Assert.False(MchoseKbProvider.IsK673(new byte[] { 0x03, 0, 0, 0, 0x03, 0x1a }));
    }

    [Fact]
    public async Task TheReportersLayoutIsIdentifiedAfterASilent4AAndThenAskedTheIdentityQueryOnly()
    {
        var info = Receiver();
        var steps = Enumerated(info); steps.AddRange(SilentThenIdentity(info)); steps.AddRange([Read(20, 100, IdentityReply), Read(20, 100, Battery100), Close()]);
        steps.AddRange(Enumerated(info)); steps.AddRange(IdentityOnly(info)); steps.AddRange([Read(20, 100, IdentityReply), Read(20, 100, Battery98), Close()]);
        var test = new MchoseTestTransport(steps); var provider = Provider(test);
        var first = Assert.Single(await provider.PollAsync());
        Assert.Equal(("mchose_kb:3554fa09", "Redragon Ucal Pro (K673 Pro)", (int?)100, false, true, true, "keyboard"),
            (first.Key, first.Name, first.Level, first.Charging, first.ChargingKnown, first.Online, first.Kind));
        Assert.Contains(provider.Diagnostics, line => line.Contains("identity 0300000000BA: Redragon Ucal Pro (K673 Pro)", StringComparison.Ordinal));
        var second = Assert.Single(await provider.PollAsync()); Assert.Equal(((int?)98, true), (second.Level, second.Online));
        Assert.Contains(provider.Diagnostics, line => line.Contains("identity query only", StringComparison.Ordinal)); test.Complete();
    }

    [Fact]
    public async Task BatteryBeforeIdentityIsAcceptedAndTheCableShowsCharging()
    {
        var info = Receiver(); var steps = Enumerated(info); steps.AddRange(SilentThenIdentity(info));
        steps.AddRange([Read(20, 100, Battery100Cable), Read(20, 100, IdentityReply), Close()]);
        var test = new MchoseTestTransport(steps); var status = Assert.Single(await Provider(test).PollAsync());
        Assert.Equal(((int?)100, true, true), (status.Level, status.Charging, status.ChargingKnown)); test.Complete();
    }

    [Fact]
    public async Task ANotificationWithoutAnIdentityNeverIdentifiesTheSharedReceiverAndTheQueryWaitsFiveMinutes()
    {
        var info = Receiver();
        var steps = Enumerated(info); steps.AddRange(SilentThenIdentity(info)); steps.Add(Read(20, 100, Battery100)); steps.AddRange(Empty(6)); steps.Add(Close());
        steps.AddRange(Enumerated(info)); steps.AddRange(SilentOnly(info));   // 299.6 s later: 13 4A only
        steps.AddRange(Enumerated(info)); steps.AddRange(SilentThenIdentity(info)); steps.AddRange(Empty(6)); steps.Add(Close());   // 300.6 s later
        var test = new MchoseTestTransport(steps); var provider = Provider(test);
        Assert.Empty(await provider.PollAsync()); long asked = test.Clock.Milliseconds;
        test.Clock.Milliseconds = asked + 299_000; Assert.Empty(await provider.PollAsync());
        test.Clock.Milliseconds = asked + 300_000; Assert.Empty(await provider.PollAsync()); test.Complete();
    }

    [Fact]
    public async Task AnotherModelsIdentityIsAskedOnceAndThenOnly13_4A()
    {
        // Synthetic frame: the model bytes BatteryHub 3.0 lists for a Cyberlynx RX75 Pro on this id (#891 there).
        var other = Frame(0x13, 5, 1, 0, 0x0a, 3, 0, 0, 0, 3, 0x1a); var info = Receiver();
        var steps = Enumerated(info); steps.AddRange(SilentThenIdentity(info)); steps.AddRange([Read(20, 100, other), Close()]);
        steps.AddRange(Enumerated(info)); steps.AddRange(SilentOnly(info));
        var test = new MchoseTestTransport(steps); var provider = Provider(test);
        Assert.Empty(await provider.PollAsync()); test.Clock.Milliseconds += 3_600_000; Assert.Empty(await provider.PollAsync()); test.Complete();
    }

    [Fact]
    public async Task AnIdentityWithoutANotificationKeepsARecentLevelLiveButSilenceOrAnOldLevelGreysIt()
    {
        var info = Receiver();
        var steps = Enumerated(info); steps.AddRange(SilentThenIdentity(info)); steps.AddRange([Read(20, 100, IdentityReply), Read(20, 100, Battery99), Close()]);
        steps.AddRange(Enumerated(info)); steps.AddRange(IdentityOnly(info)); steps.Add(Read(20, 100, IdentityReply)); steps.AddRange(Empty(13)); steps.Add(Close());
        steps.AddRange(Enumerated(info)); steps.AddRange(IdentityOnly(info)); steps.AddRange(Empty(13)); steps.Add(Close());
        steps.AddRange(Enumerated(info)); steps.AddRange(IdentityOnly(info)); steps.Add(Read(20, 100, IdentityReply)); steps.AddRange(Empty(13)); steps.Add(Close());
        var test = new MchoseTestTransport(steps); var provider = Provider(test);
        Assert.Equal(99, Assert.Single(await provider.PollAsync()).Level); long read = test.Clock.Milliseconds;
        var kept = Assert.Single(await provider.PollAsync()); Assert.Equal(((int?)99, true), (kept.Level, kept.Online));
        var asleep = Assert.Single(await provider.PollAsync()); Assert.Equal(((int?)99, false), (asleep.Level, asleep.Online));
        test.Clock.Milliseconds = read + 301_000;
        var stale = Assert.Single(await provider.PollAsync()); Assert.Equal(("Redragon Ucal Pro (K673 Pro)", (int?)99, false), (stale.Name, stale.Level, stale.Online)); test.Complete();
    }

    [Theory]
    [InlineData(0xfa09, "USB Receiver")]
    [InlineData(0xfb40, "2.4G Wireless Receiver")]
    public async Task OnlyAnFa09NamedAsTheSourcesSayIsAskedTheIdentityQuery(int pid, string product)
    {
        var info = Receiver(pid, product); var test = new MchoseTestTransport([.. Enumerated(info), .. SilentOnly(info)]);
        Assert.Empty(await Provider(test).PollAsync()); test.Complete();
    }

    [Fact]
    public async Task AG75OnTheSameReceiverKeepsItsSingle13_4AExchange()
    {
        var info = Receiver(); var steps = Enumerated(info); steps.AddRange([Open(info), Mode(), Send(KbRequest()), Read(20, 100, KbReply(0x2f)), Close()]);
        var test = new MchoseTestTransport(steps); var status = Assert.Single(await Provider(test).PollAsync());
        Assert.Equal(("Compx 2.4 GHz keyboard", (int?)47), (status.Name, status.Level)); test.Complete();
    }

    [Fact]
    public async Task AnUnpluggedReceiverStartsOverWith13_4A()
    {
        var info = Receiver();
        var steps = Enumerated(info); steps.AddRange(SilentThenIdentity(info)); steps.AddRange([Read(20, 100, IdentityReply), Read(20, 100, Battery100), Close()]);
        steps.AddRange([Enumerate(0x3554), Enumerate(0x41e4)]);
        steps.AddRange(Enumerated(info)); steps.AddRange(SilentThenIdentity(info)); steps.AddRange([Read(20, 100, IdentityReply), Read(20, 100, Battery98), Close()]);
        var test = new MchoseTestTransport(steps); var provider = Provider(test);
        Assert.Equal(100, Assert.Single(await provider.PollAsync()).Level); Assert.Empty(await provider.PollAsync());
        Assert.Equal(98, Assert.Single(await provider.PollAsync()).Level); test.Complete();
    }

    [Fact]
    public async Task ACancelledPollRollsTheIdentificationBack()
    {
        var info = Receiver(); var k87 = Info(0x41e4, 0x2001, 0xff02, 2);
        var steps = Enumerated(info, k87); steps.AddRange(SilentThenIdentity(info)); steps.AddRange([Read(20, 100, IdentityReply), Read(20, 100, Battery100), Close()]);
        steps.AddRange([Open(k87), Mode(), Send(KbRequest()), Read(20, 100, KbReply(90)), Close()]);
        steps.AddRange(Enumerated(info, k87)); steps.AddRange(SilentThenIdentity(info)); steps.AddRange([Read(20, 100, IdentityReply), Read(20, 100, Battery98), Close()]);
        steps.AddRange([Open(k87), Mode(), Send(KbRequest()), Read(20, 100, KbReply(90)), Close()]);
        var test = new MchoseTestTransport(steps); var provider = Provider(test); int reads = 0;
        using var cancel = new CancellationTokenSource(); test.AfterRead = () => { if (++reads == 9) cancel.Cancel(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.PollAsync(cancel.Token)); test.AfterRead = null;
        var statuses = await provider.PollAsync(); Assert.Equal(new int?[] { 98, 90 }, statuses.Select(s => s.Level)); test.Complete();
    }
}
