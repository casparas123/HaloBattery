using HaloBattery.Core.Abstractions;
using HaloBattery.Core.Transport;

namespace HaloBattery.Core.Providers.Vendors;

// The ROG Delta S Wireless headset on its 2.4 GHz receiver (0B05:1A31, #963). Protocol facts from
// mstfemre/riasdelta (MIT; a Linux app by a Delta S Wireless owner), README "Battery protocol" and
// src/battery.cpp at d1e00cb1c1d6ddaf32f4ebe63093e601d11618b6 (facts only, own C#): the receiver's
// vendor collection (usage page FF00) has 64-byte reports without a report id and speaks the ROG
// Delta II / Pelta exchange minus their 0xCC report id, so every byte sits one place earlier.
// 12 07 is answered with 12 07 00 00 xx LL, LL the level in percent; FE means the headset hasn't
// reported yet and 0 is no level either (a running headset switches itself off first). FF AA means
// the receiver has nothing to answer with (headset off). No charging signal: on the cable the answer
// is the same, 12 08 goes unanswered and nothing arrives unasked, so charging is never asked or
// known. A hung receiver makes every write block for the USB timeout and fail until it is replugged,
// so failed writes back off (DeltaSWriteFailureLimit, DeltaSBackoffSeconds).
// Also describing it (cited, not copied; both GPL-3.0 and untested on hardware there):
// ferloom/Wireless-Device-Battery-Monitor src/drivers/rog_pelta.rs @2da54875 and
// BigTiger12688/BatteryHub device-library/rules/0B05-1A31.json @d8af8828 (FF00:0001 with 65-byte
// input and output reports, request 00 12 07, level byte 5 after the report id).
// Unverified in Halo. Only 00 12 07 is ever sent to this receiver.
public sealed partial class AsusProvider
{
    public const ushort DeltaSProductId = 0x1a31;
    public const string DeltaSName = "ROG Delta S Wireless";
    public const string DeltaSKey = "asus:rog-delta-s-wireless";
    /// <summary>Report id 0 plus the 64-byte report, as Windows counts the vendor collection's reports.</summary>
    public const int DeltaSPacketLength = 65;
    /// <summary>Writes that fail in a row before the receiver is left alone for <see cref="DeltaSBackoffSeconds"/>.</summary>
    public const int DeltaSWriteFailureLimit = 3;
    public const double DeltaSBackoffSeconds = 300;
    private const int DeltaSReadTimeout = 300, DeltaSSilentReads = 4, DeltaSMaxReads = 8;
    private readonly Dictionary<string, (int Failures, double RetryAt)> deltaSWrites = new(StringComparer.Ordinal);

    public readonly record struct DeltaSReply(bool HeadsetOff, int? Level);
    public static byte[] DeltaSRequest() => Pad([0, 0x12, 7], DeltaSPacketLength);
    /// <summary>The receiver's answer, with or without the leading report id 0: FF AA = headset off; a
    /// 12 07 echo with the level at byte 5 of the data (1-100, else no level). Null for any other report.</summary>
    public static DeltaSReply? ParseDeltaSReply(ReadOnlySpan<byte> r)
    {
        if (IsError(r)) return new(true, null);
        int? m = Offset(r, (0x12, 7)); if (m is null) return null;
        int at = m.Value + 5; int raw = at < r.Length ? r[at] : -1;
        return new(false, raw is >= 1 and <= 100 ? raw : null);
    }

