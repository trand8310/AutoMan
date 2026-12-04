using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Playwright;

namespace AutoMan.Desktop.Services;

internal static class ChromiumProxy
{
    public static Proxy FromIpResponse(JsonElement? response) =>
        (response is { } value ? ReadProxy(value) : null)
        ?? throw new InvalidDataException("The IP endpoint did not return a usable proxy server.");

    private static Proxy? ReadProxy(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String)
            return ReadEndpoint(value.GetString());

        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in value.EnumerateArray())
                if (ReadProxy(entry) is { } proxy) return proxy;
            return null;
        }

        if (value.ValueKind != JsonValueKind.Object ||
            FindProperty(value, "success").ValueKind == JsonValueKind.False)
            return null;

        var port = FindProperty(value, "port");
        var proxyPort = port.ValueKind == JsonValueKind.Number ? port.GetRawText() : ReadString(port);
        return ReadEndpoint(
            ReadString(FindProperty(value, "server", "proxy", "address", "ip", "host")),
            proxyPort,
            ReadString(FindProperty(value, "scheme", "protocol")),
            ReadString(FindProperty(value, "username", "user")),
            ReadString(FindProperty(value, "password", "pass")))
            ?? ReadProxy(FindProperty(value, "data", "proxy"));
    }

    private static Proxy? ReadEndpoint(
        string? address, string? portText = null, string? scheme = null, string? username = null, string? password = null)
    {
        if (string.IsNullOrWhiteSpace(address)) return null;
        address = address.Trim();
        var hasScheme = address.Contains("://", StringComparison.Ordinal);
        if (!hasScheme && IPAddress.TryParse(address, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6)
            address = $"[{address}]";

        // The placeholder scheme leaves Port at -1 for a bare IP with no port.
        if (!Uri.TryCreate(hasScheme ? address : $"proxy://{address}", UriKind.Absolute, out var endpoint)
            || endpoint.HostNameType == UriHostNameType.Unknown
            || endpoint.AbsolutePath is not ("" or "/")
            || endpoint.Query.Length > 0 || endpoint.Fragment.Length > 0)
            return null;

        scheme = hasScheme ? endpoint.Scheme : scheme?.Trim().ToLowerInvariant() ?? "http";
        var port = endpoint.Port;
        if (portText is not null && !int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out port))
            return null;
        if (scheme is not ("http" or "https" or "socks5") || port is < 1 or > 65535)
            return null;

        if (endpoint.UserInfo.Length > 0)
        {
            var credentials = endpoint.UserInfo.Split(':', 2);
            username ??= Uri.UnescapeDataString(credentials[0]);
            if (credentials.Length == 2) password ??= Uri.UnescapeDataString(credentials[1]);
        }

        return new Proxy
        {
            Server = new UriBuilder(scheme, endpoint.IdnHost, port).Uri.GetLeftPart(UriPartial.Authority),
            Username = username,
            Password = password
        };
    }

    private static JsonElement FindProperty(JsonElement value, params string[] names)
    {
        foreach (var name in names)
            foreach (var property in value.EnumerateObject())
                if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return property.Value;
        return default;
    }

    private static string? ReadString(JsonElement value) =>
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
