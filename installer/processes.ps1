# Finds programs running from the installed folder, and stops them only after the user agreed in the installer.
# Rules learned in Video Descriptor:
# - Only executables inside the folder count. An editor or a browser that opened a file from it is not ours.
# - The browser that started the installer may itself be started by the program, so ancestors are not skipped.
# - What gets stopped is exactly what the user saw: same id, path and start time.
# Exit codes: 0 nothing runs, 64 something runs.
param([Parameter(Mandatory)][string]$Root, [Parameter(Mandatory)][string]$Snapshot, [switch]$Stop)
$ErrorActionPreference = 'Stop'
$prefix = [IO.Path]::GetFullPath($Root).TrimEnd('\') + '\'

function Find-Running {
    foreach ($process in Get-Process) {
        try { $path = $process.Path; $started = $process.StartTime.Ticks } catch { continue } # Belongs to Windows or is gone.
        if (-not $path -or -not $path.StartsWith($prefix, 'OrdinalIgnoreCase')) { continue }
        if ($process.ProcessName -match '^unins\d+$') { continue } # The uninstaller that is asking.
        [pscustomobject]@{ Process = $process; Line = '{0}|{1}|{2}' -f $process.Id, $started, $path }
    }
}

$running = @(Find-Running)
if ($Stop) {
    $seen = @(Get-Content -LiteralPath $Snapshot -Encoding UTF8)
    if ($running | Where-Object { $seen -notcontains $_.Line }) { exit 64 } # Something new: ask again.
    # The program saves the call and exits on its exit event; its helper process then exits by itself.
    # Before 0.12.2 there was no such event, and closing the main window did the same.
    $asked = $false
    foreach ($name in 'Local\HandySteno-exit', 'Local\HandySteno-demo-exit') {
        try { $exit = [Threading.EventWaitHandle]::OpenExisting($name); [void]$exit.Set(); $exit.Dispose(); $asked = $true } catch { }
    }
    if (-not $asked) { foreach ($item in $running) { [void]$item.Process.CloseMainWindow() } }
    $deadline = (Get-Date).AddSeconds(60)
    while (@(Find-Running).Count -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 300 }
    foreach ($item in @(Find-Running | Where-Object { $seen -contains $_.Line })) {
        try { $item.Process.Kill(); [void]$item.Process.WaitForExit(10000) } catch { }
    }
    $running = @(Find-Running)
}
[IO.File]::WriteAllLines($Snapshot, [string[]]@($running | ForEach-Object { $_.Line }))
[IO.File]::WriteAllLines("$Snapshot.names", [string[]]@($running | ForEach-Object { "$($_.Process.ProcessName) (PID $($_.Process.Id))" }))
if ($running.Count) { exit 64 }
exit 0
