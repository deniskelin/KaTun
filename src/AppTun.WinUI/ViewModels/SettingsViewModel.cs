using System.Windows.Input;
using System.Collections.ObjectModel;
using AppTun.Core.Configuration;
using AppTun.Core.Logging;
using AppTun.Core.Monitoring;
using AppTun.Core.Rules;
using AppTun.Core.Runtime;
using AppTun.WinUI.Infrastructure;
using AppTun.WinUI.Services;
using Microsoft.UI.Xaml.Controls;

namespace AppTun.WinUI.ViewModels;

internal sealed record LanguageOption(LanguageMode Value, string Label);
internal sealed record StartupRuleModeOption(StartupRuleMode Value, string Label);

internal sealed class StartupRuleOption(
    Guid id,
    string name,
    bool enabled,
    bool selected) : ObservableObject
{
    private bool _selected = selected;
    public Guid Id { get; } = id;
    public string Name { get; } = name;
    public bool Enabled { get; } = enabled;
    public bool Selected
    {
        get => _selected;
        set
        {
            if (!Enabled) value = false;
            SetProperty(ref _selected, value);
        }
    }
}

internal sealed class SettingsViewModel : ObservableObject, IDisposable
{
    private readonly ISettingsService _settings;
    private readonly AppTunRuntime _runtime;
    private readonly INetworkMonitorService _monitor;
    private readonly ConfigTransferService _transfer;
    private readonly IFilePickerService _pickers;
    private readonly IAppDialogService _dialogs;
    private readonly IUiDispatcher _dispatcher;
    private readonly IRuleService _rules;
    private readonly StartupPreferencesStore _startupPreferences;
    private readonly WindowsStartupTaskService _startupTasks;
    private readonly ILogService _logs;
    private readonly AsyncRelayCommand _saveCommand;
    private readonly AsyncRelayCommand _importCommand;
    private readonly AsyncRelayCommand _exportCommand;
    private readonly AsyncRelayCommand _languageChangeCommand;
    private AppConfig _configuration = new();
    private bool _subscribed;
    private string _selectedTheme = nameof(ThemeMode.System);
    private string _selectedUdpPolicy = nameof(UdpPolicy.Direct);
    private string _selectedHttpUdpPolicy = nameof(UdpPolicy.Direct);
    private string _selectedDnsProvider = nameof(DnsProvider.System);
    private string _selectedDnsTransport = nameof(DnsTransport.Direct);
    private string _customDns = string.Empty;
    private double _connectTimeout = 10;
    private double _idleTimeout = 120;
    private bool _resolveTlsServerName = true;
    private string _serverTestHost = "example.com";
    private double _serverTestPort = 443;
    private double _startupRetryCount = StartupRetryPolicy.DefaultRetryCount;
    private bool _statusOpen;
    private string _statusMessage = string.Empty;
    private InfoBarSeverity _statusSeverity = InfoBarSeverity.Informational;
    private bool _isConfigurationEditable = true;
    private LanguageOption _selectedLanguage = null!;
    private LanguageMode _startupLanguage;
    private LanguageMode _savedLanguage;
    private bool _languageInitialized;
    private bool _languageChangeInProgress;
    private bool _languageStatusVisible;
    private bool _startWithWindows;
    private bool _startupInitialized;
    private bool _startupChangeInProgress;
    private StartupRuleModeOption _selectedStartupRuleMode = null!;
    private bool _applyingConfiguration;
    private bool _themePreviewDirty;

