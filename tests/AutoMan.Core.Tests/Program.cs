using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using AutoMan.Core;

var tests = new (string Name, Func<Task> Run)[]
{
    ("Options defaults and validation", OptionsValidation),
    ("Device requests use the current task's Android or iOS client", DeviceRequestTests.TypeFollowsTask),
    ("Proxy URL rules normalize text, JSON and authenticated endpoints", ProxyManagementTests.UrlRules),
    ("Proxy results follow parent snapshots and reach each task in a common format", ProxyManagementTests.TaskPipeline),
    ("IPZan optionally requests and publishes real IP and proxy details", ProxyManagementTests.OptionalIpzanMetadata),
    ("IP lookup races all endpoints on the selected route and cancels slower requests", ProxyManagementTests.IpLookupPipeline),
    ("HTTP object/array/null/204 parsing, payload lifetime, bearer", HttpParsing),
    ("Bounded concurrency and producer backpressure", ConcurrencyAndBackpressure),
    ("Execution failure isolation and subscriber isolation", FailureIsolation),
    ("Reporting failures preserve execution counts and never retry", ReportingFailure),
    ("Immediate cancellation of in-flight fetch", CancelFetch),
    ("Immediate cancellation of execution and full queue", CancelExecutionAndQueue),
    ("Immediate cancellation of empty poll wait", CancelPoll),
    ("Fetch retry and cancellable capped backoff", FetchRetry),
    ("Per-request timeout is an isolated execution failure", RequestTimeout),
    ("Demo mode avoids all HTTP and single-run guard", DemoAndSingleRun),
    ("Local processor extension overrides HTTP execution", LocalProcessor),
    ("Optional ExecuteUrl validation and runtime store compatibility", OptionalExecuteTests.Validation),
    ("No execution endpoint preserves resources UV pacing counts and single result", OptionalExecuteTests.Resources),
    ("No execution endpoint context UV and parent wait cancellation", OptionalExecuteTests.Cancellation),
    ("Dispose stops engine and preserves injected client ownership", DisposeAndOwnership),
    ("Runtime options defensive publication, validation and observer isolation", RuntimeTests.Store),
    ("Hot task snapshots, endpoints, token, context and stable engine", RuntimeTests.HotTasks),
    ("In-flight fetch snapshot and poll/retry wakeup", RuntimeTests.HotFetch),
    ("Execution pacing multiplier and interval wakeup", RuntimeTests.Pacing),
    ("Context failure isolation, local processor and demo HTTP isolation", RuntimeTests.Contexts),
    ("Hot request timeout preserves old request and applies to new task", RuntimeTests.Timeouts),
    ("UV and interval API compatibility and bounds", UvTests.Contracts),
    ("UV root/payload aliases priority default and payload lifetime", UvTests.Aliases),
    ("Explicit invalid UV aliases fail fetch instead of defaulting", UvTests.InvalidAliases),
    ("Three UV enrichments executions mixed outcomes parent callback and stable snapshot", UvTests.ExecutionAndSnapshot),
    ("UV execution and interval cancellation never complete parent", UvTests.Cancellation),
    ("Every UV retains parent-start request timeout after hot update", UvTests.ParentTimeout),
    ("UV positive interval hot wakeup and multiplier original-start pacing", UvTests.UvPacing),
    ("Successful empty and failed fetch dynamic interval minimums", UvTests.FetchPacing),
    ("TaskName defaults bounds control characters and fetch template validation", TaskNameTests.Validation),
    ("TaskName legacy URL query replacement encoding and path/query templates", TaskNameTests.UrlContract),
    ("TaskName fetch-only filter preserves POST resource wire models and private logs", TaskNameTests.FetchOnly),
    ("TaskName in-flight snapshot hot update stable consumer queue and backpressure", TaskNameTests.HotFetchAndQueue),
    ("TaskName-only hot update preserves positive fetch and execution waits", TaskNameTests.NameUpdatePreservesPacing),
    ("Response envelope flat fields numeric id UV3 parent counts and payload lifetime", ResponseEnvelopeTests.FlatTaskAndLifetime),
    ("Response envelope Int64 boundaries Unicode ids and explicit payload JSON kinds", ResponseEnvelopeTests.IdBoundariesAndExplicitPayload),
    ("Response envelope empty data and legacy object array null 204 compatibility", ResponseEnvelopeTests.EmptyAndLegacyCompatibility),
    ("No available tasks false envelope normal polling counters and recovery", ResponseEnvelopeTests.NoAvailableTasksPolling),
    ("Response envelope invalid shapes atomic rejection safe retry and recovery", ResponseEnvelopeTests.InvalidShapesAndRecovery),
    ("Response envelope UV aliases priority and inclusive bounds", ResponseEnvelopeTests.EnvelopeUvAliasesAndUpperBound)
};
var failedTests = 0;
foreach (var test in tests)
{
    var watch = Stopwatch.StartNew();
    try
    {
        await test.Run().WaitAsync(TimeSpan.FromSeconds(12));
        Console.WriteLine($"PASS {test.Name} ({watch.ElapsedMilliseconds} ms)");
    }
    catch (Exception ex)
    {
        failedTests++;
        Console.WriteLine($"FAIL {test.Name}: {ex}");
    }
}
Console.WriteLine($"RESULT: {tests.Length - failedTests}/{tests.Length} passed");
return failedTests == 0 ? 0 : 1;

