using System.IO;
using AutoMan.Core;
using AutoMan.Desktop.Configuration;
using Microsoft.Playwright;
using Serilog;

namespace AutoMan.Desktop.Services;

public sealed class PlaywrightTaskProcessor(
    IPlaywrightDriverFactory driverFactory, ChromiumTaskExecution execution, ILogger logger,
    ApplicationConfiguration configuration)
{
    public ITaskProcessorWorker CreateWorker(int consumerId) =>
        new Worker(driverFactory, execution, logger.ForContext("ConsumerId", consumerId),
            configuration.ChromiumExecutablePath);

    private sealed class Worker(
        IPlaywrightDriverFactory driverFactory, ChromiumTaskExecution execution, ILogger logger,
        string? executablePath)
        : ITaskProcessorWorker
    {
        private IPlaywright? _driver;

        public ITaskProcessorScope CreateTask() => new BrowserTask(this, execution, proxyMode: false, hiddenMode: false);

        public ITaskProcessorScope CreateTask(RunnerOptions options) =>
            new BrowserTask(this, execution, options.ProxyMode, options.HiddenMode);

        public async Task<IBrowser> LaunchAsync(
            TaskItem task, Proxy? proxy, bool hiddenMode, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var options = new BrowserTypeLaunchOptions { ExecutablePath = executablePath };
            execution.ConfigureBrowserLaunch(task, options);
            if (hiddenMode) options.Headless = true;
            if (proxy is not null) options.Proxy = proxy;
            try
            {
                return await LaunchWithCurrentDriverAsync(options, cancellationToken).ConfigureAwait(false);
            }
            catch (PlaywrightException ex) when (
                ex.GetType().Name == "TargetClosedException" && !cancellationToken.IsCancellationRequested)
            {
                // A closed target during launch can be a dead driver connection.
                // Retry only launch, before any page actions have run.
                ResetDriver();
                logger.Warning("Replacing the Playwright driver for this consumer after a closed launch connection.");
                return await LaunchWithCurrentDriverAsync(options, cancellationToken).ConfigureAwait(false);
            }
        }

        private async Task<IBrowser> LaunchWithCurrentDriverAsync(
            BrowserTypeLaunchOptions options, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = options.ExecutablePath;
            if (path is not null && (!Path.IsPathFullyQualified(path) || !File.Exists(path)))
                throw new FileNotFoundException("The configured Chromium executable was not found.");

            _driver ??= await CreateDriverAsync(cancellationToken).ConfigureAwait(false);
            using var registration = cancellationToken.Register(ResetDriver);
            cancellationToken.ThrowIfCancellationRequested();

            var driver = _driver ?? throw new OperationCanceledException(cancellationToken);
            return await driver.Chromium.LaunchAsync(options).ConfigureAwait(false);
        }

        private async Task<IPlaywright> CreateDriverAsync(CancellationToken cancellationToken)
        {
            var creating = driverFactory.CreateAsync();
            try
            {
                return await creating.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                _ = DisposeWhenCreatedAsync(creating);
                throw;
            }
        }

        private static async Task DisposeWhenCreatedAsync(Task<IPlaywright> creation)
        {
            try { (await creation.ConfigureAwait(false)).Dispose(); }
            catch (Exception) { /* The caller already stopped and no driver was retained. */ }
        }

        public CancellationTokenRegistration CloseDriverOnCancellation(CancellationToken cancellationToken) =>
            cancellationToken.Register(ResetDriver);

        public async Task CloseAsync(Func<Task> close)
        {
            Task? closing = null;
            try
            {
                closing = close();
                await closing.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (System.TimeoutException)
            {
                ResetDriver();
                _ = closing?.ContinueWith(static failed => { _ = failed.Exception; },
                    CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                logger.Warning("Playwright cleanup timed out. The consumer driver was released.");
            }
            catch (PlaywrightException ex)
            {
                logger.Debug("Playwright target closed during cleanup. ExceptionType={ExceptionType}", ex.GetType().Name);
            }
        }

        public ValueTask DisposeAsync()
        {
            ResetDriver();
            return ValueTask.CompletedTask;
        }

        private void ResetDriver() => Interlocked.Exchange(ref _driver, null)?.Dispose();
    }

    private sealed class BrowserTask(
        Worker worker, ChromiumTaskExecution execution, bool proxyMode, bool hiddenMode) : ITaskProcessorScope
    {
        private IBrowser? _browser;

        public async Task ProcessAsync(TaskItem task, CancellationToken cancellationToken)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var proxy = proxyMode ? ChromiumProxy.FromIpResponse(task.Context?.Ip) : null;
                if (_browser?.IsConnected != true)
                    _browser = await worker.LaunchAsync(task, proxy, hiddenMode, cancellationToken).ConfigureAwait(false);

                using var registration = worker.CloseDriverOnCancellation(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                var contextOptions = new BrowserNewContextOptions();
                execution.ConfigureBrowserContext(task, contextOptions);
                if (proxy is not null) contextOptions.Proxy = proxy;
                var context = await _browser.NewContextAsync(contextOptions).ConfigureAwait(false);
                try
                {
                    var page = await context.NewPageAsync().ConfigureAwait(false);
                    await execution.ExecuteAsync(page, task, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    await worker.CloseAsync(() => context.CloseAsync()).ConfigureAwait(false);
                }
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
            finally
            {
                // This Chromium build applies proxy settings at launch. Each UV needs its own process.
                if (proxyMode) await CloseBrowserAsync().ConfigureAwait(false);
            }
        }

        public ValueTask DisposeAsync() => CloseBrowserAsync();

        private async ValueTask CloseBrowserAsync()
        {
            var browser = _browser;
            _browser = null;
            if (browser?.IsConnected == true)
                await worker.CloseAsync(() => browser.CloseAsync()).ConfigureAwait(false);
        }
    }
}
