using AppTun.Core.Configuration;

namespace AppTun.WinUI.Services;

internal interface IAppDialogService
{
    Task ShowAsync(string title, string message);
    Task<bool> ConfirmAsync(string title, string message, string primaryButtonText = "");
    Task<string?> PromptPasswordAsync(string title, string message);
    Task<RuleDefinition?> EditRuleAsync(
        RuleDefinition draft,
        bool isNew,
        IReadOnlyList<ServerProfile> servers,
        IReadOnlyCollection<string> existingRuleNames,
        IReadOnlyList<string>? preparationWarnings = null);
}
