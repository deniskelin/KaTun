using System.Net;
using AppTun.Core.Networking;
using AppTun.Core.Rules;

namespace AppTun.Core.Configuration;

public static class ConfigValidator
{
    public const int MaximumServers = 256;
    public const int MaximumRules = 1_000;
    public const int MaximumMatchers = 5_000;
    public const int MaximumRuntimeRegexMatchers = 128;
    public const int MaximumResolvedTargets = 5_000;
    public const int MaximumCustomDnsServers = 16;
    public const int MaximumDriverPathLength = 259;

    public static void Validate(AppConfig? value, bool requireCurrentVersion = true)
    {
        var config = ValidateCommon(value, requireCurrentVersion);
        ValidateRules(config);
    }

    public static void ValidateForEditing(AppConfig? value, bool requireCurrentVersion = true)
    {
        var config = ValidateCommon(value, requireCurrentVersion);
        if (config.Rules.Count > MaximumRules)
            throw new InvalidDataException("At most 1,000 rules are allowed.");
        if (config.Rules.Sum(rule => rule.Matchers?.Count ?? 0) > MaximumMatchers)
            throw new InvalidDataException("At most 5,000 application matchers are allowed.");
        if (config.Rules.Sum(rule => rule.Matchers?.Count(
                matcher => matcher?.Type == ApplicationMatcherType.Regex) ?? 0) >
            MaximumRuntimeRegexMatchers)
            throw new InvalidDataException("At most 128 regular expression matchers are allowed.");
    }

    private static AppConfig ValidateCommon(AppConfig? value, bool requireCurrentVersion)
    {
        if (value is null) throw new InvalidDataException("Configuration is empty.");
        var config = ConfigMigration.ToCurrent(value);
        if (requireCurrentVersion && config.Version != AppConfig.CurrentVersion)
            throw new InvalidDataException($"Unsupported configuration version {config.Version}.");
        if (config.Servers is null || config.Rules is null || config.Udp is null || config.Dns is null ||
            config.Dns.CustomServers is null || config.Appearance is null || config.ServerTest is null ||
            config.TerminalProxy is null)
            throw new InvalidDataException("Configuration is missing server, UDP, DNS, appearance, test-target, terminal, or rule settings.");

        if (!Enum.IsDefined(config.Udp.Socks5Policy) ||
            !Enum.IsDefined(config.Udp.HttpConnectPolicy) || !Enum.IsDefined(config.Dns.Provider) ||
            !Enum.IsDefined(config.Dns.Socks5Transport) || !Enum.IsDefined(config.Appearance.Theme) ||
            !Enum.IsDefined(config.Appearance.Language))
            throw new InvalidDataException("Configuration contains an unknown enum value.");
        if (config.Udp.HttpConnectPolicy == UdpPolicy.Proxy)
            throw new InvalidDataException("HTTP CONNECT UDP policy must be Direct or Block.");
        if (config.ConnectTimeoutSeconds is < 1 or > 120)
            throw new InvalidDataException("Connect timeout must be between 1 and 120 seconds.");
        if (config.IdleTimeoutSeconds is < 10 or > 86_400)
            throw new InvalidDataException("Idle timeout must be between 10 and 86400 seconds.");
        if (config.Dns.CustomServers.Count > MaximumCustomDnsServers)
            throw new InvalidDataException("At most 16 custom DNS servers are allowed.");
        if (config.Dns.CustomServers.Any(server => !IPAddress.TryParse(server, out _)))
            throw new InvalidDataException("A custom DNS server is invalid.");
        if (config.Dns.Provider == DnsProvider.Custom) _ = DnsProviderCatalog.Resolve(config.Dns);
        ValidateProxyHost(config.ServerTest.Host);
        if (config.ServerTest.Port is < 1 or > 65_535)
            throw new InvalidDataException("Server test port must be between 1 and 65535.");

        var supportedShells = TerminalShellKind.Cmd |
                              TerminalShellKind.WindowsPowerShell |
                              TerminalShellKind.PowerShell7;
        if ((config.TerminalProxy.Shells & ~supportedShells) != 0)
            throw new InvalidDataException("Terminal proxy settings contain an unknown shell type.");
        if (!Enum.IsDefined(config.TerminalProxy.OpenMode))
            throw new InvalidDataException("Terminal proxy settings contain an unknown open mode.");
        if (config.TerminalProxy.Enabled && config.TerminalProxy.Shells == TerminalShellKind.None)
            throw new InvalidDataException("Choose at least one shell before enabling the terminal proxy.");

        ValidateServers(config.Servers);
        return config;
    }

