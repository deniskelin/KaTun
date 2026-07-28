using System.Collections.Specialized;
using AppTun.WinUI.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace AppTun.WinUI.Pages;

internal sealed partial class LogsPage : Page, IDisposable
{
    private readonly LogsViewModel _viewModel;
    private ScrollViewer? _scrollViewer;
    private bool _followTail = true;
    private bool _programmaticScroll;

    public LogsPage(LogsViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _viewModel.Activate();
        _viewModel.FilteredEntries.CollectionChanged += OnEntriesChanged;
        DispatcherQueue.TryEnqueue(InitializeScrollTracking);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _viewModel.FilteredEntries.CollectionChanged -= OnEntriesChanged;
        DetachScrollTracking();
        _viewModel.Deactivate();
    }

    private void OnEntriesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (!_followTail || _viewModel.FilteredEntries.Count == 0) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_followTail || _viewModel.FilteredEntries.Count == 0) return;
            _programmaticScroll = true;
            LogList.ScrollIntoView(_viewModel.FilteredEntries[^1]);
            DispatcherQueue.TryEnqueue(() => _programmaticScroll = false);
        });
    }

    private void InitializeScrollTracking()
    {
        DetachScrollTracking();
        _scrollViewer = FindDescendant<ScrollViewer>(LogList);
        if (_scrollViewer is null) return;
        _scrollViewer.ViewChanged += OnScrollViewChanged;
        _followTail = true;
        if (_viewModel.FilteredEntries.Count > 0) LogList.ScrollIntoView(_viewModel.FilteredEntries[^1]);
    }

    private void OnScrollViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (_programmaticScroll || _scrollViewer is null) return;
        _followTail = _scrollViewer.ScrollableHeight - _scrollViewer.VerticalOffset <= 2;
    }

    private void DetachScrollTracking()
    {
        if (_scrollViewer is not null) _scrollViewer.ViewChanged -= OnScrollViewChanged;
        _scrollViewer = null;
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match) return match;
            if (FindDescendant<T>(child) is { } descendant) return descendant;
        }
        return null;
    }

    public void Dispose()
    {
        _viewModel.FilteredEntries.CollectionChanged -= OnEntriesChanged;
        DetachScrollTracking();
        _viewModel.Dispose();
    }
}
