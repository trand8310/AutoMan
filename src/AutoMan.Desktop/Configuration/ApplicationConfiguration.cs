using System.IO;
using System.Security;
using System.Text.Json;
using AutoMan.Desktop.Services;
using Serilog.Events;

namespace AutoMan.Desktop.Configuration;

/// <summary>Read-only application settings captured once at startup, never from user settings.</summary>
public sealed class ApplicationConfiguration
{
    private ApplicationConfiguration(
        LoggingConfiguration logging, string loadWarning = "", string? chromiumExecutablePath = null)
    {
        Logging = logging;
        LoadWarning = loadWarning;
        ChromiumExecutablePath = chromiumExecutablePath;
    }

    public LoggingConfiguration Logging { get; }
    public string LoadWarning { get; }
    public string? ChromiumExecutablePath { get; }

    public static ApplicationConfiguration Load(string? path = null)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path ?? AppPaths.ApplicationSettingsPath),
                new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var root = RequireObject(document.RootElement);
            var defaults = new LoggingConfiguration();
            if (!TryGetProperty(root, "Application", out var application))
                return new ApplicationConfiguration(defaults);
            RequireObject(application);
            string? chromiumExecutablePath = null;
            if (TryGetProperty(application, "ChromiumExecutablePath", out var executable))
            {
                if (executable.ValueKind != JsonValueKind.String) throw new JsonException();
                chromiumExecutablePath = executable.GetString()?.Trim();
            }
            if (!TryGetProperty(application, "Logging", out var logging))
                return new ApplicationConfiguration(defaults, chromiumExecutablePath: chromiumExecutablePath);
            RequireObject(logging);

            var minimumLevel = defaults.MinimumLevel;
            if (TryGetProperty(logging, "MinimumLevel", out var level))
            {
                if (level.ValueKind != JsonValueKind.String ||
                    !Enum.GetNames<LogEventLevel>().Any(name => string.Equals(name, level.GetString(), StringComparison.OrdinalIgnoreCase)) ||
                    !Enum.TryParse(level.GetString(), ignoreCase: true, out minimumLevel))
                    throw new JsonException();
            }

            return new ApplicationConfiguration(new LoggingConfiguration(
                minimumLevel,
                (int)ReadInteger(logging, "RetainedFileCountLimit", defaults.RetainedFileCountLimit, 1, 3650),
                ReadInteger(logging, "FileSizeLimitBytes", defaults.FileSizeLimitBytes, 1024 * 1024, 1024L * 1024 * 1024),
                (int)ReadInteger(logging, "BufferSize", defaults.BufferSize, 1, 1_000_000)),
                chromiumExecutablePath: chromiumExecutablePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or JsonException or ArgumentException or NotSupportedException)
        {
            // No exception message, path, JSON body or inner exception leaves this loader.
            return new ApplicationConfiguration(new LoggingConfiguration(), ex.GetType().Name);
        }
    }

    private static JsonElement RequireObject(JsonElement value) =>
        value.ValueKind == JsonValueKind.Object ? value : throw new JsonException();

    private static bool TryGetProperty(JsonElement value, string name, out JsonElement result)
    {
        result = default;
        var found = false;
        foreach (var property in value.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
            result = property.Value;
            found = true;
        }
        return found;
    }

    private static long ReadInteger(JsonElement logging, string name, long fallback, long minimum, long maximum)
    {
        if (!TryGetProperty(logging, name, out var value)) return fallback;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var number) || number < minimum || number > maximum)
            throw new JsonException();
        return number;
    }
}

public sealed class LoggingConfiguration
{
    internal LoggingConfiguration(
        LogEventLevel minimumLevel = LogEventLevel.Information,
        int retainedFileCountLimit = 14,
        long fileSizeLimitBytes = 20 * 1024 * 1024,
        int bufferSize = 10000)
    {
        MinimumLevel = minimumLevel;
        RetainedFileCountLimit = retainedFileCountLimit;
        FileSizeLimitBytes = fileSizeLimitBytes;
        BufferSize = bufferSize;
    }

    public LogEventLevel MinimumLevel { get; }
    public int RetainedFileCountLimit { get; }
    public long FileSizeLimitBytes { get; }
    public int BufferSize { get; }
}