static RunnerOptions Options(int consumers = 2, int capacity = 2) => new()
{
    DemoMode = false, FetchUrl = "https://fixture.test/fetch", ExecuteUrl = "https://fixture.test/execute",
    ConsumerCount = consumers, QueueCapacity = capacity, PollIntervalMs = 10
};
static HttpResponseMessage Json(string json, HttpStatusCode code = HttpStatusCode.OK) =>
    new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
static string Batch(int count) => JsonSerializer.Serialize(Enumerable.Range(1, count).Select(i => new { id = $"task-{i}", type = "test", payload = new { value = i } }));
static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
static void Assert(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}
static void Throws<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new Exception($"Expected {typeof(T).Name}.");
}
static async Task Until(Func<bool> condition, string message)
{
    var end = Stopwatch.StartNew();
    while (!condition())
    {
        if (end.Elapsed > TimeSpan.FromSeconds(5)) throw new Exception($"Timed out: {message}");
        await Task.Delay(5);
    }
}
static async Task Stop(CancellationTokenSource cancellation, Task run)
{
    var watch = Stopwatch.StartNew();
    cancellation.Cancel();
    await run.WaitAsync(TimeSpan.FromSeconds(2));
    Assert(watch.ElapsedMilliseconds < 1500, "Cancellation took too long.");
}

static Task OptionsValidation()
{
    var o = new RunnerOptions();
    Assert(o.DemoMode && o.FetchUrl == "" && o.ExecuteUrl == "" && o.ResultUrl == "" && o.BearerToken == "", "String/demo defaults differ.");
    Assert(o.ConsumerCount == 4 && o.QueueCapacity == 100 && o.PollIntervalMs == 1000 && o.RequestTimeoutSeconds == 30, "Numeric defaults differ.");
    o.Validate();
    foreach (var change in new Action<RunnerOptions>[] {
        x => x.ConsumerCount = 0, x => x.ConsumerCount = 257, x => x.QueueCapacity = 0,
        x => x.QueueCapacity = 100_001, x => x.PollIntervalMs = 0,
        x => x.RequestTimeoutSeconds = 0, x => x.RequestTimeoutSeconds = int.MaxValue,
        x => x.FetchUrl = "file:///sample", x => x.ExecuteUrl = "relative", x => x.ResultUrl = "relative",
        x => x.BearerToken = "line\r\nbreak" })
    {
        var invalid = Options(); change(invalid);
        Throws<ArgumentException>(invalid.Validate);
    }
    Throws<ArgumentNullException>(() => new TaskRunner(null!));
    return Task.CompletedTask;
}

