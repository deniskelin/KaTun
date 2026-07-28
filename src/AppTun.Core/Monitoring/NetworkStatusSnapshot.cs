using AppTun.Core.Runtime;

namespace AppTun.Core.Monitoring;

public sealed record NetworkStatusSnapshot(
    RuntimeState State,
    long SessionId,
    long UploadedBytes,
    long DownloadedBytes,
    double UploadBytesPerSecond,
    double DownloadBytesPerSecond,
    int TcpConnections,
    int UdpSessions,
    TimeSpan SessionUptime,
    TimeSpan SystemUptime,
    DateTimeOffset SampledAt);

public interface INetworkMonitorService : IAsyncDisposable
{
    NetworkStatusSnapshot Current { get; }
    event EventHandler<NetworkStatusSnapshot>? SnapshotAvailable;
    Task StartAsync(CancellationToken cancellationToken = default);
    Task StopAsync(CancellationToken cancellationToken = default);
}
