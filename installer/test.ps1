# Installs two builds in a disposable Windows environment, then removes the new one.
# Nothing is stopped except what this script started.
param([string]$SetupPath, [string]$PreviousSetup = $env:STENO_PREVIOUS_SETUP, [string]$Evidence)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$setup = if ($SetupPath) { (Get-Item -LiteralPath $SetupPath).FullName } else { (Get-Item "$root\dist\*-setup.exe").FullName }
if (-not $PreviousSetup) { $PreviousSetup = (Get-Item "$root\dist\previous\*-setup.exe").FullName }
$target = [IO.Path]::GetFileName($setup) -replace '^HandySteno-(.+)-win-x64-setup\.exe$', 'v$1'
if ($target -notmatch '^v\d+\.\d+\.\d+-build\.\d{4,}$') { throw 'Invalid installer name' }
if ([IO.Path]::GetFileName($PreviousSetup) -eq [IO.Path]::GetFileName($setup)) { throw 'Two different builds are required' }
if (Test-Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\{6E0B7A52-3C1D-4B0E-9B57-5A0C6C1E7D41}_is1') {
    throw 'The program is installed on this computer. The test would replace it.'
}
# A user name in Russian is common, so the folder has one.
$name = -join [char[]](0x41F, 0x440, 0x43E, 0x432, 0x435, 0x440, 0x43A, 0x430) + ' 1'
$work = Join-Path ([IO.Path]::GetTempPath()) ('steno-' + [guid]::NewGuid().ToString('N'))
$app = Join-Path $work $name
$snapshot = Join-Path $work 'running.txt'
$oldData = $env:LOCALAPPDATA
$env:LOCALAPPDATA = Join-Path $work 'data'
$exe = "$app\app\HandySteno.exe"
$python = "$app\runtime\python\python.exe"

function Check($condition, $what) { if (-not $condition) { throw "FAILED: $what" }; Write-Host "ok  $what" }
function Run($file, $arguments) { (Start-Process $file -ArgumentList $arguments -PassThru -Wait).ExitCode }
function Install-Previous {
    Run $PreviousSetup @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/SP-', '/NOICONS',
        "/LOG=`"$work\setup.log`"", "/DIR=`"$app`"")
}
function Guard([string[]]$more = @()) {
    Run 'powershell.exe' (@('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$root\installer\processes.ps1`"", '-Root', "`"$app`"", '-Snapshot', "`"$snapshot`"") + $more)
}

function Start-Window { Start-Process $exe '--demo' -PassThru }
function Wait-Window($process) {
    $deadline = (Get-Date).AddSeconds(40)
    do { Start-Sleep -Milliseconds 300; $process.Refresh() }
    while (($process.MainWindowHandle -eq [IntPtr]::Zero -or
        -not (Get-Process python -ErrorAction SilentlyContinue | Where-Object Path -eq $python)) -and
        -not $process.HasExited -and (Get-Date) -lt $deadline)
    Check (-not $process.HasExited -and $process.MainWindowHandle -ne [IntPtr]::Zero) 'the demo starts from the installed folder'
}

function Close-Records($process) {
    Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
    $mine = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $process.Id)
    $records = [System.Windows.Automation.AutomationElement]::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children, $mine) |
        Where-Object { $_.Current.Name -like 'Записи*' } | Select-Object -First 1
    if ($records) { $records.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close() }
    else { [void]$process.CloseMainWindow() }
}

# Since 0.12.2 closing a window only hides it; the installer asks the program to exit by its event.
function Stop-Program($process) {
    try { $exit = [Threading.EventWaitHandle]::OpenExisting('Local\HandySteno-demo-exit'); [void]$exit.Set(); $exit.Dispose(); return $true }
    catch { return $process.CloseMainWindow() }
}

