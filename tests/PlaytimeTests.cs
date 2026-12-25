using System.Text.Json;
using Sc.Game.Telemetry.V1;
using Xunit;

namespace Relay.Tests;

public class PlaytimeTests
{
    private static TimeSpan Seconds(double value) => TimeSpan.FromSeconds(value);
    private static Signal Frame(GameState state, ulong? sequence = null) =>
        new(Link.Online, Game.Empty, state, sequence);

    [Fact]
    public void AddsCurrentSessionToThePreviousTotalAndResetsOnlyTheSessionAtNextEntry()
    {
        var clock = new PlaytimeTracker(Seconds(90));
        clock.Observe(Frame(GameState.FrontEnd), Seconds(0));
        clock.Observe(Frame(GameState.Loading), Seconds(20));
        var active = Frame(GameState.InGame);
        Assert.Equal(new Playtime(Seconds(0), Seconds(90)), clock.Observe(active, Seconds(45)));
        clock.Observe(active, Seconds(45.25));
        Assert.Equal(new Playtime(Seconds(2), Seconds(92)), clock.Observe(active, Seconds(47)));
        var ended = clock.Observe(Frame(GameState.FrontEnd), Seconds(48));
        Assert.Equal(new Playtime(Seconds(2), Seconds(92), Finished: true), ended);
        Assert.Equal(ended, clock.Observe(Frame(GameState.FrontEnd), Seconds(100)));
        Assert.Equal(new Playtime(Seconds(0), Seconds(92)), clock.Observe(active, Seconds(101)));
        Assert.Equal(new Playtime(Seconds(3), Seconds(95)), clock.Observe(active, Seconds(104)));
    }

    [Fact]
    public void UsesFrameStateWithoutRequiringDebugInfoOrAShard()
    {
        var frame = new TelemetryStreamResponse
        {
            Game = new() { State = GameState.InGame, MenuOpen = true },
            Header = new() { Sequence = 42 }
        };
        var signal = Signal.From(frame);
        Assert.Equal(Link.DebugOff, signal.Link);
        Assert.True(signal.InGame);
        Assert.Equal(42UL, signal.Sequence);
    }

    [Fact]
    public void ExcludesLoadScreensDisconnectedTimeAndStalledFrames()
    {
        var clock = new PlaytimeTracker(TimeSpan.Zero);
        var active = Frame(GameState.InGame);
        clock.Observe(active, Seconds(0));
        clock.Observe(active, Seconds(1));
        clock.Observe(Frame(GameState.Loading), Seconds(2));
        clock.Observe(active, Seconds(4));
        clock.Observe(new(Link.Waiting), Seconds(5));
        clock.Observe(active, Seconds(6));
        clock.Observe(active, Seconds(3600));
        Assert.Equal(new Playtime(Seconds(2), Seconds(2)), clock.Observe(active, Seconds(3601)));
    }

    [Fact]
    public void RecognizesClientRestartAfterDisconnectEvenIfTheMenuWasNotObserved()
    {
        var clock = new PlaytimeTracker(TimeSpan.Zero);
        clock.Observe(Frame(GameState.InGame, 900), Seconds(0));
        clock.Observe(Frame(GameState.InGame, 920), Seconds(1));
        clock.Observe(new(Link.Waiting), Seconds(2));
        var restarted = clock.Observe(Frame(GameState.InGame, 1), Seconds(5));
        Assert.Equal(new Playtime(Seconds(0), Seconds(1)), restarted);
    }

    [Fact]
    public void DemoAndBrowsingDoNotAffectTheRealTimer()
    {
        var history = new Timeline();
        var clock = new PlaytimeTracker(Seconds(42));
        new Demo().Seed(history, DateTimeOffset.UtcNow);
        var demo = history.Current;
        Assert.Equal(Seconds(600), demo.Playtime.Session);
        Assert.Equal(Seconds(42), clock.Observe(demo.Data, Seconds(0)).Total);
        history.Clear();
        var frame = Frame(GameState.InGame);
        history.Add(DateTimeOffset.UnixEpoch, frame, new(), clock.Observe(frame, Seconds(1)));
        history.TogglePlay();
        history.Add(DateTimeOffset.UnixEpoch.AddSeconds(1), frame, new(), clock.Observe(frame, Seconds(2)));
        Assert.Equal(Seconds(42), history.Current.Playtime.Total);
        history.GoLive();
        Assert.Equal(Seconds(43), history.Current.Playtime.Total);
    }

    [Fact]
    public void HoursDoNotWrapAtMidnight()
    {
        Assert.Equal("00:00:00", Playtime.Format(TimeSpan.Zero));
        Assert.Equal("128:04:09", Playtime.Format(new TimeSpan(128, 4, 9)));
    }

    [Fact]
    public void CheckpointsAndFinalSaveRoundTripWithoutDoubleCounting()
    {
        var folder = Directory.CreateTempSubdirectory("relay-times-");
        try
        {
            var path = Path.Combine(folder.FullName, "Relay", "playtime.json");
            var store = new PlaytimeStore(path);
            store.Save(Seconds(9));
            Assert.False(File.Exists(path));
            store.Save(Seconds(10));
            Assert.Equal(Seconds(10), new PlaytimeStore(path).SavedTotal);
            var total = TimeSpan.FromHours(128) + Seconds(.625);
            store.Save(total, flush: true);
            store.Save(total, flush: true);
            var nextRun = new PlaytimeTracker(new PlaytimeStore(path).SavedTotal);
            var active = Frame(GameState.InGame);
            nextRun.Observe(active, Seconds(0));
            var reading = nextRun.Observe(active, Seconds(.375));
            Assert.Equal(Seconds(.375), reading.Session);
            Assert.Equal(TimeSpan.FromHours(128) + Seconds(1), reading.Total);
            store.Save(reading.Total, flush: true);
            Assert.Equal(reading.Total, new PlaytimeStore(path).SavedTotal);
            Assert.Equal(2, folder.GetFiles("*", SearchOption.AllDirectories).Length);
            Assert.True(File.Exists(path + ".bak"));
            Assert.False(File.Exists(path + ".tmp"));
        }
        finally { folder.Delete(true); }
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("{\"Total\":\"-01:00:00\"}")]
    public void DamagedTimeFileIsRejectedAndPreserved(string json)
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, json);
            Assert.Throws<JsonException>(() => new PlaytimeStore(path));
            Assert.Equal(json, File.ReadAllText(path));
        }
        finally { File.Delete(path); }
    }
}
