using System.Windows.Input;

namespace AppTun.WinUI.ViewModels;

internal sealed class RelayCommand(Action execute, Func<bool>? canExecute = null) : ICommand
{
    public event EventHandler? CanExecuteChanged;
    public bool CanExecute(object? parameter) => canExecute?.Invoke() ?? true;
    public void Execute(object? parameter) => execute();
    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

internal sealed class AsyncRelayCommand(
    Func<Task> execute,
    Func<bool>? canExecute = null,
    Func<Exception, Task>? reportException = null) : ICommand
{
    private int _executing;
    public event EventHandler? CanExecuteChanged;
    public bool CanExecute(object? parameter) => Volatile.Read(ref _executing) == 0 && (canExecute?.Invoke() ?? true);

    public async void Execute(object? parameter)
    {
        try { await ExecuteAsync(parameter); }
        catch (Exception ex) { await ReportSafelyAsync(ex); }
    }

    internal async Task ExecuteAsync(object? parameter = null)
    {
        if (!CanExecute(parameter) || Interlocked.Exchange(ref _executing, 1) != 0) return;
        RaiseCanExecuteChanged();
        try
        {
            await execute();
        }
        catch (Exception ex)
        {
            await ReportSafelyAsync(ex);
        }
        finally
        {
            Interlocked.Exchange(ref _executing, 0);
            RaiseCanExecuteChanged();
        }
    }

    private async Task ReportSafelyAsync(Exception ex)
    {
        if (reportException is null)
        {
            System.Diagnostics.Trace.TraceError($"Async command failed: {ex}");
            return;
        }
        try { await reportException(ex); }
        catch (Exception reporterException)
        {
            System.Diagnostics.Trace.TraceError(
                $"Async command reporter failed: {reporterException}{Environment.NewLine}Original command failure: {ex}");
        }
    }

    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}