static async Task HttpParsing()
{
    int fetched = 0, executed = 0;
    var seen = new ConcurrentDictionary<string, int>();
    var errors = new ConcurrentQueue<string>();
    var o = Options(); o.BearerToken = "private-bearer-sentinel";
    using var client = new HttpClient(new Handler(async (request, ct) =>
    {
        if (request.Headers.Authorization?.ToString() != "Bearer private-bearer-sentinel") errors.Enqueue("Bearer header missing.");
        if (request.RequestUri!.Query.Contains(o.BearerToken, StringComparison.Ordinal)) errors.Enqueue("Token leaked in URL.");
        if (request.Method == HttpMethod.Get)
        {
            Assert(request.Content is null, "GET contained body.");
            return Interlocked.Increment(ref fetched) switch
            {
                1 => new(HttpStatusCode.NoContent),
                2 => Json("null"),
                3 => Json("{\"Id\":\"one\",\"Type\":\"case-insensitive\",\"Payload\":{\"value\":11}}"),
                4 => Json("[{\"id\":\"two\",\"type\":\"test\",\"payload\":{\"value\":22}},{\"id\":\"three\",\"type\":\"test\",\"payload\":{\"value\":33}}]"),
                _ => Json("[]")
            };
        }
        Assert(request.Method == HttpMethod.Post && request.RequestUri.AbsolutePath == "/execute", "Wrong execution method/path.");
        var body = await request.Content!.ReadAsStringAsync(ct);
        Assert(!body.Contains(o.BearerToken, StringComparison.Ordinal), "Token leaked in body.");
        using var doc = JsonDocument.Parse(body);
        seen[doc.RootElement.GetProperty("id").GetString()!] = doc.RootElement.GetProperty("payload").GetProperty("value").GetInt32();
        Interlocked.Increment(ref executed);
        return new(HttpStatusCode.Accepted) { Content = new StringContent("ignored non-JSON") };
    }));
    await using var runner = new TaskRunner(o, client);
    var probe = new Probe(runner);
    using var stop = new CancellationTokenSource();
    var run = runner.RunAsync(stop.Token);
    await Until(() => probe.Last.Succeeded == 3, "three parsed tasks");
    await Stop(stop, run);
    Assert(errors.IsEmpty, string.Join(", ", errors));
    Assert(executed == 3 && seen["one"] == 11 && seen["two"] == 22 && seen["three"] == 33, "Payload was not retained/cloned.");
    Assert(probe.Last is { Fetched: 3, Succeeded: 3, Failed: 0, Active: 0, State: "Stopped" }, "Final HTTP counters wrong.");
    Assert(probe.Logs.All(x => !x.Contains(o.BearerToken, StringComparison.Ordinal) && !x.Contains("payload", StringComparison.Ordinal)), "Log exposed token/body.");
}

static async Task ConcurrencyAndBackpressure()
{
    int gets = 0, active = 0, peak = 0;
    var release = Signal();
    using var client = new HttpClient(new Handler(async (request, ct) =>
    {
        if (request.Method == HttpMethod.Get) return Interlocked.Increment(ref gets) == 1 ? Json(Batch(12)) : Json("null");
        int current = Interlocked.Increment(ref active);
        int original;
        do { original = Volatile.Read(ref peak); if (original >= current) break; }
        while (Interlocked.CompareExchange(ref peak, current, original) != original);
        try { await release.Task.WaitAsync(ct); return new(HttpStatusCode.NoContent); }
        finally { Interlocked.Decrement(ref active); }
    }));
    await using var runner = new TaskRunner(Options(3, 2), client);
    var probe = new Probe(runner);
    using var stop = new CancellationTokenSource();
    var run = runner.RunAsync(stop.Token);
    await Until(() => probe.Last.Active == 3 && probe.Last.Queued == 2, "three active and two queued");
    await Task.Delay(120);
    Assert(gets == 1, "Producer fetched again while prior batch was blocked on bounded queue.");
    Assert(probe.Last.Fetched == 12 && probe.Last.Succeeded == 0, "Backpressure counters wrong.");
    release.TrySetResult();
    await Until(() => probe.Last.Succeeded == 12, "all released executions");
    await Stop(stop, run);
    Assert(peak == 3, "Consumer concurrency limit was not respected/reached.");
    Assert(probe.Snapshots.All(x => x.Queued is >= 0 and <= 2 && x.Active is >= 0 and <= 3), "Snapshot queue/active bounds violated.");
}

