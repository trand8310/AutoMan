using System.IO;
using System.Text.Json;
using AutoMan.Core;
using AutoMan.Desktop.Configuration;
using AutoMan.Desktop.Services;
using Prism.Events;
using Serilog;
using Serilog.Core;
using Serilog.Events;

public static class LayeredSettingsTests
{
    private const string Secret = "TOKEN_SENTINEL_LAYERED_5231";
    private const string PrivateUrl = "https://secret.fixture/layered-private";
    private static readonly string[] PersistedNames =
    [
        "DemoMode", "FetchUrl", "TaskName", "ExecuteUrl", "ResultUrl", "IpUrl", "DeviceUrl",
        "Multiplier", "ExecutionIntervalMs", "FetchIntervalMs", "UvIntervalMs", "ConsumerCount",
        "QueueCapacity", "PollIntervalMs", "RequestTimeoutSeconds", "ProxyMode", "ProxyRealIp", "ProxyIpDetails", "HiddenMode"
    ];

    public static Task LayerPrecedenceAndDelta()
    {
        using var directory = new TestDirectory();
        var sink = new MemorySink();
        using var logger = CreateLogger(sink);
        var appPath = Path.Combine(directory.Path, "application.fixture.json");
        var baseline = Baseline();
        WriteApplication(appPath, baseline);
        var originalApplication = File.ReadAllBytes(appPath);
        var service = new JsonSettingsService(logger, appPath);
        Assert(service.ApplicationSettingsPath == appPath, "Explicit application path was ignored.");
        Assert(service.SettingsPath == Path.Combine(directory.Path, "appsettings.user.json"), "User path differs.");
        Assert(AppPaths.ApplicationSettingsPath == Path.Combine(AppContext.BaseDirectory, "appsettings.json"), "Application path depends on user data.");
        File.WriteAllText(service.SettingsPath, """
            {"Application":{"Logging":{"MinimumLevel":"Fatal","BufferSize":1}},
             "Runner":{"ConsumerCount":9,"TaskName":"user-task","BearerToken":"TOKEN_SENTINEL_LAYERED_5231"}}
            """);
        var loaded = service.Load();
        Assert(loaded.ConsumerCount == 9 && loaded.TaskName == "user-task", "User overrides lost precedence.");
        AssertInherited(loaded, baseline);
        Assert(loaded.BearerToken == "", "A layer supplied credentials.");
        loaded.BearerToken = Secret;
        var callerBefore = JsonSerializer.Serialize(loaded);
        service.Save(loaded);
        Assert(JsonSerializer.Serialize(loaded) == callerBefore, "Save changed the caller's options.");
        Assert(File.ReadAllBytes(appPath).SequenceEqual(originalApplication), "Save changed application bytes.");
        AssertDelta(service.SettingsPath, "ConsumerCount", "TaskName");
        var restored = new JsonSettingsService(logger, appPath).Load();
        Assert(restored.ConsumerCount == 9 && restored.TaskName == "user-task" && restored.BearerToken == "", "Reopen changed overrides.");
        AssertInherited(restored, baseline);

        baseline.PollIntervalMs = 2701;
        baseline.FetchIntervalMs = 171;
        baseline.UvIntervalMs = 283;
        baseline.TaskName = "updated-app-task";
        WriteApplication(appPath, baseline);
        var changedApplication = File.ReadAllBytes(appPath);
        // The existing service keeps its startup baseline; a new service adopts deployment changes.
        Assert(service.Load().PollIntervalMs == 1701 && service.Load().FetchIntervalMs == 71, "A running service refreshed its cached baseline.");
        var restartedService = new JsonSettingsService(logger, appPath);
        var restarted = restartedService.Load();
        Assert(restarted.ConsumerCount == 9 && restarted.TaskName == "user-task", "Updated defaults replaced explicit overrides.");
        AssertInherited(restarted, baseline);
        restarted.ConsumerCount = baseline.ConsumerCount;
        restarted.TaskName = baseline.TaskName;
        restartedService.Save(restarted);
        AssertDelta(restartedService.SettingsPath);
        Assert(File.ReadAllBytes(appPath).SequenceEqual(changedApplication), "Removing overrides changed application bytes.");
        Assert(new JsonSettingsService(logger, appPath).Load().TaskName == baseline.TaskName, "Removing an override did not restore the baseline.");
        AssertNoSecrets(sink);
        return Task.CompletedTask;
    }

