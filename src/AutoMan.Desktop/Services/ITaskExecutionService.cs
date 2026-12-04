using AutoMan.Core;

namespace AutoMan.Desktop.Services;

public interface ITaskExecutionService : IAsyncDisposable
{
    event Action<RunnerSnapshot>? SnapshotChanged;
    event Action<string>? LogReceived;
    bool IsRunning { get; }
    Task RunAsync(RunnerOptions options);
    void RequestStop();
    Task StopAsync();
}
