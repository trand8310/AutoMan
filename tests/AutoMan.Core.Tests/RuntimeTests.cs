using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using AutoMan.Core;

internal static class RuntimeTests
{
    private static RunnerOptions Options() => new()
    {
        DemoMode = false, ConsumerCount = 1, QueueCapacity = 2, PollIntervalMs = 10,
        FetchUrl = "https://fixture.test/old-fetch", ExecuteUrl = "https://fixture.test/old-execute",
        ResultUrl = "https://fixture.test/old-result", IpUrl = "https://fixture.test/old-ip",
        DeviceUrl = "https://fixture.test/old-device", BearerToken = "old-secret-sentinel"
    };
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
        { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    private static async Task Until(Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.ElapsedMilliseconds > 5000) throw new Exception("Timed out waiting for runtime assertion.");
            await Task.Delay(5);
        }
    }
    private static async Task Stop(CancellationTokenSource stop, Task run)
    {
        stop.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(2));
    }

    public static Task Store()
    {
        var defaults = new RunnerOptions();
        Check(defaults.IpUrl == "" && defaults.DeviceUrl == "" && defaults.Multiplier == 1 && defaults.ExecutionIntervalMs == 0, "Runtime defaults differ.");
        var wire = JsonSerializer.Serialize(new TaskItem("default", Payload: JsonSerializer.SerializeToElement<object?>(null)), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Check(!wire.Contains("context"), "Null context changed default HTTP protocol.");
        var original = Options();
        var store = new RuntimeOptionsStore(original);
        original.BearerToken = "mutated";
        Check(store.Current.BearerToken == "old-secret-sentinel", "Constructor retained mutable options.");
        var returned = store.Current;
        returned.Multiplier = 20;
        Check(store.Current.Multiplier == 1 && store.Version == 0, "Current is not defensive.");
        long eventVersion = 0;
        store.Changed += _ => throw new Exception("observer");
        store.Changed += version => eventVersion = version;
        var next = store.Current;
        next.Multiplier = 2;
        store.Update(next);
        next.Multiplier = 3;
        Check(store.Current.Multiplier == 2 && store.Version == 1 && eventVersion == 1, "Atomic update/observer isolation failed.");
        foreach (var mutation in new Action<RunnerOptions>[]
        {
            x => x.Multiplier = double.NaN, x => x.Multiplier = double.PositiveInfinity,
            x => x.Multiplier = .099, x => x.Multiplier = 100.01,
            x => x.ExecutionIntervalMs = -1, x => x.ExecutionIntervalMs = 3_600_001,
            x => x.IpUrl = "file:///secret", x => x.DeviceUrl = "relative",
            x => x.IpUrl = " ", x => x.BearerToken = "bad\r\nheader"
        })
        {
            var invalid = store.Current;
            mutation(invalid);
            var threw = false;
            try { store.Update(invalid); } catch (ArgumentException) { threw = true; }
            Check(threw && store.Version == 1 && store.Current.Multiplier == 2, "Invalid update was published.");
        }
        var bounds = store.Current;
        bounds.Multiplier = .1; bounds.ExecutionIntervalMs = 3_600_000;
        store.Update(bounds);
        bounds.Multiplier = 100; bounds.ExecutionIntervalMs = 0;
        store.Update(bounds);
        Parallel.For(0, 200, _ => store.Update(bounds));
        Check(store.Version == 203 && store.Current.Multiplier == 100, "Concurrent publications lost versions.");
        return Task.CompletedTask;
    }

    public static async Task HotTasks()
    {
        var options = Options();
        var store = new RuntimeOptionsStore(options);
        var entered = Signal(); var release = Signal();
        var observations = new ConcurrentQueue<(string Path, string? Token, string Body)>();
        int gets = 0, ips = 0, reports = 0;
        using var client = new HttpClient(new Handler(async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var token = request.Headers.Authorization?.Parameter;
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            observations.Enqueue((path, token, body));
            if (path.EndsWith("fetch", StringComparison.Ordinal))
                return Interlocked.Increment(ref gets) == 1
                    ? Json("[{\"id\":\"a\",\"payload\":{}},{\"id\":\"b\",\"payload\":{}},{\"id\":\"c\",\"payload\":{}},{\"id\":\"d\",\"payload\":{}}]") : Json("null");
            if (path.EndsWith("ip", StringComparison.Ordinal))
            {
                if (Interlocked.Increment(ref ips) == 1) { entered.TrySetResult(); await release.Task.WaitAsync(ct); }
                return Json("203.0.113.77-private-ip-body");
            }
            if (path.EndsWith("device", StringComparison.Ordinal)) return Json("{\"deviceSecret\":\"private-device-body\"}");
            if (path.EndsWith("result", StringComparison.Ordinal)) Interlocked.Increment(ref reports);
            return new(HttpStatusCode.NoContent);
        }));
        await using var runner = new TaskRunner(options, client, runtimeOptions: store);
        var probe = new Probe(runner);
        using var stop = new CancellationTokenSource();
        var run = runner.RunAsync(stop.Token);
        await entered.Task;
        await Until(() => probe.Last.Queued == 2 && probe.Last.Fetched == 4);
        var update = store.Current;
        update.FetchUrl = "https://fixture.test/new-fetch";
        update.ExecuteUrl = "https://fixture.test/new-execute";
        update.ResultUrl = "https://fixture.test/new-result";
        update.IpUrl = "https://fixture.test/new-ip";
        update.DeviceUrl = "https://fixture.test/new-device";
        update.BearerToken = "new-secret-sentinel";
        update.ConsumerCount = 8; update.QueueCapacity = 50; update.DemoMode = true;
        update.Multiplier = 2; update.RequestTimeoutSeconds = 5;
        store.Update(update);
        await Task.Delay(40);
        Check(probe.Last is { Succeeded: 0, Active: 1, Queued: 2 }, "Update canceled work or replaced the engine.");
        release.TrySetResult();
        await Until(() => reports == 4 && probe.Last.Succeeded == 4 && observations.Any(x => x.Path == "/new-fetch"));
        await Stop(stop, run);
        var posts = observations.Where(x => x.Path.EndsWith("execute", StringComparison.Ordinal)).ToArray();
        Check(posts.Length == 4 && posts[0].Path == "/old-execute" && posts.Skip(1).All(x => x.Path == "/new-execute"), "Queued tasks failed to read fresh endpoints.");
        foreach (var entry in observations)
            Check(entry.Token == (entry.Path.StartsWith("/old-", StringComparison.Ordinal) ? "old-secret-sentinel" : "new-secret-sentinel"), "Mixed snapshot token and endpoint.");
        Check(observations.Count(x => x.Path == "/old-ip") == 1 && observations.Count(x => x.Path == "/old-device") == 1
            && observations.Count(x => x.Path == "/old-result") == 1, "In-flight enrichment/report switched snapshots.");
        for (var i = 0; i < posts.Length; i++)
        {
            using var document = JsonDocument.Parse(posts[i].Body);
            var context = document.RootElement.GetProperty("context");
            Check(context.GetProperty("configVersion").GetInt64() == (i == 0 ? 0 : 1), "Context version differs from task snapshot.");
            Check(context.GetProperty("multiplier").GetDouble() == 2, "Context multiplier did not read current runtime configuration.");
            Check(context.GetProperty("ip").GetString() == "203.0.113.77-private-ip-body", "Plain text context lost.");
            Check(context.GetProperty("device").GetProperty("deviceSecret").GetString() == "private-device-body", "JSON context lost.");
        }
        Check(probe.Last is { Fetched: 4, Succeeded: 4, Failed: 0, Active: 0 }, "Counters reset on runtime update.");
        Check(probe.Snapshots.All(x => x.Active <= 1 && x.Queued <= 2), "Static capacity/consumer settings changed.");
        Check(probe.Logs.All(x => !x.Contains("secret-sentinel") && !x.Contains("private-ip-body") && !x.Contains("private-device-body")), "Runtime secret leaked in log.");
    }

    public static async Task HotFetch()
    {
        var options = Options(); options.IpUrl = options.DeviceUrl = options.ResultUrl = ""; options.PollIntervalMs = 60_000;
        var store = new RuntimeOptionsStore(options);
        var entered = Signal(); var release = Signal();
        var calls = new ConcurrentQueue<(string Path, string? Token)>();
        int oldCalls = 0, newCalls = 0;
        using var client = new HttpClient(new Handler(async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            calls.Enqueue((path, request.Headers.Authorization?.Parameter));
            if (path == "/old-fetch")
            {
                Interlocked.Increment(ref oldCalls); entered.TrySetResult();
                await release.Task.WaitAsync(ct);
                Check(!ct.IsCancellationRequested, "Update canceled in-flight fetch.");
                return Json("null");
            }
            if (path == "/new-fetch") { Interlocked.Increment(ref newCalls); throw new HttpRequestException("secret-fetch-error"); }
            if (path == "/last-fetch") return Json("null");
            return new(HttpStatusCode.NoContent);
        }));
        await using var runner = new TaskRunner(options, client, runtimeOptions: store);
        var probe = new Probe(runner);
        using var stop = new CancellationTokenSource();
        var run = runner.RunAsync(stop.Token);
        await entered.Task;
        var update = store.Current; update.FetchUrl = "https://fixture.test/new-fetch"; update.BearerToken = "new-token";
        update.PollIntervalMs = 10;
        store.Update(update);
        release.TrySetResult();
        await Until(() => newCalls > 0 && probe.Logs.Any(x => x.Contains("Fetch failed")));
        var clock = Stopwatch.StartNew();
        update = store.Current; update.FetchUrl = "https://fixture.test/last-fetch";
        store.Update(update);
        await Until(() => calls.Any(x => x.Path == "/last-fetch"));
        Check(clock.ElapsedMilliseconds < 1000, "Retry wait did not wake.");
        // Update immediately after a request to exercise the capture-before-wait lost-wakeup boundary.
        update = store.Current; update.FetchUrl = "https://fixture.test/final-fetch"; update.PollIntervalMs = 10;
        store.Update(update);
        await Until(() => calls.Any(x => x.Path == "/final-fetch"));
        await Stop(stop, run);
        Check(oldCalls == 1 && calls.First().Token == "old-secret-sentinel" && calls.Skip(1).All(x => x.Token == "new-token"), "Fetch snapshot token changed in flight.");
        Check(probe.Logs.All(x => !x.Contains("secret-fetch-error")), "Fetch exception text logged.");
    }

    public static async Task Pacing()
    {
        var options = Options(); options.ExecuteUrl = options.IpUrl = options.DeviceUrl = options.ResultUrl = "";
        options.ExecutionIntervalMs = 60_000; options.Multiplier = 1;
        var store = new RuntimeOptionsStore(options);
        int gets = 0, processed = 0;
        var times = new ConcurrentQueue<long>();
        var clock = Stopwatch.StartNew();
        using var client = new HttpClient(new Handler((_, _) => Task.FromResult(Interlocked.Increment(ref gets) == 1
            ? Json("[{\"id\":\"1\"},{\"id\":\"2\"},{\"id\":\"3\"},{\"id\":\"4\"}]") : Json("null"))));
        var processor = new Processor((_, _) => { times.Enqueue(clock.ElapsedMilliseconds); Interlocked.Increment(ref processed); return Task.CompletedTask; });
        await using var runner = new TaskRunner(options, client, processor, store);
        var probe = new Probe(runner);
        using var stop = new CancellationTokenSource();
        var run = runner.RunAsync(stop.Token);
        await Until(() => probe.Last.Succeeded == 1);
        await Task.Delay(80);
        Check(processed == 1, "Interval did not throttle consumer.");
        var update = store.Current; update.Multiplier = 100;
        var changedAt = clock.ElapsedMilliseconds;
        store.Update(update);
        await Until(() => processed >= 2);
        Check(clock.ElapsedMilliseconds - changedAt < 1000, "Multiplier/interval update did not wake existing wait.");
        var first = times.ToArray();
        Check(first[1] - first[0] >= 540, "Effective interval is not interval/multiplier.");
        update = store.Current; update.ExecutionIntervalMs = 0;
        changedAt = clock.ElapsedMilliseconds;
        store.Update(update);
        await Until(() => probe.Last.Succeeded == 4);
        Check(clock.ElapsedMilliseconds - changedAt < 500, "Zero interval did not wake existing wait.");
        await Stop(stop, run);
        Check(processed == 4 && probe.Last.Fetched == 4, "Multiplier duplicated tasks or reset counts.");
    }

    public static async Task Timeouts()
    {
        var options = Options(); options.IpUrl = options.DeviceUrl = options.ResultUrl = "";
        options.RequestTimeoutSeconds = 1;
        var store = new RuntimeOptionsStore(options);
        var entered = Signal();
        int fetches = 0, executes = 0;
        long firstDuration = 0;
        using var client = new HttpClient(new Handler(async (request, ct) =>
        {
            if (request.Method == HttpMethod.Get) return Interlocked.Increment(ref fetches) == 1
                ? Json("[{\"id\":\"1\"},{\"id\":\"2\"}]") : Json("null");
            if (Interlocked.Increment(ref executes) == 1)
            {
                var elapsed = Stopwatch.StartNew();
                entered.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, ct); }
                finally { Interlocked.Exchange(ref firstDuration, elapsed.ElapsedMilliseconds); }
            }
            else await Task.Delay(1200, ct);
            return new(HttpStatusCode.NoContent);
        }));
        await using var runner = new TaskRunner(options, client, runtimeOptions: store);
        var probe = new Probe(runner);
        using var stop = new CancellationTokenSource();
        var run = runner.RunAsync(stop.Token);
        await entered.Task;
        var update = store.Current; update.RequestTimeoutSeconds = 3;
        store.Update(update);
        await Until(() => probe.Last is { Failed: 1, Succeeded: 1 });
        await Stop(stop, run);
        Check(firstDuration is >= 800 and < 2000 && executes == 2, "Update altered in-flight timeout or new task retained old timeout.");
    }

    public static async Task Contexts()
    {
        var options = Options(); options.ExecuteUrl = options.ResultUrl = ""; options.Multiplier = 3;
        int fetches = 0, ips = 0, processed = 0;
        using var client = new HttpClient(new Handler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("fetch")) return Task.FromResult(Interlocked.Increment(ref fetches) == 1 ? Json("[{\"id\":\"1\"},{\"id\":\"2\"}]") : Json("null"));
            if (path.EndsWith("ip") && Interlocked.Increment(ref ips) == 1) throw new HttpRequestException("secret-context-body");
            return Task.FromResult(path.EndsWith("ip") ? Json("{\"ip\":1}") : Json("plain-device"));
        }));
        var processor = new Processor((task, _) =>
        {
            Check(task.Context is { Multiplier: 3, ConfigVersion: 0 } && task.Context.Ip!.Value.GetProperty("ip").GetInt32() == 1
                && task.Context.Device!.Value.GetString() == "plain-device", "Local processor did not receive context.");
            Interlocked.Increment(ref processed); return Task.CompletedTask;
        });
        await using (var runner = new TaskRunner(options, client, processor))
        {
            var probe = new Probe(runner);
            using var stop = new CancellationTokenSource();
            var run = runner.RunAsync(stop.Token);
            await Until(() => probe.Last is { Failed: 1, Succeeded: 1 });
            await Stop(stop, run);
            Check(processed == 1 && probe.Logs.All(x => !x.Contains("secret-context-body")), "Context failure was not isolated/redacted.");
        }
        var demoOptions = new RunnerOptions { IpUrl = "https://fixture.test/ip", DeviceUrl = "https://fixture.test/device", Multiplier = 2 };
        int demoTasks = 0, demoHttp = 0;
        using var demoClient = new HttpClient(new Handler((_, _) => { Interlocked.Increment(ref demoHttp); throw new Exception("demo HTTP"); }));
        var demoProcessor = new Processor((task, _) =>
        {
            Check(task.Context is { Multiplier: 2, Ip: null, Device: null }, "Demo multiplier context differs.");
            Interlocked.Increment(ref demoTasks); return Task.CompletedTask;
        });
        await using var demo = new TaskRunner(demoOptions, demoClient, demoProcessor);
        using var demoStop = new CancellationTokenSource();
        var demoRun = demo.RunAsync(demoStop.Token);
        await Until(() => demoTasks >= 4);
        await Stop(demoStop, demoRun);
        Check(demoHttp == 0, "Demo enrichment accessed HTTP.");
    }
}
