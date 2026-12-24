using FeedPeek.Core.Models;
using FeedPeek.Helpers;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using System.Linq;

namespace FeedPeek.Models;

/// <summary>A display snapshot; detail pages reload rules by identity before editing.</summary>
public sealed class NotificationRuleRow
{
    public NotificationRuleRow(SourceSettingsRow? source, SourceNotificationCapabilities? capabilities,
        SourceNotificationRule? rule, NotificationCreatorSubscription? creator,
        CreatorNotificationPolicy? policy = null, int selectedCreatorCount = 0,
        CreatorFollowState? followState = null, bool isPersisted = true)
    {
        Source = source;
        Capabilities = capabilities;
        Rule = rule;
        Creator = creator;
        Policy = policy;
        SelectedCreatorCount = selectedCreatorCount;
        FollowState = followState;
        IsPersisted = isPersisted;
    }

    public SourceSettingsRow? Source { get; }
    public SourceNotificationCapabilities? Capabilities { get; }
    public SourceNotificationRule? Rule { get; private set; }
    public NotificationCreatorSubscription? Creator { get; }
    public CreatorNotificationPolicy? Policy { get; }
    public int SelectedCreatorCount { get; }
    public CreatorFollowState? FollowState { get; }
    public bool IsPersisted { get; }
    public string ProviderId => Rule?.ProviderId ?? Creator?.ProviderId ?? Policy?.ProviderId ?? Source?.Source.ProviderId ?? string.Empty;
    public string SourceId => Rule?.SourceId ?? Creator?.SourceId ?? Policy?.SourceId ?? Source?.Source.SourceId ?? string.Empty;
    public SourceNotificationKey Key => new(ProviderId, SourceId);
    public string DisplayName => Creator?.Name ?? Source?.DisplayName ?? SourceId;
    public ImageSource? IconSource => Creator?.AvatarImage ?? Source?.IconSource;
    public string Initials => IconSource is null
        ? new string(DisplayName.Trim().Take(2).Select(char.ToUpperInvariant).ToArray()) : string.Empty;
    public bool SupportsUpdates => Capabilities?.SupportsUpdates == true;
    public bool SupportsLive => Capabilities?.SupportsLive == true;
    public bool UpdatesEnabled => Creator is not null
        ? Creator.VideoNotificationsEnabled
        : Policy?.UpdatesEnabled ?? Rule?.UpdateNotificationsEnabled == true;
    public bool LiveEnabled => Creator is not null
        ? Creator.LiveNotificationsEnabled
        : Policy?.LiveEnabled ?? Rule?.LiveNotificationsEnabled == true;
    public bool IsAvailable => Source is not null && Capabilities?.HasAny == true;

    /// <summary>
    /// Simple sources that support exactly one notification kind (e.g. RSS updates or live-only rooms)
    /// can be toggled directly in the list without opening the detail page.
    /// </summary>
    public bool IsSingleToggleSource => Creator is null && Policy is null && IsAvailable && (SupportsUpdates ^ SupportsLive);
    public bool SingleToggleEnabled => SupportsUpdates ? UpdatesEnabled : LiveEnabled;
    public Visibility InlineToggleVisibility => IsSingleToggleSource ? Visibility.Visible : Visibility.Collapsed;
    public Visibility DetailClickCardVisibility => IsSingleToggleSource ? Visibility.Collapsed : Visibility.Visible;
    public Visibility UpdatesCardVisibility => SupportsUpdates ? Visibility.Visible : Visibility.Collapsed;
    public Visibility LiveCardVisibility => SupportsLive ? Visibility.Visible : Visibility.Collapsed;
    public string InlineGroupDescription => Source?.GroupDetail ?? string.Empty;
    public string CreatorIdentityKey => Creator?.IdentityKey ?? string.Empty;

    /// <summary>
    /// Whether this policy still has a selected-author type to show in the
    /// main list. When capabilities are unavailable, use the saved scopes so
    /// a disabled or temporarily unavailable source does not hide its policy.
    /// </summary>
    public bool HasSelectedCreatorScope
    {
        get
        {
            if (Policy is null)
                return false;
            if (Capabilities?.HasAny == true)
            {
                return (SupportsUpdates && Policy.UpdatesScope == CreatorNotificationScope.SelectedCreators)
                    || (SupportsLive && Policy.LiveScope == CreatorNotificationScope.SelectedCreators);
            }

            return Policy.UpdatesScope == CreatorNotificationScope.SelectedCreators
                || Policy.LiveScope == CreatorNotificationScope.SelectedCreators;
        }
    }

