using AppTun.WinUI.ViewModels;
using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace AppTun.WinUI.Pages;

internal sealed partial class MainPage : Page, IDisposable
{
    private const double DashboardMinimumWidth = 680;
    private readonly MainViewModel _viewModel;
    private readonly Style _accentActionStyle;

    public MainPage(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        _accentActionStyle = SessionActionButton.Style;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += OnSizeChanged;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        UpdateResponsiveLayout(ActualWidth);
        UpdateSessionActionStyle();
        _viewModel.Activate();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) => _viewModel.Deactivate();

    private void OnSizeChanged(object sender, SizeChangedEventArgs e) =>
        UpdateResponsiveLayout(e.NewSize.Width);

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.UsesDangerActionStyle))
            UpdateSessionActionStyle();
    }

    private void UpdateSessionActionStyle()
    {
        SessionActionButton.Style = _viewModel.UsesDangerActionStyle
            ? (Style)Application.Current.Resources["DangerButtonStyle"]
            : _accentActionStyle;
    }

    private void UpdateResponsiveLayout(double width)
    {
        bool dashboard = width >= DashboardMinimumWidth;

        Grid.SetRow(StatusActions, dashboard ? 0 : 1);
        Grid.SetColumn(StatusActions, dashboard ? 1 : 0);
        StatusActions.HorizontalAlignment = dashboard ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        StatusActions.Margin = dashboard ? new Thickness(16, 0, 0, 0) : new Thickness(0, 8, 0, 0);

        TrafficColumn2.Width = dashboard ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        TrafficRow2.Height = dashboard ? new GridLength(0) : GridLength.Auto;
        Grid.SetRow(UploadCard, dashboard ? 0 : 1);
        Grid.SetColumn(UploadCard, dashboard ? 1 : 0);
        UploadCard.Margin = dashboard ? new Thickness(0) : new Thickness(0, 14, 0, 0);

        SessionColumn2.Width = dashboard ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        SessionColumn3.Width = dashboard ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        SessionRow2.Height = dashboard ? new GridLength(0) : GridLength.Auto;
        SessionRow3.Height = dashboard ? new GridLength(0) : GridLength.Auto;
        ApplySessionMetricLayout(TcpMetric, dashboard, compactRow: 1, dashboardColumn: 1);
        ApplySessionMetricLayout(UdpMetric, dashboard, compactRow: 2, dashboardColumn: 2);
    }

    private static void ApplySessionMetricLayout(
        Border metric,
        bool dashboard,
        int compactRow,
        int dashboardColumn)
    {
        Grid.SetRow(metric, dashboard ? 0 : compactRow);
        Grid.SetColumn(metric, dashboard ? dashboardColumn : 0);
        metric.Margin = dashboard ? new Thickness(18, 0, 0, 0) : new Thickness(0, 12, 0, 0);
        metric.Padding = dashboard ? new Thickness(18, 0, 0, 0) : new Thickness(0, 12, 0, 0);
        metric.BorderThickness = dashboard ? new Thickness(1, 0, 0, 0) : new Thickness(0, 1, 0, 0);
    }

    public void Dispose()
    {
        Loaded -= OnLoaded;
        Unloaded -= OnUnloaded;
        SizeChanged -= OnSizeChanged;
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel.Dispose();
    }
}