    public static void ValidateServer(ServerProfile? server)
    {
        if (server is null) throw new InvalidDataException("Server is missing.");
        if (server.Id == Guid.Empty) throw new InvalidDataException("Server ID must not be empty.");
        if (string.IsNullOrWhiteSpace(server.Name)) throw new InvalidDataException("Server name is required.");
        if (!string.Equals(server.Name, server.Name.Trim(), StringComparison.Ordinal))
            throw new InvalidDataException("Server name cannot start or end with whitespace.");
        if (server.Name.Length > 64 || server.Name.Any(char.IsControl))
            throw new InvalidDataException("Server name must be at most 64 characters and cannot contain control characters.");
        if (!Enum.IsDefined(server.Protocol)) throw new InvalidDataException("Choose a supported proxy protocol.");
        ValidateProxyHost(server.Host);
        if (server.Port is < 1 or > 65_535)
            throw new InvalidDataException("Proxy port must be between 1 and 65535.");
        if (server.Username.Length > 255)
            throw new InvalidDataException("Proxy username cannot exceed 255 characters.");
        if (server.Notes.Length > 1_024)
            throw new InvalidDataException("Server notes cannot exceed 1,024 characters.");
        if (!server.AuthenticationEnabled &&
            (!string.IsNullOrEmpty(server.Username) || !string.IsNullOrEmpty(server.ProtectedPassword)))
            throw new InvalidDataException("Disabled authentication cannot contain credentials.");
    }

