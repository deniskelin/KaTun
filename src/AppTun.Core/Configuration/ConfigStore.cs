using System.Runtime.InteropServices;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;

namespace AppTun.Core.Configuration;

public sealed class ConfigStore(string path)
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
    private readonly SemaphoreSlim _ioGate = new(1, 1);
    public string Path { get; } = path;

    public AppConfig Load()
    {
        _ioGate.Wait();
        try
        {
            if (!File.Exists(Path)) return ConfigMigration.ToCurrent(new AppConfig());
            var bytes = File.ReadAllBytes(Path);
            var version = ReadVersion(bytes);
            var config = DeserializeAndMigrate(bytes);
            if (version < AppConfig.CurrentVersion) WriteMigrated(config);
            return config;
        }
        finally { _ioGate.Release(); }
    }

    public async Task<AppConfig> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _ioGate.WaitAsync(cancellationToken);
        try
        {
            if (!File.Exists(Path)) return ConfigMigration.ToCurrent(new AppConfig());
            var bytes = await File.ReadAllBytesAsync(Path, cancellationToken);
            var version = ReadVersion(bytes);
            var config = DeserializeAndMigrate(bytes);
            if (version < AppConfig.CurrentVersion)
                await WriteMigratedAsync(config, cancellationToken);
            return config;
        }
        finally { _ioGate.Release(); }
    }

    public async Task SaveAsync(AppConfig config, CancellationToken cancellationToken = default)
    {
        var current = ConfigMigration.ToCurrent(config);
        ConfigValidator.Validate(current);
        // Never serialize a graph that the UI may still be editing while this save waits for I/O.
        var snapshot = current.DeepCopy();
        var json = JsonSerializer.SerializeToUtf8Bytes(snapshot, Options);
        await _ioGate.WaitAsync(cancellationToken);
        try
        {
            var directory = System.IO.Path.GetDirectoryName(Path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            var temp = Path + ".tmp";
            await File.WriteAllBytesAsync(temp, json, cancellationToken);
            var backup = Path + ".bak";
            if (File.Exists(Path))
            {
                try { File.Replace(temp, Path, backup, true); }
                catch (PlatformNotSupportedException)
                {
                    File.Copy(Path, backup, true);
                    File.Move(temp, Path, true);
                }
            }
            else File.Move(temp, Path);
        }
        finally { _ioGate.Release(); }
    }

    public async Task<AppConfig> UpdateAsync(
        Action<AppConfig> update,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        await _ioGate.WaitAsync(cancellationToken);
        try
        {
            AppConfig config;
            if (!File.Exists(Path))
            {
                config = ConfigMigration.ToCurrent(new AppConfig());
            }
            else
            {
                var bytes = await File.ReadAllBytesAsync(Path, cancellationToken);
                config = DeserializeAndMigrate(bytes);
            }

            update(config);
            var current = ConfigMigration.ToCurrent(config);
            // Targeted UI preference updates must remain possible while recoverable
            // rule defects are waiting for the user to edit them.
            ConfigValidator.ValidateForEditing(current);
            var snapshot = current.DeepCopy();
            var json = JsonSerializer.SerializeToUtf8Bytes(snapshot, Options);
            var directory = System.IO.Path.GetDirectoryName(Path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            var temp = Path + ".tmp";
            try
            {
                await File.WriteAllBytesAsync(temp, json, cancellationToken);
                var backup = Path + ".bak";
                if (File.Exists(Path))
                {
                    try { File.Replace(temp, Path, backup, true); }
                    catch (PlatformNotSupportedException)
                    {
                        File.Copy(Path, backup, true);
                        File.Move(temp, Path, true);
                    }
                }
                else File.Move(temp, Path);
            }
            finally
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
            return snapshot.DeepCopy();
        }
        finally { _ioGate.Release(); }
    }

    private static AppConfig DeserializeAndMigrate(byte[] json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                new[] { "Version", "Rules", "Udp", "Dns", "Appearance", "ConnectTimeoutSeconds", "IdleTimeoutSeconds" }
                    .Any(name => !document.RootElement.TryGetProperty(name, out _)))
                throw new InvalidDataException("Configuration is missing required fields.");
            if (!document.RootElement.TryGetProperty("Version", out var versionElement) || !versionElement.TryGetInt32(out var version))
                throw new InvalidDataException("Configuration version is missing.");
            if (version is < 2 or > AppConfig.CurrentVersion)
                throw new InvalidDataException($"Unsupported AppTun configuration version {version}.");
            AppConfig config;
            if (version >= 5)
            {
                if (!document.RootElement.TryGetProperty("Servers", out var servers) ||
                    servers.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException($"A version {version} configuration is missing its Servers list.");
                if (version >= 6 && !document.RootElement.TryGetProperty("ServerTest", out _))
                    throw new InvalidDataException("A version 6 configuration is missing its ServerTest settings.");
                if (version >= 7 && !document.RootElement.TryGetProperty("TerminalProxy", out _))
                    throw new InvalidDataException("A version 7 configuration is missing its TerminalProxy settings.");
                if (version >= 8 &&
                    (!document.RootElement.TryGetProperty("TerminalProxy", out var terminalProxy) ||
                     terminalProxy.ValueKind != JsonValueKind.Object ||
                     !terminalProxy.TryGetProperty("OpenMode", out _)))
                    throw new InvalidDataException("A version 8 configuration is missing its terminal open mode.");
                var rules = document.RootElement.GetProperty("Rules");
                if (rules.ValueKind != JsonValueKind.Array || rules.EnumerateArray().Any(rule =>
                        rule.ValueKind != JsonValueKind.Object ||
                        !rule.TryGetProperty("Name", out _) ||
                        !rule.TryGetProperty("ServerId", out _) ||
                        !rule.TryGetProperty("Matchers", out _)))
                    throw new InvalidDataException("A version 5 rule is missing required fields.");
                config = JsonSerializer.Deserialize<AppConfig>(json, Options)
                    ?? throw new InvalidDataException("Configuration is empty.");
            }
            else
            {
                if (!document.RootElement.TryGetProperty("Proxy", out _))
                    throw new InvalidDataException("A legacy configuration is missing its Proxy settings.");
                var legacy = JsonSerializer.Deserialize<LegacyAppConfig>(json, Options)
                    ?? throw new InvalidDataException("Configuration is empty.");
                config = new AppConfig
                {
                    Version = version,
                    Proxy = legacy.Proxy ?? new ProxySettings(),
                    Udp = legacy.Udp ?? new UdpSettings(),
                    Dns = legacy.Dns ?? new DnsSettings(),
                    Appearance = legacy.Appearance ?? new AppearanceSettings(),
                    ConnectTimeoutSeconds = legacy.ConnectTimeoutSeconds,
                    IdleTimeoutSeconds = legacy.IdleTimeoutSeconds,
                    Rules = (legacy.Rules ?? []).Select(rule => new RuleDefinition
                    {
                        Id = rule.Id,
                        Name = version < 4 ? "" : rule.Name ?? "",
                        Kind = rule.Kind,
                        Path = rule.Path ?? "",
                        Pattern = version == 2 ? "" : rule.Pattern ?? "",
                        Enabled = rule.Enabled,
                        Recursive = rule.Recursive,
                        LastScannedUtc = rule.LastScannedUtc,
                        ScanStatus = version == 2 ? RegexScanStatus.NeverScanned : rule.ScanStatus,
                        SkippedCount = rule.SkippedCount,
                        ResultsOutdated = rule.ResultsOutdated,
                        ResolvedTargets = rule.ResolvedTargets ?? []
                    }).ToList()
                };
            }
            config = ConfigMigration.ToCurrent(config);
            // Recoverable rule defects (for example a removed server, an invalid
            // regex, or repaired legacy matcher IDs) must remain editable. Strict
            // validation still runs before every save and runtime start.
            ConfigValidator.ValidateForEditing(config);
            return config;
        }
        catch (JsonException ex) { throw new InvalidDataException("Configuration JSON is invalid.", ex); }
    }

    private static int ReadVersion(byte[] json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.TryGetProperty("Version", out var version) &&
                   version.TryGetInt32(out var value)
                ? value
                : throw new InvalidDataException("Configuration version is missing.");
        }
        catch (JsonException ex) { throw new InvalidDataException("Configuration JSON is invalid.", ex); }
    }

    private void WriteMigrated(AppConfig config)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(config.DeepCopy(), Options);
        var directory = System.IO.Path.GetDirectoryName(Path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        var temp = Path + ".tmp";
        try
        {
            File.WriteAllBytes(temp, bytes);
            ReplaceWithBackup(temp);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private async Task WriteMigratedAsync(AppConfig config, CancellationToken cancellationToken)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(config.DeepCopy(), Options);
        var directory = System.IO.Path.GetDirectoryName(Path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        var temp = Path + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temp, bytes, cancellationToken);
            ReplaceWithBackup(temp);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private void ReplaceWithBackup(string temp)
    {
        var backup = Path + ".bak";
        try { File.Replace(temp, Path, backup, true); }
        catch (PlatformNotSupportedException)
        {
            File.Copy(Path, backup, true);
            File.Move(temp, Path, true);
        }
    }

    private sealed class LegacyAppConfig
    {
        public ProxySettings? Proxy { get; set; }
        public List<LegacyRule>? Rules { get; set; }
        public UdpSettings? Udp { get; set; }
        public DnsSettings? Dns { get; set; }
        public AppearanceSettings? Appearance { get; set; }
        public int ConnectTimeoutSeconds { get; set; } = 10;
        public int IdleTimeoutSeconds { get; set; } = 120;
    }

    private sealed class LegacyRule
    {
        public Guid Id { get; set; }
        public string? Name { get; set; }
        public RuleKind Kind { get; set; }
        public string? Path { get; set; }
        public string? Pattern { get; set; }
        public bool Enabled { get; set; } = true;
        public bool Recursive { get; set; } = true;
        public DateTimeOffset? LastScannedUtc { get; set; }
        public RegexScanStatus ScanStatus { get; set; }
        public int SkippedCount { get; set; }
        public bool ResultsOutdated { get; set; }
        public List<ResolvedRuleTarget>? ResolvedTargets { get; set; }
    }
}

public static class UserSecretProtector
{
    public static string Protect(string value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var input = Encoding.UTF8.GetBytes(value);
        var inputBlob = ToBlob(input);
        try
        {
            if (!CryptProtectData(ref inputBlob, "AppTun proxy password", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out var output))
                throw new InvalidOperationException("Windows could not protect the proxy password.", new System.ComponentModel.Win32Exception());
            try { return Convert.ToBase64String(ReadBlob(output)); }
            finally { LocalFree(output.Data); }
        }
        finally { CryptographicOperations.ZeroMemory(input); Marshal.FreeHGlobal(inputBlob.Data); }
    }

    public static string Unprotect(string protectedValue)
    {
        if (string.IsNullOrEmpty(protectedValue)) return "";
        var input = Convert.FromBase64String(protectedValue);
        var inputBlob = ToBlob(input);
        try
        {
            if (!CryptUnprotectData(ref inputBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out var output))
                throw new InvalidOperationException("Windows could not decrypt the proxy password for this user.", new System.ComponentModel.Win32Exception());
            try
            {
                var plaintext = ReadBlob(output);
                try { return Encoding.UTF8.GetString(plaintext); }
                finally { CryptographicOperations.ZeroMemory(plaintext); }
            }
            finally { LocalFree(output.Data); }
        }
        finally { Marshal.FreeHGlobal(inputBlob.Data); }
    }

    private static DataBlob ToBlob(byte[] data)
    {
        var pointer = Marshal.AllocHGlobal(data.Length);
        Marshal.Copy(data, 0, pointer, data.Length);
        return new DataBlob { Size = data.Length, Data = pointer };
    }
    private static byte[] ReadBlob(DataBlob blob) { var result = new byte[blob.Size]; Marshal.Copy(blob.Data, result, 0, blob.Size); return result; }
    [StructLayout(LayoutKind.Sequential)] private struct DataBlob { public int Size; public IntPtr Data; }
    [DllImport("crypt32.dll", SetLastError = true)] private static extern bool CryptProtectData(ref DataBlob input, string description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);
    [DllImport("crypt32.dll", SetLastError = true)] private static extern bool CryptUnprotectData(ref DataBlob input, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr memory);
}
