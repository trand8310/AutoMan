param(
    [ValidateSet(2, 4)][int]$ConsumerCount = 4,
    [string]$AppPath = '',
    [string]$SamplePath = ''
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
$base = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$dataDir = Join-Path $base "artifacts/test-data/live-desktop-$([guid]::NewGuid().ToString('N'))"
$previousDataDir = $env:AUTOMAN_DATA_DIR
$api = $null
$desktop = $null
$stats = $null
$desktopExit = $null
$apiExit = $null
$passed = $false
$queueCapacity = 2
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
    $control = Get-Control $id
    # InvokePattern works for offscreen WPF buttons. ScrollItem is optional and no coordinates are used.
    $scroll = $null
    if ($control.TryGetCurrentPattern([System.Windows.Automation.ScrollItemPattern]::Pattern, [ref]$scroll)) { $scroll.ScrollIntoView() }
    $control.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Set-ControlValue([string]$id, [string]$value) {
    $control = Get-Control $id
    $control.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue($value)
}
function Control-Text([string]$id) { (Get-Control $id).Current.Name }
function Read-Stats { Invoke-RestMethod $apiUrl -TimeoutSec 3 }
function Save-Evidence($value, [string]$name) {
    [IO.File]::WriteAllText((Join-Path $dataDir $name), ($value | ConvertTo-Json -Depth 15))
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
    $api = Start-Process $sampleExe -ArgumentList @('--urls', $apiUrl, '--LiveTestHold', 'true') -PassThru -WindowStyle Hidden `
        -RedirectStandardOutput (Join-Path $dataDir 'sample.stdout.log') -RedirectStandardError (Join-Path $dataDir 'sample.stderr.log')
    $null = $api.Handle # Keep the process handle open so ExitCode remains available after exit.
    Wait-Until { try { $null = Read-Stats; $true } catch { $false } } 'Sample API did not start.'
    $settings = @{
        DemoMode = $false
        FetchUrl = "$apiUrl/tasks/next"
        ExecuteUrl = "$apiUrl/tasks/execute"
        ResultUrl = "$apiUrl/tasks/result"
        IpUrl = "$apiUrl/resources/ip"
        DeviceUrl = "$apiUrl/resources/device"
        ConsumerCount = $ConsumerCount
        QueueCapacity = $queueCapacity
        PollIntervalMs = 100
        RequestTimeoutSeconds = 120
        Multiplier = 1
        ExecutionIntervalMs = 30000
    }
    [IO.File]::WriteAllText((Join-Path $dataDir 'settings.json'), ($settings | ConvertTo-Json))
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
    $initialVersion = [long]((Control-Text 'ConfigVersion') -replace '\D', '')
    Invoke-Control 'StartButton'
    Wait-Until { $s = Read-Stats; $s.active -eq $ConsumerCount -and $s.pending -lt (40 - $ConsumerCount - $queueCapacity) } 'Initial consumers and bounded queue did not fill.'
    Wait-Until { [int](Control-Text 'FetchedMetric') -ge ($ConsumerCount + $queueCapacity) } 'Initial fetched metric did not refresh.'
    $beforeFetched = [int](Control-Text 'FetchedMetric')
    $before = Read-Stats
    Assert-True ($before.resultCount -eq 0 -and -not $before.gateReleased) 'The in-flight fixture was not held across configuration edits.'
    Save-Evidence $before 'stats-before.json'

    Invoke-Control 'SettingsNavButton'
    Wait-Until { $null -ne (Find-Control 'SettingsConsumerCountInput') } 'Settings page did not become visible.'
    $consumerInput = (Get-Control 'SettingsConsumerCountInput').GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
    $capacityInput = (Get-Control 'SettingsQueueCapacityInput').GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
    Assert-True ($consumerInput.Current.IsReadOnly -and $capacityInput.Current.IsReadOnly) 'Running consumer/capacity settings are editable.'
    Assert-True (-not (Get-Control 'DemoCheckBox').Current.IsEnabled) 'Running DemoMode switch is editable.'
    foreach ($id in @('ExecuteUrlInput', 'ResultUrlInput', 'SettingsTokenInput')) {
        Assert-True ($null -eq (Find-Control $id)) "Removed settings control is still present: $id"
    }
    foreach ($entry in @(
        @('FetchUrlInput', "$apiUrl/v2/tasks/next"),
        @('IpUrlInput', "$apiUrl/v2/resources/ip"),
        @('DeviceUrlInput', "$apiUrl/v2/resources/device"),
        @('PollIntervalInput', '50')
    )) { Set-ControlValue $entry[0] $entry[1] }
    Invoke-Control 'SettingsApplyButton'
    Wait-Until { [long]((Control-Text 'SettingsRevision') -replace '\D', '') -gt $initialVersion } 'Settings Apply did not advance the revision.'
    $validation = Find-Control 'SettingsValidationMessage'
    Assert-True ($null -eq $validation -or [string]::IsNullOrWhiteSpace($validation.Current.Name)) 'Settings contains validation errors.'
    $settingsVersion = [long]((Control-Text 'SettingsRevision') -replace '\D', '')
    Invoke-Control 'HomeNavButton'
    Wait-Until { $null -ne (Find-Control 'MultiplierInput') } 'Home page did not become visible.'
    Assert-True ([int](Control-Text 'FetchedMetric') -ge $beforeFetched) 'Fetched counter reset during settings navigation.'
    Assert-True (-not (Get-Control 'StartButton').Current.IsEnabled) 'Configuration edit replaced/stopped the running session.'
    Set-ControlValue 'MultiplierInput' '10'
    Set-ControlValue 'ExecutionIntervalInput' '1000'
    Invoke-Control 'ApplyLiveButton'
    Wait-Until { [long]((Control-Text 'ConfigVersion') -replace '\D', '') -gt $settingsVersion } 'Homepage revision did not advance beyond the applied settings revision.'
    $liveVersion = [long]((Control-Text 'ConfigVersion') -replace '\D', '')
    Assert-True (-not [string]::IsNullOrWhiteSpace((Control-Text 'ConfigNotice'))) 'Homepage configuration notice is empty.'
    $saved = ([IO.File]::ReadAllText((Join-Path (Split-Path $appExe -Parent) 'appsettings.json')) | ConvertFrom-Json).Runner
    $userOverrides = ([IO.File]::ReadAllText((Join-Path $dataDir 'appsettings.user.json')) | ConvertFrom-Json).Runner
    foreach ($property in $userOverrides.PSObject.Properties) {
        $saved | Add-Member -NotePropertyName $property.Name -NotePropertyValue $property.Value -Force
    }
    Assert-True ($saved.FetchUrl -eq "$apiUrl/v2/tasks/next" -and $saved.ExecuteUrl -eq "$apiUrl/tasks/execute" -and
        $saved.ResultUrl -eq "$apiUrl/tasks/result" -and $saved.IpUrl -eq "$apiUrl/v2/resources/ip" -and
        $saved.DeviceUrl -eq "$apiUrl/v2/resources/device" -and $saved.Multiplier -eq 10 -and $saved.ExecutionIntervalMs -eq 1000) 'Final applied settings snapshot differs.'
    Assert-True ($saved.ConsumerCount -eq $ConsumerCount -and $saved.QueueCapacity -eq $queueCapacity -and -not $saved.DemoMode) 'Static scheduling configuration changed.'
    Write-Output "PASS: real desktop settings navigation locks static values; endpoints/cadence applied at v$liveVersion with $beforeFetched fetched tasks retained."
    $null = Invoke-RestMethod "$apiUrl/testing/release" -Method Post -TimeoutSec 3

    $lastFetched = $beforeFetched
    $lastSucceeded = 0
    $deadline = [Diagnostics.Stopwatch]::StartNew()
    while ($true) {
        $stats = Read-Stats
        $fetchedNow = [int](Control-Text 'FetchedMetric')
        $succeededNow = [int](Control-Text 'SucceededMetric')
        Assert-True ($fetchedNow -ge $lastFetched -and $succeededNow -ge $lastSucceeded) 'Cumulative UI counters decreased during hot update.'
        Assert-True ($stats.maxActive -le $ConsumerCount) 'Hot update increased worker concurrency.'
        $lastFetched = $fetchedNow; $lastSucceeded = $succeededNow
        if ($stats.resultCount -eq 40) { break }
        if ($deadline.Elapsed.TotalSeconds -gt 70) { throw "Live HTTP run timed out: $($stats | ConvertTo-Json -Depth 5 -Compress)" }
        if ($desktop.HasExited) { throw "Desktop exited during live run: $($desktop.ExitCode)" }
        Start-Sleep -Milliseconds 150
    }
    Wait-Until { (Control-Text 'FetchedMetric') -eq '40' -and (Control-Text 'SucceededMetric') -eq '36' -and (Control-Text 'FailedMetric') -eq '4' } 'Final UI outcomes differ from 40/36/4.'
    $stats = Read-Stats
    Save-Evidence $stats 'stats-final.json'
    $old = @($stats.phases | Where-Object phase -eq 'v1')[0]
    $new = @($stats.phases | Where-Object phase -eq 'v2')[0]
    Assert-True ($stats.pending -eq 0 -and $stats.active -eq 0 -and $stats.maxActive -eq $ConsumerCount) 'Final sample concurrency/queue state differs.'
    # Execute/result remain configured at v1; only fetch and resource URLs change in the UI.
    Assert-True ($old.executions -eq 40 -and $old.callbackCount -eq 40 -and
        $new.executions -eq 0 -and $new.callbackCount -eq 0) 'Execution/callback endpoints changed from their configured v1 URLs.'
    Assert-True ($old.ipRequests -eq $ConsumerCount -and $old.deviceRequests -eq $ConsumerCount -and
        $new.fetchRequests -gt 0 -and $new.fetchedTasks -gt 0 -and
        $new.ipRequests -eq (40 - $ConsumerCount) -and $new.deviceRequests -eq (40 - $ConsumerCount)) 'Queued/new tasks did not use v2 fetch/resources while in-flight tasks retained v1 resources.'
    Assert-True (@($stats.callbacks | Where-Object { -not $_.snapshotConsistent }).Count -eq 0) 'Execution and callback snapshots mixed endpoints.'
    # Endpoint phase no longer identifies the captured configuration: all executions use v1.
    $oldExecutions = @($stats.executions | Where-Object configVersion -eq $initialVersion)
    $newExecutions = @($stats.executions | Where-Object configVersion -eq $liveVersion)
    Assert-True ($oldExecutions.Count -eq $ConsumerCount -and $newExecutions.Count -eq (40 - $ConsumerCount) -and
        $stats.executions.Count -eq 40) 'Execution contexts did not split into initial in-flight and final queued/new versions.'
    Assert-True (@($oldExecutions | Where-Object { $_.ipPhase -ne 'v1' -or $_.devicePhase -ne 'v1' }).Count -eq 0 -and
        @($newExecutions | Where-Object { $_.ipPhase -ne 'v2' -or $_.devicePhase -ne 'v2' }).Count -eq 0) 'Task resource snapshots differ from their captured configuration version.'
    Assert-True (@($newExecutions | Where-Object { $_.multiplier -ne 10 }).Count -eq 0) 'New contexts did not carry final version/multiplier.'
    Assert-True (@($oldExecutions | Where-Object { $_.multiplier -ne 1 }).Count -eq 0) 'In-flight contexts changed after Apply.'
    Assert-True (@($stats.callbacks.taskId | Sort-Object -Unique).Count -eq 40) 'Callbacks repeated or tasks were duplicated.'
    Assert-True (@($stats.callbacks | Where-Object success).Count -eq 36) 'Sample success count changed.'
    Write-Output "PASS: 40 callbacks / 36 successes / 4 failures via v1; initial v${initialVersion}=$($oldExecutions.Count), final v${liveVersion}=$($newExecutions.Count); v2 fetch/resources applied; max concurrency=$($stats.maxActive); snapshot contexts agree."

    Invoke-Control 'StopButton'
    Wait-Until { (Get-Control 'StartButton').Current.IsEnabled } 'Live session did not stop.'
    $null = $desktop.CloseMainWindow()
    Assert-True ($desktop.WaitForExit(10000)) 'Desktop shutdown timed out.'
    $desktopExit = $desktop.ExitCode
    Assert-True ($desktopExit -eq 0) "Desktop shutdown exit code: $desktopExit"
    $events = @(Get-ChildItem (Join-Path $dataDir 'logs') -Filter '*.jsonl' | ForEach-Object {
        foreach ($line in [IO.File]::ReadAllLines($_.FullName)) { $line | ConvertFrom-Json }
    })
    $started = @($events | Where-Object { $_.MessageTemplate -like 'Session started*' })
    $completed = @($events | Where-Object { $_.MessageTemplate -like 'Session completed*' })
    Assert-True ($started.Count -eq 1 -and $completed.Count -eq 1) 'Hot update recreated the session (session log count differs from one).'
    Assert-True ($started[0].Properties.SessionId -eq $completed[0].Properties.SessionId -and
        $completed[0].Properties.Succeeded -eq 36 -and $completed[0].Properties.Failed -eq 4) 'Session summary identity/counters differ.'
    Write-Output 'PASS: one Session started/completed pair, same SessionId, successful desktop exit and flushed final counts.'
    $passed = $true
} finally {
    if ($null -ne $api -and -not $api.HasExited) {
        try { $stats = Read-Stats; Save-Evidence $stats 'stats-last.json' } catch { }
    }
    # Process objects below are only the two processes started by this script; never enumerate/kill by executable name.
    foreach ($ownedProcess in @($desktop, $api)) {
        if ($null -ne $ownedProcess) {
            if (-not $ownedProcess.HasExited) { $ownedProcess.Kill(); $ownedProcess.WaitForExit() }
            if ($ownedProcess -eq $desktop) { $desktopExit = $ownedProcess.ExitCode } else { $apiExit = $ownedProcess.ExitCode }
        }
    }
    if (Test-Path $dataDir) {
        Save-Evidence @{ passed = $passed; consumerCount = $ConsumerCount; desktopExitCode = $desktopExit; sampleExitCode = $apiExit;
            sampleStoppedByTest = $true; dataDirectory = $dataDir } 'run-summary.json'
    }
    $env:AUTOMAN_DATA_DIR = $previousDataDir
    Write-Output "Process exits: desktop=$desktopExit; sample=$apiExit (sample terminated by fixture cleanup)."
    Write-Output "Test data: $dataDir"
}
