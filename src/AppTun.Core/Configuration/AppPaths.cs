namespace AppTun.Core.Configuration;

public enum DistributionMode
{
    Installed,
    Portable
}

public sealed class AppPaths
{
    public const string PortableMarkerFileName = "portable.flag";

    public DistributionMode Mode { get; }
    public string InstallationDirectory { get; }
    public string StateRootDirectory { get; }
    public string DataDirectory { get; }
    public string ConfigPath { get; }
    public string LogsDirectory { get; }
    public string LogPath { get; }
    public string NetFilterDirectory { get; }

    private AppPaths(
        string installationDirectory,
        string stateRootDirectory,
        DistributionMode mode)
    {
        InstallationDirectory = NormalizeDirectory(installationDirectory, nameof(installationDirectory));
        StateRootDirectory = NormalizeDirectory(stateRootDirectory, nameof(stateRootDirectory));
        Mode = mode;
        DataDirectory = Path.Combine(StateRootDirectory, "data");
        ConfigPath = Path.Combine(DataDirectory, "config.json");
        LogsDirectory = Path.Combine(StateRootDirectory, "logs");
        LogPath = Path.Combine(LogsDirectory, "app.log");
        NetFilterDirectory = Path.Combine(InstallationDirectory, "vendor", "netfilter", "x64");
    }

    public static AppPaths DetectCurrent(string? localAppDataDirectory = null) =>
        Detect(GetCurrentInstallationDirectory(), localAppDataDirectory);

    public static string GetCurrentInstallationDirectory()
    {
        var executablePath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(executablePath))
        {
            var executableDirectory = Path.GetDirectoryName(Path.GetFullPath(executablePath));
            if (!string.IsNullOrWhiteSpace(executableDirectory))
                return NormalizeDirectory(executableDirectory, nameof(Environment.ProcessPath));
        }

        return NormalizeDirectory(AppContext.BaseDirectory, nameof(AppContext.BaseDirectory));
    }

    public static AppPaths Detect(
        string installationDirectory,
        string? localAppDataDirectory = null)
    {
        var normalizedInstallation = NormalizeDirectory(
            installationDirectory,
            nameof(installationDirectory));
        if (File.Exists(Path.Combine(normalizedInstallation, PortableMarkerFileName)))
        {
            return new AppPaths(
                normalizedInstallation,
                normalizedInstallation,
                DistributionMode.Portable);
        }

        localAppDataDirectory ??= Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData);
        var normalizedLocalAppData = NormalizeDirectory(
            localAppDataDirectory,
            nameof(localAppDataDirectory));
        return new AppPaths(
            normalizedInstallation,
            Path.Combine(normalizedLocalAppData, "AppTun"),
            DistributionMode.Installed);
    }

    private static string NormalizeDirectory(string path, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("A directory path is required.", parameterName);
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }
}
