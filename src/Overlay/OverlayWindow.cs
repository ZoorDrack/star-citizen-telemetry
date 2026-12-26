using System.Diagnostics;
using System.Drawing.Imaging;
using System.Text.Json;
using SkiaSharp;

namespace Relay;

internal sealed partial class OverlayWindow : Form
{
    private readonly Preferences prefs = Preferences.Load();
    private readonly ServerLink server;
    private readonly Timeline history = new();
    private readonly PanelRenderer renderer = new();
    private readonly System.Windows.Forms.Timer clock = new() { Interval = 1000 };
    private readonly NotifyIcon tray = new();
    private readonly ContextMenuStrip menu = new();
    private HardwareMonitor? hardware;
    private GameConnection? connection;
    private PlaytimeStore? playtimeStore;
    private TimeSpan total;
    private bool storageWarning;
    private Demo? demo;
    private bool locked, configuring, seeking;
    private Point? dragOffset;
    private ControlId hover;
    private float scale;
    private string key = "";

    public OverlayWindow(bool demoMode, bool showServer)
    {
        server = new(prefs.LoadDevice(), prefs.RememberDevice);
        Text = "Relay";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        Location = new(prefs.Left, prefs.Top);
        TopMost = true;
        AutoScaleMode = AutoScaleMode.None;
        DoubleBuffered = true;
        BackColor = Color.FromArgb(8, 16, 25);
        history.Add(DateTimeOffset.Now, new(Link.Waiting), new());
        FitPanel();
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application;
        tray.Icon = Icon;
        tray.Text = "Relay  ·  Телеметрия";
        tray.ContextMenuStrip = menu;
        tray.DoubleClick += (_, _) => { Show(); SetLocked(false); Configure(); };
        tray.Visible = true;
        menu.Opening += (_, e) =>
        {
            BuildMenu();
            // The initially empty ContextMenuStrip cancels its first opening by default.
            e.Cancel = false;
        };
        DpiChanged += (_, _) => BeginInvoke(FitPanel);
        clock.Tick += (_, _) => Tick();
        Shown += (_, _) =>
        {
            FitPanel();
            key = prefs.LoadKey();
            if (demoMode)
            {
                Start(true);
                if (showServer) BeginInvoke(ConfigureServer);
            }
            else if (Telemetry.ValidKey(key)) Start(false);
            else Configure();
        };
    }

    private void ConfigureServer()
    {
        if (configuring) return;
        configuring = true;
        try
        {
            Show();
            SetLocked(false);
            using var dialog = new ServerDialog(server, connection?.Capture) { Icon = Icon };
            dialog.ShowDialog(this);
        }
        finally { configuring = false; }
    }

    private Task<bool> EndUploadAsync() => server.EndAsync(pending =>
        MessageBox.Show(this, $"Осталось пакетов без подтверждения — {pending}.\n" +
            "Продолжить и удалить их из памяти? Выберите «Нет», чтобы дождаться отправки.",
            "Relay Server", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2) == DialogResult.Yes);

    private async void Configure()
    {
        if (configuring) return;
        configuring = true;
        SetLocked(false);
        using var dialog = new ConnectionDialog(key, prefs, connection?.Latest.Signal.Link ?? Link.Waiting) { Icon = Icon };
        var result = dialog.ShowDialog(this);
        if ((result is DialogResult.OK or DialogResult.Retry) && !await EndUploadAsync())
        {
            configuring = false;
            return;
        }
        configuring = false;
        if (result == DialogResult.OK)
        {
            key = dialog.Key;
            prefs.Port = dialog.Port;
            prefs.Remember(dialog.Remember ? key : null);
            prefs.Save();
            Start(false);
        }
        else if (result == DialogResult.Retry) Start(true);
        else if (demo == null && connection == null) Close();
    }

    private void Start(bool demoMode)
    {
        clock.Stop();
        StopConnection();
        demo = null;
        history.Clear();
        if (demoMode)
        {
            hardware?.Dispose();
            hardware = null;
            demo = new();
            demo.Seed(history, DateTimeOffset.Now);
        }
        else
        {
            tray.Text = "Relay  ·  Телеметрия";
            hardware ??= new();
            if (playtimeStore == null && !storageWarning) LoadPlaytime();
            connection = new(key, prefs.Port, total, server.PrepareGame());
            hardware.Sampled += connection.Capture.ReportHardware;
            Tick();
        }
        clock.Start();
        Invalidate();
    }