    public SettingsViewModel(
        ISettingsService settings,
        AppTunRuntime runtime,
        INetworkMonitorService monitor,
        ConfigTransferService transfer,
        IFilePickerService pickers,
        IAppDialogService dialogs,
        IUiDispatcher dispatcher,
        IRuleService rules,
        StartupPreferencesStore startupPreferences,
        WindowsStartupTaskService startupTasks,
        ILogService logs)
    {
        _settings = settings;
        _runtime = runtime;
        _monitor = monitor;
        _transfer = transfer;
        _pickers = pickers;
        _dialogs = dialogs;
        _dispatcher = dispatcher;
        _rules = rules;
        _startupPreferences = startupPreferences;
        _startupTasks = startupTasks;
        _logs = logs;
        _saveCommand = new AsyncRelayCommand(
            async () => { _ = await SaveAsync(true); },
            () => IsConfigurationEditable && !_languageChangeInProgress && !_startupChangeInProgress);
        _importCommand = new AsyncRelayCommand(
            ImportAsync,
            () => IsConfigurationEditable && !_languageChangeInProgress);
        _exportCommand = new AsyncRelayCommand(
            ExportAsync,
            () => !_languageChangeInProgress);
        AvailableLanguages =
        [
            new LanguageOption(LanguageMode.System, Loc.GetString("Language_FollowSystem")),
            new LanguageOption(LanguageMode.English, "en"),
            new LanguageOption(LanguageMode.SimplifiedChinese, "zh-Hans")
        ];
        _selectedLanguage = AvailableLanguages[0];
        _languageChangeCommand = new AsyncRelayCommand(SaveSelectedLanguageAsync);
        StartupRuleModes =
        [
            new StartupRuleModeOption(StartupRuleMode.AllEnabled, Loc.GetString("StartupRules_AllEnabled")),
            new StartupRuleModeOption(StartupRuleMode.Selected, Loc.GetString("StartupRules_Selected"))
        ];
        _selectedStartupRuleMode = StartupRuleModes[0];
    }

    public event EventHandler<ThemeMode>? ThemeChanged;
    public IReadOnlyList<string> ThemeModes { get; } = Enum.GetNames<ThemeMode>();
    public IReadOnlyList<string> UdpPolicies { get; } = Enum.GetNames<UdpPolicy>();
    public IReadOnlyList<string> HttpUdpPolicies { get; } = [nameof(UdpPolicy.Direct), nameof(UdpPolicy.Block)];
    public IReadOnlyList<string> DnsProviders { get; } = Enum.GetNames<DnsProvider>();
    public IReadOnlyList<string> DnsTransports { get; } = Enum.GetNames<DnsTransport>();
    public IReadOnlyList<LanguageOption> AvailableLanguages { get; }
    public IReadOnlyList<StartupRuleModeOption> StartupRuleModes { get; }
    public ObservableCollection<StartupRuleOption> StartupRules { get; } = [];
    public LanguageOption SelectedLanguage
    {
        get => _selectedLanguage;
        set
        {
            if (!SetProperty(ref _selectedLanguage, value)) return;
            if (_languageInitialized) _languageChangeCommand.Execute(null);
        }
    }
    public bool IsLanguageSelectionEnabled => _languageInitialized && !_languageChangeInProgress;
    public bool StartWithWindows
    {
        get => _startWithWindows;
        set
        {
            if (!SetProperty(ref _startWithWindows, value)) return;
            if (_startupInitialized) _ = ChangeStartupTaskAsync(value);
        }
    }
    public bool IsStartupControlEnabled => _startupInitialized && !_startupChangeInProgress;
    public StartupRuleModeOption SelectedStartupRuleMode
    {
        get => _selectedStartupRuleMode;
        set
        {
            if (!SetProperty(ref _selectedStartupRuleMode, value)) return;
            OnPropertyChanged(nameof(IsCustomStartupRuleSelection));
        }
    }
    public bool IsCustomStartupRuleSelection =>
        SelectedStartupRuleMode.Value == StartupRuleMode.Selected;
    public double StartupRetryCount
    {
        get => _startupRetryCount;
        set => SetProperty(ref _startupRetryCount, value);
    }

    private async Task SaveSelectedLanguageAsync()
    {
        if (!_languageInitialized) return;
        var requested = SelectedLanguage.Value;
        if (requested == _savedLanguage)
        {
            UpdateLanguageRestartStatus();
            return;
        }

        var previous = _savedLanguage;
        SetLanguageChangeInProgress(true);
        _configuration.Appearance.Language = requested;
        try
        {
            var updated = await _settings.UpdateAsync(config => config.Appearance.Language = requested);
            _configuration.Appearance.Language = updated.Appearance.Language;
            _savedLanguage = updated.Appearance.Language;
            UpdateLanguageRestartStatus();
        }
        catch (Exception ex)
        {
            _logs.Write(AppLogLevel.Error, "Settings", $"Language preference save failed: {ex}");
            _configuration.Appearance.Language = previous;
            SetSelectedLanguage(previous);
            ShowStatus(
                Loc.GetString("SettingsVM_LanguageSaveFailedGeneric"),
                InfoBarSeverity.Error);
        }
        finally
        {
            SetLanguageChangeInProgress(false);
        }
    }

