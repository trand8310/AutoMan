using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using AutoMan.Core;

internal static class ResponseEnvelopeTests
{
    private static RunnerOptions Options() => new()
    {
        DemoMode = false, ConsumerCount = 1, QueueCapacity = 2, PollIntervalMs = 1,
        FetchUrl = "https://fixture.test/fetch?private-url-sentinel=1", ExecuteUrl = "",
        BearerToken = "private-token-sentinel"
    };

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
        { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
    private static async Task Until(Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.ElapsedMilliseconds > 5000) throw new Exception("Response envelope test wait timed out.");
            await Task.Delay(5);
        }
    }
    private static async Task Stop(CancellationTokenSource stop, Task run)
    {
        stop.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(2));
    }
    private static void PrivateLogs(Probe probe)
    {
        var secrets = new[] { "private-token-sentinel", "private-url-sentinel", "private-message-sentinel",
            "private-body-sentinel", "https://", "jstext", "本地任务" };
        Check(probe.Logs.All(log => secrets.All(secret => !log.Contains(secret, StringComparison.Ordinal))),
            "Fetch logs exposed service message, token, URL, or body.");
    }

    public static async Task FlatTaskAndLifetime()
    {
        const string item = """
            {"id":43920,"title":"本地任务-样例","num":30000,"actual_num":5,"type":"本地加工","client":"1|","address":"全部","referer":"","url":"https://fixture.test/local?q=[QUERY]","sleep":"18-22","uv":3,"pv":1,"param":"","username":"fixture-user","huichuan":"on","click_rate":100,"click_url":"","jstext":"","tr":1380,"tn":5,"dsp":0,"click":0,"unknown":{"中文":"保留","flag":true,"nil":null,"items":[1,"",false]}}
            """;
        int gets = 0;
        var seen = new ConcurrentQueue<TaskItem>();
        var options = Options(); options.FetchIntervalMs = 60_000;
        using var client = new HttpClient(new Handler((request, _) =>
        {
            Check(request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/fetch", "Only fake fetch GETs are permitted.");
            Check(request.Headers.Authorization?.Parameter == options.BearerToken, "Fetch bearer token changed.");
            Interlocked.Increment(ref gets);
            return Task.FromResult(Json("{\"success\":true,\"data\":[" + item + "]}"));
        }));
        var processor = new Processor((task, _) => { seen.Enqueue(task); return Task.CompletedTask; });
        await using var runner = new TaskRunner(options, client, processor);
        var probe = new Probe(runner);
        using var stop = new CancellationTokenSource();
        var run = runner.RunAsync(stop.Token);
        await Until(() => probe.Last.Succeeded == 1);
        await Stop(stop, run);
        Check(gets == 1 && seen.Count == 3, "One data task must be fetched once and processed three times.");
        Check(probe.Last is { Fetched: 1, Succeeded: 1, Failed: 0, UvSucceeded: 3, UvFailed: 0, Active: 0 }, "UV executions were counted as parent tasks.");
        Check(seen.Select(task => task.Context?.UvIndex).SequenceEqual(new int?[] { 1, 2, 3 }), "UV indices differ.");
        using var expected = JsonDocument.Parse(item);
        foreach (var task in seen)
        {
            Check(task.Id == "43920" && task.Type == "本地加工" && task.Uv == 3 && task.Context?.UvCount == 3,
                "Numeric id, task type, or root UV normalization differs.");
            // FetchAsync has already disposed its JsonDocument. Reading every property here
            // exercises the retained clone, including unknown fields and original JSON kinds.
            Check(task.Payload.GetRawText() == expected.RootElement.GetRawText(), "Flat task payload lost a business field, value, or JSON type.");
            Check(task.Payload.GetProperty("id").ValueKind == JsonValueKind.Number
                && task.Payload.GetProperty("unknown").GetProperty("中文").GetString() == "保留"
                && task.Payload.GetProperty("referer").GetString() == "", "Original payload types, Unicode, or empty strings changed.");
        }
        PrivateLogs(probe);
    }

    public static async Task IdBoundariesAndExplicitPayload()
    {
        const string body = """
            {"success":true,"data":[
              {"id":0,"note":"零"},
              {"id":-9223372036854775808,"note":"最小"},
              {"id":9223372036854775807,"note":"最大"},
              {"id":"任务-😀-é","payload":null,"note":"must not replace null"},
              {"id":"object","payload":{"中文":"值","n":17},"note":"not in payload"},
              {"id":"array","payload":[1,"",false,null]},
              {"id":"string","payload":"保留字符串"},
              {"id":"number","payload":4.5},
              {"id":"boolean","payload":false}
            ]}
            """;
        int gets = 0;
        var seen = new ConcurrentQueue<TaskItem>();
        using var client = new HttpClient(new Handler((request, _) =>
        {
            Check(request.Method == HttpMethod.Get, "Unexpected HTTP execution.");
            return Task.FromResult(Json(Interlocked.Increment(ref gets) == 1 ? body : "null"));
        }));
        await using var runner = new TaskRunner(Options(), client, new Processor((task, _) => { seen.Enqueue(task); return Task.CompletedTask; }));
        var probe = new Probe(runner);
        using var stop = new CancellationTokenSource(); var run = runner.RunAsync(stop.Token);
        await Until(() => probe.Last.Succeeded == 9); await Stop(stop, run);
        var tasks = seen.ToArray();
        var ids = new[] { "0", long.MinValue.ToString(CultureInfo.InvariantCulture), long.MaxValue.ToString(CultureInfo.InvariantCulture),
            "任务-😀-é", "object", "array", "string", "number", "boolean" };
        Check(tasks.Select(task => task.Id).SequenceEqual(ids), "Int64 boundary or Unicode id normalization differs.");
        Check(tasks.Take(3).All(task => task.Payload.GetProperty("id").ValueKind == JsonValueKind.Number), "Flat numeric ids changed JSON type.");
        Check(tasks[3].Payload.ValueKind == JsonValueKind.Null, "Explicit null payload was replaced by the whole task.");
        Check(tasks[4].Payload.GetProperty("中文").GetString() == "值" && !tasks[4].Payload.TryGetProperty("note", out _), "Explicit object payload was replaced or lost.");
        Check(tasks[5].Payload.GetArrayLength() == 4 && tasks[5].Payload[2].ValueKind == JsonValueKind.False
            && tasks[6].Payload.GetString() == "保留字符串" && tasks[7].Payload.GetDouble() == 4.5
            && tasks[8].Payload.ValueKind == JsonValueKind.False, "Explicit payload JSON kinds changed or clone expired.");
        Check(probe.Last is { Fetched: 9, Succeeded: 9, Failed: 0 }, "Batch task counters differ.");
        PrivateLogs(probe);
    }

    public static async Task EmptyAndLegacyCompatibility()
    {
        int gets = 0;
        var seen = new ConcurrentQueue<TaskItem>();
        using var client = new HttpClient(new Handler((request, _) =>
        {
            Check(request.Method == HttpMethod.Get, "Unexpected HTTP execution.");
            var count = Interlocked.Increment(ref gets);
            if (count == 1) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            return Task.FromResult(Json(count switch
            {
                2 => "null", 3 => "[]", 4 => "{\"success\":true,\"data\":[]}",
                5 => "{\"success\":true,\"data\":null}",
                6 => "{\"Id\":\"legacy-object\",\"Type\":\"本地\",\"flat\":\"兼容\"}",
                7 => "[{\"id\":\"legacy-array\",\"PAYLOAD\":null}]", _ => "null"
            }));
        }));
        await using var runner = new TaskRunner(Options(), client, new Processor((task, _) => { seen.Enqueue(task); return Task.CompletedTask; }));
        var probe = new Probe(runner);
        using var stop = new CancellationTokenSource(); var run = runner.RunAsync(stop.Token);
        await Until(() => probe.Last.Succeeded == 2); await Stop(stop, run);
        Check(seen.Count == 2 && probe.Last is { Fetched: 2, Succeeded: 2, Failed: 0 }, "Empty or legacy responses created extra tasks.");
        Check(seen.First().Payload.GetProperty("flat").GetString() == "兼容" && seen.Last().Payload.ValueKind == JsonValueKind.Null,
            "Legacy case-insensitive object/array payload compatibility differs.");
        Check(!probe.Logs.Any(log => log.StartsWith("Fetch failed", StringComparison.Ordinal)), "Empty or legacy response was rejected.");
        PrivateLogs(probe);
    }

    public static async Task NoAvailableTasksPolling()
    {
        foreach (var (poll, fetch) in new[] { (80, 20), (20, 80) })
        {
            var options = Options();
            options.PollIntervalMs = poll;
            options.FetchIntervalMs = fetch;
            var watch = Stopwatch.StartNew();
            var requests = new ConcurrentQueue<long>();
            var seen = new ConcurrentQueue<TaskItem>();
            int gets = 0;
            using var client = new HttpClient(new Handler((request, _) =>
            {
                Check(request.Method == HttpMethod.Get, "An empty task list triggered an unexpected POST.");
                requests.Enqueue(watch.ElapsedMilliseconds);
                return Task.FromResult(Json(Interlocked.Increment(ref gets) switch
                {
                    1 => "{\"success\":true,\"data\":[{\"id\":1}]}",
                    2 => "{\"success\":false,\"data\":[],\"message\":\"没有可用任务\"}",
                    3 => "{\"SUCCESS\":false,\"DATA\":[],\"message\":\"private-message-sentinel\"}",
                    4 => "{\"success\":false,\"data\":[]}",
                    5 => "{\"success\":true,\"data\":[{\"id\":2}]}",
                    _ => "{\"success\":false,\"data\":[],\"message\":\"没有可用任务\"}"
                }));
            }));
            await using var runner = new TaskRunner(options, client,
                new Processor((task, _) => { seen.Enqueue(task); return Task.CompletedTask; }));
            var probe = new Probe(runner);
            using var stop = new CancellationTokenSource();
            var run = runner.RunAsync(stop.Token);
            await Until(() => probe.Last.Succeeded == 2);
            await Stop(stop, run);
            Check(seen.Select(task => task.Id).SequenceEqual(new[] { "1", "2" }),
                "No-task responses became tasks or prevented later task recovery.");
            Check(probe.Last is { Fetched: 2, Succeeded: 2, Failed: 0, UvSucceeded: 2, UvFailed: 0, Queued: 0, Active: 0, State: "Stopped" },
                "No-task polling reset counters, fabricated failures, or retained active work.");
            var times = requests.ToArray();
            Check(times.Length >= 5 && Enumerable.Range(1, 3).All(i => times[i + 1] - times[i] >= 60),
                "No-task responses skipped max(poll interval, fetch interval) pacing.");
            Check(!probe.Logs.Any(log => log.StartsWith("Fetch failed", StringComparison.Ordinal)
                || log.Contains("retry in", StringComparison.Ordinal) || log.Contains("没有可用任务", StringComparison.Ordinal)),
                "Normal no-task responses entered fetch-error backoff or exposed message text.");
            PrivateLogs(probe);
        }
    }

    public static async Task InvalidShapesAndRecovery()
    {
        var invalid = new List<string>
        {
            "{\"success\":false,\"message\":\"private-message-sentinel\",\"data\":[{\"id\":\"bad\"}]}",
            "{\"success\":false}", "{\"success\":false,\"data\":null}",
            "{\"success\":false,\"data\":{}}", "{\"success\":false,\"data\":\"[]\"}",
            "{\"success\":\"true\",\"data\":[{\"id\":\"bad\"}]}",
            "{\"success\":null,\"data\":[]}", "{\"success\":1,\"data\":[]}",
            "{\"success\":{},\"data\":[]}", "{\"success\":[],\"data\":[]}",
            "{\"success\":true}", "{\"success\":true,\"data\":{\"id\":\"bad\"}}",
            "{\"success\":true,\"data\":true}", "{\"success\":true,\"data\":42}",
            "{\"success\":true,\"data\":\"private-body-sentinel\"}"
        };
        foreach (var value in new[] { "null", "true", "1", "\"task\"", "[]" })
            invalid.Add("{\"success\":true,\"data\":[{\"id\":\"must-not-enqueue\"}," + value + "]}");
        foreach (var id in new[] { "null", "true", "false", "{}", "[]", "\"\"", "\" \\t\"", "1.5", "1.0", "1e0", "9223372036854775808", "-9223372036854775809" })
            invalid.Add("{\"success\":true,\"data\":[{\"id\":\"must-not-enqueue\"},{\"id\":" + id + "}]}");
        invalid.Add("{\"success\":true,\"data\":[{}]}");
        foreach (var uv in new[] { "0", "-1", "100001", "null", "true", "1.5", "{}", "[]", "\"bad\"" })
            invalid.Add("{\"success\":true,\"data\":[{\"id\":\"bad\",\"uv\":" + uv + "}]}");

        // Consecutive failures verify backoff; a normal success=false empty list
        // resets it between later invalid samples just like other no-work responses.
        const string noWork = "{\"success\":false,\"data\":[],\"message\":\"没有可用任务\"}";
        var responses = new List<string> { invalid[0], invalid[1], noWork };
        foreach (var sample in invalid.Skip(2)) { responses.Add(sample); responses.Add(noWork); }
        responses.Add("{\"success\":true,\"data\":[{\"id\":\"recovered\",\"payload\":{\"kept\":true}}]}");
        int gets = 0;
        var seen = new ConcurrentQueue<TaskItem>();
        using var client = new HttpClient(new Handler((request, _) =>
        {
            Check(request.Method == HttpMethod.Get, "Unexpected HTTP execution.");
            var index = Interlocked.Increment(ref gets) - 1;
            return Task.FromResult(Json(index < responses.Count ? responses[index] : "null"));
        }));
        await using var runner = new TaskRunner(Options(), client, new Processor((task, _) => { seen.Enqueue(task); return Task.CompletedTask; }));
        var probe = new Probe(runner);
        using var stop = new CancellationTokenSource(); var run = runner.RunAsync(stop.Token);
        await Until(() => probe.Last.Succeeded >= 1); await Stop(stop, run);
        Check(seen.Count == 1 && seen.Single().Id == "recovered" && seen.Single().Payload.GetProperty("kept").GetBoolean(),
            "Malformed response partially enqueued tasks or recovery failed.");
        Check(probe.Last is { Fetched: 1, Succeeded: 1, Failed: 0, UvFailed: 0 }, "Fetch errors created task/UV outcomes.");
        var errors = probe.Logs.Where(log => log.StartsWith("Fetch failed", StringComparison.Ordinal)).ToArray();
        Check(errors.Length == invalid.Count && errors.All(log => log.StartsWith("Fetch failed: JsonException;", StringComparison.Ordinal)),
            "Invalid envelope, task id, element, or UV did not follow the JSON fetch-error path.");
        Check(errors[0].Contains("retry in 1ms", StringComparison.Ordinal) && errors[1].Contains("retry in 2ms", StringComparison.Ordinal)
            && errors.Skip(2).All(log => log.Contains("retry in 1ms", StringComparison.Ordinal)),
            "Envelope errors did not use backoff or no-task responses failed to reset it.");
        PrivateLogs(probe);
    }

    public static async Task EnvelopeUvAliasesAndUpperBound()
    {
        const string body = """
            {"success":true,"data":[
              {"id":"priority","UV":"2","uvCount":3,"payload":{"uv":4}},
              {"id":"root-alias","UVCOUNT":"2"},
              {"id":"payload-alias","payload":{"UvCount":"2"}},
              {"id":"minimum","uv":1,"payload":null}
            ]}
            """;
        int gets = 0;
        var seen = new ConcurrentQueue<TaskItem>();
        using (var client = new HttpClient(new Handler((_, _) => Task.FromResult(Json(Interlocked.Increment(ref gets) == 1 ? body : "null")))))
        await using (var runner = new TaskRunner(Options(), client, new Processor((task, _) => { seen.Enqueue(task); return Task.CompletedTask; })))
        {
            var probe = new Probe(runner);
            using var stop = new CancellationTokenSource(); var run = runner.RunAsync(stop.Token);
            await Until(() => probe.Last.Succeeded == 4); await Stop(stop, run);
            Check(seen.Count == 7 && seen.Count(task => task.Id == "priority" && task.Uv == 2) == 2
                && seen.Count(task => task.Id == "root-alias" && task.Uv == 2) == 2
                && seen.Count(task => task.Id == "payload-alias" && task.Uv == 2) == 2
                && seen.Single(task => task.Id == "minimum").Uv == 1, "Envelope changed UV alias priority or minimum.");
            Check(probe.Last is { Fetched: 4, Succeeded: 4, Failed: 0, UvSucceeded: 7 }, "Envelope UV alias counters differ.");
        }
        var entered = new TaskCompletionSource<TaskItem>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var boundClient = new HttpClient(new Handler((_, _) => Task.FromResult(Json("{\"success\":true,\"data\":[{\"id\":0,\"uv\":100000}]}"))));
        var boundOptions = Options(); boundOptions.FetchIntervalMs = 60_000;
        await using var boundRunner = new TaskRunner(boundOptions, boundClient, new Processor(async (task, ct) =>
        {
            entered.TrySetResult(task); await Task.Delay(Timeout.Infinite, ct);
        }));
        var boundProbe = new Probe(boundRunner);
        using var boundStop = new CancellationTokenSource(); var boundRun = boundRunner.RunAsync(boundStop.Token);
        var maximum = await entered.Task; await Stop(boundStop, boundRun);
        Check(maximum.Id == "0" && maximum.Uv == 100000 && maximum.Context?.UvCount == 100000, "Envelope UV maximum was rejected or changed.");
        Check(boundProbe.Last is { Fetched: 1, Succeeded: 0, Failed: 0, UvSucceeded: 0, UvFailed: 0 }, "Canceled maximum UV fabricated parent outcomes.");
    }
}
