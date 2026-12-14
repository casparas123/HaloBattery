using HaloBattery.Core.Transport;
using HaloBattery.Tests.Golden;
using static HaloBattery.Tests.PulsarTestWire;

namespace HaloBattery.Tests;

// #544: ATK V1 X2 on its 8K NANO dongle 373B:11FE ("Compx" / "Wireless mouse 8k NANO dongle-L").
// Interface 1 lists ff02:0002 next to ff03-ff06, like the ATK X1 Pro (101A) and Fire X 8K (101B).
// The reply is the reporter's own capture from a source run of the Python reader:
// 08 04 00 00 00 02 50 00 10 3e ... a9 -> 80 %, 4158 mV.
public sealed class Device544AtkV1X2Tests
{
    private const string Product = "Wireless mouse 8k NANO dongle-L";
    private static readonly byte[] Captured = Convert.FromHexString("0804000000025000103e000000000000a9");

    private static HidDeviceInfo[] Receiver(ushort pid) =>
    [
        Info(0x373b, pid, "ff05", page: 0xff05, usage: 0, iface: 1, product: Product),
        Info(0x373b, pid, "ff03", page: 0xff03, usage: 0, iface: 1, product: Product),
        Info(0x373b, pid, "a", page: 0xff02, usage: 2, iface: 1, product: Product),
        Info(0x373b, pid, "ff04", page: 0xff04, usage: 2, iface: 1, product: Product),
        Info(0x373b, pid, "ff06", page: 0xff06, usage: 2, iface: 1, product: Product),
    ];

    [Fact]
    public async Task TheNanoDongleIsAskedOnFf02AndReadsTheCapturedLevel()
    {
        var infos = Receiver(0x11fe); var steps = new List<HidReplayStep>();
        Poll(steps, infos, (vid, sonix) => { if (vid == 0x373b && !sonix) Query(steps, infos[2], Captured); });
        var t = new PulsarTestTransport(steps); var r = Assert.Single(await t.Provider().PollAsync());
        Assert.Equal(("pulsar:373b11fe", "ATK V1 X2 (8K dongle)", 80, false, true), (r.Key, r.Name, r.Level.GetValueOrDefault(), r.Charging, r.Online));
        t.Complete();
    }

    [Fact]
    public async Task ANeighbouringIdIsNotAsked()
    {
        var infos = Receiver(0x11ff); var steps = new List<HidReplayStep>();
        Poll(steps, infos);
        var t = new PulsarTestTransport(steps);
        Assert.Empty(await t.Provider().PollAsync());
        t.Complete();
    }
}
