using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
using AutoMan.Core;
using AutoMan.Desktop;
using AutoMan.Desktop.Configuration;
using AutoMan.Desktop.Browser;
using AutoMan.Desktop.Tests;
using AutoMan.Desktop.Services;
using Prism.Events;
using Serilog;
using Serilog.Core;
using Serilog.Events;

var tests = new (string Name, Func<Task> Run)[]
{
    ("Browser options snapshots, validation, import and atomic persistence", BrowserSettingsTests.SettingsRoundTrip),
    ("Playwright workflow validation and display profiles", WorkflowTests.Run),
    ("STA log filtering, pause, export snapshot and independent views", LogViewerTests.Run),
    ("Live launch limits, canceled waits and memory pressure", BrowserMonitorTests.LaunchLimits),
    ("Bounded browser history, retention, selection and filters", BrowserMonitorTests.HistoryAndFilters),
    ("STA debug input validation, sample and safe error display", PlaywrightDebugViewModelTests.InputAndErrors),
    ("STA debug session, diagnostics, filters, settings and cancellation", PlaywrightDebugViewModelTests.SessionLifecycle),
    ("Settings paths, allow-list persistence and no caller mutation", SettingsRoundTrip),
    ("Corrupt settings fallback and sanitized warning", CorruptSettings),
    ("Immediate duplicate guard, subscriber isolation and restart", SessionLifecycle),
    ("Dispose waits for all processor work to leave", DisposeWaits),
    ("Failure propagation, safe structured logs and recovery", FailureRecovery),
    ("Engine warning classification and no exception message leakage", EngineWarnings),
    ("Concurrent stop and disposal races", StopRaces),
    ("Shared settings initialization, fallback and defensive snapshots", SharedSettingsInitialization),
    ("Shared settings save transaction, validation and equal no-op", SharedSettingsTransaction),
    ("Shared settings Prism metadata and memory-only credentials", SharedSettingsEvents),
    ("Running settings freeze scheduling but allow dynamic snapshots", RunningSettingsUpdates),
    ("New JSON fields round-trip and legacy defaults exclude tokens", NewSettingsFields),
    ("STA settings drafts, debounce, Dispatcher notifications and disposal", SettingsDraftsOnSta),
    ("HTTP settings without execute URL save, reload and construct runner; removed drafts preserve live endpoints", HttpWithoutExecuteUrl),
    ("Layered application defaults, user precedence and minimal override persistence", LayeredSettingsTests.LayerPrecedenceAndDelta),
    ("Legacy settings migration preserves source and prioritizes user settings", LayeredSettingsTests.LegacyMigration),
    ("Invalid layers recover independently and atomic save preserves runtime", LayeredSettingsTests.InvalidLayersAndAtomicSave),
    ("Application-only logging settings validation and isolated loading", LayeredSettingsTests.ApplicationOnlyLogging)
};
if (Environment.GetEnvironmentVariable("AUTOMAN_TEST_CHROMIUM") is { Length: > 0 } chromium)
{
    tests = [.. tests,
        ("Chromium page workflow and cancellation", () => WorkflowTests.RunBrowserAsync(chromium)),
        ("Chromium queue and isolated debugging with diagnostics", () => BrowserRuntimeTests.RunBrowserAsync(chromium))
    ];
}
var failures = 0;
foreach (var test in tests)
{
    try
    {
        await test.Run().WaitAsync(TimeSpan.FromSeconds(test.Name.StartsWith("Chromium") ? 90 : 15));
        Console.WriteLine($"PASS {test.Name}");
    }
    catch (Exception ex)
    {
        failures++;
        Console.WriteLine($"FAIL {test.Name}: {ex}");
    }
}
Console.WriteLine($"RESULT: {tests.Length - failures}/{tests.Length} passed");
return failures == 0 ? 0 : 1;

static void Assert(bool value, string message)
{
    if (!value) throw new InvalidOperationException(message);
}

static void Throws<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}

static async Task ThrowsAsync<T>(Task task) where T : Exception
{
    try { await task; }
    catch (T) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}

static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
static Logger CreateLogger(MemorySink sink) => new LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(sink).CreateLogger();
static RunnerOptions Demo() => new() { ConsumerCount = 2, QueueCapacity = 3, PollIntervalMs = 5, BearerToken = "TOKEN_SENTINEL_1397" };

static void AssertNoSecrets(MemorySink sink)
{
    var events = sink.Events.ToArray();
    Assert(events.All(e => e.Exception is null), "An exception object reached Serilog.");
    var rendered = string.Join('\n', events.Select(e => e.RenderMessage() + string.Join(';', e.Properties.Select(p => $"{p.Key}={p.Value}"))));
    Assert(!rendered.Contains("TOKEN_SENTINEL_1397", StringComparison.Ordinal), "Token leaked to logs.");
    Assert(!rendered.Contains("secret.fixture", StringComparison.Ordinal), "A URL/exception message leaked to logs.");
}

