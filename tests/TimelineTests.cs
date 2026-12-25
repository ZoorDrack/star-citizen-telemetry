using Xunit;

namespace Relay.Tests;

public class TimelineTests
{
    private readonly Timeline history = new();
    private void Add(int ping, string shard = "EU") =>
        history.Add(DateTimeOffset.UnixEpoch.AddSeconds(history.Count),
            new(Link.Online, new(Ping: ping, Shard: shard)), new(CpuLoad: history.Count));

    [Fact]
    public void JitterIsCalculatedOnlyAcrossAdjacentReadingsWithinAShard()
    {
        Add(40);
        Assert.Null(history.Current.Jitter);
        Add(42);
        Add(39);
        Assert.Equal(2.5, history.Current.Jitter);
        for (int i = 0; i < 10; i++) Add(39);
        Assert.Equal(0d, history.Current.Jitter);
        Add(75, "US");
        Assert.Null(history.Current.Jitter);
        history.Add(DateTimeOffset.Now, new(Link.Waiting), new());
        Add(60, "US");
        Assert.Null(history.Current.Jitter);
    }

    [Fact]
    public void ScrubbingFreezesAllValuesWithoutStoppingCollection()
    {
        for (int i = 0; i < 700; i++) Add(i);
        Assert.Equal(640, history.Start);
        history.SetPeriod(Period.TenMinutes);
        Assert.Equal(100, history.Start);
        history.SetPeriod(Period.Session);
        Assert.Equal(0, history.Start);
        history.Seek(0);
        Add(700);
        Assert.Equal(0, history.Index);
        Assert.Equal(699, history.End);
        Assert.Equal(0, history.Current.Sensors.CpuLoad);
        history.TogglePlay();
        Add(701);
        Assert.Equal(1, history.Index);
        history.TogglePlay();
        Add(702);
        Assert.Equal(1, history.Current.Game.Ping);
        history.GoLive();
        Assert.Equal(702, history.Current.Game.Ping);
    }

    [Fact]
    public void PauseAndResumeAtLiveEdge()
    {
        Add(1);
        history.TogglePlay();
        Add(2);
        Assert.False(history.Live);
        Assert.Equal(1, history.Current.Game.Ping);
        history.TogglePlay();
        Assert.True(history.Live);
        Assert.Equal(2, history.Current.Game.Ping);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void HeaderDragsThroughStatusUpToTheViewAndMenuButtons(bool compact)
    {
        for (int x = 0; x < 388; x++)
            Assert.Equal(ControlId.None, PanelLayout.Hit(x, 15, compact));
        Assert.Equal(ControlId.Compact, PanelLayout.Hit(405, 15, compact));
        Assert.Equal(ControlId.Menu, PanelLayout.Hit(437, 15, compact));
    }

    [Fact]
    public void HitTestingRespectsCompactModeAndEndpoints()
    {
        Assert.Equal(ControlId.None, PanelLayout.Hit(110, PanelLayout.ChartTop + 25, true));
        Assert.Equal(ControlId.Seek, PanelLayout.Hit(110, PanelLayout.ChartTop + 25, false));
        Assert.Equal(ControlId.Live, PanelLayout.Hit(414, PanelLayout.BarY, false));
        Assert.Equal(ControlId.Session, PanelLayout.Hit(414, PanelLayout.CompactHeight + 20, false));
        Assert.Equal(ControlId.None, PanelLayout.Hit(414, PanelLayout.CompactHeight - 15, false));
        Assert.Equal(0, PanelLayout.Fraction(-1));
        Assert.Equal(1, PanelLayout.Fraction(400));
    }
}
