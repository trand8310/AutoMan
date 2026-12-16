using System.Text.Json;
using System.Text.Json.Serialization;
using AutoMan.Core.ProxyManagement.Providers;

namespace AutoMan.Core.ProxyManagement;

/// <summary>Routes an IP API response by the URL captured for the current task.</summary>
public sealed class ProxyResponseAdapters
{
    public static ProxyResponseAdapters Default { get; } = new(() => []);
    private static readonly ProxyProvider[] Providers = [new IpzanProxyProvider(), new ProxyProvider()];

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter<ProxyResponseFormat>(allowIntegerValues: false) }
    };

    private readonly Lazy<Dictionary<Uri, ProxyProviderRule>> _rules;

    private ProxyResponseAdapters(Func<Dictionary<Uri, ProxyProviderRule>> load) => _rules = new(load);

    /// <summary>Reads optional rules once, on first use. A missing file enables automatic parsing.</summary>
    public static ProxyResponseAdapters FromFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return new(() => LoadRules(path));
    }

    internal Uri GetRequestUri(Uri uri, bool realIp, bool details) =>
        realIp || details ? FindProvider(uri).PrepareRequest(uri, FindRule(uri), realIp, details) : uri;

    public ProxyEndpoint Parse(Uri requestUri, string response, bool realIp = false, bool details = false)
    {
        return FindProvider(requestUri).Parse(response, FindRule(requestUri), realIp, details)
            ?? throw new InvalidDataException("The IP endpoint did not return a usable proxy server.");
    }

    private static ProxyProvider FindProvider(Uri uri) => Providers.First(provider => provider.Matches(uri));

    private ProxyProviderRule? FindRule(Uri requestUri)
    {
        var rules = _rules.Value;
        var endpoint = new UriBuilder(requestUri) { Fragment = "" };
        if (!rules.TryGetValue(endpoint.Uri, out var rule) && endpoint.Query.Length != 0)
        {
            endpoint.Query = "";
            rules.TryGetValue(endpoint.Uri, out rule);
        }

        return rule;
    }

    private static Dictionary<Uri, ProxyProviderRule> LoadRules(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var rules = JsonSerializer.Deserialize<ProxyProviderRule[]>(stream, JsonOptions) ?? throw new JsonException();
            var result = new Dictionary<Uri, ProxyProviderRule>();
            foreach (var rule in rules)
            {
                if (rule is null || !Uri.TryCreate(rule.Url, UriKind.Absolute, out var url) ||
                    url.Scheme is not ("http" or "https") || url.UserInfo.Length != 0 || url.Fragment.Length != 0 ||
                    rule.DefaultScheme is not (null or "http" or "https" or "socks5") ||
                    !HasValidQuery(rule.JsonQuery) || !HasValidQuery(rule.RealIpQuery) ||
                    !HasValidSuccessCheck(rule) || !result.TryAdd(url, rule))
                    throw new JsonException();
            }
            return result;
        }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new ProxyProviderConfigurationException();
        }
    }

    private static bool HasValidQuery(Dictionary<string, string>? parameters) =>
        parameters is null || parameters.All(entry => !string.IsNullOrWhiteSpace(entry.Key) && entry.Value is not null);

    private static bool HasValidSuccessCheck(ProxyProviderRule rule) =>
        rule.SuccessPath is null
            ? rule.SuccessValue.ValueKind == JsonValueKind.Undefined
            : !string.IsNullOrWhiteSpace(rule.SuccessPath) && rule.SuccessValue.ValueKind is
                JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null;
}