    private void UpdateLanguageRestartStatus()
    {
        if (_savedLanguage != _startupLanguage)
        {
            ShowStatus(
                Loc.GetString("SettingsVM_LanguageRestartRequired"),
                InfoBarSeverity.Informational);
            _languageStatusVisible = true;
        }
        else if (_languageStatusVisible)
        {
            StatusOpen = false;
            _languageStatusVisible = false;
        }
    }

    private void SetSelectedLanguage(LanguageMode language)
    {
        var initialized = _languageInitialized;
        _languageInitialized = false;
        SelectedLanguage = AvailableLanguages.First(option => option.Value == language);
        _languageInitialized = initialized;
    }

    private void SetLanguageChangeInProgress(bool value)
    {
        if (_languageChangeInProgress == value) return;
        _languageChangeInProgress = value;
        OnPropertyChanged(nameof(IsLanguageSelectionEnabled));
        _saveCommand.RaiseCanExecuteChanged();
        _importCommand.RaiseCanExecuteChanged();
        _exportCommand.RaiseCanExecuteChanged();
    }

    private async Task ChangeStartupTaskAsync(bool enabled)
    {
        var previous = !enabled;
        SetStartupChangeInProgress(true);
        try
        {
            if (enabled)
            {
                var confirmed = await _dialogs.ConfirmAsync(
                    Loc.GetString("Startup_AdminTitle"),
                    Loc.GetString("Startup_AdminMessage"),
                    Loc.GetString("Startup_ConfigureButton"));
                if (!confirmed)
                {
                    SetStartWithWindows(previous);
                    return;
                }
                await SaveStartupPreferencesAsync();
            }
            await _startupTasks.ConfigureAsync(enabled);
            if (enabled && _startupTasks.GetState() != StartupTaskState.Enabled)
                throw new InvalidOperationException("The startup task was not registered correctly.");
            _logs.Write(
                AppLogLevel.Information,
                "Startup",
                enabled
                    ? $"Windows startup enabled; rule mode={SelectedStartupRuleMode.Value}, retries={StartupRetryCount:0}."
                    : "Windows startup disabled.");
            ShowStatus(
                enabled
                    ? Loc.GetString("Startup_EnabledStatus")
                    : Loc.GetString("Startup_DisabledStatus"),
                InfoBarSeverity.Success);
        }
        catch (OperationCanceledException)
        {
            SetStartWithWindows(previous);
            ShowStatus(Loc.GetString("Startup_UacCanceled"), InfoBarSeverity.Warning);
        }
        catch (InvalidDataException ex)
        {
            SetStartWithWindows(previous);
            ShowStatus(ex.Message, InfoBarSeverity.Warning);
        }
        catch (Exception ex)
        {
            _logs.Write(AppLogLevel.Error, "Startup", $"Startup task configuration failed: {ex}");
            SetStartWithWindows(previous);
            ShowStatus(Loc.GetString("Startup_ConfigureFailed"), InfoBarSeverity.Error);
        }
        finally
        {
            SetStartupChangeInProgress(false);
        }
    }

    private void SetStartWithWindows(bool value)
    {
        var initialized = _startupInitialized;
        _startupInitialized = false;
        StartWithWindows = value;
        _startupInitialized = initialized;
    }

    private void SetStartupChangeInProgress(bool value)
    {
        if (_startupChangeInProgress == value) return;
        _startupChangeInProgress = value;
        OnPropertyChanged(nameof(IsStartupControlEnabled));
        _saveCommand.RaiseCanExecuteChanged();
    }
    public ICommand SaveCommand => _saveCommand;
    public ICommand ImportCommand => _importCommand;
    public ICommand ExportCommand => _exportCommand;