static Task SettingsRoundTrip()
{
    using var directory = new TestDirectory();
    var sink = new MemorySink();
    using var logger = CreateLogger(sink);
    var service = new JsonSettingsService(logger);
    Assert(AppPaths.DataDirectory == directory.Path, "Data override was ignored.");
    Assert(AppPaths.LogDirectory == System.IO.Path.Combine(directory.Path, "logs"), "Log directory differs.");
    Assert(service.SettingsPath == System.IO.Path.Combine(directory.Path, "appsettings.user.json"), "Settings path differs.");
    Assert(service.Load().ConsumerCount == 4, "Missing settings did not produce defaults.");
    var options = Demo();
    options.FetchUrl = "https://fixture.test/fetch";
    options.ExecuteUrl = "https://fixture.test/execute";
    options.ResultUrl = "https://fixture.test/result";
    var before = JsonSerializer.Serialize(options);
    service.Save(options);
    Assert(JsonSerializer.Serialize(options) == before, "Save mutated its input.");
    foreach (var path in Directory.GetFiles(directory.Path))
    {
        var contents = File.ReadAllText(path);
        Assert(!contents.Contains(options.BearerToken, StringComparison.Ordinal), "Token persisted.");
        Assert(!contents.Contains("BearerToken", StringComparison.OrdinalIgnoreCase), "Token property persisted.");
    }
    var restored = service.Load();
    Assert(restored.BearerToken == "", "Token restored from disk.");
    Assert(restored.ConsumerCount == options.ConsumerCount && restored.FetchUrl == options.FetchUrl && restored.ResultUrl == options.ResultUrl,
        "Settings round-trip changed fields.");
    File.WriteAllText(service.SettingsPath, "{\"ConsumerCount\":7,\"BearerToken\":\"legacy-token\"}");
    Assert(service.Load().ConsumerCount == 7 && service.Load().BearerToken == "", "Legacy token was loaded.");
    service.Save(service.Load());
    Assert(!File.ReadAllText(service.SettingsPath).Contains("legacy-token", StringComparison.Ordinal), "Legacy token survived save.");
    Assert(Directory.GetFiles(directory.Path, "*.tmp").Length == 0, "Temporary settings remained.");
    AssertNoSecrets(sink);
    return Task.CompletedTask;
}

static Task CorruptSettings()
{
    using var directory = new TestDirectory();
    var sink = new MemorySink();
    using var logger = CreateLogger(sink);
    var service = new JsonSettingsService(logger);
    File.WriteAllText(service.SettingsPath, "{ secret.fixture TOKEN_SENTINEL_1397");
    var restored = service.Load();
    Assert(restored.DemoMode && restored.ConsumerCount == 4 && restored.BearerToken == "", "Corrupt settings did not fall back.");
    var warning = sink.Events.Single(e => e.Level == LogEventLevel.Warning);
    Assert(warning.Properties.ContainsKey("ExceptionType"), "Load warning omitted ExceptionType.");
    AssertNoSecrets(sink);
    return Task.CompletedTask;
}

static async Task SessionLifecycle()
{
    var sink = new MemorySink();
    using var logger = CreateLogger(sink);
    await using var service = new TaskExecutionService(new TaskRunnerFactory(), logger);
    var firstSnapshot = Signal();
    var firstLog = Signal();
    service.SnapshotChanged += _ => throw new InvalidOperationException("subscriber");
    service.SnapshotChanged += _ => firstSnapshot.TrySetResult();
    service.LogReceived += _ => throw new InvalidOperationException("subscriber");
    service.LogReceived += _ => firstLog.TrySetResult();
    var options = Demo();
    var run = service.RunAsync(options);
    Assert(service.IsRunning, "RunAsync did not synchronously reserve a session.");
    options.ConsumerCount = 0; // The in-flight session must own a copy.
    Throws<InvalidOperationException>(() => service.RunAsync(Demo()));
    await Task.WhenAll(firstSnapshot.Task, firstLog.Task);
    await service.StopAsync();
    await run;
    Assert(!service.IsRunning, "Stop completed while the service was running.");
    for (var i = 0; i < 3; i++)
    {
        var restarted = service.RunAsync(Demo());
        service.RequestStop();
        await restarted;
        Assert(!service.IsRunning, "Immediate cancellation did not finish.");
    }
    var starts = sink.Events.Where(e => e.MessageTemplate.Text.StartsWith("Session started", StringComparison.Ordinal)).ToArray();
    var finishes = sink.Events.Where(e => e.MessageTemplate.Text.StartsWith("Session completed", StringComparison.Ordinal)).ToArray();
    Assert(starts.Length == 4 && finishes.Length == 4, "Session boundaries are missing.");
    Assert(starts.Select(e => e.Properties["SessionId"].ToString()).Distinct().Count() == 4, "Session IDs were reused.");
    foreach (var item in starts.Concat(finishes))
        Assert(item.Properties.ContainsKey("ConsumerCount") && item.Properties.ContainsKey("DemoMode"), "Structured session options missing.");
    foreach (var item in finishes)
        Assert(item.Properties.ContainsKey("Succeeded") && item.Properties.ContainsKey("Failed"), "Structured counters missing.");
    AssertNoSecrets(sink);
}

static async Task DisposeWaits()
{
    var sink = new MemorySink();
    using var logger = CreateLogger(sink);
    var processor = new BlockingProcessor();
    var service = new TaskExecutionService(new DelegateFactory(o => new TaskRunner(o, processor: processor)), logger);
    var run = service.RunAsync(Demo());
    try
    {
        await processor.Started.Task;
        var disposed = service.DisposeAsync().AsTask();
        await processor.Canceled.Task;
        Assert(!disposed.IsCompleted && !run.IsCompleted && service.IsRunning, "Disposal did not wait for active work.");
        Throws<ObjectDisposedException>(() => service.RunAsync(Demo()));
        processor.Release.TrySetResult();
        await Task.WhenAll(disposed, run);
        Assert(processor.Active == 0 && !service.IsRunning, "Work remained after disposal.");
        await service.DisposeAsync();
    }
    finally
    {
        processor.Release.TrySetResult();
        await service.DisposeAsync();
    }
    AssertNoSecrets(sink);
}

