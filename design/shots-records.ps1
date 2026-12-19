# Снимает «Записи» во время выдуманного звонка: красная кнопка «Идёт звонок». Для README.
# powershell -File design/shots-records.ps1 [-Python путь\python.exe] [-Themes dark]
param([string]$Python, [string[]]$Themes = @('light', 'dark'))
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$out = Join-Path $PSScriptRoot 'screens'
# Путь виден на снимке настроек, поэтому в нём не должно быть имени пользователя.
$work = Join-Path $env:PUBLIC ('steno-' + [guid]::NewGuid().ToString('N').Substring(0, 6))
$app = Join-Path $work 'stage\app'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing
Add-Type @'
using System; using System.Runtime.InteropServices;
public static class Shot {
    [StructLayout(LayoutKind.Sequential)] public struct Rect { public int L, T, R, B; }
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr w, out Rect r);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr w, IntPtr dc, uint flags);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr w);
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
}
'@
[void][Shot]::SetProcessDPIAware()

function Find-Named($window, [string]$name) {
    # В окне настроек так же может называться раздел, поэтому ищем именно кнопку.
    $named = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $name)
    $button = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Button)
    $condition = [Windows.Automation.AndCondition]::new([Windows.Automation.Condition[]]@($named, $button))
    for ($i = 0; $i -lt 160; $i++) {
        $found = $window.FindFirst('Descendants', $condition)
        if ($found -and -not $found.Current.IsOffscreen -and $found.Current.IsEnabled) { return $found }
        Start-Sleep -Milliseconds 250
    }
    throw "Нет кнопки «$name»"
}
function Push-Button($window, [string]$name) {
    (Find-Named $window $name).GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    Start-Sleep -Milliseconds 700
}
function Find-Settings($overlay) {
    $name = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, 'Настройки')
    $mine = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty, $overlay.Process.Id)
    $type = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Window)
    $condition = [Windows.Automation.AndCondition]::new([Windows.Automation.Condition[]]@($name, $mine, $type))
    for ($i = 0; $i -lt 80; $i++) {
        $found = $overlay.Window.FindFirst('Descendants', $condition)
        if (-not $found) {
            $found = [Windows.Automation.AutomationElement]::RootElement.FindFirst('Children', $condition)
        }
        if ($found -and -not $found.Current.IsOffscreen) { return $found }
        Start-Sleep -Milliseconds 250
    }
    throw 'Окно настроек не открылось'
}
function Save-Window($window, [string]$name) {
    $handle = [IntPtr]$window.Current.NativeWindowHandle
    # Окно могли свернуть, пока шла съёмка.
    $state = $window.GetCurrentPattern([Windows.Automation.WindowPattern]::Pattern)
    if ($state.Current.WindowVisualState -eq 'Minimized') { $state.SetWindowVisualState('Normal'); Start-Sleep -Seconds 1 }
    $rect = New-Object Shot+Rect
    [void][Shot]::GetWindowRect($handle, [ref]$rect)
    $image = New-Object Drawing.Bitmap(($rect.R - $rect.L), ($rect.B - $rect.T))
    $canvas = [Drawing.Graphics]::FromImage($image)
    $dc = $canvas.GetHdc()
    [void][Shot]::PrintWindow($handle, $dc, 2)
    $canvas.ReleaseHdc($dc); $canvas.Dispose()
    # Вокруг окна 16 точек прозрачного поля под тень.
    # A normal window has no shadow margin; the list is short, so the empty bottom is cut off.
    $dpi = [Shot]::GetDpiForWindow($handle) / 96
    $part = New-Object Drawing.Rectangle(0, 0, $image.Width, [Math]::Min($image.Height, [int](300 * $dpi)))
    $cut = $image.Clone($part, $image.PixelFormat)
    $cut.Save((Join-Path $out "$name.png"), [Drawing.Imaging.ImageFormat]::Png); $cut.Dispose(); $image.Dispose()
    Write-Host $name
}

function Find-Window($process, [string]$button) {
    # A top-level window of the program that has the button.
    $mine = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty, $process.Id)
    for ($i = 0; $i -lt 120; $i++) {
        foreach ($w in [Windows.Automation.AutomationElement]::RootElement.FindAll('Children', $mine)) {
            $named = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $button)
            $found = $w.FindFirst('Descendants', $named)
            if ($found -and -not $found.Current.IsOffscreen) { return $w }
        }
        Start-Sleep -Milliseconds 250
    }
    throw "Нет окна с кнопкой «$button»"
}

$saved = $env:LOCALAPPDATA, $env:HANDY_STENO_THEME, $env:TEMP, $env:TMP
try {
    New-Item -ItemType Directory -Force $app, $out | Out-Null
    dotnet build (Join-Path $root 'overlay\HandySteno.Overlay') -c Release -v q -nologo -m:1 -o $app
    if ($LASTEXITCODE) { throw 'Программа не собралась' }
    Copy-Item -Recurse (Join-Path $root 'core') (Join-Path $work 'stage\core')
    $settings = Get-Content -Raw -Encoding UTF8 (Join-Path $root 'settings.json') | ConvertFrom-Json
    # A git worktree has no runtime of its own: pass -Python then.
    $settings.python = if ($Python) { $Python } else { Join-Path $root 'runtime\python\python.exe' }
    if (-not (Test-Path $settings.python)) { throw "Нет Python: $($settings.python). Укажите -Python" }
    [IO.File]::WriteAllText((Join-Path $work 'stage\settings.json'), ($settings | ConvertTo-Json -Depth 5))
    foreach ($theme in $Themes) {
        $data = Join-Path $work "data-$theme"
        New-Item -ItemType Directory -Force (Join-Path $data 'HandySteno') | Out-Null
        [IO.File]::WriteAllText((Join-Path $data 'HandySteno\overlay.json'), '{"Hotkey":"Ctrl+Alt+Shift+F11"}')
        $env:LOCALAPPDATA = $data; $env:HANDY_STENO_THEME = $theme; $env:TEMP = $env:TMP = $work
        $process = Start-Process -FilePath (Join-Path $app 'HandySteno.exe') -ArgumentList '--demo' -PassThru
        try {
            $records = Find-Window $process 'Добавить файлы'
            Start-Sleep -Seconds 2
            Push-Button $records 'Начать стенограмму'
            $call = Find-Window $process 'Начать запись'
            # The first call is saved, so the list has something in it.
            Push-Button $call 'Начать запись'
            Start-Sleep -Seconds 25
            Push-Button $call 'Остановить'
            Start-Sleep -Seconds 6
            # The saved call opens in the records window: back to the list.
            $shown = Find-Window $process 'Все записи'
            Push-Button $shown 'Все записи'
            $records = Find-Window $process 'Добавить файлы'
            Push-Button $records 'Начать стенограмму'
            $call = Find-Window $process 'Начать запись'
            Push-Button $call 'Начать запись'
            Start-Sleep -Seconds 15
            Push-Button $call 'Все записи'
            Start-Sleep -Seconds 3
            $records = Find-Window $process 'Добавить файлы'
            Save-Window $records "records-live-$theme"
        } finally { if (-not $process.HasExited) { $process.Kill() } }
    }
} finally {
    $env:LOCALAPPDATA, $env:HANDY_STENO_THEME, $env:TEMP, $env:TMP = $saved
    Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
}
