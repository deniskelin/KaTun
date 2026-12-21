using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using System.Text.RegularExpressions;
using AppTun.Core.Configuration;
using AppTun.Core.Driver;
using AppTun.Core.Logging;
using AppTun.Core.Networking;
using AppTun.Core.Rules;

namespace AppTun.Core.Runtime;

public enum RuntimeState { Stopped, Starting, Running, Stopping, CleaningDriver, Faulted }
public enum ConnectionProtocol { Tcp, Udp }
public sealed record ActiveConnectionInfo(
    long Id,
    ConnectionProtocol Protocol,
    string ProcessName,
    string ProcessPath,
    string Target,
    string RuleName,
    bool IsTerminalRule,
    DateTimeOffset StartedAt,
    string? HostName = null,
    uint ProcessId = 0,
    Guid? RuleId = null,
    Guid? ServerId = null,
    string ServerName = "");
public sealed record TrafficSnapshot(long SessionId, long UploadedBytes, long DownloadedBytes, int TcpConnections, int UdpSessions);
public sealed record RuntimeDiagnosticsSnapshot(
    long BlockedTcpConnections,
    long BlockedUdpPackets,
    long MatcherFailures,
    long ProxyFailures);
public sealed record RuntimeLogMessage(string Text, AppLogLevel Level = AppLogLevel.Information);

