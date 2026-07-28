namespace AppTun.WinUI.Services;

internal interface IFilePickerService
{
    Task<string?> PickExecutableAsync();
    Task<IReadOnlyList<string>> PickExecutablesAsync();
    Task<string?> PickFolderAsync();
    Task<string?> PickConfigurationToOpenAsync();
    Task<string?> PickConfigurationToSaveAsync();
    Task<string?> PickLogExportPathAsync();
}
