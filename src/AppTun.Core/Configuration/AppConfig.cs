using System.Text.Json.Serialization;

namespace AppTun.Core.Configuration;

public enum ProxyProtocol { Socks5, HttpConnect }
public enum UdpPolicy { Direct, Block, Proxy }
public enum DnsProvider { System, Google, Cloudflare, AliDns, TencentDnsPod, Custom }
public enum DnsTransport { Direct, Socks5 }
public enum RuleKind { Executable, Directory, Regex }
public enum ApplicationMatcherType { Executable, Directory, Regex }
public enum ThemeMode { System, Light, Dark }
public enum LanguageMode { System, English, SimplifiedChinese }
public enum RegexScanStatus { NeverScanned, Complete, Canceled, Failed, TooBroad }
public enum TerminalOpenMode { SystemDefault, WindowsTerminal }
[Flags]
public enum TerminalShellKind
{
    None = 0,
    Cmd = 1,
    WindowsPowerShell = 2,
    PowerShell7 = 4
}

public static class LanguageModeExtensions
{
    public static string ToLanguageTag(this LanguageMode mode) => mode switch
    {
        LanguageMode.System => string.Empty,
        LanguageMode.English => "en",
        LanguageMode.SimplifiedChinese => "zh-Hans",
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unsupported application language.")
    };
}

public sealed class AppConfig
{
    public const int CurrentVersion = 8;
    public int Version { get; set; } = CurrentVersion;
    public List<ServerProfile> Servers { get; set; } = [];
    public List<RuleDefinition> Rules { get; set; } = [];
    public UdpSettings Udp { get; set; } = new();
    public DnsSettings Dns { get; set; } = new();
    public AppearanceSettings Appearance { get; set; } = new();
    public ServerTestSettings ServerTest { get; set; } = new();
    public TerminalProxySettings TerminalProxy { get; set; } = new();
    public int ConnectTimeoutSeconds { get; set; } = 10;
    public int IdleTimeoutSeconds { get; set; } = 120;
    public bool ResolveTlsServerName { get; set; } = true;

    // Source-compatibility for callers constructing pre-v5 configurations. It is
    // migrated into Servers before validation and is never persisted in v5 JSON.
    [JsonIgnore]
    public ProxySettings Proxy { get; set; } = new();

    public AppConfig DeepCopy() => new()
    {
        Version = Version,
        Servers = (Servers ?? []).Where(server => server is not null).Select(server => server.DeepCopy()).ToList(),
        Proxy = new ProxySettings
        {
            Protocol = Proxy?.Protocol ?? ProxyProtocol.Socks5,
            Host = Proxy?.Host ?? "",
            Port = Proxy?.Port ?? 1080,
            Username = Proxy?.Username ?? "",
            ProtectedPassword = Proxy?.ProtectedPassword ?? ""
        },
        Rules = (Rules ?? []).Where(rule => rule is not null).Select(rule => rule.DeepCopy()).ToList(),
        Udp = new UdpSettings
        {
            Socks5Policy = Udp?.Socks5Policy ?? UdpPolicy.Direct,
            HttpConnectPolicy = Udp?.HttpConnectPolicy ?? UdpPolicy.Direct
        },
        Dns = new DnsSettings
        {
            Provider = Dns?.Provider ?? DnsProvider.System,
            Socks5Transport = Dns?.Socks5Transport ?? DnsTransport.Direct,
            CustomServers = (Dns?.CustomServers ?? []).Where(server => server is not null).ToList()
        },
        Appearance = new AppearanceSettings
        {
            Theme = Appearance?.Theme ?? ThemeMode.System,
            Language = Appearance?.Language ?? LanguageMode.System
        },
        ServerTest = new ServerTestSettings
        {
            Host = ServerTest?.Host ?? "example.com",
            Port = ServerTest?.Port ?? 443
        },
        TerminalProxy = (TerminalProxy ?? new TerminalProxySettings()).DeepCopy(),
        ConnectTimeoutSeconds = ConnectTimeoutSeconds,
        IdleTimeoutSeconds = IdleTimeoutSeconds,
        ResolveTlsServerName = ResolveTlsServerName
    };
}

public sealed class TerminalProxySettings
{
    public static readonly Guid SystemRuleId = new("814adf54-8e65-4d8a-960b-65cf9c701cb4");

    public bool Enabled { get; set; }
    public TerminalShellKind Shells { get; set; } =
        TerminalShellKind.Cmd | TerminalShellKind.WindowsPowerShell;
    public TerminalOpenMode OpenMode { get; set; } = TerminalOpenMode.WindowsTerminal;

    public TerminalProxySettings DeepCopy() => new()
    {
        Enabled = Enabled,
        Shells = Shells,
        OpenMode = OpenMode
    };
}

