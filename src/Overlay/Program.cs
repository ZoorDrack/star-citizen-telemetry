namespace Relay;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        // The first process owns the event for its entire lifetime. AutoReset keeps
        // an early activation pending even while the first window is being created.
        using var activate = new EventWaitHandle(false, EventResetMode.AutoReset,
            "ZoorDrack.StarCitizenTelemetry.Relay.Activate",
            new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = true }, out bool first);
        if (!first)
        {
            activate.Set();
            return;
        }

        ApplicationConfiguration.Initialize();
        using var form = new OverlayWindow(args.Contains("--demo"));
        RegisteredWaitHandle? listener = null;
        form.Load += (_, _) =>
        {
            var ui = SynchronizationContext.Current!;
            listener = ThreadPool.RegisterWaitForSingleObject(activate,
                (_, _) => ui.Post(_ => form.ShowExisting(), null), null, Timeout.Infinite, executeOnlyOnce: false);
        };
        try { Application.Run(form); }
        finally { listener?.Unregister(null); }
    }
}
