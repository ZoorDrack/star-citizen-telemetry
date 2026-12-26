param([Parameter(Mandatory)][string]$Executable)
$ErrorActionPreference = 'Stop'

dotnet run --project "$PSScriptRoot/WinForms/Relay.DialogSmoke.csproj" -c Release --no-restore
if ($LASTEXITCODE -ne 0) { throw 'Relay Server dialog contrast check failed' }

# Relay is a tool window and does not have a taskbar button. Locate the
# visible window by title and check ownership before testing its controls.
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class RelayWindow {
    [StructLayout(LayoutKind.Sequential)]
    public struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll", CharSet=CharSet.Unicode)]
    private static extern IntPtr FindWindow(string className, string title);
    public static IntPtr FindRelay() => FindWindow(null, "Relay");
    public static IntPtr FindServer() => FindWindow(null, "Relay Server");
    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr handle, out uint pid);
    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr handle);
    [DllImport("user32.dll")]
    public static extern bool IsWindowEnabled(IntPtr handle);
    [DllImport("user32.dll")]
    public static extern bool GetClientRect(IntPtr handle, out Rect rect);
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

function Invoke-RelayHeaderClick([IntPtr] $Handle, [int] $X) {
    $bounds = [RelayWindow+Rect]::new()
    if (![RelayWindow]::GetClientRect($Handle, [ref]$bounds)) { throw 'Window not found' }
    $scale = $bounds.Right / 456.0
    $point = ([int](15 * $scale) -shl 16) -bor [int]($X * $scale)
    # WM_LBUTTONDOWN / WM_LBUTTONUP, addressed only to the test window.
    if (![RelayWindow]::PostMessage($Handle, 0x0201, 1, $point) -or
        ![RelayWindow]::PostMessage($Handle, 0x0202, 0, $point)) { throw 'Header click failed' }
    Start-Sleep -Milliseconds 500
}

$timePath = Join-Path $env:LOCALAPPDATA 'Relay\playtime.json'
$before = if (Test-Path $timePath) { Get-Content -Raw -LiteralPath $timePath }
$process = Start-Process $Executable -ArgumentList '--demo-server' -PassThru
try {
    if (!$process.WaitForInputIdle(30000)) { throw 'Window failed to initialize' }
    Start-Sleep -Seconds 4
    $handle = [RelayWindow]::FindRelay()
    [uint32]$owner = 0
    [void][RelayWindow]::GetWindowThreadProcessId($handle, [ref]$owner)
    if ($owner -ne $process.Id -or ![RelayWindow]::IsWindowVisible($handle)) {
        throw 'Relay has no visible overlay'
    }
    $dialog = [RelayWindow]::FindServer()
    [void][RelayWindow]::GetWindowThreadProcessId($dialog, [ref]$owner)
    if ($owner -ne $process.Id -or ![RelayWindow]::IsWindowVisible($dialog) -or [RelayWindow]::IsWindowEnabled($handle)) {
        throw 'The demo did not open the Relay Server dialog'
    }
    [void][RelayWindow]::PostMessage($dialog, 0x0010, 0, 0)
    for ($i = 0; $i -lt 50 -and ![RelayWindow]::IsWindowEnabled($handle); $i++) {
        Start-Sleep -Milliseconds 100
    }
    if (![RelayWindow]::IsWindowEnabled($handle)) { throw 'Server dialog did not return to demo' }
    Write-Output 'Relay Server dialog opened and closed'
    $height = Get-RelayHeight $handle
    Invoke-RelayHeaderClick $handle 135
    if (![RelayWindow]::IsWindowEnabled($handle) -or (Get-RelayHeight $handle) -ne $height) {
        throw 'Status click opened a dialog or changed the view'
    }
    # WM_HOTKEY, shortcut id M
    [void][RelayWindow]::PostMessage($handle, 0x0312, 77, 0)
    Start-Sleep -Seconds 1
    $compact = Get-RelayHeight $handle
    if ($compact -ge $height -or $compact -le 0) { throw 'Compact mode did not resize the overlay' }

    # Hide the demo and relaunch without --demo. The same compact window must
    # return without a fresh connection dialog. Check that the listener stays active.
    foreach ($attempt in 1..2) {
        [void][RelayWindow]::PostMessage($handle, 0x0312, 72, 0)
        Start-Sleep -Milliseconds 500
        if ([RelayWindow]::IsWindowVisible($handle)) { throw 'Hide shortcut failed' }
        $second = Start-Process $Executable -PassThru
        try {
            if (!$second.WaitForExit(15000) -or $second.ExitCode -ne 0) { throw 'Second launch did not exit cleanly' }
        } finally {
            if (!$second.HasExited) { $second.Kill() }
            $second.Dispose()
        }
        for ($i = 0; $i -lt 50 -and ![RelayWindow]::IsWindowVisible($handle); $i++) {
            Start-Sleep -Milliseconds 100
        }
        if ($process.HasExited -or ![RelayWindow]::IsWindowVisible($handle) -or
            ![RelayWindow]::IsWindowEnabled($handle) -or (Get-RelayHeight $handle) -ne $compact) {
            throw 'Relaunch did not restore the original compact overlay'
        }
        Write-Output "Relaunch $attempt restored original Relay PID $($process.Id)"
    }

    Invoke-RelayHeaderClick $handle 405
    if ((Get-RelayHeight $handle) -ne $height) { throw 'Header arrow did not restore the full view' }
    Write-Output "Relay ignored the status click and switched from $height to $compact px and back"
    # WM_CLOSE, verify normal WinForms shutdown
    [void][RelayWindow]::PostMessage($handle, 0x0010, 0, 0)
    if (!$process.WaitForExit(10000) -or $process.ExitCode -ne 0) { throw 'Relay failed to exit cleanly' }
    $after = if (Test-Path $timePath) { Get-Content -Raw -LiteralPath $timePath }
    if ($before -cne $after) { throw 'Demo changed the real playtime counter' }
} finally {
    if (!$process.HasExited) { $process.Kill() }
}
