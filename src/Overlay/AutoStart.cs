using Microsoft.Win32;
using System.Runtime.Versioning;

namespace Relay;

[SupportedOSPlatform("windows")]
internal sealed class AutoStart(string executable, string registryPath = @"Software\Microsoft\Windows\CurrentVersion\Run")
{
    private const string Name = "Relay (Star Citizen)";
    private readonly string command = $"\"{executable}\"";

    public bool RequiresElevation
    {
        get
        {
            const string layers = @"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers";
            foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
            {
                using var key = hive.OpenSubKey(layers);
                if (key?.GetValue(executable) is string flags &&
                    flags.Split(' ').Contains("RUNASADMIN", StringComparer.OrdinalIgnoreCase)) return true;
            }
            return false;
        }
    }

    // Read the actual registration each time the menu opens. A portable copy
    // launched from another folder can register its new location explicitly.
    public bool Enabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(registryPath);
            return string.Equals(key?.GetValue(Name) as string, command, StringComparison.OrdinalIgnoreCase);
        }
        set
        {
            if (value)
            {
                using var key = Registry.CurrentUser.CreateSubKey(registryPath);
                key.SetValue(Name, command, RegistryValueKind.String);
            }
            else
            {
                using var key = Registry.CurrentUser.OpenSubKey(registryPath, writable: true);
                key?.DeleteValue(Name, throwOnMissingValue: false);
            }
        }
    }
}
