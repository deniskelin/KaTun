namespace AppTun.WinUI.Infrastructure;

internal interface IUiDispatcher
{
    bool HasThreadAccess { get; }
    void Enqueue(Action action);
}
