using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows.Threading;
using AutoMan.Core;
using AutoMan.Desktop.Configuration;
using AutoMan.Desktop.Services;
using Prism.Commands;
using Prism.Events;
using Prism.Mvvm;
using Serilog;

namespace AutoMan.Desktop;

public readonly record struct ThroughputSample(double ElapsedSeconds, double TasksPerSecond);

/// <summary>Workspace presentation. Configuration changes never replace the active scheduler.</summary>
public sealed class MainViewModel : BindableBase, IDisposable
{
    private readonly ITaskExecutionService _executionService;
    private readonly ApplicationSettings _configuration;
    private readonly IEventAggregator _events;
    private readonly SubscriptionToken _settingsSubscription;
    private readonly ILogger _logger;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _refreshTimer;
    private readonly DispatcherTimer _liveTimer;
    private readonly ConcurrentQueue<LogEntry> _pendingLogs = new();
    private readonly Stopwatch _elapsed = new();
    private double _lastSampleSeconds;
    private long _lastSampleCompleted;
    private RunnerSnapshot? _latestSnapshot;
    private RunnerSnapshot? _snapshot;
    private int _pendingCount, _droppedLogs;
    private bool _isRunning, _isStopping, _disposed, _isSettingsPage, _syncingLive, _liveDirty;
    private bool _proxyMode, _hiddenMode;
    private string _status = "就绪", _validationMessage = "";
    private string _taskName = "";
    private string _multiplier = "1", _executionIntervalMs = "0", _fetchIntervalMs = "0", _uvIntervalMs = "0", _configurationNotice = "配置已就绪";

