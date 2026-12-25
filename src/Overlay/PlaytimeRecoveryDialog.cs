namespace Relay;

internal sealed class PlaytimeRecoveryDialog : Form
{
    private readonly TextBox duration = new();
    private readonly Label hint = new();
    private TimeSpan? imported;
    public TimeSpan Total { get; private set; }

    public PlaytimeRecoveryDialog()
    {
        SuspendLayout();
        Text = "Relay  ·  Восстановление игрового времени";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new(504, 292);
        MaximizeBox = MinimizeBox = false;
        TopMost = true;
        BackColor = Color.FromArgb(8, 16, 25);
        ForeColor = Color.WhiteSmoke;
        Font = new("Segoe UI", 10);
        var accent = Color.FromArgb(255, 155, 83);
        var panel = Color.FromArgb(31, 47, 64);

        var title = new Label { Text = "Файл игрового времени повреждён", ForeColor = accent, Font = new(Font, FontStyle.Bold) };
        title.SetBounds(24, 18, 456, 26);
        var info = new Label
        {
            Text = "Читаемой копии нет. Введите прежнее значение «Всего в игре» или выберите экспорт Relay. Повреждённые файлы сохранятся отдельно."
        };
        info.SetBounds(24, 50, 456, 66);
        duration.SetBounds(24, 123, 236, 30);
        duration.BackColor = panel;
        duration.ForeColor = ForeColor;
        duration.PlaceholderText = "ЧЧ:ММ:СС";
        duration.MaxLength = 12;
        duration.TextChanged += (_, _) => { imported = null; hint.Text = ""; };
        hint.SetBounds(24, 164, 456, 52);
        hint.ForeColor = accent;
        hint.Text = "Число часов может превышать 24. При отмене запись времени будет отключена до перезапуска Relay.";
        Controls.AddRange([title, info, duration, hint]);

        Button AddButton(string label, int x, int y, int width, bool primary = false)
        {
            var button = new Button
            {
                Text = label,
                FlatStyle = FlatStyle.Flat,
                Cursor = Cursors.Hand,
                BackColor = primary ? accent : panel,
                ForeColor = primary ? BackColor : ForeColor
            };
            button.FlatAppearance.BorderSize = 0;
            button.SetBounds(x, y, width, 38);
            Controls.Add(button);
            return button;
        }

        AddButton("Загрузить из CSV…", 272, 118, 208).Click += async (_, _) => await LoadCsvAsync();
        AddButton("Начать с нуля", 24, 230, 150).Click += (_, _) =>
        {
            if (MessageBox.Show(this, "Начать отсчёт с нуля? Повреждённые файлы останутся в папке Relay.",
                "Relay", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes)
                DialogResult = DialogResult.OK;
        };
        var cancel = AddButton("Отмена", 186, 230, 116);
        cancel.DialogResult = DialogResult.Cancel;
        CancelButton = cancel;
        var restore = AddButton("Восстановить", 314, 230, 166, true);
        restore.Click += (_, _) =>
        {
            if (imported.HasValue) Total = imported.Value;
            else if (Playtime.TryParse(duration.Text, out var manual) && manual > TimeSpan.Zero) Total = manual;
            else
            {
                hint.Text = "Укажите время больше нуля в формате ЧЧ:ММ:СС, например 128:04:09.";
                duration.Focus();
                return;
            }
            DialogResult = DialogResult.OK;
        };
        AcceptButton = restore;
        ResumeLayout(true);
    }

    private async Task LoadCsvAsync()
    {
        using var picker = new OpenFileDialog { Title = "Экспорт Relay", Filter = "CSV (*.csv)|*.csv", RestoreDirectory = true };
        if (picker.ShowDialog(this) != DialogResult.OK) return;
        string path = picker.FileName;
        Enabled = false;
        UseWaitCursor = true;
        try
        {
            var value = await Task.Run(() => TelemetryCsv.ReadPlaytime(path));
            if (IsDisposed) return;
            if (value is not TimeSpan time)
            {
                hint.Text = "В CSV нет игрового времени. Выберите экспорт из игры, записи деморежима пропускаются.";
                return;
            }
            duration.Text = Playtime.Format(time);
            imported = time;
            hint.Text = "Найдена наибольшая сумма из CSV. Время после экспорта в неё не входит. Проверьте значение перед восстановлением.";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (!IsDisposed) hint.Text = "Не удалось открыть CSV. Проверьте файл и права на чтение.";
        }
        finally
        {
            if (!IsDisposed) { Enabled = true; UseWaitCursor = false; }
        }
    }
}