static async Task FailureRecovery()
{
    var sink = new MemorySink();
    using var logger = CreateLogger(sink);
    var calls = 0;
    await using var service = new TaskExecutionService(new DelegateFactory(o =>
        Interlocked.Increment(ref calls) == 1
            ? throw new InvalidOperationException("https://secret.fixture/TOKEN_SENTINEL_1397")
            : new TaskRunner(o)), logger);
    await ThrowsAsync<InvalidOperationException>(service.RunAsync(Demo()));
    Assert(!service.IsRunning, "Fault left the service running.");
    var error = sink.Events.Single(e => e.Level == LogEventLevel.Error);
    Assert(error.Properties["ExceptionType"].ToString().Contains(nameof(InvalidOperationException), StringComparison.Ordinal), "Fault type was not logged.");
    var restarted = service.RunAsync(Demo());
    await service.StopAsync();
    await restarted;
    AssertNoSecrets(sink);
}

static async Task EngineWarnings()
{
    var sink = new MemorySink();
    using var logger = CreateLogger(sink);
    using var client = new HttpClient(new FixtureHandler());
    await using var service = new TaskExecutionService(new DelegateFactory(o => new TaskRunner(o, client)), logger);
    var warnings = Signal();
    service.LogReceived += _ =>
    {
        if (new[] { "Execution failed", "Fetch failed", "Result reporting failed" }.All(prefix =>
            sink.Events.Any(e => e.Level == LogEventLevel.Warning && e.RenderMessage().Contains(prefix, StringComparison.Ordinal))))
            warnings.TrySetResult();
    };
    var options = Demo();
    options.DemoMode = false;
    options.FetchUrl = "https://fixture.test/fetch";
    options.ExecuteUrl = "https://fixture.test/execute";
    options.ResultUrl = "https://fixture.test/result";
    var run = service.RunAsync(options);
    try { await warnings.Task; }
    finally { await service.StopAsync(); }
    await run;
    foreach (var prefix in new[] { "Execution failed", "Fetch failed", "Result reporting failed" })
        Assert(sink.Events.Any(e => e.Level == LogEventLevel.Warning && e.RenderMessage().Contains(prefix, StringComparison.Ordinal)), $"Warning missing: {prefix}");
    AssertNoSecrets(sink);
}

static async Task StopRaces()
{
    var sink = new MemorySink();
    using var logger = CreateLogger(sink);
    var service = new TaskExecutionService(new TaskRunnerFactory(), logger);
    for (var i = 0; i < 30; i++)
    {
        var run = service.RunAsync(Demo());
        var stops = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            service.RequestStop();
            await service.StopAsync();
        }));
        await Task.WhenAll(stops.Append(run));
        Assert(!service.IsRunning, "Concurrent stop left a live session.");
    }
    var last = service.RunAsync(Demo());
    await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(async () => await service.DisposeAsync())).Append(last));
    Throws<ObjectDisposedException>(() => service.RunAsync(Demo()));
    await service.StopAsync();
    AssertNoSecrets(sink);
}

static Task SharedSettingsInitialization()
{
    var sink = new MemorySink();
    using var logger = CreateLogger(sink);
    var initial = Demo();
    initial.IpUrl = "https://fixture.test/ip";
    initial.DeviceUrl = "https://fixture.test/device";
    var service = new MemorySettings(initial);
    var store = new RuntimeOptionsStore();
    var events = new EventAggregator();
    var publications = 0;
    events.GetEvent<SettingsChangedEvent>().Subscribe(_ => publications++, ThreadOption.PublisherThread);
    var settings = new ApplicationSettings(service, store, events, logger);
    Assert(service.LoadCalls == 1 && service.SaveCalls == 0, "Construction must load once without saving.");
    Assert(!settings.IsRunning && settings.CanEditScheduling, "Construction started or locked scheduling.");
    Assert(publications == 0 && settings.LastChangedAt is null, "Construction published an apply event.");
    Assert(settings.Version == store.Version && settings.Current.IpUrl == initial.IpUrl, "Shared store was not initialized.");
    Assert(settings.Current.BearerToken == "" && initial.BearerToken == "TOKEN_SENTINEL_1397", "Load did not isolate/discard persisted credentials.");
    initial.ConsumerCount = 0;
    var snapshot = settings.Current;
    snapshot.ConsumerCount = 0;
    snapshot.IpUrl = "https://mutated.fixture/ip";
    Assert(settings.Current.ConsumerCount == 2 && store.Current.ConsumerCount == 2, "Loaded options or Current escaped by reference.");
    Assert(settings.Current.IpUrl == "https://fixture.test/ip", "Mutating Current changed a live endpoint.");

    foreach (var broken in new[]
    {
        new RunnerOptions { DemoMode = false },
        new RunnerOptions { ConsumerCount = 0 },
        new RunnerOptions { IpUrl = "https://secret.fixture/TOKEN_SENTINEL_1397 invalid" , QueueCapacity = 0 }
    })
    {
        var fallbackService = new MemorySettings(broken);
        var fallback = new ApplicationSettings(fallbackService, new RuntimeOptionsStore(), new EventAggregator(), logger);
        fallback.Current.Validate();
        Assert(fallback.Current.DemoMode && fallback.Current.ConsumerCount == 4, "Invalid persisted configuration did not recover to demo defaults.");
        Assert(fallback.LoadWarning.Length > 0 && fallbackService.SaveCalls == 0, "Fallback was invisible or silently rewrote the invalid file.");
        var repaired = fallback.Current;
        repaired.PollIntervalMs++;
        fallback.Apply(repaired);
        Assert(fallback.LoadWarning == "" && fallbackService.SaveCalls == 1, "A valid edit did not repair the fallback configuration.");
    }
    var loadFailure = new MemorySettings(Demo()) { LoadFailure = new IOException("https://secret.fixture/TOKEN_SENTINEL_1397") };
    var recovered = new ApplicationSettings(loadFailure, new RuntimeOptionsStore(), new EventAggregator(), logger);
    Assert(recovered.Current.DemoMode && recovered.LoadWarning.Length > 0, "Load IO failure did not recover visibly.");
    Assert(sink.Events.Where(e => e.Level == LogEventLevel.Warning).All(e => e.Properties.ContainsKey("ExceptionType")), "Fallback warnings omitted exception types.");
    AssertNoSecrets(sink);
    return Task.CompletedTask;
}

