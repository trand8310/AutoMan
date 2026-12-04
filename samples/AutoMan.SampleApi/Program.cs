using System.Collections.Concurrent;
using System.Text.Json;
using AutoMan.Core;

var builder = WebApplication.CreateBuilder(args);
var seedCount = ReadBoundedOption("SeedCount", 40, 1, 10000);
var uvsPerTask = ReadBoundedOption("UvsPerTask", 1, 1, 1000);
var sampleDelayMs = ReadBoundedOption("SampleDelayMs", 1200, 0, 30000);
var browserTaskUrl = builder.Configuration["BrowserTaskUrl"];
var app = builder.Build();
var tasks = new ConcurrentQueue<TaskItem>();
var results = new ConcurrentQueue<TaskResult>();
var execution = new ConcurrentDictionary<string, byte>();
var observations = new ConcurrentDictionary<string, ExecutionObservation>();
var callbacks = new ConcurrentQueue<CallbackObservation>();
var phases = new[] { new PhaseCounters("v1"), new PhaseCounters("v2") };
var active = 0;
var maxActive = 0;
var browserVisits = 0;
// Opt-in deterministic integration fixture: hold already-started requests across UI edits.
// Normal sample runs retain the original 1200ms execution and all original endpoints.
var holdExecutions = builder.Configuration.GetValue<bool>("LiveTestHold");
var executionGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
if (!holdExecutions) executionGate.TrySetResult();
Seed(seedCount);

app.MapGet("/", () => new
{
    service = "AutoMan sample API",
    pending = tasks.Count,
    active = Volatile.Read(ref active),
    maxActive = Volatile.Read(ref maxActive),
    resultCount = results.Count,
    browserVisits = Volatile.Read(ref browserVisits),
    uvSucceeded = phases.Sum(phase => Volatile.Read(ref phase.UvSucceeded)),
    uvFailed = phases.Sum(phase => Volatile.Read(ref phase.UvFailed)),
    seedCount, uvsPerTask, sampleDelayMs,
    gateReleased = executionGate.Task.IsCompleted,
    phases = phases.Select(phase => phase.Snapshot()).ToArray(),
    executions = observations.Values.OrderBy(item => item.TaskId).ThenBy(item => item.UvIndex).ToArray(),
    callbacks = callbacks.ToArray(),
    configVersions = observations.Values.Where(item => item.ConfigVersion.HasValue)
        .Select(item => item.ConfigVersion!.Value).Distinct().Order().ToArray()
});
MapPhase(app.MapGroup(""), phases[0]);
MapPhase(app.MapGroup("/v2"), phases[1]);
app.MapGet("/tasks/results", () => results.ToArray());
app.MapGet("/testing/browser-page", () =>
{
    Interlocked.Increment(ref browserVisits);
    return Results.Content("<html><body>AutoMan browser test page</body></html>", "text/html");
});
app.MapPost("/tasks/seed", () => { Seed(seedCount); return Results.Ok(new { pending = tasks.Count }); });
app.MapPost("/testing/release", () =>
{
    executionGate.TrySetResult();
    return Results.Ok(new { released = true });
});
app.Run();

