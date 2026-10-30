namespace AppTun.Core.Configuration;

public sealed class AppPaths
{
    public string InstallationDirectory { get; }
    public string StateRootDirectory { get; }
    public string DataDirectory { get; }
    public string ConfigPath { get; }
    public string LogsDirectory { get; }
    public string LogPath { get; }
    public string NetFilterDirectory { get; }

    private AppPaths(string installationDirectory)
    {
        InstallationDirectory = NormalizeDirectory(installationDirectory, nameof(installationDirectory));
        StateRootDirectory = InstallationDirectory;
        DataDirectory = Path.Combine(StateRootDirectory, "data");
        ConfigPath = Path.Combine(DataDirectory, "config.json");
        LogsDirectory = Path.Combine(StateRootDirectory, "logs");
        LogPath = Path.Combine(LogsDirectory, "app.log");
        NetFilterDirectory = Path.Combine(InstallationDirectory, "vendor", "netfilter", "x64");
    }

    public static AppPaths DetectCurrent() =>
        Detect(GetCurrentInstallationDirectory());

    public static AppPaths Detect(string installationDirectory) =>
        new(installationDirectory);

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

    private static string NormalizeDirectory(string path, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("A directory path is required.", parameterName);
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }
}
