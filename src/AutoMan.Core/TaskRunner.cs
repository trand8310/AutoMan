using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Channels;
using AutoMan.Core.DeviceManagement;
using AutoMan.Core.ProxyManagement;

namespace AutoMan.Core;

/// <summary>A single-use, bounded producer/consumer runner. Injected clients remain caller-owned.</summary>
public sealed class TaskRunner : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly RunnerOptions _options;
    private readonly RuntimeOptionsStore _runtimeOptions;
    private readonly HttpClient _http;
    private readonly ProxyResponseAdapters _proxyAdapters;
    private readonly IpLookupService _ipLookup;
    private readonly bool _ownsIpLookup;
    private readonly bool _ownsHttp;
    private readonly ITaskProcessor? _processor;
    private readonly Func<int, ITaskProcessorWorker>? _createWorker;
    private readonly Func<CancellationToken, Task>? _beforeFetch;
    private readonly Channel<TaskItem> _queue;
    private readonly object _statsGate = new();
    private readonly object _lifecycleGate = new();
    private readonly object _publishGate = new();
    private readonly CancellationTokenSource _stop = new();
    private Task? _runTask;
    private Task? _disposeTask;
    private bool _disposed;
    private long _fetched, _succeeded, _failed, _uvSucceeded, _uvFailed, _reported, _reportFailed;
    private ProxyEndpoint? _latestProxy;
    private ProxyIpDetails? _latestIpDetails;
    private int _queued, _active, _uvActive;
    private string _state = "Idle";

    public TaskRunner(RunnerOptions options, HttpClient? httpClient = null, ITaskProcessor? processor = null,
        RuntimeOptionsStore? runtimeOptions = null, Func<int, ITaskProcessorWorker>? createWorker = null,
        ProxyResponseAdapters? proxyAdapters = null, IpLookupService? ipLookup = null,
        Func<CancellationToken, Task>? beforeFetch = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _processor = processor;
        _createWorker = createWorker;
        _beforeFetch = beforeFetch;
        _proxyAdapters = proxyAdapters ?? ProxyResponseAdapters.Default;
        _options = options.Copy();
        _options.Validate();
        _runtimeOptions = runtimeOptions ?? new RuntimeOptionsStore(_options);
        var initial = _runtimeOptions.Current;
        initial.DemoMode = _options.DemoMode;
        initial.Validate();
        _ownsHttp = httpClient is null;
        _http = httpClient ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        _ownsIpLookup = ipLookup is null;
        _ipLookup = ipLookup ?? new IpLookupService();
        _queue = Channel.CreateBounded<TaskItem>(new BoundedChannelOptions(_options.QueueCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleWriter = true,
            SingleReader = false,
            AllowSynchronousContinuations = false
        });
    }

    public event Action<RunnerSnapshot>? SnapshotChanged;
    public event Action<string>? Log;

    public Task RunAsync(CancellationToken cancellationToken)
    {
        lock (_lifecycleGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_runTask is not null) throw new InvalidOperationException("A runner can only run once.");
            // Always schedule the engine on the pool, including initial subscriber callbacks.
            return _runTask = Task.Run(() => RunCoreAsync(cancellationToken));
        }
    }

    private async Task RunCoreAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        var token = linked.Token;
        SetState("Running");
        WriteLog($"Started: mode={(_options.DemoMode ? "demo" : "real")}, consumers={_options.ConsumerCount}, capacity={_options.QueueCapacity}.");
        using var registration = token.Register(() => SetState("Stopping"));
        var consumers = Enumerable.Range(1, _options.ConsumerCount)
            .Select(id => ConsumeAsync(id, token)).ToArray();
        Exception? fatal = null;
        try
        {
            await ProduceAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            fatal = ex;
            linked.Cancel();
            WriteLog($"Engine fault: {ex.GetType().Name}.");
        }
        finally
        {
            _queue.Writer.TryComplete();
            await Task.WhenAll(consumers).ConfigureAwait(false);
            // A concurrent cancellation callback must finish before terminal state.
            registration.Dispose();
            SetState(fatal is null ? "Stopped" : "Faulted");
            RunnerSnapshot snapshot = Snapshot();
            WriteLog($"Stopped: unprocessed={snapshot.Fetched - snapshot.Succeeded - snapshot.Failed}, queued={snapshot.Queued}, active={snapshot.Active}.");
        }
        if (fatal is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(fatal).Throw();
    }

    private async Task ProduceAsync(CancellationToken token)
    {
        var failures = 0;
        long demoId = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (_beforeFetch != null) await _beforeFetch(token).ConfigureAwait(false);
            var snapshot = _runtimeOptions.Capture();
            var options = snapshot.Options;
            IReadOnlyList<TaskItem> items;
            try
            {
                if (_options.DemoMode)
                {
                    var batch = new TaskItem[_options.ConsumerCount];
                    for (var i = 0; i < batch.Length; i++)
                        batch[i] = new TaskItem($"demo-{++demoId}", "demo", JsonSerializer.SerializeToElement(new { delayMs = 1000 }));
                    items = batch;
                }
                else items = await FetchAsync(options, token).ConfigureAwait(false);
                failures = 0;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                failures = Math.Min(failures + 1, 16);
                var failureCount = failures;
                var delay = FetchDelay(options, failureCount, empty: false);
                WriteLog($"Fetch failed: {ex.GetType().Name}; retry in {delay}ms.");
                await WaitForIntervalAsync(o => FetchDelay(o, failureCount, empty: false), token).ConfigureAwait(false);
                continue;
            }

            lock (_statsGate) _fetched += items.Count;
            Publish();
            foreach (var item in items)
            {
                // Wait outside the accounting gate. With one writer, the available slot
                // cannot be stolen, so the following WriteAsync completes synchronously.
                // Readers share the gate so Queued exactly tracks accepted channel items.
                if (await _queue.Writer.WaitToWriteAsync(token).ConfigureAwait(false))
                {
                    lock (_statsGate)
                    {
                        token.ThrowIfCancellationRequested();
                        _queue.Writer.WriteAsync(item, token).GetAwaiter().GetResult();
                        _queued++;
                    }
                    Publish();
                }
            }
            var empty = items.Count == 0 || _options.DemoMode;
            await WaitForIntervalAsync(o => FetchDelay(o, 0, empty), token).ConfigureAwait(false);
        }
    }

    private async Task<IReadOnlyList<TaskItem>> FetchAsync(RunnerOptions options, CancellationToken token)
    {
        using var request = CreateRequest(HttpMethod.Get, BuildFetchUrl(options), options);
        using var timeout = CreateTimeout(options, token);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.StatusCode == HttpStatusCode.NoContent) return [];
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token).ConfigureAwait(false);
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Null) return [];
        if (root.ValueKind == JsonValueKind.Object)
        {
            // The API also uses success=false with an empty task list for normal
            // no-work polling. Recognize that shape without relying on message text.
            if (!TryProperty(root, "id", out _) && TryProperty(root, "success", out var success))
            {
                if (success.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw new JsonException("Task API success must be a boolean.");
                if (!TryProperty(root, "data", out var data))
                    throw new JsonException("Task API data is required.");
                if (success.ValueKind == JsonValueKind.False)
                {
                    if (data.ValueKind == JsonValueKind.Array && data.GetArrayLength() == 0) return [];
                    throw new JsonException("Task API returned an unsuccessful response.");
                }
                if (data.ValueKind == JsonValueKind.Null) return [];
                if (data.ValueKind != JsonValueKind.Array)
                    throw new JsonException("Task API data must be an array or null.");
                return data.EnumerateArray().Select(ParseItem).ToArray();
            }
            return [ParseItem(root)];
        }
        if (root.ValueKind == JsonValueKind.Array) return root.EnumerateArray().Select(ParseItem).ToArray();
        throw new JsonException("Expected a task object, array, or null.");
    }

    private static string BuildFetchUrl(RunnerOptions options)
    {
        // Only fetch GETs interpret the filter. The producer supplies a defensive
        // snapshot, so hot updates never mix a URL and name from different versions.
        var url = options.FetchUrl;
        var name = options.TaskName ?? "";
        if (url.Contains("{taskName}", StringComparison.Ordinal))
            return url.Replace("{taskName}", Uri.EscapeDataString(name), StringComparison.Ordinal);
        if (name.Length == 0) return url; // Preserve the legacy URL byte-for-byte.

        // Work on the original text rather than UriBuilder: unrelated query values
        // (including their escaping/order) and the fragment must remain untouched.
        var fragmentAt = url.IndexOf('#');
        var fragment = fragmentAt < 0 ? "" : url[fragmentAt..];
        var address = fragmentAt < 0 ? url : url[..fragmentAt];
        var queryAt = address.IndexOf('?');
        var path = queryAt < 0 ? address : address[..queryAt];
        var parameter = "taskName=" + Uri.EscapeDataString(name);
        if (queryAt < 0) return path + "?" + parameter + fragment;

        var query = address[(queryAt + 1)..];
        var parts = query.Split('&');
        var result = new List<string>(parts.Length + 1);
        var replaced = false;
        foreach (var part in parts)
        {
            var equalsAt = part.IndexOf('=');
            var key = equalsAt < 0 ? part : part[..equalsAt];
            if (Uri.UnescapeDataString(key.Replace('+', ' ')).Equals("taskName", StringComparison.OrdinalIgnoreCase))
            {
                if (!replaced) result.Add(parameter);
                replaced = true;
            }
            else result.Add(part);
        }
        if (!replaced)
        {
            // Reuse an existing trailing separator instead of manufacturing an empty parameter.
            if (result[^1].Length == 0) result[^1] = parameter;
            else result.Add(parameter);
        }
        return path + "?" + string.Join("&", result) + fragment;
    }

    private static TaskItem ParseItem(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) throw new JsonException("Expected a task object.");
        // Parse the envelope independently: a root uv numeric string must not go through
        // the int? serializer, and capturing aliases must never replace/drop the payload.
        var id = "";
        if (TryProperty(element, "id", out var idValue))
        {
            id = idValue.ValueKind switch
            {
                JsonValueKind.String => idValue.GetString() ?? "",
                JsonValueKind.Number when idValue.TryGetInt64(out var numericId) =>
                    numericId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                _ => throw new JsonException("Task Id must be a string or a 64-bit integer.")
            };
        }
        var type = TryProperty(element, "type", out var typeValue) ? typeValue.Deserialize<string>(JsonOptions) : "";
        if (string.IsNullOrWhiteSpace(id)) throw new JsonException("Task Id is required.");
        // Flat API records are the business payload. Clone before disposing the fetch
        // document so every field and its original JSON type survive queued processing.
        // An explicit legacy payload (including null) keeps its existing semantics.
        var payload = TryProperty(element, "payload", out var payloadValue)
            ? payloadValue.Clone() : element.Clone();
        int? uv = null;
        if (TryProperty(element, "uv", out var value) || TryProperty(element, "uvCount", out value)
            || TryProperty(payload, "uv", out value) || TryProperty(payload, "uvCount", out value))
        {
            var count = 0;
            var valid = value.ValueKind == JsonValueKind.Number ? value.TryGetInt32(out count)
                : value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(),
                    System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out count);
            if (!valid || count is < 1 or > 100_000) throw new JsonException("UV must be an integer between 1 and 100000.");
            uv = count;
        }
        if (!TryProperty(element, "client", out var client))
            TryProperty(payload, "client", out client);
        return new TaskItem(id, type ?? "", payload) { Uv = uv, DeviceType = DeviceRequest.ReadType(client) };
    }

    private static bool TryProperty(JsonElement element, string name, out JsonElement value)
    {
        value = default;
        if (element.ValueKind != JsonValueKind.Object) return false;
        foreach (var property in element.EnumerateObject())
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) value = property.Value;
        return value.ValueKind != JsonValueKind.Undefined;
    }

    private async Task ConsumeAsync(int consumerId, CancellationToken token)
    {
        try
        {
            await using var worker = _createWorker?.Invoke(consumerId);
            while (await _queue.Reader.WaitToReadAsync(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                TaskItem? item;
                lock (_statsGate)
                {
                    if (!_queue.Reader.TryRead(out item)) continue;
                    _queued--;
                    _active++;
                }
                var snapshot = _runtimeOptions.Capture();
                var options = snapshot.Options;
                Publish();
                try
                {
                    var uvCount = item.Uv ?? 1;
                    var deviceUri = _options.DemoMode ? null : DeviceRequest.ResolveUri(options.DeviceUrl, item.DeviceType);
                    var uvSucceeded = 0;
                    var uvFailed = 0;
                    string? error = null;
                    bool hasProcessor;
                    await using (var taskScope = worker?.CreateTask(options))
                    {
                        var processor = taskScope ?? _processor;
                        hasProcessor = processor is not null;
                        for (var uvIndex = 1; uvIndex <= uvCount; uvIndex++)
                        {
                            token.ThrowIfCancellationRequested();
                            lock (_statsGate) _uvActive++;
                            Publish();
                            var uvSuccess = false;
                            try
                            {
                                // Endpoints/auth/timeouts stay fixed for the entire parent. Only
                                // pacing and multiplier read current runtime configuration.
                                JsonElement? ip = null, device = null;
                                ProxyIpDetails? ipDetails = null;
                                if (!_options.DemoMode)
                                {
                                    (ip, ipDetails) = await GetIpContextAsync(options, token).ConfigureAwait(false);
                                    if (deviceUri is not null) device = await GetContextAsync(deviceUri, options, token).ConfigureAwait(false);
                                }
                                var multiplier = _runtimeOptions.Current.Multiplier;
                                var execution = item with { Context = uvCount > 1 || ipDetails is not null || !string.IsNullOrEmpty(options.IpUrl) || !string.IsNullOrEmpty(options.DeviceUrl) || multiplier != 1
                                    ? new TaskExecutionContext(multiplier, ip, device, snapshot.Version)
                                    { IpDetails = ipDetails, UvIndex = uvCount > 1 ? uvIndex : null, UvCount = uvCount > 1 ? uvCount : null } : null };
                                if (processor is not null) await processor.ProcessAsync(execution, token).ConfigureAwait(false);
                                else if (_options.DemoMode) await Task.Delay(1000, token).ConfigureAwait(false);
                                // Legacy HTTP execution is optional; resource preparation still completes each UV.
                                else if (!string.IsNullOrEmpty(options.ExecuteUrl))
                                    await PostAsync(options.ExecuteUrl, execution, options, token).ConfigureAwait(false);
                                else WriteLog($"Resources prepared; no execution endpoint configured: consumer={consumerId}, uv={uvIndex}/{uvCount}.");
                                token.ThrowIfCancellationRequested();
                                uvSuccess = true;
                                uvSucceeded++;
                                lock (_statsGate) _uvSucceeded++;
                            }
                            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                            catch (Exception ex)
                            {
                                error ??= ex.GetType().Name;
                                uvFailed++;
                                lock (_statsGate) _uvFailed++;
                                WriteLog($"Execution failed: consumer={consumerId}, uv={uvIndex}/{uvCount}, error={ex.GetType().Name}.");
                            }
                            finally
                            {
                                lock (_statsGate) _uvActive--;
                                Publish();
                            }
                            WriteLog($"UV completed: consumer={consumerId}, uv={uvIndex}/{uvCount}, success={uvSuccess}.");
                            if (uvIndex < uvCount)
                                await WaitForIntervalAsync(o => o.UvIntervalMs / o.Multiplier, token).ConfigureAwait(false);
                        }
                    }
                    // An interrupted UV/UV wait never manufactures a parent completion.
                    token.ThrowIfCancellationRequested();
                    var success = uvFailed == 0;
                    lock (_statsGate) { if (success) _succeeded++; else _failed++; }
                    Publish();
                    var completion = !hasProcessor && !_options.DemoMode && string.IsNullOrEmpty(options.ExecuteUrl)
                        ? "Resource preparation completed" : "Execution completed";
                    WriteLog($"{completion}: consumer={consumerId}, success={success}.");
                    if (!_options.DemoMode && !string.IsNullOrWhiteSpace(options.ResultUrl))
                    {
                        try
                        {
                            await PostAsync(options.ResultUrl, new TaskResult(item.Id, success, error, consumerId, DateTimeOffset.UtcNow)
                            {
                                UvCount = uvCount > 1 ? uvCount : null,
                                UvSucceeded = uvCount > 1 ? uvSucceeded : null,
                                UvFailed = uvCount > 1 ? uvFailed : null
                            }, options, token).ConfigureAwait(false);
                            lock (_statsGate) _reported++;
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                        catch (Exception ex)
                        {
                            lock (_statsGate) _reportFailed++;
                            WriteLog($"Result reporting failed: consumer={consumerId}, error={ex.GetType().Name}.");
                        }
                    }
                }
                finally
                {
                    lock (_statsGate) _active--;
                    Publish();
                }
                await WaitForExecutionIntervalAsync(token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task PostAsync<T>(string url, T body, RunnerOptions options, CancellationToken token)
    {
        using var request = CreateRequest(HttpMethod.Post, url, options);
        request.Content = JsonContent.Create(body, options: JsonOptions);
        using var timeout = CreateTimeout(options, token);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    private static HttpRequestMessage CreateRequest(HttpMethod method, string url, RunnerOptions options)
    {
        var request = new HttpRequestMessage(method, url);
        if (!string.IsNullOrWhiteSpace(options.BearerToken))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.BearerToken);
        return request;
    }

    private static CancellationTokenSource CreateTimeout(RunnerOptions options, CancellationToken token)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.RequestTimeoutSeconds));
        return timeout;
    }

    private async Task<(JsonElement? Ip, ProxyIpDetails? Details)> GetIpContextAsync(RunnerOptions options, CancellationToken token)
    {
        ProxyEndpoint? proxy = null;
        JsonElement? ip = null;
        if (!string.IsNullOrEmpty(options.IpUrl))
        {
            if (options.ProxyMode)
            {
                var uri = new Uri(options.IpUrl);
                var requestUri = _proxyAdapters.GetRequestUri(uri, options.ProxyRealIp, options.ProxyIpDetails);
                var response = await GetContextResponseAsync(requestUri, options, token).ConfigureAwait(false);
                proxy = _proxyAdapters.Parse(uri, response, options.ProxyRealIp, options.ProxyIpDetails);
            }
            else ip = await GetContextAsync(new Uri(options.IpUrl), options, token).ConfigureAwait(false);
        }

        var resolveRealIp = options.ProxyRealIp && proxy is { RealIp: null };
        ProxyIpDetails? details = proxy?.Details;
        if (options.ProxyIpDetails || resolveRealIp)
        {
            var lookup = await _ipLookup.LookupAsync(proxy, options.ProxyIpDetails,
                TimeSpan.FromSeconds(options.RequestTimeoutSeconds), token).ConfigureAwait(false);
            if (options.ProxyIpDetails && lookup is not null)
                details = lookup with
                {
                    Network = lookup.Network ?? details?.Network,
                    ExpiresAt = details?.ExpiresAt
                };
            if (resolveRealIp && lookup?.Ip is { } address)
                proxy = proxy! with { RealIp = address };
        }

        if (proxy is not null)
        {
            proxy = proxy with { Details = details };
            ip = JsonSerializer.SerializeToElement(proxy, JsonOptions);
        }

        if (options.ProxyIpDetails || proxy is not null && options.ProxyRealIp)
        {
            lock (_statsGate)
            {
                _latestProxy = proxy is null ? null : proxy with { Username = null, Password = null };
                _latestIpDetails = details;
            }
            Publish();
        }
        return (ip, details);
    }

    private async Task<JsonElement> GetContextAsync(Uri uri, RunnerOptions options, CancellationToken token)
    {
        var text = await GetContextResponseAsync(uri, options, token).ConfigureAwait(false);
        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.Clone();
        }
        catch (JsonException) { return JsonSerializer.SerializeToElement(text); }
    }

    private async Task<string> GetContextResponseAsync(Uri uri, RunnerOptions options, CancellationToken token)
    {
        using var request = CreateRequest(HttpMethod.Get, uri.AbsoluteUri, options);
        using var timeout = CreateTimeout(options, token);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
    }

    private static double FetchDelay(RunnerOptions options, int failures, bool empty) => failures > 0
        ? Math.Max(options.FetchIntervalMs, Math.Min(30_000L, (long)options.PollIntervalMs * (1L << (failures - 1))))
        : empty ? Math.Max(options.PollIntervalMs, options.FetchIntervalMs) : options.FetchIntervalMs;

    private Task WaitForExecutionIntervalAsync(CancellationToken token) =>
        WaitForIntervalAsync(o => o.ExecutionIntervalMs / o.Multiplier, token);

    private async Task WaitForIntervalAsync(Func<RunnerOptions, double> interval, CancellationToken token)
    {
        // A change wakes the timer but does not forgive elapsed pacing: recompute
        // the new target from this original start, including unrelated updates.
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var snapshot = _runtimeOptions.Capture();
            var remaining = interval(snapshot.Options)
                - System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (remaining <= 0) return;
            await WaitForDelayOrChangeAsync(remaining, snapshot.Changed, token).ConfigureAwait(false);
        }
    }

    private static async Task WaitForDelayOrChangeAsync(double milliseconds, Task changed, CancellationToken token)
    {
        // Only the timer owns cancellation registrations. The shared version signal never
        // accumulates per-wait continuations when a timer wins repeatedly.
        using var timerStop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var delay = Task.Delay(TimeSpan.FromMilliseconds(milliseconds), timerStop.Token);
        var completed = await Task.WhenAny(delay, changed).ConfigureAwait(false);
        await timerStop.CancelAsync().ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (completed == delay) await delay.ConfigureAwait(false);
    }

    private RunnerSnapshot Snapshot()
    {
        lock (_statsGate) return new(_fetched, _succeeded, _failed, _queued, _active, _state)
        {
            UvSucceeded = _uvSucceeded, UvFailed = _uvFailed, UvActive = _uvActive,
            Reported = _reported, ReportFailed = _reportFailed,
            LatestProxy = _latestProxy, LatestIpDetails = _latestIpDetails
        };
    }

    private void SetState(string state)
    {
        lock (_statsGate) _state = state;
        Publish();
    }

    private void Publish()
    {
        // Serialize delivery as well as capture: concurrent consumers cannot deliver
        // an older snapshot after a newer one to a UI subscriber.
        lock (_publishGate)
        {
            var snapshot = Snapshot();
            var handlers = SnapshotChanged;
            if (handlers is null) return;
            foreach (Action<RunnerSnapshot> handler in handlers.GetInvocationList())
            {
                try { handler(snapshot); }
                catch { /* External subscribers never control engine liveness. */ }
            }
        }
    }

    private void WriteLog(string message)
    {
        var handlers = Log;
        if (handlers is null) return;
        foreach (Action<string> handler in handlers.GetInvocationList())
        {
            try { handler(message); }
            catch { }
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_lifecycleGate)
        {
            _disposed = true;
            return new ValueTask(_disposeTask ??= DisposeCoreAsync());
        }
    }

    private async Task DisposeCoreAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        try { if (_runTask is not null) await _runTask.ConfigureAwait(false); }
        finally
        {
            if (_ownsHttp) _http.Dispose();
            if (_ownsIpLookup) _ipLookup.Dispose();
            _stop.Dispose();
        }
    }
}