    public string SelectedTheme
    {
        get => _selectedTheme;
        set
        {
            if (!SetProperty(ref _selectedTheme, value)) return;
            if (!_applyingConfiguration) _themePreviewDirty = true;
            if (Enum.TryParse<ThemeMode>(value, out var mode)) ThemeChanged?.Invoke(this, mode);
        }
    }
    public string SelectedUdpPolicy { get => _selectedUdpPolicy; set => SetProperty(ref _selectedUdpPolicy, value); }
    public string SelectedHttpUdpPolicy { get => _selectedHttpUdpPolicy; set => SetProperty(ref _selectedHttpUdpPolicy, value); }
    public string SelectedDnsProvider
    {
        get => _selectedDnsProvider;
        set
        {
            if (!SetProperty(ref _selectedDnsProvider, value)) return;
            OnPropertyChanged(nameof(IsCustomDnsVisible));
        }
    }
    public string SelectedDnsTransport { get => _selectedDnsTransport; set => SetProperty(ref _selectedDnsTransport, value); }
    public string CustomDns { get => _customDns; set => SetProperty(ref _customDns, value); }
    public double ConnectTimeout { get => _connectTimeout; set => SetProperty(ref _connectTimeout, value); }
    public double IdleTimeout { get => _idleTimeout; set => SetProperty(ref _idleTimeout, value); }
    public bool ResolveTlsServerName { get => _resolveTlsServerName; set => SetProperty(ref _resolveTlsServerName, value); }
    public string ServerTestHost { get => _serverTestHost; set => SetProperty(ref _serverTestHost, value); }
    public double ServerTestPort { get => _serverTestPort; set => SetProperty(ref _serverTestPort, value); }
    public bool IsCustomDnsVisible =>
        string.Equals(SelectedDnsProvider, nameof(DnsProvider.Custom), StringComparison.Ordinal);
    public bool StatusOpen { get => _statusOpen; private set => SetProperty(ref _statusOpen, value); }
    public string StatusMessage { get => _statusMessage; private set => SetProperty(ref _statusMessage, value); }
    public InfoBarSeverity StatusSeverity { get => _statusSeverity; private set => SetProperty(ref _statusSeverity, value); }
    public bool IsConfigurationEditable
    {
        get => _isConfigurationEditable;
        private set
        {
            if (!SetProperty(ref _isConfigurationEditable, value)) return;
            _saveCommand.RaiseCanExecuteChanged();
            _importCommand.RaiseCanExecuteChanged();
        }
    }

    public async Task ActivateAsync()
    {
        if (!_subscribed)
        {
            _subscribed = true;
            _monitor.SnapshotAvailable += OnSnapshotAvailable;
            ApplyRuntimeState(_monitor.Current.State);
        }
        await LoadAsync();
    }

    private async Task RefreshStartupConfigurationAsync()
    {
        try
        {
            var preferencesTask = _startupPreferences.LoadAsync();
            var rulesTask = _rules.GetRulesAsync();
            var configurationTask = _settings.LoadAsync();
            await Task.WhenAll(preferencesTask, rulesTask, configurationTask);
            ApplyStartupConfiguration(
                await preferencesTask,
                await rulesTask,
                ConfigMigration.ToCurrent(await configurationTask).TerminalProxy,
                _startupTasks.GetState());
        }
        catch (Exception ex)
        {
            _logs.Write(AppLogLevel.Error, "Settings", $"Startup settings refresh failed: {ex}");
            ShowStatus(Loc.GetString("SettingsVM_LoadErrorGeneric"), InfoBarSeverity.Error);
        }
    }

    public void Deactivate()
    {
        if (!_subscribed) return;
        _subscribed = false;
        _monitor.SnapshotAvailable -= OnSnapshotAvailable;
    }

    private async Task LoadAsync()
    {
        try
        {
            var configurationTask = _settings.LoadAsync();
            var preferencesTask = _startupPreferences.LoadAsync();
            var rulesTask = _rules.GetRulesAsync();
            await Task.WhenAll(configurationTask, preferencesTask, rulesTask);
            var configuration = ConfigMigration.ToCurrent(await configurationTask);
            var preferences = await preferencesTask;
            var rules = await rulesTask;
            var startupState = _startupTasks.GetState();
            _dispatcher.Enqueue(() =>
            {
                ApplyConfiguration(configuration);
                ApplyStartupConfiguration(preferences, rules, configuration.TerminalProxy, startupState);
            });
        }
        catch (Exception ex)
        {
            _logs.Write(AppLogLevel.Error, "Settings", $"Settings load failed: {ex}");
            _dispatcher.Enqueue(() => ShowStatus(
                Loc.GetString("SettingsVM_LoadErrorGeneric"),
                InfoBarSeverity.Error));
        }
    }

