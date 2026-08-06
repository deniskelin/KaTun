using System.Collections.ObjectModel;
using System.Windows.Input;
using AppTun.Core.Configuration;
using AppTun.Core.Monitoring;
using AppTun.Core.Rules;
using AppTun.Core.Runtime;
using AppTun.WinUI.Infrastructure;
using AppTun.WinUI.Services;

namespace AppTun.WinUI.ViewModels;

internal sealed record RuleListItem(
    RuleDefinition Rule,
    string Name,
    string Kind,
    string Target,
    string HealthStatus,
    string EnabledText,
    string EnabledGlyph,
    bool Enabled,
    bool IsHealthy,
    bool HasHealthWarning,
    bool HasHealthError);

internal sealed class RulesViewModel : ObservableObject, IDisposable
{
    private readonly IRuleService _rules;
    private readonly IServerService _servers;
    private readonly ISettingsService _settings;
    private readonly IAppTunSessionService _session;
    private readonly INetworkMonitorService _monitor;
    private readonly IAppDialogService _dialogs;
    private readonly IUiDispatcher _dispatcher;
    private readonly Action<string, Guid?, Exception?>? _diagnostic;
    private readonly List<RuleDefinition> _allRules = [];
    private readonly List<ServerProfile> _allServers = [];
    private readonly AsyncRelayCommand _editCommand;
    private readonly AsyncRelayCommand _enableCommand;
    private readonly AsyncRelayCommand _disableCommand;
    private readonly AsyncRelayCommand _deleteCommand;
    private IReadOnlyList<RuleListItem> _selectedRules = [];
    private string _selectedSortMode = Loc.GetString("RulesVM_Priority");
    private RuntimeState _runtimeState;
    private bool _isEditable = true;
    private bool _subscribed;
    private string _summary = Loc.GetString("RulesVM_ZeroRules");
    private bool _hasRules;
    private bool _disposed;
    private bool _loadingTerminal;
    private bool _terminalEnabled;
    private bool _useCmd = true;
    private bool _useWindowsPowerShell = true;
    private bool _usePowerShell7;
    private TerminalOpenMode _terminalOpenMode = TerminalOpenMode.SystemDefault;
    private readonly SemaphoreSlim _terminalSaveGate = new(1, 1);

    public RulesViewModel(
        IRuleService rules,
        IServerService servers,
        ISettingsService settings,
        IAppTunSessionService session,
        INetworkMonitorService monitor,
        IFilePickerService pickers,
        IAppDialogService dialogs,
        IUiDispatcher dispatcher,
        Action<string, Guid?, Exception?>? diagnostic = null)
    {
        _rules = rules;
        _servers = servers;
        _settings = settings;
        _session = session;
        _monitor = monitor;
        _dialogs = dialogs;
        _dispatcher = dispatcher;
        _diagnostic = diagnostic;
        AddCommand = new AsyncRelayCommand(AddAsync, CanAdd, ReportUnexpectedCommandFailureAsync);
        _editCommand = new AsyncRelayCommand(EditAsync, CanChangeSingle, ReportUnexpectedCommandFailureAsync);
        _enableCommand = new AsyncRelayCommand(
            () => SetSelectedEnabledAsync(true), CanEnableSelection, ReportUnexpectedCommandFailureAsync);
        _disableCommand = new AsyncRelayCommand(
            () => SetSelectedEnabledAsync(false), CanDisableSelection, ReportUnexpectedCommandFailureAsync);
        _deleteCommand = new AsyncRelayCommand(DeleteAsync, CanChangeSelection, ReportUnexpectedCommandFailureAsync);
    }

