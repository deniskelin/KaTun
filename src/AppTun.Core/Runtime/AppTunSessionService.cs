using AppTun.Core.Configuration;
using AppTun.Core.Networking;

namespace AppTun.Core.Runtime;

public interface IAppTunSessionService
{
    RuntimeState State { get; }
    bool CanModifyConfiguration { get; }
    IReadOnlyList<ActiveRuleInfo> ActiveRules { get; }
    Task StartAsync(CancellationToken cancellationToken = default);
    Task StartAsync(
        IReadOnlyCollection<Guid> ruleIds,
        CancellationToken cancellationToken = default);
    Task StopAsync(CancellationToken cancellationToken = default);
    Task<ProxyTestResult> TestProxyAsync(
        ProxySettings proxy,
        string password,
        CancellationToken cancellationToken = default);
}

public sealed record ActiveRuleInfo(Guid Id, string Name);
public sealed record ProxyTestResult(string TargetHost, int TargetPort);

public sealed class AppTunSessionService(
    AppTunRuntime runtime,
    ISettingsService settings) : IAppTunSessionService
{
    private ActiveRuleInfo[] _activeRules = [];

    public RuntimeState State => runtime.State;
    public bool CanModifyConfiguration => State is RuntimeState.Stopped or RuntimeState.Faulted;
    public IReadOnlyList<ActiveRuleInfo> ActiveRules => Volatile.Read(ref _activeRules);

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
        if (!configuration.Rules.Any(rule => rule.Enabled))
            throw new InvalidDataException("No enabled startup rules are available.");
        await StartCoreAsync(configuration, cancellationToken).ConfigureAwait(false);
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await runtime.StopAsync(cancellationToken).ConfigureAwait(false);
        Volatile.Write(ref _activeRules, []);
    }

    private async Task StartCoreAsync(AppConfig configuration, CancellationToken cancellationToken)
    {
        Volatile.Write(ref _activeRules, []);
        await runtime.StartAsync(configuration, cancellationToken).ConfigureAwait(false);
        Volatile.Write(
            ref _activeRules,
            configuration.Rules
                .Where(rule => rule.Enabled)
                .Select(rule => new ActiveRuleInfo(rule.Id, rule.Name))
                .ToArray());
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
