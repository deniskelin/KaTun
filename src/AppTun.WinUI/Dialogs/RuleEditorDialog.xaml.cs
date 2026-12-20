using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using AppTun.Core.Configuration;
using AppTun.Core.Rules;
using AppTun.WinUI.Services;
using AppTun.WinUI.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace AppTun.WinUI.Dialogs;

internal sealed record ServerChoice(Guid Id, string Name, string Detail);
internal sealed class RuleEditorValidationException(string message) : Exception(message);

internal sealed class MatcherDraft : ObservableObject
{
    private string _value;
    private string _status = "";
    private string _matchSummary = Loc.GetString("RuleEditor_NotRefreshed");
    private bool _enabled;

    public MatcherDraft(ApplicationMatcher matcher)
    {
        Id = matcher.Id;
        Type = matcher.Type;
        _value = matcher.Value ?? "";
        Recursive = matcher.Recursive;
        _enabled = matcher.Enabled;
    }

    public Guid Id { get; }
    public ApplicationMatcherType Type { get; }
    public bool Recursive { get; }
    public bool Enabled { get => _enabled; set => SetProperty(ref _enabled, value); }
    public bool IsRegex => Type == ApplicationMatcherType.Regex;
    public bool IsNotRegex => !IsRegex;
    public string TypeText => Type switch
    {
        ApplicationMatcherType.Executable => Loc.GetString("RuleEditor_MatcherApplication"),
        ApplicationMatcherType.Directory => Loc.GetString("RuleEditor_MatcherFolder"),
        _ => Loc.GetString("RuleEditor_MatcherRegex")
    };
    public string DetailText => Type switch
    {
        ApplicationMatcherType.Directory => Loc.GetString("RuleEditor_MatcherSubfolders"),
        ApplicationMatcherType.Regex => Loc.GetString("RuleEditor_MatcherFullPath"),
        _ => Loc.GetString("RuleEditor_MatcherThisPath")
    };
    public string Value { get => _value; set => SetProperty(ref _value, value); }
    public string FileName
    {
        get
        {
            try
            {
                var name = Path.GetFileName(Value);
                return string.IsNullOrWhiteSpace(name) ? Value : name;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return Value;
            }
        }
    }
    public string Status { get => _status; set => SetProperty(ref _status, value); }
    public string MatchSummary { get => _matchSummary; set => SetProperty(ref _matchSummary, value); }
    public ObservableCollection<string> Matches { get; } = [];
    public ApplicationMatcher ToMatcher() => new() { Id = Id, Type = Type, Value = Value, Recursive = Recursive, Enabled = Enabled };
}

internal sealed partial class RuleEditorDialog : ContentDialog, IDisposable, INotifyPropertyChanged
{
    private readonly IFilePickerService _filePicker;
    private readonly RuleDefinition _source;
    private readonly HashSet<string> _existingRuleNames;
    private readonly IReadOnlyList<string> _preparationWarnings;
    private readonly Action<string, Guid?, Exception?>? _diagnostic;
    private readonly PreviewScanCoordinator<Guid> _matcherScans = new();
    private readonly PreviewScanCoordinator<int> _allScans = new();
    private bool _opened;
    private bool _disposed;
    public ObservableCollection<MatcherDraft> Matchers { get; } = [];
    public ObservableCollection<string> CurrentMatches { get; } = [];
    public string InspectionNote { get; private set; } = "";
    public RuleDefinition? Result { get; private set; }
    public event PropertyChangedEventHandler? PropertyChanged;

