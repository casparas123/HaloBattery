using System.Diagnostics;
using HaloBattery.Core.Transport;

namespace HaloBattery.Core.Providers.Vendors;

/// <summary>Test build for #760 only: listens on the Razer Barracuda X (2022) receiver's own
/// collections and records every input report it sends, with the time. It never writes, sends a
/// feature report or asks anything; it only reads what the receiver sends by itself. The reporter's
/// headset answered "cable 0" to the charging question while it charged, so this shows whether the
/// receiver reports the cable some other way when it's plugged in or out.</summary>
public sealed class BarracudaXListener
{
    public const int MaxEvents = 80, ReadMilliseconds = 500, RetryMilliseconds = 30_000;
    private const int ReportLength = 64;

    private readonly IHidTransport transport;
    private readonly Func<DateTime> now;
    private readonly Dictionary<string, CancellationTokenSource> watches = new(StringComparer.Ordinal);
    private readonly List<Event> events = [];
    private int dropped, querying;
    private string? devices;

    private sealed class Event(DateTime first, string label, string text, bool duringQuery)
    {
        public DateTime First { get; } = first;
        public DateTime Last { get; set; } = first;
        public string Label { get; } = label;
        public string Text { get; } = text;
        public bool DuringQuery { get; } = duringQuery;
        public int Count { get; set; } = 1;
    }

    public BarracudaXListener(IHidTransport transport, Func<DateTime>? now = null)
    {
        this.transport = transport ?? throw new ArgumentNullException(nameof(transport));
        this.now = now ?? (() => DateTime.Now);
    }

    /// <summary>Keeps one listening thread per collection in <paramref name="collections"/> and
    /// stops the ones no longer listed.</summary>
    public void Track(IEnumerable<(string Label, HidDeviceInfo Info)> collections)
    {
        var wanted = collections.GroupBy(c => Convert.ToHexString(c.Info.Path), StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        lock (watches)
        {
            foreach (var key in watches.Keys.Where(key => !wanted.ContainsKey(key)).ToArray())
            {
                watches[key].Cancel(); watches.Remove(key);
            }
            foreach (var (key, (label, info)) in wanted)
            {
                if (watches.ContainsKey(key)) continue;
                var stop = new CancellationTokenSource(); watches[key] = stop;
                var thread = new Thread(() => Listen(label, info.Path, stop.Token)) { IsBackground = true, Name = "Barracuda X listener " + label };
                thread.Start();
            }
        }
    }

    public int Listening { get { lock (watches) return watches.Count; } }

    /// <summary>Marks reports seen while Halo's own question round runs (its answers show up too).</summary>
    public IDisposable Querying() { Interlocked.Increment(ref querying); return new Done(this); }
    private sealed class Done(BarracudaXListener owner) : IDisposable
    {
        private int disposed;
        public void Dispose() { if (Interlocked.Exchange(ref disposed, 1) == 0) Interlocked.Decrement(ref owner.querying); }
    }

    /// <summary>Records the set of Razer USB devices whenever it changes (a cable plugged into the PC
    /// may add one).</summary>
    public void NoteDevices(IEnumerable<HidDeviceInfo> razer)
    {
        string set = string.Join(", ", razer.Select(info => $"{info.ProductId:x4}").Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
        if (set.Length == 0) set = "none";
        lock (events)
        {
            if (devices == set) return;
            bool first = devices is null; devices = set;
            Add("devices", (first ? "Razer USB devices: " : "Razer USB devices changed: ") + set);
        }
    }

    internal void Record(string label, ReadOnlySpan<byte> report) => Add(label, Convert.ToHexString(report[..Math.Min(report.Length, ReportLength)]));

    private void Add(string label, string text)
    {
        bool during = Volatile.Read(ref querying) > 0;
        DateTime at = now();
        lock (events)
        {
            // Repeats fold into that collection's previous line (the other collection's thread may
            // have added a line in between).
            var last = events.LastOrDefault(e => e.Label == label);
            if (last is not null && last.Text == text && last.DuringQuery == during)
            {
                last.Count++; last.Last = at; return;
            }
            events.Add(new(at, label, text, during));
            if (events.Count > MaxEvents) { events.RemoveAt(0); dropped++; }
        }
    }

    /// <summary>The recorded events, oldest first, for Diagnostics.</summary>
    public IReadOnlyList<string> Lines()
    {
        lock (events)
        {
            var lines = new List<string>();
            if (dropped > 0) lines.Add($"  ({dropped} older event(s) dropped)");
            foreach (var e in events)
            {
                string times = e.Count == 1 ? $"{e.First:HH:mm:ss}" : $"{e.First:HH:mm:ss} x{e.Count} until {e.Last:HH:mm:ss}";
                lines.Add($"  {times} {e.Label}: {e.Text}{(e.DuringQuery ? " (during Halo's question)" : "")}");
            }
            if (events.Count == 0) lines.Add("  nothing yet");
            return lines;
        }
    }

    private void Listen(string label, byte[] path, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            IHidDevice? device = null;
            try
            {
                device = transport.OpenPath(path);
                Add(label, "listening");
                while (!token.IsCancellationRequested)
                {
                    var started = Stopwatch.GetTimestamp();
                    var report = device.Read(ReportLength, ReadMilliseconds);
                    if (report.Length > 0) { Record(label, report); continue; }
                    // A read that returns at once must not spin.
                    if (Stopwatch.GetElapsedTime(started).TotalMilliseconds < ReadMilliseconds / 5) token.WaitHandle.WaitOne(ReadMilliseconds);
                }
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                Add(label, "stopped: " + error.Message);
                token.WaitHandle.WaitOne(RetryMilliseconds);
            }
            finally
            {
                try { device?.Dispose(); } catch (Exception error) when (error is not OutOfMemoryException) { Add(label, "close: " + error.Message); }
            }
        }
    }
}
