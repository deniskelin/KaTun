using System.Text;
using System.Threading.Channels;

namespace AppTun.Core.Logging;

public sealed class FileLogService : IDisposable
{
    private const long MaximumBytes = 5 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8WithoutBom = new(false);
    private readonly Channel<AppLogEntry> _entries;
    private readonly Task _writerTask;
    private int _disposed;

    public string Path { get; }

    public FileLogService(string path)
    {
        Path = System.IO.Path.GetFullPath(path);
        _entries = Channel.CreateBounded<AppLogEntry>(new BoundedChannelOptions(4_096)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest
        });
        _writerTask = Task.Run(WriteLoopAsync);
    }

    public void Write(string category, string message, AppLogLevel level = AppLogLevel.Information)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        _entries.Writer.TryWrite(new(DateTimeOffset.Now, level, category, message));
    }

    private async Task WriteLoopAsync()
    {
        StreamWriter? writer = null;
        try
        {
            await foreach (var first in _entries.Reader.ReadAllAsync())
            {
                try
                {
                    writer ??= OpenWriter();
                    if (writer.BaseStream.Length >= MaximumBytes)
                    {
                        await writer.DisposeAsync();
                        writer = RotateAndOpenWriter();
                    }

                    await WriteEntryAsync(writer, first);
                    while (_entries.Reader.TryRead(out var entry))
                        await WriteEntryAsync(writer, entry);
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
        catch { /* Diagnostics must never terminate filtering or the UI. */ }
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
        var directory = System.IO.Path.GetDirectoryName(Path)!;
        var previous = System.IO.Path.Combine(directory, "app.previous.log");
        File.Delete(previous);
        File.Move(Path, previous);
        return OpenWriter();
    }

    private StreamWriter OpenWriter()
    {
        var directory = System.IO.Path.GetDirectoryName(Path)!;
        Directory.CreateDirectory(directory);
        var stream = new FileStream(Path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, 16 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return new StreamWriter(stream, Utf8WithoutBom, 16 * 1024, leaveOpen: false);
    }

    private static Task WriteEntryAsync(StreamWriter writer, AppLogEntry entry) =>
        writer.WriteLineAsync($"{entry.Timestamp:O} [{entry.Level}] [{entry.Category}] {entry.Message}");

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _entries.Writer.TryComplete();
        try { _writerTask.GetAwaiter().GetResult(); } catch { }
    }
}