static Task SharedSettingsTransaction()
{
    var sink = new MemorySink();
    using var logger = CreateLogger(sink);
    var service = new MemorySettings(Demo());
    var store = new RuntimeOptionsStore();
    var events = new EventAggregator();
    var settings = new ApplicationSettings(service, store, events, logger);
    var publications = new List<SettingsChange>();
    events.GetEvent<SettingsChangedEvent>().Subscribe(publications.Add, ThreadOption.PublisherThread);
    var before = JsonSerializer.Serialize(settings.Current);
    var version = settings.Version;
    var storeChanges = 0;
    store.Changed += _ => storeChanges++;
    settings.Apply(settings.Current);
    Assert(settings.Version == version && service.SaveCalls == 0 && publications.Count == 0 && storeChanges == 0, "Equal apply was not a complete no-op.");
    var invalid = settings.Current;
    invalid.RequestTimeoutSeconds = 0;
    Throws<ArgumentException>(() => settings.Apply(invalid));
    Assert(service.SaveCalls == 0 && settings.Version == version, "Invalid options reached persistence or runtime.");
    var candidate = settings.Current;
    candidate.PollIntervalMs = 71;
    service.SaveFailure = new IOException("https://secret.fixture/TOKEN_SENTINEL_1397");
    Throws<IOException>(() => settings.Apply(candidate));
    Assert(JsonSerializer.Serialize(settings.Current) == before && settings.Version == version, "Failed Save changed runtime data/version.");
    Assert(storeChanges == 0 && publications.Count == 0 && settings.LastChangedAt is null, "Failed Save emitted a change or changed its timestamp.");
    service.SaveFailure = null;
    service.BeforeSave = _ =>
    {
        Assert(settings.Version == version && settings.Current.PollIntervalMs != 71, "Runtime was published before Save completed.");
        Assert(publications.Count == 0 && storeChanges == 0, "An observer saw a change before Save completed.");
    };
    settings.Apply(candidate);
    Assert(settings.Current.PollIntervalMs == 71 && settings.Version == version + 1, "Successful save did not publish one revision.");
    Assert(service.SaveCalls == 2 && publications.Count == 1 && storeChanges == 1, "Successful transaction emitted an unexpected number of changes.");
    candidate.PollIntervalMs = 99;
    Assert(settings.Current.PollIntervalMs == 71, "Apply retained the caller's mutable options.");
    settings.Apply(settings.Current);
    Assert(service.SaveCalls == 2 && settings.Version == version + 1 && publications.Count == 1, "Repeated equivalent values were persisted.");
    service.BeforeSave = null;
    var cadenceOnly = settings.Current;
    cadenceOnly.FetchIntervalMs = 48;
    settings.Apply(cadenceOnly);
    cadenceOnly = settings.Current;
    cadenceOnly.UvIntervalMs = 96;
    settings.Apply(cadenceOnly);
    Assert(settings.Version == version + 3 && settings.Current.FetchIntervalMs == 48 && settings.Current.UvIntervalMs == 96 &&
        publications.Count == 3, "Changing only Fetch/UV cadence was treated as an equal no-op.");
    var named = settings.Current;
    named.TaskName = "中文 task & one";
    settings.Apply(named);
    Assert(settings.Version == version + 4 && settings.Current.TaskName == named.TaskName &&
        store.Current.TaskName == named.TaskName && publications.Count == 4,
        "Changing only TaskName was swallowed or lost in runtime snapshots.");
    settings.Apply(settings.Current);
    Assert(settings.Version == version + 4 && publications.Count == 4, "Equal TaskName was not a no-op.");
    named.TaskName = "external mutation";
    Assert(settings.Current.TaskName == "中文 task & one", "TaskName snapshot retained caller mutation.");
    AssertNoSecrets(sink);
    return Task.CompletedTask;
}

