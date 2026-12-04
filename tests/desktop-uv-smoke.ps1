param(
    [string]$AppPath = '',
    [string]$SamplePath = '',
    [switch]$UseInvokeNavigation
)
# Windows PowerShell 5.1 compatible. Run with: & ./tests/desktop-uv-smoke.ps1
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class AutoManUvMouse {
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int command);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
}
'@
$null = [AutoManUvMouse]::SetProcessDPIAware()
$base = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$dataDir = Join-Path $base "artifacts/test-data/uv-desktop-$([guid]::NewGuid().ToString('N'))"
$previousDataDir = $env:AUTOMAN_DATA_DIR
$api = $null
$desktop = $null
$stats = $null
$desktopExit = $null
$apiExit = $null
$passed = $false
$navigation = New-Object System.Collections.ArrayList
$settingsTitle = -join ([char[]]@(0x8bbe, 0x7f6e, 0x4e0e, 0x63a5, 0x53e3))
$homeTitle = -join ([char[]]@(0x5e76, 0x53d1, 0x4efb, 0x52a1, 0x5de5, 0x4f5c, 0x53f0))
function Assert-True([bool]$condition, [string]$message) { if (-not $condition) { throw $message } }
function Wait-Until([scriptblock]$predicate, [string]$message, [int]$seconds = 15) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    while (-not (& $predicate)) {
        if ($clock.Elapsed.TotalSeconds -gt $seconds) { throw $message }
        if ($null -ne $desktop -and $desktop.HasExited) { throw "Desktop exited early: $($desktop.ExitCode)" }
        if ($null -ne $api -and $api.HasExited) { throw "Sample API exited early: $($api.ExitCode)" }
        Start-Sleep -Milliseconds 75
    }
}
function Find-Control([string]$id) {
    $condition = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $id)
    $window.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
}
function Get-Control([string]$id) {
    $control = Find-Control $id
    if ($null -eq $control) { throw "UI Automation control not found: $id" }
    return $control
}
function Invoke-Control([string]$id) {
    (Get-Control $id).GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Set-ControlValue([string]$id, [string]$value) {
    (Get-Control $id).GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue($value)
}
function Control-Text([string]$id) { (Get-Control $id).Current.Name }
function Metric([string]$id) { [long]((Control-Text $id) -replace '\D', '') }
function Is-Visible([string]$id) {
    $control = Find-Control $id
    return ($null -ne $control -and -not $control.Current.IsOffscreen -and -not $control.Current.BoundingRectangle.IsEmpty)
}
function Read-Stats { Invoke-RestMethod $apiUrl -TimeoutSec 3 }
function Save-Evidence($value, [string]$name) {
    [IO.File]::WriteAllText((Join-Path $dataDir $name), ($value | ConvertTo-Json -Depth 20))
}
function Click-NavText([string]$id, [string]$expectedTitle, [string]$shown, [string]$hidden) {
    $button = Get-Control $id
    Assert-True ($button.Current.ProcessId -eq $desktop.Id) 'Navigation button belongs to another process.'
    if ($UseInvokeNavigation) {
        $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        Wait-Until { (Control-Text 'NavigationTitle') -eq $expectedTitle -and (Is-Visible $shown) -and -not (Is-Visible $hidden) } "Navigation visibility/title mismatch after Invoke: $id"
        $null = $navigation.Add(@{ Method = 'Invoke'; button = $id; title = (Control-Text 'NavigationTitle'); shown = $shown; hidden = $hidden; processId = $desktop.Id })
        Save-Evidence @($navigation) 'navigation.json'
        return
    }
    $textCondition = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Text)
    $texts = $button.FindAll([System.Windows.Automation.TreeScope]::Descendants, $textCondition)
    $text = $null
    foreach ($candidate in $texts) {
        if ($candidate.Current.Name -eq $button.Current.Name -and -not $candidate.Current.IsOffscreen) { $text = $candidate; break }
    }
    Assert-True ($null -ne $text) "Navigation text region not exposed: $id"
    $rect = $text.Current.BoundingRectangle
    Assert-True (-not $rect.IsEmpty -and $rect.Width -gt 0 -and $rect.Height -gt 0) "Invalid navigation text bounds: $id"
    $x = [int]($rect.Left + $rect.Width / 2)
    $y = [int]($rect.Top + $rect.Height / 2)
    # Restrict foreground activation and mouse input to the window started by this test.
    $desktop.Refresh()
    Assert-True ($desktop.MainWindowHandle -ne 0 -and $window.Current.ProcessId -eq $desktop.Id) 'Owned desktop window is unavailable.'
    $null = [AutoManUvMouse]::ShowWindow($desktop.MainWindowHandle, 9)
    $null = [AutoManUvMouse]::SetWindowPos($desktop.MainWindowHandle, [IntPtr]::Zero, 0, 0, 0, 0, 67)
    $activated = [AutoManUvMouse]::SetForegroundWindow($desktop.MainWindowHandle)
    Save-Evidence @{ button = $id; activated = $activated; foreground = [AutoManUvMouse]::GetForegroundWindow().ToInt64(); ownedWindow = $desktop.MainWindowHandle.ToInt64(); processId = $desktop.Id; x = $x; y = $y } 'foreground-last.json'
    # A real click can activate our window even when Windows foreground locking declines SetForegroundWindow.
    # Never click unless the intended text point still belongs to the window we started.
    $hit = [System.Windows.Automation.AutomationElement]::FromPoint([System.Windows.Point]::new($x, $y))
    Assert-True ($null -ne $hit -and $hit.Current.ProcessId -eq $desktop.Id) 'Navigation text point is covered by another process.'
    Assert-True ([AutoManUvMouse]::SetCursorPos($x, $y)) 'SetCursorPos failed.'
    Start-Sleep -Milliseconds 100
    [AutoManUvMouse]::mouse_event(2, 0, 0, 0, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds 75
    [AutoManUvMouse]::mouse_event(4, 0, 0, 0, [UIntPtr]::Zero)
    try {
        Wait-Until { (Control-Text 'NavigationTitle') -eq $expectedTitle -and (Is-Visible $shown) -and -not (Is-Visible $hidden) } "Navigation visibility/title mismatch after text click: $id"
    } catch {
        Save-Evidence @{ button = $id; x = $x; y = $y; title = (Control-Text 'NavigationTitle'); expectedTitle = $expectedTitle; shownVisible = (Is-Visible $shown); hiddenVisible = (Is-Visible $hidden); foreground = [AutoManUvMouse]::GetForegroundWindow().ToInt64(); ownedWindow = $desktop.MainWindowHandle.ToInt64() } 'navigation-failure.json'
        throw
    }
    Start-Sleep -Milliseconds 250
    $null = $navigation.Add(@{ Method = 'Mouse'; button = $id; x = $x; y = $y; textBounds = @{ left = $rect.Left; top = $rect.Top; width = $rect.Width; height = $rect.Height }; title = (Control-Text 'NavigationTitle'); shown = $shown; hidden = $hidden; processId = $desktop.Id })
    Save-Evidence @($navigation) 'navigation.json'
}
try {
    $appExe = if ($AppPath) { [IO.Path]::GetFullPath($AppPath) } else { Join-Path $base 'src/AutoMan.Desktop/bin/Release/net10.0-windows/AutoMan.exe' }
    $sampleExe = if ($SamplePath) { [IO.Path]::GetFullPath($SamplePath) } else { Join-Path $base 'samples/AutoMan.SampleApi/bin/Release/net10.0/AutoMan.SampleApi.exe' }
    Assert-True (Test-Path $appExe -PathType Leaf) "Build desktop first: $appExe"
    Assert-True (Test-Path $sampleExe -PathType Leaf) "Build sample API first: $sampleExe"
    $null = New-Item -ItemType Directory -Path $dataDir -Force
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $listener.Start()
    $port = $listener.LocalEndpoint.Port
    $listener.Stop()
    $apiUrl = "http://127.0.0.1:$port"
    $api = Start-Process $sampleExe -ArgumentList @('--urls', $apiUrl, '--SeedCount', '10', '--UvsPerTask', '3', '--SampleDelayMs', '40', '--LiveTestHold', 'true') -PassThru -WindowStyle Hidden `
        -RedirectStandardOutput (Join-Path $dataDir 'sample.stdout.log') -RedirectStandardError (Join-Path $dataDir 'sample.stderr.log')
    $null = $api.Handle
    Wait-Until { try { $null = Read-Stats; $true } catch { $false } } 'Sample API did not start.'
    $settings = @{
        DemoMode = $false
        FetchUrl = "$apiUrl/tasks/next"
        ExecuteUrl = "$apiUrl/tasks/execute"
        ResultUrl = "$apiUrl/tasks/result"
        IpUrl = "$apiUrl/resources/ip"
        DeviceUrl = "$apiUrl/resources/device"
        ConsumerCount = 2
        QueueCapacity = 4
        PollIntervalMs = 100
        RequestTimeoutSeconds = 120
        Multiplier = 1
        ExecutionIntervalMs = 0
        FetchIntervalMs = 200
        UvIntervalMs = 30000
    }
    Save-Evidence $settings 'settings.json'
    $env:AUTOMAN_DATA_DIR = $dataDir
    $desktop = Start-Process $appExe -PassThru
    $null = $desktop.Handle
    Assert-True ($desktop.WaitForInputIdle(15000)) 'Desktop did not become idle.'
    $script:window = $null
    Wait-Until {
        $desktop.Refresh()
        if ($desktop.MainWindowHandle -ne 0) { $script:window = [System.Windows.Automation.AutomationElement]::FromHandle($desktop.MainWindowHandle) }
        $null -ne $script:window
    } 'Desktop window not found.'
    $initialVersion = Metric 'ConfigVersion'
    Invoke-Control 'StartButton'
    Wait-Until { (Read-Stats).active -eq 2 } 'Initial two UV executions did not enter the sample gate.'
    $before = Read-Stats
    Assert-True ($before.resultCount -eq 0 -and -not $before.gateReleased) 'Sample gate did not hold initial executions.'
    Save-Evidence $before 'stats-before.json'
    for ($round = 1; $round -le 3; $round++) {
        Click-NavText 'SettingsNavButton' $settingsTitle 'SettingsPageRoot' 'HomePageRoot'
        Click-NavText 'HomeNavButton' $homeTitle 'HomePageRoot' 'SettingsPageRoot'
        Assert-True (-not (Get-Control 'StartButton').Current.IsEnabled) 'Navigation stopped or replaced the running session.'
    }
    foreach ($id in @('MultiplierInput', 'ExecutionIntervalInput', 'FetchIntervalInput', 'UvIntervalInput')) {
        Assert-True (Is-Visible $id) "Home live input is not visible: $id"
    }
    Set-ControlValue 'MultiplierInput' '1'
    Set-ControlValue 'ExecutionIntervalInput' '0'
    Set-ControlValue 'FetchIntervalInput' '60'
    Set-ControlValue 'UvIntervalInput' '80'
    Invoke-Control 'ApplyLiveButton'
    Wait-Until { (Metric 'ConfigVersion') -gt $initialVersion } 'Apply did not increase the configuration version.'
    $liveVersion = Metric 'ConfigVersion'
    $saved = ([IO.File]::ReadAllText((Join-Path (Split-Path $appExe -Parent) 'appsettings.json')) | ConvertFrom-Json).Runner
    $userOverrides = ([IO.File]::ReadAllText((Join-Path $dataDir 'appsettings.user.json')) | ConvertFrom-Json).Runner
    foreach ($property in $userOverrides.PSObject.Properties) {
        $saved | Add-Member -NotePropertyName $property.Name -NotePropertyValue $property.Value -Force
    }
    Assert-True ($saved.Multiplier -eq 1 -and $saved.ExecutionIntervalMs -eq 0 -and $saved.FetchIntervalMs -eq 60 -and $saved.UvIntervalMs -eq 80) 'Saved live intervals/multiplier differ.'
    Assert-True ($saved.ConsumerCount -eq 2 -and $saved.QueueCapacity -eq 4 -and $saved.PollIntervalMs -eq 100 -and -not $saved.DemoMode) 'Saved fixed scheduling settings differ.'
    Assert-True ($saved.FetchUrl -eq "$apiUrl/tasks/next" -and $saved.ExecuteUrl -eq "$apiUrl/tasks/execute" -and $saved.ResultUrl -eq "$apiUrl/tasks/result" -and $saved.IpUrl -eq "$apiUrl/resources/ip" -and $saved.DeviceUrl -eq "$apiUrl/resources/device") 'Saved parent endpoint settings differ.'
    Save-Evidence @{ initialVersion = $initialVersion; appliedVersion = $liveVersion; settings = $saved } 'applied-settings.json'
    $null = Invoke-RestMethod "$apiUrl/testing/release" -Method Post -TimeoutSec 3
    Wait-Until { (Read-Stats).resultCount -eq 10 } 'Ten parent callbacks did not complete after dynamic UV interval update.' 45
    Wait-Until { (Metric 'FetchedMetric') -eq 10 -and (Metric 'SucceededMetric') -eq 9 -and (Metric 'FailedMetric') -eq 1 -and (Metric 'UvSucceededMetric') -eq 27 -and (Metric 'UvFailedMetric') -eq 3 } 'Final desktop parent/UV metrics differ from 10/9/1 and 27/3.'
    $stats = Read-Stats
    # Windows PowerShell 5.1 does not enumerate REST JSON arrays on the pipeline.
    $results = Invoke-RestMethod "$apiUrl/tasks/results" -TimeoutSec 3
    Save-Evidence $stats 'stats-final.json'
    Save-Evidence $results 'results.json'
    Assert-True ($stats.pending -eq 0 -and $stats.active -eq 0 -and $stats.maxActive -eq 2) 'Final sample parent concurrency/queue differs.'
    Assert-True (@($stats.executions).Count -eq 30 -and @($stats.callbacks).Count -eq 10 -and $results.Count -eq 10) 'UV executions were lost or counted as parent callbacks.'
    Assert-True (@($stats.callbacks.taskId | Sort-Object -Unique).Count -eq 10) 'Parent callbacks repeated.'
    Assert-True (@($stats.callbacks | Where-Object success).Count -eq 9 -and @($stats.callbacks | Where-Object { -not $_.success }).Count -eq 1) 'Parent outcomes differ from 9/1.'
    foreach ($group in @($stats.executions | Group-Object taskId)) {
        Assert-True ($group.Count -eq 3 -and (($group.Group.uvIndex | Sort-Object) -join ',') -eq '1,2,3' -and @($group.Group | Where-Object { $_.uvCount -ne 3 }).Count -eq 0) "UV indexes/count differ for parent $($group.Name)"
    }
    foreach ($result in $results) {
        $expectedFailed = $result.TaskId.EndsWith('-10')
        Assert-True ($result.UvCount -eq 3 -and $result.Success -eq (-not $expectedFailed)) 'Parent result UV count/success differs.'
        if ($expectedFailed) { Assert-True ($result.UvSucceeded -eq 0 -and $result.UvFailed -eq 3) 'Tenth parent UV failures differ.' }
        else { Assert-True ($result.UvSucceeded -eq 3 -and $result.UvFailed -eq 0) 'Successful parent UV summary differs.' }
    }
    Assert-True (($results | Measure-Object -Property UvSucceeded -Sum).Sum -eq 27 -and ($results | Measure-Object -Property UvFailed -Sum).Sum -eq 3 -and $stats.uvSucceeded -eq 27 -and $stats.uvFailed -eq 3) 'UV totals differ from 27/3.'
    $phase = @($stats.phases | Where-Object phase -eq 'v1')[0]
    Assert-True ($phase.fetchedTasks -eq 10 -and $phase.executions -eq 30 -and $phase.callbackCount -eq 10 -and $phase.ipRequests -eq 30 -and $phase.deviceRequests -eq 30) 'Per-UV resource/execution or parent-fetch/callback counts differ.'
    Assert-True (@($stats.callbacks | Where-Object { -not $_.snapshotConsistent }).Count -eq 0) 'Parent callback differs from first UV endpoint snapshot.'
    Assert-True (@($stats.executions | Where-Object { $_.phase -ne $_.ipPhase -or $_.phase -ne $_.devicePhase -or $_.multiplier -ne 1 }).Count -eq 0) 'Per-UV resource/execute context differs.'
    Save-Evidence @{ fetched = (Metric 'FetchedMetric'); succeeded = (Metric 'SucceededMetric'); failed = (Metric 'FailedMetric'); uvSucceeded = (Metric 'UvSucceededMetric'); uvFailed = (Metric 'UvFailedMetric'); configVersion = (Metric 'ConfigVersion'); navigationClicks = $navigation.Count } 'ui-final.json'
    # The source intentionally polls forever. Close only after all final metrics; do not press Stop.
    $null = $desktop.CloseMainWindow()
    Assert-True ($desktop.WaitForExit(15000)) 'Desktop shutdown timed out.'
    $desktopExit = $desktop.ExitCode
    Assert-True ($desktopExit -eq 0) "Desktop exit code: $desktopExit"
    $events = @(Get-ChildItem (Join-Path $dataDir 'logs') -Filter '*.jsonl' | ForEach-Object {
        foreach ($line in [IO.File]::ReadAllLines($_.FullName)) { $line | ConvertFrom-Json }
    })
    $started = @($events | Where-Object { $_.MessageTemplate -like 'Session started*' })
    $completed = @($events | Where-Object { $_.MessageTemplate -like 'Session completed*' })
    Save-Evidence @{ started = $started; completed = $completed } 'session-events.json'
    Assert-True ($started.Count -eq 1 -and $completed.Count -eq 1) 'Expected exactly one Session started/completed pair.'
    Assert-True ($started[0].Properties.SessionId -eq $completed[0].Properties.SessionId -and $completed[0].Properties.Succeeded -eq 9 -and $completed[0].Properties.Failed -eq 1 -and $completed[0].Properties.UvSucceeded -eq 27 -and $completed[0].Properties.UvFailed -eq 3 -and $completed[0].Properties.UvActive -eq 0) 'Session identity or final parent/UV summary differs.'
    $passed = $true
    $navigationMethod = if ($UseInvokeNavigation) { 'Invoke' } else { 'Mouse' }
    Write-Output "PASS: six navigation actions (Method=$navigationMethod); one session; 10 parents (9/1), 30 UVs (27/3), maxActive=2, desktop exit=0."
} finally {
    if ($null -ne $api -and -not $api.HasExited) {
        try { $stats = Read-Stats; Save-Evidence $stats 'stats-last.json' } catch { }
    }
    # Only terminate the two process objects started by this fixture.
    foreach ($ownedProcess in @($desktop, $api)) {
        if ($null -ne $ownedProcess) {
            if (-not $ownedProcess.HasExited) { $ownedProcess.Kill(); $ownedProcess.WaitForExit() }
            if ($ownedProcess -eq $desktop) { $desktopExit = $ownedProcess.ExitCode } else { $apiExit = $ownedProcess.ExitCode }
        }
    }
    if (Test-Path $dataDir) {
        Save-Evidence @{ passed = $passed; navigationMethod = $(if ($UseInvokeNavigation) { 'Invoke' } else { 'Mouse' }); consumerCount = 2; desktopExitCode = $desktopExit; sampleExitCode = $apiExit; sampleStoppedByTest = $true; dataDirectory = $dataDir } 'run-summary.json'
    }
    $env:AUTOMAN_DATA_DIR = $previousDataDir
    Write-Output "Process exits: desktop=$desktopExit; sample=$apiExit (sample terminated by fixture cleanup)."
    Write-Output "Test data: $dataDir"
}
