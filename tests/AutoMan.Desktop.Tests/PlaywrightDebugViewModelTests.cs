using System.IO;
using System.Windows.Threading;
using AutoMan.Desktop.Browser;
using AutoMan.Desktop.Configuration;
using Serilog;

public static class PlaywrightDebugViewModelTests
{
    public static Task InputAndErrors() => OnDispatcher(async (vm, _, service) =>
    {
        foreach (var input in new[] { "", "{", "file:///sample", "https://user:password@fixture.test/",
                   """{"url":"http://127.0.0.1","steps":[{"action":"missing"}]}""" })
        {
            vm.Input = input;
            vm.RunCommand.Execute();
            Assert(vm.Validation.Length > 0 && service.Requests.Count == 0 && vm.CanEdit,
                "Invalid input reached the browser or omitted inline feedback.");
        }

        vm.SampleCommand.Execute();
        service.Fail = true;
        vm.RunCommand.Execute();
        await Until(() => vm.CanEdit);
        var request = service.Requests.Single();
        Assert(vm.Validation.Length == 0 && request.Task.Payload.GetProperty("steps").GetArrayLength() > 0,
            "Sample task did not pass local validation.");
        var messages = vm.Logs.Cast<PlaywrightDebugViewModel.OutputLine>().Select(line => line.Message).ToArray();
        Assert(messages.Contains("页面操作失败") && messages.All(message => !message.Contains("SECRET_SENTINEL")) &&
            vm.Status == "调试失败", "The service's safe error was lost or raw exception details were displayed.");
    });

    public static Task SessionLifecycle() => OnDispatcher(async (vm, store, service) =>
    {
        vm.Input = "https://fixture.test/";
        vm.Headless = true;
        vm.Mobile = false;
        vm.RecordTrace = true;
        vm.KeepOpen = true;
        vm.RunCommand.Execute();
        vm.BlankCommand.Execute();
        Assert(!vm.CanEdit && !vm.RunCommand.CanExecute() && vm.StopCommand.CanExecute(),
            "Run commands were left enabled.");
        var request = service.Requests.Single();
        Assert(request is { Blank: false, Headless: true, KeepOpen: true, Options: { Mobile: false, RecordTrace: true } } &&
            request.Task.Payload.GetProperty("url").GetString() == vm.Input && !store.Current.RecordTrace,
            "The request lost its options or changed stored defaults.");
        await Until(vm.CaptureCommand.CanExecute);
        var previous = vm.Viewport;
        await Task.Run(() => store.Save(store.Current with { Width = 428, Height = 926 }));
        Assert(vm.Viewport == previous && vm.RecordTrace, "A background update changed the running session.");
        vm.Filter = "网络";
        Assert(vm.Logs.Count == 1, "Category filter selected unrelated messages.");
        vm.Query = "test-result";
        Assert(vm.Logs.Count == 0, "Search ignored the category filter.");
        vm.Filter = "结果";
        Assert(vm.Logs.Count == 1, "Result filter ignored an extracted value.");
        vm.Query = "";
        vm.Filter = "文件";
        vm.CaptureCommand.Execute();
        await Until(vm.OpenScreenshotCommand.CanExecute);
        Assert(vm.Logs.Count == 1, "A manual screenshot was missing or displayed twice.");

        await Task.WhenAll(Task.Run(vm.StopAsync), vm.StopAsync());
        Assert(vm.CanEdit && !vm.CaptureCommand.CanExecute() && vm.Status == "已停止" &&
            vm.Viewport.Contains("428 × 926") && !vm.RecordTrace, "Stop did not reset controls and adopt pending defaults.");
        vm.Input = "invalid";
        vm.KeepOpen = false;
        vm.BlankCommand.Execute();
        Assert(service.Requests.Count == 2 && service.Requests.Last() is { Blank: true, KeepOpen: true },
            "Blank launch failed after restart or attempted to use the task input.");
        vm.StopCommand.Execute();
        await Until(() => vm.CanEdit);
        vm.Filter = "全部";
        vm.ClearCommand.Execute();
        Assert(vm.Logs.Count == 0, "Clearing the view retained output.");
    });

    private static Task OnDispatcher(Func<PlaywrightDebugViewModel, BrowserSettingsStore, FakeService, Task> test)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    using var directory = new TestDirectory();
                    var path = Path.Combine(directory.Path, "application.json");
                    File.WriteAllText(path, "{}");
                    var store = new BrowserSettingsStore(ApplicationConfiguration.Load(path), Log.Logger);
                    var service = new FakeService();
                    var vm = new PlaywrightDebugViewModel(service, store, dispatcher);
                    try { await test(vm, store, service); }
                    finally { await vm.StopAsync(); }
                }
                catch (Exception ex) { done.TrySetException(ex); }
                finally { dispatcher.InvokeShutdown(); }
            });
            Dispatcher.Run();
            done.TrySetResult();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }

    private static async Task Until(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        while (!condition()) await Task.Delay(10, timeout.Token);
    }

    private static void Assert(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    private sealed class FakeService : IBrowserDebugService
    {
        public List<DebugRequest> Requests { get; } = [];
        public bool Fail { get; set; }
        private Action<DebugEvent>? _report;

        public async Task RunAsync(DebugRequest request, Action<DebugEvent> report, CancellationToken token)
        {
            Requests.Add(request);
            _report = report;
            await Task.Run(() =>
            {
                if (Fail)
                {
                    report(new DebugEvent("错误", "页面操作失败"));
                    throw new InvalidOperationException("SECRET_SENTINEL");
                }
                report(new DebugEvent("阶段", "浏览器已就绪"));
                report(new DebugEvent("网络", "200 GET"));
                report(new DebugEvent("结果", "TEST-RESULT"));
            }, token);
            await Task.Delay(Timeout.Infinite, token);
        }

        public Task<string> CaptureAsync(CancellationToken token)
        {
            Directory.CreateDirectory(BrowserRuntime.DirectoryPath);
            var path = Path.Combine(BrowserRuntime.DirectoryPath, "mock.png");
            File.WriteAllBytes(path, []);
            _report!(new DebugEvent("文件", path));
            return Task.FromResult(path);
        }
    }
}
