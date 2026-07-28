using Microsoft.UI.Xaml;
using Microsoft.Windows.Storage.Pickers;

namespace AppTun.WinUI.Services;

internal sealed class WindowsFilePickerService(Window window) : IFilePickerService
{
    public async Task<string?> PickExecutableAsync()
    {
        var picker = new FileOpenPicker(window.AppWindow.Id)
        {
            Title = Loc.GetString("Picker_ChooseExecutable"),
            CommitButtonText = Loc.GetString("Picker_Select"),
            SettingsIdentifier = "AppTunExecutableRule"
        };
        picker.FileTypeFilter.Add(".exe");
        return (await picker.PickSingleFileAsync())?.Path;
    }

    public async Task<IReadOnlyList<string>> PickExecutablesAsync()
    {
        var picker = new FileOpenPicker(window.AppWindow.Id)
        {
            Title = Loc.GetString("Picker_ChooseExecutables"),
            CommitButtonText = Loc.GetString("Picker_Add"),
            SettingsIdentifier = "AppTunExecutableMatchers"
        };
        picker.FileTypeFilter.Add(".exe");
        return (await picker.PickMultipleFilesAsync()).Select(file => file.Path).ToArray();
    }

    public async Task<string?> PickFolderAsync()
    {
        var picker = new FolderPicker(window.AppWindow.Id)
        {
            Title = Loc.GetString("Picker_ChooseFolder"),
            CommitButtonText = Loc.GetString("Picker_Select"),
            SettingsIdentifier = "AppTunDirectoryRule"
        };
        return (await picker.PickSingleFolderAsync())?.Path;
    }

    public async Task<string?> PickConfigurationToOpenAsync()
    {
        var picker = new FileOpenPicker(window.AppWindow.Id)
        {
            Title = Loc.GetString("Picker_ImportConfig"),
            CommitButtonText = Loc.GetString("Picker_Import"),
            SettingsIdentifier = "AppTunConfigurationImport"
        };
        picker.FileTypeFilter.Add(".apptun");
        return (await picker.PickSingleFileAsync())?.Path;
    }

    public async Task<string?> PickConfigurationToSaveAsync()
    {
        var picker = new FileSavePicker(window.AppWindow.Id)
        {
            Title = Loc.GetString("Picker_ExportConfig"),
            CommitButtonText = Loc.GetString("Picker_Export"),
            DefaultFileExtension = ".apptun",
            SuggestedFileName = Loc.GetString("Picker_ConfigFileName"),
            ShowOverwritePrompt = true,
            SettingsIdentifier = "AppTunConfigurationExport"
        };
        picker.FileTypeChoices.Add(Loc.GetString("Picker_ConfigFileType"), [".apptun"]);
        return (await picker.PickSaveFileAsync())?.Path;
    }

    public async Task<string?> PickLogExportPathAsync()
    {
        var picker = new FileSavePicker(window.AppWindow.Id)
        {
            Title = Loc.GetString("Picker_ExportLogs"),
            CommitButtonText = Loc.GetString("Picker_Export"),
            DefaultFileExtension = ".log",
            SuggestedFileName = Loc.GetString("Picker_LogFileName", DateTime.Now.ToString("yyyyMMdd-HHmmss")),
            ShowOverwritePrompt = true,
            SettingsIdentifier = "AppTunLogExport"
        };
        picker.FileTypeChoices.Add(Loc.GetString("Picker_LogFileType"), [".log"]);
        picker.FileTypeChoices.Add(Loc.GetString("Picker_TextFileType"), [".txt"]);
        return (await picker.PickSaveFileAsync())?.Path;
    }
}