    public RuleEditorDialog(
        IFilePickerService filePicker,
        RuleDefinition source,
        bool isNew,
        IReadOnlyList<ServerProfile> servers,
        IReadOnlyCollection<string> existingRuleNames,
        IReadOnlyList<string> preparationWarnings,
        Action<string, Guid?, Exception?>? diagnostic)
    {
        InitializeComponent();
        _filePicker = filePicker;
        var preparation = RuleEditDraftFactory.Create(source);
        _source = preparation.Draft;
        var rawWarnings = preparationWarnings.Concat(preparation.Warnings).Distinct().ToArray();
        _preparationWarnings = rawWarnings.Length == 0
            ? []
            : [Loc.GetString("RuleEditor_DraftRepaired")];
        _diagnostic = diagnostic;
        foreach (var warning in rawWarnings) LogStage($"draft preparation warning: {warning}");
        _existingRuleNames = existingRuleNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        DataContext = this;
        Title = isNew
            ? Loc.GetString("RuleEditor_AddTitle")
            : Loc.GetString("RuleEditor_EditTitle");
        NameBox.Text = _source.Name;
        EnabledSwitch.IsOn = _source.Enabled;
        ProxyChildProcessesSwitch.IsOn = _source.ProxyChildProcesses;
        AllowDirectFallbackSwitch.IsOn = _source.AllowDirectFallback;
        var choices = servers.Select(server => new ServerChoice(
            server.Id,
            server.Name ?? "",
            $"{server.Protocol} · {server.Host}:{server.Port}")).ToArray();
        ServerBox.ItemsSource = choices;
        ServerBox.SelectedItem = choices.FirstOrDefault(choice => choice.Id == _source.ServerId);
        foreach (var matcher in _source.Matchers)
            AddDraft(new MatcherDraft(matcher.DeepCopy()));
        Matchers.CollectionChanged += OnMatchersChanged;
        Opened += OnOpened;
        Closed += OnClosed;
        SizeChanged += OnDialogSizeChanged;
    }

    private async void OnOpened(ContentDialog sender, ContentDialogOpenedEventArgs args)
    {
        _opened = true;
        LogStage("dialog opened");
        try
        {
            await InitializeDialogAsync();
        }
        catch (OperationCanceledException) when (_disposed)
        {
            // Closing the dialog cancels its preview work.
        }
        catch (Exception ex)
        {
            ReportRecoverableFailure("dialog initialization", ex);
        }
    }

    private async Task InitializeDialogAsync()
    {
        if (_disposed) return;
        if (XamlRoot is not null)
        {
            DialogContent.Width = Math.Max(320, Math.Min(860, XamlRoot.Size.Width * .88));
            MainScroll.MaxHeight = Math.Max(320, Math.Min(660, XamlRoot.Size.Height * .72));
        }
        UpdateResponsiveLayout(DialogContent.Width);
        var warnings = _preparationWarnings.ToList();
        if (ServerBox.SelectedItem is null)
            warnings.Add(Loc.GetString("RuleEditor_ServerGone"));
        if (warnings.Count > 0) ShowValidation(string.Join(Environment.NewLine, warnings));
        await RefreshAllAsync();
    }

    private void OnClosed(ContentDialog sender, ContentDialogClosedEventArgs args)
    {
        _opened = false;
        LogStage("dialog Closed event");
        Dispose();
    }

    private async void OnAddExecutables(object sender, RoutedEventArgs e)
    {
        try
        {
            var paths = await _filePicker.PickExecutablesAsync();
            if (_disposed) return;
            foreach (var path in paths)
            {
                var normalized = RuleMatcher.Normalize(path);
                if (Matchers.Any(item => item.Type == ApplicationMatcherType.Executable &&
                                         item.Value.Equals(normalized, StringComparison.OrdinalIgnoreCase)))
                {
                    ShowValidation(Loc.GetString("RuleEditor_DuplicateExe"));
                    continue;
                }
                var draft = new MatcherDraft(new()
                {
                    Type = ApplicationMatcherType.Executable,
                    Value = normalized,
                    Recursive = false
                })
                {
                    Status = IsAvailableFile(normalized)
                        ? Loc.GetString("RuleEditor_Available")
                        : Loc.GetString("RuleEditor_FileUnavailable")
                };
                Matchers.Add(draft);
            }
            await RefreshAllAsync();
        }
        catch (OperationCanceledException) when (_disposed)
        {
        }
        catch (Exception ex)
        {
            ReportRecoverableFailure("executable picker", ex);
        }
    }

