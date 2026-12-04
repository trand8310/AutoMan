namespace AutoMan.Core;

/// <summary>Atomically publishes defensive option snapshots without interrupting in-flight work.</summary>
public sealed class RuntimeOptionsStore
{
    private readonly object _gate = new();
    private RunnerOptions _current;
    private long _version;
    private TaskCompletionSource _changed = NewSignal();

    public RuntimeOptionsStore() : this(new RunnerOptions()) { }

    public RuntimeOptionsStore(RunnerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var copy = options.Copy();
        copy.Validate(requireExecuteUrl: false);
        _current = copy;
    }

    public RunnerOptions Current { get { lock (_gate) return _current.Copy(); } }
    public long Version { get { lock (_gate) return _version; } }
    public event Action<long>? Changed;

    public void Update(RunnerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var copy = options.Copy();
        copy.Validate(requireExecuteUrl: false);
        TaskCompletionSource previous;
        long version;
        lock (_gate)
        {
            version = checked(_version + 1);
            _current = copy;
            _version = version;
            previous = _changed;
            _changed = NewSignal();
        }
        previous.TrySetResult();
        var handlers = Changed;
        if (handlers is null) return;
        foreach (Action<long> handler in handlers.GetInvocationList())
        {
            try { handler(version); }
            catch { /* Observers do not control publication. */ }
        }
    }

    // Data, version and change signal are captured under the same gate: no lost wakeup.
    internal (RunnerOptions Options, long Version, Task Changed) Capture()
    {
        lock (_gate) return (_current.Copy(), _version, _changed.Task);
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