    public static Task LegacyMigration()
    {
        using var directory = new TestDirectory();
        var sink = new MemorySink();
        using var logger = CreateLogger(sink);
        var appPath = Path.Combine(directory.Path, "application.fixture.json");
        var baseline = Baseline();
        WriteApplication(appPath, baseline);
        var originalApplication = File.ReadAllBytes(appPath);
        var legacyPath = Path.Combine(directory.Path, "settings.json");
        const string legacy = """
            {"TaskName":"legacy-task","UvIntervalMs":619,"BearerToken":"TOKEN_SENTINEL_LAYERED_5231"}
            """;
        File.WriteAllText(legacyPath, legacy);
        var originalLegacy = File.ReadAllBytes(legacyPath);
        var service = new JsonSettingsService(logger, appPath);
        var migrated = service.Load();
        Assert(migrated.TaskName == "legacy-task" && migrated.UvIntervalMs == 619 && migrated.ConsumerCount == 7 && migrated.FetchIntervalMs == 71,
            "Legacy migration lost fields or application defaults.");
        Assert(migrated.BearerToken == "", "Migration loaded a legacy credential.");
        Assert(File.ReadAllBytes(legacyPath).SequenceEqual(originalLegacy), "Migration rewrote the legacy file.");
        AssertDelta(service.SettingsPath, "TaskName", "UvIntervalMs");
        var firstMigration = File.ReadAllBytes(service.SettingsPath);
        Assert(new JsonSettingsService(logger, appPath).Load().TaskName == "legacy-task", "Migrated settings did not reopen.");
        Assert(File.ReadAllBytes(service.SettingsPath).SequenceEqual(firstMigration), "A second load rewrote migrated overrides.");

        File.WriteAllText(service.SettingsPath, "{\"Runner\":{\"TaskName\":\"new-user-task\",\"UvIntervalMs\":777}}");
        var preferred = new JsonSettingsService(logger, appPath).Load();
        Assert(preferred.TaskName == "new-user-task" && preferred.UvIntervalMs == 777, "Legacy data outranked the new user file.");
        File.WriteAllText(service.SettingsPath, "{ broken TOKEN_SENTINEL_LAYERED_5231 https://secret.fixture/layered-private");
        var corrupt = new JsonSettingsService(logger, appPath).Load();
        Assert(corrupt.TaskName == baseline.TaskName && corrupt.UvIntervalMs == baseline.UvIntervalMs,
            "A corrupt new user file fell back to legacy data rather than application defaults.");
        // The exact test-owned user path is verified before deleting it to exercise migration again.
        Assert(service.SettingsPath == Path.Combine(directory.Path, "appsettings.user.json"), "Unexpected deletion target.");
        File.Delete(service.SettingsPath);
        var migratedAgain = new JsonSettingsService(logger, appPath).Load();
        Assert(migratedAgain.TaskName == "legacy-task" && migratedAgain.UvIntervalMs == 619, "Migration did not recover after removing the user file.");
        Assert(File.ReadAllBytes(service.SettingsPath).SequenceEqual(firstMigration), "Repeated migration was not deterministic.");
        Assert(File.ReadAllBytes(legacyPath).SequenceEqual(originalLegacy), "Repeated migration changed legacy bytes.");
        Assert(File.ReadAllBytes(appPath).SequenceEqual(originalApplication), "Migration changed application bytes.");
        Assert(Directory.GetFiles(directory.Path, "*.tmp").Length == 0, "Migration retained temporary files.");
        AssertNoSecrets(sink);
        return Task.CompletedTask;
    }

