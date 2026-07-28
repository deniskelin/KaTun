using System.Diagnostics;
using AppTun.Core.Runtime;

namespace AppTun.Core.Monitoring;

public sealed class RuntimeNetworkMonitorService : INetworkMonitorService
{
    private readonly AppTunRuntime _runtime;
    private readonly TimeSpan _interval;
    private readonly object _gate = new();
    private CancellationTokenSource? _monitorCts;
    private Task? _monitorTask;
    private DateTimeOffset? _sessionStartedAt;
    private readonly TrafficRateCalculator _rateCalculator =
        new(TimeSpan.FromMilliseconds(1000), Stopwatch.Frequency);
    private NetworkStatusSnapshot _current;
    private int _disposed;

    public RuntimeNetworkMonitorService(AppTunRuntime runtime, TimeSpan? interval = null)
    {
        _runtime = runtime;
        _interval = interval ?? TimeSpan.FromMilliseconds(1000);
        if (_interval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(interval));
        if (runtime.State == RuntimeState.Running) _sessionStartedAt = DateTimeOffset.Now;
        _current = CreateSnapshot(DateTimeOffset.Now);
        _runtime.StateChanged += OnRuntimeStateChanged;
    }

    public NetworkStatusSnapshot Current
    {
        get
        {
            lock (_gate) return _current;
        }
    }

    public event EventHandler<NetworkStatusSnapshot>? SnapshotAvailable;

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        lock (_gate)
        {
            if (_monitorTask is not null) return Task.CompletedTask;
            _monitorCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _monitorTask = MonitorAsync(_monitorCts.Token);
        }
        Publish();
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        Task? monitorTask;
        lock (_gate)
        {
            _monitorCts?.Cancel();
            monitorTask = _monitorTask;
        }

        if (monitorTask is not null)
        {
            try { await monitorTask.WaitAsync(cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
        }

        lock (_gate)
        {
            _monitorCts?.Dispose();
            _monitorCts = null;
            _monitorTask = null;
        }
    }

    private async Task MonitorAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(_interval);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
                Publish();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    private void OnRuntimeStateChanged(object? sender, RuntimeState state)
    {
        lock (_gate)
        {
            if (state == RuntimeState.Running && _sessionStartedAt is null)
                _sessionStartedAt = DateTimeOffset.Now;
            else if (state is RuntimeState.Stopped or RuntimeState.Faulted)
                _sessionStartedAt = null;
        }
        Publish();
    }

    private void Publish()
    {
        NetworkStatusSnapshot snapshot;
        lock (_gate)
        {
            snapshot = CreateSnapshot(DateTimeOffset.Now);
            _current = snapshot;
        }

        var handlers = SnapshotAvailable;
        if (handlers is null) return;
        foreach (EventHandler<NetworkStatusSnapshot> handler in handlers.GetInvocationList())
        {
            try { handler(this, snapshot); }
            catch { /* Monitoring observers must not stop sampling. */ }
        }
    }

    private NetworkStatusSnapshot CreateSnapshot(DateTimeOffset now)
    {
        var traffic = _runtime.Traffic;
        var timestamp = Stopwatch.GetTimestamp();
        var state = _runtime.State;
        var rates = _rateCalculator.Sample(
            traffic.SessionId,
            traffic.UploadedBytes,
            traffic.DownloadedBytes,
            timestamp,
            state == RuntimeState.Running);
        var sessionUptime = _sessionStartedAt is null ? TimeSpan.Zero : now - _sessionStartedAt.Value;
        return new(
            state,
            traffic.SessionId,
            traffic.UploadedBytes,
            traffic.DownloadedBytes,
            rates.UploadBytesPerSecond,
            rates.DownloadBytesPerSecond,
            traffic.TcpConnections,
            traffic.UdpSessions,
            sessionUptime,
            TimeSpan.FromMilliseconds(Environment.TickCount64),
            now);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _runtime.StateChanged -= OnRuntimeStateChanged;
        await StopAsync().ConfigureAwait(false);
    }
}
