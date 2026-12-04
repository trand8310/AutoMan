using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using AutoMan.Core;

internal static class UvTests
{
    private static RunnerOptions Options() => new()
    {
        DemoMode = false, ConsumerCount = 1, QueueCapacity = 2, PollIntervalMs = 10,
        FetchUrl = "https://fixture.test/fetch", ExecuteUrl = "https://fixture.test/execute"
    };
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static HttpResponseMessage Json(string value) => new(HttpStatusCode.OK)
        { Content = new StringContent(value, Encoding.UTF8, "application/json") };
    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static async Task Until(Func<bool> predicate)
    {
        var clock = Stopwatch.StartNew();
        while (!predicate())
        {
            if (clock.ElapsedMilliseconds > 5000) throw new Exception("UV test wait timed out.");
            await Task.Delay(5);
        }
    }
    private static async Task Stop(CancellationTokenSource stop, Task run)
    {
        stop.Cancel(); await run.WaitAsync(TimeSpan.FromSeconds(2));
    }

    public static Task Contracts()
    {
        var options = Options();
        Check(options.FetchIntervalMs == 0 && options.UvIntervalMs == 0, "Interval defaults differ.");
        foreach (var change in new Action<RunnerOptions>[] {
            o => o.FetchIntervalMs = -1, o => o.FetchIntervalMs = 3_600_001,
            o => o.UvIntervalMs = -1, o => o.UvIntervalMs = 3_600_001 })
        {
            var copy = Options(); change(copy);
            var threw = false;
            try { copy.Validate(); } catch (ArgumentOutOfRangeException) { threw = true; }
            Check(threw, "Interval range was accepted.");
        }
        options.FetchIntervalMs = options.UvIntervalMs = 3_600_000; options.Validate();
        var task = new TaskItem("old", "old", JsonSerializer.SerializeToElement(new { keep = 1 }));
        var context = new TaskExecutionContext(1, null, null, 0);
        var result = new TaskResult("old", true, null, 1, DateTimeOffset.UtcNow);
        var snapshot = new RunnerSnapshot(0, 0, 0, 0, 0, "Idle");
        Check(!JsonSerializer.Serialize(task, Web).Contains("uv"), "Default task UV changed protocol.");
        Check(!JsonSerializer.Serialize(context, Web).Contains("uv"), "Default context UV changed protocol.");
        Check(!JsonSerializer.Serialize(result, Web).Contains("uv"), "Default result UV changed protocol.");
        Check(snapshot.UvSucceeded == 0 && snapshot.UvFailed == 0 && snapshot.UvActive == 0, "UV counters defaults differ.");
        return Task.CompletedTask;
    }

