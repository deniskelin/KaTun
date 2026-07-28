namespace AppTun.Core.Rules;

public sealed class PreviewScanLease<TKey> where TKey : notnull
{
    private readonly PreviewScanCoordinator<TKey> _owner;

    internal PreviewScanLease(
        PreviewScanCoordinator<TKey> owner,
        TKey key,
        long version,
        CancellationToken token)
    {
        _owner = owner;
        Key = key;
        Version = version;
        Token = token;
    }

    public TKey Key { get; }
    public long Version { get; }
    public CancellationToken Token { get; }
    public bool CanPublish => !Token.IsCancellationRequested && _owner.IsCurrent(this);
}

public sealed class PreviewScanCoordinator<TKey> : IDisposable where TKey : notnull
{
    private sealed record Entry(long Version, CancellationTokenSource Source);

    private readonly object _gate = new();
    private readonly Dictionary<TKey, Entry> _entries = [];
    private long _nextVersion;
    private bool _disposed;

    public PreviewScanLease<TKey> Begin(TKey key)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            CancelCore(key);
            var source = new CancellationTokenSource();
            var version = ++_nextVersion;
            _entries[key] = new(version, source);
            return new(this, key, version, source.Token);
        }
    }

    public void Cancel(TKey key)
    {
        lock (_gate)
        {
            if (_disposed) return;
            CancelCore(key);
        }
    }

    internal bool IsCurrent(PreviewScanLease<TKey> lease)
    {
        lock (_gate)
        {
            return !_disposed &&
                   _entries.TryGetValue(lease.Key, out var entry) &&
                   entry.Version == lease.Version;
        }
    }

    private void CancelCore(TKey key)
    {
        if (!_entries.Remove(key, out var entry)) return;
        try { entry.Source.Cancel(); }
        finally { entry.Source.Dispose(); }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            var entries = _entries.Values.ToArray();
            _entries.Clear();
            foreach (var entry in entries)
            {
                try { entry.Source.Cancel(); }
                finally { entry.Source.Dispose(); }
            }
        }
    }
}