    private void Tick()
    {
        if (demo != null)
        {
            var reading = demo.Tick(history, DateTimeOffset.Now);
            (server.Upload as DemoUpload)?.Capture(reading);
            var label = server.Upload == null ? "Relay  ·  Демо" : server.MenuText;
            if (tray.Text != label) tray.Text = label;
        }
        else if (connection != null)
        {
            var label = server.Upload == null ? "Relay  ·  Телеметрия" : server.MenuText;
            if (tray.Text != label) tray.Text = label;
            var snapshot = connection.Latest;
            history.Add(DateTimeOffset.Now, snapshot.Signal, hardware!.Latest, snapshot.Time);
            SaveTime(snapshot.Time.Total, flush: !snapshot.Signal.InGame);
        }
        if (Visible) Invalidate();
    }

    private void StopConnection()
    {
        if (connection == null) return;
        hardware!.Sampled -= connection.Capture.ReportHardware;
        connection.Dispose();
        SaveTime(connection.Latest.Time.Total, flush: true);
        connection = null;
    }

    private void LoadPlaytime()
    {
        string path = Path.Combine(Preferences.Folder, "playtime.json");
        try
        {
            try { playtimeStore = new(path); }
            catch (JsonException)
            {
                using var dialog = new PlaytimeRecoveryDialog { Icon = Icon };
                configuring = true;
                DialogResult result;
                try { result = dialog.ShowDialog(this); }
                finally { configuring = false; }
                if (result != DialogResult.OK)
                {
                    WarnStorage("Файл повреждён. Время учитывается только в памяти. Для восстановления перезапустите Relay.");
                    return;
                }
                playtimeStore = PlaytimeStore.Restore(path, dialog.Total);
            }
            total = playtimeStore.SavedTotal;
            if (playtimeStore.Recovered)
                tray.ShowBalloonTip(5000, "Relay — игровое время",
                    $"Счётчик восстановлен из локальной копии. Всего в игре {Playtime.Format(total)}.", ToolTipIcon.Info);
        }
        catch (UnauthorizedAccessException)
        {
            WarnStorage(@"Нет доступа к файлам игрового времени. Проверьте права на папку %LOCALAPPDATA%\Relay.");
        }
        catch (IOException e)
        {
            WarnStorage($"Не удалось загрузить счётчик. {e.Message}");
        }
    }

    private void SaveTime(TimeSpan duration, bool flush)
    {
        total = duration;
        try { playtimeStore?.Save(total, flush); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException)
        {
            WarnStorage($"Не удалось записать игровое время. {e.Message}");
        }
    }

    private void WarnStorage(string message)
    {
        if (storageWarning) return;
        storageWarning = true;
        tray.ShowBalloonTip(5000, "Relay — игровое время", message, ToolTipIcon.Warning);
    }

