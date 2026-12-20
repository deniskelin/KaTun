using AppTun.Core.Configuration;
using AppTun.Core.Driver;
using AppTun.Core.Logging;
using AppTun.Core.Monitoring;
using AppTun.Core.Runtime;
using AppTun.Core.Rules;
using AppTun.WinUI.Services;

namespace AppTun.WinUI;

internal sealed class AppServices : IAsyncDisposable
{
    private int _started;
    private readonly SemaphoreSlim _disposeGate = new(1, 1);
    private bool _networkMonitorDisposed;
    private bool _terminalProcessesDisposed;
    private bool _runtimeDisposed;
    private bool _disposed;

    public AppPaths Paths { get; }
    public ISettingsService Settings { get; }
    public AppConfig InitialConfiguration { get; }
    public AppTunRuntime Runtime { get; }
    public ITerminalProcessTreeService TerminalProcesses { get; }
    public INetworkMonitorService NetworkMonitor { get; }
    public IAppTunSessionService Session { get; }
    public IServerService Servers { get; }
    public IRuleService Rules { get; }
    public RuntimeLogService Logs { get; }
    public FileLogService FileLog { get; }
    public ConnectionLogService ConnectionLog { get; }
    public StartupPreferencesStore StartupPreferences { get; }
    public WindowsStartupTaskService StartupTasks { get; }

    public AppServices()
    {
        Paths = AppPaths.DetectCurrent();
        var store = new ConfigStore(Paths.ConfigPath);
        Settings = new SettingsService(store);
        Exception? configurationError = null;
        try { InitialConfiguration = store.Load(); }
        catch (Exception ex)
        {
            InitialConfiguration = new AppConfig();
            configurationError = ex;
        }
        var nativePath = Environment.GetEnvironmentVariable("APPTUN_NETFILTER_DIR")
            ?? Paths.NetFilterDirectory;
        TerminalProcesses = new WindowsTerminalProcessTreeService();
        FileLog = new FileLogService(Paths.LogPath);
        ConnectionLog = new ConnectionLogService(Path.Combine(Paths.LogsDirectory, "connections.jsonl"));
        Runtime = new AppTunRuntime(new NetFilterSdkAdapter(nativePath), TerminalProcesses, ConnectionLog);
        NetworkMonitor = new RuntimeNetworkMonitorService(Runtime);
        Session = new AppTunSessionService(Runtime, Settings, TerminalProcesses);
        Servers = new ServerService(Settings, Runtime);
        Rules = new RuleService(Settings, Runtime);
        Logs = new RuntimeLogService(Runtime, FileLog);
        StartupPreferences = new StartupPreferencesStore(
            Path.Combine(Paths.DataDirectory, "startup.json"));
        StartupTasks = new WindowsStartupTaskService(Paths.InstallationDirectory);
        if (configurationError is not null)
        {
            Logs.Write(AppLogLevel.Warning, "Configuration",
                $"Saved settings could not be loaded; safe defaults are active. {configurationError.Message}");
            Logs.Write(AppLogLevel.Warning, "CONFIG-ERROR", configurationError.ToString());
        }
    }

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;
        NetworkMonitor.StartAsync().GetAwaiter().GetResult();
        Logs.Write(AppLogLevel.Information, "Lifecycle", "AppTun initialized.");
    }

    public async ValueTask DisposeAsync()
    {
        await _disposeGate.WaitAsync();
        try
        {
            if (_disposed) return;
            if (!_networkMonitorDisposed)
            {
                await NetworkMonitor.DisposeAsync();
                _networkMonitorDisposed = true;
            }
            if (!_terminalProcessesDisposed)
            {
                await TerminalProcesses.CloseAllAsync();
            }
            if (!_runtimeDisposed)
            {
                await Runtime.DisposeAsync();
                _runtimeDisposed = true;
            }
            if (!_terminalProcessesDisposed)
            {
                await TerminalProcesses.DisposeAsync();
                _terminalProcessesDisposed = true;
            }
            Logs.Write(AppLogLevel.Information, "Lifecycle", "AppTun exited normally.");
            Logs.Dispose();
            FileLog.Dispose();
            ConnectionLog.Dispose();
            _disposed = true;
        }
        finally
        {
            _disposeGate.Release();
        }
    }
}
