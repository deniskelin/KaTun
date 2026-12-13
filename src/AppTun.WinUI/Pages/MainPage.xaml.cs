using AppTun.WinUI.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace AppTun.WinUI.Pages;

internal sealed partial class MainPage : Page, IDisposable
{
    private const double DashboardMinimumWidth = 780;
    private readonly MainViewModel _viewModel;

    public MainPage(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += OnSizeChanged;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        UpdateResponsiveLayout(ActualWidth);
        _viewModel.Activate();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) => _viewModel.Deactivate();

    private void OnSizeChanged(object sender, SizeChangedEventArgs e) =>
        UpdateResponsiveLayout(e.NewSize.Width);

    private void UpdateResponsiveLayout(double width)
    {
        bool dashboard = width >= DashboardMinimumWidth;

        Grid.SetRow(StatusActions, dashboard ? 0 : 1);
        Grid.SetColumn(StatusActions, dashboard ? 1 : 0);
        StatusActions.HorizontalAlignment = dashboard ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        StatusActions.Margin = dashboard ? new Thickness(16, 0, 0, 0) : new Thickness(0, 8, 0, 0);

        MonitoringColumn1.Width = dashboard ? new GridLength(1.35, GridUnitType.Star) : new GridLength(1, GridUnitType.Star);
        MonitoringColumn2.Width = dashboard ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        MonitoringRow2.Height = dashboard ? new GridLength(0) : GridLength.Auto;
        Grid.SetRow(RulesCard, dashboard ? 0 : 1);
        Grid.SetColumn(RulesCard, dashboard ? 1 : 0);
        RulesCard.Margin = dashboard ? new Thickness(0) : new Thickness(0, 12, 0, 0);
    }

    public void Dispose()
    {
        Loaded -= OnLoaded;
        Unloaded -= OnUnloaded;
        SizeChanged -= OnSizeChanged;
        _viewModel.Dispose();
    }
}
