using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AppTun.Core.Rules;

namespace AppTun.Core.Configuration;

public sealed record ConfigImportSummary(
    int Rules,
    int EnabledRules,
    int RegexRules,
    int ResolvedTargets,
    string ProxyEndpoint)
{
    public int Servers { get; init; }
    public int Matchers { get; init; }
}
public sealed record ConfigImportResult(AppConfig Configuration, ConfigImportSummary Summary);

/// <summary>
/// Reads the legacy password-encrypted format and writes the current passwordless portable format.
/// The current portable file intentionally contains readable proxy credentials so it remains usable
/// across Windows accounts and computers without asking for a backup password.
/// </summary>
public sealed class ConfigTransferService
{
    public const int MaximumFileBytes = 2 * 1024 * 1024;
    private const int LegacyIterations = 210_000;
    private const string Magic = "AppTunPortableConfig";
    private static readonly JsonSerializerOptions StrictJson = new()
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        WriteIndented = true
    };

    public async Task ExportAsync(string path, AppConfig config, CancellationToken cancellationToken = default)
    {
        ConfigValidator.Validate(config);
        var current = ConfigMigration.ToCurrent(config);
        var payload = ToPortableV4(current);
        var payloadBytes = JsonSerializer.SerializeToUtf8Bytes(payload, StrictJson);
        try
        {
            var checksum = Convert.ToHexString(SHA256.HashData(payloadBytes));
            var envelope = new PortableEnvelopeV4(Magic, 4, AppConfig.CurrentVersion, payload, checksum);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(envelope, StrictJson);
            try
            {
                if (bytes.Length > MaximumFileBytes) throw new InvalidDataException("The configuration exceeds 2 MiB.");
                await WriteAtomicAsync(path, bytes, cancellationToken);
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        finally { CryptographicOperations.ZeroMemory(payloadBytes); }
    }

    public async Task<bool> RequiresLegacyPasswordAsync(string path, CancellationToken cancellationToken = default)
    {
        var bytes = await ReadFileAsync(path, cancellationToken);
        try { return DetectFormat(bytes) == PortableFormat.LegacyEncryptedV1; }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public async Task<ConfigImportResult> ImportAsync(
        string path,
        AppConfig current,
        string? legacyPassword = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(current);
        var bytes = await ReadFileAsync(path, cancellationToken);
        try
        {
            RejectDuplicateProperties(bytes, "configuration file");
            var candidate = DetectFormat(bytes) switch
            {
                PortableFormat.PasswordlessV4 => ImportPasswordlessV4(bytes, current.Appearance),
                PortableFormat.PasswordlessV3 => ImportPasswordlessV3(bytes, current.Appearance),
                PortableFormat.PasswordlessV2 => ImportPasswordlessV2(bytes, current.Appearance),
                PortableFormat.LegacyEncryptedV1 => ImportLegacyEncrypted(bytes, legacyPassword, current.Appearance),
                _ => throw new InvalidDataException("Unsupported .apptun format.")
            };
            candidate = ConfigMigration.ToCurrent(candidate);
            ConfigValidator.Validate(candidate);
            return new(candidate, Summarize(candidate));
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static AppConfig ImportPasswordlessV4(byte[] bytes, AppearanceSettings appearance)
    {
        ValidatePasswordlessV4Shape(bytes);
        using var document = JsonDocument.Parse(bytes);
        var configurationVersion = document.RootElement.GetProperty("ConfigurationVersion").GetInt32();
        if (configurationVersion == 6)
        {
            PortableEnvelopeV4V6 legacyEnvelope;
            try
            {
                legacyEnvelope = JsonSerializer.Deserialize<PortableEnvelopeV4V6>(bytes, StrictJson)
                                 ?? throw new InvalidDataException("Configuration file is empty.");
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException("Configuration file format is invalid.", ex);
            }
            if (legacyEnvelope.Magic != Magic || legacyEnvelope.FormatVersion != 4 ||
                legacyEnvelope.ConfigurationVersion != 6)
                throw new InvalidDataException("Unsupported passwordless .apptun version.");
            ValidatePortablePayloadV4V6(legacyEnvelope.Payload);
            VerifyChecksum(legacyEnvelope.Payload, legacyEnvelope.PayloadSha256);
            return FromPortableV4(ToCurrentPortableV4(legacyEnvelope.Payload), appearance);
        }
        if (configurationVersion == 7)
        {
            PortableEnvelopeV4V7 legacyEnvelope;
            try
            {
                legacyEnvelope = JsonSerializer.Deserialize<PortableEnvelopeV4V7>(bytes, StrictJson)
                                 ?? throw new InvalidDataException("Configuration file is empty.");
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException("Configuration file format is invalid.", ex);
            }
            if (legacyEnvelope.Magic != Magic || legacyEnvelope.FormatVersion != 4 ||
                legacyEnvelope.ConfigurationVersion != 7)
                throw new InvalidDataException("Unsupported passwordless .apptun version.");
            ValidatePortablePayloadV4V7(legacyEnvelope.Payload);
            VerifyChecksum(legacyEnvelope.Payload, legacyEnvelope.PayloadSha256);
            return FromPortableV4(ToCurrentPortableV4(legacyEnvelope.Payload), appearance);
        }

        PortableEnvelopeV4 envelope;
        try { envelope = JsonSerializer.Deserialize<PortableEnvelopeV4>(bytes, StrictJson) ?? throw new InvalidDataException("Configuration file is empty."); }
        catch (JsonException ex) { throw new InvalidDataException("Configuration file format is invalid.", ex); }
        if (envelope.Magic != Magic || envelope.FormatVersion != 4 ||
            envelope.ConfigurationVersion != AppConfig.CurrentVersion)
            throw new InvalidDataException("Unsupported passwordless .apptun version.");
        ValidatePortablePayloadV4(envelope.Payload);
        VerifyChecksum(envelope.Payload, envelope.PayloadSha256);
        return FromPortableV4(envelope.Payload, appearance);
    }

    private static AppConfig ImportPasswordlessV3(byte[] bytes, AppearanceSettings appearance)
    {
        ValidatePasswordlessV3Shape(bytes);
        PortableEnvelopeV3 envelope;
        try { envelope = JsonSerializer.Deserialize<PortableEnvelopeV3>(bytes, StrictJson) ?? throw new InvalidDataException("Configuration file is empty."); }
        catch (JsonException ex) { throw new InvalidDataException("Configuration file format is invalid.", ex); }
        if (envelope.Magic != Magic || envelope.FormatVersion != 3 || envelope.ConfigurationVersion != 5)
            throw new InvalidDataException("Unsupported passwordless .apptun version.");
        ValidatePortablePayloadV3(envelope.Payload);
        VerifyChecksum(envelope.Payload, envelope.PayloadSha256);
        return FromPortableV3(envelope.Payload, appearance);
    }

    private static AppConfig ImportPasswordlessV2(byte[] bytes, AppearanceSettings appearance)
    {
        ValidatePasswordlessV2Shape(bytes);
        PortableEnvelopeV2 envelope;
        try { envelope = JsonSerializer.Deserialize<PortableEnvelopeV2>(bytes, StrictJson) ?? throw new InvalidDataException("Configuration file is empty."); }
        catch (JsonException ex) { throw new InvalidDataException("Configuration file format is invalid.", ex); }
        if (envelope.Magic != Magic || envelope.FormatVersion != 2 ||
            envelope.ConfigurationVersion is < 2 or > 4)
            throw new InvalidDataException("Unsupported passwordless .apptun version.");
        ValidatePortablePayload(envelope.Payload);
        VerifyChecksum(envelope.Payload, envelope.PayloadSha256);
        return FromPortable(envelope.Payload, appearance);
    }

    private static void VerifyChecksum<T>(T payload, string payloadSha256)
    {
        var canonical = JsonSerializer.SerializeToUtf8Bytes(payload, StrictJson);
        try
        {
            byte[] expected;
            try { expected = Convert.FromHexString(payloadSha256); }
            catch (FormatException ex) { throw new InvalidDataException("Configuration checksum is invalid.", ex); }
            try
            {
                var actual = SHA256.HashData(canonical);
                try
                {
                    if (expected.Length != actual.Length || !CryptographicOperations.FixedTimeEquals(expected, actual))
                        throw new InvalidDataException("Configuration checksum does not match the payload.");
                }
                finally { CryptographicOperations.ZeroMemory(actual); }
            }
            finally { CryptographicOperations.ZeroMemory(expected); }
        }
        finally { CryptographicOperations.ZeroMemory(canonical); }
    }

    private static AppConfig ImportLegacyEncrypted(byte[] bytes, string? password, AppearanceSettings appearance)
    {
        if (string.IsNullOrEmpty(password)) throw new InvalidDataException("The legacy backup password is required.");
        if (password.Length > 1_024) throw new InvalidDataException("The legacy backup password is too long.");
        LegacyEnvelope envelope;
        try { envelope = JsonSerializer.Deserialize<LegacyEnvelope>(bytes, StrictJson) ?? throw new InvalidDataException("Encrypted envelope is empty."); }
        catch (JsonException ex) { throw new InvalidDataException("Encrypted envelope format is invalid.", ex); }
        if (envelope.Magic != Magic || envelope.Version != 1 || envelope.Kdf != "PBKDF2-SHA256" ||
            envelope.Cipher != "AES-256-GCM" || envelope.Iterations != LegacyIterations)
            throw new InvalidDataException("Unsupported or unsafe legacy .apptun encryption format.");

        var salt = Decode(envelope.Salt, 16, "salt");
        var nonce = Decode(envelope.Nonce, 12, "nonce");
        var tag = Decode(envelope.Tag, 16, "authentication tag");
        byte[] ciphertext;
        try { ciphertext = Convert.FromBase64String(envelope.Ciphertext); }
        catch (FormatException ex) { throw new InvalidDataException("Ciphertext is not valid base64.", ex); }
        var passwordBytes = Encoding.UTF8.GetBytes(password);
        var key = Rfc2898DeriveBytes.Pbkdf2(passwordBytes, salt, envelope.Iterations, HashAlgorithmName.SHA256, 32);
        var plaintext = new byte[ciphertext.Length];
        try
        {
            try
            {
                using var aes = new AesGcm(key, tag.Length);
                aes.Decrypt(nonce, ciphertext, tag, plaintext, Encoding.UTF8.GetBytes(Magic));
            }
            catch (CryptographicException ex) { throw new InvalidDataException("The legacy backup password is incorrect or the file was modified.", ex); }
            RejectDuplicateProperties(plaintext, "legacy configuration payload");
            ValidateLegacyShape(plaintext);
            LegacyPayload payload;
            try { payload = JsonSerializer.Deserialize<LegacyPayload>(plaintext, StrictJson) ?? throw new InvalidDataException("Legacy payload is empty."); }
            catch (JsonException ex) { throw new InvalidDataException("Legacy payload format is invalid.", ex); }
            if (payload.Version != 3) throw new InvalidDataException($"Unsupported legacy portable payload version {payload.Version}.");
            ValidateLegacyPayload(payload);
            var candidate = FromLegacyPortable(payload, appearance);
            RuleNameGenerator.AssignMissingNames(candidate.Rules);
            return candidate;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(salt);
            CryptographicOperations.ZeroMemory(nonce);
            CryptographicOperations.ZeroMemory(tag);
            CryptographicOperations.ZeroMemory(ciphertext);
            CryptographicOperations.ZeroMemory(passwordBytes);
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static PortableFormat DetectFormat(byte[] bytes)
    {
        try
        {
            using var document = JsonDocument.Parse(bytes);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return PortableFormat.Unknown;
            if (document.RootElement.TryGetProperty("FormatVersion", out var formatVersion) && formatVersion.TryGetInt32(out var current))
            {
                if (current == 4) return PortableFormat.PasswordlessV4;
                if (current == 3) return PortableFormat.PasswordlessV3;
                if (current == 2) return PortableFormat.PasswordlessV2;
            }
            if (document.RootElement.TryGetProperty("Version", out var version) && version.TryGetInt32(out var legacy) && legacy == 1 &&
                document.RootElement.TryGetProperty("Kdf", out _))
                return PortableFormat.LegacyEncryptedV1;
            return PortableFormat.Unknown;
        }
        catch (JsonException ex) { throw new InvalidDataException("The .apptun file is invalid JSON.", ex); }
    }

    private static async Task<byte[]> ReadFileAsync(string path, CancellationToken cancellationToken)
    {
        var info = new FileInfo(path);
        if (!info.Exists) throw new FileNotFoundException("Configuration backup was not found.", path);
        if (info.Length > MaximumFileBytes) throw new InvalidDataException("Import files cannot exceed 2 MiB.");
        return await File.ReadAllBytesAsync(path, cancellationToken);
    }

    private static async Task WriteAtomicAsync(string path, byte[] bytes, CancellationToken cancellationToken)
    {
        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(directory)) throw new InvalidDataException("The export path has no parent directory.");
        Directory.CreateDirectory(directory);
        var temp = fullPath + ".tmp";
        try
        {
            await using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024,
                             FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(bytes, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }
            File.Move(temp, fullPath, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private static PortablePayloadV3 ToPortableV3(AppConfig config)
    {
        return new(
            config.Servers.Select(server => new PortableServer(
                server.Id,
                server.Name,
                server.Protocol,
                server.Host,
                server.Port,
                server.AuthenticationEnabled,
                server.AuthenticationEnabled ? server.Username : "",
                server.AuthenticationEnabled ? UserSecretProtector.Unprotect(server.ProtectedPassword) : "",
                server.Notes)).ToArray(),
            new(config.Udp.Socks5Policy, config.Udp.HttpConnectPolicy),
            new(config.Dns.Provider, config.Dns.Socks5Transport, config.Dns.CustomServers.ToArray()),
            config.ConnectTimeoutSeconds,
            config.IdleTimeoutSeconds,
            config.Rules.Select(rule => new PortableRuleV3(
                rule.Id,
                rule.Name,
                rule.ServerId,
                rule.Enabled,
                rule.ProxyChildProcesses,
                rule.Matchers.Select(matcher => new PortableMatcher(
                    matcher.Id, matcher.Type, matcher.Value, matcher.Recursive, matcher.Enabled)).ToArray(),
                rule.AllowDirectFallback)).ToArray());
    }

    private static PortablePayloadV4 ToPortableV4(AppConfig config)
    {
        return new(
            config.Servers.Select(server => new PortableServer(
                server.Id,
                server.Name,
                server.Protocol,
                server.Host,
                server.Port,
                server.AuthenticationEnabled,
                server.AuthenticationEnabled ? server.Username : "",
                server.AuthenticationEnabled ? UserSecretProtector.Unprotect(server.ProtectedPassword) : "",
                server.Notes)).ToArray(),
            new(config.Udp.Socks5Policy, config.Udp.HttpConnectPolicy),
            new(config.Dns.Provider, config.Dns.Socks5Transport, config.Dns.CustomServers.ToArray()),
            new(config.ServerTest.Host, config.ServerTest.Port),
            new(config.TerminalProxy.Enabled, config.TerminalProxy.Shells, config.TerminalProxy.OpenMode),
            config.ConnectTimeoutSeconds,
            config.IdleTimeoutSeconds,
            config.Rules.Select(rule => new PortableRuleV3(
                rule.Id,
                rule.Name,
                rule.ServerId,
                rule.Enabled,
                rule.ProxyChildProcesses,
                rule.Matchers.Select(matcher => new PortableMatcher(
                    matcher.Id, matcher.Type, matcher.Value, matcher.Recursive, matcher.Enabled)).ToArray(),
                rule.AllowDirectFallback)).ToArray(),
            config.ResolveTlsServerName);
    }

    private static PortablePayload ToPortable(AppConfig config)
    {
        var password = UserSecretProtector.Unprotect(config.Proxy.ProtectedPassword);
        return new(
            new(config.Proxy.Protocol, config.Proxy.Host, config.Proxy.Port, config.Proxy.Username, password),
            new(config.Udp.Socks5Policy, config.Udp.HttpConnectPolicy),
            new(config.Dns.Provider, config.Dns.Socks5Transport, config.Dns.CustomServers.ToArray()),
            config.ConnectTimeoutSeconds,
            config.IdleTimeoutSeconds,
            config.Rules.Select(rule => new PortableRule(rule.Id, rule.Name, rule.Kind, rule.Path, rule.Pattern, rule.Enabled, rule.Recursive,
                rule.LastScannedUtc, rule.ScanStatus, rule.SkippedCount, rule.ResultsOutdated,
                rule.ResolvedTargets.Select(target => new PortableTarget(target.Kind, target.Path, target.Recursive)).ToArray())).ToArray());
    }

    private static AppConfig FromPortableV3(PortablePayloadV3 payload, AppearanceSettings appearance) => new()
    {
        Version = AppConfig.CurrentVersion,
        Servers = payload.Servers.Select(server => new ServerProfile
        {
            Id = server.Id,
            Name = server.Name,
            Protocol = server.Protocol,
            Host = server.Host,
            Port = server.Port,
            AuthenticationEnabled = server.AuthenticationEnabled,
            Username = server.AuthenticationEnabled ? server.Username : "",
            ProtectedPassword = server.AuthenticationEnabled ? UserSecretProtector.Protect(server.Password) : "",
            Notes = server.Notes
        }).ToList(),
        Udp = new() { Socks5Policy = payload.Udp.Socks5Policy, HttpConnectPolicy = payload.Udp.HttpConnectPolicy },
        Dns = new() { Provider = payload.Dns.Provider, Socks5Transport = payload.Dns.Socks5Transport, CustomServers = payload.Dns.CustomServers.ToList() },
        ConnectTimeoutSeconds = payload.ConnectTimeoutSeconds,
        IdleTimeoutSeconds = payload.IdleTimeoutSeconds,
        Appearance = new() { Theme = appearance.Theme, Language = appearance.Language },
        Rules = payload.Rules.Select(rule => new RuleDefinition
        {
            Id = rule.Id,
            Name = rule.Name,
            ServerId = rule.ServerId,
            Enabled = rule.Enabled,
            ProxyChildProcesses = rule.ProxyChildProcesses,
            AllowDirectFallback = rule.AllowDirectFallback,
            Matchers = rule.Matchers.Select(matcher => new ApplicationMatcher
            {
                Id = matcher.Id,
                Type = matcher.Type,
                Value = matcher.Value,
                Recursive = matcher.Recursive,
                Enabled = matcher.Enabled
            }).ToList()
        }).ToList()
    };

    private static AppConfig FromPortableV4(PortablePayloadV4 payload, AppearanceSettings appearance) => new()
    {
        Version = AppConfig.CurrentVersion,
        Servers = payload.Servers.Select(server => new ServerProfile
        {
            Id = server.Id,
            Name = server.Name,
            Protocol = server.Protocol,
            Host = server.Host,
            Port = server.Port,
            AuthenticationEnabled = server.AuthenticationEnabled,
            Username = server.AuthenticationEnabled ? server.Username : "",
            ProtectedPassword = server.AuthenticationEnabled ? UserSecretProtector.Protect(server.Password) : "",
            Notes = server.Notes
        }).ToList(),
        Udp = new() { Socks5Policy = payload.Udp.Socks5Policy, HttpConnectPolicy = payload.Udp.HttpConnectPolicy },
        Dns = new() { Provider = payload.Dns.Provider, Socks5Transport = payload.Dns.Socks5Transport, CustomServers = payload.Dns.CustomServers.ToList() },
        ServerTest = new() { Host = payload.ServerTest.Host, Port = payload.ServerTest.Port },
        TerminalProxy = payload.TerminalProxy is null
            ? new TerminalProxySettings()
            : new TerminalProxySettings
            {
                Enabled = payload.TerminalProxy.Enabled,
                Shells = payload.TerminalProxy.Shells,
                OpenMode = payload.TerminalProxy.OpenMode
            },
        ConnectTimeoutSeconds = payload.ConnectTimeoutSeconds,
        IdleTimeoutSeconds = payload.IdleTimeoutSeconds,
        ResolveTlsServerName = payload.ResolveTlsServerName,
        Appearance = new() { Theme = appearance.Theme, Language = appearance.Language },
        Rules = payload.Rules.Select(rule => new RuleDefinition
        {
            Id = rule.Id,
            Name = rule.Name,
            ServerId = rule.ServerId,
            Enabled = rule.Enabled,
            ProxyChildProcesses = rule.ProxyChildProcesses,
            AllowDirectFallback = rule.AllowDirectFallback,
            Matchers = rule.Matchers.Select(matcher => new ApplicationMatcher
            {
                Id = matcher.Id,
                Type = matcher.Type,
                Value = matcher.Value,
                Recursive = matcher.Recursive,
                Enabled = matcher.Enabled
            }).ToList()
        }).ToList()
    };

    private static AppConfig FromPortable(PortablePayload payload, AppearanceSettings appearance) => new()
    {
        Version = AppConfig.CurrentVersion,
        Proxy = new()
        {
            Protocol = payload.Proxy.Protocol, Host = payload.Proxy.Host, Port = payload.Proxy.Port,
            Username = payload.Proxy.Username, ProtectedPassword = UserSecretProtector.Protect(payload.Proxy.Password)
        },
        Udp = new() { Socks5Policy = payload.Udp.Socks5Policy, HttpConnectPolicy = payload.Udp.HttpConnectPolicy },
        Dns = new() { Provider = payload.Dns.Provider, Socks5Transport = payload.Dns.Socks5Transport, CustomServers = payload.Dns.CustomServers.ToList() },
        ConnectTimeoutSeconds = payload.ConnectTimeoutSeconds,
        IdleTimeoutSeconds = payload.IdleTimeoutSeconds,
        Appearance = new() { Theme = appearance.Theme, Language = appearance.Language },
        Rules = payload.Rules.Select(rule => new RuleDefinition
        {
            Id = rule.Id, Name = rule.Name, Kind = rule.Kind, Path = rule.Path, Pattern = rule.Pattern, Enabled = rule.Enabled,
            Recursive = rule.Recursive, LastScannedUtc = rule.LastScannedUtc, ScanStatus = rule.ScanStatus,
            SkippedCount = rule.SkippedCount, ResultsOutdated = rule.ResultsOutdated,
            ResolvedTargets = rule.ResolvedTargets.Select(target => new ResolvedRuleTarget { Kind = target.Kind, Path = target.Path, Recursive = target.Recursive }).ToList()
        }).ToList()
    };

    private static AppConfig FromLegacyPortable(LegacyPayload payload, AppearanceSettings appearance) => new()
    {
        Version = AppConfig.CurrentVersion,
        Proxy = new()
        {
            Protocol = payload.Proxy.Protocol, Host = payload.Proxy.Host, Port = payload.Proxy.Port,
            Username = payload.Proxy.Username, ProtectedPassword = UserSecretProtector.Protect(payload.Proxy.Password)
        },
        Udp = new() { Socks5Policy = payload.Udp.Socks5Policy, HttpConnectPolicy = payload.Udp.HttpConnectPolicy },
        Dns = new() { Provider = payload.Dns.Provider, Socks5Transport = payload.Dns.Socks5Transport, CustomServers = payload.Dns.CustomServers.ToList() },
        ConnectTimeoutSeconds = payload.ConnectTimeoutSeconds,
        IdleTimeoutSeconds = payload.IdleTimeoutSeconds,
        Appearance = new() { Theme = appearance.Theme, Language = appearance.Language },
        Rules = payload.Rules.Select(rule => new RuleDefinition
        {
            Id = rule.Id, Name = "", Kind = rule.Kind, Path = rule.Path, Pattern = rule.Pattern, Enabled = rule.Enabled,
            Recursive = rule.Recursive, LastScannedUtc = rule.LastScannedUtc, ScanStatus = rule.ScanStatus,
            SkippedCount = rule.SkippedCount, ResultsOutdated = rule.ResultsOutdated,
            ResolvedTargets = rule.ResolvedTargets.Select(target => new ResolvedRuleTarget { Kind = target.Kind, Path = target.Path, Recursive = target.Recursive }).ToList()
        }).ToList()
    };

    private static void ValidatePortablePayload(PortablePayload? payload)
    {
        if (payload?.Proxy is null || payload.Udp is null || payload.Dns is null || payload.Dns.CustomServers is null ||
            payload.Rules is null || payload.Rules.Any(rule => rule is null || rule.ResolvedTargets is null))
            throw new InvalidDataException("Configuration payload is missing required fields.");
    }

    private static void ValidatePasswordlessV3Shape(ReadOnlyMemory<byte> bytes)
    {
        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;
        RequireProperties(root, "configuration envelope", "Magic", "FormatVersion", "ConfigurationVersion", "Payload", "PayloadSha256");
        var payload = root.GetProperty("Payload");
        RequireProperties(payload, "configuration payload", "Servers", "Udp", "Dns", "ConnectTimeoutSeconds", "IdleTimeoutSeconds", "Rules");
        var servers = payload.GetProperty("Servers");
        if (servers.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Servers must be an array.");
        foreach (var server in servers.EnumerateArray())
            RequireProperties(server, "portable server", "Id", "Name", "Protocol", "Host", "Port",
                "AuthenticationEnabled", "Username", "Password", "Notes");
        RequireProperties(payload.GetProperty("Udp"), "UDP settings", "Socks5Policy", "HttpConnectPolicy");
        RequireProperties(payload.GetProperty("Dns"), "DNS settings", "Provider", "Socks5Transport", "CustomServers");
        var rules = payload.GetProperty("Rules");
        if (rules.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Rules must be an array.");
        foreach (var rule in rules.EnumerateArray())
        {
            RequireProperties(rule, "portable rule", "Id", "Name", "ServerId", "Enabled", "Matchers");
            var matchers = rule.GetProperty("Matchers");
            if (matchers.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Matchers must be an array.");
            foreach (var matcher in matchers.EnumerateArray())
                RequireProperties(matcher, "portable matcher", "Id", "Type", "Value", "Recursive");
        }
    }

    private static void ValidatePasswordlessV4Shape(ReadOnlyMemory<byte> bytes)
    {
        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;
        RequireProperties(root, "configuration envelope", "Magic", "FormatVersion", "ConfigurationVersion", "Payload", "PayloadSha256");
        var payload = root.GetProperty("Payload");
        RequireProperties(payload, "configuration payload", "Servers", "Udp", "Dns", "ServerTest", "ConnectTimeoutSeconds", "IdleTimeoutSeconds", "Rules");
        var configurationVersion = root.GetProperty("ConfigurationVersion").GetInt32();
        if (configurationVersion >= 7)
        {
            RequireProperties(payload, "configuration payload", "TerminalProxy");
            RequireProperties(payload.GetProperty("TerminalProxy"), "terminal proxy settings", "Enabled", "Shells");
        }
        if (configurationVersion >= 8)
            RequireProperties(payload.GetProperty("TerminalProxy"), "terminal proxy settings", "OpenMode");
        var servers = payload.GetProperty("Servers");
        if (servers.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Servers must be an array.");
        foreach (var server in servers.EnumerateArray())
            RequireProperties(server, "portable server", "Id", "Name", "Protocol", "Host", "Port",
                "AuthenticationEnabled", "Username", "Password", "Notes");
        RequireProperties(payload.GetProperty("Udp"), "UDP settings", "Socks5Policy", "HttpConnectPolicy");
        RequireProperties(payload.GetProperty("Dns"), "DNS settings", "Provider", "Socks5Transport", "CustomServers");
        RequireProperties(payload.GetProperty("ServerTest"), "server test settings", "Host", "Port");
        var rules = payload.GetProperty("Rules");
        if (rules.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Rules must be an array.");
        foreach (var rule in rules.EnumerateArray())
        {
            RequireProperties(rule, "portable rule", "Id", "Name", "ServerId", "Enabled", "Matchers");
            var matchers = rule.GetProperty("Matchers");
            if (matchers.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Matchers must be an array.");
            foreach (var matcher in matchers.EnumerateArray())
                RequireProperties(matcher, "portable matcher", "Id", "Type", "Value", "Recursive");
        }
    }

    private static void ValidatePasswordlessV2Shape(ReadOnlyMemory<byte> bytes)
    {
        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;
        RequireProperties(root, "configuration envelope", "Magic", "FormatVersion", "ConfigurationVersion", "Payload", "PayloadSha256");
        var payload = root.GetProperty("Payload");
        RequireProperties(payload, "configuration payload", "Proxy", "Udp", "Dns", "ConnectTimeoutSeconds", "IdleTimeoutSeconds", "Rules");
        RequireProperties(payload.GetProperty("Proxy"), "proxy settings", "Protocol", "Host", "Port", "Username", "Password");
        RequireProperties(payload.GetProperty("Udp"), "UDP settings", "Socks5Policy", "HttpConnectPolicy");
        RequireProperties(payload.GetProperty("Dns"), "DNS settings", "Provider", "Socks5Transport", "CustomServers");
        var rules = payload.GetProperty("Rules");
        if (rules.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Rules must be an array.");
        foreach (var rule in rules.EnumerateArray())
        {
            RequireProperties(rule, "portable rule", "Id", "Name", "Kind", "Path", "Pattern", "Enabled", "Recursive",
                "LastScannedUtc", "ScanStatus", "SkippedCount", "ResultsOutdated", "ResolvedTargets");
            ValidateTargetArray(rule.GetProperty("ResolvedTargets"));
        }
    }

    private static void ValidateLegacyShape(ReadOnlyMemory<byte> bytes)
    {
        using var document = JsonDocument.Parse(bytes);
        var payload = document.RootElement;
        RequireProperties(payload, "legacy payload", "Version", "Proxy", "Udp", "Dns", "ConnectTimeoutSeconds", "IdleTimeoutSeconds", "Rules");
        RequireProperties(payload.GetProperty("Proxy"), "legacy proxy settings", "Protocol", "Host", "Port", "Username", "Password");
        RequireProperties(payload.GetProperty("Udp"), "legacy UDP settings", "Socks5Policy", "HttpConnectPolicy");
        RequireProperties(payload.GetProperty("Dns"), "legacy DNS settings", "Provider", "Socks5Transport", "CustomServers");
        var rules = payload.GetProperty("Rules");
        if (rules.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Legacy Rules must be an array.");
        foreach (var rule in rules.EnumerateArray())
        {
            RequireProperties(rule, "legacy portable rule", "Id", "Kind", "Path", "Pattern", "Enabled", "Recursive",
                "LastScannedUtc", "ScanStatus", "SkippedCount", "ResultsOutdated", "ResolvedTargets");
            ValidateTargetArray(rule.GetProperty("ResolvedTargets"));
        }
    }

    private static void ValidateTargetArray(JsonElement targets)
    {
        if (targets.ValueKind != JsonValueKind.Array) throw new InvalidDataException("ResolvedTargets must be an array.");
        foreach (var target in targets.EnumerateArray()) RequireProperties(target, "resolved target", "Kind", "Path", "Recursive");
    }

    private static void RequireProperties(JsonElement element, string part, params string[] properties)
    {
        if (element.ValueKind != JsonValueKind.Object) throw new InvalidDataException($"The {part} must be an object.");
        foreach (var property in properties)
            if (!element.TryGetProperty(property, out _)) throw new InvalidDataException($"The {part} is missing required field '{property}'.");
    }

    private static void ValidateLegacyPayload(LegacyPayload? payload)
    {
        if (payload?.Proxy is null || payload.Udp is null || payload.Dns is null || payload.Dns.CustomServers is null ||
            payload.Rules is null || payload.Rules.Any(rule => rule is null || rule.ResolvedTargets is null))
            throw new InvalidDataException("Legacy configuration payload is missing required fields.");
    }

    private static void ValidatePortablePayloadV3(PortablePayloadV3? payload)
    {
        if (payload?.Servers is null || payload.Udp is null || payload.Dns is null ||
            payload.Dns.CustomServers is null || payload.Rules is null ||
            payload.Rules.Any(rule => rule is null || rule.Matchers is null))
            throw new InvalidDataException("Configuration payload is missing required fields.");
    }

    private static void ValidatePortablePayloadV4(PortablePayloadV4? payload)
    {
        if (payload?.Servers is null || payload.Udp is null || payload.Dns is null ||
            payload.Dns.CustomServers is null || payload.ServerTest is null || payload.Rules is null ||
            payload.TerminalProxy is null ||
            payload.Rules.Any(rule => rule is null || rule.Matchers is null))
            throw new InvalidDataException("Configuration payload is missing required fields.");
    }

    private static void ValidatePortablePayloadV4V6(PortablePayloadV4V6? payload)
    {
        if (payload?.Servers is null || payload.Udp is null || payload.Dns is null ||
            payload.Dns.CustomServers is null || payload.ServerTest is null || payload.Rules is null ||
            payload.Rules.Any(rule => rule is null || rule.Matchers is null))
            throw new InvalidDataException("Configuration payload is missing required fields.");
    }

    private static void ValidatePortablePayloadV4V7(PortablePayloadV4V7? payload)
    {
        if (payload?.Servers is null || payload.Udp is null || payload.Dns is null ||
            payload.Dns.CustomServers is null || payload.ServerTest is null || payload.TerminalProxy is null ||
            payload.Rules is null || payload.Rules.Any(rule => rule is null || rule.Matchers is null))
            throw new InvalidDataException("Configuration payload is missing required fields.");
    }

    private static PortablePayloadV4 ToCurrentPortableV4(PortablePayloadV4V6 payload) => new(
        payload.Servers,
        payload.Udp,
        payload.Dns,
        payload.ServerTest,
        null,
        payload.ConnectTimeoutSeconds,
        payload.IdleTimeoutSeconds,
        payload.Rules);
        // ResolveTlsServerName defaults to true when reading older payloads.

    private static PortablePayloadV4 ToCurrentPortableV4(PortablePayloadV4V7 payload) => new(
        payload.Servers,
        payload.Udp,
        payload.Dns,
        payload.ServerTest,
        new PortableTerminalProxy(
            payload.TerminalProxy.Enabled,
            payload.TerminalProxy.Shells,
            TerminalOpenMode.WindowsTerminal),
        payload.ConnectTimeoutSeconds,
        payload.IdleTimeoutSeconds,
        payload.Rules);

    private static ConfigImportSummary Summarize(AppConfig candidate) => new(
        candidate.Rules.Count,
        candidate.Rules.Count(rule => rule.Enabled),
        candidate.Rules.Count(rule => ApplicationMatcherService.EffectiveMatchers(rule)
            .Any(matcher => matcher.Type == ApplicationMatcherType.Regex)),
        0,
        $"{candidate.Servers.Count} servers")
    {
        Servers = candidate.Servers.Count,
        Matchers = candidate.Rules.Sum(rule => ApplicationMatcherService.EffectiveMatchers(rule).Count)
    };

    private static byte[] Decode(string value, int length, string name)
    {
        try
        {
            var bytes = Convert.FromBase64String(value);
            if (bytes.Length != length) throw new InvalidDataException($"Encryption {name} has an invalid length.");
            return bytes;
        }
        catch (FormatException ex) { throw new InvalidDataException($"Encryption {name} is not valid base64.", ex); }
    }

    private static void RejectDuplicateProperties(ReadOnlySpan<byte> json, string part)
    {
        try
        {
            var reader = new Utf8JsonReader(json);
            CheckValue(ref reader, part);
        }
        catch (JsonException ex) { throw new InvalidDataException($"The {part} is invalid JSON.", ex); }
    }

    private static void CheckValue(ref Utf8JsonReader reader, string part)
    {
        if (!reader.Read()) throw new JsonException();
        CheckCurrent(ref reader, part);
    }

    private static void CheckCurrent(ref Utf8JsonReader reader, string part)
    {
        if (reader.TokenType == JsonTokenType.StartObject)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName) throw new JsonException();
                var name = reader.GetString()!;
                if (!names.Add(name)) throw new InvalidDataException($"The {part} contains duplicate field '{name}'.");
                if (!reader.Read()) throw new JsonException();
                CheckCurrent(ref reader, part);
            }
        }
        else if (reader.TokenType == JsonTokenType.StartArray)
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray) CheckCurrent(ref reader, part);
    }

    private enum PortableFormat { Unknown, PasswordlessV4, PasswordlessV3, PasswordlessV2, LegacyEncryptedV1 }
    private sealed record PortableEnvelopeV4(string Magic, int FormatVersion, int ConfigurationVersion, PortablePayloadV4 Payload, string PayloadSha256);
    private sealed record PortablePayloadV4(PortableServer[] Servers, PortableUdp Udp, PortableDns Dns, PortableServerTest ServerTest, PortableTerminalProxy? TerminalProxy, int ConnectTimeoutSeconds, int IdleTimeoutSeconds, PortableRuleV3[] Rules, bool ResolveTlsServerName = true);
    private sealed record PortableEnvelopeV4V6(string Magic, int FormatVersion, int ConfigurationVersion, PortablePayloadV4V6 Payload, string PayloadSha256);
    private sealed record PortablePayloadV4V6(PortableServer[] Servers, PortableUdp Udp, PortableDns Dns, PortableServerTest ServerTest, int ConnectTimeoutSeconds, int IdleTimeoutSeconds, PortableRuleV3[] Rules);
    private sealed record PortableEnvelopeV4V7(string Magic, int FormatVersion, int ConfigurationVersion, PortablePayloadV4V7 Payload, string PayloadSha256);
    private sealed record PortablePayloadV4V7(PortableServer[] Servers, PortableUdp Udp, PortableDns Dns, PortableServerTest ServerTest, PortableTerminalProxyV7 TerminalProxy, int ConnectTimeoutSeconds, int IdleTimeoutSeconds, PortableRuleV3[] Rules);
    private sealed record PortableEnvelopeV3(string Magic, int FormatVersion, int ConfigurationVersion, PortablePayloadV3 Payload, string PayloadSha256);
    private sealed record PortablePayloadV3(PortableServer[] Servers, PortableUdp Udp, PortableDns Dns, int ConnectTimeoutSeconds, int IdleTimeoutSeconds, PortableRuleV3[] Rules);
    private sealed record PortableServer(Guid Id, string Name, ProxyProtocol Protocol, string Host, int Port, bool AuthenticationEnabled, string Username, string Password, string Notes);
    private sealed record PortableRuleV3(Guid Id, string Name, Guid ServerId, bool Enabled, bool ProxyChildProcesses, PortableMatcher[] Matchers, bool AllowDirectFallback = false);
    private sealed record PortableMatcher(Guid Id, ApplicationMatcherType Type, string Value, bool Recursive, bool Enabled = true);
    private sealed record PortableServerTest(string Host, int Port);
    private sealed record PortableTerminalProxy(bool Enabled, TerminalShellKind Shells, TerminalOpenMode OpenMode);
    private sealed record PortableTerminalProxyV7(bool Enabled, TerminalShellKind Shells);
    private sealed record PortableEnvelopeV2(string Magic, int FormatVersion, int ConfigurationVersion, PortablePayload Payload, string PayloadSha256);
    private sealed record PortablePayload(PortableProxy Proxy, PortableUdp Udp, PortableDns Dns, int ConnectTimeoutSeconds, int IdleTimeoutSeconds, PortableRule[] Rules);
    private sealed record PortableProxy(ProxyProtocol Protocol, string Host, int Port, string Username, string Password);
    private sealed record PortableUdp(UdpPolicy Socks5Policy, UdpPolicy HttpConnectPolicy);
    private sealed record PortableDns(DnsProvider Provider, DnsTransport Socks5Transport, string[] CustomServers);
    private sealed record PortableRule(Guid Id, string Name, RuleKind Kind, string Path, string Pattern, bool Enabled, bool Recursive, DateTimeOffset? LastScannedUtc, RegexScanStatus ScanStatus, int SkippedCount, bool ResultsOutdated, PortableTarget[] ResolvedTargets);
    private sealed record PortableTarget(RuleKind Kind, string Path, bool Recursive);

    private sealed record LegacyEnvelope(string Magic, int Version, string Kdf, int Iterations, string Cipher, string Salt, string Nonce, string Ciphertext, string Tag);
    private sealed record LegacyPayload(int Version, PortableProxy Proxy, PortableUdp Udp, PortableDns Dns, int ConnectTimeoutSeconds, int IdleTimeoutSeconds, LegacyRule[] Rules);
    private sealed record LegacyRule(Guid Id, RuleKind Kind, string Path, string Pattern, bool Enabled, bool Recursive, DateTimeOffset? LastScannedUtc, RegexScanStatus ScanStatus, int SkippedCount, bool ResultsOutdated, PortableTarget[] ResolvedTargets);
}