void MapPhase(RouteGroupBuilder group, PhaseCounters phase)
{
    group.MapGet("/tasks/next", () =>
    {
        Interlocked.Increment(ref phase.FetchRequests);
        if (!tasks.TryDequeue(out var item)) return Results.NoContent();
        Interlocked.Increment(ref phase.FetchedTasks);
        return Results.Json(item);
    });
    group.MapGet("/resources/ip", () =>
    {
        Interlocked.Increment(ref phase.IpRequests);
        return Results.Json(new { phase = phase.Name, address = "203.0.113.27" });
    });
    group.MapGet("/resources/device", () =>
    {
        Interlocked.Increment(ref phase.DeviceRequests);
        return Results.Json(new { phase = phase.Name, device = "sample-device", platform = "fixture" });
    });
    group.MapPost("/tasks/execute", async (TaskItem item, CancellationToken token) =>
    {
        var context = item.Context;
        var key = ExecutionKey(item.Id, context?.UvIndex);
        if (execution.ContainsKey(key)) return Results.Ok(new { duplicate = true });
        Interlocked.Increment(ref phase.Executions);
        observations[key] = new ExecutionObservation(item.Id, phase.Name, ContextPhase(context?.Ip),
            ContextPhase(context?.Device), context?.ConfigVersion, context?.Multiplier, DateTimeOffset.UtcNow,
            context?.UvIndex, context?.UvCount);
        var current = Interlocked.Increment(ref active);
        int observed;
        do
        {
            observed = Volatile.Read(ref maxActive);
            if (observed >= current) break;
        } while (Interlocked.CompareExchange(ref maxActive, current, observed) != observed);
        try
        {
            await executionGate.Task.WaitAsync(token);
            var delay = item.Payload.TryGetProperty("delayMs", out var value) ? value.GetInt32() : sampleDelayMs;
            await Task.Delay(Math.Clamp(delay, 0, 30_000), token);
            if (item.Type == "fail") return Results.Problem("Requested sample failure", statusCode: 500);
            execution.TryAdd(key, 0);
            return Results.Ok(new { item.Id, completedAt = DateTimeOffset.UtcNow });
        }
        finally { Interlocked.Decrement(ref active); }
    });
    group.MapPost("/tasks/result", (TaskResult result) =>
    {
        results.Enqueue(result);
        Interlocked.Increment(ref phase.CallbackCount);
        if (result.Success) Interlocked.Increment(ref phase.Succeeded);
        else Interlocked.Increment(ref phase.Failed);
        Interlocked.Add(ref phase.UvSucceeded, result.UvSucceeded ?? (result.Success ? 1 : 0));
        Interlocked.Add(ref phase.UvFailed, result.UvFailed ?? (result.Success ? 0 : 1));
        observations.TryGetValue(ExecutionKey(result.TaskId, result.UvCount.HasValue ? 1 : null), out var started);
        callbacks.Enqueue(new CallbackObservation(result.TaskId, phase.Name, result.Success,
            started?.Phase, started is not null && started.Phase == phase.Name));
        return Results.Ok();
    });
}

static string? ContextPhase(JsonElement? element) => element is { ValueKind: JsonValueKind.Object } value &&
    value.TryGetProperty("phase", out var phase) ? phase.GetString() : null;

// Null maps to the legacy first execution, keeping one-UV observations and callbacks unchanged.
static string ExecutionKey(string taskId, int? uvIndex) => $"{taskId}:{uvIndex ?? 1}";

int ReadBoundedOption(string name, int defaultValue, int minimum, int maximum)
{
    var raw = builder.Configuration[name];
    if (raw is null) return defaultValue;
    if (!int.TryParse(raw, out var value) || value < minimum || value > maximum)
        throw new ArgumentException($"{name} must be an integer in [{minimum}, {maximum}].", name);
    return value;
}

void Seed(int count)
{
    var batch = Guid.NewGuid().ToString("N")[..8];
    for (var i = 1; i <= count; i++)
        tasks.Enqueue(new TaskItem($"sample-{batch}-{i}", i % 10 == 0 ? "fail" : "demo",
            JsonSerializer.SerializeToElement(new { delayMs = sampleDelayMs, message = $"Task {i}", url = browserTaskUrl }))
            { Uv = uvsPerTask > 1 ? uvsPerTask : null });
}

sealed class PhaseCounters(string name)
{
    public string Name { get; } = name;
    public int FetchRequests, FetchedTasks, Executions, CallbackCount, Succeeded, Failed, IpRequests, DeviceRequests;
    public long UvSucceeded, UvFailed;
    public object Snapshot() => new
    {
        phase = Name,
        fetchRequests = Volatile.Read(ref FetchRequests), fetchedTasks = Volatile.Read(ref FetchedTasks),
        executions = Volatile.Read(ref Executions), callbackCount = Volatile.Read(ref CallbackCount),
        succeeded = Volatile.Read(ref Succeeded), failed = Volatile.Read(ref Failed),
        uvSucceeded = Volatile.Read(ref UvSucceeded), uvFailed = Volatile.Read(ref UvFailed),
        ipRequests = Volatile.Read(ref IpRequests), deviceRequests = Volatile.Read(ref DeviceRequests)
    };
}
sealed record ExecutionObservation(string TaskId, string Phase, string? IpPhase, string? DevicePhase,
    long? ConfigVersion, double? Multiplier, DateTimeOffset StartedAt, int? UvIndex, int? UvCount);
sealed record CallbackObservation(string TaskId, string Phase, bool Success, string? ExecutionPhase, bool SnapshotConsistent);
