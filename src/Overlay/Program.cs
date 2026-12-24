namespace Relay;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        using var form = new OverlayWindow(args.Contains("--demo"));
        Application.Run(form);
    }
}
