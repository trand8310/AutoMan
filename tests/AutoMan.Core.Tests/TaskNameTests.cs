using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using AutoMan.Core;

internal static class TaskNameTests
{
    private static RunnerOptions Options() => new()
    {
        DemoMode = false, FetchUrl = "https://fixture.test/fetch", ExecuteUrl = "https://fixture.test/execute",
        ConsumerCount = 1, QueueCapacity = 2, PollIntervalMs = 10
    };
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
        { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    private static async Task Until(Func<bool> condition)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.ElapsedMilliseconds > 5000) throw new Exception("TaskName test timed out.");
            await Task.Delay(5);
        }
    }

    public static Task Validation()
    {
        Check(new RunnerOptions().TaskName == "", "TaskName default changed legacy protocol.");
        var options = Options();
        options.TaskName = new string('名', 256);
        options.Validate();
        options.TaskName = null!;
        options.Validate();
        options.FetchUrl = "https://fixture.test/jobs/{taskName}?name={taskName}#section";
        options.Validate();
        foreach (var invalid in new[] { new string('x', 257) }.Concat(
            Enumerable.Range(0, 160).Select(i => (char)i).Where(char.IsControl).Select(c => "before" + c + "after")))
        {
            var store = new RuntimeOptionsStore(options);
            var update = store.Current;
            update.TaskName = invalid;
            var rejected = false;
            try { store.Update(update); }
            catch (ArgumentException error) { rejected = error.ParamName == nameof(RunnerOptions.TaskName); }
            Check(rejected && store.Version == 0, "Invalid TaskName was accepted/published.");
        }
        options.FetchUrl = "relative/{taskName}";
        var badUrl = false;
        try { options.Validate(); } catch (ArgumentException error) { badUrl = error.ParamName == nameof(RunnerOptions.FetchUrl); }
        Check(badUrl, "Fetch template skipped absolute HTTP URL validation.");
        return Task.CompletedTask;
    }

    public static async Task UrlContract()
    {
        const string root = "https://fixture.test";
        const string name = "中文 space&?/#";
        const string encoded = "%E4%B8%AD%E6%96%87%20space%26%3F%2F%23";
        var cases = new (string Url, string? Name, string Expected)[]
        {
            (root + "/legacy?x=%2f+keep&&taskName=old#frag%20ment", "", root + "/legacy?x=%2f+keep&&taskName=old#frag%20ment"),
            (root + "/legacy?x=%2f#frag", null, root + "/legacy?x=%2f#frag"),
            (root + "/fetch", name, root + "/fetch?taskName=" + encoded),
            (root + "/fetch?x=a%20b&y=%26+%2f#frag%20ment", name, root + "/fetch?x=a%20b&y=%26+%2f&taskName=" + encoded + "#frag%20ment"),
            (root + "/fetch#frag?taskName=not-query", name, root + "/fetch?taskName=" + encoded + "#frag?taskName=not-query"),
            (root + "/fetch?x=1&TASKNAME=old&y=2&taskname=duplicate#f", name, root + "/fetch?x=1&taskName=" + encoded + "&y=2#f"),
            (root + "/fetch?task%4Eame=old&taskNameSuffix=keep#f", name, root + "/fetch?taskName=" + encoded + "&taskNameSuffix=keep#f"),
            (root + "/fetch?taskName#f", name, root + "/fetch?taskName=" + encoded + "#f"),
            (root + "/fetch?", name, root + "/fetch?taskName=" + encoded),
            (root + "/fetch?x=1&", name, root + "/fetch?x=1&taskName=" + encoded),
            (root + "/fetch?name={taskName}&taskName=leave#f", name, root + "/fetch?name=" + encoded + "&taskName=leave#f"),
            (root + "/jobs/{taskName}/items?name={taskName}#f", name, root + "/jobs/" + encoded + "/items?name=" + encoded + "#f"),
            (root + "/jobs/{taskName}?name={taskName}#f", "", root + "/jobs/?name=#f"),
            (root + "/fetch?name={taskName}", null, root + "/fetch?name="),
            (root + "/fetch?x=%7BtaskName%7D", name, root + "/fetch?x=%7BtaskName%7D&taskName=" + encoded)
        };
        foreach (var item in cases)
        {
            var seen = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var options = Options(); options.FetchUrl = item.Url; options.TaskName = item.Name!;
            using var client = new HttpClient(new Handler(async (request, ct) =>
            {
                seen.TrySetResult(request.RequestUri!.OriginalString);
                Check(request.Method == HttpMethod.Get && request.Content is null, "Filter changed fetch method/body.");
                await Task.Delay(Timeout.Infinite, ct);
                return Json("null");
            }));
            await using var runner = new TaskRunner(options, client);
            using var stop = new CancellationTokenSource();
            var run = runner.RunAsync(stop.Token);
            var actual = await seen.Task;
            stop.Cancel(); await run;
            Check(actual == item.Expected, $"Fetch URL mismatch. Expected {item.Expected}; actual {actual}");
        }
    }

    public static async Task FetchOnly()
    {
        var options = Options(); options.TaskName = "private-task-name-sentinel";
        options.ResultUrl = "https://fixture.test/result?x=1#f";
        options.IpUrl = "https://fixture.test/ip?x=1#f";
        options.DeviceUrl = "https://fixture.test/device?x=1#f";
        var calls = new ConcurrentQueue<(string Url, string Body)>();
        int fetches = 0;
        using var client = new HttpClient(new Handler(async (request, ct) =>
        {
            calls.Enqueue((request.RequestUri!.OriginalString, request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct)));
            if (request.RequestUri.AbsolutePath == "/fetch")
                return Interlocked.Increment(ref fetches) == 1 ? Json("{\"id\":\"one\",\"payload\":{}}") : Json("null");
            return Json("{}");
        }));
        await using var runner = new TaskRunner(options, client);
        var probe = new Probe(runner);
        using var stop = new CancellationTokenSource();
        var run = runner.RunAsync(stop.Token);
        await Until(() => calls.Any(x => x.Url == options.ResultUrl));
        stop.Cancel(); await run;
        Check(calls.Any(x => x.Url == options.IpUrl) && calls.Any(x => x.Url == options.DeviceUrl)
            && calls.Any(x => x.Url == options.ExecuteUrl), "Resource/POST URLs changed.");
        Check(calls.Where(x => !x.Url.Contains("/fetch")).All(x => !x.Url.Contains("taskName") && !x.Body.Contains(options.TaskName)
            && !x.Body.Contains("\"name\"") && !x.Body.Contains("\"taskName\"")), "Filter leaked to non-fetch URL or wire model.");
        Check(probe.Logs.All(x => !x.Contains(options.TaskName) && !x.Contains("https://")), "Logs exposed name/full URL.");
    }

    public static async Task HotFetchAndQueue()
    {
        var options = Options(); options.TaskName = "old-private-name";
        var store = new RuntimeOptionsStore(options);
        var entered = Signal(); var releaseFetch = Signal(); var releaseExecution = Signal();
        var fetchUrls = new ConcurrentQueue<string>();
        var executed = new ConcurrentQueue<string>();
        int fetches = 0, active = 0, peak = 0;
        using var client = new HttpClient(new Handler(async (request, ct) =>
        {
            Check(request.Method == HttpMethod.Get, "Unexpected POST with local processor.");
            fetchUrls.Enqueue(request.RequestUri!.OriginalString);
            if (Interlocked.Increment(ref fetches) != 1) return Json("null");
            entered.TrySetResult();
            await releaseFetch.Task.WaitAsync(ct);
            Check(!ct.IsCancellationRequested && request.RequestUri.OriginalString.EndsWith("taskName=old-private-name"), "Update altered/canceled in-flight fetch.");
            return Json("[{\"id\":\"a\"},{\"id\":\"b\"},{\"id\":\"c\"},{\"id\":\"d\"}]");
        }));
        var processor = new Processor(async (task, ct) =>
        {
            var current = Interlocked.Increment(ref active);
            Interlocked.Exchange(ref peak, Math.Max(Volatile.Read(ref peak), current));
            try { await releaseExecution.Task.WaitAsync(ct); executed.Enqueue(task.Id); }
            finally { Interlocked.Decrement(ref active); }
        });
        await using var runner = new TaskRunner(options, client, processor, store);
        var probe = new Probe(runner);
        using var stop = new CancellationTokenSource();
        var run = runner.RunAsync(stop.Token);
        await entered.Task;
        var update = store.Current; update.TaskName = "new-private-name"; store.Update(update);
        update.TaskName = "mutated-after-publication";
        releaseFetch.TrySetResult();
        await Until(() => probe.Last is { Fetched: 4, Active: 1, Queued: 2 });
        update = store.Current; update.TaskName = "latest-private-name"; store.Update(update);
        await Task.Delay(80);
        Check(probe.Last is { Fetched: 4, Succeeded: 0, Active: 1, Queued: 2 } && fetches == 1, "Name update restarted engine or discarded queue/backpressure.");
        releaseExecution.TrySetResult();
        await Until(() => probe.Last.Succeeded == 4 && fetches >= 2);
        stop.Cancel(); await run;
        Check(fetchUrls.First().EndsWith("taskName=old-private-name") && fetchUrls.Skip(1).All(x => x.EndsWith("taskName=latest-private-name")), "Subsequent fetch did not use latest name snapshot.");
        Check(executed.SequenceEqual(new[] { "a", "b", "c", "d" }) && peak == 1
            && probe.Snapshots.All(x => x.Active <= 1 && x.Queued <= 2), "Consumers/queue changed or tasks were duplicated/lost.");
        Check(probe.Logs.Count(x => x.StartsWith("Started:")) == 1 && probe.Logs.All(x => !x.Contains("private-name") && !x.Contains("https://")), "Engine restarted or private filter logged.");
    }

    public static async Task NameUpdatePreservesPacing()
    {
        foreach (var executionPacing in new[] { false, true })
        {
            var options = Options(); options.TaskName = "before";
            options.FetchIntervalMs = executionPacing ? 0 : 600;
            options.ExecutionIntervalMs = executionPacing ? 600 : 0;
            var store = new RuntimeOptionsStore(options);
            var times = new ConcurrentQueue<long>();
            var clock = Stopwatch.StartNew();
            int fetches = 0;
            using var client = new HttpClient(new Handler((_, _) =>
            {
                var count = Interlocked.Increment(ref fetches);
                if (!executionPacing) times.Enqueue(clock.ElapsedMilliseconds);
                return Task.FromResult(executionPacing && count == 1 ? Json("[{\"id\":\"a\"},{\"id\":\"b\"}]") : Json("null"));
            }));
            var processor = new Processor((_, _) => { times.Enqueue(clock.ElapsedMilliseconds); return Task.CompletedTask; });
            await using var runner = new TaskRunner(options, client, processor, store);
            using var stop = new CancellationTokenSource();
            var run = runner.RunAsync(stop.Token);
            await Until(() => times.Count == 1);
            await Task.Delay(100);
            var update = store.Current; update.TaskName = "after"; store.Update(update);
            await Task.Delay(150);
            Check(times.Count == 1, "Name-only update skipped positive pacing wait.");
            await Until(() => times.Count >= 2);
            stop.Cancel(); await run;
            var captured = times.ToArray();
            Check(captured[1] - captured[0] >= 540, "Name-only update shortened original-start pacing.");
        }
    }
}
