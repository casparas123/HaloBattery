using System.IO.Ports;
using HaloBattery.Core.Abstractions;
using HaloBattery.Core.Providers.Vendors;

namespace HaloBattery.Tests;

// #913 EPOS | Sennheiser GSP 370 (dongle 1395:009A): battery over the dongle's CDC ACM serial port.
// Frames from the pinned sources (HeadsetControl add-gsp370-support e9231bf2, gsp370-tray eaf6ae49
// docs/protocol.md): TX 01 9C FC 00, RX 04 0E 05 01 9C FC 00 57 = 87 %; status 0C = headset off;
// async events 04 E9 00 / 04 E8 00. No hardware: the COM port list and the port are fakes.
public sealed class Device913EposGsp370Tests
{
    private static readonly byte[] Reply87 = [0x04, 0x0e, 0x05, 0x01, 0x9c, 0xfc, 0x00, 0x57];

    /// <summary>Monotonic test time in whole milliseconds, so deadlines are exact.</summary>
    private sealed class MsClock : IClock
    {
        public long Ms = 1_000_000;
        public readonly List<double> Delays = [];
        public List<string>? Log;
        public double UnixSeconds => Ms / 1000.0;
        public ValueTask DelayAsync(TimeSpan delay, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Delays.Add(delay.TotalMilliseconds); Log?.Add($"delay {delay.TotalMilliseconds}"); Ms += (long)delay.TotalMilliseconds;
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>Releases its chunks one per Read after the command is written; an empty Read costs
    /// the 100 ms read timeout on the fake clock.</summary>
    private sealed class FakePort(MsClock clock, params byte[][] chunks) : IEposGsp370SerialConnection
    {
        private readonly Queue<byte[]> pending = new(chunks);
        public readonly List<byte[]> Writes = [];
        public readonly List<string> Log = [];
        public int Reads, Resets; public long WriteMs = -1, LastReadEndMs = -1; public bool Closed;
        public void ResetInputBuffer() { Resets++; Log.Add("reset"); }
        public int Write(ReadOnlySpan<byte> data) { Writes.Add(data.ToArray()); WriteMs = clock.Ms; Log.Add("write"); return data.Length; }
        public byte[] Read(int count)
        {
            Reads++;
            byte[] chunk = Writes.Count > 0 && pending.Count > 0 ? pending.Dequeue() : [];
            if (chunk.Length == 0) clock.Ms += 100;
            LastReadEndMs = clock.Ms;
            return chunk;
        }
        public void Dispose() => Closed = true;
    }

    private sealed class FakeSerial(MsClock clock, IEnumerable<EposGsp370Port> ports) : IEposGsp370SerialTransport
    {
        public IEnumerable<EposGsp370Port> PortList = ports;
        public readonly Queue<object> Next = new();   // FakePort or Exception, one per Open
        public readonly List<(string Device, int Baud, int Read, int Write)> Opens = [];
        public IReadOnlyList<EposGsp370Port> Ports() => PortList.ToArray();
        public IEposGsp370SerialConnection Open(string device, int baudRate, int readTimeoutMilliseconds, int writeTimeoutMilliseconds)
        {
            Opens.Add((device, baudRate, readTimeoutMilliseconds, writeTimeoutMilliseconds)); clock.Log?.Add("open");
            object next = Next.Count > 0 ? Next.Dequeue() : new FakePort(clock);
            if (next is Exception e) throw e;
            return (IEposGsp370SerialConnection)next;
        }
    }

    private static EposGsp370Port Dongle(string device = "COM7") => new(device, 0x1395, 0x009a);

    private static (EposGsp370Provider Provider, FakeSerial Serial, MsClock Clock) Make(params EposGsp370Port[] ports)
    {
        var clock = new MsClock();
        var serial = new FakeSerial(clock, ports.Length == 0 ? [Dongle()] : ports);
        return (new EposGsp370Provider(serial, clock), serial, clock);
    }

    private static FakePort Replies(FakeSerial serial, MsClock clock, params byte[][] chunks)
    { var port = new FakePort(clock, chunks); serial.Next.Enqueue(port); return port; }

    [Fact]
    public async Task OneDongleGetsExactlyTheBatteryQueryOnceAndReads87()
    {
        var (provider, serial, clock) = Make();
        var port = Replies(serial, clock, Reply87);
        var s = Assert.Single(await provider.PollAsync());
        Assert.Equal(("epos:009a", "EPOS GSP 370", 87, false, false, true), (s.Key, s.Name, s.Level, s.Charging, s.ChargingKnown, s.Online));
        Assert.Equal(("headset", "2.4 GHz receiver", "epos_gsp370", false), (s.Kind, s.Via, s.Source, s.Asleep));
        var write = Assert.Single(port.Writes);
        Assert.Equal(new byte[] { 0x01, 0x9c, 0xfc, 0x00 }, write);
        Assert.Equal(("COM7", 921600, 100, 500), Assert.Single(serial.Opens));
        Assert.True(port.Closed);
        Assert.Equal(new[] { "[EPOS GSP 370] COM7 1395:009a", "  sent 01 9c fc 00", "  received 04 0e 05 01 9c fc 00 57 (8 bytes)", "  87%" }, provider.Diagnostics);
    }

    [Fact]
    public async Task EventsBeforeTheReplyAndAReplySplitAcrossReadsStillRead87()
    {
        var (provider, serial, clock) = Make();
        var port = Replies(serial, clock, [0x04, 0xe9, 0x00, 0x04], [0xe8, 0x00, 0x04, 0x0e, 0x05], [0x01, 0x9c, 0xfc, 0x00], [0x57]);
        Assert.Equal(87, Assert.Single(await provider.PollAsync()).Level);
        Assert.Equal(4, port.Reads);
        Assert.Contains("  received 04 e9 00 04 e8 00 04 0e 05 01 9c fc 00 57 (14 bytes)", provider.Diagnostics);
    }

    [Fact]
    public async Task APartialReplyIsNeverParsedAndTheReadRunsToTheDeadline()
    {
        var (provider, serial, clock) = Make();
        var port = Replies(serial, clock, [0x04, 0x0e, 0x05, 0x01, 0x9c, 0xfc, 0x00]);
        Assert.Empty(await provider.PollAsync());
        Assert.Equal(1500, port.LastReadEndMs - port.WriteMs);
        Assert.Contains("  no reply within 1500 ms", provider.Diagnostics);
        Assert.Contains("  received 04 0e 05 01 9c fc 00 (7 bytes)", provider.Diagnostics);
    }

    [Fact]
    public async Task HeadsetOffShowsNoRowAndKeepsNoGreyedLevel()
    {
        var (provider, serial, clock) = Make();
        Replies(serial, clock, Reply87);
        Assert.Single(await provider.PollAsync());
        clock.Ms += 60_000;
        Replies(serial, clock, [0x04, 0x0e, 0x04, 0x01, 0x9c, 0xfc, 0x0c]);
        Assert.Empty(await provider.PollAsync());
        Assert.Contains("  headset off (status 0c)", provider.Diagnostics);
        clock.Ms += 30_000;   // the cached result between reads is still "nothing"
        Assert.Empty(await provider.PollAsync());
        Assert.Equal(2, serial.Opens.Count);
    }

    [Fact]
    public async Task AFailureStatusGivesNoNewLevelAndGreysTheLastOne()
    {
        byte[] status01 = [0x04, 0x0e, 0x05, 0x01, 0x9c, 0xfc, 0x01, 0x2a];
        var (fresh, freshSerial, freshClock) = Make();
        Replies(freshSerial, freshClock, status01);
        Assert.Empty(await fresh.PollAsync());
        Assert.Contains("  status 01", fresh.Diagnostics);

        var (provider, serial, clock) = Make();
        Replies(serial, clock, Reply87);
        long start = clock.Ms;
        Assert.Single(await provider.PollAsync());
        clock.Ms = start + 60_000;
        Replies(serial, clock, status01);
        var s = Assert.Single(await provider.PollAsync());
        Assert.Equal((87, false, true, false, false), (s.Level, s.Online, s.Asleep, s.Charging, s.ChargingKnown));
        Assert.Contains("  status 01", provider.Diagnostics);
        Assert.Contains("  keeping the last level (87%) greyed, read 60 s ago (up to 300 s)", provider.Diagnostics);
    }

    [Fact]
    public async Task AReplyToAnotherOpcodeIsIgnored()
    {
        byte[] other = [0x04, 0x0e, 0x05, 0x01, 0x9d, 0xfc, 0x00, 0x57];
        var (provider, serial, clock) = Make();
        Replies(serial, clock, other);
        Assert.Empty(await provider.PollAsync());
        Assert.Contains("  no reply within 1500 ms", provider.Diagnostics);

        var (second, serial2, clock2) = Make();
        Replies(serial2, clock2, other, [0x04, 0x0e, 0x05, 0x01, 0x9c, 0xfc, 0x00, 0x2a]);
        Assert.Equal(42, Assert.Single(await second.PollAsync()).Level);
    }

    [Theory]
    [InlineData(0, EposGsp370Provider.BatteryResult.Level, 0)]
    [InlineData(100, EposGsp370Provider.BatteryResult.Level, 100)]
    [InlineData(101, EposGsp370Provider.BatteryResult.Invalid, null)]
    [InlineData(255, EposGsp370Provider.BatteryResult.Invalid, null)]
    public void TheLevelIsZeroToOneHundred(int value, EposGsp370Provider.BatteryResult result, int? level)
    {
        var parsed = EposGsp370Provider.ParseBattery(new byte[] { 0x04, 0x0e, 0x05, 0x01, 0x9c, 0xfc, 0x00, (byte)value });
        Assert.Equal(result, parsed.Result);
        if (result == EposGsp370Provider.BatteryResult.Level) Assert.Equal(level, parsed.Level);
    }

    [Fact]
    public void ParserNeedsTheWholeFrameAndExactlyOneValueByte()
    {
        Assert.Equal(EposGsp370Provider.BatteryResult.Incomplete, EposGsp370Provider.ParseBattery(new byte[] { 0x04, 0x0e, 0x05, 0x01, 0x9c, 0xfc, 0x00 }).Result);
        Assert.Equal(EposGsp370Provider.BatteryResult.Invalid, EposGsp370Provider.ParseBattery(new byte[] { 0x04, 0x0e, 0x06, 0x01, 0x9c, 0xfc, 0x00, 0x57, 0x00 }).Result);
        Assert.Equal(EposGsp370Provider.BatteryResult.Incomplete, EposGsp370Provider.ParseBattery(new byte[] { 0x04, 0xe9, 0x00, 0x04, 0xe8, 0x00 }).Result);
        Assert.Equal(EposGsp370Provider.BatteryResult.HeadsetOff, EposGsp370Provider.ParseBattery(new byte[] { 0x04, 0x0e, 0x04, 0x01, 0x9c, 0xfc, 0x0c }).Result);
    }

    [Fact]
    public async Task AValueAbove100GivesNoLevel()
    {
        var (provider, serial, clock) = Make();
        Replies(serial, clock, [0x04, 0x0e, 0x05, 0x01, 0x9c, 0xfc, 0x00, 0x65]);
        Assert.Empty(await provider.PollAsync());
        Assert.Contains("  battery value 101 is out of range", provider.Diagnostics);
    }

    [Fact]
    public async Task PortsWithAnyOtherUsbIdAreNeverOpened()
    {
        var (provider, serial, _) = Make(new("COM3", 0x1395, 0x00ab), new("COM4", 0x1395, 0x0300), new("COM5", 0x1532, 0x009a), new("COM6", null, null));
        Assert.Empty(await provider.PollAsync());
        Assert.Empty(serial.Opens);
        Assert.Empty(provider.Diagnostics);
    }

    private sealed class FixedDiscovery(IReadOnlyList<EposGsp370Port> ports) : IEposGsp370PortDiscovery
    { public IReadOnlyList<EposGsp370Port> Ports() => ports; }

    [Theory]
    [InlineData(0x1395, 0x009a, "COM9", true)]
    [InlineData(0x1395, 0x00ab, "COM9", false)]
    [InlineData(0x1395, 0x0300, "COM9", false)]
    [InlineData(0x1532, 0x009a, "COM9", false)]
    [InlineData(0x1395, 0x009a, "COM8", false)]   // asked for a port that isn't the dongle's
    public void TheTransportOpensOnlyTheGsp370Port(int vid, int pid, string asked, bool opens)
    {
        var clock = new MsClock(); int opened = 0;
        var transport = new EposGsp370SerialTransport(new FixedDiscovery([new("COM9", (ushort)vid, (ushort)pid)]), (_, _, _, _) => { opened++; return new FakePort(clock); });
        if (opens) transport.Open(asked, 921600, 100, 500).Dispose();
        else Assert.Throws<IOException>(() => transport.Open(asked, 921600, 100, 500));
        Assert.Equal(opens ? 1 : 0, opened);
    }

    [Fact]
    public async Task ABusyPortGreysTheLastLevelFor300SecondsThenOmitsIt()
    {
        var (provider, serial, clock) = Make();
        Replies(serial, clock, Reply87);
        long start = clock.Ms;
        Assert.Single(await provider.PollAsync());
        static UnauthorizedAccessException Busy() => new("Access to the port 'COM7' is denied.");

        serial.Next.Enqueue(Busy()); clock.Ms = start + 60_000;
        var s = Assert.Single(await provider.PollAsync());
        Assert.Equal((87, false, true), (s.Level, s.Online, s.Asleep));
        Assert.Contains(provider.Diagnostics, l => l.StartsWith("  port busy: Access to the port 'COM7' is denied.", StringComparison.Ordinal));

        serial.Next.Enqueue(Busy()); clock.Ms = start + 300_000;
        s = Assert.Single(await provider.PollAsync());
        Assert.Equal((87, false, true), (s.Level, s.Online, s.Asleep));

        clock.Ms = start + 301_000;   // inside the minute: no read, and the hold has run out
        Assert.Empty(await provider.PollAsync());
        Assert.Contains("  last level is older than 300 s; not shown", provider.Diagnostics);
        Assert.Equal(3, serial.Opens.Count);

        serial.Next.Enqueue(Busy()); clock.Ms = start + 360_000;
        Assert.Empty(await provider.PollAsync());
        Assert.Equal(4, serial.Opens.Count);
    }

    [Fact]
    public async Task ASecondPollWithinAMinuteOpensNothingAndReusesTheReading()
    {
        var (provider, serial, clock) = Make();
        Replies(serial, clock, Reply87);
        long start = clock.Ms;
        Assert.Single(await provider.PollAsync());

        clock.Ms = start + 59_000;
        var cached = Assert.Single(await provider.PollAsync());
        Assert.Equal((87, true), (cached.Level, cached.Online));
        Assert.Single(serial.Opens);
        Assert.Contains("  read 59 s ago; reusing that result (one read a minute)", provider.Diagnostics);

        clock.Ms = start + 60_000;
        Replies(serial, clock, [0x04, 0x0e, 0x05, 0x01, 0x9c, 0xfc, 0x00, 0x50]);
        Assert.Equal(80, Assert.Single(await provider.PollAsync()).Level);
        Assert.Equal(2, serial.Opens.Count);
    }

    [Fact]
    public async Task SettleGapAndReplyTimeoutAreTheSourceValues()
    {
        var (provider, serial, clock) = Make();
        clock.Log = [];
        var port = Replies(serial, clock);   // silent port
        Assert.Empty(await provider.PollAsync());
        Assert.Equal(new double[] { 500, 100 }, clock.Delays);
        Assert.Equal(new[] { "open", "delay 500", "delay 100" }, clock.Log);
        Assert.Equal(new[] { "reset", "write" }, port.Log);
        Assert.Equal(1, port.Resets);
        Assert.Equal(1500, port.LastReadEndMs - port.WriteMs);
        Assert.Equal(15, port.Reads);   // 100 ms read timeout each
        Assert.Equal(("COM7", 921600, 100, 500), Assert.Single(serial.Opens));
        Assert.Contains("  received nothing", provider.Diagnostics);
        Assert.True(port.Closed);
    }

    [Fact]
    public async Task ResetHappensAfterTheSettleAndBeforeTheGap()
    {
        var (provider, serial, clock) = Make();
        var events = new List<string>(); clock.Log = events;
        var port = new OrderedPort(clock, events); serial.Next.Enqueue(port);
        await provider.PollAsync();
        Assert.Equal(new[] { "open", "delay 500", "reset", "delay 100", "write" }, events.Take(5));
    }

    private sealed class OrderedPort(MsClock clock, List<string> events) : IEposGsp370SerialConnection
    {
        private readonly FakePort inner = new(clock);
        public void ResetInputBuffer() { events.Add("reset"); inner.ResetInputBuffer(); }
        public int Write(ReadOnlySpan<byte> data) { events.Add("write"); return inner.Write(data); }
        public byte[] Read(int count) => inner.Read(count);
        public void Dispose() => inner.Dispose();
    }

    [Fact]
    public async Task UnpluggingForgetsTheReadingAndAReplugReadsAtOnce()
    {
        var (provider, serial, clock) = Make();
        Replies(serial, clock, Reply87);
        Assert.Single(await provider.PollAsync());
        serial.PortList = []; clock.Ms += 10_000;
        Assert.Empty(await provider.PollAsync());
        serial.PortList = [Dongle()]; clock.Ms += 10_000;
        Replies(serial, clock, [0x04, 0x0e, 0x05, 0x01, 0x9c, 0xfc, 0x00, 0x56]);
        Assert.Equal(86, Assert.Single(await provider.PollAsync()).Level);
        Assert.Equal(2, serial.Opens.Count);
    }

    [Fact]
    public async Task AnUnavailableBackendListsNoPorts()
    {
        var provider = new EposGsp370Provider(EposGsp370SerialTransport.FromTransport(new ScriptedHidTransport()), new MsClock());
        Assert.Empty(await provider.PollAsync());
        Assert.Equal(new[] { "[EPOS GSP 370] serial transport is unavailable" }, provider.Diagnostics);
    }

    [Fact]
    public void ThePortIsOpenedAt921600EightNOneWithoutFlowControl()
    {
        using var port = EposGsp370SerialTransport.CreatePort("COM250", 921600, 100, 500);
        Assert.False(port.IsOpen);
        Assert.Equal(("COM250", 921600, Parity.None, 8, StopBits.One, Handshake.None),
            (port.PortName, port.BaudRate, port.Parity, port.DataBits, port.StopBits, port.Handshake));
        Assert.Equal((100, 500), (port.ReadTimeout, port.WriteTimeout));
        Assert.True(port.DtrEnable);
        Assert.True(port.RtsEnable);
    }
}
