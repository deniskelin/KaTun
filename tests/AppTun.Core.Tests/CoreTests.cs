using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using AppTun.Core.Configuration;
using AppTun.Core.Driver;
using AppTun.Core.Logging;
using AppTun.Core.Rules;
using AppTun.Core.Runtime;
using Xunit;

namespace AppTun.Core.Tests;

public sealed class RuntimeReloadTests
{
    [Fact]
    public async Task ReloadAsync_SwapsRulesWithoutRestart_AndUpdatesDriverRules()
    {
        var adapter = new FakeAdapter();
        await using var runtime = new AppTunRuntime(adapter);
        var config = CreateConfig(CreateRule(@"C:\Apps\A.exe", "A.exe"));
        await runtime.StartAsync(config);
        Assert.Equal(RuntimeState.Running, runtime.State);

        var requestA = CreateTcpRequest(@"C:\Apps\A.exe");
        var requestB = CreateTcpRequest(@"C:\Apps\B.exe");
        Assert.Equal(TcpConnectAction.Redirect, runtime.OnTcpConnect(requestA).Action);
        Assert.Equal(TcpConnectAction.Direct, runtime.OnTcpConnect(requestB).Action);

        var secondRule = CreateRule(@"C:\Apps\B.exe", "B.exe");
        var updated = CreateConfig(secondRule);
        await runtime.ReloadAsync(updated);

        Assert.Equal(TcpConnectAction.Direct, runtime.OnTcpConnect(requestA).Action);
        Assert.Equal(TcpConnectAction.Redirect, runtime.OnTcpConnect(requestB).Action);
        Assert.Equal(1, adapter.StartCount);
        Assert.Equal(1, adapter.UpdateCalls);
        Assert.Equal(@"C:\Apps\B.exe", runtime.GetActiveConfigurationSnapshot()!.Rules[0].Matchers[0].Value);
    }

    [Fact]
    public async Task ReloadAsync_DisabledMatcherIsIgnored()
    {
        var adapter = new FakeAdapter();
        await using var runtime = new AppTunRuntime(adapter);
        var rule = CreateRule(@"C:\Apps\A.exe", "A.exe");
        rule.Matchers.Add(new ApplicationMatcher
        {
            Type = ApplicationMatcherType.Executable,
            Value = @"C:\Apps\B.exe",
            Enabled = true
        });
        await runtime.StartAsync(CreateConfig(rule));

        var requestB = CreateTcpRequest(@"C:\Apps\B.exe");
        Assert.Equal(TcpConnectAction.Redirect, runtime.OnTcpConnect(requestB).Action);

        rule.Matchers[1].Enabled = false;
        await runtime.ReloadAsync(CreateConfig(rule));
        Assert.Equal(TcpConnectAction.Direct, runtime.OnTcpConnect(requestB).Action);
    }

    [Fact]
    public async Task ReloadAsync_RejectsConfigWithNoEnabledRules_AndKeepsOldPolicy()
    {
        var adapter = new FakeAdapter();
        await using var runtime = new AppTunRuntime(adapter);
        var rule = CreateRule(@"C:\Apps\A.exe", "A.exe");
        await runtime.StartAsync(CreateConfig(rule));

        var disabled = CreateConfig(rule);
        disabled.Rules[0].Enabled = false;
        await Assert.ThrowsAsync<InvalidDataException>(() => runtime.ReloadAsync(disabled));

        Assert.Equal(TcpConnectAction.Redirect, runtime.OnTcpConnect(CreateTcpRequest(@"C:\Apps\A.exe")).Action);
        Assert.Equal(0, adapter.UpdateCalls);
    }

    [Fact]
    public async Task ReloadAsync_DoesNothingWhenStopped()
    {
        var adapter = new FakeAdapter();
        await using var runtime = new AppTunRuntime(adapter);
        var rule = CreateRule(@"C:\Apps\A.exe", "A.exe");
        await runtime.ReloadAsync(CreateConfig(rule));
        Assert.Equal(RuntimeState.Stopped, runtime.State);
        Assert.Equal(0, adapter.StartCount);
        Assert.Equal(0, adapter.UpdateCalls);
    }

    internal static AppConfig CreateConfig(params RuleDefinition[] rules)
    {
        var server = new ServerProfile
        {
            Name = "test-server",
            Host = "127.0.0.1",
            Port = 1080,
            Protocol = ProxyProtocol.Socks5
        };
        foreach (var rule in rules)
            rule.ServerId = server.Id;
        return new AppConfig
        {
            Servers = [server],
            Rules = [.. rules]
        };
    }

