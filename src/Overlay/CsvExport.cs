using System.Globalization;
using System.Runtime.InteropServices;

namespace Relay;

internal sealed partial class OverlayWindow
{
    private bool exporting, closeAfterExport;

    private ToolStripMenuItem ExportMenu()
    {
        var group = new ToolStripMenuItem(exporting ? "Сохранение CSV…" : "Экспорт в CSV")
        {
            Enabled = history.Count > 0 && !configuring && !exporting
        };
        var period = history.Period switch
        {
            Period.Minute => "60 с",
            Period.TenMinutes => "10 мин",
            _ => "сеанс"
        };
        group.DropDownItems.Add("Вся история…", null, async (_, _) => await ExportCsvAsync(visibleOnly: false));
        group.DropDownItems.Add($"Интервал графика ({period})…", null, async (_, _) => await ExportCsvAsync(visibleOnly: true));
        return group;
    }

    private async Task ExportCsvAsync(bool visibleOnly)
    {
        if (exporting || configuring || history.Count == 0) return;
        var samples = history.Snapshot(visibleOnly);
        var source = samples[0].Data.Link == Link.Demo ? "Relay-demo" : "Relay";
        var scope = visibleOnly ? "chart" : "history";
        using var dialog = new SaveFileDialog
        {
            Title = $"Экспорт телеметрии · Строк данных — {samples.Length}",
            FileName = $"{source}-{scope}-{samples[^1].At:yyyyMMdd-HHmmss}.csv",
            DefaultExt = "csv",
            Filter = "CSV — разделитель «,», числа 1.23 (*.csv)|*.csv|" +
                     "CSV для Excel — разделитель «;», числа 1,23 (*.csv)|*.csv",
            FilterIndex = CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator == "," ? 2 : 1,
            OverwritePrompt = true,
            RestoreDirectory = true
        };

        exporting = true;
        try
        {
            configuring = true;
            try
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
            }
            finally { configuring = false; }

            var format = dialog.FilterIndex == 2 ? CsvFormat.DecimalComma : CsvFormat.Standard;
            string path = dialog.FileName;
            await Task.Run(() => TelemetryCsv.Save(path, samples, format));
            if (!IsDisposed && !closeAfterExport)
                tray.ShowBalloonTip(4000, "Relay — CSV сохранён",
                    $"{Path.GetFileName(path)} · Строк данных — {samples.Length}", ToolTipIcon.Info);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or ExternalException)
        {
            if (!IsDisposed)
                MessageBox.Show(this, $"Не удалось сохранить CSV.\n{e.Message}", "Relay", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            exporting = false;
            if (closeAfterExport && !IsDisposed) Close();
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (exporting && e.CloseReason == CloseReason.UserClosing)
        {
            closeAfterExport = true;
            e.Cancel = true;
        }
        base.OnFormClosing(e);
    }
}
