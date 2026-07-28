using AppTun.Core.Configuration;
using AppTun.WinUI.Dialogs;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace AppTun.WinUI.Services;

internal sealed class AppDialogService(
    Func<XamlRoot?> xamlRoot,
    IFilePickerService filePicker,
    Action<string, Guid?, Exception?>? diagnostic = null) : IAppDialogService
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public Task ShowAsync(string title, string message) =>
        ShowCoreAsync(new ContentDialog
        {
            Title = title,
            Content = WrappedText(message),
            CloseButtonText = Loc.GetString("Dialog_OK"),
            DefaultButton = ContentDialogButton.Close
        });

    public async Task<bool> ConfirmAsync(string title, string message, string primaryButtonText = "")
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = WrappedText(message),
            PrimaryButtonText = string.IsNullOrEmpty(primaryButtonText)
                ? Loc.GetString("Dialog_Continue")
                : primaryButtonText,
            CloseButtonText = Loc.GetString("Dialog_Cancel"),
            DefaultButton = ContentDialogButton.Close
        };
        return await ShowCoreAsync(dialog) == ContentDialogResult.Primary;
    }

    public async Task<string?> PromptPasswordAsync(string title, string message)
    {
        var password = new PasswordBox
        {
            Header = Loc.GetString("Dialog_BackupPassword"),
            PasswordRevealMode = PasswordRevealMode.Peek
        };
        var content = new StackPanel { Spacing = 12 };
        content.Children.Add(WrappedText(message));
        content.Children.Add(password);
        var dialog = new ContentDialog
        {
            Title = title,
            Content = content,
            PrimaryButtonText = Loc.GetString("Dialog_Continue"),
            CloseButtonText = Loc.GetString("Dialog_Cancel"),
            DefaultButton = ContentDialogButton.Primary
        };
        return await ShowCoreAsync(dialog) == ContentDialogResult.Primary ? password.Password : null;
    }

    public async Task<RuleDefinition?> EditRuleAsync(
        RuleDefinition draft,
        bool isNew,
        IReadOnlyList<ServerProfile> servers,
        IReadOnlyCollection<string> existingRuleNames,
        IReadOnlyList<string>? preparationWarnings = null)
    {
        RuleEditorDialog? dialog = null;
        try
        {
            Log("dialog construction started", draft.Id);
            dialog = new RuleEditorDialog(
                filePicker,
                draft,
                isNew,
                servers,
                existingRuleNames,
                preparationWarnings ?? [],
                diagnostic);
            Log("dialog constructed", draft.Id);
            var result = await ShowCoreAsync(dialog);
            Log("dialog closed", draft.Id);
            return result == ContentDialogResult.Primary ? dialog.Result : null;
        }
        catch (Exception ex)
        {
            Log("dialog construction or display failed", draft.Id, ex);
            throw;
        }
        finally
        {
            dialog?.Dispose();
            Log("dialog disposed", draft.Id);
        }
    }

    private async Task<ContentDialogResult> ShowCoreAsync(ContentDialog dialog)
    {
        await _gate.WaitAsync();
        try
        {
            var root = xamlRoot()
                ?? throw new InvalidOperationException("The application window is not ready to show a dialog.");
            if (dialog.XamlRoot is not null && !ReferenceEquals(dialog.XamlRoot, root))
                throw new InvalidOperationException("A dialog cannot be moved between application windows.");
            dialog.XamlRoot = root;
            return await dialog.ShowAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    private static TextBlock WrappedText(string message) => new()
    {
        Text = message,
        TextWrapping = TextWrapping.Wrap,
        MaxWidth = 520
    };

    private void Log(string stage, Guid ruleId, Exception? exception = null)
    {
        try { diagnostic?.Invoke(stage, ruleId, exception); }
        catch (Exception loggerException)
        {
            System.Diagnostics.Trace.TraceError(
                $"Dialog diagnostic callback failed at '{stage}': {loggerException}");
        }
    }
}
