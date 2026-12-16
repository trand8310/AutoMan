using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AutoMan.Desktop.Services;
using Prism.Commands;
using Prism.Mvvm;

namespace AutoMan.Desktop.Browser;

public sealed record BrowserInstallation(string Label, string Path);

/// <summary>Editing or importing a draft never changes a running task's browser configuration.</summary>
public sealed class BrowserSettingsViewModel : BindableBase
{
    private readonly BrowserSettingsStore _store;
    private bool _updating;
    private string _statusText = "", _validationMessage = "";
    private IReadOnlyList<BrowserInstallation> _installations = [];
    private string _executablePath = "";
    private string _launchConcurrency = "";
    private string _launchTimeoutSeconds = "";
    private string _navigationTimeoutSeconds = "";
    private string _actionTimeoutSeconds = "";
    private string _executionTimeoutSeconds = "";
    private string _afterLoadDelayMs = "";
    private string _width = "";
    private string _height = "";
    private string _deviceScaleFactor = "";
    private bool _mobile;
    private bool _useDevice;
    private bool _tileWindows;
    private bool _captureOnFailure;
    private bool _recordTrace;
    private string _minAvailableMemoryMb = "";
    private string _retentionDays = "";

    public BrowserSettingsViewModel(BrowserSettingsStore store)
    {
        _store = store;
        SaveCommand = new DelegateCommand(Save);
        ScanCommand = new DelegateCommand(Scan);
        RestoreCommand = new DelegateCommand(() => Load(Current, "已恢复上次保存的配置"));
        ResetCommand = new DelegateCommand(() => Load(store.Defaults, "已载入应用默认值，保存后生效"));
        MobilePresetCommand = new DelegateCommand(() => SetViewport(true, 412, 915, 2.625f));
        DesktopPresetCommand = new DelegateCommand(() => SetViewport(false, 1366, 768, 1));
        Load(Current, "浏览器设置已加载");
        ValidationMessage = store.LoadWarning.Length > 0 ? store.LoadWarning :
            BrowserSettingsStore.CheckExecutable(Current) ?? "";
        Scan();
    }

