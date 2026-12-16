using System.IO;
using System.Text.Json;
using AutoMan.Core;
using AutoMan.Desktop.Services;
using Serilog;

namespace AutoMan.Desktop.Browser;

public sealed record BrowserRun(Guid Id, int ConsumerId, string TaskId, int Uv, int UvCount, bool Headless,
    string Host, DateTimeOffset Started, string Stage, string Status, string Detail = "", DateTimeOffset? Ended = null)
{
    public string? Screenshot { get; init; }
    public string? Trace { get; init; }
    public string? Viewport { get; init; }
    public string? BrowserVersion { get; init; }
    public string? Cleanup { get; init; }
}

/// <summary>One entry per execution, including debug runs. Never retains a Playwright page or a task payload.</summary>
public sealed class BrowserRuntime
{
    private const int HistoryLimit = 300;
    private readonly object _gate = new();
    private readonly object _journal = new();
    private readonly Dictionary<Guid, BrowserSession> _active = [];
    private readonly LinkedList<BrowserRun> _history = [];
    private readonly ILogger _logger;
    private readonly BrowserSettingsStore _settings;
    private DateOnly _lastPrune;
    public BrowserAdmission Admission { get; }
    public static string DirectoryPath => Path.Combine(AppPaths.DataDirectory, "diagnostics");
    public event Action<string, string>? Activity;

    public BrowserRuntime(BrowserAdmission admission, BrowserSettingsStore settings, ILogger logger)
    {
        Admission = admission;
        _logger = logger;
        _settings = settings;
        LoadHistory();
    }

    public BrowserRun[] Snapshot()
    {
        lock (_gate)
            return _active.Values.Select(s => s.State).OrderBy(s => s.ConsumerId).Concat(_history).ToArray();
    }

    public bool Stop(Guid id)
    {
        lock (_gate)
        {
            if (!_active.TryGetValue(id, out var session)) return false;
            session.RequestStop();
            return true;
        }
    }

    internal BrowserSession Begin(int consumerId, TaskItem task, bool headless, Action<DebugEvent>? report)
    {
        // Keep short, printable identifiers. Longer/opaque payload-derived strings do not belong in the journal.
        var id = Guid.NewGuid();
        string label = consumerId == 0 ? $"调试-{id.ToString("N")[..6]}" : task.Id is { Length: > 0 and <= 64 } &&
            task.Id.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.') ? task.Id : "任务";
        var run = new BrowserRun(id, consumerId, label, task.Context?.UvIndex ?? 1,
            task.Context?.UvCount ?? 1, headless, "", DateTimeOffset.Now, "等待启动", "运行中");
        var session = new BrowserSession(this, run, report);
        lock (_gate) _active.Add(run.Id, session);
        Notify(run, "INFO", "开始");
        return session;
    }

    internal void Notify(BrowserRun run, string level, string message)
    {
        try
        {
            var prefix = run.ConsumerId == 0 ? $"[{run.Id.ToString("N")[..8]}] 单次调试"
                : $"[{run.Id.ToString("N")[..8]}] {run.TaskId} · UV {run.Uv}/{run.UvCount}";
            _logger.Write(level == "ERROR" ? Serilog.Events.LogEventLevel.Error : level == "WARN"
                ? Serilog.Events.LogEventLevel.Warning : Serilog.Events.LogEventLevel.Information,
                "Browser {ExecutionId} consumer={ConsumerId} uv={Uv} stage={Stage} {Outcome}",
                run.Id, run.ConsumerId, run.Uv, run.Stage, message);
            Activity?.Invoke(level, $"{prefix} · {message}");
        }
        catch (Exception) { /* A diagnostic subscriber cannot change execution. */ }
    }

