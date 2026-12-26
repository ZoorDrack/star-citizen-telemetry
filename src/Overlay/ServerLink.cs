namespace Relay;

// UI-thread lifetime. A queue is never moved to a different device or another connection.
internal sealed class ServerLink(Preferences prefs) : IDisposable
{
    public ServerDevice? Device { get; private set; } = prefs.LoadDevice();
    private GameCapture? capture;
    public UploadQueue? Upload { get; private set; }

    public string MenuText => Upload?.Status switch
    {
        { Failed: true } => "Relay Server · ошибка отправки…",
        { Recording: true, SkippedTicks: > 0 } => "Relay Server · есть пропуски…",
        { Pending: > 1 } state => $"Relay Server · в очереди {state.Pending}…",
        { Recording: true } => Upload switch
        {
            GameUpload { IncludeHardware: true } => "Relay Server · игра и датчики ПК…",
            GameUpload => "Relay Server · запись игры…",
            _ => "Relay Server · отправка демо…"
        },
        { Pending: > 0 } => "Relay Server · завершение…",
        _ => "Relay Server…"
    };

    public void Bind(ServerDevice? device)
    {
        if (Upload?.Status is { Recording: true } or { Pending: > 0 }) return;
        Discard();
        Device = device;
        prefs.RememberDevice(device);
    }

    public void Start(GameCapture? source, bool includeHardware)
    {
        if (Device == null || Upload?.Status is { Recording: true } or { Pending: > 0 }) return;
        Discard();
        if (source == null) Upload = new DemoUpload(Device);
        else
        {
            capture = source;
            Upload = capture.Target = new GameUpload(Device, includeHardware);
        }
    }

    public void Discard()
    {
        if (capture != null) capture.Target = null;
        capture = null;
        Upload?.Dispose();
        Upload = null;
    }

    public async Task<bool> EndAsync(IWin32Window owner)
    {
        if (Upload == null) return true;
        Upload.Finish();
        await Task.WhenAny(Upload.Completion, Task.Delay(TimeSpan.FromSeconds(3)));
        if (Upload?.Status is { Pending: > 0 } status &&
            MessageBox.Show(owner, $"Осталось пакетов без подтверждения — {status.Pending}.\n" +
                "Продолжить и удалить их из памяти? Выберите «Нет», чтобы дождаться отправки.",
                "Relay Server", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes) return false;
        Discard();
        return true;
    }

    public void Dispose() => Discard();
}
