using System.Collections.Concurrent;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AutoMan.Core;
using AutoMan.Desktop.Browser;
using AutoMan.Desktop.Configuration;
using AutoMan.Desktop.Services;
using AutoMan.Desktop.Workflows;
using Serilog;

namespace AutoMan.Desktop.Tests;

public static class BrowserRuntimeTests
{
    // Opt in with an existing local Chromium. Both the API and HTML use the same ephemeral loopback port.
    public static async Task RunBrowserAsync(string chromium)
    {
        using var directory = new TestDirectory();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(65));
        var token = deadline.Token;
        var configPath = Path.Combine(directory.Path, "appsettings.json");
        File.WriteAllText(configPath, "{}");
        var settings = new BrowserSettingsStore(ApplicationConfiguration.Load(configPath), Log.Logger);
        var profile = new BrowserOptions
        {
            ExecutablePath = Path.GetFullPath(chromium), Mobile = false, DeviceScaleFactor = 1,
            Width = 800, Height = 600, MinAvailableMemoryMb = 0, LaunchConcurrency = 1,
            ActionTimeoutSeconds = 3, NavigationTimeoutSeconds = 10, ExecutionTimeoutSeconds = 20
        };
        settings.Save(profile);
        var admission = new BrowserAdmission(settings);
        var runtime = new BrowserRuntime(admission, settings, Log.Logger);
        var processor = new PlaywrightTaskProcessor(new PlaywrightDriverFactory(), new ChromiumTaskExecution(),
            Log.Logger, settings, runtime);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var origin = $"http://{listener.LocalEndpoint}";
        var server = ServeAsync(listener, origin, token);
        try
        {
            var url = origin + "/test?q=private-query";
            var task = DebugRequest.ParseTask(url, """{"steps":[{"action":"text","selector":"#state"}]}""");
            var request = new DebugRequest(task, profile, Headless: true, KeepOpen: false, Blank: false);
            var events = new ConcurrentQueue<DebugEvent>();
            await processor.RunAsync(request, events.Enqueue, token);
            var success = runtime.Snapshot().Single();
            Check(success is { Status: "已完成", Headless: true, Host: "127.0.0.1", ConsumerId: 0, Ended: not null,
                BrowserVersion.Length: > 0, Screenshot: null, Trace: null }, "Debug execution did not finish cleanly.");
            Check(!events.Any(e => e.Message.Contains("private-query") || e.Message.Contains("private-console")),
                "Debug events exposed the query string or sensitive console output.");
            Check(events.Any(e => e is { Category: "结果", Message: "fresh" }) && events.Any(e => e.Category == "网络"),
                "Missing the page result or network event.");
            // The project's custom Chromium 125 may not emit any console events.
            if (!events.Any(e => e.Category == "控制台") && success.BrowserVersion!.StartsWith("125."))
            {
                Check(events.Any(e => e.Message.Contains("控制台事件")), "Missing custom kernel warning.");
                Console.WriteLine($"WARN Chromium {success.BrowserVersion} did not forward console messages.");
            }
            else
                Check(events.Any(e => e.Category == "控制台" && e.Message.Contains("省略")),
                    "The sensitive console message did not reach the debug pane in redacted form.");

            var sample = request with { Task = DebugRequest.ParseTask(null, DebugSample.TaskJson) };
            await processor.RunAsync(sample, events.Enqueue, token);
            Check(events.Any(e => e is { Category: "结果", Message: "AutoMan" }), "Offline form workflow failed.");

            var failure = request with
            {
                Options = profile with { CaptureOnFailure = true, RecordTrace = true },
                Task = DebugRequest.ParseTask(url, """
                    {"steps":[{"action":"assertText","selector":"#state","value":"impossible","timeoutMs":350}]}
                    """)
            };
            await ExpectAsync<WorkflowAssertionException>(() => processor.RunAsync(failure, events.Enqueue, token));
            var failed = runtime.Snapshot().Single(r => r.Status == "失败");
            Check(failed.Ended != null && failed.Detail.Contains("断言"), "A failed assertion lost its reason.");
            VerifyScreenshot(failed.Screenshot, directory.Path);
            Check(Path.GetDirectoryName(failed.Trace) == BrowserRuntime.DirectoryPath, "No trace was saved in diagnostics.");
            using (var trace = ZipFile.OpenRead(failed.Trace!))
                Check(trace.Entries.Any(e => e.Name.EndsWith(".trace")), "Trace archive does not contain a Playwright trace.");

            await StopDebugDuringQueueAsync(request, processor, runtime, origin, directory.Path, token);
            await StopOneUvAsync(processor, runtime, origin, token);
            var history = new BrowserRuntime(admission, settings, Log.Logger).Snapshot();
            Check(history.Length == 8 && history.All(r => r.Ended != null) && admission.Launching == 0 &&
                  history.Single(r => r.Id == failed.Id).Trace == failed.Trace,
                "Some executions or traces were lost after reloading the journal, or a launch slot leaked.");
            Check(!JsonSerializer.Serialize(history).Contains("private-query"), "The runtime journal leaked a URL query.");
        }
        finally
        {
            await deadline.CancelAsync();
            await server;
        }
    }

    private static async Task StopDebugDuringQueueAsync(DebugRequest request, PlaywrightTaskProcessor processor,
        BrowserRuntime runtime, string origin, string directory, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var debug = processor.RunAsync(request with { KeepOpen = true }, e =>
        {
            if (e.Message == "等待关闭") ready.TrySetResult();
        }, stop.Token);
        try
        {
            if (await Task.WhenAny(ready.Task, debug) == debug) await debug;
            var held = runtime.Snapshot().Single(r => r.ConsumerId == 0 && r.Ended == null);
            var path = await processor.CaptureAsync(token);
            VerifyScreenshot(path, directory);
            await ExpectAsync<InvalidOperationException>(() => processor.RunAsync(request, _ => { }, token));

            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finished = new TaskCompletionSource<RunnerSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var runner = new TaskRunnerFactory(playwright: processor).Create(new RunnerOptions
            {
                DemoMode = false, HiddenMode = true, ConsumerCount = 1, FetchUrl = origin + "/queue",
                FetchIntervalMs = 60000, RequestTimeoutSeconds = 5
            });
            void OnActivity(string level, string message)
            {
                if (runtime.Snapshot().Any(r => r.ConsumerId == 1 && r.Ended == null)) started.TrySetResult();
            }
            runtime.Activity += OnActivity;
            runner.SnapshotChanged += snapshot =>
            {
                if (snapshot.Succeeded + snapshot.Failed > 0) finished.TrySetResult(snapshot);
            };
            var running = runner.RunAsync(stop.Token);
            try { await started.Task.WaitAsync(token); }
            finally { runtime.Activity -= OnActivity; }
            Check(runtime.Stop(held.Id), "The active debug execution could not be stopped.");
            await ExpectAsync<OperationCanceledException>(() => debug);
            Check(!runtime.Stop(held.Id) && runtime.Snapshot().Single(r => r.Id == held.Id) is
                { Status: "已停止", Ended: not null } stopped && stopped.Screenshot == path,
                "Stopping a debug execution did not preserve the manual screenshot or release the session.");
            await ExpectAsync<InvalidOperationException>(() => processor.CaptureAsync(token));
            var result = await finished.Task.WaitAsync(token);
            await stop.CancelAsync();
            await running;
            var queue = runtime.Snapshot().Where(r => r.ConsumerId == 1).OrderBy(r => r.Uv).ToArray();
            Check(result is { Succeeded: 1, Failed: 0, UvSucceeded: 2, UvFailed: 0 } && queue.Length == 2 &&
                  queue.All(r => r is { Headless: true, UvCount: 2, Status: "已完成" }) &&
                  queue[0].Uv == 1 && queue[0].Cleanup?.Contains("复用") == true &&
                  queue[1].Uv == 2 && queue[1].Cleanup == "浏览器已关闭",
                "Stopping debug interrupted the queue or one of the UV contexts inherited state.");
        }
        finally
        {
            await stop.CancelAsync();
            try { await debug; } catch (OperationCanceledException) { }
        }
    }

    private static async Task StopOneUvAsync(PlaywrightTaskProcessor processor, BrowserRuntime runtime, string origin,
        CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        await using var runner = new TaskRunnerFactory(playwright: processor).Create(new RunnerOptions
        {
            DemoMode = false, HiddenMode = true, ConsumerCount = 1, FetchUrl = origin + "/queue",
            FetchIntervalMs = 60000, RequestTimeoutSeconds = 5
        });
        var finished = new TaskCompletionSource<RunnerSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.SnapshotChanged += snapshot =>
        {
            if (snapshot.Succeeded + snapshot.Failed > 0) finished.TrySetResult(snapshot);
        };
        var stopped = Guid.Empty;
        void StopFirst(string level, string message)
        {
            var first = runtime.Snapshot().FirstOrDefault(r => r is { Ended: null, ConsumerId: 1, Uv: 1, Stage: "浏览器已就绪" });
            if (first != null && runtime.Stop(first.Id)) stopped = first.Id;
        }
        runtime.Activity += StopFirst;
        var running = runner.RunAsync(stop.Token);
        try
        {
            var result = await finished.Task.WaitAsync(token);
            Check(result is { Failed: 1, Succeeded: 0, UvSucceeded: 1, UvFailed: 1 } &&
                  runtime.Snapshot().Single(r => r.Id == stopped) is { Status: "已停止", Ended: not null } &&
                  runtime.Snapshot().First() is { Uv: 2, Status: "已完成" } && !running.IsCompleted,
                "Stopping one UV should mark its parent failed and let the next UV finish on the same queue.");
        }
        finally
        {
            runtime.Activity -= StopFirst;
            await stop.CancelAsync();
            await running;
        }
    }

    private static void VerifyScreenshot(string? path, string directory)
    {
        Check(path != null && Path.GetDirectoryName(path) == Path.Combine(directory, "diagnostics") &&
              File.ReadAllBytes(path).AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }),
            "The screenshot was missing, not a PNG or written outside the test directory.");
    }

    private static async Task ServeAsync(TcpListener listener, string origin, CancellationToken token)
    {
        var connections = new List<Task>();
        try
        {
            while (true)
                connections.Add(RespondAsync(await listener.AcceptTcpClientAsync(token), origin, token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        await Task.WhenAll(connections);
    }

    private static async Task RespondAsync(TcpClient client, string origin, CancellationToken token)
    {
        using var connection = client;
        try
        {
            var stream = connection.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII);
            if (await reader.ReadLineAsync(token) is not { } line) return;
            while (await reader.ReadLineAsync(token) is { Length: > 0 }) { }
            var fetch = line.StartsWith("GET /queue ");
            var content = fetch ? JsonSerializer.Serialize(new
            {
                id = "queue", uv = 2, url = origin + "/test",
                steps = new[] { new { action = "assertText", selector = "#state", value = "fresh" } }
            }) : """
                <!doctype html><link rel="icon" href="data:,"><p id="state"></p>
                <script>
                  document.querySelector('#state').textContent = document.cookie || localStorage.getItem('seen') ? 'shared' : 'fresh';
                  document.cookie = 'seen=1';
                  localStorage.setItem('seen', '1');
                  console.log('token=private-console');
                </script>
                """;
            var type = fetch ? "application/json" : "text/html";
            var body = Encoding.UTF8.GetBytes(content);
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                $"HTTP/1.1 200 OK\r\nContent-Type: {type}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"), token);
            await stream.WriteAsync(body, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (IOException) { /* The browser may close a speculative connection. */ }
    }

    private static async Task ExpectAsync<T>(Func<Task> operation) where T : Exception
    {
        try { await operation(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }
}
