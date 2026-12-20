using AppTun.WinUI.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace AppTun.WinUI.Pages;

internal sealed partial class ConnectionsPage : Page, IDisposable
{
    private readonly ConnectionsViewModel _viewModel;

    public ConnectionsPage(ConnectionsViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e) => _viewModel.Activate();

    private void OnUnloaded(object sender, RoutedEventArgs e) => _viewModel.Deactivate();

    public void Dispose()
    {
        Loaded -= OnLoaded;
        Unloaded -= OnUnloaded;
        _viewModel.Dispose();
    }
}