    private async Task<bool> SaveAsync(bool announce)
    {
        StartupPreferences? previousPreferences = null;
        var startupPreferencesChanged = false;
        try
        {
            var current = ConfigMigration.ToCurrent(await _settings.LoadAsync());
            var snapshot = BuildSnapshot(current);
            ConfigValidator.Validate(snapshot);
            var startupPreferences = BuildStartupPreferences();
            previousPreferences = await _startupPreferences.LoadAsync();
            await _startupPreferences.SaveAsync(startupPreferences);
            startupPreferencesChanged = true;
            try
            {
                var updated = await _settings.UpdateAsync(configuration =>
                {
                    configuration.Appearance = new AppearanceSettings
                    {
                        Theme = snapshot.Appearance.Theme,
                        Language = snapshot.Appearance.Language
                    };
                    configuration.Udp = new UdpSettings
                    {
                        Socks5Policy = snapshot.Udp.Socks5Policy,
                        HttpConnectPolicy = snapshot.Udp.HttpConnectPolicy
                    };
                    configuration.Dns = new DnsSettings
                    {
                        Provider = snapshot.Dns.Provider,
                        Socks5Transport = snapshot.Dns.Socks5Transport,
                        CustomServers = [.. snapshot.Dns.CustomServers]
                    };
                    configuration.ConnectTimeoutSeconds = snapshot.ConnectTimeoutSeconds;
                    configuration.IdleTimeoutSeconds = snapshot.IdleTimeoutSeconds;
                    configuration.ResolveTlsServerName = snapshot.ResolveTlsServerName;
                    configuration.ServerTest = new ServerTestSettings
                    {
                        Host = snapshot.ServerTest.Host,
                        Port = snapshot.ServerTest.Port
                    };
                    ConfigValidator.Validate(configuration);
                });
                try
                {
                    await _runtime.ReloadAsync(updated);
                }
                catch
                {
                    await _settings.SaveAsync(current);
                    await _runtime.ReloadAsync(current);
                    throw;
                }
            }
            catch
            {
                await _startupPreferences.SaveAsync(previousPreferences);
                startupPreferencesChanged = false;
                throw;
            }
            _configuration = snapshot;
            _themePreviewDirty = false;
            _logs.Write(AppLogLevel.Information, "Settings", "Settings and startup preferences were saved.");
            _logs.Write(
                AppLogLevel.Information,
                "Startup",
                $"Startup preferences saved; rule mode={startupPreferences.RuleMode}, " +
                $"selected rules={startupPreferences.SelectedRuleIds.Count}, retries={startupPreferences.RetryCount}.");
            if (announce) ShowStatus(Loc.GetString("SettingsVM_Saved"), InfoBarSeverity.Success);
            return true;
        }
        catch (Exception ex)
        {
            if (startupPreferencesChanged && previousPreferences is not null)
            {
                try { await _startupPreferences.SaveAsync(previousPreferences); }
                catch (Exception rollbackException)
                {
                    _logs.Write(
                        AppLogLevel.Critical,
                        "Settings",
                        $"Settings save rollback failed: {rollbackException}");
                }
            }
            _logs.Write(AppLogLevel.Error, "Settings", $"Settings save failed: {ex}");
            ShowStatus(Loc.GetString("SettingsVM_SaveErrorTitle"), InfoBarSeverity.Error);
            await _dialogs.ShowAsync(
                Loc.GetString("SettingsVM_SaveErrorTitle"),
                Loc.GetString("Common_OperationFailed"));
            return false;
        }
    }

