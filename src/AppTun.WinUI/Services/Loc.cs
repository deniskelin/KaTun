using Microsoft.Windows.ApplicationModel.Resources;

namespace AppTun.WinUI.Services;

internal static class Loc
{
    private static ResourceLoader? _loader;

    private static ResourceLoader Loader =>
        _loader ??= new ResourceLoader();

    public static string GetString(string key) =>
        Loader.GetString(key);

    public static string GetString(string key, params object[] args) =>
        string.Format(Loader.GetString(key), args);
}
