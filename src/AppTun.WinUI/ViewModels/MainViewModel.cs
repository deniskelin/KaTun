using System.Collections.ObjectModel;
using System.Windows.Input;
using AppTun.Core.Configuration;
using AppTun.Core.Logging;
using AppTun.Core.Monitoring;
using AppTun.Core.Rules;
using AppTun.Core.Runtime;
using AppTun.WinUI.Infrastructure;
using AppTun.WinUI.Services;
using Microsoft.UI.Xaml.Controls;

namespace AppTun.WinUI.ViewModels;

internal sealed class ActiveConnectionItem : ObservableObject
{
    private string _target;
    private string _durationText;
    private string _toolTipText;

    public ActiveConnectionItem(
        long id,
        string protocolLabel,
        string processName,
        string target,
        string ruleName,
        string durationText,
        string toolTipText)
    {
        Id = id;
        ProtocolLabel = protocolLabel;
        ProcessName = processName;
        _target = target;
        RuleName = ruleName;
        _durationText = durationText;
        _toolTipText = toolTipText;
    }

    public long Id { get; }
    public string ProtocolLabel { get; }
    public string ProcessName { get; }
    public string RuleName { get; }
    public string Target { get => _target; set => SetProperty(ref _target, value); }
    public string DurationText { get => _durationText; set => SetProperty(ref _durationText, value); }
    public string ToolTipText { get => _toolTipText; set => SetProperty(ref _toolTipText, value); }
}

