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
            if (!OperatingSystem.IsWindows()) Skip = "Requires Windows.";
        }
    }

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public void ElevatedLogonUsesInteractiveUserAndExactExecutable()
    {
        const string executable = @"C:\Program Files\Телеметрия\Relay.exe";
        var startup = new ElevatedStart(executable);
        string sid = ElevatedStart.CurrentSid();
        dynamic scheduler = ElevatedStart.Connect();
        object definition = startup.Definition((object)scheduler, sid);
        dynamic task = definition;
        Assert.True(startup.Matches(definition));
        Assert.False(new ElevatedStart(@"D:\Other\Relay.exe").Matches(definition));
        Assert.Equal(Path.GetDirectoryName(executable), (string)task.Actions[1].WorkingDirectory);
        Assert.False((bool)task.Settings.DisallowStartIfOnBatteries);
        Assert.False((bool)task.Settings.StopIfGoingOnBatteries);
        Assert.Equal("PT0S", (string)task.Settings.ExecutionTimeLimit);
        // TASK_VALIDATE_ONLY checks the definition without installing a logon task.
        dynamic folder = scheduler.GetFolder(@"\");
        folder.RegisterTaskDefinition($"Relay-Test-{Guid.NewGuid():N}", definition, 1, sid, null, 3, null);
        task.Triggers[1].Enabled = false;
        Assert.False(startup.Matches(definition));
        task.Triggers[1].Enabled = true;
        task.Triggers[1].UserId = "S-1-5-18";
        Assert.False(startup.Matches(definition));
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
