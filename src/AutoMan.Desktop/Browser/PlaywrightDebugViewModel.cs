using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading.Channels;
using System.Windows.Data;
using System.Windows.Threading;
using AutoMan.Core;
using AutoMan.Desktop.Workflows;
using Prism.Commands;
using Prism.Mvvm;

namespace AutoMan.Desktop.Browser;

/// <summary>A single diagnostic session, independent of the task scheduler and its settings.</summary>
public sealed class PlaywrightDebugViewModel : BindableBase
{
    private readonly IBrowserDebugService _service;
    private readonly BrowserSettingsStore _settings;
    private readonly Dispatcher _dispatcher;
    private readonly ObservableCollection<OutputLine> _lines = [];
    private BrowserOptions _defaults;
    private CancellationTokenSource? _session;
    private Task _running = Task.CompletedTask;
    private Task _capture = Task.CompletedTask;
    private bool _ready, _capturing, _mobile, _recordTrace, _captureOnFailure, _headless, _keepOpen = true;
    private string _input = "", _status = "就绪", _validation = "", _filter = "全部", _query = "", _engine = "";
    private string? _screenshot;

    public PlaywrightDebugViewModel(IBrowserDebugService service, BrowserSettingsStore settings, Dispatcher dispatcher)
    {
        _service = service;
        _settings = settings;
        _dispatcher = dispatcher;
        _defaults = settings.Current;
        ApplyDefaults();
        settings.Changed += OnSettingsChanged;
        Logs = new ListCollectionView(_lines) { Filter = MatchesFilter };
        SampleCommand = new DelegateCommand(() => Input = DebugSample.TaskJson, () => CanEdit);
        RunCommand = new DelegateCommand(() => Start(blank: false), () => CanEdit);
        BlankCommand = new DelegateCommand(() => Start(blank: true), () => CanEdit);
        StopCommand = new DelegateCommand(() => _ = StopAsync(), () => _session is { IsCancellationRequested: false });
        CaptureCommand = new DelegateCommand(() => _capture = CaptureAsync(),
            () => _ready && !_capturing && _session is { IsCancellationRequested: false });
        OpenFolderCommand = new DelegateCommand(() => OpenDiagnostic(null));
        OpenScreenshotCommand = new DelegateCommand(() => OpenDiagnostic(_screenshot), () => _screenshot is not null);
        ClearCommand = new DelegateCommand(_lines.Clear);
    }

    public DelegateCommand SampleCommand { get; }
    public DelegateCommand RunCommand { get; }
    public DelegateCommand BlankCommand { get; }
    public DelegateCommand StopCommand { get; }
    public DelegateCommand CaptureCommand { get; }
    public DelegateCommand OpenFolderCommand { get; }
    public DelegateCommand OpenScreenshotCommand { get; }
    public DelegateCommand ClearCommand { get; }

    public bool CanEdit => _session is null;
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public string Validation { get => _validation; private set => SetProperty(ref _validation, value); }
    public string Input { get => _input; set { if (SetProperty(ref _input, value)) Validation = ""; } }
    public bool Headless { get => _headless; set => SetProperty(ref _headless, value); }
    public bool KeepOpen { get => _keepOpen; set => SetProperty(ref _keepOpen, value); }
    public bool Mobile { get => _mobile; set { if (SetProperty(ref _mobile, value)) RaisePropertyChanged(nameof(Viewport)); } }
    public bool CaptureOnFailure { get => _captureOnFailure; set => SetProperty(ref _captureOnFailure, value); }
    public bool RecordTrace { get => _recordTrace; set => SetProperty(ref _recordTrace, value); }
    public string Engine { get => _engine; private set => SetProperty(ref _engine, value); }
    public string Viewport
    {
        get
        {
            var viewport = Options;
            return $"{viewport.Width} × {viewport.Height}  ·  {viewport.DeviceScaleFactor:0.###}×";
        }
    }
    public ListCollectionView Logs { get; }
    public IReadOnlyList<string> Categories { get; } = ["全部", "阶段", "控制台", "网络", "错误", "结果", "文件"];
    public string Filter { get => _filter; set { if (SetProperty(ref _filter, value ?? "全部")) Logs.Refresh(); } }
    public string Query { get => _query; set { if (SetProperty(ref _query, value ?? "")) Logs.Refresh(); } }

