using System.Globalization;
using System.IO;
using System.Text.Json;
using AutoMan.Core;
using AutoMan.Desktop.Browser;
using AutoMan.Desktop.Workflows;
using Microsoft.Playwright;

namespace AutoMan.Desktop.Services;

public class ChromiumTaskExecution
{
    private const int MaxDwellSeconds = (int)((uint.MaxValue - 1) / 1000);

    public virtual void ConfigureBrowserLaunch(TaskItem task, BrowserTypeLaunchOptions options) =>
        ConfigureBrowserLaunch(task, options, new BrowserOptions(), 1);

    public virtual void ConfigureBrowserLaunch(TaskItem task, BrowserTypeLaunchOptions options,
        BrowserOptions settings, int consumerId)
    {
        options.Headless ??= false;
        options.Timeout = settings.LaunchTimeoutSeconds * 1000;
        var display = BrowserDisplay.Resolve(task.Context?.Device, settings);
        options.Args = display.WindowArguments(settings.TileWindows, consumerId);
    }

    public virtual void ConfigureBrowserContext(TaskItem task, BrowserNewContextOptions options) =>
        ConfigureBrowserContext(task, options, new BrowserOptions());

    public virtual void ConfigureBrowserContext(TaskItem task, BrowserNewContextOptions options, BrowserOptions settings)
    {
        var display = BrowserDisplay.Resolve(task.Context?.Device, settings);
        options.HasTouch = options.IsMobile = settings.Mobile;
        options.ViewportSize = new() { Width = display.Width, Height = display.Height };
        options.ScreenSize = new() { Width = display.Width, Height = display.Height };
        options.DeviceScaleFactor = display.Scale;
        options.AcceptDownloads = false;
    }

    // Override this factory to select an application-specific workflow by task.Type.
    // Each execution gets its own instance, including its own popup stack.
    protected virtual IPageWorkflow CreateWorkflow(TaskItem task) => new StepWorkflow(task.Payload);

    public Task ExecuteAsync(IPage page, TaskItem task, CancellationToken cancellationToken) =>
        ExecuteAsync(page, task, new BrowserOptions(), _ => { }, _ => { }, cancellationToken);

    public async Task ExecuteAsync(IPage page, TaskItem task, BrowserOptions settings,
        Action<string> stage, Action<string> output, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        stage("校验任务");
        var targetUrl = GetTargetUrl(task.Payload);
        var dwellTime = GetDwellTime(task.Payload);
        var workflow = CreateWorkflow(task);
        stage("打开页面");
        var response = await page.GotoAsync(targetUrl.AbsoluteUri, new()
        {
            Timeout = settings.NavigationTimeoutSeconds * 1000,
            WaitUntil = WaitUntilState.DOMContentLoaded
        }).WaitAsync(cancellationToken).ConfigureAwait(false);

        if (response is null || !response.Ok)
            throw new PlaywrightException($"Navigation failed with status {response?.Status}.");

        if (settings.AfterLoadDelayMs > 0)
        {
            stage("等待页面初始化");
            await Task.Delay(settings.AfterLoadDelayMs, cancellationToken).ConfigureAwait(false);
        }
        var active = await workflow.ExecuteAsync(page, task, settings, stage, output, cancellationToken).ConfigureAwait(false);
        if (dwellTime > TimeSpan.Zero)
        {
            stage("页面停留");
            await Task.Delay(dwellTime, cancellationToken).ConfigureAwait(false);
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (active.IsClosed)
            throw new PlaywrightException("The page closed before the task finished.");
    }

    private static TimeSpan GetDwellTime(JsonElement payload)
    {
        foreach (var field in payload.EnumerateObject())
        {
            if (field.Name.Equals("sleep", StringComparison.OrdinalIgnoreCase))
                return ParseDwellTime(field.Value);
        }

        return TimeSpan.Zero;
    }

    private static TimeSpan ParseDwellTime(JsonElement value)
    {
        var text = value.ValueKind switch
        {
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Null => "",
            _ => null
        };
        if (text is not null)
        {
            if (string.IsNullOrWhiteSpace(text)) return TimeSpan.Zero;

            var bounds = text.Split('-', 2, StringSplitOptions.TrimEntries);
            if (TryParseSeconds(bounds[0], out var minimum))
            {
                if (bounds.Length == 1) return TimeSpan.FromSeconds(minimum);
                if (TryParseSeconds(bounds[1], out var maximum) && maximum >= minimum)
                    return TimeSpan.FromSeconds(Random.Shared.Next(minimum, maximum + 1));
            }
        }

        throw new InvalidDataException("Task sleep must be a nonnegative number of whole seconds or a range in ascending order.");
    }

    private static bool TryParseSeconds(string value, out int seconds) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out seconds) && seconds <= MaxDwellSeconds;

    private static Uri GetTargetUrl(JsonElement payload)
    {
        if (payload.ValueKind == JsonValueKind.Object)
        {
            foreach (var field in payload.EnumerateObject())
            {
                if (field.Name.Equals("url", StringComparison.OrdinalIgnoreCase) &&
                    field.Value.ValueKind == JsonValueKind.String &&
                    Uri.TryCreate(field.Value.GetString(), UriKind.Absolute, out var url) &&
                    url.Scheme is "http" or "https" &&
                    !string.IsNullOrEmpty(url.Host))
                    return url;
            }
        }

        throw new InvalidDataException("Task payload must contain an absolute HTTP or HTTPS url.");
    }
}
