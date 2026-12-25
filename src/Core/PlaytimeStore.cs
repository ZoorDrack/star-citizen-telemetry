using System.Text.Json;
using System.Text.Json.Serialization;

namespace Relay;

/// <summary>Only the cumulative duration is saved. No frame, location, user or connection data.</summary>
public sealed class PlaytimeStore
{
    private sealed record Saved([property: JsonRequired] TimeSpan Total);

    private readonly string path;
    private string Backup => path + ".bak";
    private string Pending => path + ".tmp";
    public TimeSpan SavedTotal { get; private set; }
    public bool Recovered { get; }

    public PlaytimeStore(string file) : this(file, null) { }

    // Only an explicit user choice can replace a damaged counter without a valid local copy.
    public static PlaytimeStore Restore(string file, TimeSpan total)
    {
        if (!IsValid(total)) throw new ArgumentOutOfRangeException(nameof(total));
        return new(file, total);
    }

    private PlaytimeStore(string file, TimeSpan? manual)
    {
        path = Path.GetFullPath(file);
        var damaged = new List<string>();
        var main = Read(path, damaged);
        var backup = Read(Backup, damaged);
        var pending = Read(Pending, damaged);
        // All three values are cumulative. A complete pending write may be newer than both files.
        TimeSpan? best = new[] { main, backup, pending }.Max();
        if (best.HasValue && manual.HasValue)
            throw new IOException("Уже есть читаемая копия счётчика. Перезапустите Relay для её загрузки.");
        if (best == null && manual == null)
        {
            if (damaged.Count != 0) throw new JsonException("Повреждены данные игрового времени.");
            return;
        }

        SavedTotal = best ?? manual.GetValueOrDefault();
        Recovered = best != null && main != best;

        // Leave the original bytes available for inspection, even after a manual reset.
        foreach (var name in damaged)
            File.Move(name, name + ".corrupt-" + Guid.NewGuid().ToString("N"));

        if (main != SavedTotal)
        {
            // Never truncate the only good .tmp while trying to recover from it.
            if (pending == SavedTotal) File.Move(Pending, path, overwrite: true);
            else Write(path, SavedTotal);
        }
        // Seed the backup for legacy counters and repairs, before the next checkpoint.
        if (backup == null) Write(Backup, SavedTotal);
    }

    private static bool IsValid(TimeSpan total) => total >= TimeSpan.Zero && total <= TimeSpan.MaxValue / 2;

    private static TimeSpan? Read(string file, List<string> damaged)
    {
        try
        {
            var data = JsonSerializer.Deserialize<Saved>(File.ReadAllText(file));
            if (data != null && IsValid(data.Total)) return data.Total;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (JsonException) { }
        damaged.Add(file);
        return null;
    }

    public void Save(TimeSpan total, bool flush = false)
    {
        if (total <= SavedTotal || (!flush && total - SavedTotal < TimeSpan.FromSeconds(10))) return;
        if (!IsValid(total)) throw new ArgumentOutOfRangeException(nameof(total));
        if (!File.Exists(path))
        {
            Write(path, total);
            Write(Backup, total);
        }
        else Write(path, total, rotate: true);
        SavedTotal = total;
    }

    private void Write(string destination, TimeSpan total, bool rotate = false)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // A normal Dispose only drains .NET buffers. Flush the staged data to disk
        // before publishing its name. On failure a complete .tmp is recoverable.
        using (var stream = new FileStream(Pending, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, new Saved(total));
            stream.Flush(flushToDisk: true);
        }
        if (rotate) File.Replace(Pending, destination, Backup);
        else File.Move(Pending, destination, overwrite: true);
    }
}
