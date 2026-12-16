using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using AutoMan.Desktop.Configuration;
using AutoMan.Desktop.Services;
using Serilog;

namespace AutoMan.Desktop.Browser;

/// <summary>Browser defaults and user overrides are independent of the task API configuration.</summary>
public sealed class BrowserSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        WriteIndented = true
    };

    private readonly object _gate = new();
    private readonly ILogger _logger;
    private BrowserOptions _current;

    public BrowserSettingsStore(ApplicationConfiguration config, ILogger logger)
    {
        _logger = logger;
        SettingsPath = Path.Combine(AppPaths.DataDirectory, "browser-settings.json");
        Defaults = new BrowserOptions { ExecutablePath = NormalizePath(config.ChromiumExecutablePath) };
        _current = Defaults;
        try
        {
            if (File.Exists(SettingsPath))
                _current = ReadProfile(SettingsPath, Defaults);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            LoadWarning = "浏览器配置读取失败，已使用应用默认设置。原文件保留至下次保存。";
            logger.Warning("Browser overrides could not be read. ExceptionType={ExceptionType}", ex.GetType().Name);
        }
    }

    public string SettingsPath { get; }
    public string LoadWarning { get; } = "";
    public BrowserOptions Defaults { get; }
    public BrowserOptions Current => Volatile.Read(ref _current);
    public event Action<BrowserOptions>? Changed;

    public static string? Validate(BrowserOptions value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.LaunchConcurrency is < 1 or > 256) return "同时启动数应为 1–256。";
        if (value.LaunchTimeoutSeconds is < 1 or > 86400) return "启动超时应为 1–86400 秒。";
        if (value.NavigationTimeoutSeconds is < 1 or > 86400) return "导航超时应为 1–86400 秒。";
        if (value.ActionTimeoutSeconds is < 1 or > 86400) return "单步超时应为 1–86400 秒。";
        if (value.ExecutionTimeoutSeconds is < 1 or > 86400) return "单次执行时限应为 1–86400 秒。";
        if (value.AfterLoadDelayMs is < 0 or > 3600000) return "加载后等待应为 0–3600000 毫秒。";
        if (value.Width is < 1 or > 16384 || value.Height is < 1 or > 16384) return "视口宽度和高度应为 1–16384 像素。";
        if (!float.IsFinite(value.DeviceScaleFactor) || value.DeviceScaleFactor is <= 0 or > 10)
            return "设备像素比应大于 0 且不超过 10。";
        if (value.MinAvailableMemoryMb < 0) return "最低可用内存不能为负数。";
        if (value.RetentionDays is < 1 or > 3650) return "诊断文件保留时间应为 1–3650 天。";
        if (NormalizePath(value.ExecutablePath) is { } path &&
            (!Path.IsPathFullyQualified(path) || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)))
            return "请填写浏览器 .exe 的绝对路径，或留空使用 Playwright 默认内核。";
        return null;
    }

    // An omitted executable delegates browser selection to Playwright, including headless builds.
    public static string? CheckExecutable(BrowserOptions value)
    {
        if (NormalizePath(value.ExecutablePath) is not { } path) return null;
        if (!Path.IsPathFullyQualified(path) || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return "请填写浏览器 .exe 的绝对路径，或留空使用 Playwright 默认内核。";
        return File.Exists(path) ? null : "未找到浏览器程序，请选择本机内核或修改路径。";
    }

    public void Save(BrowserOptions value)
    {
        ArgumentNullException.ThrowIfNull(value);
        value = value with { ExecutablePath = NormalizePath(value.ExecutablePath) };
        if ((Validate(value) ?? CheckExecutable(value)) is { } error) throw new ArgumentException(error);
        lock (_gate)
        {
            // Persist only deviations. A missing path inherits the deployed path, explicit null requests Playwright.
            var baseline = JsonSerializer.SerializeToElement(Defaults, JsonOptions);
            var overrides = JsonSerializer.SerializeToElement(value, JsonOptions).EnumerateObject()
                .Where(p => !JsonElement.DeepEquals(p.Value, baseline.GetProperty(p.Name)))
                .ToDictionary(p => p.Name, p => p.Value);
            WriteAtomically(SettingsPath, JsonSerializer.Serialize(overrides, JsonOptions));
            Volatile.Write(ref _current, value);
        }
        try { Changed?.Invoke(value); }
        catch (Exception ex)
        {
            _logger.Warning("Browser settings notification failed. ExceptionType={ExceptionType}", ex.GetType().Name);
        }
    }

    public static BrowserOptions ReadProfile(string path, BrowserOptions? defaults = null)
    {
        using var source = File.OpenRead(path);
        if (source.Length > 1024 * 1024) throw new JsonException("Browser profile too large.");
        var layer = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(source, JsonOptions)
            ?? throw new JsonException("Expected a browser settings object.");
        var fields = JsonSerializer.SerializeToElement(defaults ?? new BrowserOptions(), JsonOptions)
            .EnumerateObject().ToDictionary(p => p.Name, p => p.Value, StringComparer.OrdinalIgnoreCase);
        foreach (var field in layer)
        {
            if (!fields.ContainsKey(field.Key)) throw new JsonException("Unexpected browser profile field.");
            fields[field.Key] = field.Value;
        }
        var value = JsonSerializer.SerializeToElement(fields, JsonOptions).Deserialize<BrowserOptions>(JsonOptions)
            ?? throw new JsonException("Expected browser settings.");
        if (Validate(value) is { } error) throw new ArgumentException(error);
        return value with { ExecutablePath = NormalizePath(value.ExecutablePath) };
    }

    public void ExportProfile(string path, BrowserOptions value)
    {
        if (Validate(value) is { } error) throw new ArgumentException(error);
        var name = Path.GetFileName(path);
        if (new[] { "appsettings.json", "appsettings.user.json", "settings.json", "browser-settings.json" }
            .Contains(name, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException("请选择独立文件名，避免覆盖运行配置。");
        WriteAtomically(Path.GetFullPath(path), JsonSerializer.Serialize(value, JsonOptions));
    }

    private static string? NormalizePath(string? path) => string.IsNullOrWhiteSpace(path) ? null : path.Trim();

    private static void WriteAtomically(string path, string content)
    {
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(directory, $"browser-settings.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temporaryPath, content);
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporaryPath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
