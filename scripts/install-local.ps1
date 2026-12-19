# Puts the working copy over the user's Стенограф so it can be tried at once. Recordings, settings and models stay.
# Default (fast, under a minute): rebuilds the window, replaces app\ and core\*.py, starts the program again.
# -Full: builds a trial installer and installs it silently, as an update does: for changes of libraries, models or the installer.
# -SkipBuild with -Full: installs the last dist\ installer again.
param([switch]$Full, [switch]$SkipBuild)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$key = Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*', 'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*' -ErrorAction SilentlyContinue |
    Where-Object { $_.DisplayName -eq 'Стенограф' } | Select-Object -First 1
if (-not $key -or -not $key.InstallLocation) { throw 'Стенограф не установлен: сначала поставьте выпуск с GitHub.' }
$target = $key.InstallLocation.TrimEnd('\')
$exe = "$target\app\HandySteno.exe"
$watch = [Diagnostics.Stopwatch]::StartNew()
# No shared build nodes: ones left by sandboxed helpers cannot write to obj\.
$env:MSBUILDDISABLENODEREUSE = 1
$env:DOTNET_CLI_USE_MSBUILD_SERVER = 0
$env:UseSharedCompilation = 'false'

function Stop-Steno {
    $running = @(Get-Process HandySteno -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$target\*" })
    if (-not $running) { return }
    Write-Host 'Стенограф работает: прошу его сохраниться и выйти...'
    # 0.12.2 and later save the call and exit on this event; older ones close by their window.
    try { $exit = [Threading.EventWaitHandle]::OpenExisting('Local\HandySteno-exit'); [void]$exit.Set(); $exit.Dispose() }
    catch { $running | ForEach-Object { [void]$_.CloseMainWindow() } }
    foreach ($process in $running) {
        if (-not $process.WaitForExit(60000)) { throw 'Стенограф не закрылся за минуту. Выйдите через меню у часов и повторите.' }
    }
    # The core is a child process; it exits after saving.
    $deadline = (Get-Date).AddSeconds(30)
    while ((Get-Process python -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$target\*" }) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 300 }
}

if ($Full) {
    if (-not $SkipBuild) {
        & powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$root\package.ps1" -Trial
        if ($LASTEXITCODE) { throw 'Сборка установщика не удалась.' }
    }
    $setup = Get-ChildItem "$root\dist" -Filter 'HandySteno-*-setup.exe' | Sort-Object LastWriteTime | Select-Object -Last 1
    if (-not $setup) { throw 'В dist\ нет установщика.' }
    Stop-Steno
    Write-Host "Ставлю $($setup.Name)..."
    $code = (Start-Process $setup.FullName -PassThru -Wait -ArgumentList '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/SP-',
        '/RELAUNCH=1', "/DIR=`"$target`"", "/LOG=`"$root\dist\install-local.log`"").ExitCode
    if ($code) { throw "Установщик вернул $code. Журнал: dist\install-local.log" }
}
else {
    $version = ([xml](Get-Content "$root\overlay\Directory.Build.props")).Project.PropertyGroup.VersionPrefix
    $out = "$root\dist\local-app"
    # Built while the program still runs: it is closed only for the copy.
    dotnet publish "$root\overlay\HandySteno.Overlay" -c Release -r win-x64 --self-contained -o $out -nologo -v q `
        "-p:InformationalVersion=$version" -nodeReuse:false | Out-Host
    if ($LASTEXITCODE) { throw 'Сборка окна не удалась.' }
    Stop-Steno
    # Only changed files; report-hub.json of the installed build stays.
    robocopy $out "$target\app" /E /XO /XF report-hub.json /NFL /NDL /NJH /NJS /NP | Out-Host
    if ($LASTEXITCODE -ge 8) { throw 'Не удалось скопировать окно.' }
    Push-Location $root
    try { git ls-files --cached --others --exclude-standard 'core/*.py' | Where-Object { $_ -notmatch '/test_' } | Copy-Item -Destination "$target\core" }
    finally { Pop-Location }
    # The installer compiles core with unchecked hashes: old bytecode would run instead of the new files.
    Remove-Item "$target\core\__pycache__" -Recurse -Force -ErrorAction SilentlyContinue
    Start-Process $exe
}
$shown = [Diagnostics.FileVersionInfo]::GetVersionInfo($exe).ProductVersion
Write-Host ("Готово за {0:0} с: {1}, программа запускается." -f $watch.Elapsed.TotalSeconds, $shown)