    private bool MatchesFilter(object item) => item is OutputLine line &&
        (Filter == "全部" || Filter == line.Category) && line.Message.Contains(Query, StringComparison.OrdinalIgnoreCase);

    private BrowserOptions Options
    {
        get
        {
            var options = _defaults with { CaptureOnFailure = CaptureOnFailure, RecordTrace = RecordTrace, Mobile = Mobile };
            if (Mobile == _defaults.Mobile) return options;
            return Mobile ? options with { Width = 412, Height = 915, DeviceScaleFactor = 2.625f }
                          : options with { Width = 1366, Height = 768, DeviceScaleFactor = 1 };
        }
    }

    private void OnSettingsChanged(BrowserOptions _) => _dispatcher.InvokeAsync(() =>
    {
        if (CanEdit) ApplyDefaults();
    });

    private void ApplyDefaults()
    {
        _defaults = _settings.Current;
        Mobile = _defaults.Mobile;
        CaptureOnFailure = _defaults.CaptureOnFailure;
        RecordTrace = _defaults.RecordTrace;
        RaisePropertyChanged(nameof(Viewport));
        Engine = "Playwright 默认内核";
        if (_defaults.ExecutablePath is not { } path) return;
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            Engine = $"{info.ProductName ?? Path.GetFileName(path)} {info.ProductVersion}".TrimEnd();
        }
        catch (Exception) { Engine = "无法读取内核版本"; }
    }

    private void Start(bool blank)
    {
        if (!CanEdit) return;
        var input = Input.Trim();
        TaskItem task;
        try
        {
            if (blank) task = new TaskItem("debug", "debug", JsonSerializer.SerializeToElement(new { }));
            else if (input.StartsWith('{') || input.StartsWith('['))
            {
                task = DebugRequest.ParseTask(null, input);
                // Reject invalid actions inline, before acquiring a browser slot.
                _ = new StepWorkflow(task.Payload);
            }
            else task = DebugRequest.ParseTask(input, null);
        }
        catch (InvalidDataException ex) { Validation = ex.Message; return; }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            Validation = "无法解析任务，请检查地址、JSON 编码和步骤参数。";
            return;
        }

        var options = Options;
        if (BrowserSettingsStore.CheckExecutable(options) is { } error) { Validation = error; return; }
        Validation = "";
        _session = new CancellationTokenSource();
        UpdateCommands();
        _running = RunAsync(new DebugRequest(task, options, Headless, blank || KeepOpen, blank), _session);
    }

    private async Task RunAsync(DebugRequest request, CancellationTokenSource session)
    {
        // Batch page output, reserving queue space for stages, errors, results and artifacts.
        var queue = Channel.CreateBounded<OutputLine>(500);
        int skipped = 0;
        void Report(DebugEvent entry)
        {
            if ((entry.Category is "网络" or "控制台" && queue.Reader.Count >= 300) ||
                !queue.Writer.TryWrite(new OutputLine(entry.Category, entry.Message)))
                Interlocked.Increment(ref skipped);
        }

        void Flush()
        {
            int pending = queue.Reader.Count;
            while (pending-- > 0 && queue.Reader.TryRead(out var entry))
            {
                if (entry is { Category: "阶段", Message: "浏览器已就绪" } && !session.IsCancellationRequested)
                {
                    Status = "调试中";
                    _ready = true;
                    CaptureCommand.RaiseCanExecuteChanged();
                }
                if (entry is { Category: "阶段", Message: "等待关闭" } && !session.IsCancellationRequested)
                    Status = "等待关闭";
                AddLine(entry);
            }
            var count = Interlocked.Exchange(ref skipped, 0);
            if (count > 0) AddLine(new OutputLine("阶段", $"已省略 {count} 条高频消息。"));
        }

        var timer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher) { Interval = TimeSpan.FromMilliseconds(120) };
        timer.Tick += (_, _) => Flush();
        timer.Start();
        Status = "启动中";
        AddLine(new OutputLine("阶段", request.Blank ? "启动空白浏览器" : "开始单次调试"));
        string outcome;
        try
        {
            await _service.RunAsync(request, Report, session.Token);
            outcome = "已完成";
        }
        catch (OperationCanceledException) { outcome = "已停止"; }
        // The service emits a redacted error. Raw Playwright exceptions may include form data.
        catch (Exception) { outcome = "调试失败"; }
        finally
        {
            timer.Stop();
            queue.Writer.TryComplete();
            Flush();
            _ready = false;
            CaptureCommand.RaiseCanExecuteChanged();
            await _capture;
        }
        Status = session.IsCancellationRequested ? "已停止" : outcome;
        AddLine(new OutputLine("阶段", Status));
        _session = null;
        session.Dispose();
        if (_defaults != _settings.Current) ApplyDefaults();
        UpdateCommands();
    }

    public async Task StopAsync()
    {
        if (!_dispatcher.CheckAccess())
        {
            await _dispatcher.InvokeAsync(StopAsync).Task.Unwrap().ConfigureAwait(false);
            return;
        }
        if (_session is not { } session) return;
        var running = _running;
        if (!session.IsCancellationRequested)
        {
            Status = "正在关闭";
            var cancellation = session.CancelAsync();
            UpdateCommands();
            try { await cancellation; }
            catch (Exception) { AddLine(new OutputLine("错误", "关闭浏览器时发生异常。")); }
        }
        await running;
    }

    private void UpdateCommands()
    {
        RaisePropertyChanged(nameof(CanEdit));
        SampleCommand.RaiseCanExecuteChanged();
        RunCommand.RaiseCanExecuteChanged();
        BlankCommand.RaiseCanExecuteChanged();
        StopCommand.RaiseCanExecuteChanged();
        CaptureCommand.RaiseCanExecuteChanged();
    }

    private async Task CaptureAsync()
    {
        if (!_ready || _capturing || _session is not { IsCancellationRequested: false } session) return;
        _capturing = true;
        CaptureCommand.RaiseCanExecuteChanged();
        // PageDiagnostics reports both manual and failure captures through the same file event.
        try { await _service.CaptureAsync(session.Token); }
        catch (Exception) when (session.IsCancellationRequested) { }
        catch (Exception) { AddLine(new OutputLine("错误", "截图失败，请确认页面已打开且诊断目录可写。")); }
        finally { _capturing = false; CaptureCommand.RaiseCanExecuteChanged(); }
    }

    private void AddLine(OutputLine entry)
    {
        if (entry.Category == "文件" && Path.IsPathFullyQualified(entry.Message))
        {
            var file = Path.GetFileName(entry.Message);
            if (Path.GetExtension(file).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" &&
                string.Equals(Path.GetDirectoryName(entry.Message), BrowserRuntime.DirectoryPath, StringComparison.OrdinalIgnoreCase) &&
                File.Exists(entry.Message))
            {
                _screenshot = entry.Message;
                OpenScreenshotCommand.RaiseCanExecuteChanged();
            }
            var label = Path.GetExtension(file).Equals(".zip", StringComparison.OrdinalIgnoreCase) ? "Trace" : "截图";
            entry = entry with { Message = $"{label}已保存 · {file}" };
        }
        _lines.Add(entry);
        if (_lines.Count > 1000) _lines.RemoveAt(0);
    }

    private void OpenDiagnostic(string? screenshot)
    {
        try
        {
            if (screenshot is null) Directory.CreateDirectory(BrowserRuntime.DirectoryPath);
            Process.Start(new ProcessStartInfo(screenshot ?? BrowserRuntime.DirectoryPath) { UseShellExecute = true });
        }
        catch (Exception) { AddLine(new OutputLine("错误", screenshot is null ? "无法打开诊断目录。" : "无法打开最近的截图。")); }
    }

    public sealed record OutputLine(string Category, string Message)
    {
        public string Time { get; } = DateTime.Now.ToString("HH:mm:ss.fff");
    }
}
