using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using AutoMan.Core;
using AutoMan.Desktop.Configuration;
using Prism.Commands;
using Prism.Events;
using Prism.Mvvm;

namespace AutoMan.Desktop;

/// <summary>Editable drafts are intentionally independent from the live snapshot.</summary>
public sealed class SettingsViewModel : BindableBase, IDisposable
{
    private readonly ApplicationSettings _configuration;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _timer;
    private readonly SettingsChangedEvent _changedEvent;
    private readonly SubscriptionToken _subscription;
    private bool _disposed;
    private bool _demoMode;
    private string _consumerCount = "", _queueCapacity = "", _fetchUrl = "";
    private string _ipUrl = "", _deviceUrl = "", _pollIntervalMs = "", _requestTimeoutSeconds = "";
    private string _token = "", _validationMessage = "", _statusText = "配置已加载";
    private bool _tokenEdited;
    private long _revision;
    private DateTimeOffset? _lastChangedAt;

    public SettingsViewModel(ApplicationSettings configuration, IEventAggregator events)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(events);
        _configuration = configuration;
        _dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        _timer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(400)
        };
        _timer.Tick += OnDebounceTick;
        var initial = configuration.Current;
        _demoMode = initial.DemoMode;
        _consumerCount = initial.ConsumerCount.ToString(CultureInfo.InvariantCulture);
        _queueCapacity = initial.QueueCapacity.ToString(CultureInfo.InvariantCulture);
        _fetchUrl = initial.FetchUrl;
        _ipUrl = initial.IpUrl;
        _deviceUrl = initial.DeviceUrl;
        _pollIntervalMs = initial.PollIntervalMs.ToString(CultureInfo.InvariantCulture);
        _requestTimeoutSeconds = initial.RequestTimeoutSeconds.ToString(CultureInfo.InvariantCulture);
        _revision = configuration.Version;
        _lastChangedAt = configuration.LastChangedAt;
        _validationMessage = configuration.LoadWarning;
        if (_validationMessage.Length > 0) _statusText = "已恢复演示默认值，请检查配置";
        ApplyCommand = new DelegateCommand(() => ApplyPending());
        _configuration.PropertyChanged += OnConfigurationPropertyChanged;
        _changedEvent = events.GetEvent<SettingsChangedEvent>();
        _subscription = _changedEvent.Subscribe(OnSettingsChanged, ThreadOption.PublisherThread, keepSubscriberReferenceAlive: true);
    }

    public DelegateCommand ApplyCommand { get; }
    public bool DemoMode
    {
        get => _demoMode;
        set
        {
            if (SetProperty(ref _demoMode, value))
            {
                RaisePropertyChanged(nameof(UseHttp));
                ScheduleApply();
            }
        }
    }
    public bool UseHttp { get => !DemoMode; set => DemoMode = !value; }
    public string ExecutionHint => string.IsNullOrWhiteSpace(_configuration.Current.ExecuteUrl)
        ? "关闭后从接口领取任务，由本机 Playwright 执行。"
        : "关闭后从接口领取任务，交给已配置的远程 API 执行。";
    public string ConsumerCount { get => _consumerCount; set { if (SetProperty(ref _consumerCount, value)) ScheduleApply(); } }
    public string QueueCapacity { get => _queueCapacity; set { if (SetProperty(ref _queueCapacity, value)) ScheduleApply(); } }
    public string FetchUrl { get => _fetchUrl; set { if (SetProperty(ref _fetchUrl, value)) ScheduleApply(); } }
    public string IpUrl { get => _ipUrl; set { if (SetProperty(ref _ipUrl, value)) ScheduleApply(); } }
    public string DeviceUrl { get => _deviceUrl; set { if (SetProperty(ref _deviceUrl, value)) ScheduleApply(); } }
    public string PollIntervalMs { get => _pollIntervalMs; set { if (SetProperty(ref _pollIntervalMs, value)) ScheduleApply(); } }
    public string RequestTimeoutSeconds { get => _requestTimeoutSeconds; set { if (SetProperty(ref _requestTimeoutSeconds, value)) ScheduleApply(); } }
    public bool CanEditScheduling => _configuration.CanEditScheduling;
    public string SchedulingStatus => CanEditScheduling ? "调度已停止，可编辑运行结构" : "调度运行中锁定：演示模式 / 消费者数 / 队列容量";
    public string ValidationMessage { get => _validationMessage; private set => SetProperty(ref _validationMessage, value); }
    public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }
    public long Revision { get => _revision; private set => SetProperty(ref _revision, value); }
    public DateTimeOffset? LastChangedAt
    {
        get => _lastChangedAt;
        private set { if (SetProperty(ref _lastChangedAt, value)) RaisePropertyChanged(nameof(LastAppliedText)); }
    }
    public string LastAppliedText => LastChangedAt?.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.CurrentCulture) ?? "尚未修改";

    // Retained for programmatic session setup; the settings view has no token editor.
    public void SetToken(string token)
    {
        if (_disposed) return;
        _token = token ?? "";
        _tokenEdited = true;
        ScheduleApply();
    }

    /// <summary>Flushes pending drafts; false means the previous valid snapshot remains active.</summary>
    public bool ApplyPending()
    {
        if (_disposed) return false;
        _dispatcher.VerifyAccess();
        _timer.Stop();
        try
        {
            // Always start from the latest live values: homepage multiplier / interval and
            // untouched session credentials must survive edits to an older settings draft.
            var candidate = _configuration.Current;
            candidate.DemoMode = DemoMode;
            candidate.ConsumerCount = ParseInteger(ConsumerCount, "消费者数量", 1, 256);
            candidate.QueueCapacity = ParseInteger(QueueCapacity, "队列容量", 1, 100_000);
            candidate.PollIntervalMs = ParseInteger(PollIntervalMs, "轮询间隔（毫秒）", 1, int.MaxValue);
            candidate.RequestTimeoutSeconds = ParseInteger(RequestTimeoutSeconds, "请求超时（秒）", 1, int.MaxValue / 1000);
            candidate.FetchUrl = (FetchUrl ?? "").Trim();
            // Removed endpoint editors must not overwrite the latest optional configuration.
            candidate.IpUrl = (IpUrl ?? "").Trim();
            candidate.DeviceUrl = (DeviceUrl ?? "").Trim();
            if (_tokenEdited) candidate.BearerToken = _token;
            _configuration.Apply(candidate);
            _token = "";
            _tokenEdited = false;
            Revision = _configuration.Version;
            LastChangedAt = _configuration.LastChangedAt;
            ValidationMessage = "";
            StatusText = "全部有效配置已保存并生效";
            return true;
        }
        catch (ArgumentException ex)
        {
            ValidationMessage = DescribeValidation(ex);
            StatusText = "草稿待修正 · 继续使用上一版有效配置";
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            ValidationMessage = $"保存失败（{ex.GetType().Name}）；运行配置未改变，请检查配置目录后重试。";
            StatusText = "保存失败 · 继续使用上一版有效配置";
            return false;
        }
    }

    private static int ParseInteger(string value, string label, int min, int max)
    {
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) || result < min || result > max)
            throw new ArgumentException($"{label}应为 {min} 至 {max} 的整数。");
        return result;
    }

    private static string DescribeValidation(ArgumentException error) => error.ParamName switch
    {
        nameof(RunnerOptions.FetchUrl) => "任务获取地址须为完整的 HTTP / HTTPS URL。",
        nameof(RunnerOptions.ExecuteUrl) => "配置中的可选任务执行地址格式无效；可移除此项或使用完整的 HTTP / HTTPS URL。",
        nameof(RunnerOptions.ResultUrl) => "结果回调地址留空，或填写完整的 HTTP / HTTPS URL。",
        nameof(RunnerOptions.IpUrl) => "IP 接口地址留空，或填写完整的 HTTP / HTTPS URL。",
        nameof(RunnerOptions.ProxyMode) => "启用代理模式时，IP 接口地址必填。",
        nameof(RunnerOptions.DeviceUrl) => "设备接口地址留空，或填写完整的 HTTP / HTTPS URL。",
        nameof(RunnerOptions.BearerToken) => "Token 中含换行符，请重新输入。",
        _ => error.Message
    };

    private void ScheduleApply()
    {
        if (_disposed) return;
        _timer.Stop();
        _timer.Start();
        StatusText = "草稿已修改 · 等待自动校验并应用";
    }

    private void OnDebounceTick(object? sender, EventArgs e) => ApplyPending();

    private void OnSettingsChanged(SettingsChange change) => OnUi(() =>
    {
        // Metadata refresh only: do not overwrite partially edited drafts when the
        // homepage changes live parameters or when another configuration editor saves.
        if (change.Version < Revision) return; // Background publishers may enqueue older metadata after newer revisions.
        Revision = change.Version;
        LastChangedAt = change.ChangedAt;
        RaisePropertyChanged(nameof(ExecutionHint));
    });

    private void OnConfigurationPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ApplicationSettings.IsRunning) or nameof(ApplicationSettings.CanEditScheduling))
            OnUi(() =>
            {
                RaisePropertyChanged(nameof(CanEditScheduling));
                RaisePropertyChanged(nameof(SchedulingStatus));
            });
    }

    private void OnUi(Action action)
    {
        if (_disposed) return;
        if (_dispatcher.CheckAccess()) action();
        else if (!_dispatcher.HasShutdownStarted)
            _dispatcher.BeginInvoke(new Action(() => { if (!_disposed) action(); }));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Stop();
        _timer.Tick -= OnDebounceTick;
        _configuration.PropertyChanged -= OnConfigurationPropertyChanged;
        _changedEvent.Unsubscribe(_subscription);
        _token = "";
    }
}