    private void PollDeltaS(IReadOnlyList<HidDeviceInfo> infos, List<DeviceStatus> output, CancellationToken token)
    {
        var receiver = infos.Where(i => i.ProductId == DeltaSProductId).ToArray();
        // Unplugged: a receiver plugged in again starts without the failed writes (only a replug cures a hang).
        if (receiver.Length == 0) { deltaSWrites.Clear(); return; }
        HidDeviceInfo? chosen = null;
        foreach (var d in receiver)
        {
            if (d.UsagePage != 0xff00 || d.Usage != 1) continue;
            token.ThrowIfCancellationRequested(); var lengths = reportCaps?.Get(d.Path); token.ThrowIfCancellationRequested();
            if (lengths is not null && (lengths.Input != DeltaSPacketLength || lengths.Output != DeltaSPacketLength))
            {
                Note($"  {DeltaSName} {d.UsagePage:x4}:{d.Usage:x4} input={lengths.Input} output={lengths.Output}: not 65-byte reports; skipped");
                continue;
            }
            chosen = d; break;
        }
        int? level = null;
        if (chosen is null) Note($"[ASUS] {DeltaSName} pid={DeltaSProductId:x4}: no ff00:0001 collection with 65-byte reports");
        else
        {
            Note($"[ASUS] {DeltaSName} pid={chosen.ProductId:x4} usage={chosen.UsagePage:x4}:{chosen.Usage:x4}");
            level = ReadDeltaS(chosen.Path, token);
        }
        // Like the Delta II: the receiver keeps its icon, without a level while the headset is off or silent.
        output.Add(new(DeltaSKey, DeltaSName, level, false, true, Name, Kind: "headset", ChargingKnown: false));
    }

    private int? ReadDeltaS(byte[] path, CancellationToken token)
    {
        string key = Convert.ToHexString(path); double now = monotonic();
        foreach (var stale in deltaSWrites.Keys.Where(k => k != key).ToArray()) deltaSWrites.Remove(stale);
        deltaSWrites.TryGetValue(key, out var failing);
        if (failing.Failures >= DeltaSWriteFailureLimit && now < failing.RetryAt)
        {
            Note($"    not asking: the last {failing.Failures} writes failed; next try in {Math.Ceiling(failing.RetryAt - now)} s (replugging the receiver helps)");
            return null;
        }
        IHidDevice? dev = null;
        try
        {
            try { token.ThrowIfCancellationRequested(); dev = transport.OpenPath(path); token.ThrowIfCancellationRequested(); }
            catch (Exception e) when (IsIo(e)) { Note("    open: " + e.Message); return null; }
            // stale reports (volume or button events) are left behind first
            for (int i = 0; i < 16; i++)
            {
                try { if (Receive(dev, DeltaSPacketLength, 1, token).Length == 0) break; }
                catch (Exception e) when (IsIo(e)) { break; }
            }
            var packet = DeltaSRequest(); string? failure = null;
            try { int sent = Send(dev, packet, false, token); if (sent != packet.Length) failure = $"returned {sent} of {packet.Length} bytes"; }
            catch (Exception e) when (IsIo(e)) { failure = e.Message; }
            if (failure is not null)
            {
                // One write per poll: a failed one is not retried until the next poll, and after
                // DeltaSWriteFailureLimit in a row the receiver is left alone for a while.
                int failures = failing.Failures + 1; bool backOff = failures >= DeltaSWriteFailureLimit;
                deltaSWrites[key] = (failures, backOff ? now + DeltaSBackoffSeconds : 0);
                Note("    write failed: " + failure);
                if (backOff) Note($"    {failures} writes in a row failed: not asking this receiver for {DeltaSBackoffSeconds} s");
                return null;
            }
            deltaSWrites.Remove(key);
            int silent = 0;
            for (int read = 0; read < DeltaSMaxReads && silent < DeltaSSilentReads; read++)
            {
                byte[] r;
                try { r = Receive(dev, DeltaSPacketLength, DeltaSReadTimeout, token); }
                catch (Exception e) when (IsIo(e)) { Note("    read: " + e.Message); return null; }
                if (r.Length == 0) { silent++; continue; }
                if (ParseDeltaSReply(r) is not { } reply) { Note("    event frame skipped: " + Hex(r, 16)); continue; }
                if (reply.HeadsetOff) { Note("    FF AA: headset off"); return null; }
                Note("    battery reply: " + Hex(r, 16));
                if (reply.Level is { } level) Note($"  -> {level}%");
                else Note("    no level (FE: the headset hasn't reported yet; 0 or above 100: none)");
                return reply.Level;
            }
            Note("    no answer");
            return null;
        }
        finally { Close(dev); }
    }
}
