using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using AppTun.Core.Runtime;

namespace AppTun.Core.Logging;

public enum ConnectionOutcome { Active, Closed, Failed, Blocked, DirectFallback }

public sealed record ConnectionRecord(
    long Id,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    ConnectionProtocol Protocol,
    uint ProcessId,
    string ProcessName,
    string ProcessPath,
    bool IsTerminalRule,
    Guid? RuleId,
    string RuleName,
    Guid? ServerId,
    string ServerName,
    string Target,
    string? HostName,
    long BytesUploaded,
    long BytesDownloaded,
    ConnectionOutcome Outcome,
    string? Error);

/// <summary>
/// Structured per-connection audit trail. Updates are kept in a bounded in-memory
/// ring for the UI and mirrored asynchronously to a rotating JSON Lines file.
/// </summary>
public sealed class ConnectionLogService : IDisposable
{
    public const int MaximumInMemoryRecords = 2_000;
    private const long MaximumFileBytes = 10 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8WithoutBom = new(false);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };
    private readonly object _gate = new();
    private readonly Dictionary<long, ConnectionRecord> _records = new();
    private readonly Queue<long> _order = new();
    private readonly Channel<ConnectionRecord>? _fileEntries;
    private readonly Task? _writerTask;
    private int _disposed;

    public string? Path { get; }

    public ConnectionLogService(string? path = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        Path = System.IO.Path.GetFullPath(path);
        _fileEntries = Channel.CreateBounded<ConnectionRecord>(new BoundedChannelOptions(8_192)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest
        });
        _writerTask = Task.Run(WriteLoopAsync);
    }

    public event EventHandler<ConnectionRecord>? RecordUpdated;

    public IReadOnlyList<ConnectionRecord> GetSnapshot()
    {
        lock (_gate)
        {
            return _records.Values
                .OrderByDescending(record => record.StartedAt)
                .ThenByDescending(record => record.Id)
                .ToArray();
        }
    }

    public void Upsert(ConnectionRecord record)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        lock (_gate)
        {
            if (!_records.ContainsKey(record.Id))
            {
                _order.Enqueue(record.Id);
                while (_order.Count > MaximumInMemoryRecords &&
                       _order.TryDequeue(out var oldest))
                    _records.Remove(oldest);
            }
            _records[record.Id] = record;
        }
        _fileEntries?.Writer.TryWrite(record);
        var handlers = RecordUpdated;
        if (handlers is null) return;
        foreach (EventHandler<ConnectionRecord> handler in handlers.GetInvocationList())
        {
            try { handler(this, record); }
            catch { /* Diagnostics observers must not affect the runtime. */ }
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _records.Clear();
            _order.Clear();
        }
    }

    private async Task WriteLoopAsync()
    {
        var entries = _fileEntries!;
        StreamWriter? writer = null;
        try
        {
            await foreach (var record in entries.Reader.ReadAllAsync())
            {
                try
                {
                    writer ??= OpenWriter();
                    if (writer.BaseStream.Length >= MaximumFileBytes)
                    {
                        await writer.DisposeAsync();
                        writer = RotateAndOpenWriter();
                    }

                    await writer.WriteLineAsync(JsonSerializer.Serialize(record, JsonOptions));
                    while (entries.Reader.TryRead(out var pending))
                        await writer.WriteLineAsync(JsonSerializer.Serialize(pending, JsonOptions));
                    await writer.FlushAsync();
                }
                catch
                {
                    if (writer is not null)
                    {
                        try { await writer.DisposeAsync(); } catch { }
                        writer = null;
                    }
                }
            }
        }
        catch { /* Connection diagnostics must never terminate filtering or the UI. */ }
        finally
        {
            if (writer is not null)
            {
                try { await writer.DisposeAsync(); } catch { }
            }
        }
    }

    private StreamWriter RotateAndOpenWriter()
    {
        var path = Path!;
        var directory = System.IO.Path.GetDirectoryName(path)!;
        var previous = System.IO.Path.Combine(directory, "connections.previous.jsonl");
        File.Delete(previous);
        File.Move(path, previous);
        return OpenWriter();
    }

    private StreamWriter OpenWriter()
    {
        var path = Path!;
        var directory = System.IO.Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, 16 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return new StreamWriter(stream, Utf8WithoutBom, 16 * 1024, leaveOpen: false);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _fileEntries?.Writer.TryComplete();
        if (_writerTask is null) return;
        try { _writerTask.GetAwaiter().GetResult(); } catch { }
    }
}
