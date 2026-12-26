using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Relay;

internal sealed class Preferences
{
    internal static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Relay");
    private static readonly string FileName = Path.Combine(Folder, "preferences.json");
    internal static readonly int[] FpsThresholds = [25, 30, 35, 40, 45, 50, 55, 60, 65, 70, 75];
    internal static readonly int[] SrvThresholds = [3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14];

    public int Port { get; set; } = Telemetry.DefaultPort;
    public string? ProtectedDevice { get; set; }
    public string? ProtectedKey { get; set; }
    public int Zoom { get; set; } = 100;
    public int Opacity { get; set; } = 95;
    public int FpsThreshold { get; set; } = PanelRenderer.DefaultFpsThreshold;
    public int SrvThreshold { get; set; } = PanelRenderer.DefaultSrvThreshold;
    public bool Compact { get; set; }
    public int Left { get; set; } = 24;
    public int Top { get; set; } = 24;

    public static Preferences Load()
    {
        try
        {
            var p = JsonSerializer.Deserialize<Preferences>(File.ReadAllText(FileName)) ?? new();
            p.Zoom = Math.Clamp(p.Zoom, 75, 200);
            p.Opacity = Math.Clamp(p.Opacity, 50, 100);
            if (!FpsThresholds.Contains(p.FpsThreshold)) p.FpsThreshold = PanelRenderer.DefaultFpsThreshold;
            if (!SrvThresholds.Contains(p.SrvThreshold)) p.SrvThreshold = PanelRenderer.DefaultSrvThreshold;
            if (p.Port is < 1024 or > 65535) p.Port = Telemetry.DefaultPort;
            return p;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return new();
        }
    }

    public string LoadKey()
    {
        if (string.IsNullOrEmpty(ProtectedKey)) return "";
        try
        {
            var bytes = ProtectedData.Unprotect(Convert.FromBase64String(ProtectedKey), null,
                DataProtectionScope.CurrentUser);
            return Encoding.ASCII.GetString(bytes);
        }
        catch (Exception e) when (e is FormatException or CryptographicException)
        {
            return "";
        }
    }

    public void Remember(string? key)
    {
        ProtectedKey = null;
        if (key == null) return;
        try
        {
            ProtectedKey = Convert.ToBase64String(ProtectedData.Protect(Encoding.ASCII.GetBytes(key),
                null, DataProtectionScope.CurrentUser));
        }
        catch (CryptographicException)
        {
            MessageBox.Show("Windows не удалось защитить фразу. Она останется только в памяти.", "Relay");
        }
    }

    // Bind the origin, identifier, key and both upload choices together. Plain-text
    // edits cannot redirect a credential or enable automatic uploads.
    private static readonly byte[] DevicePurpose = "Relay.ServerDevice.v1"u8.ToArray();

    public ServerDevice? LoadDevice()
    {
        if (string.IsNullOrEmpty(ProtectedDevice)) return null;
        try
        {
            var bytes = ProtectedData.Unprotect(Convert.FromBase64String(ProtectedDevice), DevicePurpose,
                DataProtectionScope.CurrentUser);
            try
            {
                var device = JsonSerializer.Deserialize<ServerDevice>(bytes);
                return device?.Valid == true ? device : null;
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        catch (Exception e) when (e is FormatException or CryptographicException or JsonException)
        {
            return null;
        }
    }

    public void RememberDevice(ServerDevice? device)
    {
        ProtectedDevice = null;
        if (device != null)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(device);
            try
            {
                ProtectedDevice = Convert.ToBase64String(ProtectedData.Protect(bytes, DevicePurpose,
                    DataProtectionScope.CurrentUser));
            }
            catch (CryptographicException)
            {
                MessageBox.Show("Не удалось защитить ключ. Привязка сохранится только до выхода.", "Relay");
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        Save(deviceChanged: true);
    }

    public void Save(bool deviceChanged = false)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(FileName + ".tmp", JsonSerializer.Serialize(this));
            File.Move(FileName + ".tmp", FileName, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            var warning = deviceChanged
                ? "\nПри следующем запуске могут действовать прежняя привязка и настройки автоотправки. Для блокировки отзовите доступ в Web."
                : "";
            MessageBox.Show("Не удалось сохранить изменения в " + FileName + warning, "Relay");
        }
    }
}
