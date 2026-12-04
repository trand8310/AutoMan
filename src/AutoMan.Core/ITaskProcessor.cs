namespace AutoMan.Core;

/// <summary>Optional local execution hook. Implementations must observe cancellation promptly.</summary>
public interface ITaskProcessor
{
    Task ProcessAsync(TaskItem task, CancellationToken cancellationToken);
}

/// <summary>Local execution resources owned by one consumer for its lifetime.</summary>
public interface ITaskProcessorWorker : IAsyncDisposable
{
    ITaskProcessorScope CreateTask();

    ITaskProcessorScope CreateTask(RunnerOptions options) => CreateTask();
}

/// <summary>Local execution resources shared by the UVs of one parent task.</summary>
public interface ITaskProcessorScope : ITaskProcessor, IAsyncDisposable
{
}