static async Task FailureIsolation()
{
    int gets = 0, attempts = 0;
    using var client = new HttpClient(new Handler((request, _) =>
    {
        if (request.Method == HttpMethod.Get) return Task.FromResult(Interlocked.Increment(ref gets) == 1 ? Json(Batch(5)) : Json("null"));
        var attempt = Interlocked.Increment(ref attempts);
        if (attempt == 1) throw new HttpRequestException("private-body-sentinel");
        return Task.FromResult(new HttpResponseMessage(attempt == 2 ? HttpStatusCode.InternalServerError : HttpStatusCode.NoContent));
    }));
    await using var runner = new TaskRunner(Options(1), client);
    runner.SnapshotChanged += _ => throw new Exception("subscriber");
    runner.Log += _ => throw new Exception("subscriber");
    var probe = new Probe(runner);
    using var stop = new CancellationTokenSource();
    var run = runner.RunAsync(stop.Token);
    await Until(() => probe.Last.Succeeded + probe.Last.Failed == 5, "failure isolation");
    await Stop(stop, run);
    Assert(probe.Last is { Succeeded: 3, Failed: 2, Active: 0 } && attempts == 5, "Consumer stopped or retried on execution failure.");
    Assert(probe.Logs.All(x => !x.Contains("private-body-sentinel", StringComparison.Ordinal)), "Exception details leaked into logs.");
}

static async Task ReportingFailure()
{
    int gets = 0, executions = 0, reports = 0;
    var results = new ConcurrentQueue<TaskResult>();
    var o = Options(1); o.ResultUrl = "https://fixture.test/result";
    using var client = new HttpClient(new Handler(async (request, ct) =>
    {
        if (request.Method == HttpMethod.Get) return Interlocked.Increment(ref gets) == 1 ? Json(Batch(3)) : Json("null");
        if (request.RequestUri!.AbsolutePath == "/execute")
            return new(Interlocked.Increment(ref executions) == 2 ? HttpStatusCode.BadRequest : HttpStatusCode.OK);
        results.Enqueue(JsonSerializer.Deserialize<TaskResult>(await request.Content!.ReadAsStringAsync(ct), new JsonSerializerOptions(JsonSerializerDefaults.Web))!);
        Interlocked.Increment(ref reports);
        return new(HttpStatusCode.ServiceUnavailable);
    }));
    await using var runner = new TaskRunner(o, client);
    var probe = new Probe(runner);
    using var stop = new CancellationTokenSource();
    var run = runner.RunAsync(stop.Token);
    await Until(() => reports == 3 && probe.Logs.Count(x => x.Contains("Result reporting failed", StringComparison.Ordinal)) == 3, "three failed reports");
    await Stop(stop, run);
    Assert(probe.Last is { Fetched: 3, Succeeded: 2, Failed: 1, Reported: 0, ReportFailed: 3 } && executions == 3,
        "Reporting changed execution counters, lost failed callbacks or retried tasks.");
    Assert(results.Count(x => x.Success) == 2 && results.All(x => x.ConsumerId == 1 && x.FinishedAt != default && x.TaskId.StartsWith("task-", StringComparison.Ordinal)), "Result contract fields wrong.");
    Assert(results.Single(x => !x.Success).Error == nameof(HttpRequestException), "Failed result error missing.");
}

static async Task CancelFetch()
{
    var entered = Signal(); var observed = Signal();
    using var client = new HttpClient(new Handler(async (_, ct) =>
    {
        entered.TrySetResult();
        try { await Task.Delay(Timeout.Infinite, ct); }
        finally { if (ct.IsCancellationRequested) observed.TrySetResult(); }
        return Json("null");
    }));
    await using var runner = new TaskRunner(Options(), client);
    var probe = new Probe(runner);
    using var stop = new CancellationTokenSource();
    var run = runner.RunAsync(stop.Token);
    await entered.Task;
    await Stop(stop, run);
    Assert(observed.Task.IsCompleted && probe.Last is { Fetched: 0, Failed: 0, Succeeded: 0, State: "Stopped" }, "Fetch cancellation not propagated.");
}

