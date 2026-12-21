using System.Collections.ObjectModel;
using System.Windows.Input;
using AppTun.Core.Logging;
using AppTun.Core.Monitoring;
using AppTun.WinUI.Infrastructure;
using AppTun.WinUI.Services;

namespace AppTun.WinUI.ViewModels;

internal sealed record ConnectionOutcomeFilter(string Value, string Label);

internal sealed class ConnectionItem : ObservableObject
{
    public ConnectionItem(ConnectionRecord record)
    {
        Id = record.Id;
        Apply(record);
    }

    public long Id { get; }
    public string StartedText { get; private set; } = "";
    public string ProtocolLabel { get; private set; } = "";
    public string ProcessName { get; private set; } = "";
    public string ProcessPath { get; private set; } = "";
    public string RuleText { get; private set; } = "";
    public string ServerName { get; private set; } = "";
    public string Target { get; private set; } = "";
    public string HostName { get; private set; } = "";
    public string TrafficText { get; private set; } = "";
    public string DurationText { get; private set; } = "";
    public string OutcomeKey { get; private set; } = "";
    public string OutcomeLabel { get; private set; } = "";
    public string Error { get; private set; } = "";
    public DateTimeOffset StartedAt { get; private set; }
    public string ToolTipText { get; private set; } = "";

    public void Apply(ConnectionRecord record)
    {
        StartedAt = record.StartedAt;
        StartedText = record.StartedAt.ToLocalTime().ToString("HH:mm:ss");
        ProtocolLabel = record.Protocol == Core.Runtime.ConnectionProtocol.Tcp ? "TCP" : "UDP";
        ProcessName = record.ProcessName;
        ProcessPath = record.ProcessPath;
        RuleText = record.IsTerminalRule && string.IsNullOrEmpty(record.RuleName)
            ? Loc.GetString("RulesVM_TerminalRuleName")
            : string.IsNullOrEmpty(record.RuleName)
                ? Loc.GetString("ConnectionsVM_NoRule")
                : record.RuleName;
        ServerName = record.ServerName;
        HostName = record.HostName ?? "";
        Target = string.IsNullOrEmpty(record.HostName)
            ? record.Target
            : $"{record.HostName} ({record.Target})";
        TrafficText = Loc.GetString(
            "ConnectionsVM_Traffic",
            ByteSizeFormatter.Format(record.BytesUploaded),
            ByteSizeFormatter.Format(record.BytesDownloaded));
        DurationText = ByteSizeFormatter.FormatDuration(
            (record.EndedAt ?? DateTimeOffset.UtcNow) - record.StartedAt);
        OutcomeKey = record.Outcome.ToString();
        OutcomeLabel = OutcomeText(record.Outcome);
        Error = record.Error ?? "";
        var lines = new[]
        {
            $"PID {record.ProcessId}: {record.ProcessPath}",
            $"{record.RuleName} -> {record.ServerName} ({record.Target})",
            Error
        };
        ToolTipText = string.Join(Environment.NewLine, lines.Where(line => !string.IsNullOrWhiteSpace(line)));
        OnPropertyChanged(string.Empty);
    }

    public static string OutcomeText(ConnectionOutcome outcome) => outcome switch
    {
        ConnectionOutcome.Active => Loc.GetString("ConnectionsVM_OutcomeActive"),
        ConnectionOutcome.Closed => Loc.GetString("ConnectionsVM_OutcomeClosed"),
        ConnectionOutcome.Failed => Loc.GetString("ConnectionsVM_OutcomeFailed"),
        ConnectionOutcome.Blocked => Loc.GetString("ConnectionsVM_OutcomeBlocked"),
        ConnectionOutcome.DirectFallback => Loc.GetString("ConnectionsVM_OutcomeDirectFallback"),
        _ => outcome.ToString()
    };
}

internal sealed class ConnectionsViewModel : ObservableObject, IDisposable
{
    private const int MaximumVisibleRows = 500;
    private readonly ConnectionLogService _connections;
    private readonly IUiDispatcher _dispatcher;
    private readonly List<ConnectionItem> _all = [];
    private readonly Dictionary<long, ConnectionItem> _byId = new();
    private readonly AsyncRelayCommand _clearCommand;
    private bool _subscribed;
    private bool _disposed;
    private string _searchText = "";
    private string _summary = "";
    private bool _hasVisibleConnections;
    private ConnectionOutcomeFilter _selectedOutcome;

    public ConnectionsViewModel(ConnectionLogService connections, IUiDispatcher dispatcher)
    {
        _connections = connections;
        _dispatcher = dispatcher;
        OutcomeFilters =
        [
            new ConnectionOutcomeFilter("All", Loc.GetString("ConnectionsVM_OutcomeAll")),
            new ConnectionOutcomeFilter(nameof(ConnectionOutcome.Active), ConnectionItem.OutcomeText(ConnectionOutcome.Active)),
            new ConnectionOutcomeFilter(nameof(ConnectionOutcome.Closed), ConnectionItem.OutcomeText(ConnectionOutcome.Closed)),
            new ConnectionOutcomeFilter(nameof(ConnectionOutcome.Failed), ConnectionItem.OutcomeText(ConnectionOutcome.Failed)),
            new ConnectionOutcomeFilter(nameof(ConnectionOutcome.Blocked), ConnectionItem.OutcomeText(ConnectionOutcome.Blocked)),
            new ConnectionOutcomeFilter(nameof(ConnectionOutcome.DirectFallback), ConnectionItem.OutcomeText(ConnectionOutcome.DirectFallback))
        ];
        _selectedOutcome = OutcomeFilters[0];
        _clearCommand = new AsyncRelayCommand(ClearAsync, () => _all.Count > 0);
    }

