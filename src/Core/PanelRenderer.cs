using SkiaSharp;
using static Relay.PanelLayout;

namespace Relay;

/// <summary>Renders the same HUD into a Windows bitmap or an offscreen test surface.</summary>
public sealed partial class PanelRenderer : IDisposable
{
    public const int DefaultFpsThreshold = 40, DefaultSrvThreshold = 7;

    private static readonly SKColor Background = new(8, 16, 25), Surface = new(17, 29, 42),
        Border = new(43, 58, 73), White = new(241, 245, 248), Cream = new(255, 239, 209),
        Soft = new(169, 188, 206), Muted = new(126, 150, 171), Orange = new(255, 155, 83),
        Hot = new(255, 113, 90), Mint = new(98, 221, 202), Alert = new(255, 90, 106);
    private readonly SKPaint paint = new() { IsAntialias = true };
    private readonly SKFont regular = Font("Regular"), bold = Font("Bold");
    private SKCanvas canvas = null!;
    private ControlId hover;

    private static SKFont Font(string weight)
    {
        using var stream = typeof(PanelRenderer).Assembly.GetManifestResourceStream($"Play-{weight}.ttf");
        using var face = SKTypeface.FromStream(stream!);
        return new SKFont(face) { Subpixel = true, Edging = SKFontEdging.Antialias };
    }

    private static string N(double? value, int decimals = 0, string suffix = "") =>
        value is { } v ? v.ToString("F" + decimals, System.Globalization.CultureInfo.InvariantCulture) + suffix : "—";

    private void Text(string s, float x, float y, float size, SKColor color,
        bool heavy = false, SKTextAlign align = SKTextAlign.Left, float width = 0)
    {
        var font = heavy ? bold : regular;
        font.Size = size;
        if (width > 0 && font.MeasureText(s) > width)
        {
            font.Size = Math.Max(size * .75f, size * width / font.MeasureText(s));
            if (font.MeasureText(s) > width)
            {
                int len = Math.Min(s.Length, 120);
                while (len > 0 && font.MeasureText(s[..len] + "…") > width) len--;
                s = s[..len] + "…";
            }
        }
        paint.Color = color;
        canvas.DrawText(s, x, y, align, font, paint);
    }

    private void Rect(float x, float y, float w, float h, SKColor color, float r = 0)
    {
        paint.Color = color;
        if (r > 0) canvas.DrawRoundRect(x, y, w, h, r, r, paint);
        else canvas.DrawRect(x, y, w, h, paint);
    }

    private void Line(float x1, float y1, float x2, float y2, SKColor color, float thickness = 1)
    {
        paint.Color = color;
        paint.StrokeWidth = thickness;
        canvas.DrawLine(x1, y1, x2, y2, paint);
    }

    private void Dot(float x, float y, float radius, SKColor color)
    {
        paint.Color = color;
        canvas.DrawCircle(x, y, radius, paint);
    }

    private void Mark(float x, float y)
    {
        for (int i = 0; i < 3; i++)
            Line(x + i * 6, y + 5, x + 5 + i * 6, y - 5, Orange, 3.6f);
    }

    public void Draw(SKCanvas target, Timeline history, bool compact = false,
        bool locked = false, ControlId hovered = ControlId.None,
        int fpsThreshold = DefaultFpsThreshold, int srvThreshold = DefaultSrvThreshold)
    {
        canvas = target;
        hover = hovered;
        canvas.Clear(Background);
        Sample s = history.Current;
        Header(s, history.Live, compact, locked);
        Headline(history, 0, ClientFps, 0, fpsThreshold);
        Headline(history, 228, ServerFps, 1, srvThreshold);
        Game g = s.Game;
        Metric(14, "MAIN", N(g.Main, 1));
        Metric(66, "RND", N(g.Render, 1));
        Metric(118, "GPU", N(g.Gpu, 1));
        Metric(170, "MEM", N(g.UsedGiB, 1));
        Metric(242, "PING", N(g.Ping));
        Metric(310, "JIT", N(s.Jitter, 1));
        Metric(377, "LOSS", N(g.Loss, 1, "%"));
        Rect(228, 40, 1, 73, Border);
        Rect(14, 122, 428, 1, Border);
        Device(14, "CPU", s.Sensors.CpuLoad, s.Sensors.CpuTemp);
        Device(242, "GPU", s.Sensors.GpuLoad, s.Sensors.GpuTemp);
        Rect(228, 133, 1, 19, Border);
        Durations(s.Playtime);
        Rect(0, CompactHeight - 1, Width, 1, Border);
        if (compact) return;
        Controls(history);
        Graph(history, 0, ClientFps, 1);
        Graph(history, 1, ServerFps, 1);
        Graph(history, 2, Ping, 0);
        Details(s, locked);
    }