    private async Task ExportAsync()
    {
        try
        {
            var path = await _pickers.PickConfigurationToSaveAsync();
            if (path is null) return;
            var current = await _settings.LoadAsync();
            var snapshot = IsConfigurationEditable
                ? BuildSnapshot(ConfigMigration.ToCurrent(current))
                : ConfigMigration.ToCurrent(current);
            await _transfer.ExportAsync(path, snapshot);
            _logs.Write(AppLogLevel.Information, "Configuration", $"Configuration exported to '{path}'.");
            ShowStatus(Loc.GetString("SettingsVM_ExportSuccess", path), InfoBarSeverity.Success);
        }
        catch (Exception ex)
        {
            _logs.Write(AppLogLevel.Error, "Configuration", $"Configuration export failed: {ex}");
            ShowStatus(Loc.GetString("SettingsVM_ExportFailed"), InfoBarSeverity.Error);
            await _dialogs.ShowAsync(
                Loc.GetString("SettingsVM_ExportFailed"),
                Loc.GetString("Common_OperationFailed"));
        }
    }

    private async Task ImportAsync()
    {
        var committed = false;
        try
        {
            var path = await _pickers.PickConfigurationToOpenAsync();
            if (path is null) return;
            var current = await _settings.LoadAsync();
            string? legacyPassword = null;
            if (await _transfer.RequiresLegacyPasswordAsync(path))
            {
                legacyPassword = await _dialogs.PromptPasswordAsync(
                    Loc.GetString("SettingsVM_ImportLegacyTitle"),
                    Loc.GetString("SettingsVM_ImportLegacyMessage"));
                if (legacyPassword is null) return;
            }

            var imported = await _transfer.ImportAsync(path, current, legacyPassword);
            var startupPreferences = await _startupPreferences.LoadAsync();
            var importedEnabledIds = imported.Configuration.Rules
                .Where(rule => rule.Enabled)
                .Select(rule => rule.Id)
                .ToHashSet();
            if (imported.Configuration.TerminalProxy.Enabled)
                importedEnabledIds.Add(TerminalProxySettings.SystemRuleId);
            var retainedStartupRules = startupPreferences.SelectedRuleIds.Count(importedEnabledIds.Contains);
            var summary = imported.Summary;
            var startupImpact = startupPreferences.RuleMode == StartupRuleMode.Selected
                ? Environment.NewLine +
                  Loc.GetString(
                      "SettingsVM_ImportStartupImpact",
                      retainedStartupRules,
                      startupPreferences.SelectedRuleIds.Count)
                : string.Empty;
            var confirmed = await _dialogs.ConfirmAsync(
                Loc.GetString("SettingsVM_ImportReplaceTitle"),
                Loc.GetString("SettingsVM_ImportSummaryServers", summary.Servers) + Environment.NewLine +
                Loc.GetString("SettingsVM_ImportSummaryRules", summary.Rules, summary.EnabledRules) + Environment.NewLine +
                Loc.GetString("SettingsVM_ImportSummaryMatchers", summary.Matchers) + Environment.NewLine +
                startupImpact +
                Environment.NewLine +
                Loc.GetString("SettingsVM_ImportReplaceMessage"),
                Loc.GetString("SettingsVM_ImportButton"));
            if (!confirmed) return;

            await _settings.SaveAsync(imported.Configuration);
            committed = true;
            var startupNeedsAttention = false;
            var startupReconciliationFailed = false;
            try
            {
                startupNeedsAttention = await ReconcileStartupPreferencesAfterImportAsync(
                    imported.Configuration);
            }
            catch (Exception reconciliationException)
            {
                startupReconciliationFailed = true;
                _logs.Write(
                    AppLogLevel.Error,
                    "Configuration",
                    $"Configuration imported, but startup rule reconciliation failed: {reconciliationException}");
            }
            ApplyConfiguration(ConfigMigration.ToCurrent(imported.Configuration), replaceThemePreview: true);
            await RefreshStartupConfigurationAsync();
            _logs.Write(AppLogLevel.Information, "Configuration", $"Configuration imported from '{path}'.");
            ShowStatus(
                startupReconciliationFailed
                    ? Loc.GetString("SettingsVM_ImportSuccessStartupReconcileFailed")
                    : startupNeedsAttention
                        ? Loc.GetString("SettingsVM_ImportSuccessStartupAttention")
                        : Loc.GetString("SettingsVM_ImportSuccess"),
                startupReconciliationFailed || startupNeedsAttention
                    ? InfoBarSeverity.Warning
                    : InfoBarSeverity.Success);
        }
        catch (Exception ex)
        {
            _logs.Write(AppLogLevel.Error, "Configuration", $"Configuration import failed: {ex}");
            ShowStatus(
                Loc.GetString(
                    committed
                        ? "SettingsVM_ImportPostCommitFailure"
                        : "SettingsVM_ImportFailedMessageGeneric"),
                InfoBarSeverity.Error);
            await _dialogs.ShowAsync(
                Loc.GetString("SettingsVM_ImportFailed"),
                Loc.GetString("Common_OperationFailed"));
        }
    }

