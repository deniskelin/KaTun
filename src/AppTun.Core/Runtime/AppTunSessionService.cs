using AppTun.Core.Configuration;
using AppTun.Core.Networking;

namespace AppTun.Core.Runtime;

public interface IAppTunSessionService
{
    RuntimeState State { get; }
    bool CanModifyConfiguration { get; }
    IReadOnlyList<ActiveRuleInfo> ActiveRules { get; }
    TerminalProxySettings ActiveTerminalProxy { get; }
    IReadOnlyList<ServerProfile> ActiveTerminalServers { get; }
    int ActiveTerminalSessionCount { get; }
    bool IsWindowsTerminalAvailable { get; }
    event EventHandler<int>? ActiveTerminalSessionCountChanged;
    bool IsTerminalShellAvailable(TerminalShellKind shell);
    Task StartAsync(CancellationToken cancellationToken = default);
    Task StartAsync(
        IReadOnlyCollection<Guid> ruleIds,
        CancellationToken cancellationToken = default);
    Task StopAsync(CancellationToken cancellationToken = default);
    Task<TerminalOpenMode> LaunchTerminalAsync(
        TerminalShellKind shell,
        Guid serverId,
        CancellationToken cancellationToken = default);
    Task CloseTerminalSessionsAsync(CancellationToken cancellationToken = default);
    Task<ProxyTestResult> TestProxyAsync(
        ProxySettings proxy,
        string password,
        CancellationToken cancellationToken = default);
}

public sealed record ActiveRuleInfo(Guid Id, string Name);
public sealed record ProxyTestResult(string TargetHost, int TargetPort);