    public ObservableCollection<ConnectionItem> Items { get; } = [];
    public IReadOnlyList<ConnectionOutcomeFilter> OutcomeFilters { get; }
    public ConnectionOutcomeFilter SelectedOutcome
    {
        get => _selectedOutcome;
        set
        {
            if (!SetProperty(ref _selectedOutcome, value)) return;
            RebuildVisible();
        }
    }
    public string SearchText
    {
        get => _searchText;
        set
        {
            if (!SetProperty(ref _searchText, value ?? "")) return;
            RebuildVisible();
        }
    }
    public string Summary { get => _summary; private set => SetProperty(ref _summary, value); }
    public bool HasVisibleConnections { get => _hasVisibleConnections; private set => SetProperty(ref _hasVisibleConnections, value); }
    public ICommand ClearCommand => _clearCommand;

    public void Activate()
    {
        if (_subscribed || _disposed) return;
        _subscribed = true;
        foreach (var record in _connections.GetSnapshot().Reverse())
            UpsertCore(record);
        RebuildVisible();
        _connections.RecordUpdated += OnRecordUpdated;
    }

    public void Deactivate()
    {
        if (!_subscribed) return;
        _subscribed = false;
        _connections.RecordUpdated -= OnRecordUpdated;
    }

    private void OnRecordUpdated(object? sender, ConnectionRecord record)
    {
        if (_dispatcher.HasThreadAccess) Apply(record);
        else _dispatcher.Enqueue(() => Apply(record));
    }

    private void Apply(ConnectionRecord record)
    {
        if (_disposed) return;
        var hadExisting = _byId.TryGetValue(record.Id, out var existing);
        var item = UpsertCore(record);
        var matches = Matches(item);
        if (hadExisting)
        {
            var index = Items.IndexOf(existing!);
            if (matches && index >= 0)
            {
                UpdateSummary();
                return;
            }
            if (!matches)
            {
                if (index >= 0) Items.RemoveAt(index);
                HasVisibleConnections = Items.Count > 0;
                UpdateSummary();
                return;
            }
        }
        if (!matches) return;
        Items.Insert(0, item);
        while (Items.Count > MaximumVisibleRows) Items.RemoveAt(Items.Count - 1);
        HasVisibleConnections = Items.Count > 0;
        UpdateSummary();
    }

    private ConnectionItem UpsertCore(ConnectionRecord record)
    {
        if (_byId.TryGetValue(record.Id, out var existing))
        {
            existing.Apply(record);
            return existing;
        }
        var item = new ConnectionItem(record);
        _byId[record.Id] = item;
        _all.Add(item);
        TrimAll();
        return item;
    }

    private void TrimAll()
    {
        while (_all.Count > ConnectionLogService.MaximumInMemoryRecords)
        {
            var oldest = _all[0];
            _all.RemoveAt(0);
            _byId.Remove(oldest.Id);
        }
    }

    private bool Matches(ConnectionItem item)
    {
        if (SelectedOutcome.Value != "All" &&
            !string.Equals(item.OutcomeKey, SelectedOutcome.Value, StringComparison.Ordinal))
            return false;
        if (string.IsNullOrWhiteSpace(SearchText)) return true;
        var term = SearchText.Trim();
        return item.ProcessName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
               item.ProcessPath.Contains(term, StringComparison.OrdinalIgnoreCase) ||
               item.Target.Contains(term, StringComparison.OrdinalIgnoreCase) ||
               item.RuleText.Contains(term, StringComparison.OrdinalIgnoreCase) ||
               item.ServerName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
               item.Error.Contains(term, StringComparison.OrdinalIgnoreCase);
    }

    private void RebuildVisible()
    {
        Items.Clear();
        for (var index = _all.Count - 1; index >= 0 && Items.Count < MaximumVisibleRows; index--)
        {
            var item = _all[index];
            if (Matches(item)) Items.Add(item);
        }
        HasVisibleConnections = Items.Count > 0;
        UpdateSummary();
        _clearCommand.RaiseCanExecuteChanged();
    }

    private void UpdateSummary() =>
        Summary = Loc.GetString("ConnectionsVM_Summary", Items.Count, _all.Count);

    private Task ClearAsync()
    {
        _connections.Clear();
        _all.Clear();
        _byId.Clear();
        Items.Clear();
        HasVisibleConnections = false;
        UpdateSummary();
        _clearCommand.RaiseCanExecuteChanged();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Deactivate();
    }
}
