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
        if (Environment.GetEnvironmentVariable("RELAY_SCREENSHOTS") is string output)
        {
            Directory.CreateDirectory(output);
            var file = (compact ? "compact" : "panel") + scale + ".png";
            using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            using var stream = File.Create(Path.Combine(output, file));
            png.SaveTo(stream);
        }
    }
}
