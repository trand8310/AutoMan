$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Net.Http
$exe = Join-Path $PSScriptRoot '../samples/AutoMan.SampleApi/bin/Release/net10.0/AutoMan.SampleApi.exe'
$listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, 0)
$listener.Start()
$port = $listener.LocalEndpoint.Port
$listener.Stop()
$url = "http://127.0.0.1:$port"
$process = Start-Process -FilePath $exe -ArgumentList '--urls', $url -PassThru -WindowStyle Hidden
$client = [System.Net.Http.HttpClient]::new()
try {
    $ready = $false
    for ($i = 0; $i -lt 100; $i++) {
        try {
            $status = Invoke-RestMethod $url -TimeoutSec 1
            $ready = $true
            break
        } catch { Start-Sleep -Milliseconds 100 }
    }
    if (-not $ready) { throw 'Sample API did not start.' }
    $requests = @()
    $items = @()
    for ($i = 0; $i -lt 4; $i++) {
        $item = Invoke-RestMethod "$url/tasks/next"
        $items += $item
        $body = [System.Net.Http.StringContent]::new(($item | ConvertTo-Json -Depth 10), [System.Text.Encoding]::UTF8, 'application/json')
        $requests += @{ Task = $client.PostAsync("$url/tasks/execute", $body); Body = $body }
    }
    foreach ($request in $requests) {
        try {
            $response = $request.Task.GetAwaiter().GetResult()
            try { $null = $response.EnsureSuccessStatusCode() } finally { $response.Dispose() }
        } finally { $request.Body.Dispose() }
    }
    foreach ($item in $items) {
        $body = @{taskId=$item.id; success=$true; error=$null; consumerId=1; finishedAt=[DateTimeOffset]::UtcNow.ToString('O')} | ConvertTo-Json
        $null = Invoke-RestMethod "$url/tasks/result" -Method Post -ContentType 'application/json' -Body $body
    }
    $status = Invoke-RestMethod $url
    if ($status.maxActive -ne 4 -or $status.resultCount -ne 4 -or $status.pending -ne 36) {
        throw "Unexpected API status: $($status | ConvertTo-Json -Compress)"
    }
    Write-Output 'PASS: sample HTTP fetch, 4 concurrent executions, 4 result callbacks.'
} finally {
    $client.Dispose()
    if (-not $process.HasExited) { $process.Kill(); $process.WaitForExit() }
}
