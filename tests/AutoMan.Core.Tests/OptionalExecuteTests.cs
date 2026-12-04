using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using AutoMan.Core;

internal static class OptionalExecuteTests
{
    private static RunnerOptions Options() => new()
    {
        DemoMode = false, FetchUrl = "https://fixture.test/fetch", ConsumerCount = 1,
        QueueCapacity = 2, PollIntervalMs = 10, IpUrl = "https://fixture.test/ip",
        DeviceUrl = "https://fixture.test/device"
    };
    private static HttpResponseMessage Json(string value) => new(HttpStatusCode.OK)
        { Content = new StringContent(value, Encoding.UTF8, "application/json") };
    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }
    private static async Task Until(Func<bool> predicate)
    {
        var watch = Stopwatch.StartNew();
        while (!predicate())
        {
            if (watch.ElapsedMilliseconds > 5000) throw new Exception("Optional endpoint assertion timed out.");
            await Task.Delay(5);
        }
    }
    private static void Invalid(Action action)
    {
        try { action(); } catch (ArgumentException) { return; }
        throw new Exception("Expected invalid options to fail validation.");
    }

    public static async Task Validation()
    {
        var options = Options();
        options.Validate();
        options.Validate(requireExecuteUrl: false);
        Invalid(() => options.Validate(requireExecuteUrl: true));
        var store = new RuntimeOptionsStore(options);
        store.Update(options);
        Check(store.Current.ExecuteUrl == "" && store.Version == 1, "Empty endpoint was not retained by runtime store.");
        foreach (var url in new[] { "relative", "file:///execute", " " })
        {
            options.ExecuteUrl = url;
            Invalid(options.Validate);
            Invalid(() => store.Update(options));
        }
        options.ExecuteUrl = "https://fixture.test/execute";
        options.Validate();
        options.Validate(requireExecuteUrl: true);
        store.Update(options);
        options.ExecuteUrl = "";
        store.Update(options);
        Check(store.Current.ExecuteUrl == "", "Runtime store rejected removing legacy endpoint.");
        options.FetchUrl = "";
        Invalid(options.Validate);

        // The UI's minimal HTTP configuration has no execution or result endpoint.
        var minimal = new RunnerOptions { DemoMode = false, FetchUrl = "https://fixture.test/fetch", PollIntervalMs = 10 };
        minimal.Validate();
        int gets = 0, posts = 0;
        using var client = new HttpClient(new Handler((request, _) =>
        {
            if (request.Method != HttpMethod.Get) Interlocked.Increment(ref posts);
            return Task.FromResult(Interlocked.Increment(ref gets) == 1 ? Json("{\"id\":\"minimal\"}") : Json("null"));
        })) { BaseAddress = new Uri(minimal.FetchUrl) };
        await using var runner = new TaskRunner(minimal, client);
        var probe = new Probe(runner);
        using var stop = new CancellationTokenSource();
        var run = runner.RunAsync(stop.Token);
        await Until(() => probe.Last.Succeeded == 1);
        stop.Cancel(); await run.WaitAsync(TimeSpan.FromSeconds(2));
        Check(posts == 0 && probe.Last is { Fetched: 1, Failed: 0, UvSucceeded: 1, State: "Stopped" },
            "Minimal HTTP configuration attempted an execution/result POST or lost completion.");
    }

    public static async Task Resources()
    {
        var options = Options();
        options.ResultUrl = "https://fixture.test/result";
        options.UvIntervalMs = 160;
        options.ExecutionIntervalMs = 200;
        options.Multiplier = 2;
        var store = new RuntimeOptionsStore(options);
        var clock = Stopwatch.StartNew();
        var ipTimes = new ConcurrentQueue<long>();
        var results = new ConcurrentQueue<TaskResult>();
        var unexpected = new ConcurrentQueue<string>();
        int fetches = 0, devices = 0;
        using var client = new HttpClient(new Handler(async (request, token) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get)
            {
                if (path == "/fetch") return Interlocked.Increment(ref fetches) == 1
                    ? Json("[{\"id\":\"multi\",\"uv\":3},{\"id\":\"single\"}]") : Json("null");
                if (path == "/ip") { ipTimes.Enqueue(clock.ElapsedMilliseconds); return Json("{\"ip\":\"203.0.113.1\"}"); }
                if (path == "/device") { Interlocked.Increment(ref devices); return Json("device-resource"); }
            }
            if (request.Method == HttpMethod.Post && path == "/result")
            {
                results.Enqueue(JsonSerializer.Deserialize<TaskResult>(await request.Content!.ReadAsStringAsync(token),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web))!);
                return new(HttpStatusCode.NoContent);
            }
            unexpected.Enqueue($"{request.Method} {request.RequestUri}");
            return new(HttpStatusCode.BadRequest);
        })) { BaseAddress = new Uri(options.FetchUrl) };
        await using var runner = new TaskRunner(options, client, runtimeOptions: store);
        var probe = new Probe(runner);
        using var stop = new CancellationTokenSource();
        var run = runner.RunAsync(stop.Token);
        await Until(() => results.Count == 2 && probe.Last.Succeeded == 2);
        stop.Cancel(); await run.WaitAsync(TimeSpan.FromSeconds(2));
        Check(unexpected.IsEmpty, "Empty endpoint generated HTTP or incorrectly posted fetch URL: " + string.Join(", ", unexpected));
        Check(devices == 4 && ipTimes.Count == 4, "Resources were not acquired for every UV.");
        var times = ipTimes.ToArray();
        Check(times[1] - times[0] >= 65 && times[2] - times[1] >= 65, "No-endpoint UV interval/multiplier was skipped.");
        Check(times[3] - times[2] >= 85, "No-endpoint parent execution interval/multiplier was skipped.");
        Check(results.Single(x => x.TaskId == "multi") is { Success: true, UvCount: 3, UvSucceeded: 3, UvFailed: 0 }
            && results.Single(x => x.TaskId == "single") is { Success: true, UvCount: null }, "Expected one aggregate result callback per parent.");
        Check(probe.Last is { Fetched: 2, Succeeded: 2, Failed: 0, UvSucceeded: 4, UvFailed: 0, UvActive: 0, Active: 0, State: "Stopped" }, "Preparation counters differ.");
        Check(probe.Logs.Count(x => x.Contains("Resources prepared; no execution endpoint configured", StringComparison.Ordinal)) == 4,
            "Missing explicit resource preparation logs.");
        Check(probe.Logs.All(x => !x.StartsWith("Execution completed", StringComparison.Ordinal))
            && probe.Logs.Count(x => x.StartsWith("Resource preparation completed", StringComparison.Ordinal)) == 2,
            "No-endpoint logs incorrectly claimed execution.");
    }

    public static async Task Cancellation()
    {
        foreach (var stage in new[] { "context", "uv-wait", "parent-wait" })
        {
            var options = Options();
            options.ResultUrl = "https://fixture.test/result";
            options.UvIntervalMs = stage == "uv-wait" ? 60_000 : 0;
            options.ExecutionIntervalMs = stage == "parent-wait" ? 60_000 : 0;
            var contextEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int fetches = 0, ips = 0, posts = 0, contextCanceled = 0;
            using var client = new HttpClient(new Handler(async (request, token) =>
            {
                var path = request.RequestUri!.AbsolutePath;
                if (request.Method == HttpMethod.Post)
                {
                    Check(path == "/result", "Unexpected execution POST with no endpoint.");
                    Interlocked.Increment(ref posts);
                    return new(HttpStatusCode.NoContent);
                }
                if (path == "/fetch") return Interlocked.Increment(ref fetches) == 1
                    ? Json(stage == "parent-wait" ? "[{\"id\":\"one\"},{\"id\":\"two\"}]" : "{\"id\":\"multi\",\"uv\":3}") : Json("null");
                if (path == "/ip") Interlocked.Increment(ref ips);
                if (path == "/device" && stage == "context")
                {
                    contextEntered.TrySetResult();
                    try { await Task.Delay(Timeout.Infinite, token); }
                    finally { if (token.IsCancellationRequested) Interlocked.Increment(ref contextCanceled); }
                }
                return Json("{}");
            })) { BaseAddress = new Uri(options.FetchUrl) };
            await using var runner = new TaskRunner(options, client);
            var probe = new Probe(runner);
            using var stop = new CancellationTokenSource();
            var run = runner.RunAsync(stop.Token);
            if (stage == "context") await contextEntered.Task;
            else if (stage == "uv-wait") await Until(() => probe.Last is { UvSucceeded: 1, UvActive: 0 });
            else await Until(() => posts == 1 && probe.Last is { Succeeded: 1, Active: 0 });
            var watch = Stopwatch.StartNew();
            stop.Cancel(); await run.WaitAsync(TimeSpan.FromSeconds(2));
            Check(watch.ElapsedMilliseconds < 1500 && ips == 1, "Preparation cancellation was delayed or allowed another UV/parent.");
            Check(probe.Last is { Failed: 0, UvFailed: 0, Active: 0, UvActive: 0, State: "Stopped" }, "Cancellation fabricated failures or retained active counts.");
            Check(stage == "parent-wait" ? probe.Last.Succeeded == 1 && posts == 1 : probe.Last.Succeeded == 0 && posts == 0,
                "Cancellation fabricated completion/callback or lost completed parent.");
            Check(stage != "context" || contextCanceled == 1, "Cancellation did not reach resource GET.");
        }
    }
}
