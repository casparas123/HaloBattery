using System.Globalization;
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
// Test build 1 (#963): the reporter's receiver answered 12 07 with level byte 0 while the headset was
// on, and the icon sometimes vanished. Every poll's Diagnostics therefore also print the receiver's
// last DeltaSHistoryLength exchanges (time, open, drained frames, write result and time, every frame
// received, outcome, exchange and poll time), a poll cut short mid-exchange included, plus when the
// receiver was last missing from the vendor's HID list (the only way the row leaves while it stays
// plugged in: a failed or timed-out poll keeps it greyed). Only the first FF00:0001 collection with
// 65-byte reports is ever asked, so the history belongs to that one receiver path and starts over
// when another receiver takes its place or the receiver is unplugged.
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
    /// <summary>Exchanges kept for Diagnostics, newest last; a fixed ring, so memory never grows.</summary>
    public const int DeltaSHistoryLength = 12;
    private readonly DeltaSHistory deltaSHistory = new();
    // The receiver was enumerated earlier in this session (so its absence is worth a line), since when
    // it is missing from the vendor's HID list, and the last such gap ("HH:mm:ss to HH:mm:ss").
    private bool deltaSSeen;
    private string? deltaSMissingSince, deltaSLastGap;
    // Monotonic start of the current PollCore, for the poll time in the Delta S lines.
    private double pollStarted;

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
        // Unplugged: a receiver plugged in again starts without the failed writes (only a replug cures a hang)
        // and without the old exchanges. Its row leaves the tray here, so a receiver seen earlier in this
        // session says so in Diagnostics: a file saved while the icon is gone shows whether Halo's list lacked it.
        if (receiver.Length == 0)
        {
            deltaSWrites.Clear(); deltaSHistory.Clear();
            if (deltaSSeen)
            {
                deltaSMissingSince ??= ClockText();
                Note($"[ASUS] {DeltaSName}: 0b05:1a31 not in this poll's HID list (missing since {deltaSMissingSince}); no icon until it is listed again");
            }
            return;
        }
        deltaSSeen = true;
        if (deltaSMissingSince is not null) { deltaSLastGap = $"{deltaSMissingSince} to {ClockText()}"; deltaSMissingSince = null; }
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
            Note(DeltaSHistoryHeader);
            foreach (var entry in deltaSHistory.Entries()) Note("      " + entry);
        }
        if (deltaSLastGap is not null) Note($"    receiver last missing from the HID list: {deltaSLastGap} (its icon was gone and its exchanges were cleared)");
        // Like the Delta II: the receiver keeps its icon, without a level while the headset is off or silent.
        output.Add(new(DeltaSKey, DeltaSName, level, false, true, Name, Kind: "headset", ChargingKnown: false));
    }

    private int? ReadDeltaS(byte[] path, CancellationToken token)
    {
        string key = Convert.ToHexString(path); double now = monotonic();
        foreach (var stale in deltaSWrites.Keys.Where(k => k != key).ToArray()) deltaSWrites.Remove(stale);
        // Another receiver took the first place (or the path changed): its exchanges are its own.
        deltaSHistory.Use(key);
        var exchange = new List<string>(12); string stamp = ClockText(); string? outcome = null; int silent = 0;
        try
        {
            deltaSWrites.TryGetValue(key, out var failing);
            if (failing.Failures >= DeltaSWriteFailureLimit && now < failing.RetryAt)
            {
                Note($"    not asking: the last {failing.Failures} writes failed; next try in {Math.Ceiling(failing.RetryAt - now)} s (replugging the receiver helps)");
                outcome = $"backing off ({failing.Failures} writes failed; next try in {Math.Ceiling(failing.RetryAt - now)} s)";
                return null;
            }
            IHidDevice? dev = null;
            try
            {
                try { token.ThrowIfCancellationRequested(); dev = transport.OpenPath(path); token.ThrowIfCancellationRequested(); }
                catch (Exception e) when (IsIo(e)) { Note("    open: " + e.Message); outcome = "open failed: " + e.Message; return null; }
                exchange.Add("open ok");
                // stale reports (volume or button events) are left behind first
                int drained = 0;
                for (int i = 0; i < 16; i++)
                {
                    try { if (Receive(dev, DeltaSPacketLength, 1, token).Length == 0) break; drained++; }
                    catch (Exception e) when (IsIo(e)) { break; }
                }
                exchange.Add($"drained {drained}");
                var packet = DeltaSRequest(); string? failure = null; double writeStart = monotonic();
                try { int sent = Send(dev, packet, false, token); if (sent != packet.Length) failure = $"returned {sent} of {packet.Length} bytes"; }
                catch (Exception e) when (IsIo(e)) { failure = e.Message; }
                exchange.Add($"write {(failure is null ? packet.Length + " bytes" : "failed (" + failure + ")")} in {Milliseconds(writeStart)} ms");
                if (failure is not null)
                {
                    // One write per poll: a failed one is not retried until the next poll, and after
                    // DeltaSWriteFailureLimit in a row the receiver is left alone for a while.
                    int failures = failing.Failures + 1; bool backOff = failures >= DeltaSWriteFailureLimit;
                    deltaSWrites[key] = (failures, backOff ? now + DeltaSBackoffSeconds : 0);
                    Note("    write failed: " + failure);
                    if (backOff) Note($"    {failures} writes in a row failed: not asking this receiver for {DeltaSBackoffSeconds} s");
                    outcome = backOff ? $"write failed ({failures} in a row: backing off {DeltaSBackoffSeconds} s)" : "write failed";
                    return null;
                }
                deltaSWrites.Remove(key);
                for (int read = 0; read < DeltaSMaxReads && silent < DeltaSSilentReads; read++)
                {
                    byte[] r;
                    try { r = Receive(dev, DeltaSPacketLength, DeltaSReadTimeout, token); }
                    catch (Exception e) when (IsIo(e)) { Note("    read: " + e.Message); outcome = "read failed: " + e.Message; return null; }
                    if (r.Length == 0) { silent++; continue; }
                    if (ParseDeltaSReply(r) is not { } reply)
                    {
                        Note("    event frame skipped: " + Hex(r, 16)); exchange.Add("read " + DeltaSFrame(r) + " (event frame)"); continue;
                    }
                    exchange.Add("read " + DeltaSFrame(r));
                    if (reply.HeadsetOff) { Note("    FF AA: headset off"); outcome = "FF AA headset off"; return null; }
                    Note("    battery reply: " + Hex(r, 16));
                    if (reply.Level is { } level) Note($"  -> {level}%");
                    else Note("    no level (FE: the headset hasn't reported yet; 0 or above 100: none)");
                    outcome = DeltaSOutcome(reply, DeltaSLevelByte(r));
                    return reply.Level;
                }
                Note("    no answer");
                outcome = "no answer";
                return null;
            }
            finally { Close(dev); }
        }
        catch (OperationCanceledException)
        {
            // The poll was cancelled (its time limit or the tray stopping it) while this exchange ran.
            outcome = $"poll cut short after {Milliseconds(pollStarted)} ms";
            throw;
        }
        catch (Exception e)
        {
            outcome = "stopped by " + e.GetType().Name + ": " + e.Message;
            throw;
        }
        finally
        {
            if (silent > 0) exchange.Add($"{silent} silent read{(silent == 1 ? "" : "s")}");
            exchange.Add("outcome " + (outcome ?? "none"));
            exchange.Add($"{Milliseconds(now)} ms (asus poll {Milliseconds(pollStarted)} ms)");
            deltaSHistory.Add(stamp + " " + string.Join("; ", exchange));
            // The exchange and the whole ASUS poll so far, against the tray's time limit for a poll.
            Note($"    exchange {Milliseconds(now)} ms; asus poll {Milliseconds(pollStarted)} ms so far");
        }
    }

    private const string DeltaSHistoryHeader = "    recent exchanges (newest last):";
    private string ClockText() =>
        DateTimeOffset.FromUnixTimeMilliseconds(checked((long)Math.Floor(clock.UnixSeconds * 1000))).ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
    private long Milliseconds(double since) => (long)Math.Round(Math.Max(0, monotonic() - since) * 1000);

    /// <summary>The raw level byte of a 12 07 answer (byte 5 of the data), or -1.</summary>
    private static int DeltaSLevelByte(ReadOnlySpan<byte> r)
    { int? m = Offset(r, (0x12, 7)); return m is { } at && at + 5 < r.Length ? r[at + 5] : -1; }
    /// <summary>The parse outcome a history entry shows for a 12 07 answer.</summary>
    public static string DeltaSOutcome(DeltaSReply reply, int raw) => reply switch
    {
        { HeadsetOff: true } => "FF AA headset off",
        { Level: { } level } => $"level {level}",
        _ => raw switch
        {
            0 => "0 = no level",
            0xfe => "FE = not reported yet",
            < 0 => "no level byte",
            _ => $"{raw:X2} = no level (above 100)"
        }
    };
    /// <summary>A whole report in hex with its trailing zero run shortened (the first 8 bytes always shown).</summary>
    public static string DeltaSFrame(byte[] r)
    {
        int keep = r.Length;
        while (keep > 8 && r[keep - 1] == 0) keep--;
        int zeros = r.Length - keep;
        if (zeros < 3) keep = r.Length;
        return Hex(r, keep) + (keep < r.Length ? $" ... ({r.Length - keep} zero bytes)" : "");
    }

    /// <summary>The last <see cref="DeltaSHistoryLength"/> exchanges with one receiver path, in a fixed array.</summary>
    private sealed class DeltaSHistory
    {
        private readonly string[] entries = new string[DeltaSHistoryLength];
        private int start, count;
        private string? path;
        public void Use(string key) { if (path != key) { Clear(); path = key; } }
        public void Clear() { Array.Clear(entries); start = 0; count = 0; path = null; }
        public void Add(string entry)
        {
            entries[(start + count) % entries.Length] = entry;
            if (count < entries.Length) count++;
            else start = (start + 1) % entries.Length;
        }
        public IEnumerable<string> Entries()
        {
            for (int i = 0; i < count; i++) yield return entries[(start + i) % entries.Length];
        }
    }
}
