using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using NAITool.Services;
using Windows.Foundation;

namespace NAITool;

public sealed partial class MainWindow
{
    private readonly HistoryRowSource _historyRows = new();
    private ScrollViewer? _historyListScrollViewer;
    private XamlRoot? _historyXamlRoot;
    private bool _historyRefreshQueued;
    private bool _historyResetScrollRequested;
    private int _historyColumns = 1;
    private double _historyCellWidth = 220;
    private double _historyCellHeight = 140;
    private HistoryAnchor? _historyPendingAnchor;
    private int _historyAnchorRow = -1;
    private bool _historyRestoringAnchor;
    private sealed record HistoryAnchor(HistoryLocation Location, double ViewportY, double RowFraction = 0);
    private bool _historyLoadMoreQueued;

    private void RefreshHistoryPanel(bool resetScroll = false)
    {
        _historyResetScrollRequested |= resetScroll;
        if (_historyRefreshQueued || _historyClosed) return;
        _historyPendingAnchor ??= CaptureHistoryAnchor();
        _historyRefreshQueued = true;
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            _historyRefreshQueued = false;
            if (_historyClosed) return;
            bool reset = _historyResetScrollRequested;
            _historyResetScrollRequested = false;
            var anchor = (reset ? null : CaptureHistoryAnchor())
                ?? new HistoryAnchor(new HistoryLocation(_selectedHistoryDate), 0);
            _historyRestoringAnchor = false;
            _historyRows.Reset(_historyFiles, IsShowingHistoryFavorites ? [] : _historyPendingItems,
                _historyColumns, _historyCellWidth, _historyCellHeight, HistoryRowSource.PageSize, anchor.Location);
            HistoryEmptyState.Text = L(IsShowingHistoryFavorites ? "gallery.favorites_empty" : "history.empty");
            HistoryEmptyState.Visibility = _historyRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            HistoryListView.Visibility = _historyRows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            _historyPendingAnchor = anchor;
            RestoreHistoryAnchor();
            QueueHistoryThumbnailPump();
        });
    }

    private void OnHistoryListSizeChanged(object sender, SizeChangedEventArgs e) => UpdateHistoryLayout();

    private void OnHistoryContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (!args.InRecycleQueue && args.Item is HistoryRow row)
            SizeHistoryContainer(args.ItemContainer, row);
    }

    private void SizeHistoryContainer(SelectorItem container, HistoryRow row)
    {
        // A recycled ItemsControl can measure at zero before its thumbnails bind. Reserve the
        // cell height plus the host's 2-DIP padding and 2-DIP margin on each vertical edge.
        container.MinHeight = row.IsSeparator ? 0 : _historyCellHeight + 8;
    }

    private void OnGalleryImageSizeChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        // Saved with the other preferences; dragging only queues a coalesced layout refresh.
        _settings.Settings.GalleryThumbnailHeight = e.NewValue;
        if (_currentMode == AppMode.Gallery) UpdateHistoryLayout();
    }

    private void UpdateHistoryLayout()
    {
        if (HistoryListView == null) return;
        // Reserve the vertical scrollbar gutter. All sizes here are DIPs, including at high DPI.
        double width = Math.Max(80, HistoryListView.ActualWidth - 16);
        bool isGallery = _currentMode == AppMode.Gallery;
        double cellHeight = isGallery ? _settings.Settings.GalleryThumbnailHeight
            : 140 * (width - 16) / (AppSettings.DefaultHistorySidebarWidth - 32);
        // Preserve the original gallery density at the default size, scaling both dimensions.
        double columnWidth = 200 * cellHeight / AppSettings.DefaultGalleryThumbnailHeight;
        int columns = isGallery ? Math.Max(1, (int)(width / columnWidth)) : 1;
        double cellWidth = Math.Floor(width / columns) - 16;
        if (columns == _historyColumns && Math.Abs(cellWidth - _historyCellWidth) < 1 &&
            Math.Abs(cellHeight - _historyCellHeight) < 1) return;
        _historyPendingAnchor ??= CaptureHistoryAnchor();
        bool regroup = columns != _historyColumns;
        _historyColumns = columns;
        _historyCellWidth = cellWidth;
        _historyCellHeight = cellHeight;
        if (regroup) RefreshHistoryPanel();
        else
        {
            _historyRows.ResizeCells(cellWidth, cellHeight);
            // Realized rows can outlive the bounded row cache.
            if (HistoryListView.ItemsPanelRoot is { } panel)
            {
                foreach (var container in panel.Children.OfType<ListViewItem>())
                {
                    // A fast mode change can resize a prepared container before Content is set.
                    var row = container.Content as HistoryRow ?? HistoryListView.ItemFromContainer(container) as HistoryRow;
                    if (row == null) continue;
                    SizeHistoryContainer(container, row);
                    foreach (var item in row.Items) item.Resize(cellWidth, cellHeight);
                }
            }
            RestoreHistoryAnchor(scrollIntoView: false);
            QueueHistoryThumbnailPump();
        }
    }

    private HistoryAnchor? CaptureHistoryAnchor()
    {
        if (_historyPendingAnchor != null) return _historyPendingAnchor;
        if (_historyListScrollViewer == null || HistoryListView.ItemsPanelRoot == null) return null;
        var viewport = _historyListScrollViewer;
        return HistoryListView.ItemsPanelRoot.Children.OfType<ListViewItem>()
            .Select(container => (Container: container, Top: container.TransformToVisual(viewport).TransformPoint(new Point()).Y))
            .Where(entry => entry.Top + entry.Container.ActualHeight > 0 && entry.Top < viewport.ViewportHeight)
            .OrderBy(entry => Math.Abs(entry.Top + entry.Container.ActualHeight / 2 - viewport.ViewportHeight / 2))
            .Select(entry => entry.Container.Content is HistoryRow row
                ? new HistoryAnchor(row.Location, viewport.ViewportHeight / 2,
                    Math.Clamp((viewport.ViewportHeight / 2 - entry.Top) / Math.Max(1, entry.Container.ActualHeight), 0, 1))
                : null).FirstOrDefault(anchor => anchor != null);
    }

    private void RestoreHistoryAnchor(bool scrollIntoView = true)
    {
        if (_historyRows.Count == 0 || _historyPendingAnchor == null)
        {
            _historyPendingAnchor = null;
            return;
        }
        _historyAnchorRow = _historyRows.Locate(_historyPendingAnchor.Location);
        var target = _historyRows.GetScrollTarget(_historyAnchorRow);
        _historyRestoringAnchor = true;
        if (scrollIntoView || HistoryListView.ContainerFromIndex(_historyAnchorRow - _historyRows.FirstRow) == null)
            HistoryListView.ScrollIntoView(target, ScrollIntoViewAlignment.Leading);
    }

    private void OnHistoryLayoutUpdated(object? sender, object e)
    {
        // The list can be Loaded while collapsed, before its template has a ScrollViewer.
        if (_historyListScrollViewer is not { IsLoaded: true } &&
            HistoryListView.IsLoaded && HistoryListView.ItemsPanelRoot != null)
            SetHistoryScrollViewer(FindHistoryDescendant<ScrollViewer>(HistoryListView));

        TryCompleteHistoryAnchorRestore();
        QueueHistoryLoadMore();
    }

    private void TryCompleteHistoryAnchorRestore()
    {
        int index = _historyAnchorRow - _historyRows.FirstRow;
        if (!_historyRestoringAnchor || _historyRefreshQueued || _historyPendingAnchor == null ||
            _historyListScrollViewer == null || (uint)index >= (uint)_historyRows.Count ||
            HistoryListView.ContainerFromIndex(index) is not ListViewItem container || _historyRows.IndexOf(container.Content) != index)
            return;

        var anchor = _historyPendingAnchor;
        double top = container.TransformToVisual(_historyListScrollViewer).TransformPoint(new Point()).Y;
        _historyRestoringAnchor = false;
        _historyPendingAnchor = null;
        _historyListScrollViewer.ChangeView(null,
            Math.Max(0, _historyListScrollViewer.VerticalOffset + top + container.ActualHeight * anchor.RowFraction - anchor.ViewportY),
            null, disableAnimation: true);
    }

    private void OnHistoryListViewLoaded(object sender, RoutedEventArgs e)
    {
        if (_historyXamlRoot != null) _historyXamlRoot.Changed -= OnHistoryXamlRootChanged;
        _historyXamlRoot = HistoryListView.XamlRoot;
        if (_historyXamlRoot != null) _historyXamlRoot.Changed += OnHistoryXamlRootChanged;
        UpdateHistoryLayout();
        RestoreHistoryAnchor();
        QueueHistoryThumbnailPump();
    }

    private void OnHistoryListViewUnloaded(object sender, RoutedEventArgs e)
    {
        if (_historyXamlRoot != null) _historyXamlRoot.Changed -= OnHistoryXamlRootChanged;
        _historyXamlRoot = null;
        SetHistoryScrollViewer(null);
        CancelHistoryThumbnailRequests();
    }

    private void SetHistoryScrollViewer(ScrollViewer? viewer)
    {
        if (_historyListScrollViewer != null) _historyListScrollViewer.ViewChanged -= OnHistoryViewportChanged;
        _historyListScrollViewer = viewer;
        if (viewer != null) viewer.ViewChanged += OnHistoryViewportChanged;
    }

    private void OnHistoryViewportChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        QueueHistoryThumbnailPump();
        QueueHistoryLoadMore();
    }

    private HistoryPage GetNeededHistoryPage()
    {
        if (_historyClosed || _historyRefreshQueued || _historyResizePointerId != null ||
            (!_historyRows.HasOlder && !_historyRows.HasNewer) || PanelHistory.Visibility != Visibility.Visible || !HistoryListView.IsLoaded ||
            HistoryListView.Visibility != Visibility.Visible || HistoryListView.ItemsPanelRoot is not ItemsStackPanel panel)
            return HistoryPage.None;

        // A jump from the very top can leave the old viewport visible for one layout.
        // Don't prepend again before WinUI has scrolled to the shifted row.
        if (panel.FirstVisibleIndex == 0 && _historyRestoringAnchor && _historyListScrollViewer != null &&
            _historyAnchorRow - _historyRows.FirstRow > panel.LastVisibleIndex)
            return HistoryPage.None;
        return _historyRows.NeededPage(panel.FirstVisibleIndex, panel.LastVisibleIndex);
    }

    private void QueueHistoryLoadMore()
    {
        if (_historyLoadMoreQueued || GetNeededHistoryPage() == HistoryPage.None) return;
        _historyLoadMoreQueued = DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            _historyLoadMoreQueued = false;
            var page = GetNeededHistoryPage();
            // KeepItemsInView preserves the viewport during normal prefetch. At index zero
            // WinUI instead sticks to the top, which would immediately request another page.
            HistoryAnchor? topAnchor = null;
            if (page == HistoryPage.Newer && HistoryListView.ItemsPanelRoot is ItemsStackPanel { FirstVisibleIndex: 0 } &&
                _historyListScrollViewer is { } viewer)
                topAnchor = new HistoryAnchor(_historyRows.GetRow(0).Location, -viewer.VerticalOffset);

            _historyRows.LoadPage(page);
            if (topAnchor != null)
            {
                _historyPendingAnchor = topAnchor;
                RestoreHistoryAnchor();
            }
        });
    }

    private void OnHistoryXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => QueueHistoryThumbnailPump();

    private static T? FindHistoryDescendant<T>(DependencyObject? root, Func<T, bool>? predicate = null) where T : DependencyObject
    {
        if (root == null) return null;
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match && (predicate == null || predicate(match))) return match;
            var nested = FindHistoryDescendant(child, predicate);
            if (nested != null) return nested;
        }
        return null;
    }
}
