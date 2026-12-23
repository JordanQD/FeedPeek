using FeedPeek.Core.Models;
using FeedPeek.Services;
using Microsoft.UI.Xaml.Data;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Windows.Foundation;

namespace FeedPeek.Models;

/// <summary>
/// Virtualized list source with true incremental append. First page is set via
/// <see cref="Reset"/>; scroll-near-end loads call <see cref="LoadMoreItemsAsync"/> and only
/// append unseen keys so existing rows and their bitmaps are not rebuilt.
/// </summary>
internal sealed class IncrementalFeedItemCollection(
    Func<int, CancellationToken, Task<FeedItemLoadResult>> loadMore) :
    ObservableCollection<FeedItemRow>,
    ISupportIncrementalLoading
{
    private readonly Func<int, CancellationToken, Task<FeedItemLoadResult>> _loadMore = loadMore
        ?? throw new ArgumentNullException(nameof(loadMore));
    private readonly HashSet<(string ProviderId, string SourceId, string ItemId)> _keys = [];
    private readonly SemaphoreSlim _loadGate = new(1, 1);

    public bool HasMoreItems { get; private set; }

    public void Reset(IReadOnlyList<FeedItemRow> items, bool hasMore)
    {
        var incoming = Deduplicate(items);
        if (incoming.Count == 0)
        {
            HasMoreItems = hasMore;
            if (Count > 0)
            {
                _keys.Clear();
                Clear();
            }
            return;
        }

        if (Count == 0)
        {
            HasMoreItems = hasMore;
            AppendCore(incoming);
            return;
        }

        // If the incoming page shares no items with the current list (e.g. source filter changed),
        // replace the collection cleanly rather than churning every row one by one.
        var hasOverlap = false;
        foreach (var item in incoming)
        {
            if (_keys.Contains(KeyOf(item)))
            {
                hasOverlap = true;
                break;
            }
        }

        if (!hasOverlap)
        {
            HasMoreItems = hasMore;
            _keys.Clear();
            Clear();
            AppendCore(incoming);
            return;
        }

        // In-place diff over the top window: preserves existing containers, avoids ListView reset
        // flicker, and triggers native AddDelete/Reorder transitions for newly arrived items even
        // when multi-source timestamps interleave below index 0.
        for (var targetIndex = 0; targetIndex < incoming.Count; targetIndex++)
        {
            var next = incoming[targetIndex];
            var nextKey = KeyOf(next);
            if (targetIndex < Count && KeyOf(this[targetIndex]) == nextKey)
            {
                continue;
            }

            var existingIndex = -1;
            for (var j = targetIndex + 1; j < Count; j++)
            {
                if (KeyOf(this[j]) == nextKey)
                {
                    existingIndex = j;
                    break;
                }
            }

            if (existingIndex >= 0)
            {
                Move(existingIndex, targetIndex);
            }
            else if (_keys.Add(nextKey))
            {
                Insert(targetIndex, next);
            }
        }

        // If the server returned the full list (no more pages), trim any stale trailing items.
        if (!hasMore)
        {
            while (Count > incoming.Count)
            {
                var lastIndex = Count - 1;
                _keys.Remove(KeyOf(this[lastIndex]));
                RemoveAt(lastIndex);
            }
        }

        HasMoreItems = hasMore || Count > incoming.Count;
        RefreshPublishedTexts();
    }

    private static (string ProviderId, string SourceId, string ItemId) KeyOf(FeedItemRow item)
        => (item.ProviderId, item.SourceId, item.ItemId);

    private static List<FeedItemRow> Deduplicate(IReadOnlyList<FeedItemRow> items)
    {
        var seen = new HashSet<(string ProviderId, string SourceId, string ItemId)>(items.Count);
        var result = new List<FeedItemRow>(items.Count);
        foreach (var item in items)
        {
            if (seen.Add(KeyOf(item)))
            {
                result.Add(item);
            }
        }
        return result;
    }

    private void RefreshPublishedTexts()
    {
        foreach (var item in this)
        {
            item.RefreshPublishedText();
        }
    }

    public void Append(IReadOnlyList<FeedItemRow> items, bool hasMore)
    {
        HasMoreItems = hasMore;
        AppendCore(items);
    }

    public IAsyncOperation<LoadMoreItemsResult> LoadMoreItemsAsync(uint count)
        => LoadMoreCoreAsync().AsAsyncOperation();

    public void StopLoading() => HasMoreItems = false;

    private void AppendCore(IReadOnlyList<FeedItemRow> items)
    {
        foreach (var item in items)
        {
            // Logical key: the same video can appear under updates / history / view-later feed ids.
            if (_keys.Add((item.ProviderId, item.SourceId, item.ItemId)))
            {
                Add(item);
            }
        }
    }

    private async Task<LoadMoreItemsResult> LoadMoreCoreAsync()
    {
        await _loadGate.WaitAsync();
        try
        {
            if (!HasMoreItems)
            {
                return new LoadMoreItemsResult { Count = 0 };
            }

            var before = Count;
            try
            {
                var result = await _loadMore(Count, CancellationToken.None);

                // ObservableCollection must be mutated on the UI thread.
                var tcs = new TaskCompletionSource<LoadMoreItemsResult>();
                var dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
                void Finish()
                {
                    try
                    {
                        Append(result.Items, result.HasMore);
                        var added = (uint)Math.Max(0, Count - before);
                        if (added == 0)
                        {
                            HasMoreItems = false;
                        }
                        tcs.SetResult(new LoadMoreItemsResult { Count = added });
                    }
                    catch (Exception ex)
                    {
                        HasMoreItems = false;
                        tcs.SetException(ex);
                    }
                }

                if (dispatcher is null)
                {
                    Finish();
                }
                else
                {
                    dispatcher.TryEnqueue(Finish);
                }

                return await tcs.Task;
            }
            catch (Exception)
            {
                HasMoreItems = false;
                return new LoadMoreItemsResult { Count = 0 };
            }
        }
        finally
        {
            _loadGate.Release();
        }
    }
}
