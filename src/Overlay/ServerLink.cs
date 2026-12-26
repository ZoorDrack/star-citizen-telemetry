namespace Relay;

// UI-thread lifetime. Each uploader owns one device and one local listener.
// Saving a preference never replaces a queue or moves it to another binding.
internal sealed class ServerLink(ServerDevice? initial, Action<ServerDevice?> remember,
    Func<ServerDevice, GameUpload>? createGame = null) : IDisposable
{
    public ServerDevice? Device { get; private set; } = initial?.Valid == true ? initial : null;
    private GameCapture? capture;
    public UploadQueue? Upload { get; private set; }

    public string MenuText => Upload?.Status switch
    {
        { Failed: true } => "Relay Server · ошибка отправки…",
        { Paused: true } => "Relay Server · пауза до переподключения…",
        { Recording: true, SkippedTicks: > 0 } => "Relay Server · есть пропуски…",
        { Pending: > 1 } state => $"Relay Server · в очереди {state.Pending}…",
        { Recording: true, StreamOpen: false } when Upload is GameUpload => "Relay Server · ожидание игры…",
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
        Device = device?.WithOptions(false, false);
        remember(Device);
    }

    // Attach before ListenAsync starts so the first frame is never missed.
    // The idle worker does not send requests or open a stream by itself.
    public GameCapture PrepareGame()
    {
        var source = new GameCapture();
        if (Device?.AutoUpload == true) Start(source);
        return source;
    }

    public void SetAutomatic(GameCapture source, bool enabled)
    {
        if (Device == null || Device.AutoUpload == enabled) return;
        if (enabled && Upload?.Status is { Recording: false, Pending: > 0 }) return;
        Device = Device.WithOptions(enabled, Device.IncludeHardware);
        if (enabled) Start(source);
        else Upload?.Finish();
        remember(Device);
    }

    public void SetHardware(bool enabled)
    {
        if (Device == null || Device.IncludeHardware == enabled) return;
        Device = Device.WithOptions(Device.AutoUpload, enabled);
        if (Upload is GameUpload game) game.IncludeHardware = enabled;
        remember(Device);
    }

    public void Start(GameCapture? source)
    {
        if (Device == null || Upload?.Status is { Recording: true } or { Pending: > 0 }) return;
        Discard();
        if (source == null) Upload = new DemoUpload(Device);
        else
        {
            capture = source;
            Upload = capture.Target = createGame?.Invoke(Device) ?? new GameUpload(Device, Device.IncludeHardware);
        }
    }

    public void Stop()
    {
        if (Upload is GameUpload game && Device?.AutoUpload == true) game.PauseUntilReconnect();
        else Upload?.Finish();
    }

    public void Discard()
    {
        if (capture != null) capture.Target = null;
        capture = null;
        Upload?.Dispose();
        Upload = null;
    }

    public async Task<bool> EndAsync(Func<int, bool> confirmDiscard)
    {
        if (Upload == null) return true;
        Upload.Finish();
        await Task.WhenAny(Upload.Completion, Task.Delay(TimeSpan.FromSeconds(3)));
        if (Upload?.Status is { Pending: > 0 } status && !confirmDiscard(status.Pending)) return false;
        Discard();
        return true;
    }

    public void Dispose() => Discard();
}
