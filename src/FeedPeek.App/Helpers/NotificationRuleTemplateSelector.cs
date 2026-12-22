using FeedPeek.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FeedPeek.Helpers;

/// <summary>
/// Selects a SettingsCard-rooted template for SettingsExpander items so SettingsExpander
/// can apply DefaultSettingsExpanderItemStyle directly to the item root.
/// </summary>
public sealed class NotificationRuleTemplateSelector : DataTemplateSelector
{
    public DataTemplate? DetailTemplate { get; set; }
    public DataTemplate? InlineToggleTemplate { get; set; }

    protected override DataTemplate? SelectTemplateCore(object item)
        => item is NotificationRuleRow { IsSingleToggleSource: true }
            ? InlineToggleTemplate
            : DetailTemplate;

    protected override DataTemplate? SelectTemplateCore(object item, DependencyObject container)
        => SelectTemplateCore(item);
}
