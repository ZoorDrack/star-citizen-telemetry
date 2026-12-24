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

        // Measure the actual orange trace, excluding the cursor and the translucent fill.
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
