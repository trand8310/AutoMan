using System.IO;
using System.Text.Json;
using AutoMan.Core;
using AutoMan.Core.ProxyManagement;
using AutoMan.Desktop.Browser;
using AutoMan.Desktop.Workflows;
using Microsoft.Playwright;
using Serilog;

namespace AutoMan.Desktop.Services;

/// <summary>The queue and isolated debug executions use exactly the same worker and context lifetime.</summary>
public sealed class PlaywrightTaskProcessor(
    IPlaywrightDriverFactory driverFactory, ChromiumTaskExecution execution, ILogger logger,
    BrowserSettingsStore settings, BrowserRuntime runtime) : IBrowserDebugService
{
    private PageDiagnostics? _debugPage;
    private int _debugRunning;
    public BrowserAdmission Admission => runtime.Admission;

    public ITaskProcessorWorker CreateWorker(int consumerId) => NewWorker(consumerId);
    private Worker NewWorker(int id) => new(this, id, driverFactory, execution, logger.ForContext("ConsumerId", id));

    public async Task RunAsync(DebugRequest request, Action<DebugEvent> report, CancellationToken token)
    {
        if (Interlocked.CompareExchange(ref _debugRunning, 1, 0) != 0)
            throw new InvalidOperationException("调试会话正在运行。");
        try
        {
            await using var worker = NewWorker(0);
            await using var scope = new BrowserTask(worker, request.Options, false, request.Headless, request, report);
            await scope.ProcessAsync(request.Task, token).ConfigureAwait(false);
        }
        finally { Interlocked.Exchange(ref _debugRunning, 0); }
    }

    public Task<string> CaptureAsync(CancellationToken token) =>
        Volatile.Read(ref _debugPage)?.CaptureAsync(token) ?? throw new InvalidOperationException("当前没有可截图的页面。");

    private BrowserOptions Current => settings.Current;
    private BrowserRuntime Runtime => runtime;

    private sealed class Worker(PlaywrightTaskProcessor owner, int consumerId, IPlaywrightDriverFactory driverFactory,
        ChromiumTaskExecution execution, ILogger logger) : ITaskProcessorWorker
    {
        private IPlaywright? _driver;
        public PlaywrightTaskProcessor Owner => owner;
        public int ConsumerId => consumerId;
        public ChromiumTaskExecution Execution => execution;
        public ITaskProcessorScope CreateTask() => CreateTask(new RunnerOptions());
        public ITaskProcessorScope CreateTask(RunnerOptions options) =>
            new BrowserTask(this, owner.Current, options.ProxyMode, options.HiddenMode);

        public async Task<IBrowser> LaunchAsync(TaskItem task, BrowserOptions profile, Proxy? proxy,
            bool hiddenMode, BrowserSession session, CancellationToken token)
        {
            using var slot = await owner.Admission.EnterLaunchAsync(token).ConfigureAwait(false);
            session.Stage("启动浏览器");
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
            startup.CancelAfter(TimeSpan.FromSeconds(profile.LaunchTimeoutSeconds));
            var options = new BrowserTypeLaunchOptions { ExecutablePath = profile.ExecutablePath };
            execution.ConfigureBrowserLaunch(task, options, profile, consumerId);
            options.Headless = hiddenMode;
            options.Proxy = proxy;
            try
            {
                try { return await LaunchWithCurrentDriverAsync(options, startup.Token).ConfigureAwait(false); }
                catch (PlaywrightException ex) when (ex.GetType().Name == "TargetClosedException" && !startup.IsCancellationRequested)
                {
                    // Only a launch that never produced a page may be replayed.
                    ResetDriver();
                    session.Stage("重建驱动");
                    return await LaunchWithCurrentDriverAsync(options, startup.Token).ConfigureAwait(false);
                }
            }
            catch (Exception) when (!token.IsCancellationRequested && startup.IsCancellationRequested)
            { throw new TimeoutException("浏览器启动超时。"); }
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

        public async Task<bool> CloseAsync(Func<Task> close)
        {
            try
            {
                await close().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex)
            {
                logger.Warning("Playwright cleanup failed. Releasing consumer driver. ExceptionType={ExceptionType}", ex.GetType().Name);
                ResetDriver();
                return false;
            }
        }

        public ValueTask DisposeAsync()
        {
            ResetDriver();
            return ValueTask.CompletedTask;
        }

        public void ResetDriver()
        {
            try { Interlocked.Exchange(ref _driver, null)?.Dispose(); }
            catch (Exception ex) { logger.Warning("Driver cleanup failed: {Error}", ex.GetType().Name); }
        }
    }

    private sealed class BrowserTask(Worker worker, BrowserOptions profile, bool proxyMode, bool headless,
        DebugRequest? debug = null, Action<DebugEvent>? report = null) : ITaskProcessorScope
    {
        private IBrowser? _browser;

        public async Task ProcessAsync(TaskItem task, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var session = worker.Owner.Runtime.Begin(worker.ConsumerId, task, headless, report);
            using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(profile.ExecutionTimeoutSeconds));
            using var stopped = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session.StopToken);
            using var execution = CancellationTokenSource.CreateLinkedTokenSource(stopped.Token, lifetime.Token);
            var token = execution.Token;
            IBrowserContext? context = null;
            PageDiagnostics? diagnostics = null;
            var closeBrowser = proxyMode || debug != null || (task.Context?.UvIndex ?? 1) >= (task.Context?.UvCount ?? 1);
            try
            {
                if (BrowserSettingsStore.Validate(profile) is { } invalid) throw new InvalidDataException(invalid);
                if (BrowserSettingsStore.CheckExecutable(profile) is not null) throw new FileNotFoundException();
                Proxy? proxy = null;
                if (proxyMode)
                {
                    var endpoint = task.Context?.Ip?.Deserialize<ProxyEndpoint>()
                        ?? throw new InvalidDataException("缺少代理地址。");
                    proxy = new Proxy { Server = endpoint.Server, Username = endpoint.Username, Password = endpoint.Password };
                }
                if (_browser?.IsConnected != true)
                {
                    session.Stage("等待启动名额");
                    _browser = await worker.LaunchAsync(task, profile, proxy, headless, session, token).ConfigureAwait(false);
                }
                session.Stage("创建上下文");
                var options = new BrowserNewContextOptions { Proxy = proxy };
                worker.Execution.ConfigureBrowserContext(task, options, profile);
                session.Update(s => s with { BrowserVersion = _browser.Version,
                    Viewport = $"{options.ViewportSize?.Width} × {options.ViewportSize?.Height}  @{options.DeviceScaleFactor:0.###}" });
                // During context allocation there is no handle to close yet. Cancellation releases only this worker.
                using (token.Register(worker.ResetDriver))
                {
                    token.ThrowIfCancellationRequested();
                    context = await _browser.NewContextAsync(options).ConfigureAwait(false);
                }
                context.SetDefaultTimeout(profile.ActionTimeoutSeconds * 1000);
                context.SetDefaultNavigationTimeout(profile.NavigationTimeoutSeconds * 1000);
                diagnostics = new PageDiagnostics(session, context, _browser);
                using var pageLifetime = CancellationTokenSource.CreateLinkedTokenSource(token, diagnostics.Faulted);
                if (profile.RecordTrace) await diagnostics.StartTraceAsync(pageLifetime.Token).ConfigureAwait(false);
                if (debug is { Blank: false } && task.Payload.TryGetProperty("url", out var address)
                    && address.ValueKind == JsonValueKind.String && address.GetString() == DebugSample.Address)
                {
                    session.Report("阶段", "使用内置表单，无需启动接口服务");
                    await context.RouteAsync(DebugSample.Address, route => route.FulfillAsync(new()
                    {
                        Status = 200, ContentType = "text/html; charset=utf-8", Body = DebugSample.Html
                    })).WaitAsync(pageLifetime.Token).ConfigureAwait(false);
                }
                var page = await context.NewPageAsync().WaitAsync(pageLifetime.Token).ConfigureAwait(false);
                if (debug != null) Volatile.Write(ref worker.Owner._debugPage, diagnostics);
                session.Stage("浏览器已就绪");
                if (debug?.Blank != true)
                    await worker.Execution.ExecuteAsync(page, task, profile, session.Stage,
                        message => session.Report("结果", message), pageLifetime.Token).ConfigureAwait(false);
                pageLifetime.Token.ThrowIfCancellationRequested();
                session.Report("结果", debug?.Blank == true ? "已打开空白页" : "页面流程已完成");
                if (debug?.KeepOpen == true)
                {
                    // Waiting for manual inspection is outside the page operation budget.
                    lifetime.CancelAfter(Timeout.Infinite);
                    session.Stage("等待关闭");
                    await diagnostics.Closed.WaitAsync(stopped.Token).ConfigureAwait(false);
                }
                stopped.Token.ThrowIfCancellationRequested();
                if (diagnostics.Failure is { } fault) throw new PlaywrightException(fault);
                session.Update(s => s with { Status = "已完成", Detail = "执行成功" });
            }
            catch (Exception ex)
            {
                closeBrowser = true;
                bool canceled = stopped.IsCancellationRequested;
                string reason = canceled ? "收到停止请求" : lifetime.IsCancellationRequested ? "单次执行超过时限" :
                    diagnostics?.Failure ?? DescribeFailure(ex, session.State.Stage);
                session.Update(s => s with { Status = canceled ? "已停止" : "失败", Detail = reason });
                session.Report(canceled ? "阶段" : "错误", reason);
                if (!canceled && profile.CaptureOnFailure && diagnostics != null)
                {
                    try { await diagnostics.CaptureAsync(stopped.Token).ConfigureAwait(false); }
                    catch (Exception) { session.Report("错误", "当前页面无法截图"); }
                }
                if (canceled) throw new OperationCanceledException(stopped.Token);
                if (lifetime.IsCancellationRequested) throw new TimeoutException(reason);
                if (ex is OperationCanceledException && diagnostics?.Failure != null) throw new PlaywrightException(reason);
                throw;
            }
            finally
            {
                if (debug != null) Volatile.Write(ref worker.Owner._debugPage, null);
                if (diagnostics != null)
                {
                    await diagnostics.StopTraceAsync().ConfigureAwait(false);
                    diagnostics.Dispose();
                }
                var closed = context == null || await worker.CloseAsync(() => context.CloseAsync()).ConfigureAwait(false);
                if (closeBrowser || !closed) closed &= await CloseBrowserAsync().ConfigureAwait(false);
                session.Update(s => s with { Ended = DateTimeOffset.Now, Cleanup = !closed ? "清理异常，已释放驱动" :
                    closeBrowser ? "浏览器已关闭" : "上下文已关闭，复用浏览器" });
            }
        }

        private static string DescribeFailure(Exception ex, string stage) => ex switch
        {
            FileNotFoundException => "找不到 Chromium，请检查浏览器设置",
            WorkflowAssertionException => $"{stage} · 断言未通过",
            TimeoutException => $"{stage} · 超时",
            InvalidDataException => $"{stage} · 参数无效",
            PlaywrightException when ex.Message.Contains("Executable doesn't exist", StringComparison.OrdinalIgnoreCase) =>
                "未找到默认内核，请在设置中选择已安装的浏览器",
            PlaywrightException when ex.Message.Contains("ERR_PROXY", StringComparison.OrdinalIgnoreCase) => "代理连接异常",
            PlaywrightException when ex.Message.Contains("ERR_NAME_NOT_RESOLVED", StringComparison.OrdinalIgnoreCase) => "域名解析失败",
            PlaywrightException when ex.Message.StartsWith("Navigation failed with status ", StringComparison.Ordinal) => ex.Message,
            PlaywrightException => $"{stage} · 浏览器操作失败",
            _ => $"{stage} · {ex.GetType().Name}"
        };

        public async ValueTask DisposeAsync() => await CloseBrowserAsync().ConfigureAwait(false);

        private async Task<bool> CloseBrowserAsync()
        {
            var browser = _browser;
            _browser = null;
            return browser?.IsConnected != true || await worker.CloseAsync(() => browser.CloseAsync()).ConfigureAwait(false);
        }
    }
}
