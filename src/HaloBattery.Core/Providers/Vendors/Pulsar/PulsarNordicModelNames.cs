namespace HaloBattery.Core.Providers.Vendors.Pulsar;

/// <summary>#932: Pulsar's Nordic wireless mice by the (CID, MID) pair they answer the 0x01 handshake with
/// (PulsarProvider.MakeNordicModelRequest). The pairs are Pulsar Fusion's Cfg.ini as listed by
/// packerlschupfer/pulsar-mouse-linux @ 7c7198d4b419eddbb7fef17ce00a9910d9a4998a (MIT)
/// src/pulsar_mouse/drivers/nordic.py and by OpenMouse-Project/mouse-protocol @
/// da38edb512abda0cabde626f6f60c0aab914e8ae (AGPL-3.0) src/drivers/pulsar/model-names.ts; facts only, no
/// code taken. CID is 6 for every model. Only (6, 7), an Xlite V3, has been read off hardware there.
/// Names are written the way Halo names Pulsar mice and drop "Wireless" (the icon's suffix says the link).
/// Fusion's file has two names twice (0x12 and 0x14, 0x13 and 0x15, models with different button counts),
/// kept as listed. A MID outside the table keeps the receiver's own name: one receiver id serves every
/// model here, so a guess would be worse.</summary>
public static class PulsarNordicModelNames
{
    public const int Cid = 6;
    public static IReadOnlyDictionary<int, string> Names { get; } = new Dictionary<int, string>
    {
        [0x01] = "Pulsar Xlite",
        [0x02] = "Pulsar Xlite Mini",
        [0x03] = "Pulsar X2 Mini",
        [0x04] = "Pulsar X2",
        [0x05] = "Pulsar X2 Mini Bruce Lee",
        [0x06] = "Pulsar X2 Bruce Lee",
        [0x07] = "Pulsar Xlite V3",
        [0x08] = "Pulsar X2A",
        [0x09] = "Pulsar X2A Mini",
        [0x0a] = "Pulsar X2 V2",
        [0x0b] = "Pulsar X2 V2 Mini",
        [0x0c] = "Pulsar X2H",
        [0x0d] = "Pulsar X2H Mini",
        [0x0e] = "Pulsar Xlite V3 Mini",
        [0x0f] = "Pulsar Xlite V3 Large",
        [0x10] = "Pulsar Xlite V3 Custom Optical",
        [0x11] = "Pulsar Xlite V3 Custom Mech",
        [0x12] = "Pulsar X2 Custom Optical",
        [0x13] = "Pulsar X2 Custom Mech",
        [0x14] = "Pulsar X2 Custom Optical",
        [0x15] = "Pulsar X2 Custom Mech",
    };
    public static string? ModelName(int mid) => Names.TryGetValue(mid, out var name) ? name : null;
}
