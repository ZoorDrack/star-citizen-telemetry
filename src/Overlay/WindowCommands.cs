using System.Runtime.InteropServices;
using System.Security;

namespace Relay;

internal sealed partial class OverlayWindow
{
    private const int WmHotkey = 0x0312, ExStyle = -20;
    private const long Transparent = 0x20, NoActivate = 0x08000000;
    private const uint CtrlAltNoRepeat = 0x4003;
    private readonly Dictionary<Keys, bool> shortcuts = [];
    private static readonly string RelayPath = Environment.ProcessPath ?? Application.ExecutablePath;
    private readonly AutoStart autoStart = new(RelayPath);
    private readonly ElevatedStart elevatedStart = new(RelayPath);

    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(nint handle, int id, uint modifiers, uint key);
    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(nint handle, int id);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetStyle(nint handle, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetStyle(nint handle, int index, nint value);
    [DllImport("user32.dll")]
    private static extern nint GetLastActivePopup(nint handle);
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint handle);

    internal void ShowExisting()
    {
        if (Disposing || IsDisposed) return;
        if (locked) SetLocked(false);
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        FitPanel();
        if (!Visible) Show();
        if (!configuring) BringToFront();
        // A modal connection, recovery or file dialog takes precedence over its owner.
        SetForegroundWindow(configuring ? GetLastActivePopup(Handle) : Handle);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        foreach (var k in new[] { Keys.O, Keys.M, Keys.H })
            shortcuts[k] = RegisterHotKey(Handle, (int)k, CtrlAltNoRepeat, (uint)k);
        if (locked) ApplyMouseMode();
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        foreach (var pair in shortcuts)
            if (pair.Value) UnregisterHotKey(Handle, (int)pair.Key);
        base.OnHandleDestroyed(e);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmHotkey && !configuring)
        {
            switch ((Keys)m.WParam.ToInt32())
            {
                case Keys.O: SetLocked(!locked); break;
                case Keys.M: ToggleCompact(); break;
                case Keys.H: Visible = !Visible; break;
            }
            return;
        }
        base.WndProc(ref m);
    }

    private void ApplyOpacity()
    {
        // WinForms enables WS_EX_LAYERED below 100%, required for mouse pass-through.
        Opacity = Math.Min(locked ? .99 : 1, prefs.Opacity / 100d);
    }

    private void ApplyMouseMode()
    {
        ApplyOpacity();
        long style = GetStyle(Handle, ExStyle);
        long bits = Transparent | NoActivate;
        SetStyle(Handle, ExStyle, (nint)(locked ? style | bits : style & ~bits));
    }

    private void SetLocked(bool value)
    {
        if (value && !shortcuts.GetValueOrDefault(Keys.O))
        {
            MessageBox.Show("Ctrl+Alt+O занято другим приложением. Освободите сочетание и перезапустите Relay.", "Relay");
            return;
        }
        locked = value;
        Capture = false;
        hover = ControlId.None;
        if (locked) history.GoLive();
        ApplyMouseMode();
        Invalidate();
    }

    private void ToggleCompact()
    {
        prefs.Compact = !prefs.Compact;
        if (prefs.Compact) history.GoLive();
        FitPanel();
    }

    private ToolStripMenuItem AutoStartItem()
    {
        var item = new ToolStripMenuItem("Автозапуск с Windows") { Enabled = !configuring };
        item.DropDownItems.Add("Проверка…");
        item.DropDownOpening += (_, _) =>
        {
            while (item.DropDownItems.Count > 0) item.DropDownItems[0].Dispose();
            try
            {
                bool normal = autoStart.Enabled;
                var scheduled = elevatedStart.Read();
                void Option(string caption, bool selected, StartupMode mode)
                {
                    var choice = new ToolStripMenuItem(caption) { Checked = selected };
                    choice.Click += (_, _) => SetStartup(mode);
                    item.DropDownItems.Add(choice);
                }
                Option("Выключен", !normal && scheduled == ElevatedStart.State.Missing, StartupMode.Off);
                Option("Обычный", normal, StartupMode.Normal);
                Option("С правами администратора…", scheduled == ElevatedStart.State.Active, StartupMode.Elevated);
                if (scheduled == ElevatedStart.State.NeedsUpdate)
                    item.DropDownItems.Add("Задание отключено или путь изменился").Enabled = false;
                else if (normal && autoStart.RequiresElevation)
                    item.DropDownItems.Add("Обычный запуск может блокироваться Windows").Enabled = false;
                item.DropDownItems.Add(ElevatedStart.IsAdministrator
                    ? "Сейчас Relay запущен с правами администратора"
                    : "Сейчас Relay работает без повышения прав").Enabled = false;
            }
            catch (Exception e) when (StartupError(e))
            {
                item.DropDownItems.Add("Не удалось проверить автозапуск…", null, (_, _) =>
                    MessageBox.Show(this, e.Message, "Relay", MessageBoxButtons.OK, MessageBoxIcon.Warning));
            }
        };
        return item;
    }

    private enum StartupMode { Off, Normal, Elevated }

    private static bool StartupError(Exception e) => e is IOException or UnauthorizedAccessException or
        SecurityException or COMException or InvalidOperationException or
        Microsoft.CSharp.RuntimeBinder.RuntimeBinderException;

    private void SetStartup(StartupMode mode)
    {
        try
        {
            if (mode == StartupMode.Elevated)
            {
                if (MessageBox.Show(this, "Запускать весь Relay с правами администратора при вашем входе в Windows? " +
                    "Это может открыть доступ к температуре ЦП. Задание заменит обычный автозапуск.\n\n" +
                    $"{RelayPath}\n\nХраните файл в защищённой папке, где его могут заменить только администраторы, " +
                    "например в Program Files. Пароль Windows не сохраняется.",
                    "Relay · Планировщик заданий", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
                elevatedStart.Set(true);
                if (elevatedStart.Read() != ElevatedStart.State.Active)
                    throw new InvalidOperationException("Проверьте задание Relay в Планировщике Windows.");
                autoStart.Enabled = false;
            }
            else
            {
                if (mode == StartupMode.Normal && autoStart.RequiresElevation)
                    throw new InvalidOperationException("Снимите флажок «Запускать эту программу от имени администратора» " +
                        "в свойствах Relay.exe на вкладке «Совместимость» или выберите режим с правами администратора.");
                if (elevatedStart.Read() != ElevatedStart.State.Missing) elevatedStart.Set(false);
                autoStart.Enabled = mode == StartupMode.Normal;
            }
        }
        catch (Exception e) when (StartupError(e))
        {
            MessageBox.Show(this, $"Не удалось изменить настройку автозапуска.\n{e.Message}", "Relay",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void BuildMenu()
    {
        while (menu.Items.Count > 0) menu.Items[0].Dispose();
        void Item(string text, Action run, bool check = false, Keys? shortcut = null)
        {
            var item = new ToolStripMenuItem(text) { Checked = check, Enabled = !configuring };
            if (shortcut.HasValue && shortcuts.GetValueOrDefault(shortcut.Value))
                item.ShortcutKeyDisplayString = "Ctrl+Alt+" + shortcut;
            item.Click += (_, _) => run();
            menu.Items.Add(item);
        }

        void Options(string text, int[] choices, int current, Action<int> set, string unit = "%")
        {
            var item = new ToolStripMenuItem(text) { Enabled = !configuring };
            foreach (int value in choices)
            {
                var option = new ToolStripMenuItem($"{value}{unit}") { Checked = value == current };
                option.Click += (_, _) => set(value);
                item.DropDownItems.Add(option);
            }
            menu.Items.Add(item);
        }

        Item("Подключение к игре…", () => { Show(); Configure(); });
        Item(server.MenuText, ConfigureServer);
        menu.Items.Add(ExportMenu());
        if (prefs.ProtectedKey != null)
            Item("Забыть сохранённую фразу", () => { prefs.Remember(null); prefs.Save(); });
        menu.Items.Add(new ToolStripSeparator());
        Item("Компактный вид", ToggleCompact, prefs.Compact, Keys.M);
        Item("Пропускать клики в игру", () => SetLocked(!locked), locked, Keys.O);
        Item(Visible ? "Скрыть оверлей" : "Показать оверлей", () => Visible = !Visible, false, Keys.H);
        Options("Масштаб", [75, 90, 100, 110, 125, 150, 175, 200], prefs.Zoom, v => { prefs.Zoom = v; FitPanel(); });
        Options("Непрозрачность", [50, 65, 75, 85, 95, 100], prefs.Opacity, v => { prefs.Opacity = v; ApplyOpacity(); });
        Options("Порог FPS", Preferences.FpsThresholds, prefs.FpsThreshold,
            v => { prefs.FpsThreshold = v; Invalidate(); }, " FPS");
        Options("Порог SRV", Preferences.SrvThresholds, prefs.SrvThreshold,
            v => { prefs.SrvThreshold = v; Invalidate(); }, " SRV");
        Item("Вернуть окно на основной экран", () => { Location = new(24, 24); FitPanel(); Show(); });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(AutoStartItem());
        Item("Выход", Close);
    }
}