    public static Task InvalidLayersAndAtomicSave()
    {
        using var directory = new TestDirectory();
        var sink = new MemorySink();
        using var logger = CreateLogger(sink);
        var appPath = Path.Combine(directory.Path, "application.fixture.json");
        var userPath = Path.Combine(directory.Path, "appsettings.user.json");
        var baseline = Baseline();
        var invalidDocuments = new[]
        {
            "{ broken TOKEN_SENTINEL_LAYERED_5231 https://secret.fixture/layered-private",
            "{\"Runner\":{\"ConsumerCount\":\"TOKEN_SENTINEL_LAYERED_5231\",\"TaskName\":\"partial\"}}",
            "{\"Runner\":{\"ConsumerCount\":0,\"TaskName\":\"partial\"}}",
            "{\"Runner\":{\"FetchUrl\":\"not-a-url https://secret.fixture/layered-private\"}}",
            "{\"Runner\":null}"
        };
        foreach (var invalid in invalidDocuments)
        {
            File.WriteAllText(appPath, invalid);
            File.WriteAllText(userPath, "{\"Runner\":{\"TaskName\":\"valid-user\"}}");
            var fallback = new JsonSettingsService(logger, appPath).Load();
            Assert(fallback.ConsumerCount == 4 && fallback.FetchIntervalMs == 0 && fallback.TaskName == "valid-user" && fallback.BearerToken == "",
                "Invalid application defaults did not fall back independently before user overlay.");
            WriteApplication(appPath, baseline);
            File.WriteAllText(userPath, invalid);
            var userFallback = new JsonSettingsService(logger, appPath).Load();
            Assert(userFallback.ConsumerCount == 7 && userFallback.TaskName == baseline.TaskName && userFallback.UvIntervalMs == baseline.UvIntervalMs,
                "Invalid user settings did not discard the complete user layer.");
            AssertInherited(userFallback, baseline);
        }

        WriteApplication(appPath, baseline);
        var originalApplication = File.ReadAllBytes(appPath);
        File.WriteAllText(userPath, "{\"Runner\":{}}");
        var service = new JsonSettingsService(logger, appPath);
        var store = new RuntimeOptionsStore();
        var events = new EventAggregator();
        var settings = new ApplicationSettings(service, store, events, logger);
        var previous = JsonSerializer.Serialize(settings.Current);
        var version = settings.Version;
        var notifications = 0;
        events.GetEvent<SettingsChangedEvent>().Subscribe(_ => notifications++);
        // Both paths are fixed children of the test-owned directory, not computed external targets.
        Assert(service.SettingsPath == userPath && Path.GetDirectoryName(userPath) == directory.Path, "Unexpected save failure fixture path.");
        File.Delete(userPath);
        Directory.CreateDirectory(userPath);
        var candidate = settings.Current;
        candidate.PollIntervalMs++;
        var failed = false;
        try { settings.Apply(candidate); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failed = true; }
        Assert(failed, "Saving over a directory unexpectedly succeeded.");
        Assert(JsonSerializer.Serialize(settings.Current) == previous && settings.Version == version && notifications == 0,
            "A failed atomic save published runtime state or metadata.");
        Assert(store.Current.PollIntervalMs == baseline.PollIntervalMs, "A failed save changed the shared runtime store.");
        Assert(Directory.Exists(userPath), "A failed save replaced its target directory.");
        Assert(Directory.GetFiles(directory.Path, "*.tmp").Length == 0, "A failed atomic save retained temporary files.");
        Assert(File.ReadAllBytes(appPath).SequenceEqual(originalApplication), "A failed save changed application bytes.");
        Assert(sink.Events.Any(e => e.Level == LogEventLevel.Warning), "Failure paths omitted warnings.");
        AssertNoSecrets(sink);
        return Task.CompletedTask;
    }