    private void Header(Sample s, bool live, bool compact, bool locked)
    {
        Rect(0, 0, Width, 30, Surface);
        Mark(14, 15);
        Text("RELAY", 39, 20, 15, White, true);
        Rect(96, 8, 1, 14, Border);
        var (status, color) = s.Data.Link switch
        {
            Link.Demo => ("ДЕМО", Orange),
            Link.Online => ("В СЕТИ", Mint),
            Link.Waiting => ("ОЖИДАНИЕ ИГРЫ", Orange),
            Link.BadPassphrase => ("ПРОВЕРЬТЕ ФРАЗУ", Hot),
            Link.Unsupported => ("ПРОВЕРЬТЕ API", Hot),
            _ => ("ВКЛЮЧИТЕ DEBUG INFO", Orange)
        };
        if (!live) status += "  /  АРХИВ";
        else if (locked) status += "  /  CTRL+ALT+O";
        Dot(112, 15, 3, color);
        Text(status, 122, 19.5f, 12, color, true, width: 155);
        Text(s.Game.Shard ?? "—", 378, 20, 14, Cream, true, SKTextAlign.Right, 96);
        var arrow = hover == ControlId.Compact ? Orange : Soft;
        int direction = compact ? 1 : -1;
        Line(400, 15 - 2 * direction, 405, 15 + 2 * direction, arrow, 1.7f);
        Line(405, 15 + 2 * direction, 410, 15 - 2 * direction, arrow, 1.7f);
        for (int i = 0; i < 3; i++) Dot(432 + 5 * i, 15, 1.4f, hover == ControlId.Menu ? Orange : Soft);
    }

    private void Headline(Timeline h, int x, Series series, int digits, int threshold)
    {
        double? value = series.Read(h.Current);
        bool low = value < threshold;
        if (low) DrawAlert(x);
        else Mark(x + 16, 70);
        // Avoid displaying a red "40" when the measured rate was 39.9.
        string number = N(value, digits);
        if (low && number == N(threshold, digits)) number = $"<{threshold}";
        Text(series.Label, x + 14, 61, 15, low ? Alert : Orange, true);
        Text(number, x + 49, 75, 39, low ? Alert : Cream, true, width: 72);
        Plot(h, h.StartAt(h.Index, Period.Minute), h.Index, series, x + 127, 44, 87, 34, Orange, true, threshold);
    }