static Task SharedSettingsEvents()
{
    var sink = new MemorySink();
    using var logger = CreateLogger(sink);
    var service = new MemorySettings(Demo());
    var events = new EventAggregator();
    var settings = new ApplicationSettings(service, new RuntimeOptionsStore(), events, logger);
    var publications = new List<SettingsChange>();
    events.GetEvent<SettingsChangedEvent>().Subscribe(publications.Add, ThreadOption.PublisherThread);
    var candidate = settings.Current;
    candidate.BearerToken = "TOKEN_SENTINEL_1397";
    candidate.IpUrl = "https://secret.fixture/ip";
    candidate.DeviceUrl = "https://fixture.test/device";
    var before = DateTimeOffset.Now;
    settings.Apply(candidate);
    var after = DateTimeOffset.Now;
    Assert(settings.Current.BearerToken == candidate.BearerToken, "Session token was dropped from the runtime snapshot.");
    Assert(service.Saved is not null && service.Saved.BearerToken == "", "Token was passed across the persistence boundary.");
    var change = publications.Single();
    Assert(change.Version == settings.Version && change.ChangedAt == settings.LastChangedAt, "Event metadata differs from the committed revision.");
    Assert(change.ChangedAt >= before && change.ChangedAt <= after, "Event time does not describe the apply operation.");
    var propertyNames = typeof(SettingsChange).GetProperties().Select(p => p.Name).OrderBy(n => n).ToArray();
    Assert(propertyNames.SequenceEqual(new[] { "ChangedAt", "Version" }), "SettingsChange exposes fields beyond version/time metadata.");
    var serialized = JsonSerializer.Serialize(change);
    Assert(!serialized.Contains("TOKEN_SENTINEL", StringComparison.Ordinal) && !serialized.Contains("fixture", StringComparison.Ordinal), "Change metadata leaked a token or endpoint.");
    AssertNoSecrets(sink);
    return Task.CompletedTask;
}

static Task RunningSettingsUpdates()
{
    var sink = new MemorySink();
    using var logger = CreateLogger(sink);
    var service = new MemorySettings(Demo());
    var settings = new ApplicationSettings(service, new RuntimeOptionsStore(), new EventAggregator(), logger);
    var notifications = new List<string?>();
    settings.PropertyChanged += (_, args) => notifications.Add(args.PropertyName);
    settings.IsRunning = true;
    Assert(!settings.CanEditScheduling && notifications.Contains(nameof(ApplicationSettings.IsRunning)) &&
        notifications.Contains(nameof(ApplicationSettings.CanEditScheduling)), "Run-state notifications were omitted.");
    var version = settings.Version;
    foreach (var mutate in new Action<RunnerOptions>[]
    {
        o => o.DemoMode = !o.DemoMode,
        o => o.ConsumerCount++,
        o => o.QueueCapacity++
    })
    {
        var locked = settings.Current;
        // Supply valid HTTP fields so the demo-mode test exercises the scheduling lock.
        locked.FetchUrl = "https://fixture.test/fetch";
        locked.ExecuteUrl = "https://fixture.test/execute";
        mutate(locked);
        Throws<ArgumentException>(() => settings.Apply(locked));
    }
    Assert(service.SaveCalls == 0 && settings.Version == version, "A locked scheduling field was persisted.");
    var dynamic = settings.Current;
    dynamic.TaskName = "running-task";
    dynamic.FetchUrl = "https://fixture.test/fetch-next";
    dynamic.ExecuteUrl = "https://fixture.test/execute-next";
    dynamic.ResultUrl = "https://fixture.test/result-next";
    dynamic.IpUrl = "https://fixture.test/ip-next";
    dynamic.DeviceUrl = "https://fixture.test/device-next";
    dynamic.PollIntervalMs = 103;
    dynamic.RequestTimeoutSeconds = 11;
    dynamic.Multiplier = 2.5;
    dynamic.ExecutionIntervalMs = 17;
    dynamic.FetchIntervalMs = 23;
    dynamic.UvIntervalMs = 51;
    settings.Apply(dynamic);
    Assert(settings.Current.TaskName == "running-task" && settings.Current.FetchUrl == dynamic.FetchUrl && settings.Current.DeviceUrl == dynamic.DeviceUrl &&
        settings.Current.PollIntervalMs == 103 && settings.Current.RequestTimeoutSeconds == 11 &&
        settings.Current.Multiplier == 2.5 && settings.Current.ExecutionIntervalMs == 17 &&
        settings.Current.FetchIntervalMs == 23 && settings.Current.UvIntervalMs == 51,
        "Dynamic endpoint/timing fields did not update while running.");
    settings.IsRunning = false;
    var stopped = settings.Current;
    stopped.ConsumerCount++;
    stopped.QueueCapacity++;
    settings.Apply(stopped);
    Assert(settings.CanEditScheduling && settings.Current.ConsumerCount == 3 && settings.Current.QueueCapacity == 4, "Stopped scheduling remained frozen.");
    AssertNoSecrets(sink);
    return Task.CompletedTask;
}

