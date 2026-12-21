using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using AppTun.Core.Configuration;
using AppTun.Core.Logging;
using AppTun.Core.Monitoring;
using AppTun.Core.Runtime;
using AppTun.WinUI.Infrastructure;
using AppTun.WinUI.Services;
using Microsoft.UI.Xaml.Controls;

namespace AppTun.WinUI.ViewModels;

internal enum ProxyTestState { Idle, Testing, Success, Failed, TimedOut, Canceled }

internal sealed record ServerListItem(ServerProfile Server, string Name, string Protocol, string Endpoint, bool IsDraft);

internal sealed class ServersViewModel : ObservableObject, IDisposable
{
    private readonly IServerService _servers;
    private readonly IAppTunSessionService _session;
    private readonly INetworkMonitorService _monitor;
    private readonly ILogService _logs;
    private readonly IAppDialogService _dialogs;
    private readonly IUiDispatcher _dispatcher;
    private readonly AsyncRelayCommand _saveCommand;
    private readonly AsyncRelayCommand _deleteCommand;
    private readonly AsyncRelayCommand _testCommand;
    private readonly RelayCommand _addCommand;
    private readonly RelayCommand _discardCommand;
    private ServerListItem? _selectedServer;
    private bool _subscribed;
    private bool _suppressDirty;
    private bool _isDirty;
    private string? _pendingPortText;
    private bool _isEditable = true;
    private string _name = "";
    private string _selectedProtocol = nameof(ProxyProtocol.Socks5);
    private string _host = "127.0.0.1";
    private double _port = 1080;
    private bool _authenticationEnabled;
    private string _username = "";
    private string _password = "";
    private string _notes = "";
    private bool _statusOpen;
    private string _statusMessage = "";
    private InfoBarSeverity _statusSeverity;
    private bool _isTesting;
    private ProxyTestState _testState;
    private string _testMessage = "";
    private string? _testTitleOverride;
    private long _testVersion;
    private CancellationTokenSource? _testCts;

    public ServersViewModel(
        IServerService servers,
        IAppTunSessionService session,
        INetworkMonitorService monitor,
        ILogService logs,
        IAppDialogService dialogs,
        IUiDispatcher dispatcher)
    {
        _servers = servers;
        _session = session;
        _monitor = monitor;
        _logs = logs;
        _dialogs = dialogs;
        _dispatcher = dispatcher;
        _addCommand = new RelayCommand(AddServer, () => IsEditable && !IsDirty);
        _discardCommand = new RelayCommand(DiscardChanges, () => IsDirty);
        _saveCommand = new AsyncRelayCommand(SaveAsync,
            () => IsEditable && IsDirty && SelectedServer is not null && IsDraftValid());
        _deleteCommand = new AsyncRelayCommand(DeleteAsync,
            () => IsEditable && SelectedServer is { IsDraft: false } && !IsDirty);
        _testCommand = new AsyncRelayCommand(TestAsync,
            () => IsEditable && SelectedServer is not null && !IsTesting && IsDraftValid());
    }

