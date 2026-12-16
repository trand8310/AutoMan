using AutoMan.Core.Http;

namespace AutoMan.Core.ProxyManagement.Providers;

internal sealed class IpzanProxyProvider : ProxyProvider
{
    private static readonly IReadOnlyDictionary<string, string> JsonQuery = new Dictionary<string, string>
    {
        ["format"] = "json"
    };

    private static readonly IReadOnlyDictionary<string, string> RealIpQuery = new Dictionary<string, string>
    {
        ["realIp"] = "1"
    };

    public override bool Matches(Uri uri) =>
        uri.IdnHost.Equals("service.ipzan.com", StringComparison.OrdinalIgnoreCase) && uri.AbsolutePath == "/core-extract";

    public override Uri PrepareRequest(Uri uri, ProxyProviderRule? rule, bool realIp, bool details) =>
        realIp || details
            ? RequestQuery.Apply(uri, rule?.JsonQuery, realIp ? rule?.RealIpQuery : null, JsonQuery, realIp ? RealIpQuery : null)
            : uri;

    public override ProxyEndpoint? Parse(string response, ProxyProviderRule? rule, bool realIp, bool details) =>
        ProxyResponseParser.Parse(response, rule, realIp, details, preferJson: realIp || details);
}