static Task NewSettingsFields()
{
    using var directory = new TestDirectory();
    var sink = new MemorySink();
    using var logger = CreateLogger(sink);
    var service = new JsonSettingsService(logger);
    var options = Demo();
    options.IpUrl = "https://fixture.test/ip";
    options.DeviceUrl = "https://fixture.test/device";
    options.Multiplier = 3.25;
    options.TaskName = "中文商品 A & B/#?";
    options.ExecutionIntervalMs = 234;
    options.FetchIntervalMs = 75;
    options.UvIntervalMs = 89;
    service.Save(options);
    var restored = service.Load();
    Assert(restored.TaskName == options.TaskName && restored.IpUrl == options.IpUrl && restored.DeviceUrl == options.DeviceUrl &&
        restored.Multiplier == 3.25 && restored.ExecutionIntervalMs == 234 &&
        restored.FetchIntervalMs == 75 && restored.UvIntervalMs == 89, "New JSON fields did not round-trip.");
    var json = File.ReadAllText(service.SettingsPath);
    using (var parsed = JsonDocument.Parse(json))
    {
        foreach (var name in new[] { "TaskName", "IpUrl", "DeviceUrl", "Multiplier", "ExecutionIntervalMs", "FetchIntervalMs", "UvIntervalMs" })
            Assert(parsed.RootElement.GetProperty("Runner").TryGetProperty(name, out _), $"New property was not persisted: {name}");
        Assert(!parsed.RootElement.TryGetProperty("BearerToken", out _), "Token property entered the JSON allow-list.");
    }
    Assert(!json.Contains(options.BearerToken, StringComparison.Ordinal), "Token value entered the JSON file.");
    File.WriteAllText(service.SettingsPath, "{\"DemoMode\":true,\"ConsumerCount\":6,\"BearerToken\":\"legacy-token\"}");
    var legacy = service.Load();
    Assert(legacy.TaskName == "" && legacy.ConsumerCount == 6 && legacy.IpUrl == "" && legacy.DeviceUrl == "" &&
        legacy.Multiplier == 1 && legacy.ExecutionIntervalMs == 0 && legacy.FetchIntervalMs == 0 && legacy.UvIntervalMs == 0 && legacy.BearerToken == "", "Legacy defaults or credential exclusion regressed.");
    Assert(Directory.GetFiles(directory.Path, "*.tmp").Length == 0, "JSON save retained temporary files.");
    AssertNoSecrets(sink);
    return Task.CompletedTask;
}

static Task HttpWithoutExecuteUrl()
{
    var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var thread = new Thread(() =>
    {
        try
        {
            using var directory = new TestDirectory();
            using var logger = CreateLogger(new MemorySink());
            var appPath = Path.Combine(directory.Path, "application.fixture.json");
            File.WriteAllText(appPath, "{\"Runner\":{}}");
            var service = new JsonSettingsService(logger, appPath);
            var events = new EventAggregator();
            var settings = new ApplicationSettings(service, new RuntimeOptionsStore(), events, logger);
            using var viewModel = new SettingsViewModel(settings, events);
            viewModel.FetchUrl = "http://127.0.0.1:1/tasks";
            viewModel.UseHttp = true;
            Assert(viewModel.ApplyPending() && viewModel.ValidationMessage == "", "HTTP draft still requires a removed execute URL.");
            Assert(!settings.Current.DemoMode && settings.Current.ExecuteUrl == "", "HTTP configuration fell back to demo mode.");
            var restored = new ApplicationSettings(new JsonSettingsService(logger, appPath), new RuntimeOptionsStore(), new EventAggregator(), logger);
            Assert(!restored.Current.DemoMode && restored.Current.FetchUrl == viewModel.FetchUrl && restored.Current.ExecuteUrl == "" && restored.LoadWarning == "",
                "Fetch-only HTTP settings did not persist or reload independently of ExecuteUrl.");
            var runner = new TaskRunnerFactory().Create(restored.Current);
            runner.DisposeAsync().AsTask().GetAwaiter().GetResult();
            using (var parsed = JsonDocument.Parse(File.ReadAllText(service.SettingsPath)))
                Assert(!parsed.RootElement.GetProperty("Runner").TryGetProperty("ExecuteUrl", out _), "Empty removed endpoint was written as a user override.");

            // A view created before an external optional endpoint update must not erase it.
            var latest = settings.Current;
            latest.ExecuteUrl = "https://fixture.test/execute-latest";
            latest.ResultUrl = "https://fixture.test/result-latest";
            settings.Apply(latest);
            viewModel.PollIntervalMs = "45";
            Assert(viewModel.ApplyPending() && settings.Current.ExecuteUrl == latest.ExecuteUrl && settings.Current.ResultUrl == latest.ResultUrl,
                "Removed endpoint drafts overwrote the latest optional configuration.");
            var version = settings.Version;
            viewModel.FetchUrl = "not-an-http-url";
            Assert(!viewModel.ApplyPending() && settings.Version == version, "Making execute URL optional disabled fetch URL validation.");
            completion.TrySetResult();
        }
        catch (Exception ex) { completion.TrySetException(ex); }
        finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
    }) { IsBackground = true };
    thread.SetApartmentState(ApartmentState.STA);
    thread.Start();
    return completion.Task;
}

