using SkiaSharp;
using Xunit;

namespace Relay.Tests;

public class RenderTests
{
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    public void RendersDemoAndEmptyFrames(bool compact, int scale)
    {
        using var renderer = new PanelRenderer();
        using var bitmap = new SKBitmap(PanelLayout.Width * scale,
            (compact ? PanelLayout.CompactHeight : PanelLayout.Height) * scale);
        using var canvas = new SKCanvas(bitmap);
        canvas.Scale(scale);
        var timeline = new Timeline();
        var now = new DateTimeOffset(2026, 12, 24, 19, 46, 22, TimeSpan.Zero);
        foreach (var link in Enum.GetValues<Link>())
        {
            timeline.Add(now, new(link), new());
            renderer.Draw(canvas, timeline, compact, locked: true);
        }
        timeline.Clear();
        new Demo().Seed(timeline, now);
        renderer.Draw(canvas, timeline, compact);
        Assert.NotEqual(bitmap.GetPixel(10, 4 * scale), bitmap.GetPixel(10, 37 * scale));
        SaveScreenshot(bitmap, (compact ? "compact" : "panel") + scale + ".png");
    }

    [Theory]
    [InlineData(40d, 7d, false, false)]
    [InlineData(39.9, 7d, true, false)]
    [InlineData(89d, 5.1, false, true)]
    [InlineData(20d, 6.99, true, true)]
    [InlineData(0d, null, true, false)]
    [InlineData(null, null, false, false)]
    public void HeaderAlertsUseIndependentUnroundedMeasurements(double? fps, double? srv, bool clientLow, bool serverLow)
    {
        var history = new Timeline();
        history.Add(DateTimeOffset.UnixEpoch, new(Link.Online, new(Fps: fps, ServerFps: srv)), new());
        using var renderer = new PanelRenderer();
        using var bitmap = new SKBitmap(PanelLayout.Width, PanelLayout.Height);
        using var canvas = new SKCanvas(bitmap);
        renderer.Draw(canvas, history);
        if (clientLow && serverLow) SaveScreenshot(bitmap, "both-low.png");
        if (fps == 39.9) SaveScreenshot(bitmap, "boundary.png");
        // Check the down arrows and the two live markers independently.
        Assert.Equal(clientLow, IsAlert(bitmap, 27, 69));
        Assert.Equal(serverLow, IsAlert(bitmap, 255, 69));
        Assert.Equal(clientLow, HasAlert(bitmap, 213, 215));
        Assert.Equal(serverLow, HasAlert(bitmap, 441, 443));
    }

    [Fact]
    public void CompactViewShowsTheSelectedSampleAndKeepsPastDipsOnTheTrace()
    {
        var history = new Timeline();
        var now = new DateTimeOffset(2026, 12, 24, 19, 46, 22, TimeSpan.Zero);
        new Demo().Seed(history, now);
        var sample = history.Current;
        void Add(double fps, double srv)
        {
            var game = sample.Game with { Fps = fps, Frame = 1000 / fps, ServerFps = srv };
            history.Add(history.Current.At.AddSeconds(1), new(Link.Demo, game), sample.Sensors, sample.Playtime);
        }
        Add(35, 12);
        Add(34, 11);
        Add(36, 11);
        for (int i = 0; i < 10; i++) Add(86 + 3 * Math.Sin(i), 11 + Math.Cos(i));
        Add(89, 5.1);
        using var renderer = new PanelRenderer();
        using var bitmap = new SKBitmap(PanelLayout.Width, PanelLayout.CompactHeight);
        using var canvas = new SKCanvas(bitmap);
        renderer.Draw(canvas, history, compact: true);
        SaveScreenshot(bitmap, "alerts.png");
        Assert.False(IsAlert(bitmap, 27, 69));
        Assert.True(IsAlert(bitmap, 255, 69));
        Assert.True(HasAlert(bitmap, 127, 210));
        history.Seek(1);
        Add(60, 12);
        renderer.Draw(canvas, history, compact: true);
        Assert.True(IsAlert(bitmap, 255, 69));
        history.GoLive();
        renderer.Draw(canvas, history, compact: true);
        Assert.False(IsAlert(bitmap, 255, 69));
        Assert.True(HasAlert(bitmap, 355, 440));
        renderer.Draw(canvas, history, compact: true, fpsThreshold: 65, srvThreshold: 13);
        Assert.True(IsAlert(bitmap, 27, 69));
        Assert.True(IsAlert(bitmap, 255, 69));
    }

    private static bool IsAlert(SKBitmap bitmap, int x, int y)
    {
        var pixel = bitmap.GetPixel(x, y);
        return pixel.Red > 150 && pixel.Blue > pixel.Green;
    }

    private static bool HasAlert(SKBitmap bitmap, int left, int right)
    {
        for (int y = 44; y < 78; y++)
            for (int x = left; x <= right; x++)
                if (IsAlert(bitmap, x, y)) return true;
        return false;
    }

    [Theory]
    [InlineData(60, false)]
    [InlineData(60, true)]
    [InlineData(120, true)]
    public void BothFpsPlotsKeepFractionalNoiseFlatAndRealDropsVisible(int baseline, bool drop)
    {
        var history = new Timeline();
        for (int i = 0; i < 60; i++)
        {
            double fps = drop && i == 30 ? baseline / 2.0 : baseline + .2 * Math.Sin(i * .75);
            history.Add(DateTimeOffset.UnixEpoch.AddSeconds(i),
                new(Link.Demo, new(Fps: fps, Frame: 1000 / fps)), new());
        }

        using var renderer = new PanelRenderer();
        using var bitmap = new SKBitmap(PanelLayout.Width, PanelLayout.Height);
        using var canvas = new SKCanvas(bitmap);
        renderer.Draw(canvas, history);
        SaveScreenshot(bitmap, $"fps-{baseline}-{(drop ? "drop" : "stable")}.png");

        // Measure the trace, excluding the cursor and the translucent fill.
        int TraceHeight(int left, int top, int width, int height)
        {
            int first = height, last = -1;
            for (int y = 0; y < height; y++)
                for (int x = 2; x < width - 5; x++)
                    if (bitmap.GetPixel(left + x, top + y).Red > 100)
                    {
                        first = Math.Min(first, y);
                        last = Math.Max(last, y);
                    }
            Assert.True(last >= first, "Missing FPS trace");
            return last - first;
        }

        int full = TraceHeight(PanelLayout.ChartLeft, PanelLayout.ChartTop,
            PanelLayout.ChartRight - PanelLayout.ChartLeft, 46);
        int mini = TraceHeight(127, 44, 87, 34);
        Assert.InRange(full, drop ? 15 : 0, drop ? 19 : 2);
        Assert.InRange(mini, drop ? 9 : 0, drop ? 13 : 2);
    }

    private static void SaveScreenshot(SKBitmap bitmap, string file)
    {
        if (Environment.GetEnvironmentVariable("RELAY_SCREENSHOTS") is string output)
        {
            Directory.CreateDirectory(output);
            using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            using var stream = File.Create(Path.Combine(output, file));
            png.SaveTo(stream);
        }
    }
}
