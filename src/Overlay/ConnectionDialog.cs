namespace Relay;

internal sealed class ConnectionDialog : Form
{
    private readonly TextBox phrase = new();
    private readonly NumericUpDown port = new();
    private readonly CheckBox remember = new();
    private readonly Label error = new();
    private static readonly Color Ink = Color.FromArgb(8, 16, 25);
    private static readonly Color Panel = Color.FromArgb(31, 47, 64);
    private static readonly Color Accent = Color.FromArgb(255, 155, 83);

    public string Key => phrase.Text;
    public int Port => (int)port.Value;
    public bool Remember => remember.Checked;

    public ConnectionDialog(string key, Preferences preferences, Link state)
    {
        SuspendLayout();
        Text = "Relay  ·  Подключение";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new(504, 422);
        MaximizeBox = MinimizeBox = false;
        TopMost = true;
        BackColor = Ink;
        ForeColor = Color.WhiteSmoke;
        Font = new("Segoe UI", 10);

        AddLabel("RELAY    /    STAR CITIZEN    +    ALPHA 5.0", 18, Accent, true);
        AddLabel("В игре откройте Options → Comms, FOIP, VR & Head Tracking.", 55);
        AddLabel("Включите Game Telemetry и Game Telemetry Debug Info.", 80);
        AddLabel("Нажмите Game Telemetry Passphrase и вставьте фразу ниже.", 105);
        AddLabel("Кодовая фраза телеметрии", 150, bold: true, width: 340);
        AddLabel("Порт", 150, bold: true, x: 384, width: 96);
        phrase.SetBounds(24, 178, 344, 28);
        phrase.BackColor = port.BackColor = Panel;
        phrase.ForeColor = port.ForeColor = Color.White;
        phrase.UseSystemPasswordChar = true;
        phrase.MaxLength = 128;
        phrase.Text = key;
        port.SetBounds(384, 178, 96, 28);
        port.Minimum = 1024;
        port.Maximum = 65535;
        port.Value = preferences.Port;
        remember.SetBounds(24, 217, 456, 26);
        remember.Text = "Запомнить фразу для моего пользователя Windows";
        remember.Checked = preferences.ProtectedKey != null;
        Controls.AddRange([phrase, port, remember]);

        error.SetBounds(24, 250, 456, 26);
        error.ForeColor = Accent;
        error.Text = state switch
        {
            Link.BadPassphrase => "Игра отклонила фразу. Скопируйте её заново.",
            Link.DebugOff => "Для статистики включите Game Telemetry Debug Info.",
            Link.Unsupported => "На этом порту нет службы телеметрии v1.",
            _ => "Локальное подключение к 127.0.0.1  ·  Только чтение"
        };
        Controls.Add(error);

        AddLabel("История остаётся в памяти до выхода. Для температуры CPU", 282);
        AddLabel("могут потребоваться PawnIO и права администратора.", 304);
        var demo = Button("Демо без игры", 24, 179, false);
        demo.Click += (_, _) => DialogResult = DialogResult.Retry;
        var connect = Button("Подключиться", 218, 262, true);
        connect.Click += (_, _) =>
        {
            if (Telemetry.ValidKey(Key)) DialogResult = DialogResult.OK;
            else { error.Text = "Проверьте фразу из игры (1–128 символов ASCII)."; phrase.Focus(); }
        };
        ResumeLayout(true);
        AcceptButton = connect;
        KeyPreview = true;
        KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) Close(); };
    }

    private void AddLabel(string text, int y, Color? color = null, bool bold = false, int x = 24, int width = 456)
    {
        var label = new Label
        {
            Text = text,
            UseMnemonic = false,
            ForeColor = color ?? Color.FromArgb(196, 211, 226),
            Font = bold ? new Font(Font, FontStyle.Bold) : Font
        };
        label.SetBounds(x, y, width, 25);
        Controls.Add(label);
    }

    private Button Button(string text, int x, int w, bool primary)
    {
        var button = new Button
        {
            Text = text,
            FlatStyle = FlatStyle.Flat,
            Cursor = Cursors.Hand,
            BackColor = primary ? Accent : Panel,
            ForeColor = primary ? Ink : ForeColor,
            Font = new Font(Font, FontStyle.Bold)
        };
        button.FlatAppearance.BorderSize = 0;
        button.SetBounds(x, 355, w, 42);
        Controls.Add(button);
        return button;
    }
}
