using HaloBattery.Core.Providers.Vendors;
using HaloBattery.Core.Providers.Vendors.Pulsar;
using HaloBattery.Core.Transport;
using HaloBattery.Tests.Golden;
using Xunit;
using static HaloBattery.Tests.PulsarTestWire;

namespace HaloBattery.Tests;

// #932 (@fabius77, Halo 2.1.1): a Pulsar Xlite V3 on Pulsar's 4K Wireless Receiver (3554:F509) was shown
// as "Pulsar X2 V2", because the receiver id is shared by Pulsar's Nordic wireless mice. Once the receiver
// gave a level, the mouse is now asked its model with the 0x01 handshake Pulsar Fusion sends
// (packerlschupfer/pulsar-mouse-linux @ 7c7198d4 nordic.py, OpenMouse mouse-protocol @ da38edb5), and the
// icon is named after it. The frames below are the reporter's link and power replies and the captured
// Fusion handshake; every script is strict, so an extra or missing 0x01 request fails the test.
public sealed class Device932PulsarModelTests
{
    private static byte[] Hex(string text) => Convert.FromHexString(text.Replace(" ", "", StringComparison.Ordinal));
    // The reporter's Diagnostics: "link reply 1" and "reply 1" (80 %, not charging, 4030 mV).
    private const string ReporterLink = "08 03 00 00 00 01 01 8c cc 75 00 00 00 00 00 00 7b";
    private const string ReporterPower = "08 04 00 00 00 02 50 00 0f be 00 00 00 00 00 00 2a";
    private const string NotLinked = "08 03 00 00 00 01 00 00 00 00 00 00 00 00 00 00 49";
    private static byte[] LinkRequest() => Hex("08 03 00 00 00 00 00 00 00 00 00 00 00 00 00 00 4a");
    // The handshake as sent: command 01, eight data bytes, the captured Fusion nonce 5f 5f 32 5d, checksum f7.
    private static byte[] HandshakeRequest() => Hex("08 01 00 00 00 08 5f 5f 32 5d 00 00 00 00 00 00 f7");
    // The captured Fusion answer: the nonce transformed (c4 f7 f3 d3), CID 6, MID 7 (Xlite V3), 02.
    private const string XliteV3 = "08 01 00 00 00 08 c4 f7 f3 d3 06 07 02 00 00 00 b4";
    private static byte[] Answer(byte cid = 6, byte mid = 7, byte status = 0)
    {
        var r = Hex(XliteV3); r[2] = status; r[10] = cid; r[11] = mid;
        r[16] = (byte)((0x55 - r[..16].Sum(b => b)) & 255); return r;
    }

    private static HidDeviceInfo Receiver(string path = "a") => Info(0x3554, 0xf509, path, product: "Pulsar 4K Wireless Receiver");
    private static HidDeviceInfo MouseCollection() => Info(0x3554, 0xf509, "mouse", page: 1, usage: 2, iface: 0, product: "Pulsar 4K Wireless Receiver");

    /// <summary>Command 03 (is the mouse linked?), then the level unless the receiver says "not linked".</summary>
    private static void LevelRead(List<HidReplayStep> s, HidDeviceInfo r, string? link = ReporterLink, string? power = ReporterPower, bool linked = true, string id = "a")
    {
        s.Add(Open(r, id)); s.Add(Read(timeout: 30, id: id)); s.Add(Write(LinkRequest(), id)); s.Add(Read(reply: link is null ? null : Hex(link), id: id));
        if (linked) { s.Add(Write(PowerRequest(), id)); s.Add(Read(reply: power is null ? null : Hex(power), id: id)); }
        s.Add(Close(id));
    }
    /// <summary>The 0x01 handshake; a frame that is not a valid answer is followed by one more (empty) read.</summary>
    private static void Handshake(List<HidReplayStep> s, HidDeviceInfo r, byte[]? answer, bool rejected = false, string id = "a")
    {
        s.Add(Open(r, id)); s.Add(Read(timeout: 30, id: id)); s.Add(Write(HandshakeRequest(), id)); s.Add(Read(reply: answer, id: id));
        if (rejected) s.Add(Read(id: id));
        s.Add(Close(id));
    }
    private static void PollReceiver(List<HidReplayStep> s, HidDeviceInfo r, Action<List<HidReplayStep>> queries) =>
        Poll(s, [MouseCollection(), r], (v, sonix) => { if (v == 0x3554 && !sonix) queries(s); });

