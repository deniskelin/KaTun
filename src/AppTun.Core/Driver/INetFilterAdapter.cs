using System.Net;
using AppTun.Core.Configuration;

namespace AppTun.Core.Driver;

public sealed record TcpConnectRequest(ulong EndpointId, uint ProcessId, string ProcessPath, IPEndPoint Local, IPEndPoint Remote);
public enum TcpConnectAction { Direct, Redirect, Block }
public sealed record TcpConnectDecision(TcpConnectAction Action, IPEndPoint? Destination = null)
{
    public bool Redirect => Action == TcpConnectAction.Redirect;
    public static TcpConnectDecision Direct { get; } = new(TcpConnectAction.Direct);
    public static TcpConnectDecision Block { get; } = new(TcpConnectAction.Block);
    public static TcpConnectDecision RedirectTo(IPEndPoint destination) =>
        new(TcpConnectAction.Redirect, destination);
}
public sealed record UdpSocketInfo(ulong EndpointId, uint ProcessId, string ProcessPath, IPEndPoint Local);
public sealed record UdpPacket(ulong EndpointId, IPEndPoint Remote, byte[] Payload, bool Outbound, byte[]? Options = null);
public sealed record DriverDeactivationResult(long DeleteRulesMilliseconds, long NativeFreeMilliseconds);
public sealed record DriverRemovalResult(string Method, long ServiceStopMilliseconds, long UnregisterMilliseconds, long ServiceDisappearanceMilliseconds);

public interface INetFilterEvents
{
    TcpConnectDecision OnTcpConnect(TcpConnectRequest request);
    void OnUdpCreated(UdpSocketInfo socket);
    void OnUdpClosed(ulong endpointId);
    void OnUdpPacket(UdpPacket packet);
}

public interface INetFilterAdapter : IAsyncDisposable
{
    bool IsRunning { get; }
    string DistributionDirectory { get; }
    IReadOnlyList<string> ValidateDistribution();
    Task StartAsync(IEnumerable<RuleDefinition> rules, bool filterUdp, INetFilterEvents events, CancellationToken cancellationToken);
    Task UpdateRulesAsync(IEnumerable<RuleDefinition> rules, bool filterUdp, CancellationToken cancellationToken);
    Task<DriverDeactivationResult> DeactivateAsync(CancellationToken cancellationToken);
    Task<DriverRemovalResult> RemoveDriverAsync(CancellationToken cancellationToken);
    void PostUdpSend(ulong endpointId, IPEndPoint destination, ReadOnlySpan<byte> payload, ReadOnlySpan<byte> options = default);
    void PostUdpReceive(ulong endpointId, IPEndPoint source, ReadOnlySpan<byte> payload, ReadOnlySpan<byte> options = default);
}

public sealed class NullNetFilterAdapter(string distributionDirectory) : INetFilterAdapter
{
    public bool IsRunning => false;
    public string DistributionDirectory { get; } = distributionDirectory;
    public IReadOnlyList<string> ValidateDistribution() => ["NetFilter native adapter is disabled."];
    public Task StartAsync(IEnumerable<RuleDefinition> rules, bool filterUdp, INetFilterEvents events, CancellationToken cancellationToken) => throw new InvalidOperationException("NetFilter native adapter is disabled.");
    public Task UpdateRulesAsync(IEnumerable<RuleDefinition> rules, bool filterUdp, CancellationToken cancellationToken) => throw new InvalidOperationException("NetFilter native adapter is disabled.");
    public Task<DriverDeactivationResult> DeactivateAsync(CancellationToken cancellationToken) => Task.FromResult(new DriverDeactivationResult(0, 0));
    public Task<DriverRemovalResult> RemoveDriverAsync(CancellationToken cancellationToken) => Task.FromResult(new DriverRemovalResult("None", 0, 0, 0));
    public void PostUdpSend(ulong endpointId, IPEndPoint destination, ReadOnlySpan<byte> payload, ReadOnlySpan<byte> options = default) { }
    public void PostUdpReceive(ulong endpointId, IPEndPoint source, ReadOnlySpan<byte> payload, ReadOnlySpan<byte> options = default) { }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