    public ObservableCollection<ServerListItem> Items { get; } = [];
    public IReadOnlyList<string> Protocols { get; } = Enum.GetNames<ProxyProtocol>();
    public ICommand AddCommand => _addCommand;
    public ICommand DiscardCommand => _discardCommand;
    public ICommand SaveCommand => _saveCommand;
    public ICommand DeleteCommand => _deleteCommand;
    public ICommand TestCommand => _testCommand;
    public bool HasServers => Items.Count > 0;
    public ServerListItem? SelectedServer
    {
        get => _selectedServer;
        set
        {
            if (ReferenceEquals(_selectedServer, value)) return;
            if (IsDirty && _selectedServer is not null)
            {
                ShowStatus(Loc.GetString("ServersVM_UnsavedChangesSelect"), InfoBarSeverity.Warning);
                OnPropertyChanged();
                return;
            }
            if (!SetProperty(ref _selectedServer, value)) return;
            LoadDraft(value?.Server);
            RaiseCommands();
        }
    }
    public string Name { get => _name; set => SetDraft(ref _name, value); }
    public string SelectedProtocol { get => _selectedProtocol; set => SetDraft(ref _selectedProtocol, value); }
    public string Host { get => _host; set => SetDraft(ref _host, value); }
    public double Port
    {
        get => _port;
        set
        {
            _pendingPortText = null;
            SetDraft(ref _port, value);
        }
    }
    public bool AuthenticationEnabled
    {
        get => _authenticationEnabled;
        set
        {
            if (!SetDraft(ref _authenticationEnabled, value)) return;
            OnPropertyChanged(nameof(AuthenticationFieldsEnabled));
        }
    }
    public bool AuthenticationFieldsEnabled => AuthenticationEnabled && IsEditable;
    public string Username { get => _username; set => SetDraft(ref _username, value); }
    public string Password { get => _password; set => SetDraft(ref _password, value); }
    public string Notes { get => _notes; set => SetDraft(ref _notes, value); }
    public bool IsDirty
    {
        get => _isDirty;
        private set
        {
            if (!SetProperty(ref _isDirty, value)) return;
            RaiseCommands();
        }
    }
    public bool IsEditable
    {
        get => _isEditable;
        private set
        {
            if (!SetProperty(ref _isEditable, value)) return;
            OnPropertyChanged(nameof(AuthenticationFieldsEnabled));
            RaiseCommands();
        }
    }
    public bool StatusOpen { get => _statusOpen; set => SetProperty(ref _statusOpen, value); }
    public string StatusMessage { get => _statusMessage; private set => SetProperty(ref _statusMessage, value); }
    public InfoBarSeverity StatusSeverity { get => _statusSeverity; private set => SetProperty(ref _statusSeverity, value); }
    public bool IsTesting
    {
        get => _isTesting;
        private set
        {
            if (!SetProperty(ref _isTesting, value)) return;
            OnPropertyChanged(nameof(TestButtonText));
            RaiseCommands();
        }
    }
    public string TestButtonText => IsTesting
        ? Loc.GetString("ServersVM_Testing")
        : Loc.GetString("ServersVM_TestProxy");
    public ProxyTestState TestState => _testState;
    public long TestVersion => Volatile.Read(ref _testVersion);
    public bool IsTestStatusVisible => _testState != ProxyTestState.Idle;
    public string TestTitle => _testTitleOverride ?? (_testState switch
    {
        ProxyTestState.Testing => Loc.GetString("ServersVM_TestingConnection"),
        ProxyTestState.Success => Loc.GetString("ServersVM_TestSuccess"),
        ProxyTestState.TimedOut => Loc.GetString("ServersVM_TestTimeout"),
        ProxyTestState.Canceled => Loc.GetString("ServersVM_TestCanceled"),
        ProxyTestState.Failed => Loc.GetString("ServersVM_TestFailed"),
        _ => ""
    });
    public string TestMessage => _testMessage;
    public InfoBarSeverity TestSeverity => _testState switch
    {
        ProxyTestState.Success => InfoBarSeverity.Success,
        ProxyTestState.Failed or ProxyTestState.TimedOut => InfoBarSeverity.Error,
        ProxyTestState.Canceled => InfoBarSeverity.Warning,
        _ => InfoBarSeverity.Informational
    };
    public string TestAccessibleText => string.IsNullOrEmpty(TestMessage) ? TestTitle : $"{TestTitle}. {TestMessage}";

    public bool TryLeaveEditor()
    {
        if (!IsDirty) return true;
        ShowStatus(Loc.GetString("ServersVM_UnsavedChangesBack"), InfoBarSeverity.Warning);
        return false;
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
        if (!IsDirty) await RefreshAsync();
        else ShowStatus(Loc.GetString("ServersVM_UnsavedChangesSwitch"), InfoBarSeverity.Warning);
    }

    public void Deactivate()
    {
        if (!_subscribed) return;
        _subscribed = false;
        _monitor.SnapshotAvailable -= OnSnapshotAvailable;
        _servers.ServersChanged -= OnServersChanged;
        InvalidateTest();
    }

    private async Task RefreshAsync(Guid? preferredId = null)
    {
        var selectedId = preferredId ?? SelectedServer?.Server.Id;
        var servers = await _servers.GetServersAsync();
        Items.Clear();
        foreach (var server in servers)
            Items.Add(ToItem(server, false));
        OnPropertyChanged(nameof(HasServers));
        SelectedServer = Items.FirstOrDefault(item => item.Server.Id == selectedId) ?? Items.FirstOrDefault();
    }

