using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Windows.Forms.VisualStyles;

namespace Relay;

internal sealed class ServerDialog : Form
{
    private static readonly Color Ink = Color.FromArgb(8, 16, 25);
    private static readonly Color Panel = Color.FromArgb(31, 47, 64);
    private static readonly Color Accent = Color.FromArgb(255, 155, 83);
    private static readonly Color Quiet = Color.FromArgb(186, 207, 227);
    private static readonly Color DisabledText = Color.FromArgb(153, 174, 195);
    private static readonly Color DisabledPanel = Color.FromArgb(23, 36, 49);
    private readonly ServerLink server;
    private readonly bool demo;
    private readonly TextBox address = new() { PlaceholderText = "https://relay.example.com" };
    private readonly TextBox name = new() { Text = "Relay Desktop", MaxLength = 64 };
    private readonly TextBox code = new() { ReadOnly = true, TextAlign = HorizontalAlignment.Center };
    private readonly Button pair, transfer, discard, forget;
    private readonly ServerCheckBox automatic = new() { Text = "Начинать отправку при подключении к игре" };
    private readonly ServerCheckBox sensors = new() { Text = "Отправлять нагрузку и температуру CPU и GPU" };
    private readonly LinkLabel web = new() { Text = "Устройства в Web ↗", LinkColor = Quiet, ActiveLinkColor = Accent };
    private readonly Label note, counters, status;
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 500 };
    private CancellationTokenSource? pairing;
    private Uri? webOrigin;
    private DateTimeOffset deadline;

    public ServerDialog(ServerLink server, GameCapture? source)
    {
        this.server = server;
        demo = source == null;
        SuspendLayout();
        Text = "Relay Server";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        int extra = demo ? 0 : 94;
        ClientSize = new(570, 480 + extra);
        MaximizeBox = MinimizeBox = false;
        TopMost = true;
        BackColor = Ink;
        ForeColor = Color.WhiteSmoke;
        Font = new("Segoe UI", 10);
        Caption("RELAY    /    ПОДКЛЮЧЕНИЕ К СЕРВЕРУ", 20, true);
        Caption("HTTPS-адрес", 60, false, 24, 310);
        Caption("Имя устройства", 60, false, 354, 192);
        address.SetBounds(24, 86, 316, 32);
        name.SetBounds(354, 86, 192, 32);
        code.SetBounds(220, 136, 148, 34);
        code.Font = new("Consolas", 14, FontStyle.Bold);
        code.AccessibleName = "Код привязки";
        address.AccessibleName = "HTTPS-адрес";
        name.AccessibleName = "Имя устройства";
        foreach (var box in new[] { address, name, code })
        {
            box.BackColor = Panel;
            box.ForeColor = Color.White;
            Controls.Add(box);
        }
        web.SetBounds(392, 140, 155, 32);
        web.LinkClicked += (_, _) => OpenDevices();
        Controls.Add(web);
        pair = ActionButton("Получить код", 24, 130, 178, true);
        pair.Click += async (_, _) =>
        {
            if (pairing != null) pairing.Cancel();
            else await PairAsync();
        };
        forget = ActionButton("Забыть привязку", 24, 130, 178);
        forget.Click += (_, _) => Forget();
        note = Caption("", 184);
        note.Height = 64;
        Caption(demo ? "СИНТЕТИЧЕСКАЯ ТЕЛЕМЕТРИЯ" : "ИГРА    /    ИСХОДНЫЕ КАДРЫ PROTOBUF", 254, true);
        status = Caption("", 284);
        status.Height = 54;
        counters = Caption("", 341);
        automatic.Visible = sensors.Visible = !demo;
        sensors.SetBounds(24, 370, 522, 30);
        automatic.SetBounds(24, 402, 522, 30);
        Controls.AddRange([sensors, automatic]);
        if (!demo)
            Caption("Обе настройки сохраняются для этого устройства.", 438);
        sensors.Click += (_, _) =>
        {
            if (sensors.Checked && server.Upload?.Status.Recording == true &&
                MessageBox.Show(this, $"Отправлять нагрузку и температуру CPU и GPU на {server.Device!.Origin} " +
                    "сейчас и при следующих запусках записи? Настройку можно отключить в этом окне.",
                    "Relay Server · датчики ПК", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                    MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                sensors.Checked = false;
            server.SetHardware(sensors.Checked);
            UpdateStatus();
        };
        automatic.Click += (_, _) =>
        {
            if (source == null) return;
            if (!automatic.Checked || ConfirmGameUpload(auto: true))
                server.SetAutomatic(source, automatic.Checked);
            automatic.Checked = server.Device?.AutoUpload == true;
            UpdateStatus();
        };
        transfer = ActionButton("Начать отправку", 24, 390 + extra, 213, true);
        transfer.Click += (_, _) =>
        {
            if (server.Upload is GameUpload { Status.Paused: true } paused) paused.Resume();
            else if (server.Upload?.Status.Recording == true) server.Stop();
            else if (demo || ConfirmGameUpload(auto: false)) server.Start(source);
            UpdateStatus();
        };
        discard = ActionButton("Очистить очередь", 247, 390 + extra, 180);
        discard.Click += (_, _) =>
        {
            if (MessageBox.Show(this, "Удалить неподтверждённые пакеты из памяти? Поток может остаться незавершённым.",
                "Relay Server", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2) == DialogResult.Yes)
                server.Discard();
            UpdateStatus();
        };
        var close = ActionButton("Закрыть", 437, 390 + extra, 109);
        close.Click += (_, _) => Close();
        Caption("Закрытие окна не останавливает передачу. Очередь хранится в памяти.", 445 + extra);
        KeyPreview = true;
        KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) Close(); };
        timer.Tick += (_, _) => UpdateStatus();
        BindFields();
        ResumeLayout(true);
        timer.Start();
    }

    private bool ConfirmGameUpload(bool auto) =>
        MessageBox.Show(this, (auto
            ? "Автоматически отправлять все новые кадры при каждом подключении к игре, в том числе после перезапуска Relay? " +
                "Если игра уже подключена, запись начнётся сразу.\n"
            : "Отправлять все новые кадры игры на ваш личный сервер?\n") +
            $"{server.Device!.Origin}\n\n" +
            "Полные кадры могут содержать идентификаторы, локации и события. Они сохраняются без фильтрации " +
            "для личного анализа до удаления на сервере. Кодовая фраза игры остаётся на ПК.\n\n" +
            (sensors.Checked
                ? "В архив также попадут доступные показания общей нагрузки и температуры CPU и GPU примерно раз в секунду.\n\n"
                : "Показания датчиков ПК не отправляются.\n\n") +
            (auto
                ? "Пауза действует до переподключения к игре. Чтобы полностью отключить автоотправку, снимите флажок. "
                : "Запись продолжится при переподключении игры до остановки или выхода из Relay. ") +
            "Лицензия SDK (§ 5) ограничивает передачу и хранение данных.\n\n" +
            "Подтверждаете, что это ваш личный сервер и вам разрешено передавать и хранить эти данные?",
            "Relay Server · личный архив", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2) == DialogResult.Yes;

    private Label Caption(string text, int y, bool heading = false, int x = 24, int width = 522)
    {
        var label = new Label { Text = text, UseMnemonic = false, ForeColor = heading ? Accent : Quiet,
            Font = heading ? new Font(Font, FontStyle.Bold) : Font };
        label.SetBounds(x, y, width, 25);
        Controls.Add(label);
        return label;
    }

    // WinForms ignores ForeColor when disabled. Keep real disabled controls
    // for keyboard and accessibility, and draw their labels on the dark surface.
    private sealed class ServerCheckBox : CheckBox
    {
        protected override void OnPaint(PaintEventArgs e)
        {
            if (Enabled) { base.OnPaint(e); return; }
            var state = Checked ? CheckBoxState.CheckedDisabled : CheckBoxState.UncheckedDisabled;
            var glyph = CheckBoxRenderer.GetGlyphSize(e.Graphics, state);
            CheckBoxRenderer.DrawCheckBox(e.Graphics, new Point(0, (Height - glyph.Height) / 2), state);
            int left = glyph.Width + LogicalToDeviceUnits(6);
            TextRenderer.DrawText(e.Graphics, Text, Font, new Rectangle(left, 0, Width - left, Height),
                DisabledText, TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
        }
    }

    private sealed class ServerButton : Button
    {
        protected override void OnPaint(PaintEventArgs e)
        {
            if (Enabled) { base.OnPaint(e); return; }
            e.Graphics.Clear(DisabledPanel);
            TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, DisabledText,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        }
    }

    private Button ActionButton(string text, int x, int y, int width, bool primary = false)
    {
        var button = new ServerButton { Text = text, FlatStyle = FlatStyle.Flat, Cursor = Cursors.Hand,
            BackColor = primary ? Accent : Panel, ForeColor = primary ? Ink : ForeColor,
            Font = new Font(Font, FontStyle.Bold) };
        button.FlatAppearance.BorderSize = 0;
        button.SetBounds(x, y, width, 40);
        Controls.Add(button);
        return button;
    }

    private void BindFields()
    {
        var device = server.Device;
        automatic.Checked = !demo && device?.AutoUpload == true;
        sensors.Checked = !demo && device?.IncludeHardware == true;
        pair.Visible = device == null;
        forget.Visible = device != null;
        code.Visible = false;
        code.Clear();
        webOrigin = device == null ? null : new Uri(device.Origin);
        web.Visible = webOrigin != null;
        name.ReadOnly = address.ReadOnly = device != null;
        if (device != null)
        {
            name.Text = device.Name;
            address.Text = device.Origin;
            note.Text = $"Устройство привязано · {device.Id:D}\nРазрешена только запись. Отозвать ключ можно в Web.";
        }
        else note.Text = "Укажите адрес своего сервера и запросите код. Введите его в разделе «Устройства» под своей учётной записью.";
        UpdateStatus();
    }

    private async Task PairAsync()
    {
        using var cancel = new CancellationTokenSource();
        pairing = cancel;
        address.ReadOnly = name.ReadOnly = true;
        pair.Text = "Отменить";
        note.Text = "Запрашиваем код…";
        string? error = null;
        try
        {
            using var client = new RelayServer(address.Text.Trim());
            var device = await client.PairAsync(name.Text, new Progress<PairCode>(challenge =>
            {
                if (IsDisposed || pairing != cancel || cancel.IsCancellationRequested) return;
                deadline = DateTimeOffset.UtcNow.AddSeconds(challenge.Seconds);
                code.Text = challenge.Code;
                code.Visible = true;
                webOrigin = client.Origin;
                web.Visible = true;
                UpdateStatus();
            }), cancel.Token);
            if (!IsDisposed && !cancel.IsCancellationRequested) server.Bind(device);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            error = "Запрос отменён.";
        }
        catch (OperationCanceledException ex) when (ex.InnerException is not TimeoutException && code.TextLength > 0)
        {
            error = "Время действия кода истекло. Запросите новый код.";
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            error = RelayServer.DescribeFailure(ex);
            if (code.TextLength > 0) error += " Если уже подтвердили код, отзовите привязку в Web.";
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            error = ex.Message;
        }
        finally
        {
            pairing = null;
            if (!IsDisposed)
            {
                pair.Text = "Получить код";
                BindFields();
                if (error != null) note.Text = error;
            }
        }
    }

    private void Forget()
    {
        if (MessageBox.Show(this, "Забыть ключ на этом ПК? Для отзыва на сервере откройте «Устройства» в Web.",
            "Relay Server", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        server.Bind(null);
        BindFields();
    }

    private void OpenDevices()
    {
        if (webOrigin == null) return;
        try { Process.Start(new ProcessStartInfo(new Uri(webOrigin, "/#devices").AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            MessageBox.Show(this, "Откройте адрес сервера в браузере и выберите «Устройства».", Text);
        }
    }

    private void UpdateStatus()
    {
        if (pairing != null && code.TextLength > 0)
        {
            var seconds = Math.Max(0, (int)(deadline - DateTimeOffset.UtcNow).TotalSeconds);
            note.Text = $"Введите код в Web и подтвердите устройство. Осталось {seconds} с.\nКлюч будет защищён для текущего пользователя Windows.";
        }
        var s = server.Upload?.Status;
        bool recording = s?.Recording == true;
        bool pending = s?.Pending > 0;
        bool auto = !demo && server.Device?.AutoUpload == true;
        bool waiting = auto && s is { Recording: true, StreamOpen: false, Paused: false };
        transfer.Text = s switch
        {
            { Paused: true } => "Возобновить",
            _ when waiting => "Ожидание игры",
            { Recording: true } => auto ? "Приостановить" : "Остановить отправку",
            { Pending: > 0, Failed: true } => "Остановлено",
            { Pending: > 0 } => "Завершение…",
            _ => "Начать отправку"
        };
        transfer.Enabled = server.Device != null && !waiting && (recording || !pending);
        automatic.Enabled = server.Device != null && (auto || recording || !pending);
        sensors.Enabled = server.Device != null;
        discard.Enabled = !recording && pending;
        forget.Enabled = !recording && !pending;
        status.Text = s?.Message ?? (demo
            ? "Каждую секунду отправляются новые демо-кадры и тестовые показания датчиков. История до запуска останется на ПК."
            : "Запись всех новых кадров игры для личного архива. Включайте только для своего сервера, если передача разрешена (§ 5 SDK).");
        if (s is { Paused: true })
            status.Text = pending ? "Пауза до переподключения. " + s.Value.Message
                : "Пауза до следующего подключения к игре. Для полного отключения снимите флажок автоотправки.";
        else if (waiting && !pending)
            status.Text = "Автоотправка включена. Запись начнётся с первого кадра игры.";
        else if (auto && recording && !pending)
            status.Text = "Идёт запись. Пауза действует до переподключения к игре. Чтобы остановить запись, снимите флажок автоотправки.";
        else if (auto && !recording && !pending && s?.Failed != true)
            status.Text = "Запись остановлена. Запустите её вручную или заново подключите Relay к игре.";
        counters.Text = s is { } value ?
            $"В очереди {value.Pending}   ·   Подтверждено {value.Confirmed}   ·   Пропущено замеров {value.SkippedTicks}" :
            demo ? $"Буфер на {DemoUpload.Capacity} замеров · передача выключена" :
            $"До {UploadQueue.Capacity} пакетов / {GameUpload.BufferMiB} МиБ в памяти · передача выключена";
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            timer.Dispose();
            pairing?.Cancel();
        }
        base.Dispose(disposing);
    }
}
