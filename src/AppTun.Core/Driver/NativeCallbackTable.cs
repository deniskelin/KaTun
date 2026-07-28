using System.Runtime.InteropServices;

namespace AppTun.Core.Driver;

/// <summary>
/// Owns a native copy of a callback table together with the managed delegates referenced
/// by that table. The owner must dispose this object only after the native consumer has
/// stopped every callback thread.
/// </summary>
internal sealed unsafe class NativeCallbackTable<T> : IDisposable where T : unmanaged
{
    private IntPtr _pointer;
    private Delegate[] _delegateRoots;

    public IntPtr Pointer => Volatile.Read(ref _pointer);

    public NativeCallbackTable(in T table, Delegate[] delegateRoots)
    {
        if (delegateRoots.Length == 0) throw new ArgumentException("At least one callback delegate must be rooted.", nameof(delegateRoots));
        if (delegateRoots.Any(x => x is null)) throw new ArgumentException("Callback delegates cannot contain null entries.", nameof(delegateRoots));

        _delegateRoots = [.. delegateRoots];
        _pointer = (IntPtr)NativeMemory.Alloc((nuint)sizeof(T));
        if (_pointer == IntPtr.Zero) throw new OutOfMemoryException();
        *(T*)_pointer = table;
    }

    public void Dispose()
    {
        var pointer = Interlocked.Exchange(ref _pointer, IntPtr.Zero);
        if (pointer == IntPtr.Zero) return;

        // Keep the thunks alive until after the native table itself is no longer readable.
        NativeMemory.Free((void*)pointer);
        GC.KeepAlive(_delegateRoots);
        _delegateRoots = [];
    }
}
