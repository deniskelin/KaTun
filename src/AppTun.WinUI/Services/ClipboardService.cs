using Windows.ApplicationModel.DataTransfer;

namespace AppTun.WinUI.Services;

internal sealed class ClipboardService : IClipboardService
{
    public void SetText(string text)
    {
        var package = new DataPackage();
        package.SetText(text);
        Clipboard.SetContent(package);
        Clipboard.Flush();
    }
}
