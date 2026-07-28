using AppTun.WinUI.Services;
using Microsoft.UI.Xaml;

namespace AppTun.WinUI;

public partial class App : Application
{
    private MainWindow? _window;
    private SingleInstanceCoordinator? _singleInstance;
    internal static AppServices Services { get; } = new();

    public App()
    {
        ApplyLanguageSettings();
        InitializeComponent();
        UnhandledException += OnUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnAppDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    private static void ApplyLanguageSettings()
    {
        try
        {
            AppLanguageService.Apply(Services.InitialConfiguration.Appearance.Language);
        }
        catch (Exception ex)
        {
            Services.Logs.Write(Core.Logging.AppLogLevel.Warning, "Language", ex.Message);
            Services.FileLog.Write("LANGUAGE", ex.ToString(), Core.Logging.AppLogLevel.Warning);
        }
    }

    private static void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs args)
    {
        Services.Logs.Write(Core.Logging.AppLogLevel.Critical, "UI", args.Exception.ToString());
        Services.FileLog.Write("UI-FATAL", args.Exception.ToString(), Core.Logging.AppLogLevel.Critical);
        // Unknown UI failures remain unhandled. This hook is diagnostic only.
    }

    private static void OnAppDomainUnhandledException(object sender, System.UnhandledExceptionEventArgs args)
    {
        var details = args.ExceptionObject is Exception exception
            ? exception.ToString()
            : args.ExceptionObject?.ToString() ?? "Unknown AppDomain exception.";
        Services.FileLog.Write(
            "APPDOMAIN-FATAL",
            $"IsTerminating={args.IsTerminating}{Environment.NewLine}{details}",
            Core.Logging.AppLogLevel.Critical);
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs args)
    {
        Services.FileLog.Write(
            "TASK-UNOBSERVED",
            args.Exception.ToString(),
            Core.Logging.AppLogLevel.Error);
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var arguments = Environment.GetCommandLineArgs();
        if (WindowsStartupTaskService.TryHandleElevatedCommand(arguments, out var exitCode))
        {
            Environment.ExitCode = exitCode;
            Exit();
            return;
        }

        _singleInstance = SingleInstanceCoordinator.Acquire();
        if (!_singleInstance.IsPrimary)
        {
            Exit();
            return;
        }

        var automaticStart = arguments.Any(argument =>
            string.Equals(argument, "--autostart", StringComparison.OrdinalIgnoreCase));
        Services.Start();
        _window = new MainWindow(Services);
        _singleInstance.StartListening(() =>
            _window.DispatcherQueue.TryEnqueue(_window.ShowFromTray));
        _window.Activate();
        if (automaticStart)
        {
            _window.HideToTray();
            _ = _window.BeginAutomaticStartAsync();
        }
    }
}