    [Fact]
    public async Task ReportersReceiverIsNamedAfterTheXliteV3ItsMouseAnswersAndIsAskedOnce()
    {
        var r = Receiver(); var steps = new List<HidReplayStep>();
        PollReceiver(steps, r, s => { LevelRead(s, r); Handshake(s, r, Hex(XliteV3)); });
        PollReceiver(steps, r, s => LevelRead(s, r));   // second poll: no 0x01 request (cached)
        var t = new PulsarTestTransport(steps); var p = t.Provider();
        var first = Assert.Single(await p.PollAsync());
        Assert.Equal(("pulsar:3554f509", "Pulsar Xlite V3 (2.4 GHz)", (int?)80, false, true, "mouse"), (first.Key, first.Name, first.Level, first.Charging, first.Online, first.Kind));
        Assert.Contains("  model: (6, 7) -> Pulsar Xlite V3", p.Diagnostics);
        Assert.Contains("  reply 1: 08 01 00 00 00 08 c4 f7 f3 d3 06 07 02 00 00 00 b4", p.Diagnostics);
        var second = Assert.Single(await p.PollAsync()); t.Complete();
        Assert.Equal(("pulsar:3554f509", "Pulsar Xlite V3 (2.4 GHz)", (int?)80), (second.Key, second.Name, second.Level));
        Assert.DoesNotContain(p.Diagnostics, line => line.StartsWith("  model:", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(0x0a, "Pulsar X2 V2 (2.4 GHz)", "  model: (6, 10) -> Pulsar X2 V2")]
    [InlineData(0x0c, "Pulsar X2H (2.4 GHz)", "  model: (6, 12) -> Pulsar X2H")]
    // A MID outside Fusion's table is a valid answer too: kept (not asked again), the receiver's own name.
    [InlineData(0x99, "Pulsar mouse (4K receiver)", "  model: (6, 153) -> unknown MID")]
    public async Task AnsweredModelNamesTheIconAndIsNotAskedAgain(int mid, string name, string line)
    {
        var r = Receiver(); var steps = new List<HidReplayStep>();
        PollReceiver(steps, r, s => { LevelRead(s, r); Handshake(s, r, Answer(mid: (byte)mid)); });
        PollReceiver(steps, r, s => LevelRead(s, r));
        PollReceiver(steps, r, s => LevelRead(s, r));
        var t = new PulsarTestTransport(steps); var p = t.Provider();
        Assert.Equal(name, Assert.Single(await p.PollAsync()).Name); Assert.Contains(line, p.Diagnostics);
        Assert.Equal(name, Assert.Single(await p.PollAsync()).Name);
        Assert.Equal(name, Assert.Single(await p.PollAsync()).Name); t.Complete();
    }

    private static readonly (string What, string Frame)[] RejectedFrames =
    [
        ("status 1 (refused)", "08 01 01 00 00 08 c4 f7 f3 d3 06 07 02 00 00 00 b3"),
        ("CID 5", "08 01 00 00 00 08 c4 f7 f3 d3 05 07 02 00 00 00 b5"),
        ("MID 0", "08 01 00 00 00 08 c4 f7 f3 d3 06 00 02 00 00 00 bb"),
        ("bad checksum", "08 01 00 00 00 08 c4 f7 f3 d3 06 07 02 00 00 00 b5"),
        ("a power frame", ReporterPower),
    ];
    public static TheoryData<string, string> Rejected
    {
        get { var rows = new TheoryData<string, string>(); foreach (var (what, frame) in RejectedFrames) rows.Add(what, frame); return rows; }
    }

    [Theory]
    [MemberData(nameof(Rejected))]
    public async Task FrameThatIsNotAValidAnswerKeepsTheReceiverNameAndIsAskedAtMostThreeTimes(string what, string frame)
    {
        Assert.False(string.IsNullOrEmpty(what)); var r = Receiver(); var steps = new List<HidReplayStep>();
        for (int i = 0; i < 3; i++) PollReceiver(steps, r, s => { LevelRead(s, r); Handshake(s, r, Hex(frame), rejected: true); });
        PollReceiver(steps, r, s => LevelRead(s, r));   // fourth reading: no more 0x01 requests
        PollReceiver(steps, r, s => LevelRead(s, r));
        var t = new PulsarTestTransport(steps); var p = t.Provider();
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            Assert.Equal("Pulsar mouse (4K receiver)", Assert.Single(await p.PollAsync()).Name);
            Assert.Contains($"  model: no valid reply (attempt {attempt} of 3)", p.Diagnostics);
            Assert.Contains("  no model reply (events and short frames are ignored)", p.Diagnostics);
        }
        for (int i = 0; i < 2; i++)
        {
            var kept = Assert.Single(await p.PollAsync());
            Assert.Equal(("pulsar:3554f509", "Pulsar mouse (4K receiver)", (int?)80), (kept.Key, kept.Name, kept.Level));
        }
        t.Complete();
    }

    [Fact]
    public async Task NoAnswerIsAskedAgainAtTheNextReadingAndALaterAnswerNamesTheIcon()
    {
        var r = Receiver(); var steps = new List<HidReplayStep>();
        PollReceiver(steps, r, s => { LevelRead(s, r); Handshake(s, r, null); });
        PollReceiver(steps, r, s => { LevelRead(s, r); Handshake(s, r, Hex(XliteV3)); });
        PollReceiver(steps, r, s => LevelRead(s, r));
        var t = new PulsarTestTransport(steps); var p = t.Provider();
        Assert.Equal("Pulsar mouse (4K receiver)", Assert.Single(await p.PollAsync()).Name);
        Assert.Contains("  model: no valid reply (attempt 1 of 3)", p.Diagnostics);
        Assert.Equal("Pulsar Xlite V3 (2.4 GHz)", Assert.Single(await p.PollAsync()).Name);
        Assert.Equal("Pulsar Xlite V3 (2.4 GHz)", Assert.Single(await p.PollAsync()).Name); t.Complete();
    }

    [Theory]
    // No level this poll (the power reply is missing, or the receiver says its mouse is not linked):
    // the mouse is not asked its model; the strict script has no 0x01 request.
    [InlineData(false)] [InlineData(true)]
    public async Task NoLevelReadingSendsNoHandshake(bool notLinked)
    {
        var r = Receiver(); var steps = new List<HidReplayStep>();
        PollReceiver(steps, r, s => { if (notLinked) LevelRead(s, r, NotLinked, linked: false); else LevelRead(s, r, power: null); });
        var t = new PulsarTestTransport(steps); var p = t.Provider(); Assert.Empty(await p.PollAsync()); t.Complete();
        Assert.DoesNotContain(p.Diagnostics, line => line.StartsWith("  model:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ALevelAfterAPollWithoutOneAsksTheModelThen()
    {
        var r = Receiver(); var steps = new List<HidReplayStep>();
        PollReceiver(steps, r, s => LevelRead(s, r, power: null));
        PollReceiver(steps, r, s => { LevelRead(s, r); Handshake(s, r, Answer(mid: 0x08)); });
        var t = new PulsarTestTransport(steps); var p = t.Provider(); Assert.Empty(await p.PollAsync());
        Assert.Equal("Pulsar X2A (2.4 GHz)", Assert.Single(await p.PollAsync()).Name); t.Complete();
    }

    [Fact]
    public async Task OtherCompxReceiverOnTheSameReaderIsNeverAskedTheHandshake()
    {
        // 3554:F57C (Kysona M600) takes the same link + power exchange; only F509 is asked 0x01.
        var r = Info(0x3554, 0xf57c); var steps = new List<HidReplayStep>();
        Poll(steps, [r], (v, sonix) => { if (v == 0x3554 && !sonix) LevelRead(steps, r); });
        var t = new PulsarTestTransport(steps); var p = t.Provider(); var reading = Assert.Single(await p.PollAsync()); t.Complete();
        Assert.Equal(("pulsar:3554f57c", "Kysona M600 (2.4 GHz)", (int?)80), (reading.Key, reading.Name, reading.Level));
    }

    [Fact]
    public async Task PulsarSonixModelReceiverKeepsItsOwnModelQuestion()
    {
        // 3710:5406 asks command 0x10 (PulsarModelNames), never the Nordic 0x01 handshake.
        var r = Info(0x3710, 0x5406); var steps = new List<HidReplayStep>();
        Poll(steps, [r], (v, sonix) => { if (v == 0x3710 && !sonix) { Query(steps, r, Power()); Query(steps, r, Model(), model: true); } });
        var t = new PulsarTestTransport(steps); var p = t.Provider();
        Assert.Equal("Pulsar X2N CrazyLight Mini (2.4 GHz)", Assert.Single(await p.PollAsync()).Name); t.Complete();
    }

    [Fact]
    public async Task UnpluggedReceiverIsAskedAgainWhenItComesBack()
    {
        var r = Receiver(); var steps = new List<HidReplayStep>();
        PollReceiver(steps, r, s => { LevelRead(s, r); Handshake(s, r, Hex(XliteV3)); });
        Poll(steps, []);
        PollReceiver(steps, r, s => { LevelRead(s, r); Handshake(s, r, Answer(mid: 0x0a)); });
        var t = new PulsarTestTransport(steps); var p = t.Provider();
        Assert.Equal("Pulsar Xlite V3 (2.4 GHz)", Assert.Single(await p.PollAsync()).Name);
        Assert.Empty(await p.PollAsync());
        Assert.Equal("Pulsar X2 V2 (2.4 GHz)", Assert.Single(await p.PollAsync()).Name); t.Complete();
    }

    [Fact]
    public async Task AnotherReceiverOnAnotherPathIsAskedAgainInTheSamePollItAppears()
    {
        // Receiver A swapped for receiver B between two polls (no empty poll between them).
        var a = Receiver("a"); var b = Receiver("b"); var steps = new List<HidReplayStep>();
        PollReceiver(steps, a, s => { LevelRead(s, a); Handshake(s, a, Hex(XliteV3)); });
        PollReceiver(steps, b, s => { LevelRead(s, b, id: "b"); Handshake(s, b, Answer(mid: 0x0a), id: "b"); });
        var t = new PulsarTestTransport(steps); var p = t.Provider();
        Assert.Equal("Pulsar Xlite V3 (2.4 GHz)", Assert.Single(await p.PollAsync()).Name);
        Assert.Equal("Pulsar X2 V2 (2.4 GHz)", Assert.Single(await p.PollAsync()).Name); t.Complete();
    }

    [Fact]
    public async Task ACancelledPollDoesNotCountItsHandshakeAttempt()
    {
        // The first poll is cancelled after its failed handshake (at the next vendor's enumeration): the
        // attempt it counted is rolled back, so three more failed polls still each ask once.
        var r = Receiver(); var steps = new List<HidReplayStep>
        {
            Enum(0x3710), Enum(0x3710), Enum(0x3554, MouseCollection(), r),
        };
        LevelRead(steps, r); Handshake(steps, r, Answer(status: 1), rejected: true); steps.Add(Enum(0x35bb));
        for (int i = 0; i < 3; i++) PollReceiver(steps, r, s => { LevelRead(s, r); Handshake(s, r, Answer(status: 1), rejected: true); });
        PollReceiver(steps, r, s => LevelRead(s, r));
        var t = new PulsarTestTransport(steps); var p = t.Provider(); using var cancel = new CancellationTokenSource();
        t.AfterEnumerate = vid => { if (vid == 0x35bb) cancel.Cancel(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => p.PollAsync(cancel.Token));
        t.AfterEnumerate = null;
        for (int attempt = 1; attempt <= 3; attempt++)
        { Assert.Single(await p.PollAsync()); Assert.Contains($"  model: no valid reply (attempt {attempt} of 3)", p.Diagnostics); }
        Assert.Equal("Pulsar mouse (4K receiver)", Assert.Single(await p.PollAsync()).Name); t.Complete();
    }

    [Fact]
    public void HandshakeFrameAndAnswersMatchTheCapturedBytes()
    {
        Assert.Equal(Hex("08 01 00 00 00 08 5f 5f 32 5d 00 00 00 00 00 00 f7"), PulsarProvider.MakeNordicModelRequest());
        Assert.Equal(7, PulsarProvider.ParseNordicModel(Hex(XliteV3)));
        Assert.Equal(0x99, PulsarProvider.ParseNordicModel(Answer(mid: 0x99)));
        Assert.Equal(7, PulsarProvider.ParseNordicModel([.. Hex(XliteV3), 0xff]));
        foreach (var (_, frame) in RejectedFrames) Assert.Null(PulsarProvider.ParseNordicModel(Hex(frame)));
        Assert.Null(PulsarProvider.ParseNordicModel(Hex(XliteV3).AsSpan(0, 16)));
        Assert.Null(PulsarProvider.ParseNordicModel(Hex(ReporterLink)));
    }

    [Fact]
    public void NordicModelTableIsFusionsCid6List()
    {
        Assert.Equal(6, PulsarNordicModelNames.Cid);
        Assert.Equal(21, PulsarNordicModelNames.Names.Count);
        Assert.Equal("Pulsar Xlite V3", PulsarNordicModelNames.ModelName(0x07));
        Assert.Equal("Pulsar X2 V2", PulsarNordicModelNames.ModelName(0x0a));
        Assert.Equal("Pulsar X2 V2 Mini", PulsarNordicModelNames.ModelName(0x0b));
        Assert.Equal("Pulsar X2 Custom Mech", PulsarNordicModelNames.ModelName(0x15));
        Assert.Null(PulsarNordicModelNames.ModelName(0x00));
        Assert.Null(PulsarNordicModelNames.ModelName(0x16));
        Assert.DoesNotContain(PulsarNordicModelNames.Names.Values, name => name.Contains("Wireless", StringComparison.Ordinal));
    }
}