    public MainViewModel(ITaskExecutionService executionService, ApplicationSettings configuration,
        SettingsViewModel settings, IEventAggregator events, ILogger logger, Dispatcher dispatcher)
    {
        _executionService = executionService;
        _configuration = configuration;
        Settings = settings;
        _events = events;
        _logger = logger.ForContext<MainViewModel>();
        _dispatcher = dispatcher;
        StartCommand = new DelegateCommand(OnStart, () => CanEdit);
        StopCommand = new DelegateCommand(RequestStop, () => CanStop);
        ClearLogsCommand = new DelegateCommand(ClearLogs);
        OpenLogsCommand = new DelegateCommand(OpenLogs);
        ShowHomeCommand = new DelegateCommand(() => IsSettingsPage = false);
        ShowSettingsCommand = new DelegateCommand(() => IsSettingsPage = true);
        ApplyLiveCommand = new DelegateCommand(() => ApplyLiveConfiguration());
        _executionService.SnapshotChanged += OnSnapshot;
        _executionService.LogReceived += OnEngineLog;
        _refreshTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromMilliseconds(200) };
        _refreshTimer.Tick += OnRefresh;
        _liveTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromMilliseconds(400) };
        _liveTimer.Tick += OnLiveTimer;
        SyncLiveValues();
        _settingsSubscription = events.GetEvent<SettingsChangedEvent>().Subscribe(OnSettingsChanged);
        QueueLog("INFO", $"已加载配置 {ConfigurationVersion} · {ModeSummary}");
        _refreshTimer.Start();
    }

    public SettingsViewModel Settings { get; }
    public DelegateCommand StartCommand { get; }
    public DelegateCommand StopCommand { get; }
    public DelegateCommand ClearLogsCommand { get; }
    public DelegateCommand OpenLogsCommand { get; }
    public DelegateCommand ShowHomeCommand { get; }
    public DelegateCommand ShowSettingsCommand { get; }
    public DelegateCommand ApplyLiveCommand { get; }
    public ObservableCollection<LogEntry> Logs { get; } = [];
    public bool IsSettingsPage
    {
        get => _isSettingsPage;
        set
        {
            if (!SetProperty(ref _isSettingsPage, value)) return;
            if (!value) Settings.ApplyPending();
            RaisePropertyChanged(nameof(PageTitle));
            RaisePropertyChanged(nameof(IsHomePage));
        }
    }
    public bool IsHomePage => !IsSettingsPage;
    public string PageTitle => IsSettingsPage ? "设置与接口" : "并发任务工作台";
    public string TaskFilterHeading =>
        string.IsNullOrWhiteSpace(_configuration.Current.TaskName) ? "全部任务" : _configuration.Current.TaskName;
    public string TaskName { get => _taskName; set { if (SetProperty(ref _taskName, value)) ScheduleLiveApply(); } }
    public string Multiplier { get => _multiplier; set { if (SetProperty(ref _multiplier, value)) ScheduleLiveApply(); } }
    public string ExecutionIntervalMs { get => _executionIntervalMs; set { if (SetProperty(ref _executionIntervalMs, value)) ScheduleLiveApply(); } }
    public string FetchIntervalMs { get => _fetchIntervalMs; set { if (SetProperty(ref _fetchIntervalMs, value)) ScheduleLiveApply(); } }
    public string UvIntervalMs { get => _uvIntervalMs; set { if (SetProperty(ref _uvIntervalMs, value)) ScheduleLiveApply(); } }
    public bool ProxyMode { get => _proxyMode; set { if (SetProperty(ref _proxyMode, value)) ScheduleLiveApply(); } }
    public bool HiddenMode { get => _hiddenMode; set { if (SetProperty(ref _hiddenMode, value)) ScheduleLiveApply(); } }
    public string ConfigurationNotice { get => _configurationNotice; private set => SetProperty(ref _configurationNotice, value); }
    public string ConfigurationVersion => $"v{_configuration.Version}";
    public string ModeSummary => _configuration.Current.DemoMode ? "演示模式" : "HTTP 任务模式";
    public int QueueCapacity => _configuration.Current.QueueCapacity;
    public int ConsumerCount => _configuration.Current.ConsumerCount;
    public string SchedulingSummary => $"{_configuration.Current.ConsumerCount} 个消费者 · 队列 {_configuration.Current.QueueCapacity}";
    public string EffectiveCadence => $"{_configuration.Current.ExecutionIntervalMs / _configuration.Current.Multiplier:0.##} ms";
    public string EffectiveUvCadence => $"{_configuration.Current.UvIntervalMs / _configuration.Current.Multiplier:0.##} ms";
    public string FetchCadence => $"{_configuration.Current.FetchIntervalMs} ms";
    public string ResourceSummary
    {
        get
        {
            var options = _configuration.Current;
            return $"IP：{(string.IsNullOrWhiteSpace(options.IpUrl) ? "未启用" : "已配置")}    设备：{(string.IsNullOrWhiteSpace(options.DeviceUrl) ? "未启用" : "已配置")}";
        }
    }
    public bool CanEdit => !_isRunning && !_disposed;
    public bool CanStop => _isRunning && !_isStopping && !_disposed;
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public string ValidationMessage { get => _validationMessage; private set => SetProperty(ref _validationMessage, value); }
    public long Fetched => _snapshot?.Fetched ?? 0;
    public long Succeeded => _snapshot?.Succeeded ?? 0;
    public long Failed => _snapshot?.Failed ?? 0;
    public long UvSucceeded => _snapshot?.UvSucceeded ?? 0;
    public long UvFailed => _snapshot?.UvFailed ?? 0;
    public int UvActive => _snapshot?.UvActive ?? 0;
    public int Queued => _snapshot?.Queued ?? 0;
    public int Active => _snapshot?.Active ?? 0;
    public string Elapsed => _elapsed.Elapsed.TotalHours >= 1 ? _elapsed.Elapsed.ToString(@"hh\:mm\:ss") : _elapsed.Elapsed.ToString(@"mm\:ss");
    public double Throughput => _elapsed.Elapsed.TotalSeconds < 0.1 ? 0 : (Succeeded + Failed) / _elapsed.Elapsed.TotalSeconds;
    public IReadOnlyList<ThroughputSample> ThroughputSeries { get; private set; } = [];
    public string SuccessRate => Succeeded + Failed == 0 ? "—" : $"{100d * Succeeded / (Succeeded + Failed):F1}%";

    private void ScheduleLiveApply()
    {
        if (_syncingLive || _disposed) return;
        _liveDirty = true;
        ConfigurationNotice = "等待校验并应用…";
        _liveTimer.Stop(); _liveTimer.Start();
    }
    private void OnLiveTimer(object? sender, EventArgs e) => ApplyLiveConfiguration();
    private bool ApplyLiveConfiguration()
    {
        _liveTimer.Stop();
        try
        {
            var options = _configuration.Current;
            if (!double.TryParse(Multiplier, NumberStyles.Float, CultureInfo.CurrentCulture, out var multiplier) &&
                !double.TryParse(Multiplier, NumberStyles.Float, CultureInfo.InvariantCulture, out multiplier))
                throw new ArgumentException("倍率请输入 0.1–100 的数值。");
            if (!int.TryParse(ExecutionIntervalMs, out var interval)) throw new ArgumentException("执行间隔请输入毫秒整数。");
            if (!double.IsFinite(multiplier) || multiplier < 0.1 || multiplier > 100) throw new ArgumentException("倍率应为 0.1–100。");
            if (interval < 0 || interval > 3_600_000) throw new ArgumentException("执行间隔应为 0–3600000 毫秒。");
            if (!int.TryParse(FetchIntervalMs, out var fetchInterval) || fetchInterval is < 0 or > 3_600_000)
                throw new ArgumentException("获取任务间隔应为 0–3600000 毫秒整数。");
            if (!int.TryParse(UvIntervalMs, out var uvInterval) || uvInterval is < 0 or > 3_600_000)
                throw new ArgumentException("UV 执行间隔应为 0–3600000 毫秒整数。");
            var taskName = TaskName ?? "";
            if (taskName.Length > 256 || taskName.Any(char.IsControl))
                throw new ArgumentException("任务名称最多 256 个字符，请使用单行文本。");
            options.TaskName = taskName;
            options.Multiplier = multiplier;
            options.ExecutionIntervalMs = interval;
            options.FetchIntervalMs = fetchInterval;
            options.UvIntervalMs = uvInterval;
            options.ProxyMode = ProxyMode;
            options.HiddenMode = HiddenMode;
            _configuration.Apply(options);
            _liveDirty = false;
            ValidationMessage = "";
            ConfigurationNotice = $"{ConfigurationVersion} 已应用 · {DateTime.Now:HH:mm:ss}";
            RaisePropertyChanged(nameof(EffectiveCadence));
            RaisePropertyChanged(nameof(EffectiveUvCadence));
            RaisePropertyChanged(nameof(FetchCadence));
            return true;
        }
        catch (ArgumentException ex)
        {
            ValidationMessage = ex.ParamName == nameof(RunnerOptions.ProxyMode)
                ? "代理模式需要先在设置页填写 IP 接口地址。"
                : ex.Message;
            ConfigurationNotice = "输入尚未生效，继续使用上一版配置";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ValidationMessage = "配置保存失败，请检查目录权限。";
            ConfigurationNotice = "保存失败，继续使用上一版配置";
            _logger.Warning("Live configuration save failed: {ExceptionType}", ex.GetType().Name);
        }
        return false;
    }
    private void SyncLiveValues()
    {
        _syncingLive = true;
        var options = _configuration.Current;
        TaskName = options.TaskName ?? "";
        Multiplier = options.Multiplier.ToString(CultureInfo.CurrentCulture);
        ExecutionIntervalMs = options.ExecutionIntervalMs.ToString(CultureInfo.CurrentCulture);
        FetchIntervalMs = options.FetchIntervalMs.ToString(CultureInfo.CurrentCulture);
        UvIntervalMs = options.UvIntervalMs.ToString(CultureInfo.CurrentCulture);
        ProxyMode = options.ProxyMode;
        HiddenMode = options.HiddenMode;
        _syncingLive = false;
    }
    private void OnSettingsChanged(SettingsChange change)
    {
        if (_disposed) return;
        if (!_dispatcher.CheckAccess()) { _ = _dispatcher.BeginInvoke(() => OnSettingsChanged(change)); return; }
        if (!_liveDirty) SyncLiveValues();
        foreach (var property in new[] { nameof(ConfigurationVersion), nameof(TaskFilterHeading), nameof(ModeSummary), nameof(SchedulingSummary), nameof(QueueCapacity), nameof(ConsumerCount), nameof(EffectiveCadence), nameof(EffectiveUvCadence), nameof(FetchCadence), nameof(ResourceSummary) }) RaisePropertyChanged(property);
        ConfigurationNotice = $"{ConfigurationVersion} 已同步 · {DateTime.Now:HH:mm:ss}";
        QueueLog("INFO", $"配置已更新 · {ConfigurationVersion} · {(_isRunning ? "当前队列与消费者保持运行" : "下次开始直接使用")}");
    }
    private async void OnStart() => await StartAsync();
    public async Task StartAsync()
    {
        if (!CanEdit) return;
        if (!Settings.ApplyPending()) { IsSettingsPage = true; return; }
        if (!ApplyLiveConfiguration()) return;
        var options = _configuration.Current;
        SetRunning(true);
        Status = "运行中";
        ApplySnapshot(null);
        Interlocked.Exchange(ref _latestSnapshot, null);
        _lastSampleSeconds = 0;
        _lastSampleCompleted = 0;
        ThroughputSeries = [];
        RaisePropertyChanged(nameof(ThroughputSeries));
        _elapsed.Restart();
        try
        {
            QueueLog("INFO", $"开始运行 · {options.ConsumerCount} 个消费者 · {(options.DemoMode ? "演示模式" : "HTTP 模式")}");
            await _executionService.RunAsync(options);
            Status = _isStopping ? "已停止" : "已完成";
        }
        catch (OperationCanceledException) { Status = "已停止"; }
        catch (Exception ex)
        {
            ValidationMessage = "运行发生异常，请检查接口与日志后重试。";
            QueueLog("ERROR", $"运行异常：{ex.GetType().Name}");
            Status = "运行异常";
        }
        finally { _elapsed.Stop(); FlushUpdates(); SetRunning(false); }
    }
    private void RequestStop()
    {
        if (!CanStop) return;
        _isStopping = true; Status = "正在停止";
        StopCommand.RaiseCanExecuteChanged(); RaisePropertyChanged(nameof(CanStop));
        _executionService.RequestStop();
    }
    public async Task CloseAsync()
    {
        if (_disposed) return;
        _liveTimer.Stop();
        Settings.ApplyPending();
        if (_liveDirty) ApplyLiveConfiguration();
        RequestStop();
        try { await _executionService.StopAsync(); }
        catch (Exception ex) { _logger.Warning("Shutdown observed {ExceptionType}", ex.GetType().Name); }
        Dispose();
    }
    private void SetRunning(bool running)
    {
        _isRunning = running; _isStopping = false;
        _configuration.IsRunning = running;
        RaisePropertyChanged(nameof(CanEdit)); RaisePropertyChanged(nameof(CanStop));
        StartCommand.RaiseCanExecuteChanged(); StopCommand.RaiseCanExecuteChanged();
    }
    private void OnSnapshot(RunnerSnapshot snapshot) => Interlocked.Exchange(ref _latestSnapshot, snapshot);
    private void OnEngineLog(string message) => QueueLog(message.Contains("failed", StringComparison.OrdinalIgnoreCase) ? "WARN" : "INFO", message);
    private void OnRefresh(object? sender, EventArgs e) => FlushUpdates();
    private void ApplySnapshot(RunnerSnapshot? snapshot)
    {
        _snapshot = snapshot;
        foreach (var property in new[] { nameof(Fetched), nameof(Succeeded), nameof(Failed), nameof(Queued), nameof(Active), nameof(UvSucceeded), nameof(UvFailed), nameof(UvActive) }) RaisePropertyChanged(property);
    }
    private void QueueLog(string level, string message)
    {
        if (Interlocked.Increment(ref _pendingCount) > 2000)
        { Interlocked.Decrement(ref _pendingCount); Interlocked.Increment(ref _droppedLogs); return; }
        _pendingLogs.Enqueue(new LogEntry(DateTime.Now.ToString("HH:mm:ss.fff"), level, message));
    }
    private void FlushUpdates()
    {
        var snapshot = Interlocked.Exchange(ref _latestSnapshot, null);
        if (snapshot is not null) ApplySnapshot(snapshot);
        if (_isRunning) SampleThroughput();
        for (var i = 0; i < 250 && _pendingLogs.TryDequeue(out var entry); i++) { Interlocked.Decrement(ref _pendingCount); Logs.Add(entry); }
        var dropped = Interlocked.Exchange(ref _droppedLogs, 0);
        if (dropped > 0) Logs.Add(new LogEntry(DateTime.Now.ToString("HH:mm:ss.fff"), "WARN", $"界面已省略 {dropped} 条高频日志。"));
        while (Logs.Count > 1000) Logs.RemoveAt(0);
        RaisePropertyChanged(nameof(Elapsed)); RaisePropertyChanged(nameof(Throughput)); RaisePropertyChanged(nameof(SuccessRate));
    }
    private void SampleThroughput()
    {
        double seconds = _elapsed.Elapsed.TotalSeconds;
        double interval = seconds - _lastSampleSeconds;
        if (interval <= 0 || (_elapsed.IsRunning && interval < 1)) return;

        long completed = Math.Max(_lastSampleCompleted, Succeeded + Failed);
        var sample = new ThroughputSample(seconds, (completed - _lastSampleCompleted) / interval);
        ThroughputSeries = ThroughputSeries.SkipWhile(point => point.ElapsedSeconds < seconds - 60)
            .Append(sample).ToArray();
        _lastSampleSeconds = seconds;
        _lastSampleCompleted = completed;
        RaisePropertyChanged(nameof(ThroughputSeries));
    }
    private void ClearLogs()
    {
        while (_pendingLogs.TryDequeue(out _)) Interlocked.Decrement(ref _pendingCount);
        Interlocked.Exchange(ref _droppedLogs, 0); Logs.Clear();
        _logger.Information("Display logs cleared; file logs retained");
    }
    private void OpenLogs()
    {
        try { Directory.CreateDirectory(AppPaths.LogDirectory); Process.Start(new ProcessStartInfo("explorer.exe", AppPaths.LogDirectory) { UseShellExecute = true }); }
        catch (Exception ex) { ValidationMessage = "日志目录打开失败，请手动查看本地应用数据目录。"; _logger.Warning("Open logs failed: {ExceptionType}", ex.GetType().Name); }
    }
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _liveTimer.Stop(); _liveTimer.Tick -= OnLiveTimer;
        _refreshTimer.Stop(); _refreshTimer.Tick -= OnRefresh;
        _executionService.SnapshotChanged -= OnSnapshot; _executionService.LogReceived -= OnEngineLog;
        _events.GetEvent<SettingsChangedEvent>().Unsubscribe(_settingsSubscription);
        Settings.Dispose(); SetRunning(false);
    }
}