    public ObservableCollection<RuleListItem> Items { get; } = [];
    public event Action<IReadOnlyCollection<Guid>>? SelectionRestoreRequested;
    public IReadOnlyList<string> SortModes { get; } = [Loc.GetString("RulesVM_Priority")];
    public ICommand AddCommand { get; }
    public ICommand EditCommand => _editCommand;
    public ICommand EnableCommand => _enableCommand;
    public ICommand DisableCommand => _disableCommand;
    public ICommand DeleteCommand => _deleteCommand;
    public RuleListItem? SelectedRule => _selectedRules.Count == 1 ? _selectedRules[0] : null;
    public string SelectedSortMode
    {
        get => _selectedSortMode;
        set
        {
            if (!SetProperty(ref _selectedSortMode, value)) return;
            ApplySort();
        }
    }
    public string SelectionSummary => _selectedRules.Count == 0
        ? Loc.GetString("RulesVM_SelectHint")
        : Loc.GetString("RulesVM_SelectedCount", _selectedRules.Count);
    public bool HasSelection => _selectedRules.Count > 0;
    public string EditabilityHint => IsEditable
        ? Loc.GetString("RulesVM_EditHint")
        : Loc.GetString("RulesVM_StopToEdit");
    public string EditToolTip => IsEditable
        ? SelectedRule is null
            ? Loc.GetString("RulesVM_SelectOneToEdit")
            : Loc.GetString("RulesVM_EditSelectedRule")
        : Loc.GetString("RulesVM_StopToEdit");
    public string EditHelpText => EditToolTip;
    public bool IsEditable
    {
        get => _isEditable;
        private set
        {
            if (!SetProperty(ref _isEditable, value)) return;
            OnPropertyChanged(nameof(EditabilityHint));
            OnPropertyChanged(nameof(EditToolTip));
            OnPropertyChanged(nameof(EditHelpText));
            OnPropertyChanged(nameof(CanEditPowerShell7));
            OnPropertyChanged(nameof(CanSelectWindowsTerminal));
            RaiseAllCommands();
        }
    }
    public string Summary { get => _summary; private set => SetProperty(ref _summary, value); }
    public bool HasRules { get => _hasRules; private set => SetProperty(ref _hasRules, value); }
    public string TerminalRuleName => Loc.GetString("RulesVM_TerminalRuleName");
    public string TerminalRulePrinciple => Loc.GetString("RulesVM_TerminalRulePrinciple");
    public string TerminalRuleSummary => Loc.GetString("RulesVM_TerminalRuleSummary");
    public string TerminalRuleOpenModeNote => Loc.GetString(
        UseWindowsTerminal
            ? "RulesVM_TerminalRuleWindowsTerminalNote"
            : "RulesVM_TerminalRuleSystemDefaultNote");
    public bool PowerShell7Available => _session.IsTerminalShellAvailable(TerminalShellKind.PowerShell7);
    public bool CanEditPowerShell7 => IsEditable && PowerShell7Available;
    public bool WindowsTerminalAvailable => _session.IsWindowsTerminalAvailable;
    public bool CanSelectWindowsTerminal => IsEditable && WindowsTerminalAvailable;
    public bool UseSystemDefaultTerminal
    {
        get => _terminalOpenMode == TerminalOpenMode.SystemDefault;
        set { if (value) SetTerminalOpenMode(TerminalOpenMode.SystemDefault); }
    }
    public bool UseWindowsTerminal
    {
        get => _terminalOpenMode == TerminalOpenMode.WindowsTerminal;
        set { if (value) SetTerminalOpenMode(TerminalOpenMode.WindowsTerminal); }
    }
    public bool TerminalEnabled
    {
        get => _terminalEnabled;
        set
        {
            if (value && !UseCmd && !UseWindowsPowerShell && !UsePowerShell7) return;
            if (!SetProperty(ref _terminalEnabled, value)) return;
            QueueTerminalSave();
            UpdateSummary();
        }
    }
    public bool UseCmd
    {
        get => _useCmd;
        set
        {
            if (!SetProperty(ref _useCmd, value)) return;
            DisableTerminalIfNoShellSelected();
            QueueTerminalSave();
        }
    }
    public bool UseWindowsPowerShell
    {
        get => _useWindowsPowerShell;
        set
        {
            if (!SetProperty(ref _useWindowsPowerShell, value)) return;
            DisableTerminalIfNoShellSelected();
            QueueTerminalSave();
        }
    }
    public bool UsePowerShell7
    {
        get => _usePowerShell7;
        set
        {
            if (!SetProperty(ref _usePowerShell7, value)) return;
            DisableTerminalIfNoShellSelected();
            QueueTerminalSave();
        }
    }

