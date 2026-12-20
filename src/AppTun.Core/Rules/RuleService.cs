using AppTun.Core.Configuration;
using AppTun.Core.Runtime;

namespace AppTun.Core.Rules;

public interface IRuleService
{
    bool CanEdit { get; }
    Task<IReadOnlyList<RuleDefinition>> GetRulesAsync(CancellationToken cancellationToken = default);
    Task AddAsync(RuleDefinition rule, CancellationToken cancellationToken = default);
    Task UpdateAsync(RuleDefinition rule, CancellationToken cancellationToken = default);
    Task SetEnabledAsync(Guid id, bool enabled, CancellationToken cancellationToken = default);
    Task SetEnabledAsync(IReadOnlyCollection<Guid> ids, bool enabled, CancellationToken cancellationToken = default);
    Task SetTerminalProxyEnabledAsync(bool enabled, CancellationToken cancellationToken = default);
    Task DeleteAsync(Guid id, CancellationToken cancellationToken = default);
    Task DeleteAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default);
    Task<RegexScanResult> ScanRegexAsync(
        Guid id,
        IProgress<RegexScanProgress>? progress = null,
        CancellationToken cancellationToken = default);
}

public sealed class RuleService(
    ISettingsService settings,
    AppTunRuntime runtime,
    RegexRuleScanner? scanner = null) : IRuleService
{
    private readonly RegexRuleScanner _scanner = scanner ?? new RegexRuleScanner();
    public bool CanEdit => RuleEditingPolicy.CanModify(runtime.State);

    public async Task<IReadOnlyList<RuleDefinition>> GetRulesAsync(CancellationToken cancellationToken = default)
    {
        var configuration = ConfigMigration.ToCurrent(
            await settings.LoadAsync(cancellationToken).ConfigureAwait(false));
        return configuration.Rules.Select(rule => rule.DeepCopy()).ToArray();
    }

    public async Task AddAsync(RuleDefinition rule, CancellationToken cancellationToken = default)
    {
        EnsureEditable();
        var normalized = Normalize(rule);
        await PersistAndReloadAsync(configuration =>
        {
            if (configuration.Rules.Any(candidate => candidate.Id == normalized.Id))
                throw new InvalidDataException("A rule with the same ID already exists.");
            configuration.Rules.Add(normalized);
            ConfigValidator.Validate(configuration);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateAsync(RuleDefinition rule, CancellationToken cancellationToken = default)
    {
        EnsureEditable();
        var normalized = Normalize(rule);
        await PersistAndReloadAsync(configuration =>
        {
            var index = configuration.Rules.FindIndex(candidate => candidate.Id == rule.Id);
            if (index < 0) throw new InvalidDataException("The selected rule no longer exists.");
            configuration.Rules[index] = normalized;
            ConfigValidator.Validate(configuration);
        }, cancellationToken).ConfigureAwait(false);
    }

    public Task SetEnabledAsync(Guid id, bool enabled, CancellationToken cancellationToken = default) =>
        SetEnabledAsync([id], enabled, cancellationToken);

    public async Task SetEnabledAsync(
        IReadOnlyCollection<Guid> ids,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        EnsureEditable();
        if (ids.Count == 0) return;
        var requested = ids.ToHashSet();
        await PersistAndReloadAsync(configuration =>
        {
            var matches = configuration.Rules.Where(candidate => requested.Contains(candidate.Id)).ToArray();
            if (matches.Length != requested.Count)
                throw new InvalidDataException("One or more selected rules no longer exist.");
            foreach (var rule in matches) rule.Enabled = enabled;
            ConfigValidator.Validate(configuration);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task SetTerminalProxyEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        EnsureEditable();
        await PersistAndReloadAsync(configuration =>
        {
            configuration.TerminalProxy.Enabled = enabled;
            if (enabled)
            {
                configuration.TerminalProxy.Shells =
                    TerminalShellKind.Cmd |
                    TerminalShellKind.WindowsPowerShell |
                    TerminalShellKind.PowerShell7;
            }
            ConfigValidator.ValidateForEditing(configuration);
        }, cancellationToken).ConfigureAwait(false);
    }

    public Task DeleteAsync(Guid id, CancellationToken cancellationToken = default) =>
        DeleteAsync([id], cancellationToken);

    public async Task DeleteAsync(
        IReadOnlyCollection<Guid> ids,
        CancellationToken cancellationToken = default)
    {
        EnsureEditable();
        if (ids.Count == 0) return;
        var requested = ids.ToHashSet();
        await PersistAndReloadAsync(configuration =>
        {
            if (configuration.Rules.Count(candidate => requested.Contains(candidate.Id)) != requested.Count)
                throw new InvalidDataException("One or more selected rules no longer exist.");
            configuration.Rules.RemoveAll(candidate => requested.Contains(candidate.Id));
            ConfigValidator.Validate(configuration);
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task PersistAndReloadAsync(
        Action<AppConfig> update,
        CancellationToken cancellationToken)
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

    // Compatibility API for the former whole-disk regex command. Derived results are
    // returned but never written into v5 configuration.
    public async Task<RegexScanResult> ScanRegexAsync(
        Guid id,
        IProgress<RegexScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var rule = (await GetRulesAsync(cancellationToken).ConfigureAwait(false))
            .SingleOrDefault(candidate => candidate.Id == id)
            ?? throw new InvalidDataException("The selected rule no longer exists.");
        var regex = rule.Matchers.FirstOrDefault(matcher => matcher.Type == ApplicationMatcherType.Regex)
            ?? throw new InvalidOperationException("The selected rule has no regular expression matcher.");
        return await _scanner.SearchAsync(regex.Value, true, progress, cancellationToken).ConfigureAwait(false);
    }

    private void EnsureEditable()
    {
        if (!CanEdit) throw new InvalidOperationException("Wait for the current runtime transition to finish before changing rules.");
    }

    private static RuleDefinition Normalize(RuleDefinition source)
    {
        var result = source.DeepCopy();
        if (result.Id == Guid.Empty) result.Id = Guid.NewGuid();
        result.Name = result.Name.Trim();
        result.Matchers = ApplicationMatcherService.EffectiveMatchers(result)
            .Select(matcher =>
            {
                var copy = matcher.DeepCopy();
                if (copy.Id == Guid.Empty) copy.Id = Guid.NewGuid();
                copy.Value = copy.Type == ApplicationMatcherType.Regex
                    ? copy.Value
                    : RuleMatcher.Normalize(copy.Value);
                if (copy.Type != ApplicationMatcherType.Directory) copy.Recursive = false;
                ConfigValidator.ValidateMatcher(copy);
                return copy;
            })
            .GroupBy(
                matcher => $"{matcher.Type}|{matcher.Value}|{matcher.Recursive}",
                StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();
        result.Kind = default;
        result.Path = "";
        result.Pattern = "";
        result.ResolvedTargets = [];
        result.LastScannedUtc = null;
        result.ScanStatus = RegexScanStatus.NeverScanned;
        result.SkippedCount = 0;
        result.ResultsOutdated = false;
        return result;
    }
}
