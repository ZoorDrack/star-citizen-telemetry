using System.Globalization;
using System.Text;
using Microsoft.VisualBasic.FileIO;
using Sc.Game.Telemetry.V1;
using Xunit;

namespace Relay.Tests;

public sealed class TelemetryCsvTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("relay-csv-");
    private string FilePath => Path.Combine(directory.FullName, "Сеанс.csv");
    private static readonly DateTimeOffset Start = new(2026, 12, 24, 19, 46, 22, 375, TimeSpan.FromHours(3));

    public void Dispose() => directory.Delete(recursive: true);

    private Dictionary<string, string>[] ReadRows(string delimiter)
    {
        using var parser = new TextFieldParser(FilePath, Encoding.UTF8) { TrimWhiteSpace = false };
        parser.SetDelimiters(delimiter);
        var header = parser.ReadFields()!;
        Assert.Equal(31, header.Length);
        var result = new List<Dictionary<string, string>>();
        while (!parser.EndOfData)
        {
            var row = parser.ReadFields()!;
            Assert.Equal(header.Length, row.Length);
            result.Add(header.Zip(row).ToDictionary(x => x.First, x => x.Second));
        }
        return result.ToArray();
    }

    [Theory]
    [InlineData(CsvFormat.Standard, ",", "ru-RU", "59.987654321")]
    [InlineData(CsvFormat.DecimalComma, ";", "en-US", "59,987654321")]
    public void PreservesValuesAndEscapesNamesRegardlessOfCulture(
        CsvFormat format, string delimiter, string culture, string fps)
    {
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
        const string location = "Станция \"А\", сектор; 2\r\nПалуба B";
        var game = new Game(59.987654321, 16.7, 12, 10, 16, 9.75, 12, 15.5, 36, 87, 0,
            42, 0, 3.125, .25, "EU-042", location);
        var sample = new Sample(Start, new(Link.Online, game, GameState.InGame, 123456),
            new(60, 65, 98.5, 72), 2.125, new(TimeSpan.FromSeconds(12.5), TimeSpan.FromHours(128)));
        TelemetryCsv.Save(FilePath, [sample], format);

        var bytes = File.ReadAllBytes(FilePath);
        Assert.True(bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble));
        Assert.EndsWith("\r\n", Encoding.UTF8.GetString(bytes));
        var row = Assert.Single(ReadRows(delimiter));
        string Decimal(string value) => format == CsvFormat.Standard ? value : value.Replace('.', ',');
        Assert.Equal("2026-12-24T19:46:22.3750000+03:00", row["sample_time"]);
        Assert.Equal(Start.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture), row["unix_ms"]);
        Assert.Equal("Online", row["connection"]);
        Assert.Equal("InGame", row["game_state"]);
        Assert.Equal("123456", row["frame_sequence"]);
        Assert.Equal("EU-042", row["shard"]);
        Assert.Equal(location, row["location"]);
        Assert.Equal(Decimal("12.5"), row["session_s"]);
        Assert.Equal("460800", row["total_playtime_s"]);
        Assert.Equal("0", row["session_finished"]);
        Assert.Equal(fps, row["fps"]);
        Assert.Equal(Decimal("16.7"), row["frame_ms"]);
        Assert.Equal("12", row["main_thread_ms"]);
        Assert.Equal("10", row["render_thread_ms"]);
        Assert.Equal("16", row["gpu_ms"]);
        Assert.Equal(Decimal("9.75"), row["vram_used_gib"]);
        Assert.Equal("12", row["vram_budget_gib"]);
        Assert.Equal(Decimal("15.5"), row["server_fps"]);
        Assert.Equal("36", row["server_min_frame_ms"]);
        Assert.Equal("87", row["server_max_frame_ms"]);
        Assert.Equal("0", row["server_hitches"]);
        Assert.Equal("42", row["ping_ms"]);
        Assert.Equal(Decimal("2.125"), row["jitter_ms"]);
        Assert.Equal("0", row["packet_loss_pct"]);
        Assert.Equal(Decimal("3.125"), row["rx_mbps"]);
        Assert.Equal(Decimal("0.25"), row["tx_mbps"]);
        Assert.Equal("60", row["cpu_load_pct"]);
        Assert.Equal("65", row["cpu_temp_c"]);
        Assert.Equal(Decimal("98.5"), row["gpu_load_pct"]);
        Assert.Equal("72", row["gpu_temp_c"]);
        Assert.Equal("GPU", row["likely_limit"]);
    }

    [Fact]
    public void KeepsDisconnectedRowsAndDistinguishesMissingDataFromZero()
    {
        var history = new Timeline();
        history.Add(Start, new(Link.Waiting), new(CpuLoad: 0));
        history.Add(Start.AddSeconds(1), new(Link.Online, new(Ping: 0, Loss: 0)), new());
        TelemetryCsv.Save(FilePath, history.Snapshot(false), CsvFormat.Standard);

        var rows = ReadRows(",");
        Assert.Equal(2, rows.Length);
        Assert.Equal("Waiting", rows[0]["connection"]);
        Assert.Equal("0", rows[0]["cpu_load_pct"]);
        Assert.Empty(rows[0]["cpu_temp_c"]);
        Assert.Empty(rows[0]["ping_ms"]);
        Assert.Empty(rows[0]["frame_sequence"]);
        Assert.Equal("0", rows[1]["ping_ms"]);
        Assert.Equal("0", rows[1]["packet_loss_pct"]);
        Assert.Empty(rows[1]["jitter_ms"]);
    }

    [Theory]
    [InlineData(CsvFormat.Standard)]
    [InlineData(CsvFormat.DecimalComma)]
    public void RecoversTheLargestRealTotalFromBothCsvFormats(CsvFormat format)
    {
        var total = TimeSpan.FromHours(128) + TimeSpan.FromTicks(1234567);
        Sample Row(Link link, TimeSpan time) => new(Start,
            new(link, new(Location: "Палуба \"A\", вход; лифт\r\nЭтаж 1")), new(), null, new(TimeSpan.Zero, time));
        TelemetryCsv.Save(FilePath, [
            Row(Link.Online, total),
            Row(Link.Demo, TimeSpan.FromHours(300)),
            Row(Link.DebugOff, total - TimeSpan.FromSeconds(1))
        ], format);
        Assert.Equal(total, TelemetryCsv.ReadPlaytime(FilePath));
    }

    [Fact]
    public void IgnoresDemoAndInvalidTotalsDuringRecovery()
    {
        File.WriteAllText(FilePath, "connection,total_playtime_s\nDemo,123456\nOnline,-30\nOnline,999999999999999999999\nOnline,");
        Assert.Null(TelemetryCsv.ReadPlaytime(FilePath));
        File.WriteAllText(FilePath, "session_s,connection\n35,Online");
        Assert.Null(TelemetryCsv.ReadPlaytime(FilePath));
    }

    [Theory]
    [InlineData("=1+1")]
    [InlineData("  +42")]
    [InlineData("-1")]
    [InlineData("@test")]
    [InlineData("\t=1")]
    public void PreventsSpreadsheetFormulasInGameText(string text)
    {
        var sample = new Sample(Start, new(Link.Online, new(Shard: text, Location: text)), new(), null, default);
        TelemetryCsv.Save(FilePath, [sample], CsvFormat.Standard);
        var row = Assert.Single(ReadRows(","));
        Assert.Equal("'" + text, row["shard"]);
        Assert.Equal("'" + text, row["location"]);
    }

    [Theory]
    [InlineData(Period.Minute, 60)]
    [InlineData(Period.TenMinutes, 600)]
    [InlineData(Period.Session, 700)]
    public void ExportsFrozenWindowOrFullHistoryWithoutChangingPlayhead(Period period, int count)
    {
        var history = new Timeline();
        Assert.Empty(history.Snapshot(true));
        var demo = new Demo();
        for (int i = 0; i < 700; i++) demo.Tick(history, Start.AddSeconds(i));
        history.SetPeriod(period);
        history.Seek(.25);
        int index = history.Index;
        demo.Tick(history, Start.AddSeconds(700));
        var window = history.Snapshot(true);
        var all = history.Snapshot(false);
        Assert.Equal(index, history.Index);
        Assert.False(history.Live);
        history.Clear();

        Assert.Equal(count, window.Length);
        Assert.Equal(Start.AddSeconds(700 - count), window[0].At);
        Assert.Equal(Start.AddSeconds(699), window[^1].At);
        Assert.Equal(701, all.Length);
        Assert.Equal(Start.AddSeconds(700), all[^1].At);
        TelemetryCsv.Save(FilePath, all, CsvFormat.Standard);
        Assert.Equal(701, ReadRows(",").Length);
        TelemetryCsv.Save(FilePath, window, CsvFormat.Standard);
        var rows = ReadRows(",");
        Assert.Equal(count, rows.Length);
        Assert.All(rows, row => Assert.Equal("Demo", row["connection"]));
        Assert.Equal(window[0].At.ToString("O"), rows[0]["sample_time"]);
        Assert.Equal(window[^1].At.ToString("O"), rows[^1]["sample_time"]);
        Assert.Single(directory.GetFiles());
    }

    [Fact]
    public void FailedReplacementDoesNotLeaveAPartialFile()
    {
        Directory.CreateDirectory(FilePath);
        TelemetryCsv.Save(Path.Combine(FilePath, "previous.csv"), [], CsvFormat.Standard);
        var error = Record.Exception(() => TelemetryCsv.Save(FilePath, [], CsvFormat.Standard));
        Assert.True(error is IOException or UnauthorizedAccessException);
        Assert.Empty(directory.GetFiles());
        Assert.True(File.Exists(Path.Combine(FilePath, "previous.csv")));
    }
}