    private void AddServer()
    {
        var name = UniqueNewServerName();
        var server = new ServerProfile { Name = name };
        var item = ToItem(server, true);
        Items.Add(item);
        OnPropertyChanged(nameof(HasServers));
        SelectedServer = item;
        IsDirty = true;
    }

    private async Task SaveAsync()
    {
        if (SelectedServer is null) return;
        try
        {
            var server = BuildDraft();
            if (SelectedServer.IsDraft) await _servers.AddAsync(server);
            else await _servers.UpdateAsync(server);
            IsDirty = false;
            await RefreshAsync(server.Id);
            ShowStatus(Loc.GetString("ServersVM_ServerSaved"), InfoBarSeverity.Success);
        }
        catch (Exception ex)
        {
            _logs.Write(AppLogLevel.Error, "Servers", $"Save failed: {ex}");
            ShowStatus(Loc.GetString("ServersVM_SaveFailed"), InfoBarSeverity.Error);
        }
    }

    private async Task DeleteAsync()
    {
        if (SelectedServer is not { IsDraft: false } selected) return;
        try
        {
            var references = await _servers.GetReferencesAsync(selected.Server.Id);
            if (references.Count > 0)
            {
                ShowStatus(
                    Loc.GetString("ServersVM_ServerInUse", references.Count, string.Join(", ", references.RuleNames)),
                    InfoBarSeverity.Error);
                return;
            }
            if (!await _dialogs.ConfirmAsync(
                    Loc.GetString("ServersVM_DeleteTitle"),
                    Loc.GetString("ServersVM_DeleteMessage", selected.Name),
                    Loc.GetString("ServersVM_DeleteButton")))
                return;
            await _servers.DeleteAsync(selected.Server.Id);
            await RefreshAsync();
            ShowStatus(Loc.GetString("ServersVM_ServerDeleted"), InfoBarSeverity.Success);
        }
        catch (Exception ex)
        {
            _logs.Write(AppLogLevel.Error, "Servers", $"Delete failed: {ex}");
            ShowStatus(Loc.GetString("ServersVM_DeleteFailed"), InfoBarSeverity.Error);
        }
    }

    private void DiscardChanges()
    {
        if (SelectedServer is null) return;
        if (SelectedServer.IsDraft)
        {
            Items.Remove(SelectedServer);
            OnPropertyChanged(nameof(HasServers));
            _selectedServer = null;
            OnPropertyChanged(nameof(SelectedServer));
            IsDirty = false;
            SelectedServer = Items.FirstOrDefault();
            return;
        }
        LoadDraft(SelectedServer.Server);
        IsDirty = false;
        ShowStatus(Loc.GetString("ServersVM_ChangesDiscarded"));
    }

    private async Task TestAsync()
    {
        var serverId = SelectedServer?.Server.Id ?? Guid.Empty;
        var version = Interlocked.Increment(ref _testVersion);
        _testCts?.Cancel();
        _testCts?.Dispose();
        var cts = new CancellationTokenSource();
        _testCts = cts;
        IsTesting = true;
        SetTest(ProxyTestState.Testing, Loc.GetString("ServersVM_TestConnectingMessage"));
        var stopwatch = Stopwatch.StartNew();
        try
        {
            var draft = BuildDraft();
            var password = AuthenticationEnabled ? Password : "";
            var result = await _session.TestProxyAsync(
                draft.ToProxySettings(),
                password,
                cts.Token);
            if (!CanPublishTest(version, serverId)) return;
            stopwatch.Stop();
            var message = Loc.GetString(
                "ServersVM_TestConnectedMessage",
                draft.Host,
                draft.Port,
                result.TargetHost,
                result.TargetPort,
                stopwatch.ElapsedMilliseconds);
            SetTest(ProxyTestState.Success, message);
            _logs.Write(AppLogLevel.Information, "Proxy test", message);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            if (CanPublishTest(version, serverId))
                SetTest(ProxyTestState.Canceled, Loc.GetString("ServersVM_TestCanceledMessage"));
        }
        catch (OperationCanceledException)
        {
            if (CanPublishTest(version, serverId))
                SetTest(ProxyTestState.TimedOut, Loc.GetString("ServersVM_TimeoutMessage"));
        }
        catch (Exception ex)
        {
            if (!CanPublishTest(version, serverId)) return;
            var failure = DescribeFailure(ex);
            SetTest(ProxyTestState.Failed, failure.Message, failure.Title);
            _logs.Write(AppLogLevel.Error, "Proxy test", $"{failure.Title}: {failure.Message}");
        }
        finally
        {
            if (ReferenceEquals(_testCts, cts))
            {
                _testCts = null;
                IsTesting = false;
            }
            cts.Dispose();
        }
    }

