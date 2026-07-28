using System.Collections.ObjectModel;
using System.Windows.Input;
using AppTun.Core.Logging;
using AppTun.WinUI.Infrastructure;
using AppTun.WinUI.Services;

namespace AppTun.WinUI.ViewModels;

public enum LogMode { Normal, Expert }

internal sealed class LogsViewModel : ObservableObject, IDisposable
{
    private readonly ILogService _logs;
    private readonly IClipboardService _clipboard;
    private readonly IUiDispatcher _dispatcher;
    private readonly IFilePickerService _filePicker;
    private LogMode _mode = LogMode.Normal;
    private bool _subscribed;
    private bool _hasEntries;
    private bool _hasFilteredEntries;

    public LogsViewModel(ILogService logs, IClipboardService clipboard, IUiDispatcher dispatcher, IFilePickerService filePicker)
    {
        _logs = logs;
        _clipboard = clipboard;
        _dispatcher = dispatcher;
        _filePicker = filePicker;
        ClearCommand = new RelayCommand(Clear, () => HasEntries);
        CopyAllCommand = new RelayCommand(CopyAll, () => HasFilteredEntries);
        ExportCommand = new AsyncRelayCommand(ExportAsync);
    }

    public ObservableCollection<AppLogEntry> Entries { get; } = [];
    public ObservableCollection<AppLogEntry> FilteredEntries { get; } = [];
    public ICommand ClearCommand { get; }
    public ICommand CopyAllCommand { get; }
    public ICommand ExportCommand { get; }

    public LogMode Mode
    {
        get => _mode;
        set
        {
            if (!SetProperty(ref _mode, value)) return;
            RebuildFilteredEntries();
            OnPropertyChanged(nameof(IsNormalMode));
            OnPropertyChanged(nameof(IsExpertMode));
            OnPropertyChanged(nameof(ExpertDescription));
        }
    }

    public bool IsNormalMode => _mode == LogMode.Normal;

    public bool IsExpertMode
    {
        get => _mode == LogMode.Expert;
        set => Mode = value ? LogMode.Expert : LogMode.Normal;
    }

    public string ExpertDescription => _mode == LogMode.Expert
        ? Loc.GetString("LogsVM_ExpertDescription")
        : Loc.GetString("LogsVM_NormalDescription");

    public bool HasEntries
    {
        get => _hasEntries;
        private set
        {
            if (!SetProperty(ref _hasEntries, value)) return;
            ((RelayCommand)ClearCommand).RaiseCanExecuteChanged();
        }
    }

    public bool HasFilteredEntries
    {
        get => _hasFilteredEntries;
        private set
        {
            if (!SetProperty(ref _hasFilteredEntries, value)) return;
            ((RelayCommand)CopyAllCommand).RaiseCanExecuteChanged();
        }
    }

    public void Activate()
    {
        if (_subscribed) return;
        _subscribed = true;
        SynchronizeEntries();
        UpdateState();
        _logs.EntryAdded += OnEntryAdded;
    }

    public void Deactivate()
    {
        if (!_subscribed) return;
        _subscribed = false;
        _logs.EntryAdded -= OnEntryAdded;
    }

    private void OnEntryAdded(object? sender, AppLogEntry entry)
    {
        _dispatcher.Enqueue(() =>
        {
            Entries.Add(entry);
            while (Entries.Count > 4_000)
            {
                var trimmed = Entries[0];
                Entries.RemoveAt(0);
                var filteredIndex = FilteredEntries.IndexOf(trimmed);
                if (filteredIndex >= 0) FilteredEntries.RemoveAt(filteredIndex);
            }
            if (ShouldShowEntry(entry)) FilteredEntries.Add(entry);
            UpdateState();
        });
    }

    private void Clear()
    {
        _logs.Clear();
        Entries.Clear();
        FilteredEntries.Clear();
        UpdateState();
    }

    private void CopyAll()
    {
        if (!HasFilteredEntries) return;
        var source = _mode == LogMode.Normal ? FilteredEntries : Entries;
        _clipboard.SetText(string.Join(Environment.NewLine, source.Select(entry => entry.DisplayText)));
    }

    private async Task ExportAsync()
    {
        var path = await _filePicker.PickLogExportPathAsync();
        if (path is null) return;
        var modeLabel = _mode == LogMode.Expert ? "Expert" : "Normal";
        var lines = new List<string>
        {
            $"# AppTun log export — {DateTime.Now:yyyy-MM-dd HH:mm:ss}",
            $"# Mode: {modeLabel}, Entries: {Entries.Count}, Filtered: {FilteredEntries.Count}",
            ""
        };
        var source = _mode == LogMode.Normal ? FilteredEntries : Entries;
        lines.AddRange(source.Select(entry => entry.DisplayText));
        await File.WriteAllLinesAsync(path, lines, System.Text.Encoding.UTF8);
        _logs.Write(AppLogLevel.Information, "Logs", $"Exported {source.Count} entries to {path}");
    }

    private void SynchronizeEntries()
    {
        var source = _logs.Entries;
        var common = 0;
        while (common < Entries.Count && common < source.Count &&
               EqualityComparer<AppLogEntry>.Default.Equals(Entries[common], source[common]))
            common++;
        if (common < Entries.Count)
        {
            while (Entries.Count > common) Entries.RemoveAt(Entries.Count - 1);
        }
        for (var index = common; index < source.Count; index++) Entries.Add(source[index]);
        RebuildFilteredEntries();
    }

    private void RebuildFilteredEntries()
    {
        FilteredEntries.Clear();
        foreach (var entry in Entries)
        {
            if (ShouldShowEntry(entry)) FilteredEntries.Add(entry);
        }
        UpdateState();
    }

    private bool ShouldShowEntry(AppLogEntry entry) =>
        _mode == LogMode.Expert || entry.Level >= AppLogLevel.Warning;

    private void UpdateState()
    {
        HasEntries = Entries.Count > 0;
        HasFilteredEntries = FilteredEntries.Count > 0;
    }

    public void Dispose() => Deactivate();
}
