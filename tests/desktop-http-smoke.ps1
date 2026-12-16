param([switch]$WithoutExecuteUrl)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
$base = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$dataDir = Join-Path $base "artifacts/test-data/http-desktop-$([guid]::NewGuid().ToString('N'))"
$previousDataDir = $env:AUTOMAN_DATA_DIR
$api = $null
$desktop = $null
try {
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $listener.Start()
    $port = $listener.LocalEndpoint.Port
    $listener.Stop()
    $apiUrl = "http://127.0.0.1:$port"
    $taskCount = if ($WithoutExecuteUrl) { 4 } else { 40 }
    $apiArgs = @('--urls', $apiUrl, '--SeedCount', $taskCount)
    if ($WithoutExecuteUrl) { $apiArgs += @('--BrowserTaskUrl', "$apiUrl/testing/browser-page") }
    $api = Start-Process (Join-Path $base 'samples/AutoMan.SampleApi/bin/Release/net10.0/AutoMan.SampleApi.exe') -ArgumentList $apiArgs -PassThru -WindowStyle Hidden
    $ready = $false
    for ($i = 0; $i -lt 100; $i++) {
        try { $null = Invoke-RestMethod $apiUrl -TimeoutSec 1; $ready = $true; break }
        catch { Start-Sleep -Milliseconds 100 }
    }
    if (-not $ready) { throw 'Sample API did not start.' }
    $null = New-Item -ItemType Directory -Path $dataDir -Force
    $settings = @{
        DemoMode = $false
        FetchUrl = "$apiUrl/tasks/next"
        ExecuteUrl = "$apiUrl/tasks/execute"
        ResultUrl = "$apiUrl/tasks/result"
        ConsumerCount = 4
        QueueCapacity = 10
        PollIntervalMs = 100
        RequestTimeoutSeconds = 10
    }
    if ($WithoutExecuteUrl) {
        $settings.Remove('ExecuteUrl')
        $settings.HiddenMode = $true
        $settings.IpUrl = "$apiUrl/resources/ip"
        $settings.DeviceUrl = "$apiUrl/resources/device"
    }
    $expectedSuccess = if ($WithoutExecuteUrl) { $taskCount } else { 36 }
    $expectedFailure = if ($WithoutExecuteUrl) { 0 } else { 4 }
    [IO.File]::WriteAllText((Join-Path $dataDir 'settings.json'), ($settings | ConvertTo-Json))
    $env:AUTOMAN_DATA_DIR = $dataDir
    $desktop = Start-Process (Join-Path $base 'src/AutoMan.Desktop/bin/Release/net10.0-windows/AutoMan.exe') -PassThru
    if (-not $desktop.WaitForInputIdle(15000)) { throw 'Desktop did not become idle.' }
    $window = $null
    for ($i = 0; $i -lt 100; $i++) {
        $desktop.Refresh()
        if ($desktop.MainWindowHandle -ne 0) {
            $window = [System.Windows.Automation.AutomationElement]::FromHandle($desktop.MainWindowHandle)
            break
        }
        Start-Sleep -Milliseconds 100
    }
    if ($null -eq $window) { throw 'Desktop window not found.' }
    function Find-Control([string]$id) {
        $condition = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $id)
        $window.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
    }
    $start = Find-Control 'StartButton'
    $start.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    $complete = $false
    for ($i = 0; $i -lt 150; $i++) {
        $stats = Invoke-RestMethod $apiUrl -TimeoutSec 2
        if ($stats.resultCount -eq $taskCount) { $complete = $true; break }
        Start-Sleep -Milliseconds 200
    }
    if (-not $complete) { throw "HTTP desktop run timed out: $($stats | ConvertTo-Json -Compress)" }
    if ($stats.pending -ne 0 -or $stats.active -ne 0) { throw 'HTTP final state mismatch.' }
    if ($WithoutExecuteUrl) {
        $phase = @($stats.phases | Where-Object phase -eq 'v1')[0]
        if ($stats.browserVisits -ne $taskCount -or $stats.maxActive -ne 0 -or @($stats.executions).Count -ne 0 -or
            $phase.ipRequests -ne $taskCount -or $phase.deviceRequests -ne $taskCount -or
            @($stats.callbacks | Where-Object success).Count -ne $taskCount) { throw 'Chromium execution, resource preparation, or callbacks did not match.' }
    } elseif ($stats.maxActive -ne 4) { throw 'HTTP concurrency mismatch.' }
    foreach ($metric in @(@('FetchedMetric', [string]$taskCount), @('SucceededMetric', [string]$expectedSuccess), @('FailedMetric', [string]$expectedFailure))) {
        # Result callbacks finish independently of the batched Dispatcher refresh.
        for ($attempt = 0; $attempt -lt 50; $attempt++) {
            $control = Find-Control $metric[0]
            if ($null -ne $control -and $control.Current.Name -eq $metric[1]) { break }
            Start-Sleep -Milliseconds 100
        }
        if ($attempt -eq 50) { throw "Metric mismatch: $($metric[0]), expected $($metric[1]), saw '$($control.Current.Name)'." }
    }
    if ($WithoutExecuteUrl) {
        Write-Output "PASS: desktop Playwright reached the local page for $taskCount tasks and reported each result; UI metrics match."
        function Wait-WorkbenchControl([string]$id) {
            for ($retry = 0; $retry -lt 120; $retry++) {
                $item = Find-Control $id
                if ($null -ne $item -and $item.Current.IsEnabled -and -not $item.Current.IsOffscreen) { return $item }
                Start-Sleep -Milliseconds 100
            }
            throw "Workbench control was not ready: $id"
        }
        function Invoke-WorkbenchButton([string]$id) {
            (Wait-WorkbenchControl $id).GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        }
        Invoke-WorkbenchButton 'SettingsNavButton'
        Invoke-WorkbenchButton 'BrowserSettingsTab'
        $launch = Wait-WorkbenchControl 'BrowserLaunchConcurrencyInput'
        if ($launch.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value -ne '2') {
            throw 'Browser settings did not bind to the shared store.'
        }
        Invoke-WorkbenchButton 'DebugNavButton'
        Invoke-WorkbenchButton 'DebugSampleButton'
        $headless = (Wait-WorkbenchControl 'DebugHeadlessToggle').GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
        if ($headless.Current.ToggleState -eq [System.Windows.Automation.ToggleState]::Off) { $headless.Toggle() }
        Invoke-WorkbenchButton 'DebugRunButton'
        $status = Wait-WorkbenchControl 'DebugStatus'
        for ($i = 0; $i -lt 150 -and $status.Current.Name -ne '等待关闭'; $i++) { Start-Sleep -Milliseconds 100 }
        if ($status.Current.Name -ne '等待关闭') { throw "Debug form did not finish: $($status.Current.Name)" }
        Invoke-WorkbenchButton 'DebugCaptureButton'
        $null = Wait-WorkbenchControl 'DebugOpenScreenshotButton'
        Invoke-WorkbenchButton 'MonitorNavButton'
        Invoke-WorkbenchButton 'StopBrowserRun'
        Invoke-WorkbenchButton 'DebugNavButton'
        $null = Wait-WorkbenchControl 'DebugRunButton'
        $diagnostics = Join-Path $dataDir 'diagnostics'
        $history = @(Get-ChildItem $diagnostics -Filter 'runs-*.jsonl' | ForEach-Object {
            foreach ($line in [IO.File]::ReadAllLines($_.FullName)) { $line | ConvertFrom-Json }
        })
        $held = @($history | Where-Object ConsumerId -eq 0)
        if ($history.Count -ne ($taskCount + 1) -or $held.Count -ne 1 -or $held[0].Status -ne '已停止' -or
            -not [IO.File]::Exists($held[0].Screenshot)) { throw 'Monitor history or debug capture mismatch.' }
        Invoke-WorkbenchButton 'LogsNavButton'
        Invoke-WorkbenchButton 'PauseLogButton'
        $null = Wait-WorkbenchControl 'LogSearchInput'
        Invoke-WorkbenchButton 'HomeNavButton'
        $null = Wait-WorkbenchControl 'StopButton'
        if ((Invoke-RestMethod $apiUrl -TimeoutSec 2).resultCount -ne $taskCount) { throw 'Debug run changed queue callbacks.' }
        Write-Output 'PASS: browser settings, offline debug form, PNG, isolated stop, history, log viewer and active queue.'
    } else {
        Write-Output 'PASS: desktop HTTP DI pipeline processed 40 tasks, 36 succeeded, 4 failed; UI metrics match.'
        Write-Output 'PASS: 4 concurrent consumers and 40 result callbacks against real sample API.'
    }
    $stop = Find-Control 'StopButton'
    $stop.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    for ($i = 0; $i -lt 50 -and -not $start.Current.IsEnabled; $i++) { Start-Sleep -Milliseconds 100 }
    if (-not $start.Current.IsEnabled) { throw 'HTTP session did not stop.' }
    $null = $desktop.CloseMainWindow()
    if (-not $desktop.WaitForExit(10000)) { throw 'HTTP desktop shutdown timed out.' }
    if ($desktop.ExitCode -ne 0) { throw "HTTP desktop shutdown exit code: $($desktop.ExitCode)" }
    $events = @(Get-ChildItem (Join-Path $dataDir 'logs') -Filter '*.jsonl' | ForEach-Object {
        foreach ($line in [IO.File]::ReadAllLines($_.FullName)) { $line | ConvertFrom-Json }
    })
    $summary = @($events | Where-Object { $_.MessageTemplate -like 'Session completed*' })
    $warnings = @($events | Where-Object { $_.Level -eq 'Warning' -and $_.Properties.EngineMessage -like 'Execution failed*' })
    if ($summary.Count -ne 1 -or $summary[0].Properties.Succeeded -ne $expectedSuccess -or $summary[0].Properties.Failed -ne $expectedFailure -or $warnings.Count -ne $expectedFailure) { throw 'HTTP Serilog counts or warning levels mismatch.' }
    if ($summary[0].Properties.Reported -ne $taskCount -or $summary[0].Properties.ReportFailed -ne 0) { throw 'Separate callback counters mismatch.' }
    Write-Output 'PASS: Serilog execution warnings and structured summary match HTTP outcomes.'
    Write-Output "Test data: $dataDir"
} finally {
    foreach ($ownedProcess in @($desktop, $api)) {
        if ($null -ne $ownedProcess -and -not $ownedProcess.HasExited) { $ownedProcess.Kill(); $ownedProcess.WaitForExit() }
    }
    $env:AUTOMAN_DATA_DIR = $previousDataDir
}
