using System.Globalization;
using System.Text;
using Microsoft.VisualBasic.FileIO;

namespace Relay;

public enum CsvFormat { Standard, DecimalComma }

public static class TelemetryCsv
{
    // Exports contain running totals, not deltas. Only read an explicitly selected
    // Relay export, and never import the simulated timer from a demo.
    public static TimeSpan? ReadPlaytime(string path)
    {
        using var csv = new TextFieldParser(path, Encoding.UTF8);
        if (csv.ReadLine() is not string header) return null;
        bool excel = header.Contains(';');
        string delimiter = excel ? ";" : ",";
        csv.SetDelimiters(delimiter);
        var columns = header.Split(delimiter);
        int connection = Array.IndexOf(columns, "connection");
        int total = Array.IndexOf(columns, "total_playtime_s");
        if (connection < 0 || total < 0) return null;
        var numbers = excel ? new NumberFormatInfo { NumberDecimalSeparator = "," } : NumberFormatInfo.InvariantInfo;
        long best = 0;
        while (!csv.EndOfData)
        {
            string[]? fields;
            try { fields = csv.ReadFields(); }
            catch (MalformedLineException) { continue; }
            if (fields == null || fields.Length != columns.Length ||
                !Enum.TryParse<Link>(fields[connection], out var link) || !Enum.IsDefined(link) || link == Link.Demo)
                continue;
            if (decimal.TryParse(fields[total], NumberStyles.AllowDecimalPoint, numbers, out var seconds)
                && seconds > 0 && seconds <= (long.MaxValue / 2) / (decimal)TimeSpan.TicksPerSecond)
                best = Math.Max(best, (long)(seconds * TimeSpan.TicksPerSecond));
        }
        return best > 0 ? TimeSpan.FromTicks(best) : null;
    }

    // Keep headers, units and values together. Only export data already in a sample.
    private static readonly (string Name, Func<Sample, object?> Read)[] Columns =
    [
        ("sample_time", s => s.At),
        ("unix_ms", s => s.At.ToUnixTimeMilliseconds()),
        ("connection", s => s.Data.Link),
        ("game_state", s => s.Data.State),
        ("frame_sequence", s => s.Data.Sequence),
        ("shard", s => s.Game.Shard),
        ("location", s => s.Game.Location),
        ("session_s", s => s.Playtime.Session.Ticks / (decimal)TimeSpan.TicksPerSecond),
        ("total_playtime_s", s => s.Playtime.Total.Ticks / (decimal)TimeSpan.TicksPerSecond),
        ("session_finished", s => s.Playtime.Finished ? 1 : 0),
        ("fps", s => s.Game.Fps),
        ("frame_ms", s => s.Game.Frame),
        ("main_thread_ms", s => s.Game.Main),
        ("render_thread_ms", s => s.Game.Render),
        ("gpu_ms", s => s.Game.Gpu),
        ("vram_used_gib", s => s.Game.UsedGiB),
        ("vram_budget_gib", s => s.Game.BudgetGiB),
        ("server_fps", s => s.Game.ServerFps),
        ("server_min_frame_ms", s => s.Game.ServerMin),
        ("server_max_frame_ms", s => s.Game.ServerMax),
        ("server_hitches", s => s.Game.Hitches),
        ("ping_ms", s => s.Game.Ping),
        ("jitter_ms", s => s.Jitter),
        ("packet_loss_pct", s => s.Game.Loss),
        ("rx_mbps", s => s.Game.InMbps),
        ("tx_mbps", s => s.Game.OutMbps),
        ("cpu_load_pct", s => s.Sensors.CpuLoad),
        ("cpu_temp_c", s => s.Sensors.CpuTemp),
        ("gpu_load_pct", s => s.Sensors.GpuLoad),
        ("gpu_temp_c", s => s.Sensors.GpuTemp),
        ("likely_limit", s => s.Game.Limit)
    ];

    public static void Save(string path, IReadOnlyList<Sample> snapshot, CsvFormat format)
    {
        var destination = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(destination)!;
        var pending = Path.Combine(directory, $".relay-{Guid.NewGuid():N}.tmp");
        // Finish writing beside the destination before replacing a user-selected file.
        try
        {
            using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(true), 65536) { NewLine = "\r\n" })
                Write(writer, snapshot, format);

            File.Move(pending, destination, overwrite: true);
        }
        finally
        {
            File.Delete(pending);
        }
    }

    private static void Write(TextWriter writer, IReadOnlyList<Sample> snapshot, CsvFormat format)
    {
        bool decimalComma = format == CsvFormat.DecimalComma;
        char delimiter = decimalComma ? ';' : ',';
        var numbers = decimalComma ? new NumberFormatInfo { NumberDecimalSeparator = "," } : NumberFormatInfo.InvariantInfo;
        var cells = Columns.Select(column => column.Name).ToArray();
        writer.WriteLine(string.Join(delimiter, cells));

        foreach (var sample in snapshot)
        {
            for (int i = 0; i < Columns.Length; i++)
            {
                cells[i] = Columns[i].Read(sample) switch
                {
                    null => "",
                    DateTimeOffset at => at.ToString("O", CultureInfo.InvariantCulture),
                    string text => EscapeText(text),
                    double number => number.ToString("R", numbers),
                    IFormattable number => number.ToString(null, numbers),
                    var value => value.ToString()!
                };
            }
            writer.WriteLine(string.Join(delimiter, cells));
        }
    }

    private static string EscapeText(string text)
    {
        // Quoting alone does not prevent a spreadsheet from evaluating a formula.
        var trimmed = text.AsSpan().TrimStart();
        if (trimmed is ['=' or '+' or '-' or '@', ..] || text is ['\t' or '\r' or '\n', ..])
            text = "'" + text;
        return "\"" + text.Replace("\"", "\"\"") + "\"";
    }
}