    private AppConfig BuildSnapshot(AppConfig source)
    {
        var snapshot = ConfigMigration.ToCurrent(source);
        snapshot.Appearance.Theme = Enum.Parse<ThemeMode>(SelectedTheme);
        snapshot.Udp.Socks5Policy = Enum.Parse<UdpPolicy>(SelectedUdpPolicy);
        snapshot.Udp.HttpConnectPolicy = Enum.Parse<UdpPolicy>(SelectedHttpUdpPolicy);
        var dnsProvider = Enum.Parse<DnsProvider>(SelectedDnsProvider);
        snapshot.Dns.Provider = dnsProvider;
        snapshot.Dns.Socks5Transport = Enum.Parse<DnsTransport>(SelectedDnsTransport);
        if (dnsProvider == DnsProvider.Custom)
        {
            snapshot.Dns.CustomServers = CustomDns
                .Split([',', ';', ' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();
        }
        snapshot.ConnectTimeoutSeconds = RequireInteger(
            ConnectTimeout,
            1,
            120,
            Loc.GetString("SettingsVM_ConnectTimeout"));
        snapshot.IdleTimeoutSeconds = RequireInteger(
            IdleTimeout,
            10,
            86_400,
            Loc.GetString("SettingsVM_IdleTimeout"));
        snapshot.ResolveTlsServerName = ResolveTlsServerName;
        snapshot.ServerTest = new ServerTestSettings
        {
            Host = ServerTestHost.Trim(),
            Port = RequireInteger(
                ServerTestPort,
                1,
                65_535,
                Loc.GetString("SettingsVM_ServerTestPort"))
        };
        return snapshot;
    }

    private StartupPreferences BuildStartupPreferences()
    {
        var selected = StartupRules
            .Where(rule => rule.Enabled && rule.Selected)
            .Select(rule => rule.Id)
            .ToList();
        if (SelectedStartupRuleMode.Value == StartupRuleMode.Selected && selected.Count == 0)
            throw new InvalidDataException(Loc.GetString("Startup_SelectRuleRequired"));
        return new StartupPreferences
        {
            RuleMode = SelectedStartupRuleMode.Value,
            SelectedRuleIds = selected,
            RetryCount = RequireInteger(
                StartupRetryCount,
                0,
                StartupRetryPolicy.MaximumRetryCount,
                Loc.GetString("SettingsVM_StartupRetryCount"))
        };
    }

    private Task SaveStartupPreferencesAsync() =>
        _startupPreferences.SaveAsync(BuildStartupPreferences());

    private async Task<bool> ReconcileStartupPreferencesAfterImportAsync(
        AppConfig importedConfiguration)
    {
        var preferences = await _startupPreferences.LoadAsync();
        if (preferences.RuleMode != StartupRuleMode.Selected) return false;
        var validIds = importedConfiguration.Rules
            .Where(rule => rule.Enabled)
            .Select(rule => rule.Id)
            .ToHashSet();
        if (importedConfiguration.TerminalProxy.Enabled)
            validIds.Add(TerminalProxySettings.SystemRuleId);
        var removed = preferences.RetainSelectedRuleIds(validIds);
        await _startupPreferences.SaveAsync(preferences);
        if (removed > 0)
        {
            _logs.Write(
                AppLogLevel.Warning,
                "Startup",
                $"Removed {removed} stale startup rule reference(s) after configuration import.");
        }
        return preferences.SelectedRuleIds.Count == 0;
    }

    private static int RequireInteger(double value, int minimum, int maximum, string name)
    {
        if (!double.IsFinite(value) || value != Math.Truncate(value))
            throw new InvalidDataException(Loc.GetString("SettingsVM_RangeValidation", name, minimum, maximum));
        var integer = checked((int)value);
        if (integer < minimum || integer > maximum)
            throw new InvalidDataException(Loc.GetString("SettingsVM_RangeValidation", name, minimum, maximum));
        return integer;
    }

    private void ApplyConfiguration(AppConfig configuration, bool replaceThemePreview = false)
    {
        _configuration = ConfigMigration.ToCurrent(configuration);
        var language = _configuration.Appearance.Language;
        if (!_languageInitialized) _startupLanguage = language;
        _savedLanguage = language;
        SetSelectedLanguage(language);
        if (!_languageInitialized)
        {
            _languageInitialized = true;
            OnPropertyChanged(nameof(IsLanguageSelectionEnabled));
        }
        if (!_themePreviewDirty || replaceThemePreview)
        {
            _applyingConfiguration = true;
            try { SelectedTheme = _configuration.Appearance.Theme.ToString(); }
            finally { _applyingConfiguration = false; }
            _themePreviewDirty = false;
        }
        SelectedUdpPolicy = _configuration.Udp.Socks5Policy.ToString();
        SelectedHttpUdpPolicy = _configuration.Udp.HttpConnectPolicy.ToString();
        SelectedDnsProvider = _configuration.Dns.Provider.ToString();
        SelectedDnsTransport = _configuration.Dns.Socks5Transport.ToString();
        CustomDns = string.Join(", ", _configuration.Dns.CustomServers);
        ConnectTimeout = _configuration.ConnectTimeoutSeconds;
        IdleTimeout = _configuration.IdleTimeoutSeconds;
        ResolveTlsServerName = _configuration.ResolveTlsServerName;
        ServerTestHost = _configuration.ServerTest.Host;
        ServerTestPort = _configuration.ServerTest.Port;
    }

    private void ApplyStartupConfiguration(
        StartupPreferences preferences,
        IReadOnlyList<RuleDefinition> rules,
        TerminalProxySettings terminalProxy,
        StartupTaskState state)
    {
        _startupInitialized = false;
        SelectedStartupRuleMode = StartupRuleModes.First(option => option.Value == preferences.RuleMode);
        StartupRetryCount = preferences.RetryCount;
        var selected = preferences.SelectedRuleIds.ToHashSet();
        StartupRules.Clear();
        StartupRules.Add(new StartupRuleOption(
            TerminalProxySettings.SystemRuleId,
            Loc.GetString("RulesVM_TerminalRuleName"),
            terminalProxy.Enabled,
            terminalProxy.Enabled && selected.Contains(TerminalProxySettings.SystemRuleId)));
        foreach (var rule in rules)
        {
            StartupRules.Add(new StartupRuleOption(
                rule.Id,
                rule.Name,
                rule.Enabled,
                rule.Enabled && selected.Contains(rule.Id)));
        }
        StartWithWindows = state is StartupTaskState.Enabled or StartupTaskState.NeedsRepair;
        _startupInitialized = true;
        OnPropertyChanged(nameof(IsStartupControlEnabled));
        if (state == StartupTaskState.NeedsRepair)
            ShowStatus(Loc.GetString("Startup_NeedsRepair"), InfoBarSeverity.Warning);
        else if (state == StartupTaskState.Unavailable)
            ShowStatus(Loc.GetString("Startup_StateUnavailable"), InfoBarSeverity.Warning);
    }

    private void OnSnapshotAvailable(object? sender, NetworkStatusSnapshot snapshot)
    {
        if (_dispatcher.HasThreadAccess) ApplyRuntimeState(snapshot.State);
        else _dispatcher.Enqueue(() => ApplyRuntimeState(snapshot.State));
    }

    private void ApplyRuntimeState(RuntimeState state) =>
        IsConfigurationEditable = state is RuntimeState.Stopped or RuntimeState.Faulted or RuntimeState.Running;

    private void ShowStatus(string message, InfoBarSeverity severity = InfoBarSeverity.Informational)
    {
        _languageStatusVisible = false;
        StatusMessage = message;
        StatusSeverity = severity;
        StatusOpen = true;
    }

    public void Dispose() => Deactivate();
}
