using System.IO;
using System.Text.Json;
using AutoMan.Desktop.Browser;
using AutoMan.Desktop.Configuration;
using Serilog;

namespace AutoMan.Desktop.Tests;

internal static class BrowserMonitorTests
{
    public static async Task LaunchLimits()
    {
        using var directory = new TestDirectory();
        var store = new BrowserSettingsStore(ApplicationConfiguration.Load(), Log.Logger);
        var options = new BrowserOptions { LaunchConcurrency = 1, MinAvailableMemoryMb = 0 };
        store.Save(options);
        var admission = new BrowserAdmission(store);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var first = await admission.EnterLaunchAsync(deadline.Token);
        var next = admission.EnterLaunchAsync(deadline.Token);
        Check(!next.IsCompleted && admission.Launching == 1, "Launch limit was not enforced.");
        store.Save(options with { LaunchConcurrency = 2 });
        using var second = await next.WaitAsync(deadline.Token);
        Check(admission.Launching == 2, "Increasing the live limit didn't release a waiting launch.");

        store.Save(options);
        first.Dispose();
        using var cancel = new CancellationTokenSource();
        var pending = admission.EnterLaunchAsync(cancel.Token);
        Check(!pending.IsCompleted && admission.Launching == 1, "Lowering the limit admitted an extra launch.");
        await cancel.CancelAsync();
        try { using var unexpected = await pending; throw new InvalidOperationException("A canceled wait obtained a slot."); }
        catch (OperationCanceledException) { }
        second.Dispose();
        Check(admission.Launching == 0, "Cancellation leaked a slot.");
        store.Save(options with { MinAvailableMemoryMb = int.MaxValue });
        var blocked = new BrowserAdmission(store);
        var resourceWait = blocked.WaitForResourcesAsync(cancel.Token);
        Check(blocked.Resources.PauseReason != null && resourceWait.IsCanceled,
            "Memory pressure didn't pause admission or ignored shutdown.");
    }

    public static Task HistoryAndFilters()
    {
        using var directory = new TestDirectory();
        var store = new BrowserSettingsStore(ApplicationConfiguration.Load(), Log.Logger);
        var path = BrowserRuntime.DirectoryPath;
        Directory.CreateDirectory(path);
        var now = DateTimeOffset.Now;
        var id = Guid.NewGuid();
        var run = new BrowserRun(id, 2, "workflow-42", 2, 3, true, "fixture.invalid", now.AddSeconds(-5),
            "断言文本", "失败", "断言未通过", now);
        var rows = Enumerable.Range(0, 350).Select(i => JsonSerializer.Serialize(run with
        {
            Id = Guid.NewGuid(), TaskId = $"old-{i}", Host = "other.invalid", Status = "已完成"
        })).Append(JsonSerializer.Serialize(run)).Append("{broken");
        File.WriteAllLines(Path.Combine(path, $"runs-{now:yyyyMMdd}.jsonl"), rows);
        var capture = Path.Combine(path, $"{id:N}_{Guid.NewGuid():N}.png");
        var unrelated = Path.Combine(path, $"{id:N}_notes.png");
        foreach (var file in new[] { capture, unrelated })
        {
            File.WriteAllText(file, "");
            File.SetLastWriteTime(file, DateTime.Now.AddDays(-10));
        }
        var runtime = new BrowserRuntime(new BrowserAdmission(store), store, Log.Logger);
        Check(!File.Exists(capture) && File.Exists(unrelated), "Retention removed unrelated files or missed an expired capture.");
        var monitor = new BrowserMonitorViewModel(runtime);
        monitor.Refresh(force: true);
        Check(monitor.Runs.Count == 300 && monitor.Selected?.Run.Id == id && !monitor.StopCommand.CanExecute(),
            "The latest history entry was missing or a finished run could be stopped.");
        monitor.Query = "FIXTURE";
        Check(monitor.Runs.Count == 1 && monitor.Selected?.Uv == "2 / 3", "Filtering lost details.");
        monitor.OnlyActive = true;
        Check(monitor.Runs.Count == 0 && monitor.Selected == null, "Stale selection after filtering.");
        monitor.OnlyActive = false;
        monitor.Query = id.ToString();
        Check(monitor.Runs.Count == 1 && monitor.Selected?.Run.Id == id, "The displayed execution ID was not searchable.");
        return Task.CompletedTask;
    }

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }
}
