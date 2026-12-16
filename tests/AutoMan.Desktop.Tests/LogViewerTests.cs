using System.Collections.ObjectModel;
using System.Windows.Data;
using System.Windows.Threading;
using Prism.Commands;

namespace AutoMan.Desktop.Tests;

internal static class LogViewerTests
{
    public static Task Run()
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                CheckViewer();
                completed.SetResult();
            }
            catch (Exception ex) { completed.SetException(ex); }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completed.Task;
    }

    private static void CheckViewer()
    {
        var warning = new LogEntry("12:00:01.321", "WARN", "任务 Case17 等待元素");
        ObservableCollection<LogEntry> source =
        [
            new("12:00:00.123", "INFO", "任务 Case17 打开页面"),
            warning,
            new("12:00:03.000", "ERROR", "任务 Case19 超时")
        ];
        var home = CollectionViewSource.GetDefaultView(source);
        var opened = false;
        var viewer = new LogViewerViewModel(source, new DelegateCommand(() => opened = true), new DelegateCommand(source.Clear));
        viewer.OpenLogsCommand.Execute();
        Check(opened, "Open logs command was not forwarded.");
        viewer.Query = " case17 ";
        Check(viewer.Entries.Count == 2 && home.Cast<LogEntry>().SequenceEqual(source) && home.Filter is null,
            "Search failed or changed the home page's default collection view.");
        viewer.Level = "WARN";
        viewer.SelectedEntry = warning;
        var exported = viewer.GetExportLines();
        Check(exported.SequenceEqual(["12:00:01.321  [WARN]  任务 Case17 等待元素"]) && viewer.SelectedLine == exported[0],
            "The filtered export or selected log line was incomplete.");

        viewer.PauseCommand.Execute();
        source.Remove(warning);
        var recent = new LogEntry("12:00:05.456", "WARN", "任务 Case17 完成");
        source.Add(recent);
        Check(viewer.IsPaused && viewer.GetExportLines().SequenceEqual(exported) && home.Contains(recent),
            "Pausing should preserve the displayed snapshot and leave the home page live.");
        viewer.Query = "321";
        Check(viewer.Entries.Count == 1, "Time search did not work within a paused snapshot.");
        viewer.Level = "ERROR";
        viewer.Query = "超时";
        Check(viewer.Entries.Count == 1 && viewer.SelectedLine == "", "Paused filtering retained a stale selection.");
        viewer.PauseCommand.Execute();
        viewer.Level = viewer.Levels[0];
        viewer.Query = "";
        Check(!viewer.IsPaused && viewer.Entries.Cast<LogEntry>().SequenceEqual(source), "Resume did not resynchronize.");

        viewer.SetActive(false);
        source.Add(new("12:00:06.789", "INFO", "后台任务"));
        Check(viewer.Entries.IsEmpty && home.Contains(source[^1]), "A hidden viewer continued processing live events.");
        viewer.SetActive(true);
        Check(viewer.Entries.Cast<LogEntry>().SequenceEqual(source), "Returning to the log page lost updates.");
        viewer.PauseCommand.Execute();
        viewer.SelectedEntry = recent;
        viewer.ClearLogsCommand.Execute();
        Check(viewer.IsPaused && home.IsEmpty && viewer.Entries.IsEmpty && viewer.SelectedEntry is null,
            "Clearing the list did not clear the paused snapshot.");
        viewer.PauseCommand.Execute();
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