    private void DrawAlert(int x)
    {
        var frame = SKRect.Create(x + 7.5f, 39.5f, 112, 42);
        Rect(frame.Left, frame.Top, frame.Width, frame.Height, Alert.WithAlpha(22), 3);
        using var glow = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 3);
        using var outline = new SKPaint
        {
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 3,
            Color = Alert.WithAlpha(92),
            IsAntialias = true,
            MaskFilter = glow
        };
        canvas.DrawRoundRect(frame, 3, 3, outline);
        outline.MaskFilter = null;
        outline.StrokeWidth = 1;
        outline.Color = Alert.WithAlpha(200);
        canvas.DrawRoundRect(frame, 3, 3, outline);
        using var arrow = new SKPath();
        arrow.MoveTo(x + 15, 66);
        arrow.LineTo(x + 39, 66);
        arrow.LineTo(x + 27, 76);
        arrow.Close();
        paint.Color = Alert;
        canvas.DrawPath(arrow, paint);
    }

    private void Metric(int x, string name, string value)
    {
        Text(name, x, 94, 11, Soft, true);
        Text(value, x, 112, 16, White, true, width: name == "LOSS" ? 65 : 46);
    }

    private void Device(int x, string device, double? load, double? temperature)
    {
        Text(device, x, 148, 14, Soft, true);
        Text(N(load, 0, "%"), x + 81, 149, 18, White, true, SKTextAlign.Right, 47);
        for (int i = 0; i < 13; i++)
            Rect(x + 92 + i * 4.5f, 138, 3, 10, i < Math.Round((load ?? 0) * .13) ? Mint : Border);
        Text(N(temperature, 0, " °C"), x + 200, 148, 15,
            temperature >= 90 ? Hot : Cream, true, SKTextAlign.Right, 49);
    }

    private void Durations(Playtime time)
    {
        Rect(14, 162, 428, 1, Border);
        Rect(228, 170, 1, 18, Border);
        Text(time.Finished ? "ПРОШЛЫЙ СЕАНС" : "СЕАНС", 14, 184, 13, Soft, true, width: 103);
        Text(Playtime.Format(time.Session), 214, 185, 18, time.Finished ? White : Mint,
            true, SKTextAlign.Right, 96);
        Text("ВСЕГО В ИГРЕ", 242, 184, 13, Soft, true);
        Text(Playtime.Format(time.Total), 442, 185, 18, Cream, true, SKTextAlign.Right, 108);
    }

    private void Controls(Timeline h)
    {
        Text(h.Current.At.ToString("HH:mm:ss"), 14, CompactHeight + 27, 18, Cream, true);
        Text(h.Live ? "Сейчас" : h.Playing ? "Повтор" : "Пауза", 103, CompactHeight + 26, 14, h.Live ? Mint : Orange);
        Tab("60 с", 232, 64, h.Period == Period.Minute, ControlId.Minute);
        Tab("10 мин", 300, 70, h.Period == Period.TenMinutes, ControlId.TenMinutes);
        Tab("Сеанс", 374, 68, h.Period == Period.Session, ControlId.Session);

        Rect(14, BarY - 13, 73, 26, hover == ControlId.Play ? Border : Surface, 4);
        if (h.Live || h.Playing)
        {
            Rect(24, BarY - 5, 3, 10, Cream);
            Rect(29, BarY - 5, 3, 10, Cream);
        }
        else
        {
            using var path = new SKPath();
            path.MoveTo(24, BarY - 6);
            path.LineTo(33, BarY);
            path.LineTo(24, BarY + 6);
            path.Close();
            paint.Color = Cream;
            canvas.DrawPath(path, paint);
        }
        Text(h.Live || h.Playing ? "Пауза" : "Пуск", 40, BarY + 5, 13, White);
        Rect(ChartLeft, BarY - 1, ChartRight - ChartLeft, 2, Border);
        float pos = (float)h.Position * (ChartRight - ChartLeft);
        Rect(ChartLeft, BarY - 1, pos, 2, Orange);
        Rect(ChartLeft + pos - 2.5f, BarY - 6, 5, 12, Cream, 1);
        Text("Сейчас", 442, BarY + 5, 14, hover == ControlId.Live ? White : Orange, true, SKTextAlign.Right);
    }

    private void Tab(string title, int x, int w, bool active, ControlId id)
    {
        if (active || hover == id) Rect(x, CompactHeight + 9, w, 25, active ? Orange.WithAlpha(36) : Surface, 4);
        Text(title, x + w / 2f, CompactHeight + 26, 14, active ? Orange : Soft, true, SKTextAlign.Center);
    }

    private void Details(Sample sample, bool locked)
    {
        var g = sample.Game;
        Rect(14, BarY + 22, 428, 1, Border);
        const int first = BarY + 41;
        Detail(first, "Кадр / Main / Render, мс", $"{N(g.Frame, 2)}  /  {N(g.Main, 2)}  /  {N(g.Render, 2)}");
        Detail(first + 21, "GPU, мс   ·   VRAM / бюджет, ГиБ", $"{N(g.Gpu, 2)}   ·   {N(g.UsedGiB, 1)} / {N(g.BudgetGiB, 1)}");
        Detail(first + 42, "SRV мин–макс, мс / Hitches", $"{N(g.ServerMin, 1)}–{N(g.ServerMax, 1)}  /  {N(g.Hitches)}");
        Detail(first + 63, "Вх / вых, Мбит/с   ·   потери", $"{N(g.InMbps, 2)} / {N(g.OutMbps, 2)}   ·   {N(g.Loss, 2, "%")}");
        Detail(first + 84, "Локация", g.Location ?? "—", 330);
        Detail(first + 105, "Возможный предел", g.Limit ?? "—", accent: true);
        Rect(0, Height - 29, Width, 29, Surface);
        Text(locked ? "Клики проходят в игру" : "Щелчок по графику — выбор момента", 14, Height - 10, 13, Soft);
        Text(locked ? "Ctrl+Alt+O — вернуть управление" : "ПКМ — меню", 442, Height - 10, 13, Cream, true, SKTextAlign.Right);
    }

    private void Detail(int y, string name, string value, float width = 208, bool accent = false)
    {
        Text(name, 14, y, 14, accent ? Orange : Soft);
        Text(value, 442, y, 14, accent ? Orange : White, true, SKTextAlign.Right, width);
    }

    public void Dispose()
    {
        paint.Dispose();
        regular.Dispose();
        bold.Dispose();
    }
}
