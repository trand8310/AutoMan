using AutoMan.Core;

namespace AutoMan.Desktop.Services;

public sealed class TaskRunnerFactory(
    RuntimeOptionsStore? runtimeOptions = null, PlaywrightTaskProcessor? playwright = null) : ITaskRunnerFactory
{
    public TaskRunner Create(RunnerOptions options)
    {
        Func<int, ITaskProcessorWorker>? createWorker = !options.DemoMode &&
            string.IsNullOrWhiteSpace(options.ExecuteUrl) && playwright is not null
            ? playwright.CreateWorker
            : null;
        return new(options, runtimeOptions: runtimeOptions, createWorker: createWorker);
    }
}