    public void UpdatePortText(string text)
    {
        if (_suppressDirty) return;
        var trimmed = text.Trim();
        _pendingPortText = trimmed;
        var committedText = double.IsFinite(_port) && _port == Math.Truncate(_port)
            ? ((int)_port).ToString()
            : string.Empty;
        if (!string.Equals(trimmed, committedText, StringComparison.Ordinal))
        {
            if (!IsDirty) IsDirty = true;
            InvalidateTest();
        }
        RaiseCommands();
    }

    private ServerProfile BuildDraft()
    {
        var id = SelectedServer?.Server.Id ?? Guid.NewGuid();
        var server = new ServerProfile
        {
            Id = id,
            Name = Name.Trim(),
            Protocol = Enum.Parse<ProxyProtocol>(SelectedProtocol),
            Host = Host.Trim(),
            Port = ResolveDraftPort(),
            AuthenticationEnabled = AuthenticationEnabled,
            Username = AuthenticationEnabled ? Username : "",
            ProtectedPassword = AuthenticationEnabled ? UserSecretProtector.Protect(Password) : "",
            Notes = Notes.Trim()
        };
        ConfigValidator.ValidateServer(server);
        return server;
    }

    private int ResolveDraftPort()
    {
        if (_pendingPortText is not null)
        {
            if (!int.TryParse(_pendingPortText, out var parsed) || parsed is < 1 or > 65_535)
                throw new InvalidDataException("Port must be between 1 and 65535.");
            return parsed;
        }
        return RequireInteger(Port);
    }

    private void LoadDraft(ServerProfile? server)
    {
        _suppressDirty = true;
        try
        {
            _pendingPortText = null;
            Name = server?.Name ?? "";
            SelectedProtocol = (server?.Protocol ?? ProxyProtocol.Socks5).ToString();
            Host = server?.Host ?? "127.0.0.1";
            Port = server?.Port ?? 1080;
            AuthenticationEnabled = server?.AuthenticationEnabled ?? false;
            Username = server?.Username ?? "";
            try { Password = server is null ? "" : UserSecretProtector.Unprotect(server.ProtectedPassword); }
            catch (Exception ex)
            {
                Password = "";
                _logs.Write(AppLogLevel.Error, "Servers", $"Saved password decryption failed: {ex.Message}");
                ShowStatus(Loc.GetString("ServersVM_PasswordDecryptFailed"), InfoBarSeverity.Error);
            }
            Notes = server?.Notes ?? "";
            IsDirty = false;
            InvalidateTest();
        }
        finally { _suppressDirty = false; }
    }

