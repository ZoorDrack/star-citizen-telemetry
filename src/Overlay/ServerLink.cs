namespace Relay;

// UI-thread lifetime. A queue is never moved to a different device or a new demo.
internal sealed class ServerLink(Preferences prefs) : IDisposable
{
    public ServerDevice? Device { get; private set; } = prefs.LoadDevice();
    public DemoUpload? Upload { get; private set; }

    public string MenuText => Upload?.Status switch
    {
        { Failed: true } => "Relay Server · ошибка отправки…",
        { Pending: > 0 } state => $"Relay Server · в очереди {state.Pending}…",
        { Recording: true } => "Relay Server · отправка демо…",
        _ => "Relay Server…"
    };

    public void Bind(ServerDevice? device)
    {
        if (Upload?.Status is { Recording: true } or { Pending: > 0 }) return;
        Discard();
        Device = device;
        prefs.RememberDevice(device);
    }

    public void Start()
    {
        if (Device == null || Upload?.Status is { Recording: true } or { Pending: > 0 }) return;
        Discard();
        Upload = new DemoUpload(Device);
    }

    public void Discard()
    {
        Upload?.Dispose();
        Upload = null;
    }

    public async Task<bool> EndDemoAsync(IWin32Window owner)
    {
        if (Upload == null) return true;
        Upload.Finish();
        await Task.WhenAny(Upload.Completion, Task.Delay(TimeSpan.FromSeconds(3)));
        if (Upload?.Status is { Pending: > 0 } status &&
            MessageBox.Show(owner, $"Осталось пакетов без подтверждения — {status.Pending}.\n" +
                "Продолжить и удалить их из памяти? Выберите «Нет», чтобы остаться в демо.",
                "Relay Server", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes) return false;
        Discard();
        return true;
    }

    public void Dispose() => Discard();
}
