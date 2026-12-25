using Microsoft.Win32;
using System.Runtime.Versioning;
using Xunit;

namespace Relay.Tests;

public sealed class AutoStartTests
{
    private sealed class WindowsFactAttribute : FactAttribute
    {
        public WindowsFactAttribute()
        {
            if (!OperatingSystem.IsWindows()) Skip = "Requires the Windows registry.";
        }
    }

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public void RegistrationIsOptInQuotedAndLimitedToRelaysOwnEntry()
    {
        string path = $@"Software\Relay.Tests-{Guid.NewGuid():N}";
        const string executable = @"C:\Games and Tools\Телеметрия\Relay.exe";
        const string name = "Relay (Star Citizen)";
        var startup = new AutoStart(executable, path);
        try
        {
            Assert.False(startup.Enabled);
            Assert.Null(Registry.CurrentUser.OpenSubKey(path));
            using var key = Registry.CurrentUser.CreateSubKey(path);
            key.SetValue("Another app", "keep");
            startup.Enabled = true;
            Assert.Equal($"\"{executable}\"", key.GetValue(name));
            Assert.True(new AutoStart(executable.ToUpperInvariant(), path).Enabled);

            var moved = new AutoStart(@"D:\Games\Relay.exe", path);
            Assert.False(moved.Enabled);
            moved.Enabled = true;
            Assert.True(moved.Enabled);
            Assert.False(startup.Enabled);
            moved.Enabled = false;
            Assert.False(moved.Enabled);
            Assert.Null(key.GetValue(name));
            Assert.Equal("keep", key.GetValue("Another app"));

            key.SetValue(name, $"\"{executable}\"");
            Assert.True(startup.Enabled);
            key.DeleteValue(name);
            Assert.False(startup.Enabled);
        }
        finally { Registry.CurrentUser.DeleteSubKey(path, throwOnMissingSubKey: false); }
    }
}
