using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace AutoMan.Core.ProxyManagement;

internal static class ProxyResponseParser
{
    private static readonly char[] TextSeparators = ['\r', '\n', ',', ';'];
    private static readonly string[] WrapperNames = ["data", "proxy", "proxies", "list", "result", "records", "ips"];

    public static ProxyEndpoint? Parse(string response, ProxyProviderRule? rule, bool realIp, bool details, bool preferJson)
    {
        if (!preferJson && rule?.Format == ProxyResponseFormat.Text) return ReadText(response, rule.DefaultScheme);

        try
        {
            using var document = JsonDocument.Parse(response);
            var root = document.RootElement;
            if (rule?.SuccessPath is { } successPath)
            {
                var status = ReadPath(root, successPath);
                if (status.ValueKind == JsonValueKind.Undefined || !JsonElement.DeepEquals(status, rule.SuccessValue))
                    return null;
            }
            else if (ReadProperty(root, "success").ValueKind == JsonValueKind.False)
                return null;

            return ReadJson(rule?.DataPath is { } path ? ReadPath(root, path) : root, rule, realIp, details);
        }
        catch (JsonException)
        {
            return rule?.Format == ProxyResponseFormat.Json || rule?.DataPath is not null || rule?.SuccessPath is not null
                ? null : ReadText(response, rule?.DefaultScheme);
        }
    }

    private static ProxyEndpoint? ReadJson(JsonElement value, ProxyProviderRule? rule, bool realIp, bool details)
    {
        if (value.ValueKind == JsonValueKind.String) return ReadText(value.GetString()!, rule?.DefaultScheme);
        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in value.EnumerateArray())
                if (ReadJson(entry, rule, realIp, details) is { } proxy) return proxy;
            return null;
        }

        if (value.ValueKind != JsonValueKind.Object || ReadProperty(value, "success").ValueKind == JsonValueKind.False)
            return null;

        var port = ReadField(value, rule?.PortField, "port");
        var portText = port.ValueKind == JsonValueKind.Number ? port.GetRawText() : ReadString(port);
        if (port.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) && portText is null)
            return null;

        var proxyEndpoint = ReadEndpoint(
            ReadString(ReadField(value, rule?.AddressField, "server", "proxy", "address", "ip", "host")),
            portText,
            ReadString(ReadField(value, rule?.SchemeField, "scheme", "protocol")) ?? rule?.DefaultScheme,
            ReadString(ReadField(value, rule?.UsernameField, "username", "user")),
            ReadString(ReadField(value, rule?.PasswordField, "password", "pass")));
        if (proxyEndpoint is not null)
            return proxyEndpoint with
            {
                RealIp = realIp ? IpLookupResponse.ParseAddress(ReadString(ReadField(value, rule?.RealIpField, "real_ip", "realIp"))) : null,
                Details = details ? ReadDetails(value, rule) : null
            };

        foreach (var wrapper in WrapperNames)
            if (ReadJson(ReadProperty(value, wrapper), rule, realIp, details) is { } proxy) return proxy;
        return null;
    }

    private static ProxyIpDetails? ReadDetails(JsonElement value, ProxyProviderRule? rule)
    {
        var network = ReadString(ReadField(value, rule?.NetworkField, "net", "network", "isp"))?.Trim();
        if (network?.Length == 0) network = null;
        var expiry = ReadField(value, rule?.ExpiresAtField, "expired", "expiresAt", "expires_at", "expiresAtUnixMs");
        var expiresAt = ReadExpiry(expiry);
        return network is null && expiresAt is null ? null : new ProxyIpDetails(network, expiresAt);
    }

    private static DateTimeOffset? ReadExpiry(JsonElement value)
    {
        var text = value.ValueKind == JsonValueKind.Number ? value.GetRawText() : ReadString(value);
        if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var timestamp))
            return timestamp is >= 0 and <= 253402300799999
                ? DateTimeOffset.FromUnixTimeMilliseconds(timestamp) : null;
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date) ? date : null;
    }

    private static ProxyEndpoint? ReadText(string value, string? scheme)
    {
        // A single proxy URL may include a comma or semicolon in its user info.
        if (value.AsSpan().Trim().IndexOfAny('\r', '\n') < 0 && ReadEndpoint(value, scheme: scheme) is { } single)
            return single;

        foreach (var entry in value.Split(TextSeparators, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            if (ReadEndpoint(entry, scheme: scheme) is { } proxy) return proxy;
        return null;
    }

    private static ProxyEndpoint? ReadEndpoint(
        string? address, string? portText = null, string? scheme = null, string? username = null, string? password = null)
    {
        if (string.IsNullOrWhiteSpace(address)) return null;
        address = address.Trim();
        var hasScheme = address.Contains("://", StringComparison.Ordinal);
        if (!hasScheme && portText is not null && IPAddress.TryParse(address, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6)
            address = $"[{address}]";

        // The placeholder scheme leaves Port at -1 for a bare host with no port.
        if (!Uri.TryCreate(hasScheme ? address : $"proxy://{address}", UriKind.Absolute, out var endpoint) ||
            endpoint.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6) ||
            endpoint.AbsolutePath is not ("" or "/") || endpoint.Query.Length > 0 || endpoint.Fragment.Length > 0)
            return null;

        scheme = hasScheme ? endpoint.Scheme : scheme?.Trim().ToLowerInvariant() ?? "http";
        var port = endpoint.Port;
        if (portText is not null && !int.TryParse(portText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out port))
            return null;
        if (scheme is not ("http" or "https" or "socks5") || port is < 1 or > 65535) return null;

        if (endpoint.UserInfo.Length > 0)
        {
            var credentials = endpoint.UserInfo.Split(':', 2);
            username ??= Uri.UnescapeDataString(credentials[0]);
            if (credentials.Length == 2) password ??= Uri.UnescapeDataString(credentials[1]);
        }

        var host = endpoint.HostNameType == UriHostNameType.IPv6 ? endpoint.Host : endpoint.IdnHost;
        return new ProxyEndpoint($"{scheme}://{host}:{port}", username, password);
    }

    private static JsonElement ReadField(JsonElement value, string? path, params string[] aliases)
    {
        if (path is not null) return ReadPath(value, path);
        foreach (var alias in aliases)
        {
            var field = ReadProperty(value, alias);
            if (field.ValueKind is JsonValueKind.String or JsonValueKind.Number) return field;
        }
        return default;
    }

    private static JsonElement ReadPath(JsonElement value, string path)
    {
        foreach (var name in path.Split('.'))
        {
            value = ReadProperty(value, name);
            if (value.ValueKind == JsonValueKind.Undefined) break;
        }
        return value;
    }

    private static JsonElement ReadProperty(JsonElement value, string name)
    {
        if (value.ValueKind == JsonValueKind.Object)
            foreach (var property in value.EnumerateObject())
                if (property.NameEquals(name) || property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                    return property.Value;
        return default;
    }

    private static string? ReadString(JsonElement value) =>
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
