using System.Net;
using System.Net.Http.Headers;

namespace AutoMan.Core.ProxyManagement;

/// <summary>Looks up the client IP observed on the supplied connection route.</summary>
public sealed class IpLookupService : IDisposable
{
    private static readonly Uri[] Endpoints =
    [
        new("http://211.154.24.179:9000/api/dash/ipinfo.php"),
        new("http://117.21.200.221/api/dash/ipinfo.php"),
        new("http://117.21.200.18:9000/api/dash/ipinfo.php"),
        new("https://ipinfo.io/json"),
        new("http://ip-api.com/json/?lang=zh-CN")
    ];

    private readonly Func<ProxyEndpoint?, HttpMessageHandler> _createHandler;
    private readonly Lazy<HttpClient> _directClient;

    public IpLookupService(Func<ProxyEndpoint?, HttpMessageHandler>? createHandler = null)
    {
        _createHandler = createHandler ?? CreateHandler;
        _directClient = new(() => CreateClient(null));
    }

    public async Task<ProxyIpDetails?> LookupAsync(ProxyEndpoint? proxy, bool includeDetails,
        TimeSpan timeout, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var proxiedClient = proxy is null ? null : CreateClient(proxy);
        var client = proxiedClient ?? _directClient.Value;
        using var race = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        race.CancelAfter(timeout);

        var requests = Endpoints.Select(uri => QueryAsync(client, uri, race.Token)).ToList();
        ProxyIpDetails? ipOnly = null;
        try
        {
            while (requests.Count > 0)
            {
                var finished = await Task.WhenAny(requests).WaitAsync(race.Token).ConfigureAwait(false);
                requests.Remove(finished);
                var result = await finished.ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (result is null) continue;
                if (!includeDetails || result.HasLookupDetails) return result;
                ipOnly ??= result;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The lookup budget elapsed. Keep any IP-only response already received.
        }
        finally { race.Cancel(); }

        cancellationToken.ThrowIfCancellationRequested();
        return ipOnly;
    }

    private static async Task<ProxyIpDetails?> QueryAsync(HttpClient client, Uri uri, CancellationToken token)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var response = await client.SendAsync(request, token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            return IpLookupResponse.Parse(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or InvalidOperationException)
        {
            return null;
        }
    }

    private HttpClient CreateClient(ProxyEndpoint? proxy) => new(_createHandler(proxy))
    {
        Timeout = Timeout.InfiniteTimeSpan,
        MaxResponseContentBufferSize = 64 * 1024
    };

    private static HttpMessageHandler CreateHandler(ProxyEndpoint? proxy)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = proxy is not null,
            UseCookies = false,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All
        };
        if (proxy is not null)
        {
            var webProxy = new WebProxy(proxy.Server);
            if (proxy.Username is not null)
                webProxy.Credentials = new NetworkCredential(proxy.Username, proxy.Password);
            handler.Proxy = webProxy;
        }
        return handler;
    }

    public void Dispose()
    {
        if (_directClient.IsValueCreated) _directClient.Value.Dispose();
    }
}
