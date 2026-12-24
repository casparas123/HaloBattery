using HaloBattery.Core.Providers.Vendors.Pulsar;
using HaloBattery.Core.Providers.Vendors.Shared;

namespace HaloBattery.Core.Providers.Vendors;

public sealed partial class PulsarProvider
{
    // #604, dongkid/g49-web-control at da76cef7822741421a7612f1db4bbdb18d199dfd:
    // js/protocol.js lines 48-79, 581-603 and js/mouse-api.js lines 164-185.
    // Same report-8 command 04 and checksum. WebHID filters FF04, but on Windows
    // only FF02:0002 carries report 8 (17-byte input/output); FF04 is feature-only.
    public static IReadOnlySet<ushort> Redragon4kPids { get; } = new HashSet<ushort> { 0xf54c, 0xf54f, 0xf55f, 0xf54e, 0xf54d };
    public const double RedragonRefresh = 15.0;   // seconds; receiver power-cycle refresh
    private static bool IsRedragon4k(ushort vid, ushort pid) => vid == 0x3554 && Redragon4kPids.Contains(pid);
    // #607: the ME5 Pro receiver and cable (providers/pulsar.py poll: me5).
    private static bool IsMe5(ushort vid, ushort pid) => vid == 0x3554 && pid is 0xf5bc or 0xfb2d;
    public static byte[] MakeModelRequest()
    { var frame = new byte[17]; frame[0] = 8; frame[1] = 0x10; frame[16] = (byte)CompXProtocol.Checksum(frame.AsSpan(0, 16)); return frame; }
    /// <summary>qu1ncky/BatteryTray src/providers/oem_mouse.rs @0d0cb99 (MIT, facts only): command 03
    /// asks a receiver whether its mouse is linked, in the same 17-byte frame (08 03 .. 4a).</summary>
    public static byte[] MakeLinkRequest()
    { var frame = new byte[17]; frame[0] = 8; frame[1] = 3; frame[16] = (byte)CompXProtocol.Checksum(frame.AsSpan(0, 16)); return frame; }
    /// <summary>The answer to command 03: status 0, at least one data byte, data byte 6 non-zero
    /// when the mouse is linked. Null for anything else (refused, another command, bad checksum).</summary>
    public static bool? ParseLink(ReadOnlySpan<byte> r)
    {
        if (r.Length < 17 || r[0] != 8 || r[1] != 3 || r[16] != CompXProtocol.Checksum(r[..16]) || r[2] != 0 || r[5] < 1) return null;
        return r[6] != 0;
    }
    /// <summary>How a CompX id's level is asked: LinkCheckPids first ask command 03.</summary>
    public static PulsarQueryKind PowerKind(ushort vid, ushort pid) => LinkCheckPids.Contains((vid, pid)) ? PulsarQueryKind.LinkedPower : PulsarQueryKind.Power;
    public static (int Cid, int Mid)? ParseModel(ReadOnlySpan<byte> r)
    {
        if (r.Length < 17 || r[0] != 8 || r[1] != 0x10 || r[16] != CompXProtocol.Checksum(r[..16]) || r[2] != 0 || r[5] < 2) return null;
        return (r[6], r[7]);
    }

