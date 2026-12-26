namespace Relay;

internal static class DialogSmoke
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        foreach (bool paired in new[] { false, true })
        {
            using var link = new ServerLink(paired ? new ServerDevice
            {
                Origin = "https://relay.example.test", Name = "Test", Id = Guid.NewGuid(),
                Token = "rld_" + new string('a', 64)
            } : null, _ => { });
            using var dialog = new ServerDialog(link, new GameCapture());
            var boxes = dialog.Controls.OfType<CheckBox>().ToArray();
            if (boxes.Length != 2) throw new Exception("Missing game settings");
            foreach (var box in boxes) CheckText(box, paired);
            var buttons = dialog.Controls.OfType<Button>();
            CheckText(buttons.Single(b => b.Text == "Начать отправку"), paired);
            CheckText(buttons.Single(b => b.Text == "Очистить очередь"), false);
        }
    }

    // Sample the rendered text, not ForeColor. Windows may substitute a system
    // colour when a control is disabled. Skip the checkbox glyph and borders.
    private static void CheckText(Control control, bool enabled)
    {
        if (control.Enabled != enabled) throw new Exception($"Unexpected state for {control.Text}");
        using var bitmap = new Bitmap(control.Width, control.Height);
        control.DrawToBitmap(bitmap, control.ClientRectangle);
        int left = control is CheckBox ? control.Width / 8 : 6;
        double background = Luminance(bitmap.GetPixel(left, 4));
        int readable = 0;
        for (int y = 4; y < bitmap.Height - 4; y++)
        for (int x = left; x < bitmap.Width - 6; x++)
        {
            double ink = Luminance(bitmap.GetPixel(x, y));
            if ((Math.Max(ink, background) + .05) / (Math.Min(ink, background) + .05) >= 4.5) readable++;
        }
        if (readable < 40) throw new Exception($"Low contrast for {control.Text}, enabled={enabled}");
        Console.WriteLine($"Readable: {control.Text}, enabled={enabled}");
    }

    private static double Luminance(Color color)
    {
        static double Linear(double c) => c <= .04045 ? c / 12.92 : Math.Pow((c + .055) / 1.055, 2.4);
        return .2126 * Linear(color.R / 255d) + .7152 * Linear(color.G / 255d) + .0722 * Linear(color.B / 255d);
    }
}
