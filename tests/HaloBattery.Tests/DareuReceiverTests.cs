using System.Text;
using HaloBattery.Core.Providers.Vendors;
using HaloBattery.Core.Transport;
using Xunit;

namespace HaloBattery.Tests;

// #727: DAREU's "USB 2.4G Receiver" 260D:0042 (DAREU EK75 Pro, Husky Nomadic HTG800), read with
// DAREU's own two feature reads on the interface 3 consumer collection.
public sealed class DareuReceiverTests
{
    // A receiver that answers like DAREU's TG firmware: the reply repeats the request header with
    // status nibble 2 in byte 1 (after the report ID) and its payload from byte 7.
    private sealed class Receiver : IHidDevice
    {
        public bool RefuseReportZero { get; init; }
        public byte[] Slots { get; set; } = [1, 1, 0x00, 0x43];   // count, then status + pid per slot
        public byte[] Battery { get; set; } = [0, 84];            // status, level
        public int StaleReads { get; init; }
        public List<byte[]> Sent { get; } = [];
        public List<byte> Gets { get; } = [];
        private byte[]? pending; private int stale;
        public int SendFeatureReport(ReadOnlySpan<byte> report)
        {
            Sent.Add(report.ToArray()); if (RefuseReportZero && report[0] == 0) return -1;
            pending = report.ToArray(); stale = StaleReads; return report.Length;
        }
        public byte[] GetFeatureReport(byte reportId, int length)
        {
            Gets.Add(reportId); var r = new byte[length]; r[0] = reportId;
            if (pending is null || pending[0] != reportId) return r;
            if (stale-- > 0) { r[1] = 0x02; r[3] = 0x05; r[4] = 0x99; return r; }   // another command's answer
            r[1] = (byte)(pending[1] | 2); r[2] = pending[2]; r[3] = pending[3]; r[4] = pending[4];
            var payload = pending[3] == 0x00 ? Slots : Battery; payload.CopyTo(r, 7); return r;
        }
        public int Write(ReadOnlySpan<byte> report) => throw new InvalidOperationException("no output reports");
        public byte[] Read(int length, int timeoutMilliseconds) => throw new InvalidOperationException("no input reads");
        public void SetNonBlocking(bool nonBlocking) { }
        public byte[]? GetReportDescriptor(int maximumLength = 4096) => null;
        public HidReportLengths? GetReportLengths() => null;
        public void Dispose() { }
    }

    private sealed class Transport : IHidTransport
    {
        public BhPortClock Clock { get; } = new();
        public List<HidDeviceInfo> Infos { get; } = [];
        public Dictionary<string, Receiver> Devices { get; } = [];
        public List<string> Opened { get; } = [];
        public IReadOnlyList<HidDeviceInfo> Enumerate(ushort vendorId = 0, ushort productId = 0) => Infos.Where(d => d.VendorId == vendorId).ToArray();
        public IHidDevice OpenPath(byte[] path) { string key = Encoding.Latin1.GetString(path); Opened.Add(key); return Devices[key]; }
    }

    // The reporter's receiver from the #727 diagnostics (and the same layout in DAREU EK75 Pro
    // reports): only interface 3's 000C:0001 has the 65-byte feature report.
    private static Transport Husky(Receiver? device = null, bool refuseZero = false)
    {
        var t = new Transport();
        foreach (var (path, page, usage, iface) in new (string, ushort, ushort, int)[]
        {
            ("if0", 0x0001, 0x02, 0), ("if1", 0x0001, 0x06, 1), ("if2a", 0x0001, 0x06, 2), ("if2b", 0x000c, 0x01, 2), ("if2c", 0x0001, 0x80, 2),
            ("if2d", 0xff00, 0x01, 2), ("if2e", 0xff00, 0x01, 2), ("if3", 0x000c, 0x01, 3), ("if4a", 0x000d, 0x04, 4), ("if4b", 0x0001, 0x0e, 4),
        })
            t.Infos.Add(new(Encoding.Latin1.GetBytes(path), 0x260d, 0x0042, null, 0, null, "USB 2.4G Receiver", page, usage, iface));
        t.Devices["if3"] = device ?? new Receiver() { RefuseReportZero = refuseZero };
        return t;
    }

