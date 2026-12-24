using FeedPeek.Helpers;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;

namespace FeedPeek.Models;

public sealed class NotificationSettingsGroup : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    internal void NotifyDetailChanged()
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Detail)));
    public NotificationSettingsGroup(
        PluginSettingsRow? plugin,
        NotificationRuleRow? source,
        IReadOnlyList<NotificationRuleRow> items,
        IReadOnlyList<NotificationRuleRow> addTargets)
    {
        Plugin = plugin;
        Source = source;
        Items = items;
        AddTargets = addTargets;
    }

    public PluginSettingsRow? Plugin { get; }
    /// <summary>
    /// The direct source card shown for RSS/Atom groups. Keeping this as a
    /// notification row lets the existing detail navigation receive the same
    /// data as a row inside a plugin group.
    /// </summary>
    public NotificationRuleRow? Source { get; }
    public IReadOnlyList<NotificationRuleRow> Items { get; }
    public IReadOnlyList<NotificationRuleRow> AddTargets { get; }

    // Source-level author policies are configuration actions, not notification entries.
    public IReadOnlyList<NotificationRuleRow> NotificationItems => Items
        .Where(item => item.Creator is not null || item.Policy is null).ToArray();
    public IReadOnlyList<NotificationFooterRow> SettingsTargets => FooterRows(Items
        .Where(item => item.Creator is null && item.Policy is not null));
    public IReadOnlyList<NotificationFooterRow> FooterAddTargets => FooterRows(AddTargets);

    private IReadOnlyList<NotificationFooterRow> FooterRows(IEnumerable<NotificationRuleRow> rows)
    {
        var multipleSources = Items.Count(item => item.Creator is null) > 1;
        return rows.Select(row => new NotificationFooterRow(row,
            multipleSources ? row.DisplayName : null)).ToArray();
    }

    public string DisplayName
    {
        get
        {
            var first = Items.FirstOrDefault();
            return Plugin?.DisplayName
                ?? Source?.DisplayName
                ?? first?.Source?.Plugin?.DisplayName
                ?? first?.ProviderId
                ?? string.Empty;
        }
    }

    public string Detail
    {
        get
        {
            if (Source is not null)
                return Source.Detail;

            var policyRows = Items.Where(item => item.Creator is null && item.Policy is not null).ToArray();
            if (policyRows.Length == 1)
                return policyRows[0].GroupDetail;

            var sourceCount = Items.Count(item => item.Creator is null);
            return LocalizationHelper.Format("NotificationPluginSourceCount", sourceCount);
        }
    }

    public ImageSource? IconSource => Plugin?.IconSource ?? Source?.IconSource ?? Items.FirstOrDefault()?.IconSource;

    /// <summary>
    /// A plugin group with a single author-policy source and no separate non-policy sources
    /// (e.g. Bilibili) is rendered as a single clickable card straight to NotificationDetailPage.
    /// </summary>
    public NotificationRuleRow? DirectPolicyTarget
    {
        get
        {
            if (Source is not null)
                return null;
            var sourceRows = Items.Where(item => item.Creator is null).ToArray();
            return sourceRows.Length == 1 && sourceRows[0].Policy is not null
                ? sourceRows[0]
                : null;
        }
    }

    /// <summary>All groups without a direct source or direct policy card are multi-source plugin expanders.</summary>
    public bool IsPluginGroup => Source is null && DirectPolicyTarget is null;
    public Visibility DirectInlineSourceVisibility => Source is { IsSingleToggleSource: true } ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SourceVisibility => Source is not null && !Source.IsSingleToggleSource ? Visibility.Visible : Visibility.Collapsed;
    public Visibility DirectPolicyVisibility => DirectPolicyTarget is not null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility PluginVisibility => IsPluginGroup ? Visibility.Visible : Visibility.Collapsed;
}
