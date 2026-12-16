using System.IO;
using System.Text.Json;
using AutoMan.Core;

namespace AutoMan.Desktop.Browser;

public interface IBrowserDebugService
{
    Task RunAsync(DebugRequest request, Action<DebugEvent> report, CancellationToken token);
    Task<string> CaptureAsync(CancellationToken token);
}

public sealed record DebugEvent(string Category, string Message);

public sealed record DebugRequest(TaskItem Task, BrowserOptions Options, bool Headless, bool KeepOpen, bool Blank)
{
    // A debug input can supply page data, never proxy credentials, execution endpoints or callbacks.
    public static TaskItem ParseTask(string? url, string? json)
    {
        if (string.IsNullOrWhiteSpace(url) && string.IsNullOrWhiteSpace(json))
            throw new InvalidDataException("请输入测试地址或任务 JSON。");
        if (json?.Length > 262144) throw new InvalidDataException("任务 JSON 不能超过 256K 个字符。");
        try
        {
            var root = string.IsNullOrWhiteSpace(json) ? JsonSerializer.SerializeToElement(new { }) : JsonSerializer.Deserialize<JsonElement>(json);
            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("任务 JSON 需要是一个对象。");
            var payload = root.TryGetProperty("payload", out var inner) ? inner : root;
            if (payload.ValueKind != JsonValueKind.Object) throw new InvalidDataException("payload 需要是一个对象。");
            var fields = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            foreach (var field in payload.EnumerateObject()) fields[field.Name] = field.Value;
            if (!string.IsNullOrWhiteSpace(url)) fields["url"] = JsonSerializer.SerializeToElement(url.Trim());
            if (!fields.TryGetValue("url", out var value) || value.ValueKind != JsonValueKind.String ||
                !Uri.TryCreate(value.GetString(), UriKind.Absolute, out var target) ||
                target.Scheme is not ("http" or "https") || string.IsNullOrEmpty(target.Host) || target.UserInfo.Length != 0)
                throw new InvalidDataException("请提供不含登录信息的完整 HTTP 或 HTTPS 地址。");
            var type = root.TryGetProperty("type", out var kind) && kind.ValueKind == JsonValueKind.String ? kind.GetString() : null;
            return new TaskItem("debug", type ?? "debug", JsonSerializer.SerializeToElement(fields));
        }
        catch (JsonException) { throw new InvalidDataException("任务 JSON 格式错误，请检查引号、逗号和括号。"); }
    }
}
