using AppTun.Core.Configuration;

namespace AppTun.Core.Rules;

/// <summary>Compatibility facade for callers that only need a yes/no match.</summary>
public sealed class RuleMatcher
{
    private ApplicationMatcherService _matcher;
    private RuleDefinition[] _rules;

    public RuleMatcher(IEnumerable<RuleDefinition> rules)
    {
        _rules = rules.ToArray();
        _matcher = new ApplicationMatcherService(_rules);
    }

    public void Update(IEnumerable<RuleDefinition> rules)
    {
        _rules = rules.ToArray();
        Volatile.Write(ref _matcher, new ApplicationMatcherService(_rules));
    }

    public bool IsMatch(string processPath) =>
        Volatile.Read(ref _matcher).TryMatch(processPath, out _);

    public IReadOnlyList<string> EnumerateExecutables()
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var matcher in _rules.SelectMany(ApplicationMatcherService.EffectiveMatchers))
        {
            if (matcher.Type == ApplicationMatcherType.Executable)
            {
                result.Add(Normalize(matcher.Value));
                continue;
            }
            if (matcher.Type != ApplicationMatcherType.Directory || !Directory.Exists(matcher.Value)) continue;
            try
            {
                foreach (var file in Directory.EnumerateFiles(
                             matcher.Value,
                             "*.exe",
                             matcher.Recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly))
                    result.Add(Normalize(file));
            }
            catch (UnauthorizedAccessException) { }
            catch (IOException) { }
        }
        return result.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static string Normalize(string path) =>
        Path.GetFullPath(path.Trim().Trim('"'))
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
}