    public static Task ApplicationOnlyLogging()
    {
        using var directory = new TestDirectory();
        var appPath = Path.Combine(directory.Path, "application.fixture.json");
        foreach (var json in new[] { "{}", "{\"Application\":{}}", "{\"Application\":{\"Logging\":{}}}" })
        {
            File.WriteAllText(appPath, json);
            var defaults = ApplicationConfiguration.Load(appPath);
            AssertLoggingDefaults(defaults);
            Assert(defaults.LoadWarning == "", "Missing optional logging fields produced a warning.");
        }
        File.WriteAllText(appPath, """
            { // Application deployment files may include comments and trailing commas.
              "aPpLiCaTiOn":{"lOgGiNg":{"minimumlevel":"dEbUg","retainedfilecountlimit":31,
              "filesizelimitbytes":10485760,"buffersize":1234,}},"Runner":{"ConsumerCount":0,},}
            """);
        var originalApplication = File.ReadAllBytes(appPath);
        File.WriteAllText(Path.Combine(directory.Path, "appsettings.user.json"), """
            {"Application":{"Logging":{"MinimumLevel":"Fatal","RetainedFileCountLimit":1,"BufferSize":1}},
             "Runner":{"BearerToken":"TOKEN_SENTINEL_LAYERED_5231"}}
            """);
        var custom = ApplicationConfiguration.Load(appPath);
        Assert(custom.LoadWarning == "" && custom.Logging.MinimumLevel == LogEventLevel.Debug &&
            custom.Logging.RetainedFileCountLimit == 31 && custom.Logging.FileSizeLimitBytes == 10485760 && custom.Logging.BufferSize == 1234,
            "Custom or case-insensitive application logging settings were ignored or overridden by user data.");
        Assert(File.ReadAllBytes(appPath).SequenceEqual(originalApplication), "Application loading changed the file.");
        foreach (var logging in new[]
        {
            "{\"MinimumLevel\":\"not-a-level\"}", "{\"MinimumLevel\":\"2\"}", "{\"MinimumLevel\":2}",
            "{\"MinimumLevel\":null}", "{\"RetainedFileCountLimit\":0}", "{\"RetainedFileCountLimit\":3651}",
            "{\"RetainedFileCountLimit\":\"14\"}", "{\"FileSizeLimitBytes\":1048575}",
            "{\"FileSizeLimitBytes\":1073741825}", "{\"BufferSize\":0}", "{\"BufferSize\":1000001}",
            "{\"BufferSize\":true}", "{\"BufferSize\":1.5}", "null", "[]"
        })
        {
            File.WriteAllText(appPath, "{\"Application\":{\"Logging\":" + logging + "}}");
            AssertLoggingFailure(ApplicationConfiguration.Load(appPath));
        }
        foreach (var json in new[]
        {
            "{ broken TOKEN_SENTINEL_LAYERED_5231 https://secret.fixture/layered-private",
            "null", "[]", "{\"Application\":null}", "{\"Application\":[]}"
        })
        {
            File.WriteAllText(appPath, json);
            AssertLoggingFailure(ApplicationConfiguration.Load(appPath));
        }
        foreach (var boundary in new[] { (1, 1048576L, 1), (3650, 1073741824L, 1000000) })
        {
            File.WriteAllText(appPath, JsonSerializer.Serialize(new
            {
                Application = new { Logging = new { MinimumLevel = "Verbose", RetainedFileCountLimit = boundary.Item1, FileSizeLimitBytes = boundary.Item2, BufferSize = boundary.Item3 } }
            }));
            var configuration = ApplicationConfiguration.Load(appPath);
            Assert(configuration.LoadWarning == "" && configuration.Logging.MinimumLevel == LogEventLevel.Verbose &&
                configuration.Logging.RetainedFileCountLimit == boundary.Item1 && configuration.Logging.FileSizeLimitBytes == boundary.Item2 &&
                configuration.Logging.BufferSize == boundary.Item3, "An inclusive logging boundary was rejected.");
        }
        foreach (var level in Enum.GetNames<LogEventLevel>())
        {
            File.WriteAllText(appPath, "{\"Application\":{\"Logging\":{\"MinimumLevel\":\"" + level + "\"}}}");
            var configuration = ApplicationConfiguration.Load(appPath);
            Assert(configuration.LoadWarning == "" && configuration.Logging.MinimumLevel == Enum.Parse<LogEventLevel>(level), "A valid logging enum was rejected.");
        }
        var missingPath = Path.Combine(directory.Path, "missing-application.json");
        var missing = ApplicationConfiguration.Load(missingPath);
        AssertLoggingDefaults(missing);
        Assert(missing.LoadWarning == nameof(FileNotFoundException), "Read failure warning is not a sanitized exception type.");
        return Task.CompletedTask;
    }