static Task SettingsDraftsOnSta()
{
    var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var thread = new Thread(() =>
    {
        try
        {
            var sink = new MemorySink();
            using var logger = CreateLogger(sink);
            var service = new MemorySettings(Demo());
            var events = new EventAggregator();
            var settings = new ApplicationSettings(service, new RuntimeOptionsStore(), events, logger);
            using var viewModel = new SettingsViewModel(settings, events);
            var staThreadId = Environment.CurrentManagedThreadId;
            var schedulingNotifications = new List<int>();
            viewModel.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(SettingsViewModel.CanEditScheduling))
                    schedulingNotifications.Add(Environment.CurrentManagedThreadId);
            };
            viewModel.ConsumerCount = "unfinished";
            var version = settings.Version;
            Assert(!viewModel.ApplyPending() && settings.Version == version && viewModel.ValidationMessage.Length > 0,
                "Invalid draft changed the runtime or omitted inline feedback.");
            var live = settings.Current;
            live.Multiplier = 4.5;
            live.ExecutionIntervalMs = 81;
            settings.Apply(live);
            Assert(viewModel.ConsumerCount == "unfinished" && viewModel.Revision == settings.Version,
                "A live homepage update overwrote an unfinished draft or left revision stale.");
            viewModel.ConsumerCount = "3";
            viewModel.IpUrl = "https://fixture.test/ip-draft";
            viewModel.SetToken("TOKEN_SENTINEL_1397");
            Assert(viewModel.ApplyPending(), "A valid draft did not apply.");
            Assert(settings.Current.Multiplier == 4.5 && settings.Current.ExecutionIntervalMs == 81 &&
                settings.Current.ConsumerCount == 3 && settings.Current.BearerToken == "TOKEN_SENTINEL_1397",
                "Applying settings overwrote homepage live parameters or lost the session token.");
            Assert(service.Saved is not null && service.Saved.BearerToken == "", "SettingsVM persisted the session token.");
            var revisionBeforeStaleEvent = viewModel.Revision;
            var changedBeforeStaleEvent = viewModel.LastChangedAt;
            events.GetEvent<SettingsChangedEvent>().Publish(new SettingsChange(revisionBeforeStaleEvent - 1, DateTimeOffset.MinValue));
            Assert(viewModel.Revision == revisionBeforeStaleEvent && viewModel.LastChangedAt == changedBeforeStaleEvent,
                "An out-of-order notification regressed the displayed revision/time.");
            Task.Run(() => settings.IsRunning = true).GetAwaiter().GetResult();
            PumpUntil(() => schedulingNotifications.Count > 0, TimeSpan.FromSeconds(2));
            Assert(!viewModel.CanEditScheduling && schedulingNotifications.All(id => id == staThreadId),
                "Background run-state notifications did not marshal to the STA Dispatcher.");
            viewModel.PollIntervalMs = "29";
            PumpUntil(() => settings.Current.PollIntervalMs == 29, TimeSpan.FromSeconds(2));
            Assert(viewModel.ValidationMessage == "" && viewModel.LastChangedAt == settings.LastChangedAt,
                "Debounced valid edit omitted state/time notifications.");
            viewModel.PollIntervalMs = "not-a-number";
            var lastVersion = settings.Version;
            PumpUntil(() => viewModel.ValidationMessage.Length > 0, TimeSpan.FromSeconds(2));
            Assert(settings.Current.PollIntervalMs == 29 && settings.Version == lastVersion,
                "Debounced invalid draft replaced the last valid snapshot.");
            viewModel.PollIntervalMs = "31";
            viewModel.Dispose();
            var done = false;
            var settle = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(550) };
            settle.Tick += (_, _) => { settle.Stop(); done = true; };
            settle.Start();
            PumpUntil(() => done, TimeSpan.FromSeconds(2));
            Assert(settings.Current.PollIntervalMs == 29 && !viewModel.ApplyPending(), "Disposed settings VM applied a pending timer.");
            schedulingNotifications.Clear();
            settings.IsRunning = false;
            Assert(schedulingNotifications.Count == 0, "Disposed settings VM retained a configuration subscription.");
            var execution = new TaskExecutionService(new TaskRunnerFactory(), logger);
            var browserStore = new BrowserSettingsStore(ApplicationConfiguration.Load(), logger);
            var runtime = new BrowserRuntime(new BrowserAdmission(browserStore), browserStore, logger);
            var browser = new PlaywrightTaskProcessor(new PlaywrightDriverFactory(), new ChromiumTaskExecution(), logger, browserStore, runtime);
            using (var freshSettings = new SettingsViewModel(settings, events))
            using (var home = new MainViewModel(execution, settings, freshSettings, events, logger, Dispatcher.CurrentDispatcher, runtime, browserStore, browser))
            {
                var navigationChanges = new List<string?>();
                home.PropertyChanged += (_, e) => navigationChanges.Add(e.PropertyName);
                foreach (var tab in home.Navigation)
                {
                    tab.Command.Execute();
                    Assert(tab.Selected && home.Navigation.Count(t => t.Selected) == 1, "Navigation selected the wrong page.");
                    Assert(home.ShowQueueControls == (home.IsHomePage || home.IsSettingsPage), "Queue controls leaked into another page.");
                }
                home.ShowHomeCommand.Execute();
                home.ShowSettingsCommand.Execute();
                Assert(home.IsSettingsPage && !home.IsHomePage && navigationChanges.Contains(nameof(MainViewModel.IsHomePage)),
                    "Navigation did not update the active page / selection binding.");
                home.ShowHomeCommand.Execute();
                Assert(home.IsHomePage && !home.IsSettingsPage, "Home navigation did not restore the homepage.");
                var revision = settings.Version;
                home.FetchIntervalMs = "-1";
                home.ApplyLiveCommand.Execute();
                Assert(settings.Version == revision && home.ValidationMessage.Length > 0, "Invalid fetch cadence was applied.");
                home.FetchIntervalMs = "88";
                home.UvIntervalMs = "bad";
                home.ApplyLiveCommand.Execute();
                Assert(settings.Version == revision, "Invalid UV cadence partially published the fetch draft.");
                home.UvIntervalMs = "240";
                home.Multiplier = "2";
                home.ExecutionIntervalMs = "120";
                home.TaskName = "bad\nname";
                home.ApplyLiveCommand.Execute();
                Assert(settings.Version == revision && home.ValidationMessage.Length > 0,
                    "Invalid multiline TaskName partially published homepage drafts.");
                home.TaskName = new string('x', 257);
                home.ApplyLiveCommand.Execute();
                Assert(settings.Version == revision, "Oversized TaskName was persisted.");
                home.TaskName = "中文 task & one";
                home.ApplyLiveCommand.Execute();
                Assert(settings.Current.TaskName == "中文 task & one" && settings.Current.FetchIntervalMs == 88 && settings.Current.UvIntervalMs == 240 &&
                    settings.Current.ExecutionIntervalMs == 120 && settings.Current.Multiplier == 2 && home.ValidationMessage == "",
                    "Homepage cadence values did not publish together.");
                freshSettings.PollIntervalMs = "37";
                Assert(freshSettings.ApplyPending() && settings.Current.TaskName == "中文 task & one" &&
                    settings.Current.FetchIntervalMs == 88 && settings.Current.UvIntervalMs == 240,
                    "Settings draft overwrote the homepage fetch/UV cadence.");
                home.UvIntervalMs = "280";
                PumpUntil(() => settings.Current.UvIntervalMs == 280, TimeSpan.FromSeconds(2));
                Assert(settings.Current.FetchIntervalMs == 88 && settings.Current.TaskName == "中文 task & one",
                    "Debounced UV cadence lost the fetch interval or TaskName.");
                home.TaskName = "next-name";
                PumpUntil(() => settings.Current.TaskName == "next-name", TimeSpan.FromSeconds(2));
                Assert(settings.Current.UvIntervalMs == 280 && home.ValidationMessage == "",
                    "Debounced TaskName changed the UV interval or retained validation.");
                home.TaskName = "";
                home.ApplyLiveCommand.Execute();
                Assert(settings.Current.TaskName == "" && service.Saved?.TaskName == "", "Clearing TaskName was not published/persisted.");
            }
            execution.DisposeAsync().AsTask().GetAwaiter().GetResult();
            AssertNoSecrets(sink);
            completion.TrySetResult();
        }
        catch (Exception ex) { completion.TrySetException(ex); }
        finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
    }) { IsBackground = true, Name = "AutoMan.Settings.STA.Tests" };
    thread.SetApartmentState(ApartmentState.STA);
    thread.Start();
    return completion.Task;
}