internal sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly INetworkMonitorService _monitor;
    private readonly IAppTunSessionService _session;
    private readonly IServerService _servers;
    private readonly ISettingsService _settings;
    private readonly IAppDialogService _dialogs;
    private readonly IPrivilegeService _privileges;
    private readonly ILogService _logs;
    private readonly IUiDispatcher _dispatcher;
    private readonly AsyncRelayCommand _primaryCommand;
    private readonly AsyncRelayCommand _openCmdCommand;
    private readonly AsyncRelayCommand _openPowerShellCommand;
    private readonly AsyncRelayCommand _openPowerShell7Command;
    private CancellationTokenSource? _statusCloseCts;
    private bool _subscribed;
    private bool _operationActive;
    private bool _runtimeStateInitialized;
    private RuntimeState _runtimeState;
    private string _status = Loc.GetString("MainVM_StatusStopped");
    private string _downloadRate = "0 B/s";
    private string _uploadRate = "0 B/s";
    private string _downloadTotal = "0 B";
    private string _uploadTotal = "0 B";
    private string _sessionUptime = "00:00:00";
    private string _tcpConnections = "0";
    private string _udpSessions = "0";
    private IReadOnlyList<TrafficRatePoint> _rateHistory = [];
    private bool _hasActiveConnections;
    private string _connectionsEmptyText = Loc.GetString("MainVM_ConnectionsWhenStopped");
    private string _primaryActionText = Loc.GetString("MainVM_ActionStart");
    private bool _primaryActionEnabled = true;
    private bool _statusOpen;
    private string _statusMessage = string.Empty;
    private InfoBarSeverity _statusSeverity = InfoBarSeverity.Informational;
    private IReadOnlyList<ServerProfile> _availableServers = [];
    private ServerProfile? _selectedGlobalProxyServer;
    private IReadOnlyList<ActiveRuleInfo> _configuredEnabledRules = [];
    private string _ruleSummaryTitle = Loc.GetString("MainVM_EnabledRulesTitle");
    private string _ruleCountText = Loc.GetString("MainVM_RuleCount", 0);
    private string _ruleNamesText = Loc.GetString("MainVM_NoEnabledRules");
    private string _ruleNamesToolTip = Loc.GetString("MainVM_NoEnabledRules");
    private IReadOnlyList<string> _visibleRuleNames = [];
    private string _moreRulesText = string.Empty;
    private bool _hasMoreRules;
    private bool _hasEnabledRules;
    private TerminalProxySettings _configuredTerminalProxy = new();
    private bool _showTerminalCard;
    private bool _showCmdButton;
    private bool _showWindowsPowerShellButton;
    private bool _showPowerShell7Button;
    private string _activeTerminalSessionsText = Loc.GetString("MainVM_TerminalSessions", 0);
    private string _terminalOpenModeText = Loc.GetString("MainVM_TerminalOpenModeSystemDefault");

    public MainViewModel(
        INetworkMonitorService monitor,
        IAppTunSessionService session,
        IServerService servers,
        ISettingsService settings,
        IAppDialogService dialogs,
        IPrivilegeService privileges,
        ILogService logs,
        IUiDispatcher dispatcher)
    {
        _monitor = monitor;
        _session = session;
        _servers = servers;
        _settings = settings;
        _dialogs = dialogs;
        _privileges = privileges;
        _logs = logs;
        _dispatcher = dispatcher;
        _primaryCommand = new AsyncRelayCommand(ToggleSessionAsync, () => PrimaryActionEnabled);
        _openCmdCommand = new AsyncRelayCommand(
            () => OpenTerminalAsync(TerminalShellKind.Cmd),
            () => CanOpenTerminal(TerminalShellKind.Cmd));
        _openPowerShellCommand = new AsyncRelayCommand(
            () => OpenTerminalAsync(TerminalShellKind.WindowsPowerShell),
            () => CanOpenTerminal(TerminalShellKind.WindowsPowerShell));
        _openPowerShell7Command = new AsyncRelayCommand(
            () => OpenTerminalAsync(TerminalShellKind.PowerShell7),
            () => CanOpenTerminal(TerminalShellKind.PowerShell7));
    }

    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public string DownloadRate { get => _downloadRate; private set => SetProperty(ref _downloadRate, value); }
    public string UploadRate { get => _uploadRate; private set => SetProperty(ref _uploadRate, value); }
    public string DownloadTotal { get => _downloadTotal; private set => SetProperty(ref _downloadTotal, value); }
    public string UploadTotal { get => _uploadTotal; private set => SetProperty(ref _uploadTotal, value); }
    public string SessionUptime { get => _sessionUptime; private set => SetProperty(ref _sessionUptime, value); }
    public string TcpConnections { get => _tcpConnections; private set => SetProperty(ref _tcpConnections, value); }
    public string UdpSessions { get => _udpSessions; private set => SetProperty(ref _udpSessions, value); }
    public IReadOnlyList<TrafficRatePoint> RateHistory { get => _rateHistory; private set => SetProperty(ref _rateHistory, value); }
    public ObservableCollection<ActiveConnectionItem> ActiveConnections { get; } = [];
    public bool HasActiveConnections { get => _hasActiveConnections; private set => SetProperty(ref _hasActiveConnections, value); }
    public string ConnectionsEmptyText { get => _connectionsEmptyText; private set => SetProperty(ref _connectionsEmptyText, value); }
    public string PrimaryActionText { get => _primaryActionText; private set => SetProperty(ref _primaryActionText, value); }
    public Symbol PrimaryActionSymbol => _runtimeState switch
    {
        RuntimeState.Running or RuntimeState.Stopping or RuntimeState.CleaningDriver => Symbol.Stop,
        RuntimeState.Faulted => Symbol.Refresh,
        _ => Symbol.Play
    };
    public string PrimaryActionToolTip => _runtimeState switch
    {
        RuntimeState.Running => Loc.GetString("MainVM_TooltipStop"),
        RuntimeState.Faulted => Loc.GetString("MainVM_TooltipRetry"),
        RuntimeState.Starting => Loc.GetString("MainVM_TooltipStarting"),
        RuntimeState.Stopping or RuntimeState.CleaningDriver => Loc.GetString("MainVM_TooltipStopping"),
        _ => Loc.GetString("MainVM_TooltipStart")
    };
    public string PrimaryActionAutomationName => PrimaryActionToolTip;
    public bool IsRunningStatus => _runtimeState == RuntimeState.Running;
    public bool IsTransitionStatus => _runtimeState is
        RuntimeState.Starting or RuntimeState.Stopping or RuntimeState.CleaningDriver;
    public bool IsStoppedStatus => _runtimeState == RuntimeState.Stopped;
    public bool IsFaultedStatus => _runtimeState == RuntimeState.Faulted;
    public RuntimeState RuntimeState => _runtimeState;
    public bool PrimaryActionEnabled
    {
        get => _primaryActionEnabled;
        private set
        {
            if (!SetProperty(ref _primaryActionEnabled, value)) return;
            _primaryCommand.RaiseCanExecuteChanged();
        }
    }
    public bool StatusOpen
    {
        get => _statusOpen;
        set
        {
            if (!SetProperty(ref _statusOpen, value)) return;
            if (!value) CancelStatusAutoClose();
        }
    }
    public string StatusMessage { get => _statusMessage; private set => SetProperty(ref _statusMessage, value); }
    public InfoBarSeverity StatusSeverity { get => _statusSeverity; private set => SetProperty(ref _statusSeverity, value); }
    public ICommand PrimaryCommand => _primaryCommand;
    public ICommand OpenCmdCommand => _openCmdCommand;
    public ICommand OpenPowerShellCommand => _openPowerShellCommand;
    public ICommand OpenPowerShell7Command => _openPowerShell7Command;
    public IReadOnlyList<ServerProfile> AvailableServers { get => _availableServers; private set => SetProperty(ref _availableServers, value); }
    public ServerProfile? SelectedGlobalProxyServer
    {
        get => _selectedGlobalProxyServer;
        set
        {
            if (SetProperty(ref _selectedGlobalProxyServer, value))
            {
                _openCmdCommand.RaiseCanExecuteChanged();
                _openPowerShellCommand.RaiseCanExecuteChanged();
                _openPowerShell7Command.RaiseCanExecuteChanged();
            }
        }
    }
    public bool ShowTerminalCard { get => _showTerminalCard; private set => SetProperty(ref _showTerminalCard, value); }
    public bool ShowCmdButton { get => _showCmdButton; private set => SetProperty(ref _showCmdButton, value); }
    public bool ShowWindowsPowerShellButton { get => _showWindowsPowerShellButton; private set => SetProperty(ref _showWindowsPowerShellButton, value); }
    public bool ShowPowerShell7Button { get => _showPowerShell7Button; private set => SetProperty(ref _showPowerShell7Button, value); }
    public string ActiveTerminalSessionsText { get => _activeTerminalSessionsText; private set => SetProperty(ref _activeTerminalSessionsText, value); }
    public string TerminalOpenModeText { get => _terminalOpenModeText; private set => SetProperty(ref _terminalOpenModeText, value); }
    public bool HasActiveTerminalSessions => _session.ActiveTerminalSessionCount > 0;
    public string RuleSummaryTitle { get => _ruleSummaryTitle; private set => SetProperty(ref _ruleSummaryTitle, value); }
    public string RuleCountText { get => _ruleCountText; private set => SetProperty(ref _ruleCountText, value); }
    public string RuleNamesText { get => _ruleNamesText; private set => SetProperty(ref _ruleNamesText, value); }
    public string RuleNamesToolTip { get => _ruleNamesToolTip; private set => SetProperty(ref _ruleNamesToolTip, value); }
    public IReadOnlyList<string> VisibleRuleNames { get => _visibleRuleNames; private set => SetProperty(ref _visibleRuleNames, value); }
    public string MoreRulesText { get => _moreRulesText; private set => SetProperty(ref _moreRulesText, value); }
    public bool HasMoreRules { get => _hasMoreRules; private set => SetProperty(ref _hasMoreRules, value); }
    public bool HasEnabledRules { get => _hasEnabledRules; private set => SetProperty(ref _hasEnabledRules, value); }

    public void Activate()
    {
        if (!_subscribed)
        {
            _subscribed = true;
            _monitor.SnapshotAvailable += OnSnapshotAvailable;
            _session.ActiveTerminalSessionCountChanged += OnActiveTerminalSessionCountChanged;
            ApplySnapshot(_monitor.Current);
        }
        _ = LoadServersAsync();
        _ = RefreshRuleSummaryAsync();
    }

    public void Deactivate()
    {
        CancelStatusAutoClose();
        if (_subscribed)
        {
            _subscribed = false;
            _monitor.SnapshotAvailable -= OnSnapshotAvailable;
            _session.ActiveTerminalSessionCountChanged -= OnActiveTerminalSessionCountChanged;
        }
    }

    private void OnSnapshotAvailable(object? sender, NetworkStatusSnapshot snapshot)
    {
        if (_dispatcher.HasThreadAccess) ApplySnapshot(snapshot);
        else _dispatcher.Enqueue(() => ApplySnapshot(snapshot));
    }

    private void ApplySnapshot(NetworkStatusSnapshot snapshot)
    {
        ApplyRuntimeState(snapshot.State);
        DownloadRate = ByteSizeFormatter.FormatRate(snapshot.DownloadBytesPerSecond);
        UploadRate = ByteSizeFormatter.FormatRate(snapshot.UploadBytesPerSecond);
        DownloadTotal = ByteSizeFormatter.Format(snapshot.DownloadedBytes);
        UploadTotal = ByteSizeFormatter.Format(snapshot.UploadedBytes);
        SessionUptime = ByteSizeFormatter.FormatDuration(snapshot.SessionUptime);
        TcpConnections = snapshot.TcpConnections.ToString();
        UdpSessions = snapshot.UdpSessions.ToString();
        RateHistory = snapshot.RateHistory;
        SyncActiveConnections(snapshot);
        UpdateActions();
    }

    private void SyncActiveConnections(NetworkStatusSnapshot snapshot)
    {
        var items = snapshot.ActiveConnections;
        if (items.Count == 0)
        {
            if (ActiveConnections.Count > 0) ActiveConnections.Clear();
            HasActiveConnections = false;
            return;
        }

        var activeIds = new HashSet<long>(items.Count);
        foreach (var item in items)
            activeIds.Add(item.Id);

        for (var i = ActiveConnections.Count - 1; i >= 0; i--)
        {
            if (!activeIds.Contains(ActiveConnections[i].Id))
                ActiveConnections.RemoveAt(i);
        }

        var terminalRuleLabel = Loc.GetString("RulesVM_TerminalRuleName");
        for (var targetIndex = 0; targetIndex < items.Count; targetIndex++)
        {
            var entry = items[targetIndex];
            var duration = snapshot.SampledAt - entry.StartedAt;
            if (duration < TimeSpan.Zero) duration = TimeSpan.Zero;
            var durationText = FormatConnectionDuration(duration);
            var displayTarget = string.IsNullOrEmpty(entry.HostName)
                ? entry.Target
                : $"{entry.HostName} ({entry.Target})";
            var toolTipText = string.IsNullOrWhiteSpace(entry.ProcessPath)
                ? displayTarget
                : $"{entry.ProcessPath}{Environment.NewLine}{displayTarget}";
            var ruleName = entry.IsTerminalRule ? terminalRuleLabel : entry.RuleName;
            var protocolLabel = entry.Protocol == ConnectionProtocol.Tcp ? "TCP" : "UDP";

            var existingIndex = FindConnectionIndex(entry.Id, targetIndex);
            if (existingIndex >= 0)
            {
                var existing = ActiveConnections[existingIndex];
                existing.Target = displayTarget;
                existing.DurationText = durationText;
                existing.ToolTipText = toolTipText;
                if (existingIndex != targetIndex)
                    ActiveConnections.Move(existingIndex, targetIndex);
            }
            else
            {
                ActiveConnections.Insert(
                    targetIndex,
                    new ActiveConnectionItem(
                        entry.Id,
                        protocolLabel,
                        entry.ProcessName,
                        displayTarget,
                        ruleName,
                        durationText,
                        toolTipText));
            }
        }

        HasActiveConnections = ActiveConnections.Count > 0;
    }

    private int FindConnectionIndex(long id, int startIndex)
    {
        for (var i = startIndex; i < ActiveConnections.Count; i++)
        {
            if (ActiveConnections[i].Id == id)
                return i;
        }
        return -1;
    }

    private static string FormatConnectionDuration(TimeSpan duration) =>
        duration.TotalHours >= 1
            ? $"{(int)duration.TotalHours:00}:{duration.Minutes:00}:{duration.Seconds:00}"
            : $"{duration.Minutes:00}:{duration.Seconds:00}";

    private void ApplyRuntimeState(RuntimeState state)
    {
        if (_runtimeStateInitialized && _runtimeState == state) return;
        _runtimeStateInitialized = true;
        _runtimeState = state;
        OnPropertyChanged(nameof(RuntimeState));
        var projectedStatus = state switch
        {
            RuntimeState.Running => Loc.GetString("MainVM_StatusRunning"),
            RuntimeState.Starting => Loc.GetString("MainVM_StatusStarting"),
            RuntimeState.Stopping => Loc.GetString("MainVM_StatusStopping"),
            RuntimeState.CleaningDriver => Loc.GetString("MainVM_StatusCleaningDriver"),
            RuntimeState.Faulted => Loc.GetString("MainVM_StatusError"),
            _ => Loc.GetString("MainVM_StatusStopped")
        };
        if (Status == projectedStatus) OnPropertyChanged(nameof(Status));
        else Status = projectedStatus;
        if (state is RuntimeState.Running or RuntimeState.Stopped &&
            StatusSeverity is InfoBarSeverity.Informational or InfoBarSeverity.Success)
            CloseStatus();
        OnPropertyChanged(nameof(IsRunningStatus));
        OnPropertyChanged(nameof(IsTransitionStatus));
        OnPropertyChanged(nameof(IsStoppedStatus));
        OnPropertyChanged(nameof(IsFaultedStatus));
        OnPropertyChanged(nameof(PrimaryActionSymbol));
        OnPropertyChanged(nameof(PrimaryActionToolTip));
        OnPropertyChanged(nameof(PrimaryActionAutomationName));
        ConnectionsEmptyText = Loc.GetString(
            state == RuntimeState.Running
                ? "MainVM_NoActiveConnections"
                : "MainVM_ConnectionsWhenStopped");
        if (state is RuntimeState.Running or RuntimeState.Stopped or RuntimeState.Faulted)
        {
            _ = RefreshRuleSummaryAsync();
            _ = LoadServersAsync();
        }
    }

    private async Task ToggleSessionAsync()
    {
        if (_operationActive) return;
        bool stopping = _runtimeState == RuntimeState.Running;
        _operationActive = true;
        UpdateActions();
        try
        {
            if (stopping)
            {
                if (!await ConfirmAndCloseTerminalSessionsAsync()) return;
                ShowStatus(Loc.GetString("MainVM_StoppingFiltering"));
                await _session.StopAsync();
                await RefreshRuleSummaryAsync();
            }
            else
            {
                if (!_privileges.IsAdministrator)
                {
                    var restart = await _dialogs.ConfirmAsync(
                        Loc.GetString("MainVM_AdminRequired"),
                        Loc.GetString("MainVM_AdminRequiredMessage"),
                        Loc.GetString("MainVM_RestartAsAdmin"));
                    if (restart) _privileges.RestartElevated();
                    return;
                }
                ShowStatus(Loc.GetString("MainVM_StartingFiltering"));
                await _session.StartAsync();
                // The runtime may publish Running just before the session service exposes
                // its immutable terminal-server snapshot, so refresh again after Start returns.
                await LoadServersAsync();
                await RefreshRuleSummaryAsync();
            }
        }
        catch (Exception ex)
        {
            _logs.Write(AppLogLevel.Error, "Session", ex.Message);
            ShowStatus(Loc.GetString("Common_OperationFailed"), InfoBarSeverity.Error);
            await _dialogs.ShowAsync(
                stopping ? Loc.GetString("MainVM_StopFailed") : Loc.GetString("MainVM_StartFailed"),
                Loc.GetString("Common_OperationFailed"));
        }
        finally
        {
            _operationActive = false;
            UpdateActions();
        }
    }

    public async Task<StartupAttemptResult> StartAutomaticallyAsync(
        IReadOnlyCollection<Guid>? ruleIds,
        int attempt,
        int totalAttempts,
        CancellationToken cancellationToken)
    {
        if (_operationActive || _runtimeState is RuntimeState.Running or RuntimeState.Starting)
        {
            await RefreshRuleSummaryAsync();
            return StartupAttemptResult.Success;
        }
        if (!_privileges.IsAdministrator)
        {
            _logs.Write(AppLogLevel.Error, "Startup", "Automatic filtering requires administrator privileges.");
            ShowStatus(Loc.GetString("Startup_AdminMissing"), InfoBarSeverity.Error);
            return StartupAttemptResult.NonRetryableFailure;
        }

        _operationActive = true;
        UpdateActions();
        try
        {
            _logs.Write(
                AppLogLevel.Information,
                "Startup",
                $"Automatic filtering attempt {attempt}/{totalAttempts} started; rule scope=" +
                (ruleIds is null ? "all enabled" : $"{ruleIds.Count} selected"));
            ShowStatus(Loc.GetString("Startup_Attempting", attempt, totalAttempts));
            if (ruleIds is null) await _session.StartAsync(cancellationToken);
            else await _session.StartAsync(ruleIds, cancellationToken);
            // Keep automatic start consistent with an interactive start.
            await LoadServersAsync();
            await RefreshRuleSummaryAsync();
            _logs.Write(
                AppLogLevel.Information,
                "Startup",
                $"Automatic filtering succeeded on attempt {attempt}/{totalAttempts}.");
            ShowStatus(
                Loc.GetString("Startup_AttemptSucceeded", attempt, totalAttempts),
                InfoBarSeverity.Success);
            return StartupAttemptResult.Success;
        }
        catch (Exception ex)
        {
            var retryable = StartupRetryPolicy.IsRetryable(ex);
            _logs.Write(
                retryable ? AppLogLevel.Warning : AppLogLevel.Error,
                "Startup",
                $"Automatic filtering attempt {attempt}/{totalAttempts} failed: {ex}");
            return retryable
                ? StartupAttemptResult.RetryableFailure
                : StartupAttemptResult.NonRetryableFailure;
        }
        finally
        {
            _operationActive = false;
            UpdateActions();
        }
    }

    public void ShowAutomaticRetryScheduled(int nextAttempt, int totalAttempts, TimeSpan delay)
    {
        var seconds = (int)delay.TotalSeconds;
        _logs.Write(
            AppLogLevel.Warning,
            "Startup",
            $"Automatic filtering will retry in {seconds} seconds; next attempt {nextAttempt}/{totalAttempts}.");
        ShowStatus(
            Loc.GetString("Startup_RetryScheduled", seconds, nextAttempt, totalAttempts),
            InfoBarSeverity.Warning);
    }

    public void ShowAutomaticStartFailed(int totalAttempts)
    {
        _logs.Write(
            AppLogLevel.Error,
            "Startup",
            $"Automatic filtering stopped after {totalAttempts} attempt(s).");
        ShowStatus(Loc.GetString("Startup_AttemptsExhausted", totalAttempts), InfoBarSeverity.Error);
    }

    public void ShowAutomaticStartConfigurationRequired()
    {
        _logs.Write(
            AppLogLevel.Error,
            "Startup",
            "Automatic filtering was skipped because no selected startup rules remain.");
        ShowStatus(Loc.GetString("Startup_RuleSelectionNeedsAttention"), InfoBarSeverity.Error);
    }

    public Task ToggleFromTrayAsync() => ToggleSessionAsync();

    public Task<bool> PrepareForShutdownAsync() => ConfirmAndCloseTerminalSessionsAsync();

    private void UpdateActions()
    {
        PrimaryActionText = _runtimeState switch
        {
            RuntimeState.Running => Loc.GetString("MainVM_ActionStop"),
            RuntimeState.Faulted => Loc.GetString("MainVM_ActionRetry"),
            RuntimeState.Stopped => Loc.GetString("MainVM_ActionStart"),
            RuntimeState.Starting => Loc.GetString("MainVM_ActionStarting"),
            RuntimeState.Stopping => Loc.GetString("MainVM_ActionStopping"),
            RuntimeState.CleaningDriver => Loc.GetString("MainVM_ActionCleaning"),
            _ => Loc.GetString("MainVM_ActionStart")
        };
        PrimaryActionEnabled =
            _runtimeState is RuntimeState.Stopped or RuntimeState.Faulted or RuntimeState.Running &&
            !_operationActive;
        _openCmdCommand.RaiseCanExecuteChanged();
        _openPowerShellCommand.RaiseCanExecuteChanged();
        _openPowerShell7Command.RaiseCanExecuteChanged();
    }

    private void ShowStatus(string message, InfoBarSeverity severity = InfoBarSeverity.Informational)
    {
        CancelStatusAutoClose();
        StatusMessage = message;
        StatusSeverity = severity;
        StatusOpen = true;
        if (severity is InfoBarSeverity.Informational or InfoBarSeverity.Success)
        {
            var cts = new CancellationTokenSource();
            _statusCloseCts = cts;
            _ = AutoCloseStatusAsync(cts);
        }
    }

    private async Task AutoCloseStatusAsync(CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(2750), cts.Token).ConfigureAwait(false);
            _dispatcher.Enqueue(() =>
            {
                if (!ReferenceEquals(_statusCloseCts, cts)) return;
                _statusCloseCts = null;
                cts.Dispose();
                StatusOpen = false;
            });
        }
        catch (OperationCanceledException) { }
    }

    private void CloseStatus()
    {
        CancelStatusAutoClose();
        StatusOpen = false;
    }

    private void CancelStatusAutoClose()
    {
        var cts = _statusCloseCts;
        _statusCloseCts = null;
        if (cts is null) return;
        cts.Cancel();
        cts.Dispose();
    }

    private async Task LoadServersAsync()
    {
        try
        {
            var servers = _runtimeState == RuntimeState.Running
                ? _session.ActiveTerminalServers
                : await _servers.GetServersAsync();
            var selectedId = SelectedGlobalProxyServer?.Id;
            AvailableServers = servers;
            SelectedGlobalProxyServer = servers.FirstOrDefault(server => server.Id == selectedId)
                                        ?? servers.FirstOrDefault();
        }
        catch { }
    }

    private async Task RefreshRuleSummaryAsync()
    {
        try
        {
            var configuration = ConfigMigration.ToCurrent(await _settings.LoadAsync());
            var configured = configuration.Rules
                .Where(rule => rule.Enabled)
                .Select(rule => new ActiveRuleInfo(rule.Id, rule.Name))
                .ToList();
            if (configuration.TerminalProxy.Enabled)
                configured.Add(new ActiveRuleInfo(
                    TerminalProxySettings.SystemRuleId,
                    Loc.GetString("RulesVM_TerminalRuleName")));
            void Apply()
            {
                _configuredEnabledRules = configured;
                _configuredTerminalProxy = configuration.TerminalProxy.DeepCopy();
                ApplyTerminalPresentation();
                ApplyRuleSummary();
            }
            if (_dispatcher.HasThreadAccess) Apply();
            else _dispatcher.Enqueue(Apply);
        }
        catch (Exception ex)
        {
            _logs.Write(AppLogLevel.Warning, "Overview", $"Could not load rule summary: {ex.Message}");
        }
    }

    private void ApplyRuleSummary()
    {
        var usesActiveRules = _runtimeState == RuntimeState.Running;
        var rules = usesActiveRules
            ? _session.ActiveRules.ToList()
            : _configuredEnabledRules.ToList();
        if (usesActiveRules && _session.ActiveTerminalProxy.Enabled)
            rules.Add(new ActiveRuleInfo(
                TerminalProxySettings.SystemRuleId,
                Loc.GetString("RulesVM_TerminalRuleName")));
        RuleSummaryTitle = Loc.GetString(
            usesActiveRules ? "MainVM_ActiveRulesTitle" : "MainVM_EnabledRulesTitle");
        RuleCountText = Loc.GetString("MainVM_RuleCount", rules.Count);
        HasEnabledRules = rules.Count > 0;
        if (!HasEnabledRules)
        {
            RuleNamesText = Loc.GetString("MainVM_NoEnabledRules");
            RuleNamesToolTip = RuleNamesText;
            VisibleRuleNames = [];
            MoreRulesText = string.Empty;
            HasMoreRules = false;
            return;
        }

        const int maxVisibleChips = 8;
        var names = rules.Select(rule => rule.Name).ToArray();
        var visibleNames = names.Take(maxVisibleChips).ToArray();
        var remaining = names.Length - visibleNames.Length;
        VisibleRuleNames = visibleNames;
        HasMoreRules = remaining > 0;
        MoreRulesText = remaining > 0 ? Loc.GetString("MainVM_MoreRules", remaining) : string.Empty;
        RuleNamesText = remaining > 0
            ? string.Join("  ·  ", visibleNames.Append(MoreRulesText))
            : string.Join("  ·  ", visibleNames);
        RuleNamesToolTip = string.Join(Environment.NewLine, names);
    }

    private void ApplyTerminalPresentation()
    {
        var terminal = _runtimeState == RuntimeState.Running
            ? _session.ActiveTerminalProxy
            : _configuredTerminalProxy;
        ShowTerminalCard = terminal.Enabled;
        ShowCmdButton = terminal.Enabled;
        ShowWindowsPowerShellButton = terminal.Enabled;
        ShowPowerShell7Button = terminal.Enabled &&
                                _session.IsTerminalShellAvailable(TerminalShellKind.PowerShell7);
        var useWindowsTerminal = terminal.OpenMode == TerminalOpenMode.WindowsTerminal &&
                                 _session.IsWindowsTerminalAvailable;
        TerminalOpenModeText = Loc.GetString(
            useWindowsTerminal
                ? "MainVM_TerminalOpenModeWindowsTerminal"
                : "MainVM_TerminalOpenModeSystemDefault");
        UpdateActions();
    }

    private bool CanOpenTerminal(TerminalShellKind shell)
    {
        if (_operationActive || _runtimeState != RuntimeState.Running ||
            SelectedGlobalProxyServer is null)
            return false;
        return shell switch
        {
            TerminalShellKind.Cmd => ShowCmdButton && _session.IsTerminalShellAvailable(shell),
            TerminalShellKind.WindowsPowerShell => ShowWindowsPowerShellButton && _session.IsTerminalShellAvailable(shell),
            TerminalShellKind.PowerShell7 => ShowPowerShell7Button && _session.IsTerminalShellAvailable(shell),
            _ => false
        };
    }

    private async Task OpenTerminalAsync(TerminalShellKind shell)
    {
        if (_operationActive || SelectedGlobalProxyServer is not { } server) return;
        _operationActive = true;
        UpdateActions();
        try
        {
            var requestedMode = _session.ActiveTerminalProxy.OpenMode;
            var actualMode = await _session.LaunchTerminalAsync(shell, server.Id);
            TerminalOpenModeText = Loc.GetString(
                actualMode == TerminalOpenMode.WindowsTerminal
                    ? "MainVM_TerminalOpenModeWindowsTerminal"
                    : "MainVM_TerminalOpenModeSystemDefault");
            var modeDetails = actualMode == requestedMode
                ? $"{actualMode} mode"
                : $"{actualMode} mode (fell back from {requestedMode})";
            _logs.Write(AppLogLevel.Information, "TerminalProxy",
                $"Opened {shell} process-tree session in {modeDetails} with server '{server.Name}'.");
            ShowStatus(Loc.GetString("MainVM_TerminalOpened", server.Name), InfoBarSeverity.Success);
        }
        catch (Exception ex)
        {
            _logs.Write(AppLogLevel.Error, "TerminalProxy", ex.Message);
            ShowStatus(Loc.GetString("MainVM_TerminalOpenFailed"), InfoBarSeverity.Error);
        }
        finally
        {
            _operationActive = false;
            UpdateActions();
        }
    }

    private async Task<bool> ConfirmAndCloseTerminalSessionsAsync()
    {
        var count = _session.ActiveTerminalSessionCount;
        if (count == 0) return true;
        var confirmed = await _dialogs.ConfirmAsync(
            Loc.GetString("MainVM_CloseTerminalsTitle"),
            Loc.GetString("MainVM_CloseTerminalsMessage", count),
            Loc.GetString("MainVM_CloseTerminalsButton"));
        if (!confirmed) return false;
        await _session.CloseTerminalSessionsAsync();
        return _session.ActiveTerminalSessionCount == 0;
    }

    private void OnActiveTerminalSessionCountChanged(object? sender, int count)
    {
        void Apply()
        {
            ActiveTerminalSessionsText = Loc.GetString("MainVM_TerminalSessions", count);
            OnPropertyChanged(nameof(HasActiveTerminalSessions));
        }
        if (_dispatcher.HasThreadAccess) Apply();
        else _dispatcher.Enqueue(Apply);
    }

    public void Dispose()
    {
        Deactivate();
    }
}