    private async void OnAddDirectory(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = await _filePicker.PickFolderAsync();
            if (string.IsNullOrWhiteSpace(path) || _disposed) return;
            var normalized = RuleMatcher.Normalize(path);
            var directories = Matchers.Where(item => item.Type == ApplicationMatcherType.Directory).ToArray();
            var existingParent = directories.FirstOrDefault(item => IsBelow(normalized, item.Value));
            if (existingParent is not null)
            {
                ShowValidation(Loc.GetString("RuleEditor_DirCoveredBy", existingParent.Value));
                return;
            }
            var coveredChildren = directories.Where(item => IsBelow(item.Value, normalized)).ToArray();
            if (coveredChildren.Length > 0)
            {
                ShowValidation(
                    Loc.GetString("RuleEditor_ParentCovers", coveredChildren.Length));
                return;
            }
            Matchers.Add(new MatcherDraft(new()
            {
                Type = ApplicationMatcherType.Directory,
                Value = normalized,
                Recursive = true
            })
            {
                Status = IsAvailableDirectory(normalized)
                    ? Loc.GetString("RuleEditor_Available")
                    : Loc.GetString("RuleEditor_DirUnavailable")
            });
            await RefreshAllAsync();
        }
        catch (OperationCanceledException) when (_disposed)
        {
        }
        catch (Exception ex)
        {
            ReportRecoverableFailure("directory picker", ex);
        }
    }

    private void OnAddRegex(object sender, RoutedEventArgs e)
    {
        var draft = new MatcherDraft(new()
        {
            Type = ApplicationMatcherType.Regex,
            Value = "^C:\\\\Program Files\\\\Vendor\\\\.*\\.exe$",
            Recursive = false
        });
        Matchers.Add(draft);
        ValidateRegex(draft);
        ObserveAsync(DebouncedRefreshRegexAsync(draft), "regex debounce", draft);
    }

    private void OnRemoveMatcher(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: MatcherDraft draft }) return;
        _matcherScans.Cancel(draft.Id);
        Matchers.Remove(draft);
        ObserveAsync(RefreshAllAsync(), "preview refresh");
    }

    private void OnRegexTextChanged(object sender, TextChangedEventArgs e)
    {
        if (sender is not TextBox { DataContext: MatcherDraft draft }) return;
        ValidateRegex(draft);
        if (!_opened) return;
        ObserveAsync(DebouncedRefreshRegexAsync(draft), "regex text changed", draft);
    }

    private async void OnRefreshRegex(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: MatcherDraft draft }) return;
        try { await RefreshRegexAsync(draft); }
        catch (Exception ex) { ReportMatcherFailure(draft, "regex refresh", ex); }
    }

    private async void OnRefreshAll(object sender, RoutedEventArgs e)
    {
        try { await RefreshAllAsync(); }
        catch (Exception ex) { ReportRecoverableFailure("manual preview refresh", ex); }
    }

    private async Task DebouncedRefreshRegexAsync(MatcherDraft draft)
    {
        if (_disposed || !Matchers.Contains(draft)) return;
        var lease = _matcherScans.Begin(draft.Id);
        try
        {
            await Task.Delay(450, lease.Token);
            if (lease.CanPublish) await RefreshRegexAsync(draft, lease);
        }
        catch (OperationCanceledException) when (lease.Token.IsCancellationRequested)
        {
        }
    }

    private Task RefreshRegexAsync(MatcherDraft draft)
    {
        if (_disposed || !Matchers.Contains(draft)) return Task.CompletedTask;
        var lease = _matcherScans.Begin(draft.Id);
        return RefreshRegexAsync(draft, lease);
    }

    private async Task RefreshRegexAsync(MatcherDraft draft, PreviewScanLease<Guid> lease)
    {
        Regex regex;
        try { regex = RegexRuleScanner.CreateRegex(draft.Value); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            LogStage("invalid regex", ex);
            if (CanPublish(draft, lease))
            {
                draft.Status = Loc.GetString("RuleEditor_InvalidPatternGeneric");
                draft.Matches.Clear();
                draft.MatchSummary = Loc.GetString("RuleEditor_InvalidPatternGeneric");
            }
            return;
        }

        if (!CanPublish(draft, lease)) return;
        draft.Status = Loc.GetString("RuleEditor_LoadingMatches");
        try
        {
            var snapshot = await ApplicationMatcherService.InspectRunningApplicationsAsync(lease.Token);
            var matches = new List<RunningApplication>();
            foreach (var app in snapshot.Applications)
            {
                try { if (regex.IsMatch(app.Path)) matches.Add(app); }
                catch (RegexMatchTimeoutException)
                {
                    if (CanPublish(draft, lease))
                    {
                        draft.Status = Loc.GetString("RuleEditor_PatternTimeout");
                        draft.MatchSummary = Loc.GetString("RuleEditor_PerformanceWarning");
                    }
                    return;
                }
            }
            if (!CanPublish(draft, lease)) return;
            draft.Matches.Clear();
            foreach (var match in matches)
                draft.Matches.Add($"{match.Name}\n{match.Path}");
            draft.Status = matches.Count == 0
                ? Loc.GetString("RuleEditor_ValidNoMatches")
                : Loc.GetString("RuleEditor_ValidMatches", matches.Count);
            draft.MatchSummary = matches.Count == 0
                ? Loc.GetString("RuleEditor_NoPatternMatches")
                : Loc.GetString("RuleEditor_PatternMatchCount", matches.Count);
        }
        catch (OperationCanceledException) when (lease.Token.IsCancellationRequested)
        {
        }
        catch (RegexMatchTimeoutException ex)
        {
            if (!CanPublish(draft, lease)) return;
            draft.Status = Loc.GetString("RuleEditor_PatternTimeout");
            draft.MatchSummary = Loc.GetString("RuleEditor_PerformanceWarning");
            LogStage("regex preview timed out", ex);
        }
        catch (Exception ex)
        {
            ReportMatcherFailure(draft, "regex preview", ex);
        }
    }

    private async Task RefreshAllAsync()
    {
        if (_disposed) return;
        var lease = _allScans.Begin(0);
        if (Matchers.Count == 0)
        {
            if (!CanPublish(lease)) return;
            CurrentMatches.Clear();
            CurrentMatches.Add(Loc.GetString("RuleEditor_AddMatcherToPreview"));
            InspectionNote = "";
            OnPropertyChanged(nameof(InspectionNote));
            return;
        }
        LogStage("preview started");
        try
        {
            var snapshot = await ApplicationMatcherService.InspectRunningApplicationsAsync(lease.Token);
            var rule = BuildPreviewRule();
            var matcher = new ApplicationMatcherService([rule]);
            var results = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var app in snapshot.Applications)
            {
                var matches = matcher.MatchAll(app.Path);
                if (matches.Count == 0) continue;
                var labels = DescribeHits(rule, matches[0].MatcherIds);
                results[app.Path] = labels;
            }
            if (!CanPublish(lease)) return;
            CurrentMatches.Clear();
            foreach (var result in results.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
                CurrentMatches.Add(
                    $"{SafeFileName(result.Key)}\n{result.Key}\n" +
                    Loc.GetString("RuleEditor_MatchedBy", string.Join(", ", result.Value)));
            if (CurrentMatches.Count == 0)
                CurrentMatches.Add(Loc.GetString("RuleEditor_NoRuleMatches"));
            InspectionNote = snapshot.SkippedProcesses > 0
                ? Loc.GetString("RuleEditor_InspectionSkipped", snapshot.SkippedProcesses)
                : "";
            OnPropertyChanged(nameof(InspectionNote));
            LogStage("preview completed");
        }
        catch (OperationCanceledException) when (lease.Token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (CanPublish(lease))
            {
                CurrentMatches.Clear();
                CurrentMatches.Add(Loc.GetString("RuleEditor_PreviewUnavailableGeneric"));
                InspectionNote = Loc.GetString("RuleEditor_PreviewStillAvailable");
                OnPropertyChanged(nameof(InspectionNote));
            }
            LogStage("preview failed", ex);
        }

        if (!CanPublish(lease)) return;
        foreach (var regex in Matchers.Where(item => item.IsRegex).ToArray())
            ObserveAsync(RefreshRegexAsync(regex), "regex preview", regex);
    }

    private void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        LogStage("save validation started");
        try
        {
            Result = BuildRule(validate: true);
            ValidationMessage.IsOpen = false;
            LogStage("save validation completed");
        }
        catch (Exception ex)
        {
            args.Cancel = true;
            LogStage("save validation failed", ex);
            ShowValidation(ex is RuleEditorValidationException
                ? ex.Message
                : Loc.GetString("RuleEditor_ValidationFailedGeneric"));
        }
    }

    private RuleDefinition BuildRule(bool validate)
    {
        var name = NameBox?.Text?.Trim() ?? _source.Name;
        if (string.IsNullOrWhiteSpace(name))
            throw new RuleEditorValidationException(Loc.GetString("RuleEditor_NameRequired"));
        if (_existingRuleNames.Contains(name))
            throw new RuleEditorValidationException(Loc.GetString("RuleEditor_NameUnique"));
        if (ServerBox?.SelectedItem is not ServerChoice server)
            throw new RuleEditorValidationException(Loc.GetString("RuleEditor_SelectServer"));
        var matchers = AllDrafts().Select(draft => draft.ToMatcher()).ToList();
        if (matchers.Count == 0)
            throw new RuleEditorValidationException(Loc.GetString("RuleEditor_AddMatcher"));
        if (matchers.All(matcher => !matcher.Enabled))
            throw new RuleEditorValidationException(Loc.GetString("RuleEditor_NoEnabledMatcher"));
        if (validate)
        {
            foreach (var matcher in matchers) ConfigValidator.ValidateMatcher(matcher);
            var duplicates = matchers.GroupBy(
                    matcher => $"{matcher.Type}|{(matcher.Type == ApplicationMatcherType.Regex ? matcher.Value : RuleMatcher.Normalize(matcher.Value))}",
                    StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault(group => group.Count() > 1);
            if (duplicates is not null)
                throw new RuleEditorValidationException(Loc.GetString("RuleEditor_DuplicateMatcher"));
        }
        return new RuleDefinition
        {
            Id = _source.Id,
            Name = name,
            ServerId = server.Id,
            Enabled = EnabledSwitch?.IsOn ?? _source.Enabled,
            ProxyChildProcesses = ProxyChildProcessesSwitch?.IsOn ?? _source.ProxyChildProcesses,
            AllowDirectFallback = AllowDirectFallbackSwitch?.IsOn ?? _source.AllowDirectFallback,
            Matchers = matchers
        };
    }

    private RuleDefinition BuildPreviewRule() => new()
    {
        Id = _source.Id,
        Name = string.IsNullOrWhiteSpace(NameBox?.Text) ? _source.Name : NameBox.Text.Trim(),
        ServerId = (ServerBox?.SelectedItem as ServerChoice)?.Id ?? _source.ServerId,
        Enabled = true,
        Matchers = AllDrafts().Select(draft => draft.ToMatcher()).ToList()
    };

    private IEnumerable<MatcherDraft> AllDrafts() => Matchers;

    private static HashSet<string> DescribeHits(RuleDefinition rule, IReadOnlyList<Guid> ids)
    {
        var labels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var regexIndex = 0;
        foreach (var matcher in rule.Matchers)
        {
            if (matcher.Type == ApplicationMatcherType.Regex) regexIndex++;
            if (!ids.Contains(matcher.Id)) continue;
            labels.Add(matcher.Type == ApplicationMatcherType.Regex
                ? Loc.GetString("RuleEditor_RegexLabel", regexIndex)
                : matcher.Type switch
                {
                    ApplicationMatcherType.Executable => Loc.GetString("RuleEditor_MatcherApplication"),
                    ApplicationMatcherType.Directory => Loc.GetString("RuleEditor_MatcherFolder"),
                    _ => Loc.GetString("RuleEditor_MatcherRegex")
                });
        }
        return labels;
    }

    private void AddDraft(MatcherDraft draft)
    {
        if (draft.Type == ApplicationMatcherType.Executable)
        {
            draft.Status = IsAvailableFile(draft.Value)
                ? Loc.GetString("RuleEditor_Available")
                : Loc.GetString("RuleEditor_FileUnavailable");
        }
        else if (draft.Type == ApplicationMatcherType.Directory)
        {
            draft.Status = IsAvailableDirectory(draft.Value)
                ? Loc.GetString("RuleEditor_Available")
                : Loc.GetString("RuleEditor_DirUnavailable");
        }
        else
        {
            ValidateRegex(draft);
        }
        Matchers.Add(draft);
    }

    private void OnMatchersChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) =>
        OnPropertyChanged(nameof(HasMatchers));

    public bool HasMatchers => Matchers.Count > 0;

    private void OnDialogSizeChanged(object sender, SizeChangedEventArgs e) =>
        UpdateResponsiveLayout(e.NewSize.Width);

    private void UpdateResponsiveLayout(double width)
    {
        var twoColumns = width >= 760;
        PreviewColumn.Width = twoColumns ? new GridLength(300) : new GridLength(0);
        PreviewRow.Height = twoColumns ? new GridLength(0) : GridLength.Auto;
        Grid.SetRow(PreviewPanel, twoColumns ? 0 : 1);
        Grid.SetColumn(PreviewPanel, twoColumns ? 1 : 0);
        PreviewPanel.Margin = twoColumns ? new Thickness(14, 0, 0, 0) : new Thickness(0, 14, 0, 0);
    }

    private static void ValidateRegex(MatcherDraft draft)
    {
        if (string.IsNullOrWhiteSpace(draft.Value))
        {
            draft.Status = Loc.GetString("RuleEditor_EmptyPattern");
            draft.MatchSummary = Loc.GetString("RuleEditor_EnterRegex");
            return;
        }
        try
        {
            _ = RegexRuleScanner.CreateRegex(draft.Value);
            draft.Status = Loc.GetString("RuleEditor_ValidPattern");
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            System.Diagnostics.Trace.TraceError(ex.ToString());
            draft.Status = Loc.GetString("RuleEditor_InvalidPatternGeneric");
            draft.MatchSummary = Loc.GetString("RuleEditor_InvalidPatternGeneric");
        }
    }

    private static bool IsBelow(string candidate, string parent)
    {
        try
        {
            var root = RuleMatcher.Normalize(parent).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
                       Path.DirectorySeparatorChar;
            return RuleMatcher.Normalize(candidate).StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private void ShowValidation(string message)
    {
        if (_disposed) return;
        ValidationMessage.Message = message;
        ValidationMessage.IsOpen = true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    private bool CanPublish(MatcherDraft draft, PreviewScanLease<Guid> lease) =>
        !_disposed && lease.CanPublish && Matchers.Contains(draft);

    private bool CanPublish(PreviewScanLease<int> lease) =>
        !_disposed && lease.CanPublish;

    private async void ObserveAsync(Task task, string stage, MatcherDraft? draft = null)
    {
        try { await task; }
        catch (OperationCanceledException) when (_disposed)
        {
        }
        catch (Exception ex)
        {
            if (draft is null) ReportRecoverableFailure(stage, ex);
            else ReportMatcherFailure(draft, stage, ex);
        }
    }

    private void ReportMatcherFailure(MatcherDraft draft, string stage, Exception ex)
    {
        LogStage(stage, ex);
        if (_disposed || !Matchers.Contains(draft)) return;
        draft.Status = Loc.GetString("RuleEditor_PreviewUnavailableGeneric");
        draft.MatchSummary = Loc.GetString("RuleEditor_PreviewUnavailableTitle");
    }

    private void ReportRecoverableFailure(string stage, Exception ex)
    {
        LogStage(stage, ex);
        if (_disposed) return;
        ShowValidation(Loc.GetString("RuleEditor_PreviewUnavailableGeneric"));
    }

    private static bool IsAvailableFile(string path)
    {
        try { return !string.IsNullOrWhiteSpace(path) && File.Exists(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private void LogStage(string stage, Exception? exception = null)
    {
        try { _diagnostic?.Invoke(stage, _source.Id, exception); }
        catch (Exception loggerException)
        {
            System.Diagnostics.Trace.TraceError(
                $"Rule editor diagnostic callback failed at '{stage}': {loggerException}");
        }
    }

    private static bool IsAvailableDirectory(string path)
    {
        try { return !string.IsNullOrWhiteSpace(path) && Directory.Exists(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static string SafeFileName(string path)
    {
        try
        {
            var name = Path.GetFileName(path);
            return string.IsNullOrWhiteSpace(name) ? path : name;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Opened -= OnOpened;
        Closed -= OnClosed;
        SizeChanged -= OnDialogSizeChanged;
        Matchers.CollectionChanged -= OnMatchersChanged;
        _matcherScans.Dispose();
        _allScans.Dispose();
    }
}
