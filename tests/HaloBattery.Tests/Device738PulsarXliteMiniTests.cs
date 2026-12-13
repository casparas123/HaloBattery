using HaloBattery.Core.Providers.Vendors;
using HaloBattery.Core.Transport;
using HaloBattery.Tests.Golden;
using static HaloBattery.Tests.PulsarTestWire;

namespace HaloBattery.Tests;

// #738: the Pulsar Xlite Mini Wireless on its own Compx receiver 25A7:FA7C ("Compx" / "Xlite Mini
// Wireless"), the same collection layout as the CompX receivers already read (FF02:0002 on
// interface 1). FA7C is also the Fantech Helios Go XD5 / VGN F1 receiver, read by FantechProvider,
// so this reader only takes a receiver that names itself "Xlite Mini Wireless".
public sealed class Device738PulsarXliteMiniTests
{
    private static HidDeviceInfo Receiver(string product = "Xlite Mini Wireless", string path = "xlite") =>
        Info(0x25a7, 0xfa7c, path, product: product);

    // A CompX power reply: level, charging flag and millivolts, with its checksum.
    private static byte[] Power(byte level, byte charging, int mv)
    {
        var r = new byte[17]; r[0] = 0x08; r[1] = 0x04; r[5] = 0x02; r[6] = level; r[7] = charging; r[8] = (byte)(mv >> 8); r[9] = (byte)mv;
        r[16] = (byte)((0x55 - r[..16].Sum(b => b)) & 0xff); return r;
    }

    [Fact]
    public void TheReceiverIsClaimedOnlyUnderItsOwnName()
    {
        Assert.Equal("Pulsar Xlite Mini Wireless", PulsarProvider.Pids[0x25a7][0xfa7c]);
        Assert.True(PulsarProvider.ProductAllowed(0x25a7, 0xfa7c, " Xlite Mini Wireless "));
        Assert.False(PulsarProvider.ProductAllowed(0x25a7, 0xfa7c, "VGN F1"));
        Assert.False(PulsarProvider.ProductAllowed(0x25a7, 0xfa7c, null));
        Assert.True(PulsarProvider.ProductAllowed(0x3710, 0x5406, "anything"));
    }

    [Fact]
    public async Task TheXliteMiniReceiverIsReadWithTheCompxPowerFrame()
    {
        var rx = Receiver();
        var steps = new List<HidReplayStep>();
        Poll(steps, [rx], (vid, sonix) => { if (vid == 0x25a7 && !sonix) Query(steps, rx, Power(72, 0, 3950)); });
        Poll(steps, [rx], (vid, sonix) => { if (vid == 0x25a7 && !sonix) Query(steps, rx, Power(73, 1, 4100)); });
        var transport = new PulsarTestTransport(steps); var provider = transport.Provider();
        var first = Assert.Single(await provider.PollAsync());
        Assert.Equal(("pulsar:25a7fa7c", "Pulsar Xlite Mini Wireless", (int?)72, false, true), (first.Key, first.Name, first.Level, first.Charging, first.Online));
        Assert.Contains("  3950 mV", provider.Diagnostics);
        var second = Assert.Single(await provider.PollAsync());
        Assert.Equal(((int?)73, true), (second.Level, second.Charging));
        transport.Complete();
    }

    [Fact]
    public async Task AnotherMakersReceiverOnTheSameIdIsNotOpened()
    {
        // A VGN F1 or Fantech receiver on 25A7:FA7C stays with FantechProvider: no open, no write.
        var steps = new List<HidReplayStep>();
        Poll(steps, [Receiver("VGN F1", "vgn"), Receiver("", "blank")]);
        var transport = new PulsarTestTransport(steps);
        Assert.Empty(await transport.Provider().PollAsync());
        transport.Complete();
    }
}
