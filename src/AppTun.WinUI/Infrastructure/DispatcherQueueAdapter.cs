using Microsoft.UI.Dispatching;

namespace AppTun.WinUI.Infrastructure;

internal sealed class DispatcherQueueAdapter(DispatcherQueue dispatcherQueue) : IUiDispatcher
{
    public bool HasThreadAccess => dispatcherQueue.HasThreadAccess;

    public void Enqueue(Action action)
    {
        if (dispatcherQueue.HasThreadAccess)
        {
            action();
            return;
        }

        if (!dispatcherQueue.TryEnqueue(() => action()))
            throw new InvalidOperationException("The UI dispatcher is shutting down.");
    }
}
