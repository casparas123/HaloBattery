using System.Text.Json;
using HaloBattery.Core.Abstractions;
using HaloBattery.Core.Providers.Generic;
using HaloBattery.Core.Transport;

namespace HaloBattery.Tests;

// #944: WEIKAV VEGA108 on the SONiX receiver 0C45:FEF9 that the WEIKAV NUT75 (#726) already uses.
// The HID list is the reporter's Diagnostics (product "VEGA108 2.4G", manufacturer HFD). WEIKAV's
// web driver puts the VEGA108 2.4G in the NUT75's driver family, so it is asked exactly the NUT75's
// question (00 AA 10 18 + zeros, 33 bytes) on interface 3 FF60:0061: level byte 25, charging only
// byte 26 == 1. It has its own key so a NUT75 and a VEGA108 never share an icon or history.
public sealed class Device944WeikavVega108Tests
{
    private const ushort Sonix = 0x0c45, Receiver = 0xfef9;

    private static HidDeviceInfo Info(string tag, int iface, ushort page, ushort usage, string product, ushort pid = Receiver) =>
        ScriptedHidTransport.Info($"{tag}-{pid:x4}-{iface}-{page:x4}-{usage:x4}", Sonix, pid, page, usage, iface, product);

    // The reporter's receiver, every collection in the order the Diagnostics file lists them.
    private static HidDeviceInfo[] Reporter(string product = "VEGA108 2.4G", string tag = "vega", ushort pid = Receiver) =>
    [
        Info(tag, 0, 0x0001, 0x0006, product, pid), Info(tag, 1, 0x0001, 0x0002, product, pid),
        Info(tag, 2, 0x0001, 0x0006, product, pid), Info(tag, 2, 0x000c, 0x0001, product, pid),
        Info(tag, 2, 0x0001, 0x0080, product, pid), Info(tag, 3, 0xff60, 0x0061, product, pid),
        Info(tag, 4, 0xff70, 0x0071, product, pid),
    ];

    private const string VegaStatusPath = "vega-fef9-3-ff60-0061";

    private static byte[] Reply(int level, int charge = 0)
    {
        var r = new byte[32];
        r[0] = 0x55; r[1] = 0x10; r[2] = 0x18;
        r[25] = (byte)level; r[26] = (byte)charge;
        return r;
    }

    private static GenericHidProtocolProvider Provider(IHidTransport hid, IClock clock) => new("gs3075t", hid, clock);

    private static (ScriptedHidTransport Hid, ReceiverClock Clock) Transport(params HidDeviceInfo[] infos)
    {
        var clock = new ReceiverClock();
        return (new ScriptedHidTransport(infos) { Clock = clock }, clock);
    }

    [Fact]
    public async Task TheReportersReceiverIsAskedOnceOnItsInterface3VendorCollection()
    {
        var (hid, clock) = Transport(Reporter());
        var device = new ScriptedHidDevice(Reply(73)); hid.ByPath[VegaStatusPath] = device;

        var status = Assert.Single(await Provider(hid, clock).PollAsync());

        Assert.Equal(("weikav:vega108", "WEIKAV VEGA108", (int?)73, false, true, true, "keyboard"),
            (status.Key, status.Name, status.Level, status.Charging, status.ChargingKnown, status.Online, status.Kind));
        Assert.Equal(VegaStatusPath, Assert.Single(hid.Opened));
        var write = Assert.Single(device.Writes);
        Assert.Equal(33, write.Length);
        Assert.Equal(new byte[] { 0x00, 0xaa, 0x10, 0x18 }, write[..4]);
        Assert.All(write[4..], value => Assert.Equal(0, value));
        Assert.Empty(device.Features);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]   // charging for the GS3075T, not in WEIKAV's driver (byte 26 == 1 only)
    [InlineData(0, false)]
    public async Task OnlyChargeStateOneIsCharging(int charge, bool charging)
    {
        var (hid, clock) = Transport(Reporter());
        hid.ByPath[VegaStatusPath] = new ScriptedHidDevice(Reply(58, charge));
        var status = Assert.Single(await Provider(hid, clock).PollAsync());
        Assert.Equal(("weikav:vega108", (int?)58, charging, true), (status.Key, status.Level, status.Charging, status.ChargingKnown));
    }

    [Fact]
    public async Task TheProductStringIsTrimmedAndCaseInsensitive()
    {
        var (hid, clock) = Transport(Reporter("  vega108 2.4g  "));
        hid.ByPath[VegaStatusPath] = new ScriptedHidDevice(Reply(66));
        var status = Assert.Single(await Provider(hid, clock).PollAsync());
        Assert.Equal(("weikav:vega108", "WEIKAV VEGA108", (int?)66), (status.Key, status.Name, status.Level));
    }