    public string KindText
    {
        get
        {
            if (Policy is not null && Creator is null)
                return L("NotificationCreatorPolicy", "作者") + " · " + (Source?.Plugin?.DisplayName ?? ProviderId);
            return Creator is null ? Source?.Detail ?? L("NotificationSourceMissing", "来源已删除")
                : L("NotificationAuthor", "作者") + " · " + (Source?.Plugin?.DisplayName ?? ProviderId);
        }
    }
    public string Detail => Describe(KindText);

    /// <summary>Grouped rows only show notification state; their parent identifies the source.</summary>
    public string GroupDetail => Describe(string.Empty);

    private string Describe(string kindText)
    {
        var prefix = string.IsNullOrWhiteSpace(kindText) ? string.Empty : kindText + " · ";
        if (Creator is not null && FollowState is CreatorFollowState.NotFollowed)
            return prefix + L("NotificationCreatorNotFollowed", "已取消关注 / 暂不可用");
        if (Creator is not null && FollowState is CreatorFollowState.Unknown)
            return prefix + L("NotificationCreatorRelationUnknown", "关系待确认");
        if (Policy is not null && Creator is null)
        {
            var showBothKinds = Capabilities?.HasAny != true;
            var checkUpdates = showBothKinds || SupportsUpdates;
            var checkLive = showBothKinds || SupportsLive;
            var sameScope = !checkUpdates || !checkLive || Policy.UpdatesScope == Policy.LiveScope;
            if (sameScope)
            {
                var scope = checkUpdates ? Policy.UpdatesScope : Policy.LiveScope;
                if (scope == CreatorNotificationScope.AllFollowing)
                {
                    var stateText = FormatToggleState(checkUpdates, checkLive, UpdatesEnabled, LiveEnabled);
                    return prefix + L("NotificationAllFollowingCreators", "全部已关注作者") + " · " + stateText;
                }

                return prefix + (SelectedCreatorCount > 0
                    ? LocalizationHelper.Format("NotificationSelectedCreatorGroupCount", SelectedCreatorCount)
                    : L("NotificationNoCreatorsSelected", "未选择作者"));
            }

            var policyStates = new[]
            {
                checkUpdates ? ScopeDetail(Policy.UpdatesScope, UpdatesEnabled, "NotificationCreatorUpdates", "更新") : null,
                checkLive ? ScopeDetail(Policy.LiveScope, LiveEnabled, "NotificationCreatorLive", "开播") : null,
            };
            var detail = string.Join(" / ", policyStates.Where(value => value is not null));
            return string.IsNullOrWhiteSpace(detail)
                ? prefix + L("NotificationUnavailable", "暂不可用")
                : prefix + detail;
        }
        if (!IsAvailable)
            return prefix + L("NotificationUnavailable", "暂不可用");

        return prefix + FormatToggleState(SupportsUpdates, SupportsLive, UpdatesEnabled, LiveEnabled);
    }

    private static string FormatToggleState(bool supportsUpdates, bool supportsLive, bool updatesEnabled, bool liveEnabled)
    {
        var updatesOn = supportsUpdates && updatesEnabled;
        var liveOn = supportsLive && liveEnabled;
        if (updatesOn && liveOn)
            return L("NotificationStateBoth", "更新 · 开播");
        if (updatesOn)
            return supportsLive ? L("NotificationStateUpdatesOnly", "仅更新") : L("NotificationUpdates", "更新通知");
        if (liveOn)
            return supportsUpdates ? L("NotificationStateLiveOnly", "仅开播") : L("NotificationLive", "开播通知");
        return L("NotificationStateOff", "已关闭");
    }

    private string ScopeDetail(CreatorNotificationScope scope, bool enabled, string key, string fallback)
    {
        var scopeText = scope == CreatorNotificationScope.AllFollowing
            ? L("NotificationAllFollowingCreators", "全部已关注作者")
            : L("NotificationSelectedCreators", "自选作者") + " · " + LocalizationHelper.Format("NotificationSelectedCreatorCountFormat", SelectedCreatorCount);
        return L(key, fallback) + " " + scopeText + (scope == CreatorNotificationScope.AllFollowing
            ? " " + L(enabled ? "On" : "Off", enabled ? "开" : "关") : string.Empty);
    }

    internal void ApplySavedRule(SourceNotificationRule updated) => Rule = updated;

    private static string L(string key, string fallback) => LocalizationHelper.GetString(key, fallback);
}
