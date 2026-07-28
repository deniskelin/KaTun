namespace AppTun.Core.Logging;

public enum AppLogLevel { Trace, Information, Warning, Error, Critical }

public sealed record AppLogEntry(
    DateTimeOffset Timestamp,
    AppLogLevel Level,
    string Category,
    string Message)
{
    public string TimestampText => Timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    public string DisplayLevel => Level switch
    {
        AppLogLevel.Information => "Info",
        _ => Level.ToString()
    };
    public bool IsInformational => Level is AppLogLevel.Trace or AppLogLevel.Information;
    public bool IsWarning => Level == AppLogLevel.Warning;
    public bool IsError => Level is AppLogLevel.Error or AppLogLevel.Critical;
    public string DisplayText => $"{TimestampText} [{DisplayLevel}] [{Category}] {Message}";
}

public interface ILogService
{
    IReadOnlyList<AppLogEntry> Entries { get; }
    event EventHandler<AppLogEntry>? EntryAdded;
    void Write(AppLogLevel level, string category, string message);
    void Clear();
}
