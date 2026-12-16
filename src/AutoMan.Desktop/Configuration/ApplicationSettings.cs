using AutoMan.Core;
using AutoMan.Desktop.Services;
using Prism.Events;
using Prism.Mvvm;
using Serilog;

namespace AutoMan.Desktop.Configuration;

/// <summary>
/// Desktop configuration boundary. Save must succeed before a validated snapshot is
/// published to the engine. A failed save leaves the previous runtime revision intact.
/// Register this and RuntimeOptionsStore as shared singletons.
/// </summary>
public sealed class ApplicationSettings : BindableBase
{
    private readonly ISettingsService _settings;
    private readonly RuntimeOptionsStore _store;
    private readonly IEventAggregator _events;
    private readonly ILogger _logger;
    private readonly object _gate = new();
    private bool _isRunning;
    private DateTimeOffset? _lastChangedAt;

    public ApplicationSettings(ISettingsService settings, RuntimeOptionsStore store,
        IEventAggregator events, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(logger);
        _settings = settings;
        _store = store;
        _events = events;
        _logger = logger;
        RunnerOptions initial;
        try
        {
            initial = Copy(_settings.Load());
            initial.BearerToken = "";
            initial.Validate();
        }
        catch (Exception ex) when (ex is ArgumentException or System.IO.IOException or
                                   UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            // Invalid persisted values stay on disk until an explicit valid edit is saved.
            // Start with an immediately usable demo snapshot and make recovery visible.
            initial = new RunnerOptions { DemoMode = true };
            LoadWarning = "已使用演示默认配置；原配置含无效值或读取失败，请检查并应用设置。";
            _logger.Warning("Settings initialization recovered with demo defaults. ExceptionType={ExceptionType}", ex.GetType().Name);
        }
        _store.Update(initial);
    }

    public RunnerOptions Current => _store.Current;
    public long Version => _store.Version;
    public DateTimeOffset? LastChangedAt { get { lock (_gate) return _lastChangedAt; } }
    public string LoadWarning { get; private set; } = "";

    public bool IsRunning
    {
        get { lock (_gate) return _isRunning; }
        set
        {
            lock (_gate)
            {
                if (_isRunning == value) return;
                _isRunning = value;
            }
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(CanEditScheduling));
        }
    }

    public bool CanEditScheduling => !IsRunning;

    public void Apply(RunnerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var candidate = Copy(options);
        candidate.Validate();
        SettingsChange change;
        lock (_gate)
        {
            var current = _store.Current;
            if (_isRunning && (candidate.DemoMode != current.DemoMode ||
                candidate.ConsumerCount != current.ConsumerCount || candidate.QueueCapacity != current.QueueCapacity))
                throw new ArgumentException("任务运行中，演示模式、消费者数量和队列容量保持锁定。", nameof(options));

            if (Equivalent(current, candidate)) return;

            // Deliberate transaction: no runtime change and no Prism event if Save throws.
            // ISettingsService implementations must exclude BearerToken from persistence.
            var persisted = Copy(candidate);
            persisted.BearerToken = "";
            _settings.Save(persisted);
            _store.Update(candidate);
            _lastChangedAt = DateTimeOffset.Now;
            LoadWarning = "";
            change = new SettingsChange(_store.Version, _lastChangedAt.Value);
        }
        RaisePropertyChanged(nameof(Current));
        RaisePropertyChanged(nameof(Version));
        RaisePropertyChanged(nameof(LastChangedAt));
        RaisePropertyChanged(nameof(LoadWarning));
        try { _events.GetEvent<SettingsChangedEvent>().Publish(change); }
        catch (Exception ex)
        {
            // Subscriber failures do not roll back an already persisted/published snapshot.
            _logger.Warning("Settings notification failed. ExceptionType={ExceptionType}", ex.GetType().Name);
        }
    }

    private static bool Equivalent(RunnerOptions left, RunnerOptions right) =>
        left.DemoMode == right.DemoMode && left.TaskName == right.TaskName && left.FetchUrl == right.FetchUrl &&
        left.ProxyMode == right.ProxyMode && left.HiddenMode == right.HiddenMode &&
        left.ProxyRealIp == right.ProxyRealIp && left.ProxyIpDetails == right.ProxyIpDetails &&
        left.ExecuteUrl == right.ExecuteUrl && left.ResultUrl == right.ResultUrl &&
        left.IpUrl == right.IpUrl && left.DeviceUrl == right.DeviceUrl &&
        left.Multiplier.Equals(right.Multiplier) && left.ExecutionIntervalMs == right.ExecutionIntervalMs &&
        left.FetchIntervalMs == right.FetchIntervalMs && left.UvIntervalMs == right.UvIntervalMs &&
        left.BearerToken == right.BearerToken && left.ConsumerCount == right.ConsumerCount &&
        left.QueueCapacity == right.QueueCapacity && left.PollIntervalMs == right.PollIntervalMs &&
        left.RequestTimeoutSeconds == right.RequestTimeoutSeconds;

    private static RunnerOptions Copy(RunnerOptions source) => new()
    {
        DemoMode = source.DemoMode,
        ProxyMode = source.ProxyMode,
        ProxyRealIp = source.ProxyRealIp,
        ProxyIpDetails = source.ProxyIpDetails,
        HiddenMode = source.HiddenMode,
        TaskName = source.TaskName,
        FetchUrl = source.FetchUrl,
        ExecuteUrl = source.ExecuteUrl,
        ResultUrl = source.ResultUrl,
        IpUrl = source.IpUrl,
        DeviceUrl = source.DeviceUrl,
        Multiplier = source.Multiplier,
        ExecutionIntervalMs = source.ExecutionIntervalMs,
        FetchIntervalMs = source.FetchIntervalMs,
        UvIntervalMs = source.UvIntervalMs,
        BearerToken = source.BearerToken,
        ConsumerCount = source.ConsumerCount,
        QueueCapacity = source.QueueCapacity,
        PollIntervalMs = source.PollIntervalMs,
        RequestTimeoutSeconds = source.RequestTimeoutSeconds
    };
}