static async Task CancelExecutionAndQueue()
{
    int gets = 0, canceled = 0;
    using var client = new HttpClient(new Handler(async (request, ct) =>
    {
        if (request.Method == HttpMethod.Get) { Interlocked.Increment(ref gets); return Json(Batch(100)); }
        try { await Task.Delay(Timeout.Infinite, ct); }
        finally { if (ct.IsCancellationRequested) Interlocked.Increment(ref canceled); }
        return new(HttpStatusCode.OK);
    }));
    await using var runner = new TaskRunner(Options(2, 1), client);
    var probe = new Probe(runner);
    using var stop = new CancellationTokenSource();
    var run = runner.RunAsync(stop.Token);
    await Until(() => probe.Last.Active == 2 && probe.Last.Queued == 1, "blocked queue");
    await Stop(stop, run);
    Assert(canceled == 2 && gets == 1, "In-flight executions were not canceled.");
    Assert(probe.Last is { Fetched: 100, Succeeded: 0, Failed: 0, Queued: 1, Active: 0 }, "Cancellation fabricated outcomes or lost queued accounting.");
    Assert(probe.Logs.Any(x => x.Contains("unprocessed=100", StringComparison.Ordinal)), "Unprocessed tasks not logged.");
}

static async Task CancelPoll()
{
    var fetched = Signal();
    using var client = new HttpClient(new Handler((_, _) => { fetched.TrySetResult(); return Task.FromResult(Json("null")); }));
    var o = Options(); o.PollIntervalMs = 60_000;
    await using var runner = new TaskRunner(o, client);
    using var stop = new CancellationTokenSource();
    var run = runner.RunAsync(stop.Token);
    await fetched.Task;
    await Stop(stop, run);
}

static async Task FetchRetry()
{
    int gets = 0, executions = 0;
    using var client = new HttpClient(new Handler((request, _) =>
    {
        if (request.Method == HttpMethod.Post) { Interlocked.Increment(ref executions); return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)); }
        return Task.FromResult(Interlocked.Increment(ref gets) switch
        {
            1 => Json("not-json"), 2 => Json("{}", HttpStatusCode.ServiceUnavailable), 3 => Json("42"),
            4 => Json("{}"), 5 => Json("{\"id\":\" \"}"), 6 => Json(Batch(1)), _ => Json("null")
        });
    }));
    await using (var runner = new TaskRunner(Options(), client))
    {
        var probe = new Probe(runner);
        using var stop = new CancellationTokenSource();
        var run = runner.RunAsync(stop.Token);
        await Until(() => probe.Last.Succeeded == 1, "fetch retries recover");
        await Stop(stop, run);
        Assert(executions == 1 && probe.Last.Failed == 0 && probe.Logs.Count(x => x.StartsWith("Fetch failed", StringComparison.Ordinal)) == 5, "Fetch failures counted as task failures.");
        Assert(probe.Logs.Any(x => x.Contains("10ms", StringComparison.Ordinal)) && probe.Logs.Any(x => x.Contains("20ms", StringComparison.Ordinal)) && probe.Logs.Any(x => x.Contains("40ms", StringComparison.Ordinal)), "Exponential retry schedule wrong.");
    }
    var options = Options(); options.PollIntervalMs = 120_000;
    using var backoffStop = new CancellationTokenSource();
    using var failingClient = new HttpClient(new Handler((_, _) => throw new HttpRequestException("fetch")));
    await using var failing = new TaskRunner(options, failingClient);
    var failingProbe = new Probe(failing);
    var failingRun = failing.RunAsync(backoffStop.Token);
    await Until(() => failingProbe.Logs.Any(x => x.Contains("30000ms", StringComparison.Ordinal)), "30-second backoff cap");
    await Stop(backoffStop, failingRun);
}

static async Task RequestTimeout()
{
    int gets = 0, executions = 0;
    using var client = new HttpClient(new Handler(async (request, ct) =>
    {
        if (request.Method == HttpMethod.Get) return Interlocked.Increment(ref gets) == 1 ? Json(Batch(2)) : Json("null");
        if (Interlocked.Increment(ref executions) == 1) await Task.Delay(Timeout.Infinite, ct);
        return new(HttpStatusCode.OK);
    }));
    var o = Options(1); o.RequestTimeoutSeconds = 1;
    await using var runner = new TaskRunner(o, client);
    var probe = new Probe(runner);
    using var stop = new CancellationTokenSource();
    var run = runner.RunAsync(stop.Token);
    await Until(() => probe.Last is { Failed: 1, Succeeded: 1 }, "timeout isolation");
    await Stop(stop, run);
    Assert(executions == 2, "Timeout killed consumer or retried execution.");
}

