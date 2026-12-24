namespace Relay;

public enum ControlId
{
    None, Connect, Compact, Menu, Minute, TenMinutes, Session, Seek, Play, Live
}

// Device-independent coordinates, shared by the painter and window hit testing.
public static class PanelLayout
{
    public const int Width = 456, CompactHeight = 196, Height = CompactHeight + 398;
    public const int ChartLeft = 98, ChartRight = 356, ChartTop = CompactHeight + 42, Row = 50;
    public const int BarY = ChartTop + 3 * Row + 19;
    public static double Fraction(float x) =>
        Math.Clamp((x - ChartLeft) / (ChartRight - ChartLeft), 0, 1);

    public static ControlId Hit(float x, float y, bool compact)
    {
        if (x < 0 || x >= Width || y < 0) return ControlId.None;
        if (y < 30)
        {
            if (x >= 422) return ControlId.Menu;
            if (x >= 388) return ControlId.Compact;
            if (x is >= 96 and < 288) return ControlId.Connect;
        }
        if (compact) return ControlId.None;
        if (y is >= CompactHeight + 6 and <= CompactHeight + 36 && x >= 230)
            return x < 298 ? ControlId.Minute : x < 373 ? ControlId.TenMinutes : ControlId.Session;
        if (y is >= ChartTop and < BarY + 16 && x is >= ChartLeft - 4 and <= ChartRight + 4)
            return ControlId.Seek;
        if (y is >= BarY - 16 and <= BarY + 16)
            return x < ChartLeft ? ControlId.Play : ControlId.Live;
        return ControlId.None;
    }
}
