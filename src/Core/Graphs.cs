using SkiaSharp;
using static Relay.PanelLayout;

namespace Relay;

public sealed partial class PanelRenderer
{
    private void Graph(Timeline h, int row, string label, Func<Sample, double?> get, int digits)
    {
        int y = ChartTop + row * Row;
        Rect(14, y, 428, 46, Surface, 4);
        Text(label, 23, y + 17, 12, Soft, true);
        Text(N(get(h.Current), digits), 23, y + 38, 20, Cream, true, width: 68);
        var color = row == 2 ? new SKColor(255, 131, 105) : Orange;
        var (mean, low, high) = Plot(h, h.Start, h.End, get, ChartLeft, y, ChartRight - ChartLeft, 46, color, false);
        Text("ср", 367, y + 18, 12, Soft);
        Text(N(mean, digits), 434, y + 18, 14, White, true, SKTextAlign.Right, 44);
        Text(row == 2 ? "макс" : "мин", 367, y + 36, 12, Soft);
        Text(N(row == 2 ? high : low, digits), 434, y + 36, 14, White, true, SKTextAlign.Right, 39);

        float x = ChartLeft + (float)h.Position * (ChartRight - ChartLeft);
        Line(x, y, x, y + 46, Orange.WithAlpha(180));
        if (get(h.Current) is double value && high.HasValue)
        {
            float cy = Coordinate(value, low!.Value, high.Value, y, 46);
            Dot(x, cy, 3.8f, Background);
            Dot(x, cy, 2.7f, Cream);
        }
    }

    private static float Coordinate(double v, double low, double high, int top, int height) =>
        high == low ? top + height / 2f : top + 6 + (float)((high - v) / (high - low)) * (height - 12);

    private (double? Mean, double? Low, double? High) Plot(Timeline h, int start, int end,
        Func<Sample, double?> get, int x, int y, int w, int height, SKColor color, bool mini)
    {
        int divisions = mini ? 4 : 5;
        for (int i = 0; i <= divisions; i++)
            Rect(x + (int)(w * i / (float)divisions), y, 1, height, Border.WithAlpha(170));
        Rect(x, y + height / 2, w, 1, Border.WithAlpha(135));
        double low = double.MaxValue, high = double.MinValue, sum = 0;
        int count = 0;
        for (int i = start; i <= end; i++)
        {
            if (get(h[i]) is not double value) continue;
            low = Math.Min(low, value);
            high = Math.Max(high, value);
            sum += value;
            count++;
        }
        if (count == 0) return (null, null, null);

        // Keep narrow spikes when displaying a long session. Separate missing samples
        // instead of interpolating across a connection loss.
        using var line = new SKPath();
        using var area = new SKPath();
        bool tracing = false;
        float firstX = 0, lastX = 0;
        void CloseArea()
        {
            if (!tracing) return;
            area.LineTo(lastX, y + height);
            area.LineTo(firstX, y + height);
            area.Close();
            tracing = false;
        }
        void Add(float px, double value)
        {
            float py = Coordinate(value, low, high, y, height);
            if (!tracing)
            {
                firstX = px;
                line.MoveTo(px, py);
                area.MoveTo(px, py);
                tracing = true;
            }
            line.LineTo(px, py);
            area.LineTo(px, py);
            lastX = px;
        }

        int bucket = Math.Max(1, (end - start + 1) / w);
        for (int i = start; i <= end; i += bucket)
        {
            double min = double.MaxValue, max = double.MinValue;
            for (int j = i; j < Math.Min(i + bucket, end + 1); j++)
            {
                if (get(h[j]) is not double value) continue;
                min = Math.Min(min, value);
                max = Math.Max(max, value);
            }
            if (min > max) { CloseArea(); continue; }
            float px = end == start ? x + w : x + (i - start) * (float)w / (end - start);
            Add(px, min);
            if (min != max) Add(px, max);
        }
        CloseArea();

        using var gradient = SKShader.CreateLinearGradient(new(x, y), new(x, y + height),
            [color.WithAlpha(52), color.WithAlpha(0)], SKShaderTileMode.Clamp);
        paint.Shader = gradient;
        canvas.DrawPath(area, paint);
        paint.Shader = null;
        paint.Color = color;
        paint.Style = SKPaintStyle.Stroke;
        paint.StrokeWidth = mini ? 1.15f : 1.35f;
        canvas.DrawPath(line, paint);
        paint.Style = SKPaintStyle.Fill;
        if (mini && get(h[end]) is double current)
            Dot(x + w, Coordinate(current, low, high, y, height), 2, Cream);
        return (sum / count, low, high);
    }
}
