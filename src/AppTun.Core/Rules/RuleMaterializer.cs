using AppTun.Core.Configuration;

namespace AppTun.Core.Rules;

/// <summary>
/// Produces the coarse process filters understood by the driver. Runtime routing
/// still applies the ordered matcher snapshot and chooses the rule's ServerId.
/// </summary>
public static class RuleMaterializer
{
    public const string AllProcessesWildcard = "*";

    public static IReadOnlyList<RuleDefinition> Materialize(IEnumerable<RuleDefinition> rules)
    {
        var candidates = new List<RuleDefinition>();
        var requiresDynamicFilter = false;
        foreach (var rule in rules.Where(rule => rule.Enabled))
        {
            foreach (var matcher in ApplicationMatcherService.EffectiveMatchers(rule).Where(matcher => matcher.Enabled))
            {
                // Descendants can run outside the matched executable's directory,
                // so their connections must reach the runtime ancestry matcher.
                if (rule.ProxyChildProcesses || matcher.Type == ApplicationMatcherType.Regex)
                {
                    requiresDynamicFilter = true;
                    continue;
                }
                candidates.Add(CopyConcrete(
                    (RuleKind)matcher.Type,
                    matcher.Value,
                    matcher.Type == ApplicationMatcherType.Directory && matcher.Recursive));
            }
        }

        if (requiresDynamicFilter)
            return [new RuleDefinition { Kind = RuleKind.Executable, Path = AllProcessesWildcard, Enabled = true }];

        var directories = candidates
            .Where(rule => rule.Kind == RuleKind.Directory)
            .GroupBy(rule => RuleMatcher.Normalize(rule.Path), StringComparer.OrdinalIgnoreCase)
            .Select(group => CopyConcrete(RuleKind.Directory, group.Key, group.Any(rule => rule.Recursive)))
            .OrderBy(rule => rule.Path.Length)
            .ToList();

        directories.RemoveAll(candidate => directories.Any(parent =>
            !ReferenceEquals(parent, candidate) && parent.Recursive && IsBelow(candidate.Path, parent.Path)));

        var files = candidates
            .Where(rule => rule.Kind == RuleKind.Executable)
            .GroupBy(rule => RuleMatcher.Normalize(rule.Path), StringComparer.OrdinalIgnoreCase)
            .Select(group => CopyConcrete(RuleKind.Executable, group.Key, false))
            .Where(file => !directories.Any(directory => Covers(directory, file.Path)))
            .ToList();

        return directories.Concat(files)
            .OrderBy(rule => rule.Kind)
            .ThenBy(rule => rule.Path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static RuleDefinition CopyConcrete(RuleKind kind, string path, bool recursive) => new()
    {
        Kind = kind,
        Path = RuleMatcher.Normalize(path),
        Recursive = kind == RuleKind.Directory && recursive,
        Enabled = true
    };

    private static bool Covers(RuleDefinition directory, string file)
    {
        var root = directory.Path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var parent = Path.GetDirectoryName(file);
        if (parent is null) return false;
        return directory.Recursive ? IsBelow(file, root) : parent.Equals(root, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsBelow(string candidate, string directory)
    {
        var root = directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
                   Path.DirectorySeparatorChar;
        return candidate.StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }
}
