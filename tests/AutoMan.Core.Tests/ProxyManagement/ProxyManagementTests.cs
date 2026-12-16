using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using AutoMan.Core;
using AutoMan.Core.ProxyManagement;

internal static class ProxyManagementTests
{
    public static Task UrlRules()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """
                [
                  {"url":"https://provider.test/pull","format":"text","defaultScheme":"socks5"},
                  {
                    "url":"https://provider.test/pull?format=json","format":"json",
                    "successPath":"status.code","successValue":0,"dataPath":"payload.items",
                    "addressField":"proxy.address","portField":"proxy.portNumber","schemeField":"proxy.protocol",
                    "usernameField":"auth.account","passwordField":"auth.key"
                  }
                ]
                """);

            var adapters = ProxyResponseAdapters.FromFile(path);
            var plain = new Uri("https://provider.test/pull?count=2");
            var mapped = new Uri("https://provider.test/pull?format=json");
            Assert(adapters.Parse(plain, "invalid\r\n192.0.2.10:8080,192.0.2.11:8081").Server == "socks5://192.0.2.10:8080",
                "The path rule did not accept a query or select a valid text entry.");
            Assert(adapters.Parse(mapped, """
                {"status":{"code":0},"payload":{"items":[null,{
                  "proxy":{"address":"2001:db8::10","portNumber":"8080","protocol":"https"},
                  "auth":{"account":"alice","key":"fixture-secret"}
                }]}}
                """) == new ProxyEndpoint("https://[2001:db8::10]:8080", "alice", "fixture-secret"),
                "The query-specific rule did not map nested JSON fields and authentication.");
            Assert(adapters.Parse(new Uri("https://provider.test/other"), """
                {"data":{"list":["invalid",{"Host":"192.0.2.10","PORT":8080}]}}
                """).Server == "http://192.0.2.10:8080", "A different path did not use the automatic parser.");
            var auth = adapters.Parse(new Uri("https://another.test/pull"), "https://a%40b:p%3Aa@192.0.2.10:443");
            Assert(auth == new ProxyEndpoint("https://192.0.2.10:443", "a@b", "p:a") && auth.ToString() == auth.Server,
                "URL credentials were not split from the server safely.");
            Assert(adapters.Parse(plain, "http://user:a;b,c@192.0.2.10:8080").Password == "a;b,c",
                "A single URL was incorrectly split at delimiters inside its credentials.");

            AssertInvalid(() => adapters.Parse(mapped, "192.0.2.10:8080"));
            AssertInvalid(() => adapters.Parse(mapped, """{"status":{"code":"0"},"payload":{"items":["192.0.2.10:8080"]}}"""));
            AssertInvalid(() => adapters.Parse(new Uri("https://another.test/pull"), """{"success":false,"data":"192.0.2.10:8080"}"""));
            AssertInvalid(() => adapters.Parse(plain, "192.0.2.10:65536"));
        }
        finally { File.Delete(path); }
        return Task.CompletedTask;
    }

    public static async Task TaskPipeline()
    {
        var options = new RunnerOptions
        {
            DemoMode = false, ProxyMode = true, ConsumerCount = 1, PollIntervalMs = 10,
            FetchUrl = "https://fixture.test/tasks", IpUrl = "https://fixture.test/old-ip",
            ExecuteUrl = "https://fixture.test/execute", ResultUrl = "https://fixture.test/result"
        };
        var store = new RuntimeOptionsStore(options);
        var fixture = new ProxyFixture(store);
        using var client = new HttpClient(fixture);
        await using var runner = new TaskRunner(options, client, runtimeOptions: store);
        using var stop = new CancellationTokenSource();
        var running = runner.RunAsync(stop.Token);
        try { await fixture.Finished.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
        finally { stop.Cancel(); await running; }

        Assert(fixture.IpPaths.SequenceEqual(new[] { "/old-ip", "/old-ip", "/new-ip", "/new-ip", "/new-ip" }),
            "Each UV must fetch once and keep its parent task's original IP URL.");
        var executions = fixture.Executions.ToArray();
        Assert(executions.Length == 4, "An invalid proxy response still executed a UV.");
        foreach (var execution in executions.Take(3))
        {
            var ip = execution.GetProperty("context").GetProperty("ip");
            Assert(ip.EnumerateObject().Count() == 1 && ip.GetProperty("server").GetString() == "http://192.0.2.10:8080",
                "Different provider responses did not reach the task in the same format.");
        }
        Assert(executions[3].GetProperty("context").GetProperty("ip").GetProperty("location").GetString() == "legacy",
            "Turning off proxy mode changed the ordinary IP context.");
        Assert(fixture.Results.SequenceEqual(new[] { true, false, true, true }), "Invalid proxy response changed other tasks' results.");
    }

    public static async Task OptionalIpzanMetadata()
    {
        const string ipzanUrl = "https://service.ipzan.com/core-extract?num=1&secret=fixture%26value";
        const string ipzanJson = """
            {"data":{"list":[{"ip":"192.0.2.10","port":57033,"expired":1796631482000,
            "net":"电信","real_ip":"198.51.100.10","username":"fixture-user","password":"fixture-password"}]},
            "code":0,"message":"","status":200}
            """;

        const string wrong = "&format=txt&realIp=0";
        const string correct = "&realIp=1&format=json";
        foreach (var (realIp, details, suffix) in new[]
        {
            (false, false, wrong), (true, false, wrong), (false, true, wrong), (true, true, wrong),
            (true, false, ""), (true, true, correct), (true, true, "&FORMAT=txt&format=json&realIp=0&realIp=1")
        })
        {
            var options = new RunnerOptions
            {
                DemoMode = false, ConsumerCount = 1, FetchIntervalMs = 60_000, FetchUrl = "https://fixture.test/tasks",
                IpUrl = ipzanUrl + suffix, ProxyMode = true, ProxyRealIp = realIp, ProxyIpDetails = details
            };
            using var handler = new IpzanFixture(ipzanJson);
            using var client = new HttpClient(handler);
            var processor = new ProxyCapture();
            using var lookup = new IpLookupService(_ => new UnavailableLookup());
            await using var runner = new TaskRunner(options, client, processor, ipLookup: lookup);
            var completed = new TaskCompletionSource<RunnerSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
            runner.SnapshotChanged += snapshot =>
            {
                if (snapshot.Succeeded + snapshot.Failed == 1) completed.TrySetResult(snapshot);
            };
            using var stop = new CancellationTokenSource();
            var run = runner.RunAsync(stop.Token);
            RunnerSnapshot snapshot;
            try { snapshot = await completed.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
            finally { stop.Cancel(); await run; }

            var query = handler.ProxyQuery?.TrimStart('?').Split('&') ?? [];
            Assert(query.Contains("secret=fixture%26value") && query.Contains("num=1") && handler.ProxyRequests == 1,
                "The request lost existing parameters or fetched more than one proxy.");
            Assert(query.Count(part => part.StartsWith("format=", StringComparison.Ordinal)) == 1 &&
                query.Count(part => part.StartsWith("realIp=", StringComparison.Ordinal)) == 1 &&
                query.Contains(realIp || details ? "format=json" : "format=txt") &&
                query.Contains(realIp ? "realIp=1" : "realIp=0"), "IPZan did not apply the requested options.");
            if (suffix == correct)
                Assert(handler.ProxyQuery == new Uri(options.IpUrl).Query, "An already-correct URL was rewritten.");
            Assert(!query.Contains("FORMAT=txt"), "A conflicting case-variant JSON parameter survived.");
            Assert(snapshot.Succeeded == 1 && processor.Proxy is { Server: "http://192.0.2.10:57033" },
                "Proxy metadata changed which endpoint is used for the task.");
            Assert(processor.Proxy!.RealIp == (realIp ? "198.51.100.10" : null) &&
                processor.Proxy.Details?.Network == (details ? "电信" : null) &&
                processor.Proxy.Details?.ExpiresAt?.ToUnixTimeMilliseconds() == (details ? 1796631482000L : null),
                "The selected metadata did not reach the task.");
            Assert(realIp || details
                ? snapshot.LatestProxy is { Username: null, Password: null } &&
                    !JsonSerializer.Serialize(snapshot).Contains("192.0.2.10", StringComparison.Ordinal)
                : snapshot.LatestProxy is null, "Display snapshots should omit credentials and stay outside the snapshot wire format.");
        }

        var plain = ProxyResponseAdapters.Default.Parse(new Uri("https://fixture.test/plain"), "192.0.2.10:57033", true, true);
        Assert(plain is { Server: "http://192.0.2.10:57033", RealIp: null, Details: null },
            "Missing metadata should not prevent using another supplier's proxy.");
    }

    public static async Task IpLookupPipeline()
    {
        foreach (var (useProxy, includeDetails) in new[] { (false, true), (true, true), (true, false) })
        {
            var options = new RunnerOptions
            {
                DemoMode = false, ConsumerCount = 1, FetchIntervalMs = 60_000, FetchUrl = "https://fixture.test/tasks",
                IpUrl = useProxy ? "https://service.ipzan.com/core-extract?format=txt" : "",
                ProxyMode = useProxy, ProxyRealIp = useProxy, ProxyIpDetails = includeDetails, BearerToken = "task-api-token"
            };
            const string proxyJson = """{"data":{"list":[{"ip":"192.0.2.10","port":57033,"expired":1796631482000}]}}""";
            using var client = new HttpClient(new IpzanFixture(proxyJson));
            ProxyEndpoint? route = null;
            using var handler = new RacingLookup();
            using var lookup = new IpLookupService(proxy => { route = proxy; return handler; });
            var processor = new ProxyCapture();
            await using var runner = new TaskRunner(options, client, processor, ipLookup: lookup);
            var finished = new TaskCompletionSource<RunnerSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
            runner.SnapshotChanged += snapshot =>
            {
                if (snapshot.Succeeded + snapshot.Failed == 1) finished.TrySetResult(snapshot);
            };
            using var stop = new CancellationTokenSource();
            var run = runner.RunAsync(stop.Token);
            try
            {
                var result = await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await handler.SlowRequestsCanceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert(handler.Requests == 5 && handler.SentTaskCredentials == false,
                    "The lookup did not launch all endpoints independently of task credentials.");
                Assert(useProxy ? route?.Server == "http://192.0.2.10:57033" : route is null,
                    "The IP probe did not use the UV's selected route.");
                Assert(result.Succeeded == 1, "The lookup interfered with the task outcome.");
                if (includeDetails)
                {
                    Assert(processor.IpDetails is { Ip: "198.51.100.10", City: "武汉", Network: "电信" } &&
                        result.LatestIpDetails == processor.IpDetails, "IP details were not available to the task and workbench.");
                    Assert(useProxy
                        ? processor.Proxy?.RealIp == "198.51.100.10" && processor.Proxy.Details == processor.IpDetails &&
                            processor.IpDetails?.ExpiresAt?.ToUnixTimeMilliseconds() == 1796631482000
                        : processor.Proxy is null, "The real-IP fallback or direct task compatibility failed.");
                }
                else
                    Assert(processor.Proxy?.RealIp == "198.51.100.2" && processor.IpDetails is null,
                        "A real-IP-only lookup should accept the first valid IP without waiting for metadata.");
            }
            finally { stop.Cancel(); await run; }
        }
    }

    private sealed class RacingLookup : HttpMessageHandler
    {
        private int _requests, _canceled;
        public int Requests => _requests;
        public bool SentTaskCredentials { get; private set; }
        public TaskCompletionSource SlowRequestsCanceled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _allStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Headers.Authorization is not null) SentTaskCredentials = true;
            if (Interlocked.Increment(ref _requests) == 5) _allStarted.TrySetResult();
            switch (request.RequestUri!.Host)
            {
                case "211.154.24.179":
                    return Reply("""{"status":"fail","query":"198.51.100.1","city":"error"}""");
                case "117.21.200.221":
                    return Reply("198.51.100.2");
                case "ip-api.com":
                    await _allStarted.Task.WaitAsync(cancellationToken);
                    return Reply("""{"status":"success","query":"198.51.100.10","city":"武汉","isp":"电信"}""");
                default:
                    try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
                    catch (OperationCanceledException)
                    {
                        if (Interlocked.Increment(ref _canceled) == 2) SlowRequestsCanceled.TrySetResult();
                        throw;
                    }
                    return Reply("""{"ip":"198.51.100.3","city":"too slow"}""");
            }
        }

        private static HttpResponseMessage Reply(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body) };
    }

    private sealed class IpzanFixture(string json) : HttpMessageHandler
    {
        public string? ProxyQuery { get; private set; }
        public int ProxyRequests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var body = """{"id":"ipzan-test"}""";
            if (uri.Host == "service.ipzan.com")
            {
                ProxyRequests++;
                ProxyQuery = uri.Query;
                body = uri.Query.Contains("format=json", StringComparison.Ordinal) ? json : "192.0.2.10:57033";
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    private sealed class UnavailableLookup : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
    }

    private sealed class ProxyCapture : ITaskProcessor
    {
        public ProxyEndpoint? Proxy { get; private set; }
        public ProxyIpDetails? IpDetails { get; private set; }

        public Task ProcessAsync(TaskItem task, CancellationToken cancellationToken)
        {
            Proxy = task.Context?.Ip?.Deserialize<ProxyEndpoint>();
            IpDetails = task.Context?.IpDetails;
            return Task.CompletedTask;
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static void AssertInvalid(Func<ProxyEndpoint> parse)
    {
        try { _ = parse(); }
        catch (InvalidDataException) { return; }
        throw new Exception("An invalid provider response was accepted.");
    }

    private sealed class ProxyFixture(RuntimeOptionsStore store) : HttpMessageHandler
    {
        private int _fetches, _oldRequests, _newRequests;
        public ConcurrentQueue<string> IpPaths { get; } = new();
        public ConcurrentQueue<JsonElement> Executions { get; } = new();
        public ConcurrentQueue<bool> Results { get; } = new();
        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            switch (path)
            {
                case "/tasks":
                    return Reply(Interlocked.Increment(ref _fetches) == 1
                        ? """[{"id":"one","uv":2},{"id":"two"},{"id":"three"},{"id":"four"}]""" : "[]");
                case "/old-ip":
                    IpPaths.Enqueue(path);
                    if (++_oldRequests == 1)
                    {
                        var next = store.Current;
                        next.IpUrl = "https://fixture.test/new-ip";
                        store.Update(next);
                    }
                    return Reply("192.0.2.10:8080");
                case "/new-ip":
                    IpPaths.Enqueue(path);
                    return Reply(++_newRequests == 1 ? """{"success":false}""" :
                        """{"data":{"ip":"192.0.2.10","port":8080},"location":"legacy"}""");
                case "/execute":
                    Executions.Enqueue(await ReadBody(request, cancellationToken));
                    return Reply("");
                case "/result":
                    var result = await ReadBody(request, cancellationToken);
                    Results.Enqueue(result.GetProperty("success").GetBoolean());
                    if (result.GetProperty("taskId").GetString() == "three")
                    {
                        var next = store.Current;
                        next.ProxyMode = false;
                        store.Update(next);
                    }
                    if (Results.Count == 4) Finished.TrySetResult();
                    return Reply("");
                default:
                    throw new InvalidOperationException("Unexpected request path.");
            }
        }

        private static HttpResponseMessage Reply(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

        private static async Task<JsonElement> ReadBody(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            return document.RootElement.Clone();
        }
    }
}
