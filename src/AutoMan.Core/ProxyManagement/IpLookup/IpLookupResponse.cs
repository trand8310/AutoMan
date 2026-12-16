using System.Net;
using System.Text.Json;

namespace AutoMan.Core.ProxyManagement;

internal static class IpLookupResponse
{
    public static ProxyIpDetails? Parse(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return Read(document.RootElement);
        }
        catch (JsonException)
        {
            return ParseAddress(body) is { } address ? new ProxyIpDetails(null, null) { Ip = address } : null;
        }
    }

    public static string? ParseAddress(string? text)
    {
        var address = text?.Trim();
        return address is not null && address.AsSpan().IndexOfAny('.', ':') >= 0 &&
            IPAddress.TryParse(address, out var ip) && !ip.Equals(IPAddress.Any) && !ip.Equals(IPAddress.IPv6Any)
            ? ip.ToString() : null;
    }

    private static ProxyIpDetails? Read(JsonElement value, string? inheritedIp = null)
    {
        if (value.ValueKind == JsonValueKind.String)
            return ParseAddress(value.GetString()) is { } address ? new ProxyIpDetails(null, null) { Ip = address } : null;
        if (value.ValueKind != JsonValueKind.Object || IsFailure(value)) return null;

        var ip = ParseAddress(Text(value, "ip", "query", "cip", "ipAddress", "ip_address", "origin"));
        var nested = Read(Field(value, "data", "result", "ipinfo"), ip ?? inheritedIp);
        var geo = Field(value, "geo", "location");
        if (ip is not null && nested?.Ip != ip) nested = null;
        ip ??= nested?.Ip ?? inheritedIp;
        if (ip is null) return null;

        return new ProxyIpDetails(Text(value, "isp", "net", "network", "operator") ?? nested?.Network, null)
        {
            Ip = ip,
            Country = Text(value, "country", "country_name", "countryName", "countryCode")
                ?? Text(geo, "country", "country_name", "countryCode") ?? nested?.Country,
            Region = Text(value, "regionName", "region", "province") ?? Text(geo, "region", "province") ?? nested?.Region,
            City = Text(value, "city") ?? Text(geo, "city") ?? nested?.City,
            Location = Text(value, "cname", "location", "address", "addr") ?? nested?.Location,
            Organization = Text(value, "org", "organization", "as_name") ?? nested?.Organization
        };
    }

    private static bool IsFailure(JsonElement value)
    {
        if (Field(value, "success").ValueKind == JsonValueKind.False ||
            Field(value, "status").ValueKind == JsonValueKind.False) return true;
        return Text(value, "status")?.ToLowerInvariant() is "fail" or "failed" or "error";
    }

    private static string? Text(JsonElement value, params string[] keys)
    {
        foreach (var key in keys)
        {
            var field = Field(value, key);
            if (field.ValueKind == JsonValueKind.String && field.GetString()?.Trim() is { Length: > 0 } text)
                return text;
        }
        return null;
    }

    private static JsonElement Field(JsonElement value, params string[] keys)
    {
        if (value.ValueKind == JsonValueKind.Object)
            foreach (var key in keys)
                foreach (var property in value.EnumerateObject())
                    if (property.Name.Equals(key, StringComparison.OrdinalIgnoreCase)) return property.Value;
        return default;
    }
}
