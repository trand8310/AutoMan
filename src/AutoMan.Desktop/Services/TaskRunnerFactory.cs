using System.IO;
using AutoMan.Core;
using AutoMan.Core.ProxyManagement;

namespace AutoMan.Desktop.Services;

public sealed class TaskRunnerFactory(
    RuntimeOptionsStore? runtimeOptions = null, PlaywrightTaskProcessor? playwright = null) : ITaskRunnerFactory
{
    private readonly ProxyResponseAdapters _proxyAdapters = ProxyResponseAdapters.FromFile(
        Path.Combine(AppPaths.DataDirectory, "ProxyManagement", "providers.json"));

    public TaskRunner Create(RunnerOptions options)
    {
        Func<int, ITaskProcessorWorker>? createWorker = !options.DemoMode &&
            string.IsNullOrWhiteSpace(options.ExecuteUrl) && playwright is not null
            ? playwright.CreateWorker
            : null;
        return new(options, runtimeOptions: runtimeOptions, createWorker: createWorker, proxyAdapters: _proxyAdapters,
            beforeFetch: createWorker is null ? null : playwright!.Admission.WaitForResourcesAsync);
    }
}