    public static async Task Aliases()
    {
        var cases = new (string Json, int Count, int? Normalized)[]
        {
            ("{\"id\":\"a\",\"payload\":{\"keep\":17}}", 1, null),
            ("{\"id\":\"a\",\"UV\":\"2\",\"uvCount\":3,\"payload\":{\"uv\":4,\"keep\":17}}", 2, 2),
            ("{\"id\":\"a\",\"UVCOUNT\":\"2\",\"payload\":{\"uv\":3,\"keep\":17}}", 2, 2),
            ("{\"id\":\"a\",\"PAYLOAD\":{\"Uv\":\"2\",\"uvCount\":3,\"keep\":17}}", 2, 2),
            ("{\"id\":\"a\",\"payload\":{\"uVcOuNt\":2,\"keep\":17}}", 2, 2),
            ("{\"id\":\"a\",\"uv\":1,\"payload\":{\"uv\":null,\"keep\":17}}", 1, 1)
        };
        foreach (var sample in cases)
        {
            int gets = 0;
            var seen = new ConcurrentQueue<TaskItem>();
            using var client = new HttpClient(new Handler((_, _) => Task.FromResult(Interlocked.Increment(ref gets) == 1 ? Json(sample.Json) : Json("null"))));
            var processor = new Processor((task, _) => { seen.Enqueue(task); return Task.CompletedTask; });
            await using var runner = new TaskRunner(Options(), client, processor);
            var probe = new Probe(runner);
            using var stop = new CancellationTokenSource(); var run = runner.RunAsync(stop.Token);
            await Until(() => probe.Last.Succeeded == 1); await Stop(stop, run);
            Check(seen.Count == sample.Count && seen.All(x => x.Uv == sample.Normalized && x.Payload.GetProperty("keep").GetInt32() == 17), "UV alias/priority/payload clone wrong.");
            Check(sample.Count > 1 ? seen.All(x => x.Context?.UvCount == sample.Count) : seen.All(x => x.Context is null), "UV context compatibility wrong.");
        }
        // A large UV is parsed without scheduling 100000 operations: cancel its first execution.
        var entered = Signal(); int fetch = 0;
        using var boundClient = new HttpClient(new Handler((_, _) => Task.FromResult(++fetch == 1 ? Json("{\"id\":\"max\",\"uv\":100000}") : Json("null"))));
        var boundProcessor = new Processor(async (task, ct) => { Check(task.Uv == 100000, "Upper bound lost."); entered.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); });
        await using var boundRunner = new TaskRunner(Options(), boundClient, boundProcessor);
        using var boundStop = new CancellationTokenSource(); var boundRun = boundRunner.RunAsync(boundStop.Token);
        await entered.Task; await Stop(boundStop, boundRun);
    }

    public static async Task InvalidAliases()
    {
        var invalid = new[] { "null", "0", "-1", "100001", "1.5", "true", "{}", "[]", "\"bad\"", "\"1.5\"", "\"100001\"" };
        foreach (var location in new[] { "root-uv", "root-uvCount", "payload-uv", "payload-uvCount" })
        {
            int fetches = 0, processed = 0;
            var samples = invalid.Select(value => location switch
            {
                "root-uv" => $"{{\"id\":\"bad\",\"uv\":{value},\"uvCount\":1}}",
                "root-uvCount" => $"{{\"id\":\"bad\",\"uvCount\":{value},\"payload\":{{\"uv\":1}}}}",
                "payload-uv" => $"{{\"id\":\"bad\",\"payload\":{{\"uv\":{value},\"uvCount\":1}}}}",
                _ => $"{{\"id\":\"bad\",\"payload\":{{\"uvCount\":{value}}}}}"
            }).ToArray();
            // Reduce retry wall time while preserving the capped exponential behavior.
            var options = Options(); options.PollIntervalMs = 1;
            using var client = new HttpClient(new Handler((_, _) => {
                var i = Interlocked.Increment(ref fetches) - 1;
                // Empty successes between malformed samples reset exponential retry, so
                // all invalid forms are covered without a slow timing-dependent test.
                return Task.FromResult(Json(i / 2 < samples.Length ? (i % 2 == 0 ? samples[i / 2] : "null") : "{\"id\":\"ok\"}"));
            }));
            var processor = new Processor((_, _) => { Interlocked.Increment(ref processed); return Task.CompletedTask; });
            await using var runner = new TaskRunner(options, client, processor);
            var probe = new Probe(runner);
            using var stop = new CancellationTokenSource(); var run = runner.RunAsync(stop.Token);
            await Until(() => processed > 0); await Stop(stop, run);
            Check(probe.Logs.Count(x => x.StartsWith("Fetch failed")) == samples.Length, "Invalid explicit UV silently defaulted.");
            Check(probe.Last.Failed == 0 && probe.Last.Fetched > 0, "Malformed fetch created task failures.");
        }
    }

    public static async Task ExecutionAndSnapshot()
    {
        var options = Options(); options.IpUrl = "https://fixture.test/ip"; options.DeviceUrl = "https://fixture.test/device";
        options.ResultUrl = "https://fixture.test/result"; options.BearerToken = "old-token";
        options.UvIntervalMs = 60_000;
        var store = new RuntimeOptionsStore(options);
        int fetches = 0, ips = 0, devices = 0, executions = 0, callbacks = 0;
        var seen = new ConcurrentQueue<TaskItem>(); var reports = new ConcurrentQueue<TaskResult>();
        var first = Signal(); var release = Signal();
        using var client = new HttpClient(new Handler(async (request, ct) => {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("fetch")) return Interlocked.Increment(ref fetches) == 1 ? Json("{\"id\":\"parent\",\"uvCount\":3,\"payload\":{\"keep\":17}}") : Json("null");
            Check(request.Headers.Authorization?.Parameter == "old-token" && !path.StartsWith("/new"), "Parent snapshot endpoint/token changed.");
            if (path == "/ip") { Interlocked.Increment(ref ips); return Json("{\"ip\":1}"); }
            if (path == "/device") { Interlocked.Increment(ref devices); return Json("device"); }
            var body = await request.Content!.ReadAsStringAsync(ct);
            if (path == "/execute")
            {
                seen.Enqueue(JsonSerializer.Deserialize<TaskItem>(body, Web)!);
                var i = Interlocked.Increment(ref executions);
                if (i == 1) { first.TrySetResult(); await release.Task.WaitAsync(ct); }
                return new(i == 2 ? HttpStatusCode.BadRequest : HttpStatusCode.OK);
            }
            reports.Enqueue(JsonSerializer.Deserialize<TaskResult>(body, Web)!); Interlocked.Increment(ref callbacks);
            return new(HttpStatusCode.NoContent);
        }));
        await using var runner = new TaskRunner(options, client, runtimeOptions: store);
        var probe = new Probe(runner);
        using var stop = new CancellationTokenSource(); var run = runner.RunAsync(stop.Token);
        await first.Task;
        var update = store.Current; update.ExecuteUrl = "https://fixture.test/new-execute"; update.IpUrl = "https://fixture.test/new-ip";
        update.DeviceUrl = "https://fixture.test/new-device"; update.ResultUrl = "https://fixture.test/new-result";
        update.BearerToken = "new-token"; update.RequestTimeoutSeconds = 1; update.ConsumerCount = 8; update.QueueCapacity = 100;
        update.Multiplier = 2; update.UvIntervalMs = 0; store.Update(update); release.TrySetResult();
        await Until(() => callbacks == 1 && probe.Last.Failed == 1); await Stop(stop, run);
        Check(executions == 3 && ips == 3 && devices == 3, "UV did not independently enrich and execute 3 times.");
        Check(probe.Last is { Fetched: 1, Succeeded: 0, Failed: 1, UvSucceeded: 2, UvFailed: 1, UvActive: 0 }, "UV/parent aggregation wrong.");
        Check(probe.Snapshots.All(x => x.Active <= 1 && x.Queued <= 2 && x.UvActive <= 1), "UV enlarged consumers/queue.");
        Check(seen.Select(x => x.Context!.UvIndex).SequenceEqual(new int?[] { 1, 2, 3 }) && seen.All(x => x.Context is { UvCount: 3, ConfigVersion: 0 }), "UV idempotency context wrong.");
        Check(seen.Skip(1).All(x => x.Context!.Multiplier == 2), "UV multiplier not dynamic.");
        Check(reports.Single() is { Success: false, UvCount: 3, UvSucceeded: 2, UvFailed: 1, Error: nameof(HttpRequestException) }, "Parent callback aggregate wrong.");
        Check(probe.Logs.Count(x => x.StartsWith("UV completed")) == 3 && probe.Logs.All(x => !x.Contains("token") && !x.Contains("https://")), "UV logs missing or exposed request material.");
    }

    public static async Task Cancellation()
    {
        foreach (var duringExecution in new[] { false, true })
        {
            var options = Options(); options.UvIntervalMs = 60_000; options.ResultUrl = "https://fixture.test/result";
            int fetches = 0, executions = 0, callbacks = 0;
            var entered = Signal();
            using var client = new HttpClient(new Handler(async (request, ct) => {
                if (request.Method == HttpMethod.Get) return Interlocked.Increment(ref fetches) == 1 ? Json("{\"id\":\"cancel\",\"uv\":3}") : Json("null");
                if (request.RequestUri!.AbsolutePath == "/result") { Interlocked.Increment(ref callbacks); return new(HttpStatusCode.OK); }
                Interlocked.Increment(ref executions); entered.TrySetResult();
                if (duringExecution) await Task.Delay(Timeout.Infinite, ct);
                return new(HttpStatusCode.OK);
            }));
            await using var runner = new TaskRunner(options, client); var probe = new Probe(runner);
            using var stop = new CancellationTokenSource(); var run = runner.RunAsync(stop.Token);
            await entered.Task;
            if (!duringExecution) await Until(() => probe.Last.UvSucceeded == 1 && probe.Last.UvActive == 0);
            await Stop(stop, run);
            Check(executions == 1 && callbacks == 0 && probe.Last is { Succeeded: 0, Failed: 0, Active: 0, UvActive: 0 }, "Cancellation manufactured parent outcome/callback.");
            Check(probe.Last.UvSucceeded == (duringExecution ? 0 : 1) && probe.Last.UvFailed == 0, "Canceled UV manufactured UV outcome.");
        }
    }

    public static async Task ParentTimeout()
    {
        var options = Options(); options.RequestTimeoutSeconds = 1; options.ResultUrl = "https://fixture.test/result";
        var store = new RuntimeOptionsStore(options); int fetches = 0, executions = 0, callbacks = 0;
        var first = Signal(); var release = Signal(); var durations = new ConcurrentQueue<long>();
        using var client = new HttpClient(new Handler(async (request, ct) => {
            if (request.Method == HttpMethod.Get) return Interlocked.Increment(ref fetches) == 1 ? Json("{\"id\":\"timeout-parent\",\"uv\":3}") : Json("null");
            if (request.RequestUri!.AbsolutePath == "/result") { Interlocked.Increment(ref callbacks); return new(HttpStatusCode.OK); }
            if (Interlocked.Increment(ref executions) == 1) { first.TrySetResult(); await release.Task.WaitAsync(ct); }
            else
            {
                var elapsed = Stopwatch.StartNew();
                try { await Task.Delay(1200, ct); }
                finally { durations.Enqueue(elapsed.ElapsedMilliseconds); }
            }
            return new(HttpStatusCode.OK);
        }));
        await using var runner = new TaskRunner(options, client, runtimeOptions: store); var probe = new Probe(runner);
        using var stop = new CancellationTokenSource(); var run = runner.RunAsync(stop.Token);
        await first.Task; var update = store.Current; update.RequestTimeoutSeconds = 3; store.Update(update); release.TrySetResult();
        await Until(() => callbacks == 1 && probe.Last.Failed == 1); await Stop(stop, run);
        Check(executions == 3 && probe.Last is { UvSucceeded: 1, UvFailed: 2, Failed: 1, Succeeded: 0 }, "UV request timeout changed within parent or stopped later UV.");
        Check(durations.Count == 2 && durations.All(x => x is >= 800 and < 2000), "Later UV did not retain parent-start timeout.");
    }

    public static async Task UvPacing()
    {
        var options = Options(); options.UvIntervalMs = 60_000;
        var store = new RuntimeOptionsStore(options); int fetches = 0;
        var times = new ConcurrentQueue<long>(); var clock = Stopwatch.StartNew();
        using var client = new HttpClient(new Handler((_, _) => Task.FromResult(Interlocked.Increment(ref fetches) == 1 ? Json("{\"id\":\"pace\",\"uv\":3}") : Json("null"))));
        var processor = new Processor((_, _) => { times.Enqueue(clock.ElapsedMilliseconds); return Task.CompletedTask; });
        await using var runner = new TaskRunner(options, client, processor, store); var probe = new Probe(runner);
        using var stop = new CancellationTokenSource(); var run = runner.RunAsync(stop.Token);
        await Until(() => times.Count == 1); await Task.Delay(70);
        var update = store.Current; update.UvIntervalMs = 600; update.Multiplier = 2; store.Update(update);
        await Task.Delay(70); Check(times.Count == 1, "Positive UV hot interval skipped remaining wait.");
        update = store.Current; update.BearerToken = "unrelated"; store.Update(update);
        await Until(() => times.Count == 2);
        var observed = times.ToArray(); Check(observed[1] - observed[0] is >= 260 and < 650, "UV interval did not recompute from original start/multiplier.");
        update = store.Current; update.UvIntervalMs = 0; store.Update(update);
        await Until(() => probe.Last.Succeeded == 1); await Stop(stop, run);
        Check(times.Count == 3 && probe.Last.UvSucceeded == 3, "UV hot pacing lost/duplicated work.");
    }

    public static async Task FetchPacing()
    {
        foreach (var mode in new[] { "success", "empty", "error" })
        {
            var options = Options(); options.FetchIntervalMs = 60_000; options.PollIntervalMs = mode == "success" ? 10 : 350;
            var store = new RuntimeOptionsStore(options); var times = new ConcurrentQueue<long>(); var clock = Stopwatch.StartNew();
            using var client = new HttpClient(new Handler((request, _) => {
                if (request.Method == HttpMethod.Post) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
                times.Enqueue(clock.ElapsedMilliseconds);
                if (mode == "error") throw new HttpRequestException("test");
                return Task.FromResult(Json(mode == "success" ? "{\"id\":\"one\"}" : "null"));
            }));
            await using var runner = new TaskRunner(options, client, runtimeOptions: store); var probe = new Probe(runner);
            using var stop = new CancellationTokenSource(); var run = runner.RunAsync(stop.Token);
            await Until(() => mode == "error" ? probe.Logs.Any(x => x.StartsWith("Fetch failed")) : times.Count == 1);
            await Task.Delay(60);
            var update = store.Current; update.BearerToken = "unrelated"; store.Update(update);
            await Task.Delay(50); Check(times.Count == 1, "Unrelated update skipped fetch pacing.");
            update = store.Current; update.FetchIntervalMs = 280; store.Update(update);
            await Task.Delay(60); Check(times.Count == 1, "Positive fetch hot interval skipped remaining wait.");
            await Until(() => times.Count >= 2); await Stop(stop, run);
            var observed = times.ToArray(); var minimum = mode == "success" ? 250 : 320;
            Check(observed[1] - observed[0] >= minimum && observed[1] - observed[0] < 850, "Fetch/poll/backoff minimum or original start wrong.");
        }
    }
}
