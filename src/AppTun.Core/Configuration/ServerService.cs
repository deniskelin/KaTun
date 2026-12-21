using AppTun.Core.Runtime;

namespace AppTun.Core.Configuration;

public sealed record ServerReferenceSummary(
    Guid ServerId,
    IReadOnlyList<string> RuleNames)
{
    public int Count => RuleNames.Count;
}

public interface IServerService
{
    bool CanEdit { get; }
    event EventHandler? ServersChanged;
    Task<IReadOnlyList<ServerProfile>> GetServersAsync(CancellationToken cancellationToken = default);
    Task AddAsync(ServerProfile server, CancellationToken cancellationToken = default);
    Task UpdateAsync(ServerProfile server, CancellationToken cancellationToken = default);
    Task<ServerReferenceSummary> GetReferencesAsync(Guid serverId, CancellationToken cancellationToken = default);
    Task DeleteAsync(Guid serverId, CancellationToken cancellationToken = default);
}

public sealed class ServerService(
    ISettingsService settings,
    AppTunRuntime runtime) : IServerService
{
    public bool CanEdit => runtime.State is RuntimeState.Stopped or RuntimeState.Faulted or RuntimeState.Running;
    public event EventHandler? ServersChanged;

    public async Task<IReadOnlyList<ServerProfile>> GetServersAsync(
        CancellationToken cancellationToken = default)
    {
        var configuration = ConfigMigration.ToCurrent(
            await settings.LoadAsync(cancellationToken).ConfigureAwait(false));
        return configuration.Servers.Select(server => server.DeepCopy()).ToArray();
    }

    public async Task AddAsync(ServerProfile server, CancellationToken cancellationToken = default)
    {
        EnsureEditable();
        var normalized = Normalize(server);
        await PersistAndReloadAsync(configuration =>
        {
            if (configuration.Servers.Any(candidate => candidate.Id == normalized.Id))
                throw new InvalidDataException("A server with the same ID already exists.");
            configuration.Servers.Add(normalized);
            ConfigValidator.Validate(configuration);
        }, cancellationToken).ConfigureAwait(false);
        ServersChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task UpdateAsync(ServerProfile server, CancellationToken cancellationToken = default)
    {
        EnsureEditable();
        var normalized = Normalize(server);
        await PersistAndReloadAsync(configuration =>
        {
            var index = configuration.Servers.FindIndex(candidate => candidate.Id == server.Id);
            if (index < 0) throw new InvalidDataException("The selected server no longer exists.");
            configuration.Servers[index] = normalized;
            ConfigValidator.Validate(configuration);
        }, cancellationToken).ConfigureAwait(false);
        ServersChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task<ServerReferenceSummary> GetReferencesAsync(
        Guid serverId,
        CancellationToken cancellationToken = default)
    {
        var configuration = ConfigMigration.ToCurrent(
            await settings.LoadAsync(cancellationToken).ConfigureAwait(false));
        return new(
            serverId,
            configuration.Rules
                .Where(rule => rule.ServerId == serverId)
                .Select(rule => rule.Name)
                .ToArray());
    }

    public async Task DeleteAsync(Guid serverId, CancellationToken cancellationToken = default)
    {
        EnsureEditable();
        await PersistAndReloadAsync(configuration =>
        {
            var server = configuration.Servers.SingleOrDefault(candidate => candidate.Id == serverId)
                ?? throw new InvalidDataException("The selected server no longer exists.");
            var references = configuration.Rules.Where(rule => rule.ServerId == serverId).ToArray();
            if (references.Length > 0)
                throw new InvalidOperationException(
                    $"This server is used by {references.Length} rule{(references.Length == 1 ? "" : "s")}: " +
                    string.Join(", ", references.Select(rule => rule.Name)) +
                    ". Assign those rules to another server before deleting it.");
            if (configuration.Servers.Count == 1)
                throw new InvalidOperationException("At least one server must remain.");
            configuration.Servers.Remove(server);
            ConfigValidator.Validate(configuration);
        }, cancellationToken).ConfigureAwait(false);
        ServersChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task PersistAndReloadAsync(Action<AppConfig> update, CancellationToken cancellationToken)
    {
        var previous = await settings.LoadAsync(cancellationToken).ConfigureAwait(false);
        var updated = await settings.UpdateAsync(update, cancellationToken).ConfigureAwait(false);
        try
        {
            await runtime.ReloadAsync(updated, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            try
            {
                await settings.SaveAsync(previous, CancellationToken.None).ConfigureAwait(false);
                await runtime.ReloadAsync(previous, CancellationToken.None).ConfigureAwait(false);
            }
            catch { /* Preserve the original reload failure. */ }
            throw;
        }
    }

    private static ServerProfile Normalize(ServerProfile source)
    {
        var server = source.DeepCopy();
        if (server.Id == Guid.Empty) server.Id = Guid.NewGuid();
        server.Name = server.Name.Trim();
        server.Host = server.Host.Trim();
        server.Username = server.AuthenticationEnabled ? server.Username : "";
        server.ProtectedPassword = server.AuthenticationEnabled ? server.ProtectedPassword : "";
        server.Notes = server.Notes.Trim();
        ConfigValidator.ValidateServer(server);
        return server;
    }

    private void EnsureEditable()
    {
        if (!CanEdit) throw new InvalidOperationException("Wait for the current runtime transition to finish before changing servers.");
    }
}