    /// <summary>#932: Pulsar's 4K receiver for its Nordic wireless mice; the only id whose mouse is asked
    /// its model with the 0x01 handshake.</summary>
    public const ushort NordicReceiverPid = 0xf509;
    /// <summary>#932: the handshake Pulsar Fusion sends as a Nordic mouse connects (its "CheckPsd" query,
    /// command 0x01), from packerlschupfer/pulsar-mouse-linux @ 7c7198d4b419eddbb7fef17ce00a9910d9a4998a
    /// (MIT) src/pulsar_mouse/drivers/nordic.py, which quotes two usbmon captures of Fusion, and
    /// OpenMouse-Project/mouse-protocol @ da38edb512abda0cabde626f6f60c0aab914e8ae (AGPL-3.0)
    /// src/drivers/pulsar/pulsar-hid.ts; facts only, no code taken. Same 17-byte report-8 frame and
    /// checksum as the power query, eight declared data bytes (byte 5), a four-byte nonce at bytes 6-9.
    /// Fusion and both sources send a random nonce, and the mouse answers with the same CID and MID
    /// whatever it is; this one is fixed to the nonce of a captured Fusion request so the frame is
    /// always the same. Not zero: a zero nonce was refused (status 1 at byte 2).</summary>
    public static byte[] MakeNordicModelRequest()
    {
        var frame = new byte[17]; frame[0] = 8; frame[1] = 1; frame[5] = 8;
        frame[6] = 0x5f; frame[7] = 0x5f; frame[8] = 0x32; frame[9] = 0x5d;
        frame[16] = (byte)CompXProtocol.Checksum(frame.AsSpan(0, 16)); return frame;
    }
    /// <summary>#932: the MID in an answer to the handshake: report 8, command 0x01, a valid checksum,
    /// status 0 at byte 2, CID 6 at byte 10 (every model Fusion lists) and a non-zero MID at byte 11.
    /// Bytes 6-9 (the nonce, transformed) and byte 12 are not used. Null for anything else: a refusal,
    /// another CID, a power or event frame.</summary>
    public static int? ParseNordicModel(ReadOnlySpan<byte> r)
    {
        if (r.Length < 17 || r[0] != 8 || r[1] != 1 || r[16] != CompXProtocol.Checksum(r[..16])) return null;
        if (r[2] != 0) return null;   // refused
        if (r[10] != PulsarNordicModelNames.Cid) return null;
        return r[11] == 0 ? null : r[11];
    }

    /// <summary>providers/pulsar.py SONIX_BATTERY_COMMAND (#213).</summary>
    public static ReadOnlySpan<byte> SonixBatteryCommand => [0x08, 0x81, 0x01];
    /// <summary>providers/pulsar.py SONIX_CHARGING_COMMAND (#575, BatteryHub port).</summary>
    public static ReadOnlySpan<byte> SonixChargingCommand => [0x08, 0x83, 0x01];

    /// <summary>providers/pulsar.py make_sonix_request: hidapi report id 0, then the
    /// 64-byte packet whose little-endian checksum sits at wire bytes 62-63.</summary>
    public static byte[] MakeSonixRequest() => MakeSonixRequest(SonixBatteryCommand);
    public static byte[] MakeSonixRequest(ReadOnlySpan<byte> command)
    {
        var report = new byte[65]; command.CopyTo(report.AsSpan(2));
        int sum = 0; for (int i = 1; i < 63; i++) sum += report[i];
        report[63] = (byte)(sum & 255); report[64] = (byte)((sum >> 8) & 255); return report;
    }
    public static int? ParseSonixPower(ReadOnlySpan<byte> r) => r.Length <= 7 || r[2] != 8 || r[3] != 0x81 || r[4] != 1 || r[7] > 100 ? null : r[7];
    /// <summary>providers/pulsar.py parse_sonix_charging: the 08 83 01 reply, value 0 or 1.</summary>
    public static bool? ParseSonixCharging(ReadOnlySpan<byte> r) => r.Length <= 7 || r[2] != 8 || r[3] != 0x83 || r[4] != 1 || r[7] > 1 ? null : r[7] == 1;

    /// <summary>providers/pulsar.py parse_b4 (#575): [b4][percent][..][..][84/85, or 86 on the
    /// wired mouse][40][charging], after an optional hidapi report-id byte.</summary>
    public static (int Level, bool Charging)? ParseB4(ReadOnlySpan<byte> response, bool direct)
    {
        var b = response;
        if (b.Length >= 65 && b[0] == 0x00) b = b[1..];
        if (b.Length < 7 || b[0] != 0xb4 || b[1] > 100) return null;
        if (!(b[4] is 0x84 or 0x85 || (direct && b[4] == 0x86))) return null;
        if (b[5] != 0x40 || b[6] > 1) return null;
        return (b[1], b[6] == 1);
    }

    /// <summary>providers/pulsar.py parse_me5_power (#607): a power reply whose flag is 0 or 1
    /// and which is not the echoed request (ferloom PR #703 checks for the echo).</summary>
    public static (int Level, bool Charging)? ParseMe5Power(ReadOnlySpan<byte> r)
    {
        var power = CompXProtocol.ParsePower(r);
        if (power is null || r[7] > 1 || r[..CompXProtocol.PayloadLength].SequenceEqual(CompXProtocol.MakeRequest())) return null;
        return power;
    }
}
