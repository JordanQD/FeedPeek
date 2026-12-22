using FeedPeek.Models;
using FeedPeek.PluginContracts.Dtos;
using FeedPeek.Services;
using FeedPeek.Helpers;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Windows.System;
using Windows.UI.ViewManagement;

namespace FeedPeek.Pages;

public sealed partial class FollowingPage : Page, IMainPanelPage, IDisposable
{
    private const double LiveItemsFallbackHeight = 76d;
    private static readonly TimeSpan LiveSectionAnimationDuration = TimeSpan.FromMilliseconds(200);

    private readonly IncrementalFeedItemCollection _items;
    private readonly System.Collections.ObjectModel.ObservableCollection<FeedLiveItemRow> _liveItems = [];
    private readonly UISettings _uiSettings = new();
    private Storyboard? _liveToggleStoryboard;
    private Storyboard? _liveSectionVisibilityStoryboard;
    private FeedPeekPanelSession? _session;
    private bool _isLiveSectionExpanded;
    private readonly LiveSectionDisplayMode _initialLiveSectionDisplayMode;
    private bool _isDisposed;
    private bool _hasLoadedItems;
    private bool _hasLoadedExtras;
    private bool _hasAppliedInitialLiveState;
    private bool _isLiveSectionShown;
    private bool _itemTransitionsEnabled;

