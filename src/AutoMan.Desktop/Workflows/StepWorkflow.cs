using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using AutoMan.Core;
using AutoMan.Desktop.Browser;
using Microsoft.Playwright;

namespace AutoMan.Desktop.Workflows;

/// <summary>Only the declared operations are allowed. Validate the entire plan before navigating.</summary>
public sealed class StepWorkflow : IPageWorkflow
{
    private enum Operation { Wait, Fill, Click, Text, AssertText, AssertVisible, AssertUrl, Popup, Download, Back, ClosePage }

    private sealed record Step
    {
        public required Operation Action { get; init; }
        public string? Selector { get; init; }
        public string? Frame { get; init; }
        public string? Value { get; init; }
        public int? TimeoutMs { get; init; }

        public string Label => Action switch
        {
            Operation.Wait => "等待元素",
            Operation.Fill => "填写表单",
            Operation.Click => "点击元素",
            Operation.Text => "读取文本",
            Operation.AssertText => "断言文本",
            Operation.AssertVisible => "断言可见",
            Operation.AssertUrl => "断言地址",
            Operation.Popup => "打开新页",
            Operation.Download => "识别下载",
            Operation.Back => "返回上一页",
            Operation.ClosePage => "关闭新页",
            _ => throw new InvalidDataException("不支持的操作。")
        };

        public void Validate(int index)
        {
            var element = Action is not (Operation.AssertUrl or Operation.Back or Operation.ClosePage);
            if (element && string.IsNullOrWhiteSpace(Selector) || !element && (Selector != null || Frame != null))
                throw new InvalidDataException($"步骤 {index} 的 selector 或 frame 不适用于该操作。");
            if (Frame is not null && string.IsNullOrWhiteSpace(Frame))
                throw new InvalidDataException($"步骤 {index} 的 frame 不能为空。");
            if (Action == Operation.Fill && Value == null ||
                Action is Operation.AssertText or Operation.AssertUrl && string.IsNullOrEmpty(Value))
                throw new InvalidDataException($"步骤 {index} 需要 value 字符串。");
            if (TimeoutMs is < 1 or > 86400000)
                throw new InvalidDataException($"步骤 {index} 的 timeoutMs 应为 1–86400000 毫秒。");
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter<Operation>(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };
    private readonly Step[] _steps = [];

    public StepWorkflow(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object) throw new InvalidDataException("任务参数须为 JSON 对象。");
        foreach (var field in payload.EnumerateObject())
        {
            if (!field.Name.Equals("steps", StringComparison.OrdinalIgnoreCase)) continue;
            if (field.Value.ValueKind != JsonValueKind.Array || field.Value.GetArrayLength() > 100)
                throw new InvalidDataException("steps 应为数组，最多支持 100 步。");
            _steps = new Step[field.Value.GetArrayLength()];
            var openPopups = 0;
            for (var i = 0; i < _steps.Length; i++)
            {
                try
                {
                    _steps[i] = field.Value[i].Deserialize<Step>(JsonOptions) ?? throw new JsonException();
                }
                catch (JsonException)
                {
                    throw new InvalidDataException($"步骤 {i + 1} 的 action 或参数格式无效。");
                }
                _steps[i].Validate(i + 1);
                if (_steps[i].Action == Operation.Popup) openPopups++;
                if (_steps[i].Action == Operation.ClosePage)
                {
                    if (openPopups == 0) throw new InvalidDataException($"步骤 {i + 1} 没有可关闭的新页。");
                    openPopups--;
                }
            }
            break;
        }
    }

    public async Task<IPage> ExecuteAsync(IPage page, TaskItem task, BrowserOptions settings,
        Action<string> stage, Action<string> output, CancellationToken cancellationToken)
    {
        var parents = new Stack<IPage>();
        for (var i = 0; i < _steps.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var step = _steps[i];
            var label = $"步骤 {i + 1}/{_steps.Length} · {step.Label}";
            stage(label);
            var timeout = step.TimeoutMs ?? settings.ActionTimeoutSeconds * 1000;
            ILocator Target() => step.Frame is null ? page.Locator(step.Selector!) :
                page.FrameLocator(step.Frame).Locator(step.Selector!);
            Task Click() => Target().ClickAsync(new() { Timeout = timeout });
            try
            {
                switch (step.Action)
                {
                    case Operation.Wait:
                    case Operation.AssertVisible:
                        await Target().WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = timeout })
                            .WaitAsync(cancellationToken).ConfigureAwait(false);
                        break;
                    case Operation.Fill:
                        await Target().FillAsync(step.Value!, new() { Timeout = timeout })
                            .WaitAsync(cancellationToken).ConfigureAwait(false);
                        break;
                    case Operation.Click:
                        await Click().WaitAsync(cancellationToken).ConfigureAwait(false);
                        break;
                    case Operation.Text:
                        var value = await Target().InnerTextAsync(new() { Timeout = timeout })
                            .WaitAsync(cancellationToken).ConfigureAwait(false);
                        output(value.Length <= 512 ? value : value[..512] + "…");
                        break;
                    case Operation.AssertText:
                        await Target().Filter(new() { HasTextString = step.Value })
                            .WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = timeout })
                            .WaitAsync(cancellationToken).ConfigureAwait(false);
                        break;
                    case Operation.AssertUrl:
                        await page.WaitForURLAsync(url => url.Contains(step.Value!, StringComparison.Ordinal),
                                new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = timeout })
                            .WaitAsync(cancellationToken).ConfigureAwait(false);
                        break;
                    case Operation.Popup:
                        var start = Stopwatch.GetTimestamp();
                        var popup = await page.RunAndWaitForPopupAsync(Click, new() { Timeout = timeout })
                            .WaitAsync(cancellationToken).ConfigureAwait(false);
                        var remaining = Math.Max(1, timeout - Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                        await popup.WaitForLoadStateAsync(LoadState.DOMContentLoaded, new() { Timeout = (float)remaining })
                            .WaitAsync(cancellationToken).ConfigureAwait(false);
                        parents.Push(page);
                        page = popup;
                        break;
                    case Operation.ClosePage:
                        await page.CloseAsync().WaitAsync(TimeSpan.FromMilliseconds(timeout), cancellationToken).ConfigureAwait(false);
                        page = parents.Pop();
                        break;
                    case Operation.Download:
                        // The context rejects file persistence. Only the download event is required.
                        await page.RunAndWaitForDownloadAsync(Click, new() { Timeout = timeout })
                            .WaitAsync(cancellationToken).ConfigureAwait(false);
                        output("已检测到下载，未保存文件。");
                        break;
                    case Operation.Back:
                        var previous = page.Url;
                        var response = await page.GoBackAsync(new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = timeout })
                            .WaitAsync(cancellationToken).ConfigureAwait(false);
                        if (response is { Ok: false } || (response is null && previous == page.Url))
                            throw new PlaywrightException("未能返回上一页。");
                        break;
                }
            }
            catch (TimeoutException) when (step.Action is Operation.AssertText or Operation.AssertVisible or Operation.AssertUrl)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new WorkflowAssertionException($"{label} 未通过。");
            }
        }
        return page;
    }
}
