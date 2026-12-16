using AutoMan.Core.Http;

namespace AutoMan.Core.ProxyManagement.Providers;

internal class ProxyProvider
{
    public virtual bool Matches(Uri uri) => true;

    public virtual Uri PrepareRequest(Uri uri, ProxyProviderRule? rule, bool realIp, bool details) =>
        realIp || details ? RequestQuery.Apply(uri, rule?.JsonQuery, realIp ? rule?.RealIpQuery : null) : uri;

    public virtual ProxyEndpoint? Parse(string response, ProxyProviderRule? rule, bool realIp, bool details) =>
        ProxyResponseParser.Parse(response, rule, realIp, details,
            preferJson: (realIp || details) && rule?.JsonQuery is { Count: > 0 });
}