    public FollowingPage()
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
        LiveItemsRepeater.ItemsSource = _liveItems;
        _initialLiveSectionDisplayMode = AppSettings.LiveSectionDisplayMode;
        _isLiveSectionExpanded = AppSettings.LastLiveSectionExpanded
            ?? (_initialLiveSectionDisplayMode != LiveSectionDisplayMode.Collapsed);
        ApplyLiveSectionState();
    }

    public void Initialize(FeedPeekPanelSession session) => _session = session;

    public async Task LoadCachedAsync(CancellationToken cancellationToken = default)
    {
        var session = _session;
        if (session is null || _isDisposed) return;
        var result = await session.GetFollowingPageAsync(cancellationToken);
        if (_isDisposed || cancellationToken.IsCancellationRequested) return;
        _items.Reset(result.Items, result.HasMore);
        _hasLoadedItems = true;
        ScheduleEnableItemTransitions();
        ApplyLiveSectionState();
        var live = await session.GetCachedLiveItemsAsync(cancellationToken);
        if (_isDisposed || cancellationToken.IsCancellationRequested) return;
        SyncLiveItems(live.Items);
        _hasLoadedExtras = live.IsComplete;
        ApplyLiveSectionState(animateSectionVisibility: _hasAppliedInitialLiveState);
        _hasAppliedInitialLiveState = true;
    }

    public async Task ActivateAsync(CancellationToken cancellationToken = default)
    {
        var session = _session;
        if (session is null || _isDisposed || cancellationToken.IsCancellationRequested) return;
        var result = await session.GetFollowingPageAsync(cancellationToken);
        if (_isDisposed || cancellationToken.IsCancellationRequested) return;
        if (_hasLoadedItems)
        {
            EnableItemTransitions();
        }
        _items.Reset(result.Items, result.HasMore);
        _hasLoadedItems = true;
        ScheduleEnableItemTransitions();
        ApplyLiveSectionState();
        var extras = await session.GetFollowingExtrasAsync(cancellationToken);
        if (_isDisposed || cancellationToken.IsCancellationRequested) return;
        SyncLiveItems(extras.LiveItems);
        _hasLoadedExtras = true;
        ApplyLiveSectionState(animateSectionVisibility: _hasAppliedInitialLiveState);
        _hasAppliedInitialLiveState = true;
    }

    private void SyncLiveItems(IReadOnlyList<PluginLiveItem> incoming)
    {
        if (_liveItems.Count == incoming.Count)
        {
            var identical = true;
            for (var i = 0; i < incoming.Count; i++)
            {
                if (!_liveItems[i].Matches(incoming[i]))
                {
                    identical = false;
                    break;
                }
            }

            if (identical)
            {
                return;
            }
        }

        // Remove creators that are no longer live.
        var incomingKeys = new HashSet<string>(incoming.Count, StringComparer.Ordinal);
        foreach (var item in incoming)
        {
            incomingKeys.Add(item.CreatorKey);
        }

        for (var i = _liveItems.Count - 1; i >= 0; i--)
        {
            if (!incomingKeys.Contains(_liveItems[i].CreatorKey))
            {
                _liveItems.RemoveAt(i);
            }
        }

        // Sync order and updated metadata in place without destroying unchanged items.
        for (var targetIndex = 0; targetIndex < incoming.Count; targetIndex++)
        {
            var next = incoming[targetIndex];
            var existingIndex = -1;
            for (var j = targetIndex; j < _liveItems.Count; j++)
            {
                if (string.Equals(_liveItems[j].CreatorKey, next.CreatorKey, StringComparison.Ordinal))
                {
                    existingIndex = j;
                    break;
                }
            }

            if (existingIndex < 0)
            {
                _liveItems.Insert(targetIndex, new FeedLiveItemRow(next));
                continue;
            }

            if (existingIndex != targetIndex)
            {
                _liveItems.Move(existingIndex, targetIndex);
            }

            if (!_liveItems[targetIndex].Matches(next))
            {
                _liveItems[targetIndex] = new FeedLiveItemRow(next);
            }
        }
    }

    private void LiveSectionToggleButton_Click(object sender, RoutedEventArgs e)
    {
        _isLiveSectionExpanded = !_isLiveSectionExpanded;
        RememberLiveSectionState();
        ApplyLiveSectionState(animate: true);
    }

    internal void RememberLiveSectionState()
    {
        // An explicit display-mode change in settings wins over a page created before that change.
        if (!_isDisposed && _initialLiveSectionDisplayMode != LiveSectionDisplayMode.Hidden
            && _initialLiveSectionDisplayMode == AppSettings.LiveSectionDisplayMode)
            AppSettings.LastLiveSectionExpanded = _isLiveSectionExpanded;
    }

    private async void LiveItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: FeedLiveItemRow item }
            || !Uri.TryCreate(item.Url, UriKind.Absolute, out var uri))
        {
            return;
        }

        await Launcher.LaunchUriAsync(uri);
    }

    private async void ItemRoot_RightTapped(object sender, Microsoft.UI.Xaml.Input.RightTappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: FeedItemRow item } target && _session is not null)
        {
            await FeedItemMenuHelper.ShowItemMenuAsync(target, e, item, _session, MainPanelSection.Following);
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

    private void LiveItemsRepeater_ElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (!_uiSettings.AnimationsEnabled || args.Element is not UIElement element)
        {
            return;
        }

        var visual = ElementCompositionPreview.GetElementVisual(element);
        var compositor = visual.Compositor;

        var offsetAnim = compositor.CreateVector3KeyFrameAnimation();
        offsetAnim.Target = "Offset";
        offsetAnim.InsertExpressionKeyFrame(1f, "this.FinalValue");
        offsetAnim.Duration = LiveSectionAnimationDuration;

        var implicitAnimations = compositor.CreateImplicitAnimationCollection();
        implicitAnimations["Offset"] = offsetAnim;
        visual.ImplicitAnimations = implicitAnimations;

        var showAnim = compositor.CreateScalarKeyFrameAnimation();
        showAnim.Target = "Opacity";
        showAnim.InsertKeyFrame(0f, 0f);
        showAnim.InsertKeyFrame(1f, 1f);
        showAnim.Duration = LiveSectionAnimationDuration;
        ElementCompositionPreview.SetImplicitShowAnimation(element, showAnim);

        var hideAnim = compositor.CreateScalarKeyFrameAnimation();
        hideAnim.Target = "Opacity";
        hideAnim.InsertKeyFrame(1f, 0f);
        hideAnim.Duration = TimeSpan.FromMilliseconds(180);
        ElementCompositionPreview.SetImplicitHideAnimation(element, hideAnim);
    }

    private void ApplyLiveSectionState(bool animate = false, bool animateSectionVisibility = false)
    {
        var isHidden = AppSettings.LiveSectionDisplayMode == LiveSectionDisplayMode.Hidden;
        var shouldShowSection = !isHidden && _liveItems.Count > 0;
        EmptyPanel.Visibility = _hasLoadedItems && _items.Count == 0
            && (isHidden || (_hasLoadedExtras && _liveItems.Count == 0))
            ? Visibility.Visible
            : Visibility.Collapsed;

        ApplyLiveSectionVisibility(shouldShowSection, animateSectionVisibility);

        var targetExpanded = _isLiveSectionExpanded;
        var targetAngle = targetExpanded ? 180d : 0d;
        var targetOpacity = targetExpanded ? 1d : 0d;

        if (!animate || !_uiSettings.AnimationsEnabled || !shouldShowSection)
        {
            StopLiveToggleAnimation();
            LiveSectionChevronRotate.Angle = targetAngle;
            LiveItemsScrollViewer.Height = targetExpanded ? double.NaN : 0d;
            LiveItemsScrollViewer.Opacity = targetOpacity;
            LiveItemsScrollViewer.Visibility = targetExpanded ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        var wasCollapsed = LiveItemsScrollViewer.Visibility != Visibility.Visible;
        var fromHeight = wasCollapsed
            ? 0d
            : (double.IsNaN(LiveItemsScrollViewer.Height) ? LiveItemsScrollViewer.ActualHeight : LiveItemsScrollViewer.Height);
        var fromOpacity = wasCollapsed ? 0d : LiveItemsScrollViewer.Opacity;
        var fromAngle = LiveSectionChevronRotate.Angle;

        StopLiveToggleAnimation();

        var targetHeight = 0d;
        if (targetExpanded)
        {
            LiveItemsScrollViewer.Visibility = Visibility.Visible;
            targetHeight = MeasureLiveItemsExpandedHeight();
            LiveItemsScrollViewer.Height = fromHeight;
            LiveItemsScrollViewer.Opacity = fromOpacity;
        }

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        var heightAnim = new DoubleAnimation
        {
            From = fromHeight,
            To = targetHeight,
            Duration = new Duration(LiveSectionAnimationDuration),
            EasingFunction = ease,
            EnableDependentAnimation = true,
        };
        Storyboard.SetTarget(heightAnim, LiveItemsScrollViewer);
        Storyboard.SetTargetProperty(heightAnim, "Height");

        var opacityAnim = new DoubleAnimation
        {
            From = fromOpacity,
            To = targetOpacity,
            Duration = new Duration(LiveSectionAnimationDuration),
            EasingFunction = ease,
        };
        Storyboard.SetTarget(opacityAnim, LiveItemsScrollViewer);
        Storyboard.SetTargetProperty(opacityAnim, "Opacity");

        var chevronAnim = new DoubleAnimation
        {
            From = fromAngle,
            To = targetAngle,
            Duration = new Duration(LiveSectionAnimationDuration),
            EasingFunction = ease,
        };
        Storyboard.SetTarget(chevronAnim, LiveSectionChevronRotate);
        Storyboard.SetTargetProperty(chevronAnim, "Angle");

        var storyboard = new Storyboard();
        storyboard.Children.Add(heightAnim);
        storyboard.Children.Add(opacityAnim);
        storyboard.Children.Add(chevronAnim);
        storyboard.Completed += (_, _) =>
        {
            if (_liveToggleStoryboard != storyboard)
            {
                return;
            }

            _liveToggleStoryboard = null;
            LiveSectionChevronRotate.Angle = targetAngle;
            LiveItemsScrollViewer.Height = targetExpanded ? double.NaN : 0d;
            LiveItemsScrollViewer.Opacity = targetOpacity;
            if (!targetExpanded)
            {
                LiveItemsScrollViewer.Visibility = Visibility.Collapsed;
            }
        };

        _liveToggleStoryboard = storyboard;
        storyboard.Begin();
    }

    private double MeasureLiveItemsExpandedHeight()
    {
        LiveItemsScrollViewer.Height = double.NaN;
        var availableWidth = LiveCreatorsSection.ActualWidth > 24d
            ? LiveCreatorsSection.ActualWidth - 24d
            : double.PositiveInfinity;
        LiveItemsScrollViewer.Measure(new Windows.Foundation.Size(availableWidth, double.PositiveInfinity));
        return LiveItemsScrollViewer.DesiredSize.Height > 0d
            ? LiveItemsScrollViewer.DesiredSize.Height
            : LiveItemsFallbackHeight;
    }

    private void ApplyLiveSectionVisibility(bool shouldShow, bool animate)
    {
        if (!animate || !_uiSettings.AnimationsEnabled || shouldShow == _isLiveSectionShown)
        {
            StopLiveSectionVisibilityAnimation();
            _isLiveSectionShown = shouldShow;
            LiveCreatorsSection.Height = double.NaN;
            LiveCreatorsSection.Opacity = shouldShow ? 1d : 0d;
            LiveCreatorsSection.Visibility = shouldShow ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        _isLiveSectionShown = shouldShow;
        StopLiveSectionVisibilityAnimation();

        double fromHeight;
        double targetHeight;
        double fromOpacity;
        double targetOpacity;

        if (shouldShow)
        {
            LiveCreatorsSection.Visibility = Visibility.Visible;
            LiveCreatorsSection.Height = double.NaN;
            LiveCreatorsSection.Measure(new Windows.Foundation.Size(
                ItemsListView.ActualWidth > 16d ? ItemsListView.ActualWidth - 16d : double.PositiveInfinity,
                double.PositiveInfinity));
            targetHeight = LiveCreatorsSection.DesiredSize.Height > 0d
                ? LiveCreatorsSection.DesiredSize.Height
                : LiveItemsFallbackHeight + 36d;
            fromHeight = 0d;
            fromOpacity = 0d;
            targetOpacity = 1d;
            LiveCreatorsSection.Height = 0d;
            LiveCreatorsSection.Opacity = 0d;
        }
        else
        {
            fromHeight = LiveCreatorsSection.ActualHeight > 0d
                ? LiveCreatorsSection.ActualHeight
                : LiveItemsFallbackHeight + 36d;
            targetHeight = 0d;
            fromOpacity = LiveCreatorsSection.Opacity;
            targetOpacity = 0d;
            LiveCreatorsSection.Height = fromHeight;
        }

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        var heightAnim = new DoubleAnimation
        {
            From = fromHeight,
            To = targetHeight,
            Duration = new Duration(LiveSectionAnimationDuration),
            EasingFunction = ease,
            EnableDependentAnimation = true,
        };
        Storyboard.SetTarget(heightAnim, LiveCreatorsSection);
        Storyboard.SetTargetProperty(heightAnim, "Height");

        var opacityAnim = new DoubleAnimation
        {
            From = fromOpacity,
            To = targetOpacity,
            Duration = new Duration(LiveSectionAnimationDuration),
            EasingFunction = ease,
        };
        Storyboard.SetTarget(opacityAnim, LiveCreatorsSection);
        Storyboard.SetTargetProperty(opacityAnim, "Opacity");

        var storyboard = new Storyboard();
        storyboard.Children.Add(heightAnim);
        storyboard.Children.Add(opacityAnim);
        storyboard.Completed += (_, _) =>
        {
            if (_liveSectionVisibilityStoryboard != storyboard)
            {
                return;
            }

            _liveSectionVisibilityStoryboard = null;
            LiveCreatorsSection.Height = double.NaN;
            LiveCreatorsSection.Opacity = targetOpacity;
            if (!shouldShow)
            {
                LiveCreatorsSection.Visibility = Visibility.Collapsed;
            }
        };

        _liveSectionVisibilityStoryboard = storyboard;
        storyboard.Begin();
    }

    private void StopLiveSectionVisibilityAnimation()
    {
        if (_liveSectionVisibilityStoryboard is null)
        {
            return;
        }

        _liveSectionVisibilityStoryboard.Stop();
        _liveSectionVisibilityStoryboard = null;
    }

    private void StopLiveToggleAnimation()
    {
        if (_liveToggleStoryboard is null)
        {
            return;
        }

        _liveToggleStoryboard.Stop();
        _liveToggleStoryboard = null;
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
            return await session.LoadMoreFollowingItemsAsync(offset, cancellationToken);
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

    private async void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: FeedItemRow item } && _session is not null)
        {
            try
            {
                await _session.SetSavedAsync(item, true);
            }
            catch
            {
                // The session already reports the actionable error through its status notification.
            }
        }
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
        _items.StopLoading();
        _session = null;
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        StopLiveToggleAnimation();
        StopLiveSectionVisibilityAnimation();
        _items.StopLoading();
        _session = null;
        ItemsListView.ItemsSource = null;
        LiveItemsRepeater.ItemsSource = null;
        _items.Clear();
        _liveItems.Clear();
    }
}