public sealed class AppTunSessionService(
    AppTunRuntime runtime,
    ISettingsService settings,
    ITerminalProcessTreeService? terminalProcesses = null) : IAppTunSessionService
{
    private ITerminalProcessTreeService TerminalProcesses =>
        terminalProcesses ?? NullTerminalProcessTreeService.Instance;
    private ActiveRuleInfo[] _activeRules = [];
    private TerminalProxySettings _activeTerminalProxy = new();
    private ServerProfile[] _activeTerminalServers = [];

    public RuntimeState State => runtime.State;
    public bool CanModifyConfiguration => State is RuntimeState.Stopped or RuntimeState.Faulted;
    public IReadOnlyList<ActiveRuleInfo> ActiveRules => Volatile.Read(ref _activeRules);
    public TerminalProxySettings ActiveTerminalProxy => Volatile.Read(ref _activeTerminalProxy).DeepCopy();
    public IReadOnlyList<ServerProfile> ActiveTerminalServers =>
        Volatile.Read(ref _activeTerminalServers).Select(server => server.DeepCopy()).ToArray();
    public int ActiveTerminalSessionCount => TerminalProcesses.ActiveSessionCount;
    public bool IsWindowsTerminalAvailable => TerminalProcesses.IsWindowsTerminalAvailable;
    public event EventHandler<int>? ActiveTerminalSessionCountChanged
    {
        add => TerminalProcesses.ActiveSessionCountChanged += value;
        remove => TerminalProcesses.ActiveSessionCountChanged -= value;
    }

    public bool IsTerminalShellAvailable(TerminalShellKind shell) =>
        TerminalProcesses.IsShellAvailable(shell);

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        var configuration = ConfigMigration.ToCurrent(
            await settings.LoadAsync(cancellationToken).ConfigureAwait(false));
        await StartCoreAsync(configuration, cancellationToken).ConfigureAwait(false);
    }

    public async Task StartAsync(
        IReadOnlyCollection<Guid> ruleIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ruleIds);
        var requested = ruleIds.ToHashSet();
        var configuration = ConfigMigration.ToCurrent(
            await settings.LoadAsync(cancellationToken).ConfigureAwait(false));
        configuration.Rules = configuration.Rules
            .Where(rule => requested.Contains(rule.Id))
            .ToList();
        configuration.TerminalProxy.Enabled &= requested.Contains(TerminalProxySettings.SystemRuleId);
        if (!configuration.Rules.Any(rule => rule.Enabled) && !configuration.TerminalProxy.Enabled)
            throw new InvalidDataException("No enabled startup rules are available.");
        await StartCoreAsync(configuration, cancellationToken).ConfigureAwait(false);
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (TerminalProcesses.ActiveSessionCount > 0)
            throw new InvalidOperationException("Close active proxy terminals before stopping AppTun.");
        await runtime.StopAsync(cancellationToken).ConfigureAwait(false);
        Volatile.Write(ref _activeRules, []);
        Volatile.Write(ref _activeTerminalProxy, new TerminalProxySettings());
        Volatile.Write(ref _activeTerminalServers, []);
    }

    public async Task<TerminalOpenMode> LaunchTerminalAsync(
        TerminalShellKind shell,
        Guid serverId,
        CancellationToken cancellationToken = default)
    {
        if (State != RuntimeState.Running)
            throw new InvalidOperationException("Start filtering before opening a proxy terminal.");
        var terminal = Volatile.Read(ref _activeTerminalProxy);
        if (!terminal.Enabled)
            throw new InvalidOperationException("The terminal system rule is not enabled in the active session.");
        var server = Volatile.Read(ref _activeTerminalServers)
            .SingleOrDefault(candidate => candidate.Id == serverId)
            ?? throw new InvalidOperationException("The selected server is not available in the active session.");
        if (!TerminalProcesses.IsShellAvailable(shell))
            throw new InvalidOperationException("The selected shell is not installed.");
        return await TerminalProcesses.LaunchAsync(
            new TerminalLaunchRequest(shell, terminal.OpenMode, server.Id, server.Name),
            cancellationToken).ConfigureAwait(false);
    }

    public Task CloseTerminalSessionsAsync(CancellationToken cancellationToken = default) =>
        TerminalProcesses.CloseAllAsync(cancellationToken);

    private async Task StartCoreAsync(AppConfig configuration, CancellationToken cancellationToken)
    {
        Volatile.Write(ref _activeRules, []);
        Volatile.Write(ref _activeTerminalProxy, new TerminalProxySettings());
        Volatile.Write(ref _activeTerminalServers, []);
        runtime.ActiveConfigurationChanged -= OnActiveConfigurationChanged;
        runtime.ActiveConfigurationChanged += OnActiveConfigurationChanged;
        await runtime.StartAsync(configuration, cancellationToken).ConfigureAwait(false);
        Volatile.Write(
            ref _activeRules,
            configuration.Rules
                .Where(rule => rule.Enabled)
                .Select(rule => new ActiveRuleInfo(rule.Id, rule.Name))
                .ToArray());
        Volatile.Write(ref _activeTerminalProxy, configuration.TerminalProxy.DeepCopy());
        Volatile.Write(
            ref _activeTerminalServers,
            configuration.TerminalProxy.Enabled
                ? configuration.Servers.Select(server => server.DeepCopy()).ToArray()
                : []);
    }

    private void OnActiveConfigurationChanged(object? sender, EventArgs e)
    {
        var configuration = runtime.GetActiveConfigurationSnapshot();
        if (configuration is null) return;
        Volatile.Write(
            ref _activeRules,
            configuration.Rules
                .Where(rule => rule.Enabled)
                .Select(rule => new ActiveRuleInfo(rule.Id, rule.Name))
                .ToArray());
        Volatile.Write(ref _activeTerminalProxy, configuration.TerminalProxy.DeepCopy());
        Volatile.Write(
            ref _activeTerminalServers,
            configuration.TerminalProxy.Enabled
                ? configuration.Servers.Select(server => server.DeepCopy()).ToArray()
                : []);
    }

    public async Task<ProxyTestResult> TestProxyAsync(
        ProxySettings proxy,
        string password,
        CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(proxy.Protocol))
            throw new InvalidDataException("Choose a supported proxy protocol.");
        ConfigValidator.ValidateProxyHost(proxy.Host);
        if (proxy.Port is < 1 or > 65_535)
            throw new InvalidDataException("Proxy port must be between 1 and 65535.");
        var configuration = ConfigMigration.ToCurrent(
            await settings.LoadAsync(cancellationToken).ConfigureAwait(false));
        ConfigValidator.Validate(configuration);

        var snapshot = new ProxySettings
        {
            Protocol = proxy.Protocol,
            Host = proxy.Host.Trim(),
            Port = proxy.Port,
            Username = proxy.Username
        };
        var connector = new ProxyConnector(
            snapshot,
            password,
            TimeSpan.FromSeconds(configuration.ConnectTimeoutSeconds));
        using var client = await connector.ConnectAsync(
            configuration.ServerTest.Host,
            configuration.ServerTest.Port,
            cancellationToken).ConfigureAwait(false);
        return new(configuration.ServerTest.Host, configuration.ServerTest.Port);
    }
}
