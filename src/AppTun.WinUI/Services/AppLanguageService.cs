using AppTun.Core.Configuration;
using Microsoft.Windows.Globalization;
using System.Globalization;

namespace AppTun.WinUI.Services;

internal static class AppLanguageService
{
    public static void Apply(LanguageMode mode)
    {
        ApplicationLanguages.PrimaryLanguageOverride = mode == LanguageMode.System
            ? GetSystemLanguageTag()
            : mode.ToLanguageTag();
    }

    private static string GetSystemLanguageTag()
    {
        var systemLanguage = CultureInfo.CurrentUICulture.Name;
        return systemLanguage.StartsWith("zh-Hans", StringComparison.OrdinalIgnoreCase)
            || systemLanguage.Equals("zh-CN", StringComparison.OrdinalIgnoreCase)
            || systemLanguage.Equals("zh-SG", StringComparison.OrdinalIgnoreCase)
            ? "zh-Hans"
            : "en";
    }
}