    private bool SetDraft<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (!SetProperty(ref field, value, propertyName)) return false;
        if (!_suppressDirty)
        {
            IsDirty = true;
            InvalidateTest();
        }
        RaiseCommands();
        return true;
    }

    private bool IsDraftValid()
    {
        if (SelectedServer is null ||
            !Enum.TryParse<ProxyProtocol>(SelectedProtocol, out var protocol))
            return false;
        try
        {
            var name = Name.Trim();
            var candidate = new ServerProfile
            {
                Id = SelectedServer.Server.Id,
                Name = name,
                Protocol = protocol,
                Host = Host.Trim(),
                Port = ResolveDraftPort(),
                AuthenticationEnabled = AuthenticationEnabled,
                Username = AuthenticationEnabled ? Username : "",
                ProtectedPassword = "",
                Notes = Notes.Trim()
            };
            ConfigValidator.ValidateServer(candidate);
            return !Items.Any(item =>
                item.Server.Id != candidate.Id &&
                item.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or OverflowException)
        {
            return false;
        }
    }

    private string UniqueNewServerName()
    {
        var names = Items.Select(item => item.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var baseName = Loc.GetString("ServersVM_NewServer");
        if (!names.Contains(baseName)) return baseName;
        for (var index = 2; ; index++)
        {
            var candidate = Loc.GetString("ServersVM_NewServerN", index);
            if (!names.Contains(candidate)) return candidate;
        }
    }

    private static ServerListItem ToItem(ServerProfile server, bool draft) =>
        new(server.DeepCopy(), server.Name, server.Protocol.ToString(), $"{server.Host}:{server.Port}", draft);

    private void InvalidateTest()
    {
        Interlocked.Increment(ref _testVersion);
        _testCts?.Cancel();
        SetTest(ProxyTestState.Idle, "");
    }

    private bool CanPublishTest(long version, Guid serverId) =>
        _subscribed &&
        version == Volatile.Read(ref _testVersion) &&
        SelectedServer?.Server.Id == serverId;

    private void SetTest(ProxyTestState state, string message, string? titleOverride = null)
    {
        _testState = state;
        _testMessage = message;
        _testTitleOverride = titleOverride;
        OnPropertyChanged(nameof(TestState));
        OnPropertyChanged(nameof(IsTestStatusVisible));
        OnPropertyChanged(nameof(TestTitle));
        OnPropertyChanged(nameof(TestMessage));
        OnPropertyChanged(nameof(TestSeverity));
        OnPropertyChanged(nameof(TestAccessibleText));
    }

    private static (string Title, string Message) DescribeFailure(Exception exception)
    {
        var root = exception.GetBaseException();
        var detail = root.Message.ReplaceLineEndings(" ").Trim();
        if (root is UnauthorizedAccessException ||
            detail.Contains("auth", StringComparison.OrdinalIgnoreCase) ||
            detail.Contains("status 407", StringComparison.OrdinalIgnoreCase))
            return (Loc.GetString("ServersVM_AuthFailed"), Loc.GetString("ServersVM_AuthFailedMessage"));
        if (root is InvalidDataException or ArgumentException)
            return (Loc.GetString("ServersVM_CheckSettings"), Loc.GetString("ServersVM_InvalidSettingsMessage"));
        if (root is SocketException socket)
            return socket.SocketErrorCode switch
            {
                SocketError.ConnectionRefused => (Loc.GetString("ServersVM_Unreachable"), Loc.GetString("ServersVM_ConnectionRefused")),
                SocketError.HostUnreachable or SocketError.NetworkUnreachable => (Loc.GetString("ServersVM_Unreachable"), Loc.GetString("ServersVM_CurrentlyUnreachable")),
                SocketError.TimedOut => (Loc.GetString("ServersVM_TestTimeout"), Loc.GetString("ServersVM_TimeoutMessage")),
                _ => (Loc.GetString("ServersVM_TestFailed"), Loc.GetString("ServersVM_GenericFailureMessage"))
            };
        return (Loc.GetString("ServersVM_TestFailed"), Loc.GetString("ServersVM_GenericFailureMessage"));
    }

    private static int RequireInteger(double value)
    {
        if (!double.IsFinite(value) || value != Math.Truncate(value) || value is < 1 or > 65_535)
            throw new InvalidDataException(Loc.GetString("ServersVM_PortValidation"));
        return checked((int)value);
    }

    private void OnSnapshotAvailable(object? sender, NetworkStatusSnapshot snapshot)
    {
        if (_dispatcher.HasThreadAccess) ApplyRuntimeState(snapshot.State);
        else _dispatcher.Enqueue(() => ApplyRuntimeState(snapshot.State));
    }

    private void OnServersChanged(object? sender, EventArgs e)
    {
        if (_dispatcher.HasThreadAccess) _ = RefreshAsync();
        else _dispatcher.Enqueue(() => _ = RefreshAsync());
    }

    private void ApplyRuntimeState(RuntimeState state) =>
        IsEditable = state is RuntimeState.Stopped or RuntimeState.Faulted or RuntimeState.Running;

    private void ShowStatus(string message, InfoBarSeverity severity = InfoBarSeverity.Informational)
    {
        StatusMessage = message;
        StatusSeverity = severity;
        StatusOpen = true;
    }

    private void RaiseCommands()
    {
        _addCommand.RaiseCanExecuteChanged();
        _discardCommand.RaiseCanExecuteChanged();
        _saveCommand.RaiseCanExecuteChanged();
        _deleteCommand.RaiseCanExecuteChanged();
        _testCommand.RaiseCanExecuteChanged();
    }

    public void Dispose()
    {
        Deactivate();
        _testCts?.Cancel();
        _testCts?.Dispose();
        _testCts = null;
    }
}
