using System.Text.Json;
using AutoMan.Core.Http;

namespace AutoMan.Core.DeviceManagement;

internal static class DeviceRequest
{
    public static string? ReadType(JsonElement client)
    {
        var value = client.ValueKind switch
        {
            JsonValueKind.String => client.GetString(),
            JsonValueKind.Number => client.GetRawText(),
            _ => null
        };
        var code = value?.Split('|', 2)[0].Trim();
        return code switch
        {
            "1" => "android",
            "4" => "ios",
            _ => null
        };
    }

    public static Uri? ResolveUri(string url, string? deviceType)
    {
        if (string.IsNullOrEmpty(url)) return null;
        var uri = new Uri(url);
        if (uri.AbsolutePath != "/api/getdev.php") return uri;
        return deviceType is null ? null : RequestQuery.Apply(uri, new Dictionary<string, string> { ["type"] = deviceType });
    }
}
