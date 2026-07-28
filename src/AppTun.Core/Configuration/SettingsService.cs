namespace AppTun.Core.Configuration;

public interface ISettingsService
{
    string Path { get; }
    Task<AppConfig> LoadAsync(CancellationToken cancellationToken = default);
    Task SaveAsync(AppConfig config, CancellationToken cancellationToken = default);
    Task<AppConfig> UpdateAsync(Action<AppConfig> update, CancellationToken cancellationToken = default);
}

public sealed class SettingsService(ConfigStore store) : ISettingsService
{
    public string Path => store.Path;

    public Task<AppConfig> LoadAsync(CancellationToken cancellationToken = default) =>
        store.LoadAsync(cancellationToken);

    public Task SaveAsync(AppConfig config, CancellationToken cancellationToken = default) =>
        store.SaveAsync(config, cancellationToken);

    public Task<AppConfig> UpdateAsync(Action<AppConfig> update, CancellationToken cancellationToken = default) =>
        store.UpdateAsync(update, cancellationToken);
}
