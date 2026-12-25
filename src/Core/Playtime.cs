using System.Globalization;
using Sc.Game.Telemetry.V1;

namespace Relay;

public readonly record struct Playtime(TimeSpan Session, TimeSpan Total, bool Finished = false)
{
    public static string Format(TimeSpan value) =>
        $"{value.Ticks / TimeSpan.TicksPerHour:00}:{value.Minutes:00}:{value.Seconds:00}";

    // The overlay shows cumulative hours (possibly > 23), not TimeSpan's day.hour format.
    public static bool TryParse(string text, out TimeSpan total)
    {
        total = default;
        var fields = text.Trim().Split(':');
        static bool Number(string field, out int value) =>
            int.TryParse(field, NumberStyles.None, CultureInfo.InvariantCulture, out value);
        if (fields.Length != 3 || !Number(fields[0], out int h) || h > 999999 ||
            fields[1].Length != 2 || !Number(fields[1], out int m) || m > 59 ||
            fields[2].Length != 2 || !Number(fields[2], out int s) || s > 59) return false;
        total = new TimeSpan(h, m, s);
        return true;
    }
}

/// <summary>Accumulate confirmed in-game intervals on the stream thread, independently of UI sampling.</summary>
public sealed class PlaytimeTracker(TimeSpan previousTotal)
{
    private TimeSpan? lastInGame;
    private ulong? lastSequence;
    private Playtime time = new(TimeSpan.Zero, previousTotal);

    public Playtime Observe(Signal signal, TimeSpan elapsed)
    {
        // The SDK sequence never resets during a game process. A lower value
        // after reconnect indicates a new game client, even if we missed the menu.
        if (signal.State == GameState.FrontEnd || signal.Sequence < lastSequence)
        {
            lastInGame = null;
            time = time with { Finished = time.Session > TimeSpan.Zero };
        }
        lastSequence = signal.Sequence ?? lastSequence;

        if (!signal.InGame)
        {
            lastInGame = null;
            return time;
        }

        if (time.Finished) time = new(TimeSpan.Zero, time.Total);
        if (lastInGame is { } previous)
        {
            var delta = elapsed - previous;
            if (delta > TimeSpan.Zero && delta < Telemetry.FrameTimeout)
                time = new(time.Session + delta, time.Total + delta);
        }
        lastInGame = elapsed;
        return time;
    }
}
