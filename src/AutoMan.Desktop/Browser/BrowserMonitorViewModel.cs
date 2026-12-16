using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows.Data;
using Prism.Commands;
using Prism.Mvvm;

namespace AutoMan.Desktop.Browser;

public sealed class BrowserRow(BrowserRun state) : BindableBase
{
    public BrowserRun Run { get; private set; } = state;
    public bool Active => Run.Ended == null;
    public string Source => Run.ConsumerId == 0 ? "调试" : $"#{Run.ConsumerId:00}";
    public string Uv => $"{Run.Uv} / {Run.UvCount}";
    public string Started => Run.Started.ToLocalTime().ToString("MM-dd HH:mm:ss");
    public string Mode => Run.Headless ? "无头" : "有头";
    public string Elapsed
    {
        get
        {
            var span = (Run.Ended ?? DateTimeOffset.Now) - Run.Started;
            return span.TotalHours >= 1 ? $"{(int)span.TotalHours}:{span:mm\\:ss}" : $"{span:mm\\:ss}";
        }
    }

    public void Update(BrowserRun run)
    {
        if (Run != run)
        {
            Run = run;
            RaisePropertyChanged(nameof(Run));
            RaisePropertyChanged(nameof(Active));
        }
        RaisePropertyChanged(nameof(Elapsed));
    }
}

public sealed class BrowserMonitorViewModel : BindableBase
{
    private readonly BrowserRuntime _runtime;
    private readonly ObservableCollection<BrowserRow> _rows = [];
    private BrowserRow? _selected;
    private string _query = "", _feedback = "", _active = "0", _launches = "", _cpu = "", _memory = "", _pressure = "";
    private bool _onlyActive;
    private long _lastRefresh;

    public BrowserMonitorViewModel(BrowserRuntime runtime)
    {
        _runtime = runtime;
        Runs = new ListCollectionView(_rows) { Filter = Matches };
        StopCommand = new DelegateCommand(Stop, () => Selected?.Active == true);
        ScreenshotCommand = new DelegateCommand(() => Open(Selected?.Run.Screenshot),
            () => Selected?.Run.Screenshot != null);
        DirectoryCommand = new DelegateCommand(() => Open(null));
    }

    public ListCollectionView Runs { get; }
    public DelegateCommand StopCommand { get; }
    public DelegateCommand ScreenshotCommand { get; }
    public DelegateCommand DirectoryCommand { get; }
    public string Query { get => _query; set { if (SetProperty(ref _query, value ?? "")) RefreshFilter(); } }
    public bool OnlyActive { get => _onlyActive; set { if (SetProperty(ref _onlyActive, value)) RefreshFilter(); } }
    public string Active { get => _active; private set => SetProperty(ref _active, value); }
    public string Launches { get => _launches; private set => SetProperty(ref _launches, value); }
    public string Cpu { get => _cpu; private set => SetProperty(ref _cpu, value); }
    public string Memory { get => _memory; private set => SetProperty(ref _memory, value); }
    public string Pressure { get => _pressure; private set => SetProperty(ref _pressure, value); }
    public string Feedback { get => _feedback; private set => SetProperty(ref _feedback, value); }
    public BrowserRow? Selected
    {
        get => _selected;
        set
        {
            if (!SetProperty(ref _selected, value)) return;
            Feedback = "";
            UpdateCommands();
        }
    }

    private void UpdateCommands()
    {
        StopCommand.RaiseCanExecuteChanged();
        ScreenshotCommand.RaiseCanExecuteChanged();
    }

    public void Refresh(bool force = false)
    {
        if (!force && Environment.TickCount64 - _lastRefresh < 500) return;
        _lastRefresh = Environment.TickCount64;
        var admission = _runtime.Admission;
        var resource = admission.Resources;
        var snapshot = _runtime.Snapshot();
        Active = snapshot.Count(s => s.Ended == null).ToString();
        Launches = $"{admission.Launching} / {admission.Limit}";
        Cpu = resource.CpuPercent is int cpu ? $"{cpu}%" : "—";
        Memory = resource.AvailableMb is long mb ? $"{mb / 1024d:F1} GB" : "—";
        Pressure = resource.PauseReason == null ? "" : $"{resource.PauseReason}，暂停领取与启动，资源恢复后自动继续。";

        var existing = _rows.ToDictionary(row => row.Run.Id);
        var keep = snapshot.Select(item => item.Id).ToHashSet();
        for (var i = _rows.Count - 1; i >= 0; --i)
            if (!keep.Contains(_rows[i].Run.Id)) _rows.RemoveAt(i);
        bool filterChanged = false;
        var previous = Selected;
        for (var i = 0; i < snapshot.Length; i++)
        {
            var run = snapshot[i];
            if (!existing.TryGetValue(run.Id, out var row)) _rows.Insert(i, new BrowserRow(run));
            else
            {
                if (row.Run != run || row.Active)
                {
                    filterChanged |= row.Run != run;
                    row.Update(run);
                }
                if (_rows[i] != row) _rows.Move(_rows.IndexOf(row), i);
            }
        }
        if (filterChanged && (OnlyActive || Query.Length > 0)) Runs.Refresh();
        if (previous != null && Runs.Contains(previous)) Selected = previous;
        if (Selected == null && Runs.Count > 0) Selected = (BrowserRow)Runs.GetItemAt(0);
        UpdateCommands();
    }

    private void RefreshFilter()
    {
        Runs.Refresh();
        if (Selected == null || !Runs.Contains(Selected))
            Selected = Runs.Count == 0 ? null : (BrowserRow)Runs.GetItemAt(0);
    }

    private bool Matches(object item)
    {
        if (item is not BrowserRow row || OnlyActive && !row.Active) return false;
        var run = row.Run;
        return Query.Length == 0 || $"{run.TaskId} {run.Id} {run.Id:N} {row.Source} {run.Host} {run.Stage} {run.Status} {run.Detail}"
            .Contains(Query.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private void Stop()
    {
        if (Selected is not { Active: true } row) return;
        Feedback = _runtime.Stop(row.Run.Id) ? "已请求停止本次执行" : "执行已结束";
    }

    private void Open(string? screenshot)
    {
        try
        {
            var path = Path.GetFullPath(BrowserRuntime.DirectoryPath);
            Directory.CreateDirectory(path);
            if (screenshot != null)
            {
                if (!string.Equals(Path.GetDirectoryName(Path.GetFullPath(screenshot)), path, StringComparison.OrdinalIgnoreCase)
                    || !screenshot.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || !File.Exists(screenshot))
                    throw new IOException();
                path = screenshot;
            }
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            Feedback = "";
        }
        catch (Exception) { Feedback = "无法打开诊断文件，请确认文件仍在保留期内。"; }
    }
}
