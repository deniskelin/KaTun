using System.Security.Cryptography;
using System.Text;
using AppTun.Core.Rules;

namespace AppTun.Core.Configuration;

public static class ConfigMigration
{
    private static readonly Guid DefaultServerId = new("7d9eac5f-8660-4f6f-b671-2266d327bac4");

    public static AppConfig ToCurrent(AppConfig source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var config = source.DeepCopy();
        config.Version = AppConfig.CurrentVersion;
        config.Servers ??= [];
        config.Rules ??= [];
        config.ServerTest ??= new ServerTestSettings();
        config.TerminalProxy ??= new TerminalProxySettings();
        config.TerminalProxy.OpenMode = TerminalOpenMode.WindowsTerminal;
        config.ServerTest.Host = string.IsNullOrWhiteSpace(config.ServerTest.Host)
            ? "example.com"
            : config.ServerTest.Host.Trim();
        if (config.ServerTest.Port == 0) config.ServerTest.Port = 443;

        if (config.Servers.Count == 0)
        {
            var legacy = config.Proxy ?? new ProxySettings();
            config.Servers.Add(new ServerProfile
            {
                Id = DefaultServerId,
                Name = "Default server",
                Protocol = legacy.Protocol,
                Host = legacy.Host,
                Port = legacy.Port,
                AuthenticationEnabled = !string.IsNullOrEmpty(legacy.Username) ||
                                        !string.IsNullOrEmpty(legacy.ProtectedPassword),
                Username = legacy.Username,
                ProtectedPassword = legacy.ProtectedPassword
            });
        }

        foreach (var server in config.Servers)
        {
            if (server.Id == Guid.Empty) server.Id = Guid.NewGuid();
            server.Name = server.Name?.Trim() ?? "";
            server.Host = server.Host?.Trim() ?? "";
            server.Username ??= "";
            server.ProtectedPassword ??= "";
            server.Notes ??= "";
        }

        var fallbackServerId = config.Servers[0].Id;
        var usedRuleIds = new HashSet<Guid>();
        for (var ruleIndex = 0; ruleIndex < config.Rules.Count; ruleIndex++)
        {
            var rule = config.Rules[ruleIndex];
            if (rule.Id == Guid.Empty)
            {
                rule.Id = StableRuleId(ruleIndex, rule.Name ?? "");
                while (usedRuleIds.Contains(rule.Id))
                    rule.Id = StableRuleId(ruleIndex + usedRuleIds.Count, rule.Name ?? "");
            }
            usedRuleIds.Add(rule.Id);
            rule.Matchers ??= [];
            if (rule.ServerId == Guid.Empty) rule.ServerId = fallbackServerId;
            if (rule.Matchers.Count == 0)
            {
                var value = rule.Kind == RuleKind.Regex ? rule.Pattern : rule.Path;
                if (!string.IsNullOrWhiteSpace(value))
                {
                    rule.Matchers.Add(new ApplicationMatcher
                    {
                        Id = StableMatcherId(rule.Id, rule.Kind, value),
                        Type = (ApplicationMatcherType)rule.Kind,
                        Value = rule.Kind == RuleKind.Regex ? value : RuleMatcher.Normalize(value),
                        Recursive = rule.Kind == RuleKind.Directory && rule.Recursive
                    });
                }
            }
            for (var matcherIndex = 0; matcherIndex < rule.Matchers.Count; matcherIndex++)
            {
                var matcher = rule.Matchers[matcherIndex];
                matcher.Value ??= "";
                if (matcher.Type is ApplicationMatcherType.Executable or ApplicationMatcherType.Directory &&
                    !string.IsNullOrWhiteSpace(matcher.Value))
                {
                    try { matcher.Value = RuleMatcher.Normalize(matcher.Value); }
                    catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                    {
                        matcher.Value = matcher.Value.Trim();
                    }
                }
                if (matcher.Type != ApplicationMatcherType.Directory) matcher.Recursive = false;
            }
        }

        config.Proxy = config.Servers[0].ToProxySettings();
        RuleNameGenerator.AssignMissingNames(config.Rules);
        return config;
    }

    private static Guid StableMatcherId(Guid ruleId, RuleKind kind, string value, int salt = 0)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{ruleId:N}|{kind}|{salt}|{value.Trim()}".ToUpperInvariant()));
        return new Guid(bytes.AsSpan(0, 16));
    }

    private static Guid StableRuleId(int index, string name)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(
            $"RULE|{index}|{name.Trim()}".ToUpperInvariant()));
        return new Guid(bytes.AsSpan(0, 16));
    }
}
