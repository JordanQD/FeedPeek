using FeedPeek.Models;
using FeedPeek.Services;
using FeedPeek.Helpers;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace FeedPeek.Pages;

public sealed partial class ViewLaterPage : Page, IMainPanelPage, IDisposable
{
    private readonly IncrementalFeedItemCollection _items;
    private FeedPeekPanelSession? _session;
    private bool _isDisposed;
    private bool _hasLoadedItems;
    private bool _itemTransitionsEnabled;

    public ViewLaterPage()
    {
        _items = new IncrementalFeedItemCollection(LoadMoreAsync);
        InitializeComponent();
        ItemsListView.ItemsSource = _items;
        // Middle click is handled on the list itself, and with handledEventsToo, so a row that is
        // still being realised right after the panel opens cannot swallow the press.
        ItemsListView.AddHandler(
            UIElement.PointerPressedEvent,
            new PointerEventHandler(ItemsListView_PointerPressed),
            handledEventsToo: true);
    }

    public void Initialize(FeedPeekPanelSession session)
    {
        UnsubscribeFromSession();
        _session = session;
        _session.ItemSavedChanged += Session_ItemSavedChanged;
    }

    public Task LoadCachedAsync(CancellationToken cancellationToken = default)
        => ActivateAsync(cancellationToken);

    public async Task ActivateAsync(CancellationToken cancellationToken = default)
    {
        if (_session is null || _isDisposed) return;
        var result = await _session.GetViewLaterPageAsync(cancellationToken);
        if (_isDisposed) return;
        if (_hasLoadedItems)
        {
            EnableItemTransitions();
        }
        _items.Reset(result.Items, result.HasMore);
        _hasLoadedItems = true;
        ScheduleEnableItemTransitions();
        EmptyPanel.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task<FeedItemLoadResult> LoadMoreAsync(int offset, CancellationToken cancellationToken)
    {
        var session = _session;
        if (session is null || _isDisposed)
        {
            return new FeedItemLoadResult([], false);
        }

        try
        {
            return await session.LoadMoreViewLaterItemsAsync(offset, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return new FeedItemLoadResult([], false);
        }
        catch
        {
            return new FeedItemLoadResult([], false);
        }
    }

    private async void ItemsListView_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is FeedItemRow item && _session is not null)
            await _session.MarkReadAndLaunchAsync(item);
    }

    private async void RemoveButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: FeedItemRow item } || _session is null) return;
        try
        {
            // The session raises ItemSavedChanged, which drops the row from this list.
            await _session.SetSavedAsync(item, false);
        }
        catch
        {
            // The session already reports the actionable error through its status notification.
        }
    }

    private async void ItemRoot_RightTapped(object sender, Microsoft.UI.Xaml.Input.RightTappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: FeedItemRow item } target && _session is not null)
        {
            await FeedItemMenuHelper.ShowItemMenuAsync(target, e, item, _session, MainPanelSection.ViewLater);
        }
    }

    private async void ItemsListView_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_session is null || !e.GetCurrentPoint(ItemsListView).Properties.IsMiddleButtonPressed)
        {
            return;
        }

        if (ResolveItemFromPointer(e.OriginalSource as DependencyObject) is not FeedItemRow item)
        {
            return;
        }

        e.Handled = true;
        try
        {
            await _session.OpenItemInBackgroundAsync(item);
        }
        catch
        {
            // The session already reports the actionable error through its status notification.
        }
    }

    /// <summary>
    /// Resolves the pressed row through the list instead of through the element's DataContext.
    /// The list is rebuilt once the first refresh finishes, so right after the panel opens a row
    /// can still be settling; reading DataContext then would turn the press into a silent no-op.
    /// A press inside a button (the watch-later overlay) resolves to <see langword="null"/> so that
    /// button keeps its own behaviour.
    /// </summary>
    private FeedItemRow? ResolveItemFromPointer(DependencyObject? source)
    {
        for (var node = source; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is Button)
            {
                return null;
            }

            if (node is ListViewItem container)
            {
                return ItemsListView.ItemFromContainer(container) as FeedItemRow;
            }
        }

        return null;
    }

    private void Session_ItemSavedChanged(object? sender, FeedItemSavedChangedEventArgs e)
    {
        if (_isDisposed || e.IsSaved) return;
        _items.Remove(e.Item);
        EmptyPanel.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UnsubscribeFromSession()
    {
        if (_session is null) return;
        _session.ItemSavedChanged -= Session_ItemSavedChanged;
    }

    private void ScheduleEnableItemTransitions()
    {
        if (_itemTransitionsEnabled || _isDisposed) return;
        DispatcherQueue.TryEnqueue(
            Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
            EnableItemTransitions);
    }

    private void EnableItemTransitions()
    {
        if (_itemTransitionsEnabled || _isDisposed) return;
        if (ItemsListView.ItemsPanelRoot is not Panel panel)
        {
            return;
        }

        _itemTransitionsEnabled = true;
        ItemsListView.ItemContainerTransitions = new TransitionCollection
        {
            new AddDeleteThemeTransition(),
            new ReorderThemeTransition(),
        };
        panel.ChildrenTransitions = new TransitionCollection
        {
            new AddDeleteThemeTransition(),
            new ReorderThemeTransition(),
        };
    }

    public void ResetScrollPosition()
    {
        if (_items.Count > 0) ItemsListView.ScrollIntoView(_items[0]);
    }

    public void Deactivate()
    {
        UnsubscribeFromSession();
        _items.StopLoading();
        _session = null;
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        UnsubscribeFromSession();
        _items.StopLoading();
        _session = null;
        ItemsListView.ItemsSource = null;
        _items.Clear();
    }
}
