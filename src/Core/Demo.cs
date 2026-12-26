namespace Relay;

// Deterministic, explicitly labelled demo. Never used as fallback for missing readings.
public sealed class Demo
{
    private readonly Random random = new(2942);
    private int second;

    // Only fresh demo ticks can enter the uploader. Never read the UI cursor,
    // the game's Signal or HardwareMonitor from the network path.
    public sealed class Reading
    {
        internal Reading(long time, ulong sequence, Game game, Hardware hardware) =>
            (Time, Sequence, Game, Sensors) = (time, sequence, game, hardware);
        internal long Time { get; }
        internal ulong Sequence { get; }
        internal Game Game { get; }
        internal Hardware Sensors { get; }
    }

    public Reading Tick(Timeline history, DateTimeOffset at)
    {
        double t = ++second;
        double Wave(double scale) => Math.Sin(t / scale);
        double Noise(double size) => (random.NextDouble() - .5) * size;
        double dip = Math.Pow(Math.Max(0, Wave(4.5)), 12);
        double fps = 86 + 3 * Wave(8) + Noise(4) - dip * 27;
        double gpu = 93 + Wave(6) * 3 + Noise(4) - dip * 19;
        double srv = 12.6 + 1.4 * Wave(5) + Noise(.8) - 5 * Math.Pow(Math.Max(0, Wave(6)), 8);
        var game = new Game(fps, 1000 / fps, 9.7 + Noise(1) + dip * 6, 6.3 + Noise(.6),
            11.3 + Noise(.4), 9.9 + Noise(.15), 15.3, srv, 52, 183, 3,
            46 + Noise(4) + Math.Pow(Math.Max(0, Wave(7)), 25) * 85, 0,
            2.4 + Noise(.5), .18 + Noise(.04), "EU-042", "Everus Harbor");
        var hardware = new Hardware(57 + Wave(7) * 6 + Noise(3), 63 + Wave(12) * 3,
            gpu, 70 + Wave(9) * 2);
        var session = TimeSpan.FromSeconds(second);
        history.Add(at, new(Link.Demo, game), hardware, new(session, TimeSpan.FromHours(128.5) + session));
        return new(at.ToUnixTimeMilliseconds(), (ulong)second, game, hardware);
    }

    public void Seed(Timeline history, DateTimeOffset now)
    {
        for (int i = 599; i >= 0; i--) Tick(history, now.AddSeconds(-i));
    }
}