    public static void ValidateProxyHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host)) throw new InvalidDataException("Proxy host is required.");
        var value = host.Trim();
        if (value.Length > 253 || value.Contains("://", StringComparison.Ordinal) ||
            value.Any(char.IsWhiteSpace) ||
            !IPAddress.TryParse(value, out _) && Uri.CheckHostName(value) == UriHostNameType.Unknown)
            throw new InvalidDataException("Enter a valid proxy host name or IP address.");
    }

    // Kept for source compatibility; multi-server profiles may now use remote hosts.
    public static void ValidateLoopbackHost(string host) => ValidateProxyHost(host);

    private static void ValidateServers(IReadOnlyList<ServerProfile> servers)
    {
        if (servers.Count == 0) throw new InvalidDataException("Add at least one server.");
        if (servers.Count > MaximumServers) throw new InvalidDataException("At most 256 servers are allowed.");
        var ids = new HashSet<Guid>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var server in servers)
        {
            ValidateServer(server);
            if (!ids.Add(server.Id)) throw new InvalidDataException("Server IDs must be unique.");
            if (!names.Add(server.Name)) throw new InvalidDataException("Server names must be unique.");
        }
    }

    private static void ValidateRules(AppConfig config)
    {
        if (config.Rules.Count > MaximumRules) throw new InvalidDataException("At most 1,000 rules are allowed.");
        var serverIds = config.Servers.Select(server => server.Id).ToHashSet();
        var ruleIds = new HashSet<Guid>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var matcherCount = 0;
        var regexMatcherCount = 0;
        foreach (var rule in config.Rules)
        {
            if (rule is null) throw new InvalidDataException("Configuration contains an invalid rule.");
            if (rule.Id == Guid.Empty || !ruleIds.Add(rule.Id))
                throw new InvalidDataException("Rule IDs must be non-empty and unique.");
            ValidateRuleName(rule.Name, names);
            if (!serverIds.Contains(rule.ServerId))
                throw new InvalidDataException($"Rule '{rule.Name}' references a server that no longer exists.");
            if (rule.Matchers is null || rule.Matchers.Count == 0)
                throw new InvalidDataException($"Rule '{rule.Name}' must contain at least one application matcher.");
            matcherCount += rule.Matchers.Count;
            if (matcherCount > MaximumMatchers)
                throw new InvalidDataException("At most 5,000 application matchers are allowed.");

            var matcherIds = new HashSet<Guid>();
            var logical = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var matcher in rule.Matchers)
            {
                if (matcher is null || !Enum.IsDefined(matcher.Type))
                    throw new InvalidDataException($"Rule '{rule.Name}' contains an invalid matcher.");
                if (matcher.Type == ApplicationMatcherType.Regex &&
                    ++regexMatcherCount > MaximumRuntimeRegexMatchers)
                    throw new InvalidDataException("At most 128 regular expression matchers are allowed.");
                if (matcher.Id == Guid.Empty || !matcherIds.Add(matcher.Id))
                    throw new InvalidDataException($"Rule '{rule.Name}' matcher IDs must be non-empty and unique.");
                ValidateMatcher(matcher);
                var normalized = matcher.Type == ApplicationMatcherType.Regex
                    ? matcher.Value
                    : RuleMatcher.Normalize(matcher.Value);
                if (!logical.Add($"{matcher.Type}|{normalized}|{matcher.Recursive}"))
                    throw new InvalidDataException($"Rule '{rule.Name}' contains a duplicate matcher.");
            }
        }
    }

    private static void ValidateRuleName(string? name, ISet<string> names)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new InvalidDataException("Rule names are required.");
        if (!string.Equals(name, name.Trim(), StringComparison.Ordinal))
            throw new InvalidDataException("Rule names cannot start or end with whitespace.");
        if (name.Length > RuleNameGenerator.MaximumLength)
            throw new InvalidDataException("Rule names cannot exceed 64 characters.");
        if (name.Any(char.IsControl)) throw new InvalidDataException("Rule names cannot contain control characters.");
        if (!names.Add(name)) throw new InvalidDataException("Rule names must be unique.");
    }

    public static void ValidateMatcher(ApplicationMatcher matcher)
    {
        if (string.IsNullOrWhiteSpace(matcher.Value))
            throw new InvalidDataException("Application matcher value is required.");
        if (matcher.Type == ApplicationMatcherType.Regex)
        {
            try
            {
                var regex = RegexRuleScanner.CreateRegex(matcher.Value);
                _ = regex.IsMatch(string.Empty);
            }
            catch (System.Text.RegularExpressions.RegexMatchTimeoutException ex)
            { throw new InvalidDataException("The regular expression times out immediately.", ex); }
            catch (ArgumentException ex)
            { throw new InvalidDataException("The regular expression is invalid.", ex); }
            catch (NotSupportedException ex)
            { throw new InvalidDataException("The regular expression uses an unsupported backtracking feature.", ex); }
            return;
        }

        ValidateConcrete((RuleKind)matcher.Type, matcher.Value);
    }

    private static void ValidateConcrete(RuleKind kind, string path)
    {
        if (kind is not RuleKind.Executable and not RuleKind.Directory)
            throw new InvalidDataException("Application paths must be executable files or directories.");
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new InvalidDataException("Application paths must be absolute.");
        string normalized;
        try { normalized = RuleMatcher.Normalize(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        { throw new InvalidDataException("An application path is invalid.", ex); }
        if (normalized.Length > MaximumDriverPathLength)
            throw new InvalidDataException("An application path exceeds the driver path limit.");
        if (kind == RuleKind.Executable && !normalized.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Executable matchers must end in .exe.");
    }
}