static void PumpUntil(Func<bool> condition, TimeSpan timeout)
{
    if (condition()) return;
    var frame = new DispatcherFrame();
    var deadline = DateTime.UtcNow + timeout;
    var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(10) };
    timer.Tick += (_, _) =>
    {
        if (condition() || DateTime.UtcNow >= deadline) frame.Continue = false;
    };
    timer.Start();
    try { Dispatcher.PushFrame(frame); }
    finally { timer.Stop(); }
    Assert(condition(), "STA Dispatcher condition timed out.");
}

sealed class MemorySettings(RunnerOptions initial) : ISettingsService
{
    public int LoadCalls { get; private set; }
    public int SaveCalls { get; private set; }
    public Exception? LoadFailure { get; set; }
    public Exception? SaveFailure { get; set; }
    public Action<RunnerOptions>? BeforeSave { get; set; }
    public RunnerOptions? Saved { get; private set; }
    public string SettingsPath => "memory://settings";
    public RunnerOptions Load()
    {
        LoadCalls++;
        if (LoadFailure is not null) throw LoadFailure;
        return initial;
    }
    public void Save(RunnerOptions options)
    {
        SaveCalls++;
        BeforeSave?.Invoke(options);
        if (SaveFailure is not null) throw SaveFailure;
        Saved = JsonSerializer.Deserialize<RunnerOptions>(JsonSerializer.Serialize(options))!;
    }
}

sealed class MemorySink : ILogEventSink
{
    public ConcurrentQueue<LogEvent> Events { get; } = new();
    public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
}

sealed class DelegateFactory(Func<RunnerOptions, TaskRunner> create) : ITaskRunnerFactory
{
    public TaskRunner Create(RunnerOptions options) => create(options);
}

sealed class BlockingProcessor : ITaskProcessor
{
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Canceled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _active;
    public int Active => Volatile.Read(ref _active);

    public async Task ProcessAsync(TaskItem item, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _active);
        using var registration = cancellationToken.Register(() => Canceled.TrySetResult());
        Started.TrySetResult();
        try { await Release.Task.ConfigureAwait(false); }
        finally { Interlocked.Decrement(ref _active); }
    }
}

sealed class FixtureHandler : HttpMessageHandler
{
    private int _fetches;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri!.AbsolutePath == "/fetch" && Interlocked.Increment(ref _fetches) == 1)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"id\":\"one\",\"type\":\"fixture\",\"payload\":{}}", Encoding.UTF8, "application/json")
            });
        }
        throw new HttpRequestException("https://secret.fixture/TOKEN_SENTINEL_1397");
    }
}

sealed class TestDirectory : IDisposable
{
    private readonly string? _previous = Environment.GetEnvironmentVariable("AUTOMAN_DATA_DIR");
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "AutoMan.Desktop.Tests", Guid.NewGuid().ToString("N"));
    public TestDirectory()
    {
        Directory.CreateDirectory(Path);
        Environment.SetEnvironmentVariable("AUTOMAN_DATA_DIR", Path);
    }
    public void Dispose()
    {
        Environment.SetEnvironmentVariable("AUTOMAN_DATA_DIR", _previous);
        // Path was created by this instance from a fixed test-only prefix plus a GUID.
        Directory.Delete(Path, recursive: true);
    }
}