    internal void Finish(BrowserSession session)
    {
        var run = session.State;
        lock (_gate)
        {
            _active.Remove(run.Id);
            _history.AddFirst(run);
            if (_history.Count > HistoryLimit) _history.RemoveLast();
        }
        lock (_journal)
        {
            try
            {
                Directory.CreateDirectory(DirectoryPath);
                var date = DateOnly.FromDateTime(DateTime.Now);
                if (date != _lastPrune) { Prune(date); _lastPrune = date; }
                var path = Path.Combine(DirectoryPath, $"runs-{date:yyyyMMdd}.jsonl");
                File.AppendAllText(path, JsonSerializer.Serialize(run) + Environment.NewLine);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                _logger.Warning("Browser journal unavailable: {Error}", ex.GetType().Name);
            }
        }
        Notify(run, run.Status == "失败" ? "ERROR" : run.Status == "已停止" ? "WARN" : "INFO",
            $"{run.Status} · {run.Stage} · {run.Detail} · {run.Cleanup}");
    }

    private void LoadHistory()
    {
        if (!Directory.Exists(DirectoryPath)) return;
        try
        {
            var date = DateOnly.FromDateTime(DateTime.Now);
            Prune(date);
            _lastPrune = date;
            foreach (var file in Directory.EnumerateFiles(DirectoryPath, "runs-????????.jsonl").OrderDescending())
            {
                // Bound startup I/O even when a busy day's journal has hundreds of thousands of lines.
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                const int tailBytes = 2 * 1024 * 1024;
                if (stream.Length > tailBytes) stream.Seek(-tailBytes, SeekOrigin.End);
                using var reader = new StreamReader(stream);
                if (stream.Position > 0) reader.ReadLine();
                foreach (var line in reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).Reverse())
                {
                    try
                    {
                        if (JsonSerializer.Deserialize<BrowserRun>(line) is { Ended: not null } run)
                            _history.AddLast(run);
                    }
                    catch (JsonException) { /* Skip a malformed or interrupted record. */ }
                    if (_history.Count == HistoryLimit) return;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { _logger.Warning("Browser history unavailable: {Error}", ex.GetType().Name); }
    }

    private void Prune(DateOnly today)
    {
        var cutoff = today.AddDays(-_settings.Current.RetentionDays);
        foreach (var file in new DirectoryInfo(DirectoryPath).EnumerateFiles())
        {
            if (file.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                DateOnly.FromDateTime(file.LastWriteTime) >= cutoff) continue;
            var name = Path.GetFileNameWithoutExtension(file.Name);
            bool journal = file.Extension == ".jsonl" && name.StartsWith("runs-", StringComparison.Ordinal)
                && DateOnly.TryParseExact(name[5..], "yyyyMMdd", out _);
            bool capture = file.Extension == ".zip" && Guid.TryParseExact(name, "N", out _)
                || file.Extension == ".png" && name.Length == 65 && name[32] == '_'
                && Guid.TryParseExact(name[..32], "N", out _) && Guid.TryParseExact(name[33..], "N", out _);
            if (!journal && !capture) continue;
            try { file.Delete(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}

internal sealed class BrowserSession(BrowserRuntime runtime, BrowserRun initial, Action<DebugEvent>? report) : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private BrowserRun _state = initial;
    private Task? _canceling;
    public BrowserRun State { get { lock (_gate) return _state; } }
    public CancellationToken StopToken => _stop.Token;
    public bool Debug { get; } = initial.ConsumerId == 0;
    public void RequestStop() => _canceling ??= _stop.CancelAsync();

    public void Update(Func<BrowserRun, BrowserRun> update)
    {
        lock (_gate) _state = update(_state);
    }

    public void Stage(string stage)
    {
        Update(s => s with { Stage = stage });
        Report("阶段", stage);
        runtime.Notify(State, "INFO", stage);
    }

    public void Report(string category, string message)
    {
        if (report == null && category == "错误" && message != State.Detail) runtime.Notify(State, "WARN", message);
        try { report?.Invoke(new(category, message)); }
        catch (Exception) { /* The debug pane may be closing. */ }
    }

    public void Dispose()
    {
        runtime.Finish(this);
        if (_canceling is { IsCompleted: false } canceling)
            _ = canceling.ContinueWith(_ => _stop.Dispose(), TaskScheduler.Default);
        else _stop.Dispose();
    }
}
