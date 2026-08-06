using AppTun.WinUI.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace AppTun.WinUI.Pages;

internal sealed partial class RulesPage : Page, IDisposable
{
    private readonly RulesViewModel _viewModel;
    private bool _restoringSelection;

    internal RulesViewModel ViewModel => _viewModel;

    public RulesPage(RulesViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
        _viewModel.SelectionRestoreRequested += OnSelectionRestoreRequested;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try { await _viewModel.ActivateAsync(); }
        catch (Exception ex) { await _viewModel.ReportPageFailureAsync("Rules page activation", ex); }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) => _viewModel.Deactivate();

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_restoringSelection) return;
        _viewModel.SetSelection(RulesList.SelectedItems.OfType<RuleListItem>());
    }

    private void OnSelectionRestoreRequested(IReadOnlyCollection<Guid> selectedIds)
    {
        _restoringSelection = true;
        try
        {
            RulesList.SelectedItems.Clear();
            if (selectedIds.Count > 0)
            {
                var selectedSet = selectedIds.ToHashSet();
                foreach (var item in _viewModel.Items.Where(item => selectedSet.Contains(item.Rule.Id)))
                    RulesList.SelectedItems.Add(item);
            }
        }
        finally
        {
            _restoringSelection = false;
        }
        _viewModel.SetSelection(RulesList.SelectedItems.OfType<RuleListItem>());
    }

    private void OnSelectAll(object sender, RoutedEventArgs e) => RulesList.SelectAll();

    private void OnClearSelection(object sender, RoutedEventArgs e) => RulesList.SelectedItems.Clear();

    public void Dispose()
    {
        Loaded -= OnLoaded;
        Unloaded -= OnUnloaded;
        _viewModel.SelectionRestoreRequested -= OnSelectionRestoreRequested;
        _viewModel.Dispose();
    }
}
