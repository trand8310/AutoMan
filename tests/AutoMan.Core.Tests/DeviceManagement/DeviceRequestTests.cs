using System.Net;
using System.Text.Json;
using AutoMan.Core;

internal static class DeviceRequestTests
{
    public static async Task TypeFollowsTask()
    {
        var options = new RunnerOptions
        {
            DemoMode = false, ConsumerCount = 1, FetchIntervalMs = 60_000,
            FetchUrl = "https://fixture.test/tasks",
            DeviceUrl = "https://fixture.test/api/getdev.php?count=1&TYPE=android&type=ios&other=a%26b"
        };
        using var handler = new DeviceFixture();
        using var client = new HttpClient(handler);
        var processor = new Capture();
        await using var runner = new TaskRunner(options, client, processor);
        using var stop = new CancellationTokenSource();
        var run = runner.RunAsync(stop.Token);
        try { await processor.Finished.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
        finally { stop.Cancel(); await run; }

        var expectedQueries = new[] { "android", "android", "ios", "ios", "android" }
            .Select(type => $"?count=1&other=a%26b&type={type}");
        Assert(handler.DeviceQueries.SequenceEqual(expectedQueries),
            "The device request did not preserve the query or select the platform for each UV.");
        (string, string?)[] expectedDevices =
        [
            ("android", "android"), ("android", "android"), ("ios", "ios"),
            ("legacy", "ios"), ("numeric", "android"), ("unknown", null), ("missing", null)
        ];
        Assert(processor.Tasks.SequenceEqual(expectedDevices),
            "Tasks did not receive their own device response or skip an unsupported platform.");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private sealed class DeviceFixture : HttpMessageHandler
    {
        public List<string> DeviceQueries { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath == "/tasks")
                return Reply("""
                    {"success":true,"data":[
                      {"id":"android","client":"1|","uv":2},
                      {"id":"ios","client":"4|","payload":{"client":"1|"}},
                      {"id":"legacy","payload":{"client":"4|"}},
                      {"id":"numeric","client":1},
                      {"id":"unknown","client":"9|"},
                      {"id":"missing"}
                    ]}
                    """);

            if (request.Method != HttpMethod.Get || uri.AbsolutePath != "/api/getdev.php")
                throw new InvalidOperationException("Unexpected device request.");
            DeviceQueries.Add(uri.Query);
            return Reply(uri.Query.EndsWith("type=ios", StringComparison.Ordinal)
                ? """{"platform":"ios"}""" : """{"platform":"android"}""");
        }

        private static Task<HttpResponseMessage> Reply(string body) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
    }

    private sealed class Capture : ITaskProcessor
    {
        public List<(string TaskId, string? DeviceType)> Tasks { get; } = [];
        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task ProcessAsync(TaskItem task, CancellationToken cancellationToken)
        {
            Tasks.Add((task.Id, task.Context?.Device?.GetProperty("platform").GetString()));
            if (Tasks.Count == 7) Finished.TrySetResult();
            return Task.CompletedTask;
        }
    }
}
