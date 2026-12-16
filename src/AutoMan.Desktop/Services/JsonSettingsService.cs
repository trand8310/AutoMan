using System.IO;
using System.Text.Json;
using AutoMan.Core;
using Serilog;

namespace AutoMan.Desktop.Services;

/// <summary>Read-only application defaults plus atomic, allow-listed per-user overrides.</summary>
public sealed class JsonSettingsService : ISettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };
    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };
    private readonly ILogger _logger;
    private readonly object _gate = new();
    private readonly string _legacySettingsPath;
    private PersistedSettings? _applicationDefaults;

    public JsonSettingsService(ILogger logger, string? applicationSettingsPath = null)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        ApplicationSettingsPath = applicationSettingsPath ?? AppPaths.ApplicationSettingsPath;
        SettingsPath = Path.Combine(AppPaths.DataDirectory, "appsettings.user.json");
        _legacySettingsPath = Path.Combine(AppPaths.DataDirectory, "settings.json");
    }

    public string ApplicationSettingsPath { get; }
    public string SettingsPath { get; }

    public RunnerOptions Load()
    {
        lock (_gate)
        {
            var defaults = ApplicationDefaults;
            var isLegacy = !File.Exists(SettingsPath) && File.Exists(_legacySettingsPath);
            var path = isLegacy ? _legacySettingsPath : SettingsPath;
            try
            {
                if (!File.Exists(path)) return defaults.ToOptions();
                using var document = JsonDocument.Parse(File.ReadAllText(path), DocumentOptions);
                var options = Overlay(defaults, SelectRunnerLayer(document.RootElement, allowFlat: true)).ToOptions();
                options.Validate();
                if (isLegacy)
                {
                    // Keep the original file intact. The new user file wins on every later startup.
                    try { WriteUserSettings(PersistedSettings.From(options), defaults); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        _logger.Warning("Settings migration save failed; retaining legacy values. ExceptionType={ExceptionType}", ex.GetType().Name);
                    }
                }
                return options;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
            {
                _logger.Warning("User settings load failed; using application defaults. ExceptionType={ExceptionType}", ex.GetType().Name);
                return defaults.ToOptions();
            }
        }
    }

    public void Save(RunnerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        // Convert before validating/serializing: credentials never enter the disk representation.
        var settings = PersistedSettings.From(options);
        settings.ToOptions().Validate();
        lock (_gate)
        {
            try { WriteUserSettings(settings, ApplicationDefaults); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                _logger.Warning("User settings save failed. ExceptionType={ExceptionType}", ex.GetType().Name);
                throw;
            }
        }
    }

    // One baseline per service lifetime: deployment defaults take effect at the next startup.
    private PersistedSettings ApplicationDefaults => _applicationDefaults ??= ReadApplicationDefaults();

    private PersistedSettings ReadApplicationDefaults()
    {
        var defaults = new PersistedSettings();
        try
        {
            if (!File.Exists(ApplicationSettingsPath)) return defaults;
            using var document = JsonDocument.Parse(File.ReadAllText(ApplicationSettingsPath), DocumentOptions);
            var merged = Overlay(defaults, SelectRunnerLayer(document.RootElement, allowFlat: false));
            merged.ToOptions().Validate();
            return merged;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            _logger.Warning("Application runner defaults load failed; using built-in defaults. ExceptionType={ExceptionType}", ex.GetType().Name);
            return defaults;
        }
    }

    private static JsonElement? SelectRunnerLayer(JsonElement root, bool allowFlat)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new JsonException("A configuration object is required.");
        foreach (var property in root.EnumerateObject())
        {
            if (!property.Name.Equals("Runner", StringComparison.OrdinalIgnoreCase)) continue;
            if (property.Value.ValueKind != JsonValueKind.Object) throw new JsonException("Runner must be an object.");
            return property.Value;
        }
        return allowFlat ? root : null;
    }

    private static PersistedSettings Overlay(PersistedSettings defaults, JsonElement? layer)
    {
        if (layer is null) return defaults;
        var values = JsonSerializer.SerializeToElement(defaults, JsonOptions).EnumerateObject()
            .ToDictionary(p => p.Name, p => p.Value, StringComparer.OrdinalIgnoreCase);
        foreach (var property in layer.Value.EnumerateObject())
        {
            // Ignore unknown keys, Application settings and credentials, even in legacy files.
            if (values.ContainsKey(property.Name)) values[property.Name] = property.Value;
        }
        return JsonSerializer.Deserialize<PersistedSettings>(JsonSerializer.Serialize(values, JsonOptions), JsonOptions)
            ?? throw new JsonException("Runner configuration is empty.");
    }

    private void WriteUserSettings(PersistedSettings settings, PersistedSettings defaults)
    {
        var baseline = JsonSerializer.SerializeToElement(defaults, JsonOptions);
        var overrides = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in JsonSerializer.SerializeToElement(settings, JsonOptions).EnumerateObject())
        {
            if (!JsonElement.DeepEquals(property.Value, baseline.GetProperty(property.Name)))
                overrides.Add(property.Name, property.Value);
        }
        var content = JsonSerializer.Serialize(new { Runner = overrides }, JsonOptions);
        var directory = Path.GetDirectoryName(SettingsPath)!;
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(directory, $"appsettings.user.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temporaryPath, content);
            File.Move(temporaryPath, SettingsPath, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporaryPath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    // Shared by all layers. BearerToken is intentionally absent from this allow-list.
    private sealed class PersistedSettings
    {
        public PersistedSettings() { }

        public bool DemoMode { get; set; } = true;
        public bool ProxyMode { get; set; }
        public bool ProxyRealIp { get; set; }
        public bool ProxyIpDetails { get; set; }
        public bool HiddenMode { get; set; }
        public string TaskName { get; set; } = "";
        public string FetchUrl { get; set; } = "";
        public string ExecuteUrl { get; set; } = "";
        public string ResultUrl { get; set; } = "";
        public string IpUrl { get; set; } = "";
        public string DeviceUrl { get; set; } = "";
        public double Multiplier { get; set; } = 1;
        public int ExecutionIntervalMs { get; set; }
        public int FetchIntervalMs { get; set; }
        public int UvIntervalMs { get; set; }
        public int ConsumerCount { get; set; } = 4;
        public int QueueCapacity { get; set; } = 100;
        public int PollIntervalMs { get; set; } = 1000;
        public int RequestTimeoutSeconds { get; set; } = 30;

        public static PersistedSettings From(RunnerOptions options) => new()
        {
            DemoMode = options.DemoMode,
            ProxyMode = options.ProxyMode,
            ProxyRealIp = options.ProxyRealIp,
            ProxyIpDetails = options.ProxyIpDetails,
            HiddenMode = options.HiddenMode,
            TaskName = options.TaskName ?? "",
            FetchUrl = options.FetchUrl ?? "",
            ExecuteUrl = options.ExecuteUrl ?? "",
            ResultUrl = options.ResultUrl ?? "",
            IpUrl = options.IpUrl ?? "",
            DeviceUrl = options.DeviceUrl ?? "",
            Multiplier = options.Multiplier,
            ExecutionIntervalMs = options.ExecutionIntervalMs,
            FetchIntervalMs = options.FetchIntervalMs,
            UvIntervalMs = options.UvIntervalMs,
            ConsumerCount = options.ConsumerCount,
            QueueCapacity = options.QueueCapacity,
            PollIntervalMs = options.PollIntervalMs,
            RequestTimeoutSeconds = options.RequestTimeoutSeconds
        };

        public RunnerOptions ToOptions() => new()
        {
            DemoMode = DemoMode,
            ProxyMode = ProxyMode,
            ProxyRealIp = ProxyRealIp,
            ProxyIpDetails = ProxyIpDetails,
            HiddenMode = HiddenMode,
            TaskName = TaskName ?? "",
            FetchUrl = FetchUrl ?? "",
            ExecuteUrl = ExecuteUrl ?? "",
            ResultUrl = ResultUrl ?? "",
            IpUrl = IpUrl ?? "",
            DeviceUrl = DeviceUrl ?? "",
            Multiplier = Multiplier,
            ExecutionIntervalMs = ExecutionIntervalMs,
            FetchIntervalMs = FetchIntervalMs,
            UvIntervalMs = UvIntervalMs,
            ConsumerCount = ConsumerCount,
            QueueCapacity = QueueCapacity,
            PollIntervalMs = PollIntervalMs,
            RequestTimeoutSeconds = RequestTimeoutSeconds
        };
    }
}