    private void FitPanel()
    {
        var area = Screen.FromPoint(Location).WorkingArea;
        int height = prefs.Compact ? PanelLayout.CompactHeight : PanelLayout.Height;
        scale = Math.Min(DeviceDpi / 96f * prefs.Zoom / 100,
            Math.Min(area.Width / (float)PanelLayout.Width, area.Height / (float)height));
        ClientSize = new((int)Math.Ceiling(PanelLayout.Width * scale), (int)Math.Ceiling(height * scale));
        Location = new(Math.Clamp(Left, area.Left, Math.Max(area.Left, area.Right - Width)),
            Math.Clamp(Top, area.Top, Math.Max(area.Top, area.Bottom - Height)));
        ApplyOpacity();
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (history.Count == 0 || ClientSize.Width <= 0 || ClientSize.Height <= 0) return;
        using var bitmap = new Bitmap(ClientSize.Width, ClientSize.Height, PixelFormat.Format32bppPArgb);
        var info = new SKImageInfo(bitmap.Width, bitmap.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        var data = bitmap.LockBits(ClientRectangle, ImageLockMode.WriteOnly, bitmap.PixelFormat);
        try
        {
            using var surface = SKSurface.Create(info, data.Scan0, data.Stride);
            surface.Canvas.Scale(scale);
            renderer.Draw(surface.Canvas, history, prefs.Compact, locked, hover,
                prefs.FpsThreshold, prefs.SrvThreshold);
        }
        finally { bitmap.UnlockBits(data); }
        e.Graphics.DrawImageUnscaled(bitmap, 0, 0);
    }

    private ControlId Hit(MouseEventArgs e) => PanelLayout.Hit(e.X / scale, e.Y / scale, prefs.Compact);

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (locked) return;
        if (e.Button == MouseButtons.Right) { menu.Show(this, e.Location); return; }
        if (e.Button != MouseButtons.Left) return;
        switch (Hit(e))
        {
            case ControlId.Compact: ToggleCompact(); break;
            case ControlId.Menu: menu.Show(this, e.Location); break;
            case ControlId.Minute: history.SetPeriod(Period.Minute); break;
            case ControlId.TenMinutes: history.SetPeriod(Period.TenMinutes); break;
            case ControlId.Session: history.SetPeriod(Period.Session); break;
            case ControlId.Play: history.TogglePlay(); break;
            case ControlId.Live: history.GoLive(); break;
            case ControlId.Seek:
                seeking = true;
                Capture = true;
                history.Seek(PanelLayout.Fraction(e.X / scale));
                break;
            default:
                dragOffset = e.Location;
                Capture = true;
                break;
        }
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (dragOffset is Point offset)
        {
            Location = new(Cursor.Position.X - offset.X, Cursor.Position.Y - offset.Y);
            return;
        }
        if (seeking) { history.Seek(PanelLayout.Fraction(e.X / scale)); Invalidate(); return; }
        var target = Hit(e);
        if (target == hover) return;
        hover = target;
        Cursor = hover == ControlId.None ? Cursors.Default : Cursors.Hand;
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        hover = ControlId.None;
        Cursor = Cursors.Default;
        Invalidate();
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (Capture) return;
        bool dragged = dragOffset != null;
        dragOffset = null;
        seeking = false;
        if (dragged) FitPanel();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (exporting && e.CloseReason == CloseReason.UserClosing)
        {
            closeAfterExport = true;
            e.Cancel = true;
        }
        base.OnFormClosing(e);
        if (e.Cancel || e.CloseReason != CloseReason.UserClosing || server.Upload == null) return;
        e.Cancel = true;
        if (configuring) return;
        configuring = true;
        BeginInvoke(async () =>
        {
            bool close = await EndUploadAsync();
            configuring = false;
            if (close && !IsDisposed) Close();
        });
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        clock.Stop();
        StopConnection();
        server.Dispose();
        tray.Visible = false;
        prefs.Left = Left;
        prefs.Top = Top;
        prefs.Save();
        hardware?.Dispose();
        renderer.Dispose();
        clock.Dispose();
        tray.Dispose();
        menu.Dispose();
        base.OnFormClosed(e);
    }

    // A replacement session owns its own latest frame. Late callbacks from a
    // cancelled connection can never update the new session or the demo.
    private sealed class GameConnection : IDisposable
    {
        private readonly CancellationTokenSource stop = new();
        private readonly Task listener;
        public sealed record Snapshot(Signal Signal, Playtime Time);
        public volatile Snapshot Latest;
        public GameCapture Capture { get; }

        public GameConnection(string key, int port, TimeSpan total, GameCapture capture)
        {
            Capture = capture;
            var tracker = new PlaytimeTracker(total);
            var elapsed = Stopwatch.StartNew();
            Latest = new(new(Link.Waiting), new(TimeSpan.Zero, total));
            listener = Task.Run(() => Telemetry.ListenAsync(key, port, signal =>
            {
                Latest = new(signal, tracker.Observe(signal, elapsed.Elapsed));
            }, stop.Token, Capture));
        }

        public void Dispose()
        {
            stop.Cancel();
            _ = listener.ContinueWith(_ => stop.Dispose(), TaskScheduler.Default);
        }
    }
}
