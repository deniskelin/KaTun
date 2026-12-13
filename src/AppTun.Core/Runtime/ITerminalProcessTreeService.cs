using AppTun.Core.Configuration;

namespace AppTun.Core.Runtime;

public sealed record TerminalLaunchRequest(
    TerminalShellKind Shell,
    TerminalOpenMode OpenMode,
    Guid ServerId,
    string ServerName);

public interface ITerminalProcessTreeService : IAsyncDisposable
{
    int ActiveSessionCount { get; }
    bool IsWindowsTerminalAvailable { get; }
    event EventHandler<int>? ActiveSessionCountChanged;

    bool IsShellAvailable(TerminalShellKind shell);
    bool TryGetServerId(uint processId, out Guid serverId);
    Task<TerminalOpenMode> LaunchAsync(TerminalLaunchRequest request, CancellationToken cancellationToken = default);
    Task CloseAllAsync(CancellationToken cancellationToken = default);
}

internal sealed class NullTerminalProcessTreeService : ITerminalProcessTreeService
{
    public static NullTerminalProcessTreeService Instance { get; } = new();

    public int ActiveSessionCount => 0;
    public bool IsWindowsTerminalAvailable => false;
    public event EventHandler<int>? ActiveSessionCountChanged { add { } remove { } }
    public bool IsShellAvailable(TerminalShellKind shell) => false;
    public bool TryGetServerId(uint processId, out Guid serverId)
    {
        serverId = Guid.Empty;
        return false;
    }
    public Task<TerminalOpenMode> LaunchAsync(TerminalLaunchRequest request, CancellationToken cancellationToken = default) =>
        Task.FromException<TerminalOpenMode>(new InvalidOperationException("Terminal process-tree support is unavailable."));
    public Task CloseAllAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
