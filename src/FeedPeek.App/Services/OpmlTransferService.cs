using FeedPeek.Core.Models;
using FeedPeek.Core.Persistence;
using FeedPeek.Rss;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Windows.Storage;

namespace FeedPeek.Services;

internal sealed record OpmlExportResult(string Xml, int ExportedCount);

internal sealed record OpmlImportResult(int ImportedCount, int ExistingCount, int SkippedCount);

internal static class OpmlTransferService
{
    private const string RssEndpointOption = "rss.endpoint";
    private const string RssFormatOption = "rss.format";
    private const string SourceWebsiteOption = "source.website";
    private static readonly TimeSpan DefaultRefreshInterval = TimeSpan.FromMinutes(15);

    private static SqliteFeedStore OpenStore() => new(Path.Combine(
        ApplicationData.Current.LocalFolder.Path, "FeedPeek", "feedpeek.db"));

    public static async Task<OpmlExportResult> ExportAsync()
    {
        using var lease = await ConfigurationMutationGate.EnterAsync();
        await using var store = OpenStore();
        var snapshot = await store.ExportConfigurationAsync();

        var subscriptionsBySource = snapshot.Subscriptions
            .Where(sub => string.Equals(sub.ProviderId, RssProviderInfo.ProviderId, StringComparison.Ordinal))
            .GroupBy(sub => sub.SourceId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

        var entries = new List<OpmlFeedEntry>();
        foreach (var source in snapshot.Sources
            .Where(src => string.Equals(src.ProviderId, RssProviderInfo.ProviderId, StringComparison.Ordinal))
            .OrderBy(src => src.DisplayName, StringComparer.CurrentCultureIgnoreCase))
        {
            subscriptionsBySource.TryGetValue(source.SourceId, out var subscription);
            var endpoint = subscription?.Endpoint
                ?? source.Options?.GetValueOrDefault(RssEndpointOption);
            if (string.IsNullOrWhiteSpace(endpoint)
                || !Uri.TryCreate(endpoint, UriKind.Absolute, out var feedUri)
                || feedUri.Scheme is not ("http" or "https"))
                continue;

            Uri? websiteUri = null;
            if (source.Options is not null
                && source.Options.TryGetValue(SourceWebsiteOption, out var website)
                && Uri.TryCreate(website, UriKind.Absolute, out var parsedWebsite)
                && parsedWebsite.Scheme is ("http" or "https"))
            {
                websiteUri = parsedWebsite;
            }

            var format = source.Options?.GetValueOrDefault(RssFormatOption) ?? "rss";
            entries.Add(new OpmlFeedEntry(feedUri, source.DisplayName, websiteUri, null, format));
        }

        var xml = OpmlDocument.Serialize(entries, DateTimeOffset.UtcNow);
        return new OpmlExportResult(xml, entries.Count);
    }

    public static async Task<OpmlImportResult> ImportAsync(string xml)
    {
        var parsed = OpmlDocument.Parse(xml);
        if (parsed.Entries.Count == 0)
            return new OpmlImportResult(0, 0, parsed.SkippedCount);

        using var lease = await ConfigurationMutationGate.EnterAsync();
        await using var store = OpenStore();
        var existing = await store.ExportConfigurationAsync();

        var existingSourceIds = existing.Sources
            .Where(src => string.Equals(src.ProviderId, RssProviderInfo.ProviderId, StringComparison.Ordinal))
            .Select(src => src.SourceId)
            .ToHashSet(StringComparer.Ordinal);

        var existingEndpoints = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var src in existing.Sources.Where(s => string.Equals(s.ProviderId, RssProviderInfo.ProviderId, StringComparison.Ordinal)))
        {
            if (src.Options?.TryGetValue(RssEndpointOption, out var optEndpoint) == true && !string.IsNullOrWhiteSpace(optEndpoint))
                existingEndpoints.Add(optEndpoint.Trim());
        }
        foreach (var sub in existing.Subscriptions.Where(s => string.Equals(s.ProviderId, RssProviderInfo.ProviderId, StringComparison.Ordinal)))
        {
            if (!string.IsNullOrWhiteSpace(sub.Endpoint))
                existingEndpoints.Add(sub.Endpoint.Trim());
        }

        var importedCount = 0;
        var existingCount = 0;
        var autoRules = new List<SourceNotificationRule>();

        foreach (var entry in parsed.Entries)
        {
            var sourceId = RssFeedParser.CreateSourceId(entry.FeedUri);
            if (existingSourceIds.Contains(sourceId) || existingEndpoints.Contains(entry.FeedUri.AbsoluteUri))
            {
                existingCount++;
                continue;
            }

            var displayName = string.IsNullOrWhiteSpace(entry.Title) ? entry.FeedUri.Host : entry.Title.Trim();
            var options = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [RssEndpointOption] = entry.FeedUri.AbsoluteUri,
                [RssFormatOption] = string.Equals(entry.Format, "atom", StringComparison.OrdinalIgnoreCase) ? "atom" : "rss",
                [SourceWebsiteOption] = (entry.WebsiteUri ?? RssFeedParser.DeriveWebsiteUri(entry.FeedUri)).AbsoluteUri,
            };

            var source = new SourceDefinition(
                RssProviderInfo.ProviderId,
                sourceId,
                displayName,
                null,
                [new FeedDefinition(
                    RssProviderInfo.UpdatesFeedId,
                    displayName,
                    "rss",
                    SupportsPaging: false,
                    SupportsNotifications: true)],
                options);

            var subscription = new FeedSubscription(
                $"{RssProviderInfo.ProviderId}:{sourceId}:{RssProviderInfo.UpdatesFeedId}",
                RssProviderInfo.ProviderId,
                sourceId,
                RssProviderInfo.UpdatesFeedId,
                displayName,
                entry.FeedUri.AbsoluteUri,
                null,
                true,
                DefaultRefreshInterval,
                options);

            await store.SaveSourceAndSubscriptionAsync(source, subscription);
            NotificationStateChanges.MarkSource(source.ProviderId, source.SourceId);
            existingSourceIds.Add(sourceId);
            existingEndpoints.Add(entry.FeedUri.AbsoluteUri);
            autoRules.Add(new SourceNotificationRule(
                source.ProviderId,
                source.SourceId,
                [RssProviderInfo.UpdatesFeedId],
                [],
                UpdateNotificationsEnabled: true,
                LiveNotificationsEnabled: false,
                IsAutomatic: true));
            importedCount++;
        }

        if (importedCount > 0)
        {
            if (AppSettings.NotificationTargetMode == NotificationTargetMode.CustomCreators && autoRules.Count > 0)
                await store.SynchronizeSourceNotificationRulesAsync(autoRules);

            AppSettings.NotifyNotificationSettingsChanged();
            SourceDirectory.Refresh();
        }

        return new OpmlImportResult(importedCount, existingCount, parsed.SkippedCount);
    }
}
