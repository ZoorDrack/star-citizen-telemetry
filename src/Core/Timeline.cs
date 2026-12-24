namespace Relay;

public sealed record Hardware(double? CpuLoad = null, double? CpuTemp = null,
    double? GpuLoad = null, double? GpuTemp = null);

public sealed record Sample(DateTimeOffset At, Signal Data, Hardware Sensors, double? Jitter, Playtime Playtime)
{
    public Game Game => Data.Game;
}

public enum Period { Minute, TenMinutes, Session }

/// <summary>One local sample per second. Browsing freezes the viewport, never the sampler.</summary>
public sealed class Timeline
{
    private readonly List<Sample> samples = [];
    private int? cursor;
    private int frozenEnd;

    public int Count => samples.Count;
    public Period Period { get; private set; }
    public bool Live => cursor == null;
    public bool Playing { get; private set; }
    public int End => Live ? Count - 1 : frozenEnd;
    public int Index => cursor ?? End;
    public Sample Current => samples[Index];
    public Sample this[int index] => samples[index];
    public int Start => StartAt(End, Period);
    public double Position => End == Start ? 1 : (double)(Index - Start) / (End - Start);

    public int StartAt(int end, Period period) => period switch
    {
        Period.Minute => Math.Max(0, end - 59),
        Period.TenMinutes => Math.Max(0, end - 599),
        _ => 0
    };

    public void Add(DateTimeOffset at, Signal signal, Hardware sensors, Playtime playtime = default)
    {
        // JIT = rolling mean of absolute differences between successive RTT samples.
        double sum = 0;
        int n = 0;
        Game current = signal.Game;
        for (int i = Count - 1; i >= 0 && n < 10; i--)
        {
            Game previous = samples[i].Game;
            if (previous.Ping == null || current.Ping == null || previous.Shard != current.Shard) break;
            sum += Math.Abs(previous.Ping.Value - current.Ping.Value);
            n++;
            current = previous;
        }
        samples.Add(new(at, signal, sensors, n == 0 ? null : sum / n, playtime));

        // Bound memory even if left running for days.
        if (Count > 86400)
        {
            samples.RemoveRange(0, 600);
            if (cursor < 600) GoLive();
            else if (!Live) { cursor -= 600; frozenEnd -= 600; }
        }
        if (Playing && ++cursor >= frozenEnd) GoLive();
    }

    // Capture immutable samples on the UI thread before opening the save dialog.
    // A paused graph ends at frozenEnd, but the complete history keeps growing.
    public Sample[] Snapshot(bool visibleOnly)
    {
        if (!visibleOnly) return samples.ToArray();
        int start = Start;
        var result = new Sample[End - start + 1];
        samples.CopyTo(start, result, 0, result.Length);
        return result;
    }

    public void SetPeriod(Period period)
    {
        Period = period;
        if (Index < Start) cursor = Start;
    }

    public void Seek(double fraction)
    {
        frozenEnd = End;
        cursor = Start + (int)Math.Round(Math.Clamp(fraction, 0, 1) * (End - Start));
        Playing = false;
    }

    public void TogglePlay()
    {
        if (Live) Seek(1);
        else if (Index == End) GoLive();
        else Playing = !Playing;
    }

    public void GoLive()
    {
        cursor = null;
        Playing = false;
    }

    public void Clear()
    {
        GoLive();
        samples.Clear();
    }
}
