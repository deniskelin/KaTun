using AppTun.Core.Runtime;

namespace AppTun.Core.Logging;

public sealed class RuntimeLogService : ILogService, IDisposable
{
    private const int MaximumEntries = 4_000;
    private readonly AppTunRuntime _runtime;
    private readonly FileLogService? _fileLog;
    private readonly object _gate = new();
    private readonly Queue<AppLogEntry> _entries = new();
    private int _disposed;

    public RuntimeLogService(AppTunRuntime runtime, FileLogService? fileLog = null)
    {
        _runtime = runtime;
        _fileLog = fileLog;
        _runtime.Log += OnRuntimeLog;
    }

    public IReadOnlyList<AppLogEntry> Entries
    {
        get
        {
            lock (_gate) return _entries.ToArray();
        }
    }

    public event EventHandler<AppLogEntry>? EntryAdded;

    public void Write(AppLogLevel level, string category, string message)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        var entry = new AppLogEntry(DateTimeOffset.Now, level, category, message ?? string.Empty);
        _fileLog?.Write(category, entry.Message, level);
        lock (_gate)
        {
            _entries.Enqueue(entry);
            while (_entries.Count > MaximumEntries) _entries.Dequeue();
        }

        var handlers = EntryAdded;
        if (handlers is null) return;
        foreach (EventHandler<AppLogEntry> handler in handlers.GetInvocationList())
        {
            try { handler(this, entry); }
            catch { /* Diagnostics observers must not affect the runtime. */ }
        }
    }

    public void Clear()
    {
        lock (_gate) _entries.Clear();
    }

    private void OnRuntimeLog(object? sender, RuntimeLogMessage record) =>
        Write(record.Level, "Runtime", record.Text);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _runtime.Log -= OnRuntimeLog;
    }
}