    internal static RuleDefinition CreateRule(string path, string name) => new()
    {
        Name = name,
        Enabled = true,
        Matchers =
        [
            new ApplicationMatcher
            {
                Type = ApplicationMatcherType.Executable,
                Value = path
            }
        ]
    };

    internal static TcpConnectRequest CreateTcpRequest(string path) => new(
        1,
        4242,
        path,
        new IPEndPoint(IPAddress.Loopback, 50000),
        new IPEndPoint(IPAddress.Parse("93.184.216.34"), 80));
}

public sealed class ConfigurationTests
{
    [Fact]
    public void ConfigStore_LoadsVersion8WithoutNewOptionalFields_WithSafeDefaults()
    {
        var directory = Path.Combine(Path.GetTempPath(), "katun-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "config.json");
            var serverId = Guid.NewGuid();
            var ruleId = Guid.NewGuid();
            var matcherId = Guid.NewGuid();
            var json = $$"""
            {
              "Version": 8,
              "Servers": [
                {
                  "Id": "{{serverId}}",
                  "Name": "s",
                  "Protocol": 0,
                  "Host": "127.0.0.1",
                  "Port": 1080,
                  "AuthenticationEnabled": false,
                  "Username": "",
                  "ProtectedPassword": "",
                  "Notes": ""
                }
              ],
              "Rules": [
                {
                  "Id": "{{ruleId}}",
                  "Name": "r",
                  "ServerId": "{{serverId}}",
                  "Enabled": true,
                  "ProxyChildProcesses": false,
                  "Matchers": [
                    {
                      "Id": "{{matcherId}}",
                      "Type": 0,
                      "Value": "C:\\Apps\\A.exe",
                      "Recursive": false
                    }
                  ]
                }
              ],
              "Udp": { "Socks5Policy": 0, "HttpConnectPolicy": 0 },
              "Dns": { "Provider": 0, "Socks5Transport": 0, "CustomServers": [] },
              "Appearance": { "Theme": 0, "Language": 0 },
              "ServerTest": { "Host": "example.com", "Port": 443 },
              "TerminalProxy": { "Enabled": false, "Shells": 3, "OpenMode": 1 },
              "ConnectTimeoutSeconds": 10,
              "IdleTimeoutSeconds": 120
            }
            """;
            File.WriteAllText(path, json);

            var config = new ConfigStore(path).Load();
            Assert.True(config.ResolveTlsServerName);
            Assert.False(config.Rules[0].AllowDirectFallback);
            Assert.True(config.Rules[0].Matchers[0].Enabled);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task PortableTransfer_RoundTripsNewMatcherAndRuleFlags()
    {
        var directory = Path.Combine(Path.GetTempPath(), "katun-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var config = RuntimeReloadTests.CreateConfig(RuntimeReloadTests.CreateRule(@"C:\Apps\A.exe", "A.exe"));
            config.ResolveTlsServerName = false;
            config.Rules[0].AllowDirectFallback = true;
            config.Rules[0].Matchers[0].Enabled = false;
            var path = Path.Combine(directory, "export.apptun");
            var transfer = new ConfigTransferService();
            await transfer.ExportAsync(path, config);
            var imported = (await transfer.ImportAsync(path, new AppConfig())).Configuration;
            Assert.False(imported.ResolveTlsServerName);
            Assert.True(imported.Rules[0].AllowDirectFallback);
            Assert.False(imported.Rules[0].Matchers[0].Enabled);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}

public sealed class ConnectionLogTests
{
    [Fact]
    public void ConnectionLog_UpsertsInPlace_AndWritesJsonLines()
    {
        var directory = Path.Combine(Path.GetTempPath(), "katun-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "connections.jsonl");
            var started = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var active = new ConnectionRecord(
                7, started, null, ConnectionProtocol.Tcp, 10, "A.exe", @"C:\Apps\A.exe", false,
                Guid.NewGuid(), "Rule", Guid.NewGuid(), "Server", "example.com:443", "example.com",
                0, 0, ConnectionOutcome.Active, null);
            using (var log = new ConnectionLogService(path))
            {
                log.Upsert(active);
                log.Upsert(active with
                {
                    EndedAt = started.AddSeconds(2),
                    BytesUploaded = 100,
                    BytesDownloaded = 200,
                    Outcome = ConnectionOutcome.Closed
                });
                var snapshot = log.GetSnapshot();
                Assert.Single(snapshot);
                Assert.Equal(ConnectionOutcome.Closed, snapshot[0].Outcome);
                Assert.Equal(100, snapshot[0].BytesUploaded);
            }
            var lines = File.ReadAllLines(path);
            Assert.Equal(2, lines.Length);
            using var first = JsonDocument.Parse(lines[0]);
            using var second = JsonDocument.Parse(lines[1]);
            Assert.Equal("Active", first.RootElement.GetProperty("outcome").GetString());
            Assert.Equal("Closed", second.RootElement.GetProperty("outcome").GetString());
            Assert.Equal(200, second.RootElement.GetProperty("bytesDownloaded").GetInt64());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}

public sealed class LiveEditingServiceTests
{
    [Fact]
    public async Task RuleService_SetEnabledAsync_ReloadsRunningSession()
    {
        var directory = Path.Combine(Path.GetTempPath(), "katun-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var store = new ConfigStore(Path.Combine(directory, "config.json"));
            var settings = new SettingsService(store);
            var adapter = new FakeAdapter();
            await using var runtime = new AppTunRuntime(adapter);
            var ruleA = RuntimeReloadTests.CreateRule(@"C:\Apps\A.exe", "A.exe");
            var ruleB = RuntimeReloadTests.CreateRule(@"C:\Apps\B.exe", "B.exe");
            var config = RuntimeReloadTests.CreateConfig(ruleA, ruleB);
            config.Servers[0].Name = "s";
            foreach (var rule in config.Rules) rule.ServerId = config.Servers[0].Id;
            await store.SaveAsync(config);
            await runtime.StartAsync(config);
            var rules = new RuleService(settings, runtime);

            await rules.SetEnabledAsync(ruleA.Id, false);
            Assert.Equal(
                TcpConnectAction.Direct,
                runtime.OnTcpConnect(RuntimeReloadTests.CreateTcpRequest(@"C:\Apps\A.exe")).Action);
            Assert.Equal(
                TcpConnectAction.Redirect,
                runtime.OnTcpConnect(RuntimeReloadTests.CreateTcpRequest(@"C:\Apps\B.exe")).Action);
            Assert.Single((await settings.LoadAsync()).Rules, rule => rule.Enabled);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ServerService_UpdateAsync_ReloadsRunningSession()
    {
        var directory = Path.Combine(Path.GetTempPath(), "katun-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var store = new ConfigStore(Path.Combine(directory, "config.json"));
            var settings = new SettingsService(store);
            var adapter = new FakeAdapter();
            await using var runtime = new AppTunRuntime(adapter);
            var config = RuntimeReloadTests.CreateConfig(RuntimeReloadTests.CreateRule(@"C:\Apps\A.exe", "A.exe"));
            config.Servers[0].Name = "s";
            config.Rules[0].ServerId = config.Servers[0].Id;
            await store.SaveAsync(config);
            await runtime.StartAsync(config);

            var servers = new ServerService(settings, runtime);
            var updated = config.Servers[0].DeepCopy();
            updated.Host = "127.0.0.2";
            updated.Port = 2080;
            await servers.UpdateAsync(updated);

            var active = runtime.GetActiveConfigurationSnapshot()!;
            Assert.Equal("127.0.0.2", active.Servers[0].Host);
            Assert.Equal(2080, active.Servers[0].Port);
            Assert.Equal(0, adapter.UpdateCalls);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}

public sealed class FakeAdapter : INetFilterAdapter
{
    public bool IsRunning { get; private set; }
    public string DistributionDirectory => ".";
    public int StartCount { get; private set; }
    public int UpdateCalls { get; private set; }
    public IReadOnlyList<string> ValidateDistribution() => [];
    public Task StartAsync(IEnumerable<RuleDefinition> rules, bool filterUdp, INetFilterEvents events, CancellationToken cancellationToken)
    {
        StartCount++;
        IsRunning = true;
        return Task.CompletedTask;
    }
    public Task UpdateRulesAsync(IEnumerable<RuleDefinition> rules, bool filterUdp, CancellationToken cancellationToken)
    {
        UpdateCalls++;
        return Task.CompletedTask;
    }
    public Task<DriverDeactivationResult> DeactivateAsync(CancellationToken cancellationToken)
    {
        IsRunning = false;
        return Task.FromResult(new DriverDeactivationResult(0, 0));
    }
    public Task<DriverRemovalResult> RemoveDriverAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new DriverRemovalResult("None", 0, 0, 0));
    public void PostUdpSend(ulong endpointId, IPEndPoint destination, ReadOnlySpan<byte> payload, ReadOnlySpan<byte> options = default) { }
    public void PostUdpReceive(ulong endpointId, IPEndPoint source, ReadOnlySpan<byte> payload, ReadOnlySpan<byte> options = default) { }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
