using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace AppTun.WinUI.Services;

internal sealed class SingleInstanceCoordinator : IDisposable
{
    private readonly Mutex? _mutex;
    private readonly EventWaitHandle? _activationEvent;
    private RegisteredWaitHandle? _wait;
    private bool _disposed;

    private SingleInstanceCoordinator(
        bool isPrimary,
        Mutex? mutex,
        EventWaitHandle? activationEvent)
    {
        IsPrimary = isPrimary;
        _mutex = mutex;
        _activationEvent = activationEvent;
    }

    public bool IsPrimary { get; }

    public static SingleInstanceCoordinator Acquire()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User?.Value ?? Environment.UserName;
        var suffix = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sid)))[..12];
        var mutexName = $@"Local\AppTun.Instance.{suffix}";
        var eventName = $@"Local\AppTun.Activate.{suffix}";
        var mutex = new Mutex(true, mutexName, out var created);
        if (!created)
        {
            mutex.Dispose();
            try
            {
                using var activation = EventWaitHandle.OpenExisting(eventName);
                activation.Set();
            }
            catch (WaitHandleCannotBeOpenedException) { }
            return new SingleInstanceCoordinator(false, null, null);
        }
        var activationEvent = new EventWaitHandle(false, EventResetMode.AutoReset, eventName);
        return new SingleInstanceCoordinator(true, mutex, activationEvent);
    }

    public void StartListening(Action activationRequested)
    {
        if (!IsPrimary || _activationEvent is null)
            throw new InvalidOperationException("Only the primary instance can listen for activation.");
        _wait = ThreadPool.RegisterWaitForSingleObject(
            _activationEvent,
            (_, _) => activationRequested(),
            null,
            Timeout.Infinite,
            false);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _wait?.Unregister(null);
        _activationEvent?.Dispose();
        if (_mutex is not null)
        {
            try { _mutex.ReleaseMutex(); } catch (ApplicationException) { }
            _mutex.Dispose();
        }
    }
}
