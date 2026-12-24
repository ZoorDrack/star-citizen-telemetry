using System.Text.Json;
using System.Text.Json.Serialization;
using Sc.Game.Telemetry.V1;

namespace Relay;

public readonly record struct Playtime(TimeSpan Session, TimeSpan Total, bool Finished = false)
{
    public static string Format(TimeSpan value) =>
        $"{value.Ticks / TimeSpan.TicksPerHour:00}:{value.Minutes:00}:{value.Seconds:00}";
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

/// <summary>Only the cumulative duration is saved. No frame, location, user or connection data.</summary>
public sealed class PlaytimeStore
{
    private sealed record Saved([property: JsonRequired] TimeSpan Total);
    private readonly string path;
    private TimeSpan saved;

    public PlaytimeStore(string file)
    {
        path = file;
        try
        {
            var data = JsonSerializer.Deserialize<Saved>(File.ReadAllText(file));
            if (data == null || data.Total < TimeSpan.Zero || data.Total > TimeSpan.MaxValue / 2)
                throw new JsonException("Invalid playtime");
            saved = data.Total;
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    public TimeSpan SavedTotal => saved;

    public void Save(TimeSpan total, bool flush = false)
    {
        if (total <= saved || (!flush && total - saved < TimeSpan.FromSeconds(10))) return;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(new Saved(total)));
        File.Move(path + ".tmp", path, overwrite: true);
        saved = total;
    }
}