    public void SetSelection(IEnumerable<RuleListItem> selected)
    {
        _selectedRules = selected.ToArray();
        OnPropertyChanged(nameof(SelectedRule));
        OnPropertyChanged(nameof(SelectionSummary));
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(EditToolTip));
        OnPropertyChanged(nameof(EditHelpText));
        RaiseSelectedCommands();
    }

    public async Task ActivateAsync()
    {
        if (!_subscribed)
        {
            _subscribed = true;
            _monitor.SnapshotAvailable += OnSnapshotAvailable;
            _servers.ServersChanged += OnServersChanged;
            ApplyRuntimeState(_monitor.Current.State);
        }
        await RefreshAsync();
    }

    public void Deactivate()
    {
        if (!_subscribed) return;
        _subscribed = false;
        _monitor.SnapshotAvailable -= OnSnapshotAvailable;
        _servers.ServersChanged -= OnServersChanged;
    }

    private bool CanAdd() => IsEditable;

    private async Task AddAsync()
    {
        try
        {
            await RefreshServersAsync();
            if (_allServers.Count == 0)
                throw new InvalidOperationException(Loc.GetString("RulesVM_AddServerFirst"));

            var draft = new RuleDefinition
            {
                Name = UniqueNewRuleName(),
                ServerId = _allServers[0].Id,
                Matchers = [],
                Enabled = true
            };
            var result = await _dialogs.EditRuleAsync(
                draft,
                true,
                _allServers,
                _allRules.Select(rule => rule.Name).ToArray(),
                []);
            if (result is null) return;
            await _rules.AddAsync(result);
            await RefreshAsync(preserveSelection: false);
        }
        catch (Exception ex)
        {
            LogStage("add command failed", null, ex);
            await ShowErrorAsync(Loc.GetString("RulesVM_RuleNotAdded"), ex);
        }
    }

    private async Task EditAsync()
    {
        var selected = SelectedRule;
        if (selected is null) return;
        var preparation = RuleEditDraftFactory.Create(selected.Rule);
        var selectedId = preparation.Draft.Id;
        LogStage("Edit command started", selectedId);
        LogStage("selected rule copied", selectedId);
        try
        {
            await RefreshServersAsync();
            if (_disposed) return;
            LogStage("servers loaded", selectedId);
            var currentRules = await _rules.GetRulesAsync();
            if (_disposed) return;
            if (currentRules.All(rule => rule.Id != selectedId))
                throw new InvalidDataException(Loc.GetString("RulesVM_RuleNotFound"));
            var result = await _dialogs.EditRuleAsync(
                preparation.Draft,
                false,
                _allServers,
                currentRules.Where(rule => rule.Id != selectedId).Select(rule => rule.Name).ToArray(),
                preparation.Warnings);
            if (result is null) return;
            if (_disposed) return;
            LogStage("save started", selectedId);
            await _rules.UpdateAsync(result);
            if (_disposed) return;
            LogStage("save completed", selectedId);
            await RefreshAsync(preserveSelection: true);
        }
        catch (Exception ex)
        {
            LogStage("edit command failed", selectedId, ex);
            if (!_disposed) await ShowErrorAsync(Loc.GetString("RulesVM_RuleNotUpdated"), ex);
        }
    }

    private async Task SetSelectedEnabledAsync(bool enabled)
    {
        var selected = _selectedRules.ToArray();
        if (selected.Length == 0) return;
        try
        {
            await _rules.SetEnabledAsync(selected.Select(item => item.Rule.Id).ToArray(), enabled);
            await RefreshAsync(preserveSelection: false);
        }
        catch (Exception ex) { await ShowErrorAsync(Loc.GetString("RulesVM_RuleNotChanged"), ex); }
    }

    private async Task DeleteAsync()
    {
        var selected = _selectedRules.ToArray();
        if (selected.Length == 0) return;
        var message = selected.Length == 1
            ? Loc.GetString("RulesVM_DeleteMessage", selected[0].Name)
            : Loc.GetString("RulesVM_DeleteSelectedMessage", selected.Length);
        if (!await _dialogs.ConfirmAsync(
                Loc.GetString("RulesVM_DeleteTitle"),
                message,
                Loc.GetString("RulesVM_DeleteButton"))) return;
        try
        {
            await _rules.DeleteAsync(selected.Select(item => item.Rule.Id).ToArray());
            await RefreshAsync(preserveSelection: false);
        }
        catch (Exception ex) { await ShowErrorAsync(Loc.GetString("RulesVM_RuleNotDeleted"), ex); }
    }

    private async Task RefreshAsync(bool preserveSelection = true)
    {
        if (_disposed) return;
        var selectedIds = preserveSelection
            ? _selectedRules.Select(item => item.Rule.Id).ToArray()
            : [];
        await RefreshServersAsync();
        if (_disposed) return;
        var rules = await _rules.GetRulesAsync();
        if (_disposed) return;
        _allRules.Clear();
        _allRules.AddRange(rules);
        await RefreshTerminalAsync();
        ApplySort(selectedIds);
        UpdateSummary();
        HasRules = Items.Count > 0;
    }

    private async Task RefreshTerminalAsync()
    {
        var configuration = ConfigMigration.ToCurrent(await _settings.LoadAsync());
        if (_disposed) return;
        _loadingTerminal = true;
        try
        {
            var shells = configuration.TerminalProxy.Shells;
            _terminalEnabled = configuration.TerminalProxy.Enabled;
            _useCmd = (shells & TerminalShellKind.Cmd) != 0;
            _useWindowsPowerShell = (shells & TerminalShellKind.WindowsPowerShell) != 0;
            _usePowerShell7 = (shells & TerminalShellKind.PowerShell7) != 0;
            _terminalOpenMode = configuration.TerminalProxy.OpenMode;
            OnPropertyChanged(nameof(TerminalEnabled));
            OnPropertyChanged(nameof(UseCmd));
            OnPropertyChanged(nameof(UseWindowsPowerShell));
            OnPropertyChanged(nameof(UsePowerShell7));
            OnPropertyChanged(nameof(PowerShell7Available));
            OnPropertyChanged(nameof(CanEditPowerShell7));
            OnPropertyChanged(nameof(WindowsTerminalAvailable));
            OnPropertyChanged(nameof(CanSelectWindowsTerminal));
            OnPropertyChanged(nameof(UseSystemDefaultTerminal));
            OnPropertyChanged(nameof(UseWindowsTerminal));
            OnPropertyChanged(nameof(TerminalRuleOpenModeNote));
        }
        finally { _loadingTerminal = false; }
    }

    private void QueueTerminalSave()
    {
        if (_loadingTerminal || _disposed || !IsEditable) return;
        ObserveBackground(SaveTerminalSettingsAsync(), "terminal system rule save");
    }

    private async Task SaveTerminalSettingsAsync()
    {
        await _terminalSaveGate.WaitAsync();
        try
        {
            if (_disposed) return;
            var enabled = TerminalEnabled;
            var shells = TerminalShellKind.None;
            if (UseCmd) shells |= TerminalShellKind.Cmd;
            if (UseWindowsPowerShell) shells |= TerminalShellKind.WindowsPowerShell;
            if (UsePowerShell7) shells |= TerminalShellKind.PowerShell7;
            var openMode = _terminalOpenMode;
            await _settings.UpdateAsync(configuration =>
            {
                configuration.TerminalProxy.Enabled = enabled;
                configuration.TerminalProxy.Shells = shells;
                configuration.TerminalProxy.OpenMode = openMode;
                ConfigValidator.ValidateForEditing(configuration);
            });
        }
        catch (Exception ex)
        {
            LogStage("terminal system rule save failed", TerminalProxySettings.SystemRuleId, ex);
            if (!_disposed) await ShowErrorAsync(Loc.GetString("RulesVM_RuleNotChanged"), ex);
            await RefreshTerminalAsync();
        }
        finally { _terminalSaveGate.Release(); }
    }

    private void DisableTerminalIfNoShellSelected()
    {
        if (UseCmd || UseWindowsPowerShell || UsePowerShell7 || !TerminalEnabled) return;
        _terminalEnabled = false;
        OnPropertyChanged(nameof(TerminalEnabled));
        UpdateSummary();
    }

    private void SetTerminalOpenMode(TerminalOpenMode mode)
    {
        if (_terminalOpenMode == mode) return;
        _terminalOpenMode = mode;
        OnPropertyChanged(nameof(UseSystemDefaultTerminal));
        OnPropertyChanged(nameof(UseWindowsTerminal));
        OnPropertyChanged(nameof(TerminalRuleOpenModeNote));
        QueueTerminalSave();
    }

    private void UpdateSummary()
    {
        var total = Items.Count + 1;
        var enabled = Items.Count(item => item.Enabled) + (TerminalEnabled ? 1 : 0);
        Summary = Loc.GetString("RulesVM_Summary", total, enabled);
    }

    private async Task RefreshServersAsync()
    {
        var servers = await _servers.GetServersAsync();
        if (_disposed) return;
        _allServers.Clear();
        _allServers.AddRange(servers);
    }

    private void ApplySort(IReadOnlyCollection<Guid>? selectedIds = null)
    {
        selectedIds ??= _selectedRules.Select(item => item.Rule.Id).ToArray();
        IEnumerable<RuleDefinition> sorted = _allRules;
        Items.Clear();
        foreach (var rule in sorted) Items.Add(ToItem(rule));
        var selectedSet = selectedIds.ToHashSet();
        var restored = Items.Where(item => selectedSet.Contains(item.Rule.Id)).ToArray();
        SetSelection(restored);
        SelectionRestoreRequested?.Invoke(restored.Select(item => item.Rule.Id).ToArray());
    }

    private RuleListItem ToItem(RuleDefinition rule)
    {
        var matchers = ApplicationMatcherService.EffectiveMatchers(rule);
        var server = _allServers.FirstOrDefault(item => item.Id == rule.ServerId);
        var missing = matchers.Count(IsUnavailableConcreteMatcher);
        var status = server is null
                ? Loc.GetString("RulesVM_ServerUnavailable")
                : missing > 0
                    ? Loc.GetString("RulesVM_UnavailablePaths", missing)
                    : Loc.GetString("RulesVM_HealthReady");
        return new(
            rule,
            rule.Name ?? "",
            MatcherTypes(rule),
            Loc.GetString("RulesVM_MatchersCount", matchers.Count, server?.Name ?? Loc.GetString("RulesVM_MissingServer")),
            status,
            rule.Enabled ? Loc.GetString("RulesVM_Enabled") : Loc.GetString("RulesVM_Disabled"),
            rule.Enabled ? "\uE73E" : "\uE711",
            rule.Enabled,
            server is not null && missing == 0,
            server is not null && missing > 0,
            server is null);
    }

    private static string MatcherTypes(RuleDefinition rule) =>
        string.Join(" + ", ApplicationMatcherService.EffectiveMatchers(rule)
            .Select(matcher => matcher.Type)
            .Distinct()
            .Select(type => type switch
            {
                ApplicationMatcherType.Executable => Loc.GetString("RulesVM_MatcherExe"),
                ApplicationMatcherType.Directory => Loc.GetString("RulesVM_MatcherDirectory"),
                ApplicationMatcherType.Regex => Loc.GetString("RulesVM_MatcherRegex"),
                _ => Loc.GetString("RulesVM_MatcherUnknown")
            }));

    private static bool IsUnavailableConcreteMatcher(ApplicationMatcher matcher)
    {
        try
        {
            return matcher.Type switch
            {
                ApplicationMatcherType.Executable => !File.Exists(matcher.Value ?? ""),
                ApplicationMatcherType.Directory => !Directory.Exists(matcher.Value ?? ""),
                _ => false
            };
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return true;
        }
    }

    private bool CanChangeSelection() => IsEditable && _selectedRules.Count > 0;
    private bool CanEnableSelection() => CanChangeSelection() && _selectedRules.Any(item => !item.Enabled);
    private bool CanDisableSelection() => CanChangeSelection() && _selectedRules.Any(item => item.Enabled);
    private bool CanChangeSingle() => RuleEditingPolicy.CanEdit(_runtimeState, _selectedRules.Count);

    private void OnSnapshotAvailable(object? sender, NetworkStatusSnapshot snapshot)
    {
        if (_dispatcher.HasThreadAccess) ApplyRuntimeState(snapshot.State);
        else _dispatcher.Enqueue(() => ApplyRuntimeState(snapshot.State));
    }

    private void OnServersChanged(object? sender, EventArgs e)
    {
        if (_dispatcher.HasThreadAccess) ObserveBackground(RefreshAsync(), "server-change refresh");
        else _dispatcher.Enqueue(() => ObserveBackground(RefreshAsync(), "server-change refresh"));
    }

    private void ApplyRuntimeState(RuntimeState state)
    {
        _runtimeState = state;
        IsEditable = RuleEditingPolicy.CanModify(state);
        RaiseAllCommands();
    }

    private async Task ShowErrorAsync(string title, Exception ex)
    {
        System.Diagnostics.Trace.TraceError(ex.ToString());
        await _dialogs.ShowAsync(title, Loc.GetString("Common_OperationFailed"));
    }

    internal async Task ReportPageFailureAsync(string stage, Exception ex)
    {
        LogStage(stage, SelectedRule?.Rule.Id, ex);
        if (!_disposed) await ShowErrorAsync(Loc.GetString("RulesVM_RulesNotLoaded"), ex);
    }

    private Task ReportUnexpectedCommandFailureAsync(Exception ex)
    {
        LogStage("unhandled async command failure", SelectedRule?.Rule.Id, ex);
        return Task.CompletedTask;
    }

    private async void ObserveBackground(Task task, string stage)
    {
        try { await task; }
        catch (Exception ex)
        {
            LogStage(stage, SelectedRule?.Rule.Id, ex);
        }
    }

    private void LogStage(string stage, Guid? ruleId, Exception? exception = null)
    {
        try { _diagnostic?.Invoke(stage, ruleId, exception); }
        catch (Exception loggerException)
        {
            System.Diagnostics.Trace.TraceError(
                $"Rules diagnostic callback failed at '{stage}': {loggerException}");
        }
    }

    private void RaiseSelectedCommands()
    {
        _editCommand.RaiseCanExecuteChanged();
        _enableCommand.RaiseCanExecuteChanged();
        _disableCommand.RaiseCanExecuteChanged();
        _deleteCommand.RaiseCanExecuteChanged();
    }

    private void RaiseAllCommands()
    {
        ((AsyncRelayCommand)AddCommand).RaiseCanExecuteChanged();
        RaiseSelectedCommands();
    }

    private string UniqueNewRuleName()
    {
        var names = _allRules.Select(rule => rule.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var baseName = Loc.GetString("RulesVM_NewRule");
        if (!names.Contains(baseName)) return baseName;
        for (var index = 2; ; index++)
        {
            var candidate = Loc.GetString("RulesVM_NewRuleN", index);
            if (!names.Contains(candidate)) return candidate;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Deactivate();
    }
}
