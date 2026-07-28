namespace AppTun.Core.Configuration;

public static class RuleNameGenerator
{
    public const int MaximumLength = 64;

    public static void AssignMissingNames(IList<RuleDefinition> rules)
    {
        var used = new HashSet<string>(
            rules.Where(rule => !string.IsNullOrWhiteSpace(rule.Name)).Select(rule => rule.Name.Trim()),
            StringComparer.OrdinalIgnoreCase);
        var regexIndex = 1;
        foreach (var rule in rules)
        {
            if (!string.IsNullOrWhiteSpace(rule.Name))
            {
                rule.Name = rule.Name.Trim();
                continue;
            }

            var first = rule.Matchers.FirstOrDefault();
            var kind = first is null ? rule.Kind : (RuleKind)first.Type;
            var value = first?.Value ?? (kind == RuleKind.Regex ? rule.Pattern : rule.Path);
            var suggested = kind switch
            {
                RuleKind.Executable => FileNameWithoutExtension(value),
                RuleKind.Directory => DirectoryName(value),
                RuleKind.Regex => $"Regex rule {regexIndex++}",
                _ => "Rule"
            };
            rule.Name = MakeUnique(suggested, used);
        }
    }

    public static string Suggest(RuleKind kind, string value, IEnumerable<string> existingNames)
    {
        var used = new HashSet<string>(existingNames.Where(name => !string.IsNullOrWhiteSpace(name)), StringComparer.OrdinalIgnoreCase);
        var basis = kind switch
        {
            RuleKind.Executable => FileNameWithoutExtension(value),
            RuleKind.Directory => DirectoryName(value),
            RuleKind.Regex => "Regex rule",
            _ => "Rule"
        };
        return MakeUnique(basis, used);
    }

    private static string FileNameWithoutExtension(string path)
    {
        try { return NonEmpty(Path.GetFileNameWithoutExtension(path), "Executable rule"); }
        catch (ArgumentException) { return "Executable rule"; }
    }

    private static string DirectoryName(string path)
    {
        try
        {
            var root = Path.GetPathRoot(path);
            var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!string.IsNullOrEmpty(root) && trimmed.Equals(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            {
                var drive = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).TrimEnd(':');
                return NonEmpty(drive, "Root") + " drive";
            }
            return NonEmpty(Path.GetFileName(trimmed), "Directory rule");
        }
        catch (ArgumentException) { return "Directory rule"; }
    }

    private static string NonEmpty(string? value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

    private static string MakeUnique(string basis, ISet<string> used)
    {
        basis = NonEmpty(basis, "Rule");
        if (basis.Length > MaximumLength) basis = basis[..MaximumLength];
        if (used.Add(basis)) return basis;
        for (var index = 2; ; index++)
        {
            var suffix = $" ({index})";
            var prefix = basis[..Math.Min(basis.Length, MaximumLength - suffix.Length)];
            var candidate = prefix + suffix;
            if (used.Add(candidate)) return candidate;
        }
    }
}
