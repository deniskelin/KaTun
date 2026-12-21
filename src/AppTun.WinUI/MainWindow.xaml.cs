using System.Runtime.InteropServices;
using AppTun.Core.Configuration;
using AppTun.Core.Runtime;
using AppTun.WinUI.Infrastructure;
using AppTun.WinUI.Pages;
using AppTun.WinUI.Services;
using AppTun.WinUI.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Windowing;
using Windows.Graphics;

namespace AppTun.WinUI;

public sealed partial class MainWindow : Window
{
    private const double MinimumLogicalWidth = 720;
    private const double MinimumLogicalHeight = 540;
    private readonly AppServices _services;
    private readonly MainPage _mainPage;
    private readonly ServersPage _serversPage;
    private readonly SettingsPage _settingsPage;
    private readonly RulesPage _rulesPage;
    private readonly ConnectionsPage _connectionsPage;
    private readonly LogsPage _logsPage;
    private readonly WindowPlacementStore _windowPlacementStore;
    private readonly MainViewModel _mainViewModel;
    private readonly WindowsPrivilegeService _privilegeService;
    private readonly TrayIconService _trayIcon;
    private readonly CancellationTokenSource _automaticStartCts = new();
    private FrameworkElement? _currentPage;
    private SavedWindowPlacement? _normalPlacement;
    private int _shutdownStarted;
    private bool _shutdownComplete;
    private bool _exitRequested;
    private int _lastMinimumWidth;
    private int _lastMinimumHeight;

    internal MainWindow(AppServices services)
    {
        InitializeComponent();
        _services = services;
        _windowPlacementStore = new WindowPlacementStore(services.Paths.DataDirectory);
        _privilegeService = new WindowsPrivilegeService(services.Paths.InstallationDirectory);
        Title = "AppTun";
        var iconPath = Path.Combine(
            services.Paths.InstallationDirectory,
            "Assets",
            "AppTun.ico");
        if (File.Exists(iconPath)) AppWindow.SetIcon(iconPath);
        ApplyTheme(services.InitialConfiguration.Appearance.Theme);
        TryApplyMica();
        ConfigureTitleBar();
        RestoreWindowPlacement();

        var dispatcher = new DispatcherQueueAdapter(DispatcherQueue);
        var pickers = new WindowsFilePickerService(this);
        var dialogs = new AppDialogService(() => WindowRoot.XamlRoot, pickers, LogRuleEditorStage);
        _mainViewModel = new MainViewModel(
            services.NetworkMonitor,
            services.Session,
            services.Servers,
            services.Settings,
            dialogs,
            _privilegeService,
            services.Logs,
            dispatcher);
        var settingsViewModel = new SettingsViewModel(
            services.Settings,
            services.Runtime,
            services.NetworkMonitor,
            new ConfigTransferService(),
            pickers,
            dialogs,
            dispatcher,
            services.Rules,
            services.StartupPreferences,
            services.StartupTasks,
            services.Logs);
        var serversViewModel = new ServersViewModel(
            services.Servers,
            services.Session,
            services.NetworkMonitor,
            services.Logs,
            dialogs,
            dispatcher);
        var rulesViewModel = new RulesViewModel(
            services.Rules,
            services.Servers,
            services.Settings,
            services.NetworkMonitor,
            pickers,
            dialogs,
            dispatcher,
            LogRuleEditorStage);
        var logsViewModel = new LogsViewModel(services.Logs, new ClipboardService(), dispatcher, pickers);
        var connectionsViewModel = new ConnectionsViewModel(services.ConnectionLog, dispatcher);
        settingsViewModel.ThemeChanged += (_, mode) => ApplyTheme(mode);

        _mainPage = new MainPage(_mainViewModel);
        _serversPage = new ServersPage(serversViewModel);
        _settingsPage = new SettingsPage(settingsViewModel);
        _rulesPage = new RulesPage(rulesViewModel);
        _connectionsPage = new ConnectionsPage(connectionsViewModel);
        _logsPage = new LogsPage(logsViewModel);
        _trayIcon = new TrayIconService(services.Paths.InstallationDirectory, () =>
            _mainViewModel.RuntimeState is not RuntimeState.Stopped and not RuntimeState.Faulted);
        _trayIcon.OpenRequested += ShowFromTray;
        _trayIcon.ToggleRequested += OnTrayToggleRequested;
        _trayIcon.ExitRequested += OnTrayExitRequested;

        Navigation.SelectedItem = Navigation.MenuItems[0];
        ShowPage(_mainPage);
        WindowRoot.ActualThemeChanged += OnActualThemeChanged;
        WindowRoot.Loaded += OnWindowRootLoaded;
        AppWindow.Changed += OnAppWindowChanged;
        AppWindow.Closing += OnAppWindowClosing;
    }