public sealed class AppTunRuntime(
    INetFilterAdapter adapter,
    ITerminalProcessTreeService? terminalProcesses = null,
    ConnectionLogService? connections = null) : INetFilterEvents, IAsyncDisposable
{
    private const int MaximumPendingTcpConnections = 1_024;
    private INetFilterAdapter Adapter => adapter;
    private ITerminalProcessTreeService TerminalProcesses =>
        terminalProcesses ?? NullTerminalProcessTreeService.Instance;
    private readonly ConnectionLogService? _connections = connections;
    private readonly ConcurrentDictionary<ulong, UdpContext> _udp = new();
    private readonly ConcurrentDictionary<int, Task> _tcpTasks = new();
    private readonly ConcurrentDictionary<long, TcpConnectionEntry> _activeTcpConnections = new();
    private readonly HostnameResolverCache _hostnameCache = new();
    private CancellationTokenSource? _runCts;
    private RuntimePolicy? _policy;
    private long _uploaded, _downloaded, _sessionId, _connectionId;
    private long _blockedTcpConnections, _blockedUdpPackets, _matcherFailures, _proxyFailures;
    private long _nextPacketLogTicks;
    private int _taskId, _activeTcpCount, _pendingTcpCount, _state;
    private readonly object _stopGate = new();
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private Task? _activeStop;
    private Task? _proxyRefreshTask;
    public RuntimeState State => (RuntimeState)Volatile.Read(ref _state);
    public event EventHandler<RuntimeState>? StateChanged;
    public event EventHandler? ActiveConfigurationChanged;
    public event EventHandler<RuntimeLogMessage>? Log;
    public AppConfig? GetActiveConfigurationSnapshot() =>
        Volatile.Read(ref _policy)?.Config.DeepCopy();
    private AppConfig CurrentConfig =>
        Volatile.Read(ref _policy)?.Config
        ?? throw new InvalidOperationException("The active filtering policy is unavailable.");
    public TrafficSnapshot Traffic => new(
        Interlocked.Read(ref _sessionId),
        Interlocked.Read(ref _uploaded),
        Interlocked.Read(ref _downloaded),
        Volatile.Read(ref _activeTcpCount),
        _udp.Values.Count(static context => context.ServerId is not null));
    public RuntimeDiagnosticsSnapshot Diagnostics => new(
        Interlocked.Read(ref _blockedTcpConnections),
        Interlocked.Read(ref _blockedUdpPackets),
        Interlocked.Read(ref _matcherFailures),
        Interlocked.Read(ref _proxyFailures));

    public IReadOnlyList<ActiveConnectionInfo> GetActiveConnectionsSnapshot(int maxCount = 64)
    {
        if (maxCount <= 0) return [];
        var connections = new List<ActiveConnectionInfo>(_activeTcpConnections.Count + 8);
        foreach (var entry in _activeTcpConnections.Values)
        {
            var info = entry.Info;
            if (string.IsNullOrEmpty(info.HostName) && entry.RemoteAddress is not null)
            {
                var host = _hostnameCache.ResolveCachedOrQueue(entry.RemoteAddress);
                if (!string.IsNullOrEmpty(host))
                    info = info with { HostName = host };
            }
            connections.Add(info);
        }
        foreach (var context in _udp.Values)
        {
            if (context.TryCreateActiveInfo(_hostnameCache, out var info))
                connections.Add(info);
        }

        connections.Sort(static (left, right) => right.StartedAt.CompareTo(left.StartedAt));
        if (connections.Count > maxCount)
            connections.RemoveRange(maxCount, connections.Count - maxCount);
        return connections;
    }

    public async Task StartAsync(AppConfig config, CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken);
        try
        {
            if (State is not RuntimeState.Stopped and not RuntimeState.Faulted) throw new InvalidOperationException("AppTun is already active.");
            SetState(RuntimeState.Starting);
            try
            {
                // Each session and live reload own an immutable policy graph. UI edits never
                // mutate an existing policy; they atomically replace it after validation.
                var runConfig = ConfigMigration.ToCurrent(config);
                ValidateConfig(runConfig);
                var errors = adapter.ValidateDistribution();
                if (errors.Count > 0)
                    throw new InvalidDataException(string.Join(Environment.NewLine, errors));
                var policy = CreatePolicy(runConfig);
                Interlocked.Exchange(ref _uploaded, 0); Interlocked.Exchange(ref _downloaded, 0); Interlocked.Increment(ref _sessionId);
                Interlocked.Exchange(ref _connectionId, 0); _activeTcpConnections.Clear(); _hostnameCache.Reset();
                Interlocked.Exchange(ref _blockedTcpConnections, 0); Interlocked.Exchange(ref _blockedUdpPackets, 0);
                Interlocked.Exchange(ref _matcherFailures, 0); Interlocked.Exchange(ref _proxyFailures, 0);
                Interlocked.Exchange(ref _nextPacketLogTicks, 0);
                cancellationToken.ThrowIfCancellationRequested();
                _runCts = new CancellationTokenSource();
                Volatile.Write(ref _policy, policy);
                await adapter.StartAsync(policy.DriverRules, policy.FilterUdp, this, cancellationToken);
                _proxyRefreshTask = RefreshLocalProxyEndpointsLoopAsync(_runCts.Token);
                SetState(RuntimeState.Running); WriteLog("Filtering started. Non-target, Loopback, and LAN traffic remain direct.");
                WriteLog($"Filtering session started. Session={_sessionId}, MatcherCount={policy.Matcher.Count}, ServerCount={policy.Servers.Count}", AppLogLevel.Trace);
                WriteLog(
                    $"Effective filtering policy: UdpFilter={policy.FilterUdp}, DnsProvider={runConfig.Dns.Provider}, " +
                    $"DnsTransport={runConfig.Dns.Socks5Transport}, ServerProtocols={string.Join(",", policy.Servers.Values.Select(server => server.Profile.Protocol))}",
                    AppLogLevel.Trace);
            }
            catch (Exception ex)
            {
                WriteLog("Startup failed: " + ex.Message);
                await StopCoreAsync(CancellationToken.None, true, false);
                SetState(RuntimeState.Faulted);
                throw;
            }
        }
        finally { _lifecycleGate.Release(); }
    }

    public async Task ReloadAsync(AppConfig config, CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken);
        try
        {
            if (State is not RuntimeState.Running) return;
            var runConfig = ConfigMigration.ToCurrent(config);
            ValidateConfig(runConfig);
            var current = Volatile.Read(ref _policy)
                ?? throw new InvalidOperationException("Active filtering policy is unavailable.");
            var next = CreatePolicy(runConfig);
            var driverChanged = current.FilterUdp != next.FilterUdp ||
                                !DriverRulesEquivalent(current.DriverRules, next.DriverRules);
            if (driverChanged)
                await adapter.UpdateRulesAsync(next.DriverRules, next.FilterUdp, cancellationToken);
            Volatile.Write(ref _policy, next);
            WriteLog(
                $"Active configuration reloaded without restarting filtering. MatcherCount={next.Matcher.Count}, " +
                $"ServerCount={next.Servers.Count}, DriverRulesUpdated={driverChanged}",
                AppLogLevel.Information);
            ActiveConfigurationChanged?.Invoke(this, EventArgs.Empty);
        }
        finally { _lifecycleGate.Release(); }
    }

    private static bool DriverRulesEquivalent(
        IReadOnlyList<RuleDefinition> left,
        IReadOnlyList<RuleDefinition> right)
    {
        if (left.Count != right.Count) return false;
        for (var index = 0; index < left.Count; index++)
        {
            var a = left[index];
            var b = right[index];
            if (a.Kind != b.Kind || a.Enabled != b.Enabled ||
                !string.Equals(a.Path, b.Path, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    private static RuntimePolicy CreatePolicy(AppConfig runConfig)
    {
        var matcher = new ApplicationMatcherService(runConfig.Rules);
        var processFamilyMatcher = new ProcessFamilyMatcher(matcher);
        var usedServerIds = runConfig.TerminalProxy.Enabled
            ? runConfig.Servers.Select(server => server.Id).ToHashSet()
            : runConfig.Rules.Where(rule => rule.Enabled).Select(rule => rule.ServerId).ToHashSet();
        var servers = runConfig.Servers
            .Where(server => usedServerIds.Contains(server.Id))
            .ToDictionary(
                server => server.Id,
                server => new RuntimeServer(
                    server.DeepCopy(),
                    UserSecretProtector.Unprotect(server.ProtectedPassword)));
        var dnsAddresses = DnsProviderCatalog.Resolve(runConfig.Dns);
        var dnsV4 = dnsAddresses.Where(x => x.AddressFamily == AddressFamily.InterNetwork)
            .Select(x => new IPEndPoint(x, 53)).ToArray();
        var dnsV6 = dnsAddresses.Where(x => x.AddressFamily == AddressFamily.InterNetworkV6)
            .Select(x => new IPEndPoint(x, 53)).ToArray();
        IReadOnlyList<RuleDefinition> driverRules = runConfig.TerminalProxy.Enabled
            ? new[]
            {
                new RuleDefinition
                {
                    Kind = RuleKind.Executable,
                    Path = RuleMaterializer.AllProcessesWildcard,
                    Enabled = true
                }
            }
            : RuleMaterializer.Materialize(runConfig.Rules);
        var filterUdp = servers.Values.Any(server =>
                            EffectiveUdpPolicy(server.Profile, runConfig) != UdpPolicy.Direct ||
                            server.Profile.Protocol == ProxyProtocol.Socks5 &&
                            runConfig.Dns.Socks5Transport == DnsTransport.Socks5) ||
                        runConfig.Dns.Provider != DnsProvider.System;
        var secrets = servers.Values
            .Select(server => server.Password)
            .Where(password => !string.IsNullOrEmpty(password))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var policy = new RuntimePolicy
        {
            Config = runConfig,
            Matcher = matcher,
            ProcessFamilyMatcher = processFamilyMatcher,
            Servers = servers,
            DnsV4 = dnsV4,
            DnsV6 = dnsV6,
            DriverRules = driverRules,
            FilterUdp = filterUdp,
            Secrets = secrets
        };
        var initialEndpoints = new HashSet<IPEndPoint>(LocalProxyEndpointCatalog.Discover(runConfig.Servers));
        initialEndpoints.UnionWith(LocalProxyEndpointCatalog.DiscoverPacEndpoints());
        policy.UpdateLocalProxyEndpoints(initialEndpoints);
        return policy;
    }

    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        lock (_stopGate)
        {
            if (State == RuntimeState.Stopped) return Task.CompletedTask;
            if (_activeStop is not null) return cancellationToken.CanBeCanceled ? _activeStop.WaitAsync(cancellationToken) : _activeStop;
            var operation = StopOperationAsync(cancellationToken); _activeStop = operation;
            _ = operation.ContinueWith(_ => { lock (_stopGate) if (ReferenceEquals(_activeStop, operation)) _activeStop = null; }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return operation;
        }
    }

    private DateTimeOffset _lastPacFetchUtc = DateTimeOffset.MinValue;
    private IReadOnlySet<IPEndPoint> _cachedPacEndpoints = new HashSet<IPEndPoint>();

    private async Task RefreshLocalProxyEndpointsLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
            while (!cancellationToken.IsCancellationRequested)
            {
                await RefreshLocalProxyEndpointsOnceAsync(cancellationToken).ConfigureAwait(false);
                if (!await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false)) break;
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task RefreshLocalProxyEndpointsOnceAsync(CancellationToken cancellationToken)
    {
        var policy = Volatile.Read(ref _policy);
        if (policy is null) return;
        IReadOnlySet<IPEndPoint> discovered;
        try
        {
            var merged = new HashSet<IPEndPoint>(LocalProxyEndpointCatalog.Discover(policy.Config.Servers));
            merged.UnionWith(LocalProxyEndpointCatalog.DiscoverPacEndpoints());
            if (DateTimeOffset.UtcNow - _lastPacFetchUtc >= TimeSpan.FromSeconds(60))
            {
                _lastPacFetchUtc = DateTimeOffset.UtcNow;
                _cachedPacEndpoints = await LocalProxyEndpointCatalog
                    .DiscoverPacEndpointsAsync(cancellationToken).ConfigureAwait(false);
            }
            merged.UnionWith(_cachedPacEndpoints);
            discovered = merged;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { return; }
        var current = policy.LocalProxyEndpoints;
        if (current.Count == discovered.Count && current.SetEquals(discovered)) return;
        policy.UpdateLocalProxyEndpoints(discovered);
        WriteLog($"Local proxy endpoint catalog refreshed ({discovered.Count} endpoints).", AppLogLevel.Trace);
    }

    private async Task StopOperationAsync(CancellationToken cancellationToken)
    {
        await _lifecycleGate.WaitAsync(cancellationToken);
        try
        {
            if (State == RuntimeState.Stopped) return;
            SetState(RuntimeState.Stopping);
            var cleanupConfirmed = await StopCoreAsync(cancellationToken, true, true);
            if (cleanupConfirmed) { SetState(RuntimeState.Stopped); WriteLog("Filtering stopped; driver rules, callbacks, and the temporary driver service were removed."); }
            else { SetState(RuntimeState.Faulted); WriteLog("Filtering stopped through driver disconnect, but complete driver cleanup could not be confirmed."); }
        }
        finally { _lifecycleGate.Release(); }
    }

    private async Task<bool> StopCoreAsync(CancellationToken cancellationToken, bool stopAdapter, bool reportProgress)
    {
        var stopwatch = Stopwatch.StartNew();
        var cleanupConfirmed = true;
        if (stopAdapter || adapter.IsRunning)
        {
            try
            {
                var result = await adapter.DeactivateAsync(cancellationToken);
                WriteLog($"Native filtering deactivated in {stopwatch.ElapsedMilliseconds} ms (delete rules {result.DeleteRulesMilliseconds} ms, nf_free {result.NativeFreeMilliseconds} ms). Traffic is no longer intercepted.");
            }
            catch (Exception ex) { cleanupConfirmed = false; WriteLog("Driver deactivation error: " + ex.Message); }
        }
        stopwatch.Restart();
        try { _runCts?.Cancel(); }
        catch (Exception ex) { cleanupConfirmed = false; WriteLog("Session cancellation error: " + ex.Message); }
        var proxyRefreshTask = _proxyRefreshTask;
        _proxyRefreshTask = null;
        if (proxyRefreshTask is not null)
        {
            try { await proxyRefreshTask.WaitAsync(TimeSpan.FromSeconds(2), CancellationToken.None); }
            catch (TimeoutException) { }
            catch (OperationCanceledException) { }
        }
        var udpContexts = _udp.Values.ToArray();
        _udp.Clear();
        WriteLog($"Session teardown completed. TCP tasks={_tcpTasks.Count}, UDP contexts={udpContexts.Length}", AppLogLevel.Trace);
        try { await Task.WhenAll(udpContexts.Select(context => context.DisposeAsync().AsTask())); }
        catch (Exception ex) { cleanupConfirmed = false; WriteLog("UDP session cleanup error: " + ex.Message); }
        var tasks = _tcpTasks.Values.ToArray();
        var sessionTasksCompleted = true;
        try { await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5), cancellationToken); }
        catch (Exception ex)
        {
            sessionTasksCompleted = false;
            cleanupConfirmed = false;
            WriteLog("TCP/listener task cleanup error: " + ex.Message);
        }
        _tcpTasks.Clear(); _activeTcpConnections.Clear(); _hostnameCache.Reset(); Interlocked.Exchange(ref _activeTcpCount, 0); Interlocked.Exchange(ref _pendingTcpCount, 0); _runCts?.Dispose(); _runCts = null;
        if (sessionTasksCompleted) Volatile.Write(ref _policy, null);
        WriteLog($"TCP/UDP sessions and listeners closed in {stopwatch.ElapsedMilliseconds} ms.");
        if (stopAdapter)
        {
            if (reportProgress) SetState(RuntimeState.CleaningDriver);
            stopwatch.Restart();
            try
            {
                var result = await adapter.RemoveDriverAsync(CancellationToken.None);
                WriteLog($"Driver service removed via {result.Method} in {stopwatch.ElapsedMilliseconds} ms (service stop {result.ServiceStopMilliseconds} ms, unregister {result.UnregisterMilliseconds} ms, disappearance wait {result.ServiceDisappearanceMilliseconds} ms).");
            }
            catch (Exception ex) { cleanupConfirmed = false; WriteLog("Driver service removal error: " + ex.Message); }
        }
        return cleanupConfirmed;
    }

    public TcpConnectDecision OnTcpConnect(TcpConnectRequest request)
    {
        if (State is not RuntimeState.Starting and not RuntimeState.Running ||
            request.ProcessId == Environment.ProcessId)
            return TcpConnectDecision.Direct;
        var policy = Volatile.Read(ref _policy);
        if (policy is null)
        {
            Interlocked.Increment(ref _blockedTcpConnections);
            return TcpConnectDecision.Block;
        }
        Guid serverId;
        string ruleName;
        bool isTerminalRule;
        Guid? ruleId;
        var allowDirectFallback = false;
        if (policy.Config.TerminalProxy.Enabled &&
            TerminalProcesses.TryGetServerId(request.ProcessId, out var terminalServerId))
        {
            serverId = terminalServerId;
            ruleName = string.Empty;
            isTerminalRule = true;
            ruleId = TerminalProxySettings.SystemRuleId;
        }
        else
        {
            RuleMatch match;
            try
            {
                if (!policy.Matcher.TryMatch(request.ProcessPath, out match) &&
                    !policy.ProcessFamilyMatcher.TryMatch(request.ProcessId, out match))
                    return TcpConnectDecision.Direct;
            }
            catch (RegexMatchTimeoutException ex)
            {
                Interlocked.Increment(ref _matcherFailures);
                Interlocked.Increment(ref _blockedTcpConnections);
                RecordBlockedTcp(policy, request, null, string.Empty, false, null, "Matcher timed out");
                WriteLog($"TCP matcher timed out; connection blocked: {ex.Message}", AppLogLevel.Warning);
                return TcpConnectDecision.Block;
            }
            serverId = match.ServerId;
            ruleName = match.RuleName;
            isTerminalRule = false;
            ruleId = match.RuleId;
            allowDirectFallback = match.AllowDirectFallback;
        }
        var isLocalProxyIngress = policy.LocalProxyEndpoints.Contains(request.Remote);
        if (NetworkUtilities.IsLoopbackOrLan(request.Remote.Address) && !isLocalProxyIngress)
            return TcpConnectDecision.Direct;
        if (!policy.Servers.ContainsKey(serverId))
        {
            Interlocked.Increment(ref _blockedTcpConnections);
            RecordBlockedTcp(policy, request, ruleId, ruleName, isTerminalRule, serverId, "Selected server is unavailable");
            return TcpConnectDecision.Block;
        }
        if (isLocalProxyIngress && LocalProxyEndpointCatalog.IsServerEndpoint(policy.Servers[serverId].Profile, request.Remote))
        {
            WriteLog($"TCP {request.Remote.Address}:{request.Remote.Port} kept direct because it is the selected local proxy endpoint for process {Path.GetFileName(request.ProcessPath)}", AppLogLevel.Trace);
            return TcpConnectDecision.Direct;
        }
        if (Interlocked.Increment(ref _pendingTcpCount) > MaximumPendingTcpConnections)
        {
            Interlocked.Decrement(ref _pendingTcpCount);
            Interlocked.Increment(ref _blockedTcpConnections);
            RecordBlockedTcp(policy, request, ruleId, ruleName, isTerminalRule, serverId, "TCP redirect capacity is exhausted");
            WriteLog("TCP redirect capacity is exhausted; matched connection blocked.", AppLogLevel.Warning);
            return TcpConnectDecision.Block;
        }

        TcpListener? listener = null;
        try
        {
            var listenAddress = request.Remote.AddressFamily == AddressFamily.InterNetwork
                ? IPAddress.Loopback
                : request.Remote.AddressFamily == AddressFamily.InterNetworkV6
                    ? IPAddress.IPv6Loopback
                    : throw new InvalidDataException("The TCP destination address family is unsupported.");
            listener = new TcpListener(listenAddress, 0);
            if (listenAddress.AddressFamily == AddressFamily.InterNetworkV6)
                listener.Server.SetSocketOption(SocketOptionLevel.IPv6, SocketOptionName.IPv6Only, true);
            listener.Start(1);
            var destination = (IPEndPoint)listener.LocalEndpoint;
            var processPath = request.ProcessPath ?? string.Empty;
            var processName = GetProcessDisplayName(processPath, request.ProcessId);
            var pending = new PendingDestination(
                request.Remote,
                request.ProcessId,
                serverId,
                ruleId,
                isLocalProxyIngress,
                processName,
                processPath,
                ruleName,
                isTerminalRule,
                allowDirectFallback,
                ResolveServerName(policy, serverId));
            var id = Interlocked.Increment(ref _taskId);
            var task = AcceptRedirectedTcpAsync(listener, pending, _runCts!.Token);
            _tcpTasks[id] = task;
            _ = task.ContinueWith(completed =>
            {
                _tcpTasks.TryRemove(id, out _);
                Interlocked.Decrement(ref _pendingTcpCount);
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return TcpConnectDecision.RedirectTo(destination);
        }
        catch (Exception ex)
        {
            try { listener?.Stop(); } catch { }
            Interlocked.Decrement(ref _pendingTcpCount);
            Interlocked.Increment(ref _blockedTcpConnections);
            RecordBlockedTcp(policy, request, ruleId, ruleName, isTerminalRule, serverId, ex.Message);
            WriteLog($"TCP redirect preparation failed; matched connection blocked: {ex.Message}", AppLogLevel.Warning);
            return TcpConnectDecision.Block;
        }
    }

    private void RecordBlockedTcp(
        RuntimePolicy policy,
        TcpConnectRequest request,
        Guid? ruleId,
        string ruleName,
        bool isTerminalRule,
        Guid? serverId,
        string reason)
    {
        if (_connections is null) return;
        var processPath = request.ProcessPath ?? string.Empty;
        var now = DateTimeOffset.UtcNow;
        _connections.Upsert(new ConnectionRecord(
            Interlocked.Increment(ref _connectionId),
            now,
            now,
            ConnectionProtocol.Tcp,
            request.ProcessId,
            GetProcessDisplayName(processPath, request.ProcessId),
            processPath,
            isTerminalRule,
            ruleId,
            ruleName,
            serverId,
            ResolveServerName(policy, serverId),
            FormatEndpoint(request.Remote),
            null,
            0,
            0,
            ConnectionOutcome.Blocked,
            reason));
    }

    private static string ResolveServerName(RuntimePolicy policy, Guid? serverId) =>
        serverId is { } id && policy.Servers.TryGetValue(id, out var server) ? server.Profile.Name : "";

    public void OnUdpCreated(UdpSocketInfo socket)
    {
        Guid? serverId = null;
        Guid? ruleId = null;
        var failClosed = false;
        var allowDirectFallback = false;
        var ruleName = string.Empty;
        var isTerminalRule = false;
        var policy = Volatile.Read(ref _policy);
        if (socket.ProcessId != Environment.ProcessId && policy is not null)
        {
            if (policy.Config.TerminalProxy.Enabled &&
                TerminalProcesses.TryGetServerId(socket.ProcessId, out var terminalServerId))
            {
                ruleId = TerminalProxySettings.SystemRuleId;
                if (policy.Servers.ContainsKey(terminalServerId))
                {
                    serverId = terminalServerId;
                    isTerminalRule = true;
                }
                else failClosed = true;
            }
            else
            {
                try
                {
                    if (policy.Matcher.TryMatch(socket.ProcessPath, out var match) ||
                        policy.ProcessFamilyMatcher.TryMatch(socket.ProcessId, out match))
                    {
                        if (policy.Servers.ContainsKey(match.ServerId))
                        {
                            serverId = match.ServerId;
                            ruleName = match.RuleName;
                            ruleId = match.RuleId;
                            allowDirectFallback = match.AllowDirectFallback;
                        }
                        else failClosed = true;
                    }
                }
                catch (RegexMatchTimeoutException ex)
                {
                    failClosed = true;
                    Interlocked.Increment(ref _matcherFailures);
                    WriteLog($"UDP matcher timed out; endpoint {socket.EndpointId} remains blocked: {ex.Message}", AppLogLevel.Warning);
                }
            }
        }
        var processPath = socket.ProcessPath ?? string.Empty;
        var processName = GetProcessDisplayName(processPath, socket.ProcessId);
        var connectionId = serverId is not null ? Interlocked.Increment(ref _connectionId) : 0;
        var replacement = new UdpContext(
            socket,
            this,
            serverId,
            ruleId,
            failClosed,
            connectionId,
            socket.ProcessId,
            processName,
            processPath,
            ruleName,
            isTerminalRule,
            allowDirectFallback,
            policy is null ? "" : ResolveServerName(policy, serverId),
            _connections);
        if (_udp.TryGetValue(socket.EndpointId, out var previous)) _ = previous.DisposeAsync();
        _udp[socket.EndpointId] = replacement;
    }
    public void OnUdpClosed(ulong endpointId)
    {
        if (_udp.TryRemove(endpointId, out var context))
        {
            _ = context.DisposeAsync();
        }
    }
    public void OnUdpPacket(UdpPacket packet)
    {
        if (!_udp.TryGetValue(packet.EndpointId, out var context))
        {
            Interlocked.Increment(ref _blockedUdpPackets);
            if (TryBeginPacketLog()) WriteLog($"UDP packet for unknown endpoint {packet.EndpointId} was blocked.", AppLogLevel.Warning);
            return;
        }
        if (context.FailClosed)
        {
            Interlocked.Increment(ref _blockedUdpPackets);
            return;
        }
        if (context.ServerId is null) { PostDirect(packet); return; }
        var policy = Volatile.Read(ref _policy);
        if (policy is null)
        {
            Interlocked.Increment(ref _blockedUdpPackets);
            return;
        }
        var isDns = packet.Remote.Port == 53;
        if (isDns) { HandleDnsPacket(context, packet, policy); return; }
        if (NetworkUtilities.IsLoopbackOrLan(packet.Remote.Address)) { PostDirect(packet); return; }
        var server = GetServer(policy, context.ServerId.Value);
        var udpPolicy = EffectiveUdpPolicy(server.Profile, policy.Config);
        if (!packet.Outbound)
        {
            if (udpPolicy == UdpPolicy.Direct || (context.ProxyFailed && context.AllowDirectFallback))
                PostDirect(packet);
            else
            {
                Interlocked.Increment(ref _blockedUdpPackets);
                if (TryBeginPacketLog()) WriteLog($"Direct UDP receive blocked by configured policy for endpoint {packet.EndpointId}.");
            }
            return;
        }
        var proxy = server.Profile.Protocol == ProxyProtocol.Socks5 && udpPolicy == UdpPolicy.Proxy;
        if (proxy)
        {
            context.UpdateTarget(packet.Remote);
            if (!context.TryQueue(packet))
            {
                if (context.ProxyFailed && context.AllowDirectFallback)
                {
                    PostDirect(packet);
                    context.MarkDirectFallback();
                    return;
                }
                Interlocked.Increment(ref _blockedUdpPackets);
                if (TryBeginPacketLog()) WriteLog($"UDP endpoint {packet.EndpointId} queue is full; datagram blocked.");
            }
            return;
        }
        if (udpPolicy == UdpPolicy.Direct) PostDirect(packet);
        else
        {
            Interlocked.Increment(ref _blockedUdpPackets);
            if (TryBeginPacketLog()) WriteLog($"UDP blocked by configured policy for endpoint {packet.EndpointId}.");
        }
    }

    private static UdpPolicy EffectiveUdpPolicy(ServerProfile server, AppConfig config) =>
        server.Protocol == ProxyProtocol.Socks5
            ? config.Udp.Socks5Policy
            : config.Udp.HttpConnectPolicy;

    private void HandleDnsPacket(UdpContext context, UdpPacket packet, RuntimePolicy policy)
    {
        var dns = policy.Config.Dns;
        var server = GetServer(policy, context.ServerId!.Value);
        var viaSocks = server.Profile.Protocol == ProxyProtocol.Socks5 &&
                       dns.Socks5Transport == DnsTransport.Socks5;
        var proxyFallback = context.ProxyFailed && context.AllowDirectFallback;
        if (dns.Provider == DnsProvider.System)
        {
            if (!viaSocks || proxyFallback)
            {
                if (!packet.Outbound) _hostnameCache.RecordDnsResponse(packet.Payload);
                PostDirect(packet);
                return;
            }
            if (!packet.Outbound)
            {
                Interlocked.Increment(ref _blockedUdpPackets);
                if (TryBeginPacketLog()) WriteLog($"Direct DNS receive blocked for endpoint {packet.EndpointId}; DNS is configured through SOCKS5.");
                return;
            }
            context.UpdateTarget(packet.Remote);
            if (!context.TryQueue(packet))
            {
                if (proxyFallback)
                {
                    PostDirect(packet);
                    context.MarkDirectFallback();
                    return;
                }
                Interlocked.Increment(ref _blockedUdpPackets);
                if (TryBeginPacketLog()) WriteLog($"DNS endpoint {packet.EndpointId} queue is full; datagram blocked.");
            }
            return;
        }

        if (!packet.Outbound)
        {
            if (context.TryResolveDns(packet.Payload, packet.Remote, out var original))
            {
                _hostnameCache.RecordDnsResponse(packet.Payload);
                PostDirect(packet with { Remote = original });
            }
            else
            {
                Interlocked.Increment(ref _blockedUdpPackets);
                if (TryBeginPacketLog()) WriteLog($"Unmatched DNS response from {packet.Remote} was blocked for endpoint {packet.EndpointId}.");
            }
            return;
        }

        try
        {
            var upstream = SelectDnsEndpoint(policy, packet.Remote.AddressFamily, context.NextDnsSequence(), dns.Provider);
            if (!context.TrackDns(packet.Payload, upstream, packet.Remote))
            {
                Interlocked.Increment(ref _blockedUdpPackets);
                if (TryBeginPacketLog()) WriteLog($"Malformed DNS query was blocked for endpoint {packet.EndpointId}.");
                return;
            }
            var rewritten = packet with { Remote = upstream };
            context.UpdateTarget(upstream);
            if (viaSocks)
            {
                if (!context.TryQueue(rewritten))
                {
                    if (proxyFallback)
                    {
                        PostDirect(rewritten);
                        context.MarkDirectFallback();
                        return;
                    }
                    Interlocked.Increment(ref _blockedUdpPackets);
                    if (TryBeginPacketLog()) WriteLog($"DNS endpoint {packet.EndpointId} queue is full; datagram blocked.");
                }
            }
            else PostDirect(rewritten);
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException)
        {
            Interlocked.Increment(ref _blockedUdpPackets);
            if (TryBeginPacketLog()) WriteLog($"DNS query blocked: {ex.Message}");
        }
    }

    private static IPEndPoint SelectDnsEndpoint(RuntimePolicy policy, AddressFamily family, int sequence, DnsProvider provider)
    {
        var endpoints = family == AddressFamily.InterNetwork ? policy.DnsV4 : policy.DnsV6;
        if (endpoints.Length == 0) throw new InvalidOperationException($"{provider} has no configured {family} DNS server.");
        return endpoints[(int)((uint)sequence % (uint)endpoints.Length)];
    }

    private void PostDirect(UdpPacket packet)
    {
        if (packet.Outbound) adapter.PostUdpSend(packet.EndpointId, packet.Remote, packet.Payload, packet.Options ?? []);
        else adapter.PostUdpReceive(packet.EndpointId, packet.Remote, packet.Payload, packet.Options ?? []);
    }

    private async Task AcceptRedirectedTcpAsync(
        TcpListener listener,
        PendingDestination pending,
        CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(
                Volatile.Read(ref _policy)?.Config.ConnectTimeoutSeconds ?? 10));
            using var client = await listener.AcceptTcpClientAsync(timeout.Token);
            Interlocked.Increment(ref _activeTcpCount);
            try
            {
                await HandleTcpAsync(client, pending, cancellationToken);
            }
            finally
            {
                Interlocked.Decrement(ref _activeTcpCount);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (OperationCanceledException)
        {
            RecordBlockedPending(pending, "Redirected connection did not arrive before the timeout");
            WriteLog($"TCP redirected connection to {pending.Destination} did not arrive before the timeout.", AppLogLevel.Warning);
        }
        catch (Exception ex) when (ex is ObjectDisposedException or SocketException && cancellationToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            RecordBlockedPending(pending, ex.Message);
            WriteLog($"TCP isolated listener failed; matched connection remained blocked: {ex.Message}", AppLogLevel.Warning);
        }
        finally
        {
            try { listener.Stop(); } catch { }
        }
    }

    private void RecordBlockedPending(PendingDestination pending, string reason)
    {
        if (_connections is null) return;
        var now = DateTimeOffset.UtcNow;
        _connections.Upsert(new ConnectionRecord(
            Interlocked.Increment(ref _connectionId),
            now,
            now,
            ConnectionProtocol.Tcp,
            pending.ProcessId,
            pending.ProcessName,
            pending.ProcessPath,
            pending.IsTerminalRule,
            pending.RuleId,
            pending.RuleName,
            pending.ServerId,
            pending.ServerName,
            FormatEndpoint(pending.Destination),
            null,
            0,
            0,
            ConnectionOutcome.Blocked,
            reason));
    }

    private async Task HandleTcpAsync(
        TcpClient client,
        PendingDestination pending,
        CancellationToken cancellationToken)
    {
        if (pending.IsLocalProxyIngress)
        {
            await HandleLocalProxyTcpAsync(client, pending, cancellationToken);
            return;
        }

        var policy = Volatile.Read(ref _policy);
        if (policy is null) return;
        var config = policy.Config;
        var destination = pending.Destination;
        var destinationAddress = destination.Address.ToString();
        var upstreamHost = destinationAddress;
        byte[] clientPrefix = [];
        ActiveConnectionInfo? info = null;
        long uploaded = 0, downloaded = 0;
        var outcome = ConnectionOutcome.Closed;
        string? error = null;
        try
        {
            if (IsTlsPort(destination.Port) && config.ResolveTlsServerName)
            {
                // The application has already resolved the destination to an IP, which may be
                // stale or poisoned. The TLS ClientHello carries the intended host name, so use
                // it for the upstream handshake and keep the read bytes for replay.
                var hello = await TlsClientHelloReader.ReadAsync(
                    client.GetStream(),
                    TlsClientHelloReader.DefaultMaximumBytes,
                    TlsClientHelloReader.DefaultTimeout,
                    cancellationToken);
                clientPrefix = hello.Prefix;
                if (hello.ServerName is { Length: > 0 } serverName)
                    upstreamHost = serverName;
            }

            var target = upstreamHost == destinationAddress ? FormatEndpoint(destination) : $"{upstreamHost}:{destination.Port}";
            (var connectionId, info) = RegisterTcpConnection(
                pending,
                target,
                destination.Address,
                upstreamHost == destinationAddress ? null : upstreamHost);
            RecordConnection(info, ConnectionOutcome.Active);
            try
            {
                var server = GetServer(policy, pending.ServerId);
                var connector = new ProxyConnector(
                    server.Profile.ToProxySettings(),
                    server.Password,
                    TimeSpan.FromSeconds(config.ConnectTimeoutSeconds));
                TcpClient? upstream;
                try
                {
                    upstream = await connector.ConnectAsync(upstreamHost, destination.Port, cancellationToken);
                }
                catch (Exception ex) when (pending.AllowDirectFallback &&
                                           !cancellationToken.IsCancellationRequested &&
                                           IsProxyFailure(ex))
                {
                    Interlocked.Increment(ref _proxyFailures);
                    WriteLog(
                        $"Proxy connection to {destination} failed; rule allows direct fallback: {ex.Message}",
                        AppLogLevel.Warning);
                    outcome = ConnectionOutcome.DirectFallback;
                    error = $"Proxy failed: {ex.Message}";
                    var direct = new TcpClient(destination.AddressFamily);
                    try
                    {
                        await direct.ConnectAsync(destination.Address, destination.Port, cancellationToken);
                    }
                    catch
                    {
                        direct.Dispose();
                        throw;
                    }
                    upstream = direct;
                    info = info with { Target = FormatEndpoint(destination), HostName = null };
                    if (_activeTcpConnections.TryGetValue(connectionId, out _))
                        _activeTcpConnections[connectionId] = new TcpConnectionEntry(info, destination.Address);
                    RecordConnection(info, ConnectionOutcome.DirectFallback, error: error);
                }
                using (upstream)
                {
                    if (clientPrefix.Length > 0)
                    {
                        await upstream.GetStream().WriteAsync(clientPrefix, cancellationToken);
                        Interlocked.Add(ref _uploaded, clientPrefix.Length);
                        Interlocked.Add(ref uploaded, clientPrefix.Length);
                    }
                    await DuplexPump.RunAsync(
                        client,
                        upstream,
                        (up, down) =>
                        {
                            Interlocked.Add(ref _uploaded, up);
                            Interlocked.Add(ref _downloaded, down);
                            Interlocked.Add(ref uploaded, up);
                            Interlocked.Add(ref downloaded, down);
                        },
                        TimeSpan.FromSeconds(config.IdleTimeoutSeconds),
                        cancellationToken);
                }
            }
            finally
            {
                _activeTcpConnections.TryRemove(connectionId, out _);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex) when (IsProxyFailure(ex))
        {
            Interlocked.Increment(ref _proxyFailures);
            outcome = ConnectionOutcome.Failed;
            error = ex.Message;
            WriteLog($"TCP proxy connection to {destination} closed: {ex.Message}");
        }
        finally
        {
            if (info is not null)
                RecordConnection(
                    info,
                    outcome,
                    uploaded: Interlocked.Read(ref uploaded),
                    downloaded: Interlocked.Read(ref downloaded),
                    error: error);
        }
    }

    private static bool IsTlsPort(int port) => port is 443 or 8443;

    private static bool IsProxyFailure(Exception ex) =>
        ex is IOException or SocketException or HttpRequestException or UnauthorizedAccessException
            or NotSupportedException or OperationCanceledException or InvalidOperationException;

    private async Task HandleLocalProxyTcpAsync(
        TcpClient client,
        PendingDestination pending,
        CancellationToken cancellationToken)
    {
        var policy = Volatile.Read(ref _policy);
        if (policy is null) return;
        var config = policy.Config;
        (var connectionId, var info) = RegisterTcpConnection(pending, FormatEndpoint(pending.Destination), remoteAddress: null);
        long uploaded = 0, downloaded = 0;
        var outcome = ConnectionOutcome.Closed;
        string? error = null;
        try
        {
            var server = GetServer(policy, pending.ServerId);
            var connector = new ProxyConnector(
                server.Profile.ToProxySettings(),
                server.Password,
                TimeSpan.FromSeconds(config.ConnectTimeoutSeconds));
            var relay = await LocalProxyRelay.EstablishAsync(client, connector, cancellationToken);
            var relayAddress = IPAddress.TryParse(relay.Host, out var parsedIp) ? parsedIp : null;
            var hostName = relayAddress is not null ? _hostnameCache.ResolveCachedOrQueue(relayAddress) : null;
            info = info with { Target = $"{relay.Host}:{relay.Port}", HostName = hostName };
            if (_activeTcpConnections.TryGetValue(connectionId, out var current))
                _activeTcpConnections[connectionId] = new TcpConnectionEntry(info, relayAddress);
            RecordConnection(info, ConnectionOutcome.Active);
            using var upstream = relay.Upstream;
            await DuplexPump.RunAsync(
                client,
                upstream,
                (up, down) =>
                {
                    Interlocked.Add(ref _uploaded, up);
                    Interlocked.Add(ref _downloaded, down);
                    Interlocked.Add(ref uploaded, up);
                    Interlocked.Add(ref downloaded, down);
                },
                TimeSpan.FromSeconds(config.IdleTimeoutSeconds),
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or SocketException or HttpRequestException or UnauthorizedAccessException or NotSupportedException or OperationCanceledException or InvalidOperationException)
        {
            Interlocked.Increment(ref _proxyFailures);
            outcome = ConnectionOutcome.Failed;
            error = ex.Message;
            WriteLog($"Local proxy request on {pending.Destination} closed: {ex.Message}");
        }
        finally
        {
            _activeTcpConnections.TryRemove(connectionId, out _);
            RecordConnection(
                info,
                outcome,
                uploaded: Interlocked.Read(ref uploaded),
                downloaded: Interlocked.Read(ref downloaded),
                error: error);
        }
    }

    private (long ConnectionId, ActiveConnectionInfo Info) RegisterTcpConnection(
        PendingDestination pending,
        string target,
        IPAddress? remoteAddress,
        string? hostName = null)
    {
        var connectionId = Interlocked.Increment(ref _connectionId);
        hostName ??= remoteAddress is not null ? _hostnameCache.ResolveCachedOrQueue(remoteAddress) : null;
        var info = new ActiveConnectionInfo(
            connectionId,
            ConnectionProtocol.Tcp,
            pending.ProcessName,
            pending.ProcessPath,
            target,
            pending.RuleName,
            pending.IsTerminalRule,
            DateTimeOffset.UtcNow,
            hostName,
            pending.ProcessId,
            pending.RuleId,
            pending.ServerId,
            pending.ServerName);
        _activeTcpConnections[connectionId] = new TcpConnectionEntry(info, remoteAddress);
        return (connectionId, info);
    }

    private void RecordConnection(
        ActiveConnectionInfo info,
        ConnectionOutcome outcome,
        long uploaded = 0,
        long downloaded = 0,
        string? error = null)
    {
        _connections?.Upsert(new ConnectionRecord(
            info.Id,
            info.StartedAt,
            outcome == ConnectionOutcome.Active ? null : DateTimeOffset.UtcNow,
            info.Protocol,
            info.ProcessId,
            info.ProcessName,
            info.ProcessPath,
            info.IsTerminalRule,
            info.RuleId,
            info.RuleName,
            info.ServerId,
            info.ServerName,
            info.Target,
            info.HostName,
            uploaded,
            downloaded,
            outcome,
            error));
    }

    private static string GetProcessDisplayName(string processPath, uint processId)
    {
        var name = Path.GetFileName(processPath);
        return string.IsNullOrWhiteSpace(name) ? $"PID {processId}" : name;
    }

    private static string FormatEndpoint(IPEndPoint endpoint) =>
        endpoint.AddressFamily == AddressFamily.InterNetworkV6
            ? $"[{endpoint.Address}]:{endpoint.Port}"
            : $"{endpoint.Address}:{endpoint.Port}";

    private static void ValidateConfig(AppConfig config)
    {
        if (config.Udp.HttpConnectPolicy == UdpPolicy.Proxy) throw new InvalidDataException("HTTP CONNECT UDP policy must be Direct or Block.");
        _ = DnsProviderCatalog.Resolve(config.Dns);
        ConfigValidator.Validate(config);
        if (!config.TerminalProxy.Enabled &&
            !config.Rules.Any(rule => rule.Enabled &&
                                      ApplicationMatcherService.EffectiveMatchers(rule).Any(matcher => matcher.Enabled)))
            throw new InvalidDataException("At least one enabled application rule with an enabled matcher or the terminal system rule is required.");
    }
    private void SetState(RuntimeState state)
    {
        Volatile.Write(ref _state, (int)state);
        var handlers = StateChanged;
        if (handlers is null) return;
        foreach (EventHandler<RuntimeState> handler in handlers.GetInvocationList())
            try { handler(this, state); } catch { /* Observers cannot break driver lifecycle transitions. */ }
    }
    private void WriteLog(string message, AppLogLevel level = AppLogLevel.Information)
    {
        var secrets = Volatile.Read(ref _policy)?.Secrets ?? [];
        foreach (var password in secrets)
            message = message.Replace(password, "***", StringComparison.Ordinal);
        var record = new RuntimeLogMessage($"{DateTime.Now:HH:mm:ss} {message}", level);
        var handlers = Log;
        if (handlers is null) return;
        foreach (EventHandler<RuntimeLogMessage> handler in handlers.GetInvocationList())
            try { handler(this, record); } catch { /* Diagnostics observers cannot break filtering or cleanup. */ }
    }
    private bool TryBeginPacketLog()
    {
        var now = Stopwatch.GetTimestamp();
        while (true)
        {
            var next = Volatile.Read(ref _nextPacketLogTicks);
            if (now < next) return false;
            if (Interlocked.CompareExchange(ref _nextPacketLogTicks, now + Stopwatch.Frequency * 2, next) == next)
                return true;
        }
    }

    public async ValueTask DisposeAsync()
    {
        try { await StopAsync(CancellationToken.None); }
        finally
        {
            _hostnameCache.Dispose();
            await adapter.DisposeAsync();
        }
    }
    private static RuntimeServer GetServer(RuntimePolicy policy, Guid serverId) =>
        policy.Servers.TryGetValue(serverId, out var server)
            ? server
            : throw new InvalidOperationException("The matched rule references an unavailable server.");

    private sealed record RuntimeServer(ServerProfile Profile, string Password);
    private sealed class RuntimePolicy
    {
        public required AppConfig Config { get; init; }
        public required ApplicationMatcherService Matcher { get; init; }
        public required ProcessFamilyMatcher ProcessFamilyMatcher { get; init; }
        public required IReadOnlyDictionary<Guid, RuntimeServer> Servers { get; init; }
        private IReadOnlySet<IPEndPoint> _localProxyEndpoints = new HashSet<IPEndPoint>();
        public IReadOnlySet<IPEndPoint> LocalProxyEndpoints => Volatile.Read(ref _localProxyEndpoints);
        public void UpdateLocalProxyEndpoints(IReadOnlySet<IPEndPoint> endpoints) =>
            Volatile.Write(ref _localProxyEndpoints, endpoints);
        public required IPEndPoint[] DnsV4 { get; init; }
        public required IPEndPoint[] DnsV6 { get; init; }
        public required IReadOnlyList<RuleDefinition> DriverRules { get; init; }
        public required bool FilterUdp { get; init; }
        public required string[] Secrets { get; init; }
    }
    private sealed record TcpConnectionEntry(ActiveConnectionInfo Info, IPAddress? RemoteAddress);
    private sealed record PendingDestination(
        IPEndPoint Destination,
        uint ProcessId,
        Guid ServerId,
        Guid? RuleId,
        bool IsLocalProxyIngress,
        string ProcessName,
        string ProcessPath,
        string RuleName,
        bool IsTerminalRule,
        bool AllowDirectFallback,
        string ServerName);

    private sealed class UdpContext : IAsyncDisposable
    {
        private readonly AppTunRuntime _owner;
        private readonly object _gate = new();
        private readonly long _connectionId;
        private readonly uint _processId;
        private readonly string _processName;
        private readonly string _processPath;
        private readonly string _ruleName;
        private readonly Guid? _ruleId;
        private readonly string _serverName;
        private readonly bool _isTerminalRule;
        private readonly bool _allowDirectFallback;
        private readonly ConnectionLogService? _connections;
        private readonly DateTimeOffset _startedAt;
        private string? _lastTarget;
        private IPAddress? _lastRemoteAddress;
        private ConnectionOutcome _terminalOutcome = ConnectionOutcome.Active;
        private string? _terminalError;
        private long _uploaded, _downloaded;
        private Channel<UdpPacket>? _queue;
        private CancellationTokenSource? _cts;
        private ConcurrentDictionary<IPEndPoint, byte[]>? _replyOptions;
        private Queue<IPEndPoint>? _replyOptionOrder;
        private DnsRequestTracker? _dnsRequests;
        private Task? _worker;
        private Socks5UdpAssociation? _association;
        private bool _disposed;
        private volatile bool _failed;
        private int _dnsSequence;
        public UdpSocketInfo Socket { get; }
        public Guid? ServerId { get; }
        public bool FailClosed { get; }
        public bool AllowDirectFallback => _allowDirectFallback;
        public bool ProxyFailed => _failed;
        public UdpContext(
            UdpSocketInfo socket,
            AppTunRuntime owner,
            Guid? serverId,
            Guid? ruleId,
            bool failClosed,
            long connectionId,
            uint processId,
            string processName,
            string processPath,
            string ruleName,
            bool isTerminalRule,
            bool allowDirectFallback,
            string serverName,
            ConnectionLogService? connections)
        {
            Socket = socket;
            _owner = owner;
            ServerId = serverId;
            _ruleId = ruleId;
            FailClosed = failClosed;
            _connectionId = connectionId;
            _processId = processId;
            _processName = processName;
            _processPath = processPath;
            _ruleName = ruleName;
            _isTerminalRule = isTerminalRule;
            _allowDirectFallback = allowDirectFallback;
            _serverName = serverName;
            _connections = connections;
            _startedAt = DateTimeOffset.UtcNow;
        }

        public void UpdateTarget(IPEndPoint remote)
        {
            var target = FormatEndpoint(remote);
            var previous = Interlocked.Exchange(ref _lastTarget, target);
            Volatile.Write(ref _lastRemoteAddress, remote.Address);
            if (!string.Equals(previous, target, StringComparison.Ordinal))
                RecordConnection(ConnectionOutcome.Active);
        }

        public void MarkDirectFallback()
        {
            lock (_gate)
            {
                if (_terminalOutcome == ConnectionOutcome.DirectFallback) return;
                _terminalOutcome = ConnectionOutcome.DirectFallback;
            }
            RecordConnection(ConnectionOutcome.DirectFallback, _terminalError);
        }

        private void RecordConnection(ConnectionOutcome outcome, string? error = null)
        {
            if (_connections is null || _connectionId == 0 || FailClosed) return;
            var target = Volatile.Read(ref _lastTarget) ?? string.Empty;
            var remoteAddress = Volatile.Read(ref _lastRemoteAddress);
            var hostName = remoteAddress is null
                ? null
                : _owner._hostnameCache.ResolveCachedOrQueue(remoteAddress);
            _connections.Upsert(new ConnectionRecord(
                _connectionId,
                _startedAt,
                outcome == ConnectionOutcome.Active ? null : DateTimeOffset.UtcNow,
                ConnectionProtocol.Udp,
                _processId,
                _processName,
                _processPath,
                _isTerminalRule,
                _ruleId,
                _ruleName,
                ServerId,
                _serverName,
                target,
                hostName,
                Interlocked.Read(ref _uploaded),
                Interlocked.Read(ref _downloaded),
                outcome,
                error));
        }

        public bool TryCreateActiveInfo(HostnameResolverCache hostnameCache, out ActiveConnectionInfo info)
        {
            if (ServerId is null || _disposed)
            {
                info = default!;
                return false;
            }
            var target = Volatile.Read(ref _lastTarget);
            if (string.IsNullOrEmpty(target))
            {
                info = default!;
                return false;
            }
            var remoteAddress = Volatile.Read(ref _lastRemoteAddress);
            var hostName = hostnameCache.ResolveCachedOrQueue(remoteAddress);
            info = new ActiveConnectionInfo(
                _connectionId,
                ConnectionProtocol.Udp,
                _processName,
                _processPath,
                target,
                _ruleName,
                _isTerminalRule,
                _startedAt,
                hostName,
                _processId,
                _ruleId,
                ServerId,
                _serverName);
            return true;
        }
        public int NextDnsSequence() => Interlocked.Increment(ref _dnsSequence);
        public bool TrackDns(ReadOnlySpan<byte> payload, IPEndPoint upstream, IPEndPoint original) =>
            LazyInitializer.EnsureInitialized(ref _dnsRequests).Track(payload, upstream, original);
        public bool TryResolveDns(ReadOnlySpan<byte> payload, IPEndPoint upstream, out IPEndPoint original)
        {
            var tracker = Volatile.Read(ref _dnsRequests);
            if (tracker is null) { original = default!; return false; }
            return tracker.TryResolve(payload, upstream, out original);
        }
        public bool TryQueue(UdpPacket packet)
        {
            lock (_gate)
            {
                if (_disposed || _failed) return false;
                _queue ??= Channel.CreateBounded<UdpPacket>(new BoundedChannelOptions(256) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true });
                _cts ??= new CancellationTokenSource();
                _replyOptions ??= new ConcurrentDictionary<IPEndPoint, byte[]>();
                _replyOptionOrder ??= new Queue<IPEndPoint>();
                _worker ??= RunAsync();
                return _queue.Writer.TryWrite(packet);
            }
        }
        private async Task RunAsync()
        {
            var cancellationToken = _cts!.Token;
            try
            {
                var policy = Volatile.Read(ref _owner._policy)
                    ?? throw new InvalidOperationException("The active filtering policy is unavailable.");
                var cfg = policy.Config;
                var server = GetServer(policy, ServerId!.Value);
                var credentials = server.Profile.AuthenticationEnabled &&
                                  !string.IsNullOrEmpty(server.Profile.Username)
                    ? new ProxyCredentials(server.Profile.Username, server.Password)
                    : null;
                _association = await Socks5UdpAssociation.CreateAsync(
                    server.Profile.Host,
                    server.Profile.Port,
                    credentials,
                    TimeSpan.FromSeconds(cfg.ConnectTimeoutSeconds),
                    cancellationToken);
                var send = SendAsync(cancellationToken); var receive = ReceiveAsync(cancellationToken); await Task.WhenAny(send, receive); _cts!.Cancel(); await Task.WhenAll(send, receive);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Interlocked.Increment(ref _owner._proxyFailures);
                lock (_gate)
                {
                    _failed = true;
                    _terminalOutcome = ConnectionOutcome.Failed;
                    _terminalError = ex.Message;
                    _queue!.Writer.TryComplete(ex);
                }
                RecordConnection(ConnectionOutcome.Failed, ex.Message);
                var dropped = 0;
                while (_queue.Reader.TryRead(out var pending))
                {
                    if (_allowDirectFallback && pending.Outbound)
                    {
                        try { _owner.PostDirect(pending); }
                        catch { dropped++; }
                    }
                    else dropped++;
                }
                if (_allowDirectFallback) MarkDirectFallback();
                if (dropped > 0) Interlocked.Add(ref _owner._blockedUdpPackets, dropped);
                if (_owner.TryBeginPacketLog())
                    _owner.WriteLog(
                        _allowDirectFallback
                            ? $"SOCKS5 UDP endpoint {Socket.EndpointId} failed; rule allows direct fallback: {ex.Message}"
                            : $"SOCKS5 UDP endpoint {Socket.EndpointId} failed and remains blocked until the endpoint closes: {ex.Message}",
                        AppLogLevel.Warning);
            }
        }
        private async Task SendAsync(CancellationToken cancellationToken)
        {
            await foreach (var packet in _queue!.Reader.ReadAllAsync(cancellationToken))
            {
                RememberReplyOptions(packet.Remote, packet.Options ?? []);
                await _association!.SendAsync(packet.Remote, packet.Payload, cancellationToken);
                Interlocked.Add(ref _owner._uploaded, packet.Payload.Length);
                Interlocked.Add(ref _uploaded, packet.Payload.Length);
            }
        }
        private void RememberReplyOptions(IPEndPoint remote, byte[] options)
        {
            if (_replyOptions!.TryAdd(remote, options)) _replyOptionOrder!.Enqueue(remote);
            else _replyOptions[remote] = options;
            while (_replyOptionOrder!.Count > 512 && _replyOptionOrder.TryDequeue(out var oldest))
                _replyOptions.TryRemove(oldest, out _);
        }
        private async Task ReceiveAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var datagram = await _association!.ReceiveAsync(cancellationToken);
                if (!IPAddress.TryParse(datagram.Host, out var address)) { if (_owner.TryBeginPacketLog()) _owner.WriteLog("SOCKS5 UDP response used a domain source and was dropped."); continue; }
                var source = new IPEndPoint(address, datagram.Port); _replyOptions!.TryGetValue(source, out var options);
                if (source.Port == 53)
                {
                    if (_owner.CurrentConfig.Dns.Provider != DnsProvider.System)
                    {
                        if (!TryResolveDns(datagram.Payload, source, out var original)) { if (_owner.TryBeginPacketLog()) _owner.WriteLog($"Unmatched proxied DNS response from {source} was blocked."); continue; }
                        source = original;
                    }
                    _owner._hostnameCache.RecordDnsResponse(datagram.Payload);
                }
                _owner.Adapter.PostUdpReceive(Socket.EndpointId, source, datagram.Payload, options ?? []); Interlocked.Add(ref _owner._downloaded, datagram.Payload.Length);
                Interlocked.Add(ref _downloaded, datagram.Payload.Length);
            }
        }
        public async ValueTask DisposeAsync()
        {
            Task? worker;
            CancellationTokenSource? cts;
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                _queue?.Writer.TryComplete();
                cts = _cts;
                cts?.Cancel();
                worker = _worker;
            }
            if (worker is not null) try { await worker; } catch (OperationCanceledException) { }
            if (_association is not null) await _association.DisposeAsync();
            cts?.Dispose();
            var outcome = _terminalOutcome == ConnectionOutcome.Active
                ? ConnectionOutcome.Closed
                : _terminalOutcome;
            RecordConnection(outcome, _terminalError);
        }
    }
}