public sealed class ServerTestSettings
{
    public string Host { get; set; } = "example.com";
    public int Port { get; set; } = 443;
}

public sealed class AppearanceSettings
{
    public ThemeMode Theme { get; set; } = ThemeMode.System;
    public LanguageMode Language { get; set; } = LanguageMode.System;
}

public sealed class UdpSettings
{
    public UdpPolicy Socks5Policy { get; set; } = UdpPolicy.Direct;
    public UdpPolicy HttpConnectPolicy { get; set; } = UdpPolicy.Direct;
}

public sealed class DnsSettings
{
    public DnsProvider Provider { get; set; } = DnsProvider.System;
    public DnsTransport Socks5Transport { get; set; } = DnsTransport.Direct;
    public List<string> CustomServers { get; set; } = [];
}

public sealed class ProxySettings
{
    public ProxyProtocol Protocol { get; set; } = ProxyProtocol.Socks5;
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 1080;
    public string Username { get; set; } = "";
    public string ProtectedPassword { get; set; } = "";
}

public sealed class ServerProfile
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "New server";
    public ProxyProtocol Protocol { get; set; } = ProxyProtocol.Socks5;
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 1080;
    public bool AuthenticationEnabled { get; set; }
    public string Username { get; set; } = "";
    public string ProtectedPassword { get; set; } = "";
    public string Notes { get; set; } = "";

    public ProxySettings ToProxySettings() => new()
    {
        Protocol = Protocol,
        Host = Host,
        Port = Port,
        Username = AuthenticationEnabled ? Username : "",
        ProtectedPassword = AuthenticationEnabled ? ProtectedPassword : ""
    };

    public ServerProfile DeepCopy() => new()
    {
        Id = Id,
        Name = Name,
        Protocol = Protocol,
        Host = Host,
        Port = Port,
        AuthenticationEnabled = AuthenticationEnabled,
        Username = Username,
        ProtectedPassword = ProtectedPassword,
        Notes = Notes
    };
}

public sealed class ApplicationMatcher
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public ApplicationMatcherType Type { get; set; }
    public string Value { get; set; } = "";
    public bool Recursive { get; set; } = true;
    public bool Enabled { get; set; } = true;

    public ApplicationMatcher DeepCopy() => new()
    {
        Id = Id,
        Type = Type,
        Value = Value,
        Recursive = Recursive,
        Enabled = Enabled
    };
}

public sealed class RuleDefinition
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; }
    public Guid ServerId { get; set; }
    public List<ApplicationMatcher> Matchers { get; set; } = [];
    public bool Enabled { get; set; } = true;
    public bool ProxyChildProcesses { get; set; }
    public bool AllowDirectFallback { get; set; }

    // Pre-v5 source compatibility. These fields are converted to Matchers and are
    // intentionally excluded from current persisted configuration.
    [JsonIgnore] public RuleKind Kind { get; set; }
    [JsonIgnore] public string Path { get; set; } = "";
    [JsonIgnore] public string Pattern { get; set; } = "";
    [JsonIgnore] public bool Recursive { get; set; } = true;
    [JsonIgnore] public DateTimeOffset? LastScannedUtc { get; set; }
    [JsonIgnore] public RegexScanStatus ScanStatus { get; set; }
    [JsonIgnore] public int SkippedCount { get; set; }
    [JsonIgnore] public bool ResultsOutdated { get; set; }
    [JsonIgnore] public List<ResolvedRuleTarget> ResolvedTargets { get; set; } = [];

    public RuleDefinition() => Name = $"Rule {Id:N}"[..13];

    public RuleDefinition DeepCopy() => new()
    {
        Id = Id,
        Name = Name,
        ServerId = ServerId,
        Matchers = (Matchers ?? []).Where(matcher => matcher is not null).Select(matcher => matcher.DeepCopy()).ToList(),
        Enabled = Enabled,
        ProxyChildProcesses = ProxyChildProcesses,
        AllowDirectFallback = AllowDirectFallback,
        Kind = Kind,
        Path = Path,
        Pattern = Pattern,
        Recursive = Recursive,
        LastScannedUtc = LastScannedUtc,
        ScanStatus = ScanStatus,
        SkippedCount = SkippedCount,
        ResultsOutdated = ResultsOutdated,
        ResolvedTargets = (ResolvedTargets ?? []).Where(target => target is not null).Select(target => new ResolvedRuleTarget
        {
            Kind = target.Kind,
            Path = target.Path,
            Recursive = target.Recursive
        }).ToList()
    };
}

public sealed class ResolvedRuleTarget
{
    public RuleKind Kind { get; set; }
    public string Path { get; set; } = "";
    public bool Recursive { get; set; }
}