    [Fact]
    public async Task ANut75AndAVega108OnTwoReceiversGetTwoRowsWithTheirOwnKeysAndLevels()
    {
        var (hid, clock) = Transport([.. Reporter("NUT75 2.4G", "nut"), .. Reporter()]);
        var nut = new ScriptedHidDevice(Reply(41)); hid.ByPath["nut-fef9-3-ff60-0061"] = nut;
        var vega = new ScriptedHidDevice(Reply(88, 1)); hid.ByPath[VegaStatusPath] = vega;

        var statuses = await Provider(hid, clock).PollAsync();

        Assert.Equal(2, statuses.Count);
        var first = Assert.Single(statuses, s => s.Key == "weikav:fef9");
        var second = Assert.Single(statuses, s => s.Key == "weikav:vega108");
        Assert.Equal(("WEIKAV NUT75", (int?)41, false), (first.Name, first.Level, first.Charging));
        Assert.Equal(("WEIKAV VEGA108", (int?)88, true), (second.Name, second.Level, second.Charging));
        Assert.Equal(new[] { "nut-fef9-3-ff60-0061", VegaStatusPath }, hid.Opened.Order(StringComparer.Ordinal));
        Assert.Single(nut.Writes);
        Assert.Single(vega.Writes);
    }

    [Theory]
    [InlineData("NUT87 2.4G")]
    [InlineData("2.4G Dongle")]
    [InlineData("F87S")]
    [InlineData("AULA F87S")]
    [InlineData("MOX65 2.4G")]
    [InlineData("VEGA 2.4G")]
    [InlineData("")]
    public async Task AnotherBoardOnTheSameReceiverIdIsNeverOpened(string product)
    {
        var (hid, clock) = Transport(Reporter(product));
        hid.ByPath[VegaStatusPath] = new ScriptedHidDevice(Reply(73));
        Assert.Empty(await Provider(hid, clock).PollAsync());
        Assert.Empty(hid.Opened);
    }

    [Theory]
    [InlineData("VEGA108 2.4G")]
    [InlineData("GS3075T 2.4G")]
    public async Task TheGs3075tAndVega108ReceiversDoNotClaimEachOther(string product)
    {
        // A VEGA108 product string on the GS3075T's receiver id 0C45:FEFE, and the GS3075T's on FEF9.
        ushort pid = product.StartsWith("VEGA", StringComparison.Ordinal) ? (ushort)0xfefe : Receiver;
        var (hid, clock) = Transport(Reporter(product, "other", pid));
        Assert.Empty(await Provider(hid, clock).PollAsync());
        Assert.Empty(hid.Opened);
    }

    [Fact]
    public async Task TheInterface4CollectionIsNeverAsked()
    {
        // A VEGA108 receiver that lists only its FF70:0071 collection gets nothing written.
        var (hid, clock) = Transport(Info("vega", 4, 0xff70, 0x0071, "VEGA108 2.4G"));
        Assert.Empty(await Provider(hid, clock).PollAsync());
        Assert.Empty(hid.Opened);
    }

    [Fact]
    public async Task ARequestAndItsReplyAreWrittenToDiagnosticsForTheVega108Only()
    {
        var (hid, clock) = Transport([.. Reporter("NUT75 2.4G", "nut"), .. Reporter()]);
        hid.ByPath["nut-fef9-3-ff60-0061"] = new ScriptedHidDevice(Reply(41));
        hid.ByPath[VegaStatusPath] = new ScriptedHidDevice(Reply(73, 1));
        var provider = Provider(hid, clock);
        await provider.PollAsync();
        Assert.Equal(new[]
        {
            "[gs3075t] sent 00aa10180000000000000000 (33 bytes)",
            "[gs3075t] reply 551018000000000000000000 (32 bytes)",
            "[gs3075t] read: 73% charging",
        }, provider.Diagnostics);
    }

    [Fact]
    public async Task NoAnswerIsWrittenToDiagnostics()
    {
        var (hid, clock) = Transport(Reporter());
        hid.ByPath[VegaStatusPath] = new ScriptedHidDevice();
        var provider = Provider(hid, clock);
        Assert.Empty(await provider.PollAsync());
        Assert.Contains("[gs3075t] no reply of the expected shape within 750 ms", provider.Diagnostics);
    }

    [Fact]
    public void TheVega108ExchangeIsTheNut75ExchangeWithDiagnostics()
    {
        var definition = GenericHidDefinitions.Get("gs3075t");
        var nut = Assert.Single(definition.Exchanges, e => e.Id == "weikav_status");
        var vega = Assert.Single(definition.Exchanges, e => e.Id == "weikav_vega108_status");
        Assert.False(nut.TraceReplies);
        Assert.True(vega.TraceReplies);
        var copy = JsonSerializer.Deserialize(JsonSerializer.Serialize(vega, ProtocolJsonContext.Default.HidExchangeDefinition),
            ProtocolJsonContext.Default.HidExchangeDefinition)!;
        copy.Id = nut.Id; copy.TraceReplies = false;
        Assert.Equal(JsonSerializer.Serialize(nut, ProtocolJsonContext.Default.HidExchangeDefinition),
            JsonSerializer.Serialize(copy, ProtocolJsonContext.Default.HidExchangeDefinition));
        Assert.Equal("weikav_reply", vega.Parser);
    }
}