    public DelegateCommand SaveCommand { get; }
    public DelegateCommand ScanCommand { get; }
    public DelegateCommand RestoreCommand { get; }
    public DelegateCommand ResetCommand { get; }
    public DelegateCommand MobilePresetCommand { get; }
    public DelegateCommand DesktopPresetCommand { get; }
    public BrowserOptions Current => _store.Current;
    public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }
    public string ValidationMessage { get => _validationMessage; private set => SetProperty(ref _validationMessage, value); }
    public IReadOnlyList<BrowserInstallation> Installations => _installations;

    public BrowserInstallation? SelectedInstallation
    {
        get => _installations.FirstOrDefault(i => string.Equals(i.Path, ExecutablePath.Trim(), StringComparison.OrdinalIgnoreCase));
        set
        {
            if (!_updating && value is not null) ExecutablePath = value.Path;
        }
    }

    public string ExecutablePath
    {
        get => _executablePath;
        set
        {
            if (Edit(ref _executablePath, value ?? ""))
                RaisePropertyChanged(nameof(SelectedInstallation));
        }
    }
    public string LaunchConcurrency { get => _launchConcurrency; set => Edit(ref _launchConcurrency, value); }
    public string LaunchTimeoutSeconds { get => _launchTimeoutSeconds; set => Edit(ref _launchTimeoutSeconds, value); }
    public string NavigationTimeoutSeconds { get => _navigationTimeoutSeconds; set => Edit(ref _navigationTimeoutSeconds, value); }
    public string ActionTimeoutSeconds { get => _actionTimeoutSeconds; set => Edit(ref _actionTimeoutSeconds, value); }
    public string ExecutionTimeoutSeconds { get => _executionTimeoutSeconds; set => Edit(ref _executionTimeoutSeconds, value); }
    public string AfterLoadDelayMs { get => _afterLoadDelayMs; set => Edit(ref _afterLoadDelayMs, value); }
    public string Width { get => _width; set => Edit(ref _width, value); }
    public string Height { get => _height; set => Edit(ref _height, value); }
    public string DeviceScaleFactor { get => _deviceScaleFactor; set => Edit(ref _deviceScaleFactor, value); }
    public bool Mobile { get => _mobile; set => Edit(ref _mobile, value); }
    public bool UseDevice { get => _useDevice; set => Edit(ref _useDevice, value); }
    public bool TileWindows { get => _tileWindows; set => Edit(ref _tileWindows, value); }
    public bool CaptureOnFailure { get => _captureOnFailure; set => Edit(ref _captureOnFailure, value); }
    public bool RecordTrace { get => _recordTrace; set => Edit(ref _recordTrace, value); }
    public string MinAvailableMemoryMb { get => _minAvailableMemoryMb; set => Edit(ref _minAvailableMemoryMb, value); }
    public string RetentionDays { get => _retentionDays; set => Edit(ref _retentionDays, value); }

    private bool Edit<T>(ref T field, T value, [CallerMemberName] string? property = null)
    {
        if (!SetProperty(ref field, value, property)) return false;
        if (!_updating)
        {
            StatusText = "配置已修改，保存后生效";
            ValidationMessage = "";
        }
        return true;
    }

    private void Load(BrowserOptions options, string status)
    {
        _updating = true;
        try
        {
            ExecutablePath = options.ExecutablePath ?? "";
            LaunchConcurrency = options.LaunchConcurrency.ToString(CultureInfo.InvariantCulture);
            LaunchTimeoutSeconds = options.LaunchTimeoutSeconds.ToString(CultureInfo.InvariantCulture);
            NavigationTimeoutSeconds = options.NavigationTimeoutSeconds.ToString(CultureInfo.InvariantCulture);
            ActionTimeoutSeconds = options.ActionTimeoutSeconds.ToString(CultureInfo.InvariantCulture);
            ExecutionTimeoutSeconds = options.ExecutionTimeoutSeconds.ToString(CultureInfo.InvariantCulture);
            AfterLoadDelayMs = options.AfterLoadDelayMs.ToString(CultureInfo.InvariantCulture);
            Width = options.Width.ToString(CultureInfo.InvariantCulture);
            Height = options.Height.ToString(CultureInfo.InvariantCulture);
            DeviceScaleFactor = options.DeviceScaleFactor.ToString(CultureInfo.InvariantCulture);
            Mobile = options.Mobile;
            UseDevice = options.UseDevice;
            TileWindows = options.TileWindows;
            CaptureOnFailure = options.CaptureOnFailure;
            RecordTrace = options.RecordTrace;
            MinAvailableMemoryMb = options.MinAvailableMemoryMb.ToString(CultureInfo.InvariantCulture);
            RetentionDays = options.RetentionDays.ToString(CultureInfo.InvariantCulture);
            ValidationMessage = "";
            StatusText = status;
        }
        finally { _updating = false; }
    }

    private void SetViewport(bool mobile, int width, int height, float scale)
    {
        Mobile = mobile;
        UseDevice = false;
        Width = width.ToString(CultureInfo.InvariantCulture);
        Height = height.ToString(CultureInfo.InvariantCulture);
        DeviceScaleFactor = scale.ToString(CultureInfo.InvariantCulture);
        StatusText = "已载入固定视口预设，保存后生效";
    }

    private BrowserOptions ReadDraft()
    {
        static int Number(string text, string field) =>
            int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? parsed : throw new ArgumentException($"{field}应为整数。");
        if (!float.TryParse(DeviceScaleFactor, NumberStyles.Float, CultureInfo.InvariantCulture, out var scale) &&
            !float.TryParse(DeviceScaleFactor, NumberStyles.Float, CultureInfo.CurrentCulture, out scale))
            throw new ArgumentException("请输入有效的设备像素比。");
        return new BrowserOptions
        {
            ExecutablePath = string.IsNullOrWhiteSpace(ExecutablePath) ? null : ExecutablePath.Trim(),
            LaunchConcurrency = Number(LaunchConcurrency, "同时启动数"),
            LaunchTimeoutSeconds = Number(LaunchTimeoutSeconds, "启动超时"),
            NavigationTimeoutSeconds = Number(NavigationTimeoutSeconds, "导航超时"),
            ActionTimeoutSeconds = Number(ActionTimeoutSeconds, "单步超时"),
            ExecutionTimeoutSeconds = Number(ExecutionTimeoutSeconds, "单次执行时限"),
            AfterLoadDelayMs = Number(AfterLoadDelayMs, "加载后等待"),
            Width = Number(Width, "视口宽度"),
            Height = Number(Height, "视口高度"),
            DeviceScaleFactor = scale,
            Mobile = Mobile,
            UseDevice = UseDevice,
            TileWindows = TileWindows,
            CaptureOnFailure = CaptureOnFailure,
            RecordTrace = RecordTrace,
            MinAvailableMemoryMb = Number(MinAvailableMemoryMb, "最低可用内存"),
            RetentionDays = Number(RetentionDays, "保留时间"),
        };
    }

    private void Save() => TryOperation("保存", () =>
    {
        _store.Save(ReadDraft());
        Load(Current, $"已保存 · {DateTime.Now:HH:mm:ss}");
        RaisePropertyChanged(nameof(Current));
    });

    public void ImportProfile(string path) => TryOperation("导入", () =>
    {
        var options = BrowserSettingsStore.ReadProfile(path);
        Load(options, "已导入草稿，请核对路径后保存");
        Scan();
        ValidationMessage = BrowserSettingsStore.CheckExecutable(options) ?? "";
    });

    public void ExportProfile(string path) => TryOperation("导出", () =>
    {
        _store.ExportProfile(path, ReadDraft());
        StatusText = "已导出当前表单，运行配置未改变";
    });

    private void TryOperation(string operation, Action action)
    {
        try
        {
            ValidationMessage = "";
            action();
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or JsonException)
        {
            StatusText = $"{operation}失败，已保存的配置未改变";
            ValidationMessage = ex switch
            {
                ArgumentException => ex.Message,
                JsonException => "请选择浏览器设置 JSON 文件，检查字段名称、数值和格式。",
                _ => "无法读写文件，请检查路径和文件权限。"
            };
        }
    }

    // Deliberately limit discovery to known install locations and sibling version directories.
    private void Scan()
    {
        var matches = new List<BrowserInstallation> { new("Playwright 默认内核", "") };
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || !visited.Add(path) || !File.Exists(path))
                return;
            try
            {
                var info = FileVersionInfo.GetVersionInfo(path);
                var name = string.IsNullOrWhiteSpace(info.ProductName) ? Path.GetFileName(path) : info.ProductName;
                matches.Add(new($"{name}  {info.ProductVersion}".TrimEnd(), path));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
            {
                matches.Add(new(Path.GetFileName(path), path));
            }
        }

        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Path.Combine(AppContext.BaseDirectory, "File", "chrome-win"),
            Path.Combine(AppPaths.DataDirectory, "File", "chrome-win")
        };
        foreach (var path in new[] { ExecutablePath.Trim(), _store.Defaults.ExecutablePath })
        {
            Add(path);
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) continue;
            var parent = Path.GetDirectoryName(Path.GetDirectoryName(path));
            if (string.Equals(Path.GetFileName(parent), "chrome-win", StringComparison.OrdinalIgnoreCase))
                roots.Add(parent!);
        }
        foreach (var root in roots)
        {
            Add(Path.Combine(root, "chrome.exe"));
            if (!Directory.Exists(root)) continue;
            try
            {
                foreach (var version in Directory.EnumerateDirectories(root).OrderDescending(StringComparer.OrdinalIgnoreCase))
                    Add(Path.Combine(version, "chrome.exe"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ValidationMessage = "部分内核目录无法读取，仍可手动选择浏览器程序。";
            }
        }
        var cache = Environment.GetEnvironmentVariable("PLAYWRIGHT_BROWSERS_PATH");
        if (string.IsNullOrWhiteSpace(cache))
            cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ms-playwright");
        if (Path.IsPathFullyQualified(cache) && Directory.Exists(cache))
        {
            try
            {
                foreach (var version in Directory.EnumerateDirectories(cache, "chromium-*").OrderDescending(StringComparer.OrdinalIgnoreCase))
                {
                    Add(Path.Combine(version, "chrome-win64", "chrome.exe"));
                    Add(Path.Combine(version, "chrome-win", "chrome.exe"));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ValidationMessage = "无法读取 Playwright 内核目录，仍可手动选择浏览器程序。";
            }
        }
        foreach (var location in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86,
                                         Environment.SpecialFolder.LocalApplicationData })
        {
            var basePath = Environment.GetFolderPath(location);
            Add(Path.Combine(basePath, "Google", "Chrome", "Application", "chrome.exe"));
            Add(Path.Combine(basePath, "Microsoft", "Edge", "Application", "msedge.exe"));
        }
        _updating = true;
        try
        {
            _installations = matches;
            RaisePropertyChanged(nameof(Installations));
            RaisePropertyChanged(nameof(SelectedInstallation));
        }
        finally { _updating = false; }
    }
}