    [Fact]
    public async Task ReadsTheConnectedSlotOnInterfaceThreeWithReportZero()
    {
        var t = Husky(); var p = new DareuReceiverProvider(t, t.Clock);
        var s = Assert.Single(await p.PollAsync());
        Assert.Equal(("dareu:260d0042", "DAREU keyboard (2.4 GHz)", (int?)84, false, true, "keyboard"), (s.Key, s.Name, s.Level, s.Charging, s.Online, s.Kind));
        var device = t.Devices["if3"];
        Assert.Equal(["if3"], t.Opened);
        Assert.Equal(2, device.Sent.Count);
        Assert.Equal(new byte[] { 0x00, 0x00, 0x07, 0x00, 0xa0, 0x00 }, device.Sent[0][..6]);
        Assert.Equal(new byte[] { 0x00, 0x10, 0x03, 0x07, 0x80, 0x00 }, device.Sent[1][..6]);
        Assert.All(device.Sent, request => Assert.Equal(65, request.Length));
        Assert.Contains(p.Diagnostics, line => line.Contains("slot 1 pid 0043", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FallsBackToReportIdTenWhenReportZeroIsRefusedAndRemembersIt()
    {
        var t = Husky(refuseZero: true); var p = new DareuReceiverProvider(t, t.Clock);
        Assert.Equal(84, Assert.Single(await p.PollAsync()).Level);
        var device = t.Devices["if3"];
        Assert.Equal(new byte[] { 0x00, 0x0a, 0x0a }, device.Sent.Select(r => r[0]).ToArray());
        device.Sent.Clear(); Assert.Single(await p.PollAsync());
        Assert.All(device.Sent, request => Assert.Equal(0x0a, request[0]));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    public async Task StatusOneOrTwoIsCharging(byte status, bool charging)
    {
        var t = Husky(); t.Devices["if3"].Battery = [status, 57];
        var s = Assert.Single(await new DareuReceiverProvider(t, t.Clock).PollAsync());
        Assert.Equal((57, charging), (s.Level ?? -1, s.Charging));
    }

    [Fact]
    public async Task AnotherCommandsAnswerIsSkipped()
    {
        var t = Husky(); t.Devices["if3"] = new Receiver() { StaleReads = 2 };
        Assert.Equal(84, Assert.Single(await new DareuReceiverProvider(t, t.Clock).PollAsync()).Level);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(101)]
    public async Task LevelOutsideOneToHundredIsNoReading(byte level)
    {
        var t = Husky(); t.Devices["if3"].Battery = [0, level];
        Assert.Empty(await new DareuReceiverProvider(t, t.Clock).PollAsync());
    }

    [Fact]
    public async Task NoConnectedKeyboardKeepsTheLastReadingAsleepBelowThreeHundredSeconds()
    {
        var t = Husky(); var device = t.Devices["if3"]; var p = new DareuReceiverProvider(t, t.Clock);
        Assert.Single(await p.PollAsync());
        device.Slots = [1, 0, 0x00, 0x43]; device.Sent.Clear();
        var kept = Assert.Single(await p.PollAsync());
        Assert.Equal((84, false, true), (kept.Level ?? -1, kept.Online, kept.Asleep));
        Assert.Single(device.Sent);   // no battery read for a slot that isn't connected
        t.Clock.Now += 300; Assert.Empty(await p.PollAsync());
    }

    [Fact]
    public async Task OtherDareuIdsAndAReceiverWithoutTheInterfaceThreeCollectionAreNotOpened()
    {
        var t = new Transport();
        t.Infos.Add(new(Encoding.Latin1.GetBytes("a950"), 0x260d, 0x1074, null, 0, null, "DAREU A950", 0xff02, 0x02, 1));
        t.Infos.Add(new(Encoding.Latin1.GetBytes("if2b"), 0x260d, 0x0042, null, 0, null, "USB 2.4G Receiver", 0x000c, 0x01, 2));
        var p = new DareuReceiverProvider(t, t.Clock);
        Assert.Empty(await p.PollAsync()); Assert.Empty(t.Opened);
    }
}
