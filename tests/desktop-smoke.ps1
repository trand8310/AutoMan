param([switch]$CapturePreview, [string]$AppPath = '')
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
$exe = if ([string]::IsNullOrWhiteSpace($AppPath)) {
    Join-Path $PSScriptRoot '../src/AutoMan.Desktop/bin/Release/net10.0-windows/AutoMan.exe'
} else { [IO.Path]::GetFullPath($AppPath) }
$previousDataDir = $env:AUTOMAN_DATA_DIR
$testData = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot "../artifacts/test-data/desktop-$([guid]::NewGuid().ToString('N'))"))
$env:AUTOMAN_DATA_DIR = $testData
$process = $null
try {
    $applicationConfigPath = Join-Path (Split-Path $exe -Parent) 'appsettings.json'
    $applicationConfigHash = (Get-FileHash $applicationConfigPath -Algorithm SHA256).Hash
    $process = Start-Process -FilePath $exe -PassThru
    if (-not $process.WaitForInputIdle(15000)) { throw 'Window did not become idle.' }
    $window = $null
    for ($i = 0; $i -lt 50 -and $null -eq $window; $i++) {
        $process.Refresh()
        if ($process.MainWindowHandle -ne 0) {
            $window = [System.Windows.Automation.AutomationElement]::FromHandle($process.MainWindowHandle)
        }
        if ($null -eq $window) { Start-Sleep -Milliseconds 100 }
    }
    if ($null -eq $window) { throw 'Window not found.' }
    function Find-Control([string]$id) {
        $condition = [System.Windows.Automation.PropertyCondition]::new(
            [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $id)
        $window.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
    }
    function Invoke-Button($element) {
        $element.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    }
    $start = Find-Control 'StartButton'
    $stop = Find-Control 'StopButton'
    if (-not $start.Current.IsEnabled -or $stop.Current.IsEnabled) { throw 'Invalid initial button state.' }
    $configurationScroll = Find-Control 'RealtimeConfigurationScrollViewer'
    if ($null -eq $configurationScroll) { throw 'Realtime configuration scroll region is missing.' }
    $scrollBarCondition = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::ScrollBar)
    foreach ($bar in $configurationScroll.FindAll([System.Windows.Automation.TreeScope]::Descendants, $scrollBarCondition)) {
        if (-not $bar.Current.IsOffscreen) { throw 'Realtime configuration still has a visible scrollbar.' }
    }
    $configurationScrollPattern = $configurationScroll.GetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern)
    if ($configurationScrollPattern.Current.VerticallyScrollable) {
        $configurationScrollPattern.SetScrollPercent(-1, 100)
        Start-Sleep -Milliseconds 100
        if ($configurationScrollPattern.Current.VerticalScrollPercent -le 0) { throw 'Hidden scrollbar disabled scrolling.' }
        $configurationScrollPattern.SetScrollPercent(-1, 0)
        Start-Sleep -Milliseconds 100
    }
    Write-Output 'PASS: realtime configuration scrollbar is hidden and overflow remains scrollable.'
    $multiplier = Find-Control 'MultiplierInput'
    if ($null -eq $multiplier) { throw 'Homepage realtime configuration is missing.' }
    $taskNameInput = Find-Control 'TaskNameInput'
    if ($null -eq $taskNameInput -or $taskNameInput.Current.IsOffscreen) { throw 'Homepage TaskName field is missing or hidden.' }
    $taskNameValue = $taskNameInput.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
    $taskNameValue.SetValue('task-before')
    $realIpToggle = Find-Control 'ProxyRealIpToggle'
    if ($null -eq $realIpToggle -or $realIpToggle.Current.IsEnabled) { throw 'Real IP should be disabled before proxy mode.' }
    $ipDetailsToggle = Find-Control 'ProxyIpDetailsToggle'
    if ($null -eq $ipDetailsToggle -or -not $ipDetailsToggle.Current.IsEnabled) { throw 'IP details must be available in direct mode.' }
    foreach ($modeId in @('ProxyModeToggle', 'HiddenModeToggle')) {
        $mode = Find-Control $modeId
        if ($null -eq $mode) { throw "Homepage browser mode toggle is missing: $modeId" }
        $toggle = $mode.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
        if ($toggle.Current.ToggleState -ne [System.Windows.Automation.ToggleState]::Off) { throw "Unexpected default browser mode: $modeId" }
        $toggle.Toggle()
    }
    foreach ($optionId in @('ProxyRealIpToggle', 'ProxyIpDetailsToggle')) {
        $option = Find-Control $optionId
        if ($null -eq $option -or -not $option.Current.IsEnabled) { throw "Proxy option should be available in proxy mode: $optionId" }
        $toggle = $option.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
        if ($toggle.Current.ToggleState -ne [System.Windows.Automation.ToggleState]::Off) { throw "Unexpected default proxy option: $optionId" }
        $toggle.Toggle()
    }
    $value = $multiplier.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
    $value.SetValue('0')
    Invoke-Button $start
    Start-Sleep -Milliseconds 300
    if (-not $start.Current.IsEnabled -or $stop.Current.IsEnabled) { throw 'Invalid settings started a run.' }
    $validation = Find-Control 'ValidationMessage'
    if ($null -eq $validation -or [string]::IsNullOrWhiteSpace($validation.Current.Name)) { throw 'Missing inline validation.' }
    $value.SetValue('1')
    Write-Output 'PASS: invalid realtime options are blocked with inline validation.'
    Invoke-Button $start
    Start-Sleep -Seconds 3
    if ($start.Current.IsEnabled -or -not $stop.Current.IsEnabled) { throw 'Invalid running button state.' }
    $versionBefore = (Find-Control 'ConfigVersion').Current.Name
    $interval = (Find-Control 'ExecutionIntervalInput').GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
    $interval.SetValue('200')
    $taskNameValue.SetValue('task-after & one')
    $value.SetValue('2')
    Invoke-Button (Find-Control 'ApplyLiveButton')
    Start-Sleep -Milliseconds 300
    if ((Find-Control 'ConfigVersion').Current.Name -eq $versionBefore) { throw 'Realtime update was not published to the homepage.' }
    if ($start.Current.IsEnabled -or -not $stop.Current.IsEnabled) { throw 'Realtime update changed session state.' }
    Invoke-Button (Find-Control 'SettingsNavButton')
    Start-Sleep -Milliseconds 250
    $scheduling = Find-Control 'SettingsConsumerCountInput'
    if ($null -eq $scheduling -or -not $scheduling.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.IsReadOnly) { throw 'Scheduling fields must be locked while running.' }
    $settingsScroll = Find-Control 'SettingsScrollViewer'
    if ($null -eq $settingsScroll) { throw 'Settings scroll region is missing.' }
    foreach ($bar in $settingsScroll.FindAll([System.Windows.Automation.TreeScope]::Descendants, $scrollBarCondition)) {
        if (-not $bar.Current.IsOffscreen) { throw 'Settings page still has a visible scrollbar.' }
    }
    $settingsScrollPattern = $settingsScroll.GetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern)
    if ($settingsScrollPattern.Current.VerticallyScrollable) {
        $settingsScrollPattern.SetScrollPercent(-1, 100)
        Start-Sleep -Milliseconds 100
        if ($settingsScrollPattern.Current.VerticalScrollPercent -le 0) { throw 'Settings page no longer scrolls.' }
        $settingsScrollPattern.SetScrollPercent(-1, 0)
        Start-Sleep -Milliseconds 100
    }
    Write-Output 'PASS: settings scrollbar is hidden and overflow remains scrollable.'
    foreach ($removedId in @('ExecuteUrlInput', 'ResultUrlInput', 'SettingsTokenInput')) {
        if ($null -ne (Find-Control $removedId)) { throw "Removed interface/identity editor is still present: $removedId" }
    }
    foreach ($remainingId in @('FetchUrlInput', 'IpUrlInput', 'DeviceUrlInput')) {
        $inputControl = Find-Control $remainingId
        if ($null -eq $inputControl -or -not $inputControl.Current.IsEnabled) { throw "Remaining hot interface field is missing or disabled: $remainingId" }
    }
    Write-Output 'PASS: execute/result/token editors removed; fetch/IP/device editors retained.'
    Invoke-Button (Find-Control 'HomeNavButton')
    Start-Sleep -Milliseconds 250
    $userSettings = [IO.File]::ReadAllText((Join-Path $testData 'appsettings.user.json')) | ConvertFrom-Json
    $saved = $userSettings.Runner
    if ($null -ne $userSettings.Application) { throw 'Application-only settings were written to the user file.' }
    if ((Get-FileHash $applicationConfigPath -Algorithm SHA256).Hash -ne $applicationConfigHash) { throw 'UI edits modified appsettings.json.' }
    Write-Output 'PASS: UI edits persisted to appsettings.user.json without modifying application configuration.'
    if ($saved.TaskName -ne 'task-after & one' -or $taskNameValue.Current.Value -ne 'task-after & one') { throw 'Live TaskName was lost during settings navigation or persistence.' }
    if (-not $saved.ProxyMode -or -not $saved.HiddenMode -or -not $saved.ProxyRealIp -or -not $saved.ProxyIpDetails) {
        throw 'Homepage browser modes or proxy options were not saved.'
    }
    Write-Output 'PASS: realtime TaskName publish/persistence, settings navigation and running scheduler lock.'
    if ($CapturePreview) {
        Add-Type -AssemblyName System.Drawing
        Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class AutoManWindowCapture {
    [StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
}
'@
        function Save-Preview([string]$fileName) {
        $rect = New-Object AutoManWindowCapture+Rect
        if (-not [AutoManWindowCapture]::GetWindowRect($process.MainWindowHandle, [ref]$rect)) { throw 'GetWindowRect failed.' }
        $image = New-Object System.Drawing.Bitmap (($rect.Right-$rect.Left), ($rect.Bottom-$rect.Top))
        $graphics = [System.Drawing.Graphics]::FromImage($image)
        $hdc = $graphics.GetHdc()
        try {
            if (-not [AutoManWindowCapture]::PrintWindow($process.MainWindowHandle, $hdc, 2)) { throw 'PrintWindow failed.' }
        } finally { $graphics.ReleaseHdc($hdc); $graphics.Dispose() }
        try { $image.Save([IO.Path]::GetFullPath((Join-Path $PSScriptRoot "../artifacts/$fileName"))) }
        finally { $image.Dispose() }
        }
        Save-Preview 'ui-preview.png'
        Invoke-Button (Find-Control 'SettingsNavButton')
        Start-Sleep -Milliseconds 300
        Save-Preview 'settings-preview.png'
        Invoke-Button (Find-Control 'HomeNavButton')
        Start-Sleep -Milliseconds 200
        Write-Output 'PASS: captured homepage and settings previews.'
    }
    Invoke-Button $stop
    for ($i = 0; $i -lt 50 -and -not $start.Current.IsEnabled; $i++) { Start-Sleep -Milliseconds 100 }
    if (-not $start.Current.IsEnabled -or $stop.Current.IsEnabled) { throw 'Stop did not restore UI.' }
    Write-Output 'PASS: Prism DI shell, commands, running state and stop.'
    Invoke-Button $start
    Start-Sleep -Milliseconds 500
    $null = $process.CloseMainWindow()
    if (-not $process.WaitForExit(10000)) { throw 'Closing during execution timed out.' }
    if ($process.ExitCode -ne 0) { throw "Unexpected exit code: $($process.ExitCode)" }
    Write-Output 'PASS: restart and close during execution.'
    $entries = @(Get-ChildItem (Join-Path $testData 'logs') -Filter '*.jsonl' | ForEach-Object {
        foreach ($line in [IO.File]::ReadAllLines($_.FullName)) { $line | ConvertFrom-Json }
    })
    $sessions = @($entries | Where-Object { $_.MessageTemplate -like 'Session started*' })
    $completed = @($entries | Where-Object { $_.MessageTemplate -like 'Session completed*' })
    if ($sessions.Count -ne 2 -or $completed.Count -ne 2) { throw 'Serilog session logs were not flushed.' }
    if ($null -eq $sessions[0].Properties.SessionId -or $sessions[0].Properties.ConsumerCount -ne 4) { throw 'Structured log properties missing.' }
    Write-Output 'PASS: Serilog JSON rolling file, structured session properties and exit flush.'
    $process = Start-Process -FilePath $exe -PassThru
    if (-not $process.WaitForInputIdle(15000)) { throw 'Idle-close window did not become idle.' }
    for ($i = 0; $i -lt 50; $i++) {
        $process.Refresh()
        if ($process.MainWindowHandle -ne 0) { break }
        Start-Sleep -Milliseconds 100
    }
    $window = [System.Windows.Automation.AutomationElement]::FromHandle($process.MainWindowHandle)
    $restoredName = (Find-Control 'TaskNameInput').GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value
    if ($restoredName -ne 'task-after & one') { throw 'TaskName was not restored when reopening the desktop.' }
    foreach ($modeId in @('ProxyModeToggle', 'HiddenModeToggle', 'ProxyRealIpToggle', 'ProxyIpDetailsToggle')) {
        $mode = Find-Control $modeId
        if ($null -eq $mode -or $mode.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -ne [System.Windows.Automation.ToggleState]::On) {
            throw "Homepage browser mode was not restored: $modeId"
        }
    }
    Write-Output 'PASS: homepage browser modes and proxy options persisted across reopening.'
    Write-Output 'PASS: TaskName restored from saved settings after reopening.'
    if (-not $process.CloseMainWindow()) { throw 'Idle-close request failed.' }
    if (-not $process.WaitForExit(10000)) { throw 'Closing an idle window timed out.' }
    if ($process.ExitCode -ne 0) { throw "Idle-close exit code: $($process.ExitCode)" }
    Write-Output 'PASS: idle window closes without reentrant Closing errors.'
    Write-Output "Test data: $testData"
} finally {
    if ($null -ne $process -and -not $process.HasExited) { $process.Kill(); $process.WaitForExit() }
    $env:AUTOMAN_DATA_DIR = $previousDataDir
}
