using System.Globalization;
using System.IO;
using System.Text.Json;
using AutoMan.Core;
using Microsoft.Playwright;

namespace AutoMan.Desktop.Services;

public class ChromiumTaskExecution
{
    private const int MaxDwellSeconds = (int)((uint.MaxValue - 1) / 1000);

    // Chromium 首次启动或恢复重启时调用。可读取 task.Payload、task.Context?.Device 和 task.Context?.Ip。
    public virtual void ConfigureBrowserLaunch(TaskItem task, BrowserTypeLaunchOptions options)
    {
        options.Headless = false;
        options.Args =
        [
            "--no-first-run",
            "--no-default-browser-check",
            "--max-touch-points=5",
            "--touch-events=enabled",
            "--window-position=0,0",
            "--window-size=412,915",
            //"--device-pixel-ratio=2.625",
            //"--screen-size=412,915",
            //"--screen-avail-size=412,829",
            "--screen-color-depth=24",
            //"--force-device-scale-factor=1",
            "--user-agent=Mozilla/5.0 (Linux; U; Android 16; zh-cn; 23117RK66C Build/BP2A.250605.031.A3) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/135.0.7049.79 Mobile Safari/537.36 XiaoMi/MiuiBrowser/20.30.1041104",
            "--platform=Android",
            "--platform-version=16.0.0",
            "--full-version=135.0.7049.79",
            "--make=xiaomi",
            "--brand=XiaoMiBrowser",
            "--incognito",
            "--enable-incognito-themes",
        ];
    }

    // 每次 UV 建立独立浏览器上下文前调用，使用本次 UV 的设备和 IP 接口结果。
    public virtual void ConfigureBrowserContext(TaskItem task, BrowserNewContextOptions options)
    {
        options.HasTouch = true;
        options.IsMobile = true;
        options.ViewportSize = new() { Width = 412, Height = 915 };
        options.ScreenSize = new() { Width = 412, Height = 915 };
        options.DeviceScaleFactor = 2.625f;


        // 在这里根据接口字段设置 UserAgent、ViewportSize、Proxy 等选项。
    }

    // Edit this method to add the page actions and success checks for your tasks.
    public async Task ExecuteAsync(IPage page, TaskItem task, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var targetUrl = GetTargetUrl(task.Payload);
        var dwellTime = GetDwellTime(task.Payload);
        var response = await page.GotoAsync(targetUrl.AbsoluteUri, new()
        {
            WaitUntil = WaitUntilState.DOMContentLoaded
        }).ConfigureAwait(false);

        if (response is null || !response.Ok)
            throw new PlaywrightException($"Navigation failed with status {response?.Status}.");

        await Task.Delay(dwellTime, cancellationToken).ConfigureAwait(false);
        if (page.IsClosed)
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
