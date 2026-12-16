using System.IO;
using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace AutoMan.Desktop.Browser;

/// <summary>Per-context events are detached before teardown so a normal close is not a crash.</summary>
internal sealed class PageDiagnostics : IDisposable
{
    private readonly BrowserSession _session;
    private readonly IBrowserContext _context;
    private readonly IBrowser _browser;
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _fault = new();
    private bool _tracing;
    private bool _disposed;
    private int _events;
    private volatile IPage? _page;
    public string? Failure { get; private set; }
    public CancellationToken Faulted => _fault.Token;
    public Task Closed => _closed.Task;

    public PageDiagnostics(BrowserSession session, IBrowserContext context, IBrowser browser)
    {
        _session = session;
        _context = context;
        _browser = browser;
        context.Page += Attach;
        context.Dialog += Dismiss;
        browser.Disconnected += Disconnected;
        if (!session.Debug) return;
        if (browser.Version.StartsWith("125.", StringComparison.Ordinal))
            Emit("阶段", "部分定制版 Chromium 125 可能不提供控制台事件。需要时可在设置中切换内核。");
        context.Console += (_, msg) => Emit("控制台", $"{msg.Type} · {Redact(msg.Text)}");
        context.Response += (_, res) => Emit("网络", $"{res.Status}  {res.Request.Method}  {Host(res.Url)} · {res.Request.ResourceType}");
        context.RequestFailed += (_, req) => Emit("网络", $"请求失败  {req.Method}  {Host(req.Url)}");
    }

    private static readonly Regex Sensitive = new(
        @"(?i)(authorization|bearer|cookie|pass(word|wd)?|token|secret|api[-_]?key|://|@)",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));

    private static string Redact(string value)
    {
        var text = value[..Math.Min(300, value.Length)];
        try { return Sensitive.IsMatch(text) ? "已省略可能含敏感信息的内容" : text; }
        catch (RegexMatchTimeoutException) { return "已省略内容"; }
    }

    private void Emit(string category, string text)
    {
        if (_disposed) return;
        var count = Interlocked.Increment(ref _events);
        if (count <= 1500) _session.Report(category, text);
        if (count == 1501) _session.Report("阶段", "已达到本次调试的页面事件显示上限。");
    }

    private static string Host(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Scheme is "http" or "https" ? uri.Host : "本地页面";

    private void Attach(object? sender, IPage page)
    {
        _page = page;
        page.FrameNavigated += (_, frame) =>
        {
            if (frame == page.MainFrame && !_disposed)
            {
                _page = page;
                _session.Update(s => s with { Host = Host(frame.Url) });
            }
        };
        page.Crash += (_, _) => Fail("页面崩溃");
        page.Close += (_, _) =>
        {
            if (_disposed) return;
            _page = _context.Pages.LastOrDefault(p => !p.IsClosed && p != page);
            if (_page is null) _closed.TrySetResult();
        };
        if (!_session.Debug) return;
        page.PageError += (_, error) => Emit("错误", $"页面脚本 · {Redact(error)}");
        page.Download += (_, _) => Emit("网络", "检测到下载请求");
    }

    private void Disconnected(object? sender, IBrowser browser) => Fail("浏览器连接断开");

    private void Fail(string reason)
    {
        if (_disposed || Failure != null) return;
        Failure = reason;
        _closed.TrySetResult();
        try { _ = _fault.CancelAsync(); }
        catch (ObjectDisposedException) { }
    }

    private async void Dismiss(object? sender, IDialog dialog)
    {
        try
        {
            await dialog.DismissAsync().ConfigureAwait(false);
            Emit("阶段", $"已关闭 {dialog.Type} 对话框");
        }
        catch (Exception) { Emit("错误", "对话框已关闭或页面已离开"); }
    }

    public async Task<string> CaptureAsync(CancellationToken token)
    {
        var page = _page;
        if (page is null || page.IsClosed || _disposed) throw new InvalidOperationException("没有可截图的页面。");
        Directory.CreateDirectory(BrowserRuntime.DirectoryPath);
        var path = Path.Combine(BrowserRuntime.DirectoryPath, $"{_session.State.Id:N}_{Guid.NewGuid():N}.png");
        var bytes = await page.ScreenshotAsync(new() { Timeout = 4000, Scale = ScreenshotScale.Css })
            .WaitAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
        await File.WriteAllBytesAsync(path, bytes, token).ConfigureAwait(false);
        _session.Update(s => s with { Screenshot = path });
        _session.Report("文件", path);
        return path;
    }

    public async Task StartTraceAsync(CancellationToken token)
    {
        try
        {
            await _context.Tracing.StartAsync(new() { Screenshots = true, Snapshots = true, Sources = false })
                .WaitAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
            _tracing = true;
        }
        catch (Exception) when (!token.IsCancellationRequested) { _session.Report("错误", "Trace 启动失败"); }
    }

    public async Task StopTraceAsync()
    {
        if (!_tracing) return;
        try
        {
            Directory.CreateDirectory(BrowserRuntime.DirectoryPath);
            var path = Path.Combine(BrowserRuntime.DirectoryPath, $"{_session.State.Id:N}.zip");
            await _context.Tracing.StopAsync(new() { Path = path }).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            _session.Update(s => s with { Trace = path });
            _session.Report("文件", path);
        }
        catch (Exception) { _session.Report("错误", "Trace 未能保存"); }
    }

    public void Dispose()
    {
        _disposed = true;
        _browser.Disconnected -= Disconnected;
        _context.Page -= Attach;
        _context.Dialog -= Dismiss;
        _fault.Dispose();
    }
}
