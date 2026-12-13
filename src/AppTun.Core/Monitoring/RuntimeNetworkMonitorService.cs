using System.Diagnostics;
using AppTun.Core.Runtime;

namespace AppTun.Core.Monitoring;

public sealed class RuntimeNetworkMonitorService : INetworkMonitorService
{
    private const int RateHistoryCapacity = 60;
    private const int ActiveConnectionsLimit = 64;
    private readonly AppTunRuntime _runtime;
    private readonly TimeSpan _interval;
    private readonly object _gate = new();
    private CancellationTokenSource? _monitorCts;
    private Task? _monitorTask;
    private DateTimeOffset? _sessionStartedAt;
    private readonly TrafficRateCalculator _rateCalculator =
        new(TimeSpan.FromSeconds(2), Stopwatch.Frequency);
    private readonly Queue<TrafficRatePoint> _rateHistory = new(RateHistoryCapacity);
    private long _historySessionId = -1;
    private NetworkStatusSnapshot _current;
    private int _disposed;

    public RuntimeNetworkMonitorService(AppTunRuntime runtime, TimeSpan? interval = null)
    {
        _runtime = runtime;
        _interval = interval ?? TimeSpan.FromMilliseconds(1000);
        if (_interval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(interval));
        if (runtime.State == RuntimeState.Running) _sessionStartedAt = DateTimeOffset.Now;
        _current = CreateSnapshot(DateTimeOffset.Now, recordHistorySample: false);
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
        Publish(recordHistorySample: false);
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
                Publish(recordHistorySample: true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    private void OnRuntimeStateChanged(object? sender, RuntimeState state)
    {
        lock (_gate)
        {
            if (state == RuntimeState.Running && _sessionStartedAt is null)
                _sessionStartedAt = DateTimeOffset.Now;
            else if (state != RuntimeState.Running)
                _sessionStartedAt = null;
        }
        Publish(recordHistorySample: false);
    }

    private void Publish(bool recordHistorySample)
    {
        NetworkStatusSnapshot snapshot;
        lock (_gate)
        {
            snapshot = CreateSnapshot(DateTimeOffset.Now, recordHistorySample);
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

    private NetworkStatusSnapshot CreateSnapshot(DateTimeOffset now, bool recordHistorySample)
    {
        var traffic = _runtime.Traffic;
        var timestamp = Stopwatch.GetTimestamp();
        var state = _runtime.State;
        var isRunning = state == RuntimeState.Running;
        var rates = _rateCalculator.Sample(
            traffic.SessionId,
            traffic.UploadedBytes,
            traffic.DownloadedBytes,
            timestamp,
            isRunning);
        if (!isRunning)
        {
            _sessionStartedAt = null;
            _rateHistory.Clear();
            _historySessionId = traffic.SessionId;
        }
        else
        {
            if (traffic.SessionId != _historySessionId)
            {
                _rateHistory.Clear();
                _historySessionId = traffic.SessionId;
            }
            if (recordHistorySample)
            {
                _rateHistory.Enqueue(new TrafficRatePoint(
                    rates.UploadBytesPerSecond,
                    rates.DownloadBytesPerSecond));
                while (_rateHistory.Count > RateHistoryCapacity)
                    _rateHistory.Dequeue();
            }
        }
        var sessionUptime = _sessionStartedAt is null ? TimeSpan.Zero : now - _sessionStartedAt.Value;
        var activeConnections = isRunning
            ? _runtime.GetActiveConnectionsSnapshot(ActiveConnectionsLimit)
            : Array.Empty<ActiveConnectionInfo>();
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
            now,
            activeConnections,
            _rateHistory.ToArray());
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _runtime.StateChanged -= OnRuntimeStateChanged;
        await StopAsync().ConfigureAwait(false);
    }
}
