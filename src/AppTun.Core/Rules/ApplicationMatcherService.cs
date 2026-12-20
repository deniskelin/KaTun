using System.Diagnostics;
using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using AppTun.Core.Configuration;

namespace AppTun.Core.Rules;

public sealed record RuleMatch(
    Guid RuleId,
    string RuleName,
    Guid ServerId,
    IReadOnlyList<Guid> MatcherIds,
    IReadOnlyList<ApplicationMatcherType> MatcherTypes,
    bool ProxyChildProcesses,
    bool AllowDirectFallback = false);

public sealed record RunningApplication(string Name, string Path);
public sealed record RunningApplicationSnapshot(
    IReadOnlyList<RunningApplication> Applications,
    int SkippedProcesses);

/// <summary>
/// Immutable, ordered application matcher snapshot shared by runtime routing and UI
/// previews. The first enabled matching rule wins.
/// </summary>
public sealed class ApplicationMatcherService
{
    private const int MaximumCachedPaths = 4_096;
    private readonly CompiledRule[] _rules;
    private readonly ConcurrentDictionary<string, CachedMatch> _firstMatchCache =
        new(StringComparer.OrdinalIgnoreCase);

    public ApplicationMatcherService(IEnumerable<RuleDefinition> rules)
    {
        _rules = rules.Where(rule => rule.Enabled)
            .Select(CompileRule)
            .Where(rule => rule.Matchers.Length > 0)
            .ToArray();
    }

    public int Count => _rules.Length;

    public bool TryMatch(string processPath, out RuleMatch match)
    {
        match = default!;
        if (!TryNormalize(processPath, out var candidate)) return false;
        if (_firstMatchCache.TryGetValue(candidate, out var cached))
        {
            match = cached.Match!;
            return cached.Match is not null;
        }
        var evaluated = EvaluateFirst(candidate);
        if (_firstMatchCache.Count >= MaximumCachedPaths)
            _firstMatchCache.Clear();
        _firstMatchCache.TryAdd(candidate, new(evaluated));
        match = evaluated!;
        return evaluated is not null;
    }

    private RuleMatch? EvaluateFirst(string candidate)
    {
        foreach (var rule in _rules)
        {
            foreach (var matcher in rule.Matchers)
            {
                if (!matcher.IsMatch(candidate)) continue;
                return new RuleMatch(
                    rule.Id,
                    rule.Name,
                    rule.ServerId,
                    [matcher.Id],
                    [matcher.Type],
                    rule.ProxyChildProcesses,
                    rule.AllowDirectFallback);
            }
        }
        return null;
    }

    public IReadOnlyList<RuleMatch> MatchAll(string processPath)
    {
        if (!TryNormalize(processPath, out var candidate)) return [];
        var results = new List<RuleMatch>();
        foreach (var rule in _rules)
        {
            var hits = rule.Matchers.Where(matcher => matcher.IsMatch(candidate)).ToArray();
            if (hits.Length == 0) continue;
            results.Add(new(
                rule.Id,
                rule.Name,
                rule.ServerId,
                hits.Select(hit => hit.Id).ToArray(),
                hits.Select(hit => hit.Type).Distinct().ToArray(),
                rule.ProxyChildProcesses,
                rule.AllowDirectFallback));
        }
        return results;
    }

    public static IReadOnlyList<ApplicationMatcher> EffectiveMatchers(RuleDefinition rule)
    {
        if (rule.Matchers is { Count: > 0 }) return rule.Matchers;
        var value = rule.Kind == RuleKind.Regex ? rule.Pattern : rule.Path;
        if (string.IsNullOrWhiteSpace(value)) return [];
        return
        [
            new ApplicationMatcher
            {
                Id = Guid.NewGuid(),
                Type = (ApplicationMatcherType)rule.Kind,
                Value = value,
                Recursive = rule.Kind == RuleKind.Directory && rule.Recursive
            }
        ];
    }

    public static Task<RunningApplicationSnapshot> InspectRunningApplicationsAsync(
        CancellationToken cancellationToken = default) =>
        Task.Run(() => InspectRunningApplications(cancellationToken), cancellationToken);

    private static RunningApplicationSnapshot InspectRunningApplications(CancellationToken cancellationToken)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var skipped = 0;
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var path = process.MainModule?.FileName;
                    if (string.IsNullOrWhiteSpace(path)) { skipped++; continue; }
                    paths.Add(RuleMatcher.Normalize(path));
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception)
                {
                    // A process may exit, become protected, or lose its readable image
                    // path at any point. One inaccessible process must not abort a UI
                    // preview of all other processes.
                    skipped++;
                }
            }
        }
        return new(
            paths.Order(StringComparer.OrdinalIgnoreCase)
                .Select(path => new RunningApplication(SafeFileName(path), path))
                .ToArray(),
            skipped);
    }

    private static string SafeFileName(string path)
    {
        try
        {
            var name = Path.GetFileName(path);
            return string.IsNullOrWhiteSpace(name) ? path : name;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
        }
    }

    private static CompiledRule CompileRule(RuleDefinition rule)
    {
        var matchers = new List<CompiledMatcher>();
        foreach (var matcher in EffectiveMatchers(rule))
        {
            if (!matcher.Enabled) continue;
            try
            {
                matchers.Add(matcher.Type switch
                {
                    ApplicationMatcherType.Executable => new(
                        matcher.Id, matcher.Type, RuleMatcher.Normalize(matcher.Value), false, null),
                    ApplicationMatcherType.Directory => new(
                        matcher.Id, matcher.Type, NormalizeDirectory(matcher.Value), matcher.Recursive, null),
                    ApplicationMatcherType.Regex => new(
                        matcher.Id, matcher.Type, matcher.Value, false, RegexRuleScanner.CreateRegex(matcher.Value)),
                    _ => throw new InvalidDataException("Unknown matcher type.")
                });
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                throw new InvalidDataException($"Rule '{rule.Name}' contains an invalid {matcher.Type} matcher.", ex);
            }
        }
        return new(rule.Id, rule.Name, rule.ServerId, rule.ProxyChildProcesses, rule.AllowDirectFallback, matchers.ToArray());
    }

    private static bool TryNormalize(string path, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(path)) return false;
        try { normalized = RuleMatcher.Normalize(path); return true; }
        catch { return false; }
    }

    private static string NormalizeDirectory(string path) =>
        RuleMatcher.Normalize(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
        Path.DirectorySeparatorChar;

    private sealed record CompiledRule(
        Guid Id,
        string Name,
        Guid ServerId,
        bool ProxyChildProcesses,
        bool AllowDirectFallback,
        CompiledMatcher[] Matchers);

    private sealed record CompiledMatcher(
        Guid Id,
        ApplicationMatcherType Type,
        string Value,
        bool Recursive,
        Regex? Regex)
    {
        public bool IsMatch(string candidate)
        {
            if (Type == ApplicationMatcherType.Executable)
                return candidate.Equals(Value, StringComparison.OrdinalIgnoreCase);
            if (Type == ApplicationMatcherType.Directory)
            {
                if (!candidate.StartsWith(Value, StringComparison.OrdinalIgnoreCase)) return false;
                var relative = candidate[Value.Length..];
                return Recursive || !relative.Contains(Path.DirectorySeparatorChar);
            }
            return Regex!.IsMatch(candidate);
        }
    }

    private sealed record CachedMatch(RuleMatch? Match);
}