    private void LogRuleEditorStage(string stage, Guid? ruleId, Exception? exception)
    {
        var context = $"stage={stage}; ruleId={ruleId?.ToString() ?? "none"}";
        var message = exception is null
            ? context
            : $"{context}{Environment.NewLine}{exception}";
        var level = exception is null
            ? Core.Logging.AppLogLevel.Information
            : Core.Logging.AppLogLevel.Error;
        _services.Logs.Write(level, "Rule editor", exception is null ? context : $"{context}; {exception.Message}");
        _services.FileLog.Write("RULE-EDITOR", message, level);
    }

    private void TryApplyMica()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            WindowRoot.Background = (Brush)Application.Current.Resources["WindowFallbackBrush"];
            return;
        }
        try
        {
            SystemBackdrop = new MicaBackdrop();
            WindowRoot.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        }
        catch
        {
            WindowRoot.Background = (Brush)Application.Current.Resources["WindowFallbackBrush"];
        }
    }

    internal void ShowFromTray()
    {
        if (_shutdownComplete) return;
        if (AppWindow.Presenter is OverlappedPresenter presenter &&
            presenter.State == OverlappedPresenterState.Minimized)
            presenter.Restore();
        AppWindow.Show();
        Activate();
    }

    internal void HideToTray()
    {
        if (_shutdownComplete) return;
        AppWindow.Hide();
    }

    internal async Task BeginAutomaticStartAsync()
    {
        _mainViewModel.Activate();
        try
        {
            var preferences = await _services.StartupPreferences.LoadAsync();
            IReadOnlyCollection<Guid>? ruleIds =
                preferences.RuleMode == StartupRuleMode.Selected
                    ? preferences.SelectedRuleIds
                    : null;
            if (ruleIds is { Count: 0 })
            {
                _mainViewModel.ShowAutomaticStartConfigurationRequired();
                _trayIcon.ShowWarning(Loc.GetString("Tray_StartupFailed"));
                return;
            }

            var execution = await StartupRetryPolicy.ExecuteAsync(
                preferences.RetryCount,
                (attempt, totalAttempts, cancellationToken) =>
                    _mainViewModel.StartAutomaticallyAsync(
                        ruleIds,
                        attempt,
                        totalAttempts,
                        cancellationToken),
                (nextAttempt, totalAttempts, delay) =>
                {
                    _mainViewModel.ShowAutomaticRetryScheduled(nextAttempt, totalAttempts, delay);
                    return Task.CompletedTask;
                },
                _automaticStartCts.Token);
            if (execution.Succeeded) return;
            _mainViewModel.ShowAutomaticStartFailed(execution.AttemptsCompleted);
            _trayIcon.ShowWarning(Loc.GetString("Tray_StartupFailed"));
        }
        catch (OperationCanceledException) when (_automaticStartCts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _services.Logs.Write(Core.Logging.AppLogLevel.Error, "Startup", ex.ToString());
            _trayIcon.ShowWarning(Loc.GetString("Tray_StartupFailed"));
        }
    }

    private async void OnTrayToggleRequested()
    {
        if (_mainViewModel.RuntimeState is RuntimeState.Stopped or RuntimeState.Faulted &&
            !_privilegeService.IsAdministrator)
            ShowFromTray();
        if (_mainViewModel.HasActiveTerminalSessions) ShowFromTray();
        try { await _mainViewModel.ToggleFromTrayAsync(); }
        catch (Exception ex) { _services.Logs.Write(Core.Logging.AppLogLevel.Error, "Tray", ex.Message); }
    }

    private void OnTrayExitRequested()
    {
        if (_mainViewModel.HasActiveTerminalSessions) ShowFromTray();
        _exitRequested = true;
        Close();
    }

    private void ApplyTheme(ThemeMode mode)
    {
        WindowRoot.RequestedTheme = mode switch
        {
            ThemeMode.Light => ElementTheme.Light,
            ThemeMode.Dark => ElementTheme.Dark,
            _ => ElementTheme.Default
        };
        UpdateTitleBarColors(WindowRoot.ActualTheme);
    }

    private void ConfigureTitleBar()
    {
        UpdateTitleBarColors(WindowRoot.ActualTheme);
    }

    private void OnActualThemeChanged(FrameworkElement sender, object args) =>
        UpdateTitleBarColors(sender.ActualTheme);

    private void UpdateTitleBarColors(ElementTheme theme)
    {
        var dark = theme == ElementTheme.Dark;
        var background = dark
            ? Windows.UI.Color.FromArgb(0xFF, 0x20, 0x20, 0x20)
            : Windows.UI.Color.FromArgb(0xFF, 0xF3, 0xF3, 0xF3);
        var foreground = dark ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black;
        var inactive = Windows.UI.Color.FromArgb(dark ? (byte)0x99 : (byte)0x73,
            dark ? (byte)0xFF : (byte)0x00,
            dark ? (byte)0xFF : (byte)0x00,
            dark ? (byte)0xFF : (byte)0x00);
        var hover = dark
            ? Windows.UI.Color.FromArgb(0xFF, 0x3A, 0x3A, 0x3A)
            : Windows.UI.Color.FromArgb(0xFF, 0xE5, 0xE5, 0xE5);
        var pressed = dark
            ? Windows.UI.Color.FromArgb(0xFF, 0x45, 0x45, 0x45)
            : Windows.UI.Color.FromArgb(0xFF, 0xDA, 0xDA, 0xDA);
        var titleBar = AppWindow.TitleBar;
        titleBar.BackgroundColor = background;
        titleBar.InactiveBackgroundColor = background;
        titleBar.ButtonBackgroundColor = background;
        titleBar.ButtonInactiveBackgroundColor = background;
        titleBar.ForegroundColor = foreground;
        titleBar.InactiveForegroundColor = inactive;
        titleBar.ButtonForegroundColor = foreground;
        titleBar.ButtonInactiveForegroundColor = inactive;
        titleBar.ButtonHoverForegroundColor = foreground;
        titleBar.ButtonPressedForegroundColor = foreground;
        titleBar.ButtonHoverBackgroundColor = hover;
        titleBar.ButtonPressedBackgroundColor = pressed;
    }

    private void RestoreWindowPlacement()
    {
        const double defaultLogicalWidth = 980;
        const double defaultLogicalHeight = 680;
        var saved = _windowPlacementStore.Load();
        var area = saved is null
            ? DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary)
            : DisplayArea.GetFromPoint(
                new PointInt32(
                    saved.X + (int)Math.Round(saved.LogicalWidth * saved.Scale / 2),
                    saved.Y + (int)Math.Round(saved.LogicalHeight * saved.Scale / 2)),
                DisplayAreaFallback.Nearest);
        var work = area.WorkArea;
        var initialX = saved?.X ?? work.X;
        var initialY = saved?.Y ?? work.Y;
        AppWindow.Move(new PointInt32(
            Math.Clamp(initialX, work.X, work.X + Math.Max(0, work.Width - 80)),
            Math.Clamp(initialY, work.Y, work.Y + Math.Max(0, work.Height - 80))));

        var scale = GetWindowScale();
        var logicalWidth = saved?.LogicalWidth ?? defaultLogicalWidth;
        var logicalHeight = saved?.LogicalHeight ?? defaultLogicalHeight;
        var maximumWidth = Math.Max(480, (int)Math.Floor(work.Width * 0.90));
        var maximumHeight = Math.Max(360, (int)Math.Floor(work.Height * 0.88));
        var width = Math.Clamp((int)Math.Round(logicalWidth * scale),
            Math.Min((int)Math.Round(MinimumLogicalWidth * scale), maximumWidth),
            maximumWidth);
        var height = Math.Clamp((int)Math.Round(logicalHeight * scale),
            Math.Min((int)Math.Round(MinimumLogicalHeight * scale), maximumHeight),
            maximumHeight);
        var x = saved is null
            ? work.X + (work.Width - width) / 2
            : Math.Clamp(saved.X, work.X, work.X + Math.Max(0, work.Width - width));
        var y = saved is null
            ? work.Y + (work.Height - height) / 2
            : Math.Clamp(saved.Y, work.Y, work.Y + Math.Max(0, work.Height - height));

        UpdatePreferredMinimumSize(scale, work);

        AppWindow.MoveAndResize(new RectInt32(x, y, width, height));
        CaptureNormalPlacement();
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (args.DidPositionChange || args.DidSizeChange || args.DidPresenterChange)
        {
            UpdatePreferredMinimumSize();
            CaptureNormalPlacement();
        }
    }

    private void OnWindowRootLoaded(object sender, RoutedEventArgs e)
    {
        WindowRoot.Loaded -= OnWindowRootLoaded;
        if (WindowRoot.XamlRoot is not null)
            WindowRoot.XamlRoot.Changed += OnXamlRootChanged;
        UpdatePreferredMinimumSize();
    }

    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) =>
        UpdatePreferredMinimumSize();

    private void UpdatePreferredMinimumSize()
    {
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest);
        UpdatePreferredMinimumSize(GetWindowScale(), area.WorkArea);
    }

    private void UpdatePreferredMinimumSize(double scale, RectInt32 work)
    {
        if (AppWindow.Presenter is not OverlappedPresenter presenter) return;
        var minimumWidth = Math.Min(
            (int)Math.Round(MinimumLogicalWidth * scale),
            Math.Max(480, work.Width - 32));
        var minimumHeight = Math.Min(
            (int)Math.Round(MinimumLogicalHeight * scale),
            Math.Max(360, work.Height - 32));
        if (minimumWidth == _lastMinimumWidth && minimumHeight == _lastMinimumHeight) return;
        presenter.PreferredMinimumWidth = minimumWidth;
        presenter.PreferredMinimumHeight = minimumHeight;
        _lastMinimumWidth = minimumWidth;
        _lastMinimumHeight = minimumHeight;
    }

    private void CaptureNormalPlacement()
    {
        if (AppWindow.Presenter is OverlappedPresenter { State: not OverlappedPresenterState.Restored })
            return;
        var scale = GetWindowScale();
        _normalPlacement = new SavedWindowPlacement(
            AppWindow.Position.X,
            AppWindow.Position.Y,
            AppWindow.Size.Width / scale,
            AppWindow.Size.Height / scale,
            scale);
    }

    private double GetWindowScale()
    {
        var rasterizationScale = WindowRoot.XamlRoot?.RasterizationScale ?? 0;
        if (rasterizationScale > 0) return rasterizationScale;
        var windowHandle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var dpi = GetDpiForWindow(windowHandle);
        return dpi == 0 ? 1 : dpi / 96d;
    }

    private void OnNavigationSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItemContainer?.Tag is not string tag) return;
        ShowPage(tag switch
        {
            "Servers" => _serversPage,
            "Settings" => _settingsPage,
            "Rules" => _rulesPage,
            "Connections" => _connectionsPage,
            "Logs" => _logsPage,
            _ => _mainPage
        });
    }

    private void ShowPage(FrameworkElement page)
    {
        if (ReferenceEquals(_currentPage, page)) return;
        PageHost.Children.Clear();
        PageHost.Children.Add(page);
        _currentPage = page;
    }

    private async void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_shutdownComplete) return;
        if (!_exitRequested &&
            _mainViewModel.RuntimeState is not RuntimeState.Stopped and not RuntimeState.Faulted)
        {
            args.Cancel = true;
            HideToTray();
            return;
        }
        args.Cancel = true;
        if (Interlocked.Exchange(ref _shutdownStarted, 1) != 0) return;
        try
        {
            if (!await _mainViewModel.PrepareForShutdownAsync())
            {
                _exitRequested = false;
                Interlocked.Exchange(ref _shutdownStarted, 0);
                ShowFromTray();
                return;
            }
            if (_normalPlacement is not null)
            {
                try { _windowPlacementStore.Save(_normalPlacement); }
                catch (Exception ex) { _services.Logs.Write(Core.Logging.AppLogLevel.Warning, "Window", ex.Message); }
            }
            _automaticStartCts.Cancel();
            await _services.DisposeAsync();
            WindowRoot.ActualThemeChanged -= OnActualThemeChanged;
            WindowRoot.Loaded -= OnWindowRootLoaded;
            if (WindowRoot.XamlRoot is not null)
                WindowRoot.XamlRoot.Changed -= OnXamlRootChanged;
            AppWindow.Changed -= OnAppWindowChanged;
            _mainPage.Dispose();
            _serversPage.Dispose();
            _settingsPage.Dispose();
            _rulesPage.Dispose();
            _connectionsPage.Dispose();
            _logsPage.Dispose();
            _trayIcon.OpenRequested -= ShowFromTray;
            _trayIcon.ToggleRequested -= OnTrayToggleRequested;
            _trayIcon.ExitRequested -= OnTrayExitRequested;
            _trayIcon.Dispose();
            _automaticStartCts.Dispose();
            _shutdownComplete = true;
            Close();
        }
        catch (Exception ex)
        {
            try
            {
                _services.Logs.Write(Core.Logging.AppLogLevel.Critical, "Shutdown", ex.ToString());
                _services.FileLog.Write("SHUTDOWN", ex.ToString(), Core.Logging.AppLogLevel.Critical);
            }
            catch { }
            _trayIcon.ShowWarning(Loc.GetString("Tray_ShutdownFailed"));
            ShowFromTray();
            _exitRequested = false;
            Interlocked.Exchange(ref _shutdownStarted, 0);
        }
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr window);
}
