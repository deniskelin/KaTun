using System.Text.Json;
using AppTun.Core.Runtime;

namespace AppTun.WinUI.Services;

internal enum StartupRuleMode
{
    AllEnabled,
    Selected
}

internal sealed class StartupPreferences
{
    public StartupRuleMode RuleMode { get; set; } = StartupRuleMode.AllEnabled;
    public List<Guid> SelectedRuleIds { get; set; } = [];
    public int RetryCount { get; set; } = StartupRetryPolicy.DefaultRetryCount;

    public StartupPreferences DeepCopy() => new()
    {
        RuleMode = RuleMode,
        SelectedRuleIds = [.. SelectedRuleIds],
        RetryCount = RetryCount
    };

    public int RetainSelectedRuleIds(IEnumerable<Guid> validRuleIds)
    {
        ArgumentNullException.ThrowIfNull(validRuleIds);
        var valid = validRuleIds.ToHashSet();
        var previousCount = SelectedRuleIds.Count;
        SelectedRuleIds = SelectedRuleIds.Where(valid.Contains).Distinct().ToList();
        return previousCount - SelectedRuleIds.Count;
    }
}

internal sealed class StartupPreferencesStore(string path)
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<StartupPreferences> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (!File.Exists(path)) return new StartupPreferences();
            await using var stream = File.OpenRead(path);
            var preferences = await JsonSerializer.DeserializeAsync<StartupPreferences>(
                stream,
                Options,
                cancellationToken);
            preferences ??= new StartupPreferences();
            Normalize(preferences);
            return preferences;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(
        StartupPreferences preferences,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        var snapshot = preferences.DeepCopy();
        Normalize(snapshot);
        await _gate.WaitAsync(cancellationToken);
        var temp = path + ".tmp";
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            await using (var stream = File.Create(temp))
            {
                await JsonSerializer.SerializeAsync(stream, snapshot, Options, cancellationToken);
            }
            File.Move(temp, path, true);
        }
        finally
        {
            try
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
            finally
            {
                _gate.Release();
            }
        }
    }

    private static void Normalize(StartupPreferences preferences)
    {
        if (!Enum.IsDefined(preferences.RuleMode))
            preferences.RuleMode = StartupRuleMode.AllEnabled;
        preferences.SelectedRuleIds = (preferences.SelectedRuleIds ?? [])
            .Where(id => id != Guid.Empty)
            .Distinct()
            .ToList();
        preferences.RetryCount = Math.Clamp(
            preferences.RetryCount,
            0,
            StartupRetryPolicy.MaximumRetryCount);
    }
}
