param([Parameter(Mandatory)][string]$Executable)
$ErrorActionPreference = 'Stop'

# Relay is a tool window and does not have a taskbar button. Locate the
# visible window by title and check ownership before testing the hotkey.
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class RelayWindow {
    [StructLayout(LayoutKind.Sequential)]
    public struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll", CharSet=CharSet.Unicode)]
    private static extern IntPtr FindWindow(string className, string title);
    public static IntPtr FindRelay() => FindWindow(null, "Relay");
    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr handle, out uint pid);
    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr handle);
    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr handle, out Rect rect);
    [DllImport("user32.dll")]
    public static extern bool PostMessage(IntPtr handle, uint message, IntPtr wp, IntPtr lp);
}
'@

function Get-RelayHeight([IntPtr] $Handle) {
    $bounds = [RelayWindow+Rect]::new()
    if (![RelayWindow]::GetWindowRect($Handle, [ref]$bounds)) { throw 'Window not found' }
    return $bounds.Bottom - $bounds.Top
}

$timePath = Join-Path $env:LOCALAPPDATA 'Relay\playtime.json'
$before = if (Test-Path $timePath) { Get-Content -Raw -LiteralPath $timePath }
$process = Start-Process $Executable -ArgumentList '--demo' -PassThru
try {
    if (!$process.WaitForInputIdle(30000)) { throw 'Window failed to initialize' }
    Start-Sleep -Seconds 4
    $handle = [RelayWindow]::FindRelay()
    [uint32]$owner = 0
    [void][RelayWindow]::GetWindowThreadProcessId($handle, [ref]$owner)
    if ($owner -ne $process.Id -or ![RelayWindow]::IsWindowVisible($handle)) {
        throw 'Relay has no visible overlay'
    }
    $height = Get-RelayHeight $handle
    # WM_HOTKEY, shortcut id M
    [void][RelayWindow]::PostMessage($handle, 0x0312, 77, 0)
    Start-Sleep -Seconds 1
    $compact = Get-RelayHeight $handle
    if ($compact -ge $height -or $compact -le 0) { throw 'Compact mode did not resize the overlay' }
    Write-Output "Relay switched from $height to $compact px"
    # WM_CLOSE, verify normal WinForms shutdown
    [void][RelayWindow]::PostMessage($handle, 0x0010, 0, 0)
    if (!$process.WaitForExit(10000) -or $process.ExitCode -ne 0) { throw 'Relay failed to exit cleanly' }
    $after = if (Test-Path $timePath) { Get-Content -Raw -LiteralPath $timePath }
    if ($before -cne $after) { throw 'Demo changed the real playtime counter' }
} finally {
    if (!$process.HasExited) { $process.Kill() }
}
