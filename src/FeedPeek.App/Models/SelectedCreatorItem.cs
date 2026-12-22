using FeedPeek.Core.Models;
using FeedPeek.Helpers;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using System.ComponentModel;

namespace FeedPeek.Models;

/// <summary>
/// Observable view model for a selected creator row inside NotificationDetailPage.
/// Updating switches mutates this item in place so the ListView/SettingsExpander
/// never clears, recycles, or twitches.
/// </summary>
public sealed class SelectedCreatorItem : INotifyPropertyChanged
{
    private bool _updatesEnabled;
    private bool _liveEnabled;
    private bool _isAvailable;
    private CreatorFollowState? _followState;

    public SelectedCreatorItem(NotificationRuleRow row)
    {
        IdentityKey = row.CreatorIdentityKey;
        DisplayName = row.DisplayName;
        IconSource = row.IconSource;
        SupportsUpdates = row.SupportsUpdates;
        SupportsLive = row.SupportsLive;
        _updatesEnabled = row.UpdatesEnabled;
        _liveEnabled = row.LiveEnabled;
        _isAvailable = row.IsAvailable;
        _followState = row.FollowState;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string IdentityKey { get; }
    public string DisplayName { get; }
    public ImageSource? IconSource { get; }
    public bool SupportsUpdates { get; }
    public bool SupportsLive { get; }
    public Visibility UpdatesCardVisibility => SupportsUpdates ? Visibility.Visible : Visibility.Collapsed;
    public Visibility LiveCardVisibility => SupportsLive ? Visibility.Visible : Visibility.Collapsed;

    public bool UpdatesEnabled => _updatesEnabled;
    public bool LiveEnabled => _liveEnabled;

    public string StatusText
    {
        get
        {
            if (_followState is CreatorFollowState.NotFollowed)
                return L("NotificationCreatorNotFollowed", "已取消关注 / 暂不可用");
            if (_followState is CreatorFollowState.Unknown)
                return L("NotificationCreatorRelationUnknown", "关系待确认");
            if (!_isAvailable)
                return L("NotificationUnavailable", "暂不可用");

            var updatesOn = SupportsUpdates && _updatesEnabled;
            var liveOn = SupportsLive && _liveEnabled;
            if (updatesOn && liveOn)
                return L("NotificationStateBoth", "更新 · 开播");
            if (updatesOn)
                return SupportsLive ? L("NotificationStateUpdatesOnly", "仅更新") : L("NotificationUpdates", "更新通知");
            if (liveOn)
                return SupportsUpdates ? L("NotificationStateLiveOnly", "仅开播") : L("NotificationLive", "开播通知");
            return L("NotificationStateOff", "已关闭");
        }
    }

    public void UpdateToggles(bool updatesEnabled, bool liveEnabled)
    {
        var changed = false;
        if (_updatesEnabled != updatesEnabled)
        {
            _updatesEnabled = updatesEnabled;
            OnPropertyChanged(nameof(UpdatesEnabled));
            changed = true;
        }
        if (_liveEnabled != liveEnabled)
        {
            _liveEnabled = liveEnabled;
            OnPropertyChanged(nameof(LiveEnabled));
            changed = true;
        }
        if (changed)
            OnPropertyChanged(nameof(StatusText));
    }

    public void SyncFrom(NotificationRuleRow row)
    {
        var statusChanged = false;
        if (_updatesEnabled != row.UpdatesEnabled)
        {
            _updatesEnabled = row.UpdatesEnabled;
            OnPropertyChanged(nameof(UpdatesEnabled));
            statusChanged = true;
        }
        if (_liveEnabled != row.LiveEnabled)
        {
            _liveEnabled = row.LiveEnabled;
            OnPropertyChanged(nameof(LiveEnabled));
            statusChanged = true;
        }
        if (_isAvailable != row.IsAvailable)
        {
            _isAvailable = row.IsAvailable;
            statusChanged = true;
        }
        if (_followState != row.FollowState)
        {
            _followState = row.FollowState;
            statusChanged = true;
        }
        if (statusChanged)
            OnPropertyChanged(nameof(StatusText));
    }

    private void OnPropertyChanged(string propertyName)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    private static string L(string key, string fallback) => LocalizationHelper.GetString(key, fallback);
}
