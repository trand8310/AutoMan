using AutoMan.Core;
using Serilog;

namespace AutoMan.Desktop.Services;

/// <summary>
/// Owns one runner per session. Events are delivered on background threads; subscribers
/// must marshal UI work themselves. StopAsync and DisposeAsync also observe session faults.
/// </summary>
public sealed class TaskExecutionService : ITaskExecutionService
{
    private readonly ITaskRunnerFactory _factory;
    private readonly ILogger _logger;
    private readonly object _gate = new();
    private Session? _session;
    private bool _disposed;
    private Task? _disposeTask;

    public TaskExecutionService(ITaskRunnerFactory factory, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(logger);
        _factory = factory;
        _logger = logger;
    }

    public event Action<RunnerSnapshot>? SnapshotChanged;
    public event Action<string>? LogReceived;

    public bool IsRunning
    {
        get { lock (_gate) return _session is not null; }
    }

    // Intentionally not async: the reservation is visible before returning to a UI command.
    public Task RunAsync(RunnerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_session is not null) throw new InvalidOperationException("A session is already running.");
            var session = new Session(CopyOptions(options));
            _session = session;
            _ = Task.Run(() => ExecuteSessionAsync(session));
            return session.Completion.Task;
        }
    }

    public void RequestStop()
    {
        lock (_gate) RequestStopLocked(_session);
    }

    public Task StopAsync()
    {
        lock (_gate)
        {
            var session = _session;
            RequestStopLocked(session);
            return session?.Completion.Task ?? Task.CompletedTask;
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposeTask is not null) return new ValueTask(_disposeTask);
            _disposed = true;
            RequestStopLocked(_session);
            _disposeTask = _session?.Completion.Task ?? Task.CompletedTask;
            return new ValueTask(_disposeTask);
        }
    }

    private static void RequestStopLocked(Session? session)
    {
        if (session is null || !session.AcceptsCancellation) return;
        // CancelAsync runs token callbacks off this lifecycle lock. Its task is joined
        // before the source is disposed, even when RequestStop races with completion.
        session.CancellationTask ??= session.Cancellation.CancelAsync();
    }

    private async Task ExecuteSessionAsync(Session session)
    {
        TaskRunner? runner = null;
        Exception? failure = null;
        Action<RunnerSnapshot> snapshotHandler = snapshot =>
        {
            Volatile.Write(ref session.LatestSnapshot, snapshot);
            Publish(SnapshotChanged, snapshot);
        };
        Action<string> logHandler = message => ForwardLog(session.Id, message);

        WriteLog(logger => logger.Information(
            "Session started. SessionId={SessionId} ConsumerCount={ConsumerCount} DemoMode={DemoMode}",
            session.Id, session.Options.ConsumerCount, session.Options.DemoMode));
        try
        {
            runner = _factory.Create(session.Options);
            runner.SnapshotChanged += snapshotHandler;
            runner.Log += logHandler;
            await runner.RunAsync(session.Cancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (session.Cancellation.IsCancellationRequested)
        {
            // User cancellation is an ordinary completed session, not a fault.
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            Task? cancellationTask;
            lock (_gate)
            {
                // No future caller can acquire or cancel this source after this point.
                session.AcceptsCancellation = false;
                cancellationTask = session.CancellationTask;
            }
            try
            {
                if (cancellationTask is not null) await cancellationTask.ConfigureAwait(false);
            }
            catch (Exception ex) { failure ??= ex; }

            if (runner is not null)
            {
                try
                {
                    // TaskRunner disposal joins its producer and every consumer before
                    // disposing its own cancellation sources and HTTP resources.
                    await runner.DisposeAsync().ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (session.Cancellation.IsCancellationRequested) { }
                catch (Exception ex) { failure ??= ex; }
                finally
                {
                    runner.SnapshotChanged -= snapshotHandler;
                    runner.Log -= logHandler;
                }
            }

            var wasCanceled = session.Cancellation.IsCancellationRequested;
            session.Cancellation.Dispose();
            var snapshot = Volatile.Read(ref session.LatestSnapshot);
            if (failure is not null)
            {
                WriteLog(logger => logger.Error(
                    "Session failed. SessionId={SessionId} ExceptionType={ExceptionType}",
                    session.Id, failure.GetType().Name));
            }
            WriteLog(logger => logger.Information(
                "Session completed. SessionId={SessionId} ConsumerCount={ConsumerCount} DemoMode={DemoMode} " +
                "Fetched={Fetched} Succeeded={Succeeded} Failed={Failed} Queued={Queued} Active={Active} " +
                "UvSucceeded={UvSucceeded} UvFailed={UvFailed} UvActive={UvActive} " +
                "Reported={Reported} ReportFailed={ReportFailed} Canceled={Canceled} Faulted={Faulted}",
                session.Id, session.Options.ConsumerCount, session.Options.DemoMode,
                snapshot?.Fetched ?? 0, snapshot?.Succeeded ?? 0, snapshot?.Failed ?? 0,
                snapshot?.Queued ?? 0, snapshot?.Active ?? 0,
                snapshot?.UvSucceeded ?? 0, snapshot?.UvFailed ?? 0, snapshot?.UvActive ?? 0,
                snapshot?.Reported ?? 0, snapshot?.ReportFailed ?? 0,
                wasCanceled, failure is not null));

            lock (_gate)
            {
                if (ReferenceEquals(_session, session)) _session = null;
                // Complete within the lock so no restart can overtake the prior task's
                // terminal state. Continuations are always scheduled asynchronously.
                if (failure is null) session.Completion.TrySetResult();
                else session.Completion.TrySetException(failure);
            }
        }
    }

    private void ForwardLog(Guid sessionId, string message)
    {
        // Current core logs contain only counters, consumer numbers and exception types.
        // Never pass options, exception objects, URLs or task payloads to this logger.
        var warning = message.Contains("Execution failed", StringComparison.OrdinalIgnoreCase)
            || message.Contains("Fetch failed", StringComparison.OrdinalIgnoreCase)
            || message.Contains("Result reporting failed", StringComparison.OrdinalIgnoreCase);
        WriteLog(logger =>
        {
            if (warning) logger.Warning("Engine log. SessionId={SessionId} EngineMessage={EngineMessage}", sessionId, message);
            else logger.Information("Engine log. SessionId={SessionId} EngineMessage={EngineMessage}", sessionId, message);
        });
        Publish(LogReceived, message);
    }

    private static void Publish<T>(Action<T>? handlers, T value)
    {
        if (handlers is null) return;
        foreach (Action<T> handler in handlers.GetInvocationList())
        {
            try { handler(value); }
            catch { /* One UI subscriber must not affect another subscriber or the engine. */ }
        }
    }

    private void WriteLog(Action<ILogger> write)
    {
        try { write(_logger); }
        catch { /* A failing custom logger must not strand the session lifecycle. */ }
    }

    private static RunnerOptions CopyOptions(RunnerOptions options) => new()
    {
        DemoMode = options.DemoMode,
        ProxyMode = options.ProxyMode,
        ProxyRealIp = options.ProxyRealIp,
        ProxyIpDetails = options.ProxyIpDetails,
        HiddenMode = options.HiddenMode,
        TaskName = options.TaskName,
        FetchUrl = options.FetchUrl,
        ExecuteUrl = options.ExecuteUrl,
        ResultUrl = options.ResultUrl,
        IpUrl = options.IpUrl,
        DeviceUrl = options.DeviceUrl,
        Multiplier = options.Multiplier,
        ExecutionIntervalMs = options.ExecutionIntervalMs,
        FetchIntervalMs = options.FetchIntervalMs,
        UvIntervalMs = options.UvIntervalMs,
        BearerToken = options.BearerToken,
        ConsumerCount = options.ConsumerCount,
        QueueCapacity = options.QueueCapacity,
        PollIntervalMs = options.PollIntervalMs,
        RequestTimeoutSeconds = options.RequestTimeoutSeconds
    };

    private sealed class Session(RunnerOptions options)
    {
        public Guid Id { get; } = Guid.NewGuid();
        public RunnerOptions Options { get; } = options;
        public CancellationTokenSource Cancellation { get; } = new();
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task? CancellationTask { get; set; }
        public bool AcceptsCancellation { get; set; } = true;
        public RunnerSnapshot? LatestSnapshot;
    }
}