function Start-Updater($old, [string]$receipt) {
    $file = Join-Path $work 'update.exe'
    Copy-Item -LiteralPath $setup -Destination $file
    $start = New-Object Diagnostics.ProcessStartInfo
    $start.FileName = "$env:WINDIR\System32\WindowsPowerShell\v1.0\powershell.exe"
    $start.Arguments = "-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File `"$PSScriptRoot\update.ps1`""
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    $start.EnvironmentVariables['STENO_UPDATE_FILE'] = $file
    $start.EnvironmentVariables['STENO_UPDATE_HASH'] = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash
    $start.EnvironmentVariables['STENO_UPDATE_ROOT'] = $app
    $start.EnvironmentVariables['STENO_UPDATE_PARENT'] = "$($old.Id)"
    $start.EnvironmentVariables['STENO_UPDATE_PARENT_EXE'] = $exe
    $start.EnvironmentVariables['STENO_UPDATE_RECEIPT'] = $receipt
    $start.EnvironmentVariables['STENO_UPDATE_TAG'] = $target
    $start.EnvironmentVariables['STENO_UPDATE_DEMO'] = '1'
    [Diagnostics.Process]::Start($start)
}

function Read-Worker($worker) {
    $line = $worker.StandardOutput.ReadLineAsync()
    if (-not $line.Wait(60000)) { throw 'The worker did not answer' }
    return $line.Result
}

New-Item -ItemType Directory $work | Out-Null
$window = $null
$worker = $null
try {
    Check ((Install-Previous) -eq 0) 'the previous build installs silently'
    Check ((Test-Path "$app\app\HandySteno.exe") -and (Test-Path "$app\core\main.py")) 'the files are in place'
    $before = [Diagnostics.FileVersionInfo]::GetVersionInfo($exe).ProductVersion
    & $python -B -c 'import av, nncf, numpy, omegaconf, onnxruntime, openvino, psutil, pyaudiowpatch, scipy, sentencepiece, soundfile, torch, torchaudio, transformers, ensurepip, venv' | Out-Host
    Check ($LASTEXITCODE -eq 0) 'every library loads from the installed folder'
    Check ((Test-Path "$app\licenses\LGPL-3.0.txt") -and (Test-Path "$app\licenses\GPL-3.0.txt")) 'licenses of FFmpeg are in place'
    New-Item -ItemType Directory "$app\recordings" | Out-Null
    'kept' | Set-Content "$app\recordings\call.txt"
    'old' | Set-Content "$app\app\old-module.dll"

    $window = Start-Window
    Wait-Window $window

    Check ((Run $setup @('/SILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/SP-', '/RELAUNCH=1', '/DEMO=1',
        "/LOG=`"$work\setup.log`"", "/DIR=`"$app`"")) -eq 7) 'a silent update refuses while the program runs'
    Check (-not $window.HasExited -and (Test-Path "$app\app\old-module.dll")) 'and changes nothing'
    Check ((Guard) -eq 64) 'the running program is found'
    Check (@(Get-Content $snapshot).Count -ge 2) 'together with its core'
    $seen = Get-Content $snapshot -Encoding UTF8
    [IO.File]::WriteAllLines($snapshot, [string[]]@($seen | Select-Object -First 1))
    Check ((Guard '-Stop') -eq 64 -and -not $window.HasExited) 'nothing is stopped when the list has changed'
    [IO.File]::WriteAllLines($snapshot, [string[]]$seen)
    Check ((Guard '-Stop') -eq 0) 'after consent everything is closed'
    Check ($window.WaitForExit(1000) -and $window.ExitCode -eq 0) 'the window closed by itself and was not killed'

    $window = Start-Window
    Wait-Window $window
    $updates = New-Item -ItemType Directory -Force "$env:LOCALAPPDATA\HandySteno\support-demo\updates"
    $digest = [Security.Cryptography.SHA256]::Create()
    try { $id = [BitConverter]::ToString($digest.ComputeHash([Text.Encoding]::UTF8.GetBytes($app.ToUpperInvariant()))).Replace('-', '') }
    finally { $digest.Dispose() }
    $receipt = Join-Path $updates.FullName "result-$id.txt"
    $worker = Start-Updater $window $receipt
    Check ((Read-Worker $worker) -eq 'READY') 'the updater verifies and holds the installer'
    $worker.StandardInput.WriteLine('GO')
    Check ((Read-Worker $worker) -eq 'GO') 'the updater records the requested build'
    $worker.StandardInput.WriteLine('EXIT')
    $worker.StandardInput.Close()
    Start-Sleep -Milliseconds 300
    Check (-not $worker.HasExited -and (Test-Path "$app\app\old-module.dll")) 'the updater waits for the exact old process'
    $oldId = $window.Id
    Check ((Stop-Program $window) -and $window.WaitForExit(30000) -and $window.ExitCode -eq 0) 'the old window exits cleanly'
    Check ($worker.WaitForExit(300000)) 'silent installation finishes'
    $deadline = (Get-Date).AddSeconds(40)
    do {
        Start-Sleep -Milliseconds 300
        $new = Get-CimInstance Win32_Process -Filter "Name='HandySteno.exe'" | Where-Object {
            $_.ExecutablePath -eq $exe -and $_.ProcessId -ne $oldId -and $_.CommandLine -match '--updated --demo'
        } | Select-Object -First 1
    } while (-not $new -and (Get-Date) -lt $deadline)
    Check ($new) 'the installer reopens the new program in demo mode'
    $window = Get-Process -Id $new.ProcessId
    Wait-Window $window
    $current = [Diagnostics.FileVersionInfo]::GetVersionInfo($exe).ProductVersion
    Check ($current -ne $before -and $current.StartsWith($target.Substring(1))) 'the new build replaced the old one'
    Check (-not (Test-Path -LiteralPath $receipt)) 'the new window consumes the update result once'
    Check (-not (Test-Path "$app\app\old-module.dll")) 'files of the old version are gone'
    # The topmost «updated» message would be the main window and ignores WM_CLOSE: close «Записи» as a person would.
    Close-Records $window
    Check (-not $window.WaitForExit(5000)) 'closing «Записи» leaves the program near the clock'
    Check ((Stop-Program $window) -and $window.WaitForExit(15000)) 'the reopened program exits when the installer asks'
    Check ((Run "$app\unins000.exe" @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART')) -eq 0) 'the uninstallation'
    $deadline = (Get-Date).AddSeconds(20)
    while ((Test-Path "$app\unins000.exe") -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 300 }
    Check (-not (Test-Path "$app\app") -and -not (Test-Path "$app\runtime")) 'the program and the downloads are removed'
    Check ((Get-Content "$app\recordings\call.txt") -eq 'kept') 'recordings stay'
}
catch {
    if ($worker -and $worker.HasExited) { $worker.StandardOutput.ReadToEnd() | Out-Host }
    if (Test-Path "$work\setup.log") { Get-Content "$work\setup.log" -Tail 25 | Out-Host }
    if (Test-Path "$env:LOCALAPPDATA\HandySteno\support-demo\events.jsonl") {
        Get-Content "$env:LOCALAPPDATA\HandySteno\support-demo\events.jsonl" -Tail 10 | Out-Host
    }
    throw
}
finally {
    if ($worker -and -not $worker.HasExited) { $worker.StandardInput.Close(); [void]$worker.WaitForExit(5000) }
    foreach ($owned in @(Get-Process HandySteno -ErrorAction SilentlyContinue | Where-Object Path -eq $exe)) {
        [void]$owned.CloseMainWindow()
        if (-not $owned.WaitForExit(15000)) { $owned.Kill() }
    }
    if (Test-Path "$app\unins000.exe") { [void](Run "$app\unins000.exe" @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART')) }
    if ($Evidence) {
        if (Test-Path "$work\setup.log") { Copy-Item -LiteralPath "$work\setup.log" -Destination $Evidence }
    }
    $env:LOCALAPPDATA = $oldData
    $prefix = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\') + '\steno-'
    if ([IO.Path]::GetFullPath($work).StartsWith($prefix, 'OrdinalIgnoreCase')) {
        Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
    }
}