static async Task DemoAndSingleRun()
{
    int httpCalls = 0;
    using var client = new HttpClient(new Handler((_, _) => { Interlocked.Increment(ref httpCalls); throw new Exception("No demo HTTP expected."); }));
    await using var runner = new TaskRunner(new RunnerOptions { PollIntervalMs = 5 }, client);
    var probe = new Probe(runner);
    using var stop = new CancellationTokenSource();
    var run = runner.RunAsync(stop.Token);
    Throws<InvalidOperationException>(() => runner.RunAsync(stop.Token));
    await Until(() => probe.Last.Succeeded >= 4, "demo local execution");
    await Stop(stop, run);
    Assert(httpCalls == 0 && probe.Last.Failed == 0, "Demo sent HTTP or failed.");
    Throws<InvalidOperationException>(() => runner.RunAsync(CancellationToken.None));
}

static async Task LocalProcessor()
{
    int gets = 0, posts = 0, processed = 0;
    using var client = new HttpClient(new Handler((request, _) =>
    {
        if (request.Method == HttpMethod.Post) Interlocked.Increment(ref posts);
        return Task.FromResult(Interlocked.Increment(ref gets) == 1 ? Json(Batch(3)) : Json("null"));
    }));
    var processor = new Processor((task, ct) =>
    {
        ct.ThrowIfCancellationRequested();
        Assert(task.Payload.GetProperty("value").GetInt32() > 0, "Local payload lost.");
        if (Interlocked.Increment(ref processed) == 1) throw new InvalidOperationException("isolated local failure");
        return Task.CompletedTask;
    });
    var options = Options(1); options.ExecuteUrl = "";
    options.Validate();
    Throws<ArgumentException>(() => options.Validate(requireExecuteUrl: true));
    options.Validate(requireExecuteUrl: false);
    await using var runner = new TaskRunner(options, client, processor);
    var probe = new Probe(runner);
    using var stop = new CancellationTokenSource();
    var run = runner.RunAsync(stop.Token);
    await Until(() => probe.Last is { Succeeded: 2, Failed: 1 }, "local execution isolation");
    await Stop(stop, run);
    Assert(posts == 0 && processed == 3, "Processor did not replace HTTP execution.");
    Assert(probe.Logs.Count(x => x.StartsWith("Execution completed", StringComparison.Ordinal)) == 3, "Task completion logs missing.");

    var entered = Signal();
    var blocking = new Processor(async (_, ct) => { entered.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); });
    await using var demo = new TaskRunner(new RunnerOptions(), client, blocking);
    var demoProbe = new Probe(demo);
    using var demoStop = new CancellationTokenSource();
    var demoRun = demo.RunAsync(demoStop.Token);
    await entered.Task;
    await Stop(demoStop, demoRun);
    Assert(demoProbe.Last is { Succeeded: 0, Failed: 0, Active: 0 }, "Canceled local task fabricated outcomes.");
}

static async Task DisposeAndOwnership()
{
    var entered = Signal();
    using var client = new HttpClient(new Handler(async (request, ct) =>
    {
        if (request.RequestUri!.AbsolutePath == "/alive") return Json("null");
        entered.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); return Json("null");
    }));
    var runner = new TaskRunner(Options(), client);
    var run = runner.RunAsync(CancellationToken.None);
    await entered.Task;
    await runner.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
    await run;
    await runner.DisposeAsync();
    Throws<ObjectDisposedException>(() => runner.RunAsync(CancellationToken.None));
    using var response = await client.GetAsync("https://fixture.test/alive");
    Assert(response.IsSuccessStatusCode, "Injected client was disposed.");
    await using var notStarted = new TaskRunner(new RunnerOptions());
}

sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
}

sealed class Processor(Func<TaskItem, CancellationToken, Task> process) : ITaskProcessor
{
    public Task ProcessAsync(TaskItem task, CancellationToken cancellationToken) => process(task, cancellationToken);
}

sealed class Probe
{
    private RunnerSnapshot _last = new(0, 0, 0, 0, 0, "Idle");
    public RunnerSnapshot Last => Volatile.Read(ref _last);
    public ConcurrentQueue<RunnerSnapshot> Snapshots { get; } = new();
    public ConcurrentQueue<string> Logs { get; } = new();
    public Probe(TaskRunner runner)
    {
        runner.SnapshotChanged += snapshot => { Volatile.Write(ref _last, snapshot); Snapshots.Enqueue(snapshot); };
        runner.Log += Logs.Enqueue;
    }
}
