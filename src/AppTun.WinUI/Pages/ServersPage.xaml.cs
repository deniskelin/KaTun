using AppTun.WinUI.ViewModels;
using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;
using Windows.System;

namespace AppTun.WinUI.Pages;

internal sealed partial class ServersPage : Page, IDisposable
{
    private const double TwoColumnMinimumWidth = 720;
    private readonly ServersViewModel _viewModel;
    private bool _isNarrow;
    private bool _showEditor;
    private bool _activating;
    private bool _isLoaded;
    private int _testScrollGeneration;
    private readonly long _portTextCallbackToken;

    public ServersPage(ServersViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _portTextCallbackToken = ServerPortBox.RegisterPropertyChangedCallback(
            NumberBox.TextProperty,
            OnServerPortTextChanged);
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += OnSizeChanged;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = true;
        UpdateLayout(ActualWidth);
        _activating = true;
        await _viewModel.ActivateAsync();
        _activating = false;
        UpdateLayout(ActualWidth);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = false;
        _testScrollGeneration++;
        _viewModel.Deactivate();
    }
    private void OnSizeChanged(object sender, SizeChangedEventArgs e) => UpdateLayout(e.NewSize.Width);

    private void UpdateLayout(double width)
    {
        var twoColumns = width >= TwoColumnMinimumWidth;
        if (!twoColumns && !_isNarrow && _viewModel.SelectedServer is not null)
            _showEditor = true;
        _isNarrow = !twoColumns;

        if (twoColumns)
        {
            ListColumn.Width = new GridLength(260);
            ListColumn.MinWidth = 240;
            EditorColumn.Width = new GridLength(1, GridUnitType.Star);
            EditorColumn.MinWidth = 380;
            ServerListSurface.Visibility = Visibility.Visible;
            EditorSurface.Visibility = Visibility.Visible;
            BackToServersButton.Visibility = Visibility.Collapsed;
            Grid.SetColumn(EditorSurface, 1);
        }
        else
        {
            var showEditor = _showEditor && _viewModel.SelectedServer is not null;
            ListColumn.MinWidth = 0;
            EditorColumn.MinWidth = 0;
            ListColumn.Width = showEditor ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
            EditorColumn.Width = showEditor ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            ServerListSurface.Visibility = showEditor ? Visibility.Collapsed : Visibility.Visible;
            EditorSurface.Visibility = showEditor ? Visibility.Visible : Visibility.Collapsed;
            BackToServersButton.Visibility = showEditor ? Visibility.Visible : Visibility.Collapsed;
            Grid.SetColumn(EditorSurface, showEditor ? 1 : 0);
        }
        EditorRow.Height = new GridLength(0);
        Grid.SetRow(EditorSurface, 0);
    }

    private void OnServerSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_activating || ServerList.SelectedItem is not ServerListItem selected) return;
        _viewModel.SelectedServer = selected;
    }

    private void OnServerItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is ServerListItem selected) OpenServer(selected);
    }

    private void OnServerListKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter || ServerList.SelectedItem is not ServerListItem selected) return;
        e.Handled = true;
        OpenServer(selected);
    }

    private void OpenServer(ServerListItem selected)
    {
        _viewModel.SelectedServer = selected;
        if (!ReferenceEquals(selected, _viewModel.SelectedServer)) return;
        ServerList.SelectedItem = selected;
        if (!_isNarrow) return;
        _showEditor = true;
        UpdateLayout(ActualWidth);
    }

    private void OnAddServerClick(object sender, RoutedEventArgs e)
    {
        if (!_isNarrow) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_viewModel.SelectedServer is null) return;
            _showEditor = true;
            UpdateLayout(ActualWidth);
        });
    }

    private void OnBackToServers(object sender, RoutedEventArgs e)
    {
        if (!_isNarrow || !_viewModel.TryLeaveEditor()) return;
        _showEditor = false;
        UpdateLayout(ActualWidth);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ServersViewModel.SelectedServer))
        {
            _testScrollGeneration++;
            return;
        }
        if (e.PropertyName is not nameof(ServersViewModel.TestState)) return;

        var generation = ++_testScrollGeneration;
        if (_viewModel.TestState is not
            (ProxyTestState.Success or ProxyTestState.Failed or ProxyTestState.TimedOut or ProxyTestState.Canceled))
            return;
        var version = _viewModel.TestVersion;
        var serverId = _viewModel.SelectedServer?.Server.Id;
        ScheduleTestResultBringIntoView(generation, version, serverId, 0);
    }

    private void ScheduleTestResultBringIntoView(
        int generation,
        long version,
        Guid? serverId,
        int attempt)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isLoaded ||
                generation != _testScrollGeneration ||
                version != _viewModel.TestVersion ||
                serverId != _viewModel.SelectedServer?.Server.Id ||
                !_viewModel.IsTestStatusVisible)
                return;

            if (TestResultInfoBar.ActualHeight <= 0 || EditorSurface.ActualHeight <= 0)
            {
                if (attempt < 2)
                    ScheduleTestResultBringIntoView(generation, version, serverId, attempt + 1);
                return;
            }

            Rect bounds = TestResultInfoBar
                .TransformToVisual(EditorSurface)
                .TransformBounds(new Rect(0, 0, TestResultInfoBar.ActualWidth, TestResultInfoBar.ActualHeight));
            if (bounds.Top >= 0 && bounds.Bottom <= EditorSurface.ActualHeight) return;

            TestResultInfoBar.StartBringIntoView(new BringIntoViewOptions
            {
                AnimationDesired = true,
                VerticalAlignmentRatio = 1
            });
        });
    }

    private void OnServerPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (!_isLoaded || _activating) return;
        _viewModel.Password = ServerPasswordBox.Password;
    }

    private void OnServerPortTextChanged(DependencyObject sender, DependencyProperty dp)
    {
        if (!_isLoaded || _activating || ServerPortBox.FocusState == FocusState.Unfocused) return;
        _viewModel.UpdatePortText(ServerPortBox.Text);
    }

    public void Dispose()
    {
        Loaded -= OnLoaded;
        Unloaded -= OnUnloaded;
        SizeChanged -= OnSizeChanged;
        ServerPortBox.UnregisterPropertyChangedCallback(NumberBox.TextProperty, _portTextCallbackToken);
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel.Dispose();
    }
}
