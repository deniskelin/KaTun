using System.Diagnostics;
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

internal sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly INetworkMonitorService _monitor;
    private readonly IAppTunSessionService _session;
    private readonly IServerService _servers;
    private readonly IRuleService _rules;
    private readonly IAppDialogService _dialogs;
    private readonly IPrivilegeService _privileges;
    private readonly ILogService _logs;
    private readonly IUiDispatcher _dispatcher;
    private readonly AsyncRelayCommand _primaryCommand;
    private readonly AsyncRelayCommand _openCmdCommand;
    private readonly AsyncRelayCommand _openPowerShellCommand;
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
    private bool _hasEnabledRules;
    private Socks5AuthRelay? _activeRelay;

    public MainViewModel(
        INetworkMonitorService monitor,
        IAppTunSessionService session,
        IServerService servers,
        IRuleService rules,
        IAppDialogService dialogs,
        IPrivilegeService privileges,
        ILogService logs,
        IUiDispatcher dispatcher)
    {
        _monitor = monitor;
        _session = session;
        _servers = servers;
        _rules = rules;
        _dialogs = dialogs;
        _privileges = privileges;
        _logs = logs;
        _dispatcher = dispatcher;
        _primaryCommand = new AsyncRelayCommand(ToggleSessionAsync, () => PrimaryActionEnabled);
        _openCmdCommand = new AsyncRelayCommand(OpenCmdAsync, () => GlobalProxyCmdEnabled);
        _openPowerShellCommand = new AsyncRelayCommand(OpenPowerShellAsync, () => GlobalProxyCmdEnabled);
    }

    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public string DownloadRate { get => _downloadRate; private set => SetProperty(ref _downloadRate, value); }
    public string UploadRate { get => _uploadRate; private set => SetProperty(ref _uploadRate, value); }
    public string DownloadTotal { get => _downloadTotal; private set => SetProperty(ref _downloadTotal, value); }
    public string UploadTotal { get => _uploadTotal; private set => SetProperty(ref _uploadTotal, value); }
    public string SessionUptime { get => _sessionUptime; private set => SetProperty(ref _sessionUptime, value); }
    public string TcpConnections { get => _tcpConnections; private set => SetProperty(ref _tcpConnections, value); }
    public string UdpSessions { get => _udpSessions; private set => SetProperty(ref _udpSessions, value); }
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
    public bool UsesDangerActionStyle =>
        _runtimeState is RuntimeState.Running or RuntimeState.Stopping or RuntimeState.CleaningDriver;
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
            }
        }
    }
    public bool GlobalProxyCmdEnabled =>
        SelectedGlobalProxyServer is not null && !_operationActive;
    public string RuleSummaryTitle { get => _ruleSummaryTitle; private set => SetProperty(ref _ruleSummaryTitle, value); }
    public string RuleCountText { get => _ruleCountText; private set => SetProperty(ref _ruleCountText, value); }
    public string RuleNamesText { get => _ruleNamesText; private set => SetProperty(ref _ruleNamesText, value); }
    public string RuleNamesToolTip { get => _ruleNamesToolTip; private set => SetProperty(ref _ruleNamesToolTip, value); }
    public bool HasEnabledRules { get => _hasEnabledRules; private set => SetProperty(ref _hasEnabledRules, value); }

    public void Activate()
    {
        if (!_subscribed)
        {
            _subscribed = true;
            _monitor.SnapshotAvailable += OnSnapshotAvailable;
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
        UpdateActions();
    }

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
        OnPropertyChanged(nameof(UsesDangerActionStyle));
        if (state is RuntimeState.Running or RuntimeState.Stopped or RuntimeState.Faulted)
            _ = RefreshRuleSummaryAsync();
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
            AvailableServers = await _servers.GetServersAsync();
            SelectedGlobalProxyServer ??= AvailableServers.FirstOrDefault();
        }
        catch { }
    }

    private async Task RefreshRuleSummaryAsync()
    {
        try
        {
            var rules = await _rules.GetRulesAsync();
            var configured = rules
                .Where(rule => rule.Enabled)
                .Select(rule => new ActiveRuleInfo(rule.Id, rule.Name))
                .ToArray();
            void Apply()
            {
                _configuredEnabledRules = configured;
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
        var usesActiveRules = _runtimeState == RuntimeState.Running && _session.ActiveRules.Count > 0;
        var rules = usesActiveRules ? _session.ActiveRules : _configuredEnabledRules;
        RuleSummaryTitle = Loc.GetString(
            usesActiveRules ? "MainVM_ActiveRulesTitle" : "MainVM_EnabledRulesTitle");
        RuleCountText = Loc.GetString("MainVM_RuleCount", rules.Count);
        HasEnabledRules = rules.Count > 0;
        if (!HasEnabledRules)
        {
            RuleNamesText = Loc.GetString("MainVM_NoEnabledRules");
            RuleNamesToolTip = RuleNamesText;
            return;
        }

        var names = rules.Select(rule => rule.Name).ToArray();
        var visibleNames = names.Take(5).ToList();
        if (names.Length > visibleNames.Count)
            visibleNames.Add(Loc.GetString("MainVM_MoreRules", names.Length - visibleNames.Count));
        RuleNamesText = string.Join("  ·  ", visibleNames);
        RuleNamesToolTip = string.Join(Environment.NewLine, names);
    }

    // Launch the shell client directly. Windows 11 delegates console clients to
    // the user's configured default terminal host; hard-coding wt.exe would not.
    private Task OpenCmdAsync() => OpenGlobalProxyShellAsync("cmd.exe");
    private Task OpenPowerShellAsync() => OpenGlobalProxyShellAsync("powershell.exe");

    private async Task OpenGlobalProxyShellAsync(string shellExe)
    {
        if (SelectedGlobalProxyServer is not { } server)
        {
            _logs.Write(AppLogLevel.Warning, "GlobalProxyCmd", "No server selected");
            ShowStatus(Loc.GetString("MainVM_NoServerSelected"), InfoBarSeverity.Warning);
            return;
        }

        var shellName = string.Equals(shellExe, "powershell.exe", StringComparison.OrdinalIgnoreCase) ? "PowerShell" : "CMD";

        try
        {
            var proxyUrl = BuildProxyUrl(server);
            if (proxyUrl is null)
            {
                _logs.Write(AppLogLevel.Error, "GlobalProxyCmd", $"Could not build proxy URL: invalid host for server '{server.Name}'");
                ShowStatus(Loc.GetString("MainVM_ProxyUrlError"), InfoBarSeverity.Error);
                return;
            }

            Socks5AuthRelay? relay = null;

            if (server.Protocol == ProxyProtocol.Socks5 && server.AuthenticationEnabled && !string.IsNullOrEmpty(server.Username))
            {
                _logs.Write(AppLogLevel.Information, "GlobalProxyCmd", $"Starting SOCKS5 relay for {server.Name}");
                try
                {
                    var password = UserSecretProtector.Unprotect(server.ProtectedPassword);
                    relay = new Socks5AuthRelay(_logs, server.ToProxySettings(), password ?? "");
                    relay.Start();
                    _logs.Write(AppLogLevel.Information, "GlobalProxyCmd", $"SOCKS5 relay listening on 127.0.0.1:{relay.LocalPort}");
                    proxyUrl = $"socks5://127.0.0.1:{relay.LocalPort}";
                }
                catch (Exception ex)
                {
                    _logs.Write(AppLogLevel.Error, "GlobalProxyCmd", $"SOCKS5 relay failed: {ex.Message}");
                    ShowStatus(Loc.GetString("MainVM_RelayFailed"), InfoBarSeverity.Error);
                    relay?.Dispose();
                    return;
                }
            }

            var psi = new ProcessStartInfo
            {
                FileName = shellExe,
                UseShellExecute = false,
                CreateNoWindow = false,
            };
            if (relay is not null)
            {
                var httpUrl = $"http://127.0.0.1:{relay.LocalPort}";
                psi.Environment["HTTP_PROXY"] = httpUrl;
                psi.Environment["http_proxy"] = httpUrl;
                psi.Environment["HTTPS_PROXY"] = httpUrl;
                psi.Environment["https_proxy"] = httpUrl;
            }
            else
            {
                psi.Environment["HTTP_PROXY"] = proxyUrl;
                psi.Environment["http_proxy"] = proxyUrl;
                psi.Environment["HTTPS_PROXY"] = proxyUrl;
                psi.Environment["https_proxy"] = proxyUrl;
            }
            psi.Environment["ALL_PROXY"] = proxyUrl;
            psi.Environment["all_proxy"] = proxyUrl;

            var proc = Process.Start(psi);
            if (proc is not null && relay is not null)
            {
                var capturedRelay = relay;
                _ = proc.WaitForExitAsync().ContinueWith(_ =>
                {
                    capturedRelay.Dispose();
                    _logs.Write(AppLogLevel.Information, "GlobalProxyCmd", "SOCKS5 relay closed");
                });
            }

            _logs.Write(
                AppLogLevel.Information,
                "GlobalProxyCmd",
                $"Opened {shellName} with {server.Protocol} proxy '{server.Name}' at {server.Host}:{server.Port}");
            ShowStatus(Loc.GetString("MainVM_ShellOpened", shellName, server.Protocol, server.Name));
        }
        catch (Exception ex)
        {
            _logs.Write(AppLogLevel.Error, "GlobalProxyCmd", ex.Message);
            ShowStatus(Loc.GetString("Common_OperationFailed"), InfoBarSeverity.Error);
        }
    }

    private static string? BuildProxyUrl(ServerProfile server)
    {
        try
        {
            var scheme = server.Protocol == ProxyProtocol.Socks5 ? "socks5" : "http";
            var host = server.Host?.Trim();
            if (string.IsNullOrEmpty(host)) return null;
            if (server.AuthenticationEnabled && !string.IsNullOrEmpty(server.Username))
            {
                var password = UserSecretProtector.Unprotect(server.ProtectedPassword);
                var user = Uri.EscapeDataString(server.Username);
                var pass = Uri.EscapeDataString(password ?? "");
                return $"{scheme}://{user}:{pass}@{host}:{server.Port}";
            }
            return $"{scheme}://{host}:{server.Port}";
        }
        catch { return null; }
    }

    public void Dispose()
    {
        Deactivate();
        _activeRelay?.Dispose();
        _activeRelay = null;
    }
}