    private static RunnerOptions Baseline() => new()
    {
        DemoMode = true,
        ConsumerCount = 7,
        TaskName = "app-default-task",
        FetchUrl = "https://fixture.test/fetch?task={taskName}",
        ExecuteUrl = "https://fixture.test/execute",
        ResultUrl = "https://fixture.test/result",
        IpUrl = "https://fixture.test/ip",
        DeviceUrl = "https://fixture.test/device",
        Multiplier = 2.25,
        ExecutionIntervalMs = 37,
        FetchIntervalMs = 71,
        UvIntervalMs = 83,
        QueueCapacity = 321,
        PollIntervalMs = 1701,
        RequestTimeoutSeconds = 41,
        BearerToken = Secret
    };

    private static void WriteApplication(string path, RunnerOptions baseline) =>
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            Application = new { Logging = new { MinimumLevel = "Information", RetainedFileCountLimit = 14, FileSizeLimitBytes = 20971520, BufferSize = 10000 } },
            Runner = baseline
        }, new JsonSerializerOptions { WriteIndented = true }));

    private static void AssertInherited(RunnerOptions actual, RunnerOptions baseline)
    {
        foreach (var property in typeof(RunnerOptions).GetProperties())
        {
            if (property.Name is "ConsumerCount" or "TaskName" or "BearerToken") continue;
            Assert(Equals(property.GetValue(actual), property.GetValue(baseline)), "An application default was lost: " + property.Name);
        }
        Assert(actual.BearerToken == "", "Application credentials entered runtime settings.");
    }

    private static void AssertDelta(string path, params string[] names)
    {
        var json = File.ReadAllText(path);
        using var parsed = JsonDocument.Parse(json);
        var root = parsed.RootElement;
        Assert(root.EnumerateObject().Select(p => p.Name).SequenceEqual(new[] { "Runner" }), "User file has unexpected root sections.");
        var actualNames = root.GetProperty("Runner").EnumerateObject().Select(p => p.Name).ToArray();
        Assert(actualNames.OrderBy(n => n).SequenceEqual(names.OrderBy(n => n)), "User file is not a minimal baseline delta.");
        Assert(actualNames.All(n => PersistedNames.Contains(n, StringComparer.Ordinal)), "User file contains fields outside the allow-list.");
        Assert(!json.Contains("BearerToken", StringComparison.OrdinalIgnoreCase) && !json.Contains(Secret, StringComparison.Ordinal), "Credentials reached user persistence.");
    }

    private static Logger CreateLogger(MemorySink sink) =>
        new LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(sink).CreateLogger();

    private static void AssertNoSecrets(MemorySink sink)
    {
        foreach (var entry in sink.Events)
        {
            Assert(entry.Exception is null, "An exception object reached logs.");
            var text = entry.RenderMessage() + string.Join(';', entry.Properties.Select(p => $"{p.Key}={p.Value}"));
            Assert(!text.Contains(Secret, StringComparison.Ordinal) && !text.Contains(PrivateUrl, StringComparison.Ordinal) &&
                !text.Contains("broken", StringComparison.Ordinal), "A body, URL or token reached logs.");
            if (entry.Level >= LogEventLevel.Warning)
                Assert(entry.Properties.ContainsKey("ExceptionType"), "A failure log omitted its sanitized exception type.");
        }
    }

    private static void AssertLoggingDefaults(ApplicationConfiguration configuration) =>
        Assert(configuration.Logging.MinimumLevel == LogEventLevel.Information && configuration.Logging.RetainedFileCountLimit == 14 &&
            configuration.Logging.FileSizeLimitBytes == 20971520 && configuration.Logging.BufferSize == 10000,
            "Logging fallback differs from application defaults.");

    private static void AssertLoggingFailure(ApplicationConfiguration configuration)
    {
        AssertLoggingDefaults(configuration);
        // Syntax errors are reported by System.Text.Json's JsonReaderException subtype.
        Assert(configuration.LoadWarning is nameof(JsonException) or "JsonReaderException",
            "Invalid logging did not produce a type-only JSON exception warning: " + configuration.LoadWarning);
    }

    private static void Assert(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }
}
