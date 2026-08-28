using System.Security.Cryptography;
using System.Text;
using AppTun.Core.Configuration;

namespace AppTun.Core.Rules;

public sealed record RuleEditPreparation(
    RuleDefinition Draft,
    IReadOnlyList<string> Warnings)
{
    public bool RequiresServerSelection(IEnumerable<Guid> availableServerIds) =>
        Draft.ServerId == Guid.Empty || !availableServerIds.Contains(Draft.ServerId);
}

public static class RuleEditDraftFactory
{
    public static RuleEditPreparation Create(RuleDefinition source)
    {
        ArgumentNullException.ThrowIfNull(source);

        var warnings = new List<string>();
        var ruleId = source.Id == Guid.Empty
            ? StableId(Guid.Empty, "rule", source.Name ?? "")
            : source.Id;
        if (source.Id == Guid.Empty)
            warnings.Add("The legacy rule had no ID. A replacement ID was created for this edit.");

        var name = source.Name?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(name))
            warnings.Add("The rule name is missing. Enter a name before saving.");

        var matchers = SourceMatchers(source);
        var normalized = new List<ApplicationMatcher>(matchers.Count);
        var usedIds = new HashSet<Guid>();
        for (var index = 0; index < matchers.Count; index++)
        {
            var matcher = matchers[index];
            if (matcher is null)
            {
                warnings.Add($"Matcher {index + 1} was empty and was omitted from the edit draft.");
                continue;
            }
            if (!Enum.IsDefined(matcher.Type))
            {
                warnings.Add($"Matcher {index + 1} has an unsupported type and was omitted. Add a replacement before saving.");
                continue;
            }

            var value = matcher.Value ?? "";
            if (matcher.Value is null)
                warnings.Add($"Matcher {index + 1} had no value. Enter one before saving.");
            if (matcher.Type is ApplicationMatcherType.Executable or ApplicationMatcherType.Directory &&
                !string.IsNullOrWhiteSpace(value))
            {
                try { value = RuleMatcher.Normalize(value); }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    value = value.Trim();
                    warnings.Add($"Matcher {index + 1} contains a path that must be corrected before saving.");
                }
            }

            var id = matcher.Id;
            if (id == Guid.Empty || !usedIds.Add(id))
            {
                var reason = id == Guid.Empty ? "empty" : "duplicated";
                id = UniqueStableMatcherId(ruleId, index, matcher.Type, value, usedIds);
                warnings.Add($"Matcher {index + 1} had an {reason} ID. A replacement ID was created in the edit draft.");
            }

            usedIds.Add(id);
            normalized.Add(new()
            {
                Id = id,
                Type = matcher.Type,
                Value = value,
                Recursive = matcher.Type == ApplicationMatcherType.Directory && matcher.Recursive
            });
        }

        return new(new RuleDefinition
        {
            Id = ruleId,
            Name = name,
            ServerId = source.ServerId,
            Enabled = source.Enabled,
            ProxyChildProcesses = source.ProxyChildProcesses,
            Matchers = normalized
        }, warnings);
    }

    private static IReadOnlyList<ApplicationMatcher?> SourceMatchers(RuleDefinition source)
    {
        if (source.Matchers is { Count: > 0 })
            return source.Matchers;

        var value = source.Kind == RuleKind.Regex ? source.Pattern : source.Path;
        if (string.IsNullOrWhiteSpace(value)) return [];
        return
        [
            new ApplicationMatcher
            {
                Id = Guid.Empty,
                Type = (ApplicationMatcherType)source.Kind,
                Value = value,
                Recursive = source.Kind == RuleKind.Directory && source.Recursive
            }
        ];
    }

    private static Guid UniqueStableMatcherId(
        Guid ruleId,
        int index,
        ApplicationMatcherType type,
        string value,
        ISet<Guid> used)
    {
        for (var salt = 0; ; salt++)
        {
            var id = StableId(ruleId, $"{index}|{salt}|{type}", value);
            if (id != Guid.Empty && !used.Contains(id)) return id;
        }
    }

    private static Guid StableId(Guid ruleId, string discriminator, string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{ruleId:N}|{discriminator}|{value}".ToUpperInvariant()));
        return new Guid(bytes.AsSpan(0, 16));
    }
}
