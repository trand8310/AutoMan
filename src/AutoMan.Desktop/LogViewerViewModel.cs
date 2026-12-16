using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Windows.Data;
using Prism.Commands;
using Prism.Mvvm;

namespace AutoMan.Desktop;

/// <summary>The viewer owns its filter and frozen snapshot. The workbench keeps its unfiltered log.</summary>
public sealed class LogViewerViewModel : BindableBase
{
    private readonly ObservableCollection<LogEntry> _source;
    private ListCollectionView _entries;
    private LogEntry? _selectedEntry;
    private string _level = "全部级别", _query = "", _notice = "";
    private bool _active = true, _paused;

    public LogViewerViewModel(ObservableCollection<LogEntry> logs, DelegateCommand openLogsCommand, DelegateCommand clearLogsCommand)
    {
        _source = logs;
        _entries = new ListCollectionView(logs);
        OpenLogsCommand = openLogsCommand;
        ClearLogsCommand = clearLogsCommand;
        PauseCommand = new DelegateCommand(TogglePause);
    }

    public DelegateCommand OpenLogsCommand { get; }
    public DelegateCommand ClearLogsCommand { get; }
    public DelegateCommand PauseCommand { get; }
    public ListCollectionView Entries => _entries;
    public IReadOnlyList<string> Levels { get; } = ["全部级别", "INFO", "WARN", "ERROR"];
    public bool IsPaused => _paused;
    public string Notice { get => _notice; set => SetProperty(ref _notice, value); }

    public string Level
    {
        get => _level;
        set { if (SetProperty(ref _level, value ?? Levels[0])) ApplyFilter(); }
    }

    public string Query
    {
        get => _query;
        set { if (SetProperty(ref _query, value ?? "")) ApplyFilter(); }
    }

    public LogEntry? SelectedEntry
    {
        get => _selectedEntry;
        set
        {
            if (!SetProperty(ref _selectedEntry, value)) return;
            RaisePropertyChanged(nameof(SelectedLine));
            Notice = "";
        }
    }

    public string SelectedLine => SelectedEntry is { } entry ? Format(entry) : "";

    public string[] GetExportLines() => Entries.Cast<LogEntry>().Select(Format).ToArray();

    private static string Format(LogEntry entry) => $"{entry.Time}  [{entry.Level}]  {entry.Message}";

    private void ApplyFilter()
    {
        Notice = "";
        var keyword = Query.Trim();
        var allLevels = Level == Levels[0];
        Entries.Filter = allLevels && keyword.Length == 0 ? null : item =>
            item is LogEntry log && (allLevels || log.Level.Equals(Level, StringComparison.OrdinalIgnoreCase)) &&
            (log.Message.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
             log.Time.Contains(keyword, StringComparison.Ordinal) ||
             log.Level.Contains(keyword, StringComparison.OrdinalIgnoreCase));
        if (SelectedEntry is not null && !Entries.Contains(SelectedEntry)) SelectedEntry = null;
    }

    // Avoid processing hundreds of add/remove notifications per tick while another page is open.
    public void SetActive(bool value)
    {
        if (_active == value) return;
        _active = value;
        if (!IsPaused) ReplaceView();
    }

    private void TogglePause()
    {
        _paused = !_paused;
        if (_paused) _source.CollectionChanged += OnPausedSourceChanged;
        else _source.CollectionChanged -= OnPausedSourceChanged;
        RaisePropertyChanged(nameof(IsPaused));
        ReplaceView();
    }

    private void OnPausedSourceChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // An explicit clear from either page should clear the snapshot too.
        if (e.Action == NotifyCollectionChangedAction.Reset) ReplaceView();
    }

    private void ReplaceView()
    {
        var previous = _entries;
        var selection = SelectedEntry;
        _entries = new ListCollectionView(_paused ? _source.ToArray() : _active ? _source : Array.Empty<LogEntry>());
        ApplyFilter();
        RaisePropertyChanged(nameof(Entries));
        previous.DetachFromSourceCollection();
        SelectedEntry = selection is not null && Entries.Contains(selection) ? selection : null;
    }
}
