using FeedPeek.Core.Configuration;
using FeedPeek.Core.Feeds;
using FeedPeek.Core.Models;
using FeedPeek.Core.Persistence;
using FeedPeek.Core.Notifications;
using FeedPeek.Models;
using FeedPeek.PluginContracts.Manifest;
using FeedPeek.Rss;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Windows.Storage;

namespace FeedPeek.Services;

internal sealed record ConfigurationImportResult(
    IReadOnlyList<ConfigurationPluginReference> MissingPlugins);

internal static class ConfigurationTransferService
{
    private const string LocalAppDataPrefix = "ms-appdata:///local/";
    private const string SourceIconOptionKey = "source.icon";
    private static readonly HashSet<string> AllowedIconExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".ico", ".bmp", ".gif", ".webp" };

    private static SqliteFeedStore OpenStore() => new(Path.Combine(
        ApplicationData.Current.LocalFolder.Path, "FeedPeek", "feedpeek.db"));

    public static async Task<ConfigurationDocument> ExportAsync(bool autoStartEnabled)
    {
        using var lease = await ConfigurationMutationGate.EnterAsync();
        await using var store = OpenStore();
        var database = await store.ExportConfigurationAsync();
        var keys = database.Sources.Select(source => new SourceNotificationKey(source.ProviderId, source.SourceId)).ToHashSet();

        var embeddedIcons = new List<ConfigurationEmbeddedIcon>();
        var totalIconBytes = 0;

        // Inline local plugin icons from LocalFolder\plugin-icons\
        foreach (var pair in AppSettings.GetAllPluginIcons())
        {
            if (TryReadLocalEmbeddedIcon(pair.Value, "plugin", pair.Key, null, ref totalIconBytes, out var icon))
                embeddedIcons.Add(icon);
        }

        // Inline local source icons from LocalFolder\source-icons\ and strip non-portable ms-appdata URIs
        var portableSources = new List<SourceDefinition>(database.Sources.Count);
        foreach (var source in database.Sources)
        {
            if (source.Options is { } options
                && options.TryGetValue(SourceIconOptionKey, out var iconUri)
                && !string.IsNullOrWhiteSpace(iconUri)
                && iconUri.StartsWith(LocalAppDataPrefix, StringComparison.OrdinalIgnoreCase))
            {
                if (TryReadLocalEmbeddedIcon(iconUri, "source", source.ProviderId, source.SourceId, ref totalIconBytes, out var icon))
                    embeddedIcons.Add(icon);

                var cleanedOptions = new Dictionary<string, string>(options, StringComparer.Ordinal);
                cleanedOptions.Remove(SourceIconOptionKey);
                portableSources.Add(source with { Options = cleanedOptions });
            }
            else
            {
                portableSources.Add(source);
            }
        }
        database = database with { Sources = portableSources };

        // Collect valid custom plugin websites
        var pluginWebsites = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in AppSettings.GetAllPluginWebsites())
        {
            var normalized = TryNormalizeHttpUrl(pair.Value);
            if (normalized is not null)
                pluginWebsites[pair.Key] = normalized;
        }

        // Collect metadata of plugins referenced by sources for missing-plugin hints on import
        var installedPlugins = (await new PluginInstallationService().GetEntriesAsync())
            .ToDictionary(entry => entry.PluginId, StringComparer.Ordinal);
        var referencedPlugins = database.Sources
            .Select(source => source.ProviderId)
            .Where(providerId => !string.Equals(providerId, RssProviderInfo.ProviderId, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(providerId => providerId, StringComparer.Ordinal)
            .Select(providerId =>
            {
                if (installedPlugins.TryGetValue(providerId, out var entry) && entry.Manifest is { } manifest)
                    return new ConfigurationPluginReference(providerId, manifest.DisplayName, manifest.Version);
                return new ConfigurationPluginReference(providerId, providerId, null);
            })
            .ToArray();

        return new ConfigurationDocument
        {
            ExportedAt = DateTimeOffset.Now,
            Database = database,
            PluginWebsites = pluginWebsites,
            EmbeddedIcons = embeddedIcons,
            ReferencedPlugins = referencedPlugins,
            Settings = new ConfigurationSettings
            {
                AutoStartEnabled = autoStartEnabled,
                RunningLaunchAction = AppSettings.RunningLaunchAction.ToString(),
                CustomLaunchWebPageUrl = AppSettings.CustomLaunchWebPageUrl,
                DefaultOpenPage = AppSettings.DefaultOpenPage.ToString(),
                SaveMainPanelPosition = AppSettings.SaveMainPanelPosition,
                MainPanelHeight = AppSettings.MainPanelHeight,
                NotificationCheckIntervalMinutes = AppSettings.NotificationCheckIntervalMinutes,
                NotificationTargetMode = AppSettings.NotificationTargetMode.ToString(),
                LiveSectionDisplayMode = AppSettings.LiveSectionDisplayMode.ToString(),
                VideoNotificationsEnabled = AppSettings.VideoNotificationsEnabled,
                LiveNotificationsEnabled = AppSettings.LiveNotificationsEnabled,
                KeepPanelSourceFilter = AppSettings.KeepPanelSourceFilter,
                PanelSourceFilter = AppSettings.PanelSourceFilter,
                AppLanguage = AppSettings.AppLanguage,
                AutoCreatedPluginSources = AppSettings.AutoCreatedPluginSources,
                CustomNotificationCreators = AppSettings.CustomNotificationCreators
                    .Where(item => keys.Contains(new(item.ProviderId, item.SourceId)))
                    .Select(item => new ConfigurationCreator(item.ProviderId, item.SourceId, item.CreatorKey,
                        item.Name, item.AvatarUrl, item.VideoNotificationsEnabled, item.LiveNotificationsEnabled)).ToArray(),
            },
        };
    }

    public static async Task<ConfigurationImportResult> ImportAsync(ConfigurationDocument document)
    {
        // Parsing and cross-reference validation must finish before touching either storage system.
        document.Validate();
        using var lease = await ConfigurationMutationGate.EnterAsync();
        await using var store = OpenStore();
        var database = document.Database;
        if (document.IsLegacy && (document.Settings.NotificationTargetMode
            ?? AppSettings.NotificationTargetMode.ToString()) == nameof(NotificationTargetMode.CustomCreators))
            database = await PrepareLegacyNotificationConfigurationAsync(store, document);

        var writtenIconFiles = new List<string>();
        var restoredPluginIcons = new Dictionary<string, string>(StringComparer.Ordinal);
        var restoredSourceIcons = new Dictionary<SourceNotificationKey, string>();

        var values = ApplicationData.Current.LocalSettings.Values;
        var previous = values.ToDictionary(pair => pair.Key, pair => pair.Value);
        NotificationStateChanges.Pulse();
        try
        {
            if (document.EmbeddedIcons is { Count: > 0 } embeddedIcons)
            {
                await MaterializeEmbeddedIconsAsync(
                    embeddedIcons,
                    writtenIconFiles,
                    restoredPluginIcons,
                    restoredSourceIcons);
            }

            if (database is not null && restoredSourceIcons.Count > 0)
            {
                database = database with
                {
                    Sources = database.Sources.Select(source =>
                    {
                        var key = new SourceNotificationKey(source.ProviderId, source.SourceId);
                        if (!restoredSourceIcons.TryGetValue(key, out var restoredUri))
                            return source;
                        var options = source.Options is null
                            ? new Dictionary<string, string>(StringComparer.Ordinal)
                            : new Dictionary<string, string>(source.Options, StringComparer.Ordinal);
                        options[SourceIconOptionKey] = restoredUri;
                        return source with { Options = options };
                    }).ToArray(),
                };
            }

            if (database is not null)
            {
                await store.ImportConfigurationAsync(database, () => ApplySettings(document, restoredPluginIcons));
                foreach (var source in database.Sources)
                {
                    NotificationStateChanges.MarkSource(source.ProviderId, source.SourceId);
                    CreatorNotificationStatusCache.Remove(new(source.ProviderId, source.SourceId));
                    FeedPollSnapshotCache.RemoveSource(source.ProviderId, source.SourceId);
                }
            }
            else
            {
                ApplySettings(document, restoredPluginIcons);
            }
        }
        catch
        {
            // SQL rolls back if the callback or commit fails. Restore LocalSettings and delete newly written icons.
            foreach (var key in values.Keys.Where(key => !previous.ContainsKey(key)).ToArray()) values.Remove(key);
            foreach (var pair in previous) values[pair.Key] = pair.Value;
            foreach (var filePath in writtenIconFiles)
            {
                try { if (File.Exists(filePath)) File.Delete(filePath); }
                catch { /* Best-effort cleanup */ }
            }
            throw;
        }
        finally
        {
            AppSettings.NotifyNotificationSettingsChanged();
        }
        SourceDirectory.Refresh();

        var missingPlugins = await FindMissingPluginsAsync(document, database);
        return new ConfigurationImportResult(missingPlugins);
    }

    private static async Task<IReadOnlyList<ConfigurationPluginReference>> FindMissingPluginsAsync(
        ConfigurationDocument document,
        FeedConfigurationSnapshot? database)
    {
        if (database is null || database.Sources.Count == 0)
            return [];

        var referencedProviderIds = database.Sources
            .Select(source => source.ProviderId)
            .Where(providerId => !string.Equals(providerId, RssProviderInfo.ProviderId, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (referencedProviderIds.Length == 0)
            return [];

        var installedIds = (await new PluginInstallationService().GetEntriesAsync())
            .Where(entry => entry.Manifest is not null && entry.ErrorCode is null)
            .Select(entry => entry.PluginId)
            .ToHashSet(StringComparer.Ordinal);

        var metadataById = (document.ReferencedPlugins ?? [])
            .ToDictionary(item => item.PluginId, StringComparer.Ordinal);

        return referencedProviderIds
            .Where(providerId => !installedIds.Contains(providerId))
            .OrderBy(providerId => providerId, StringComparer.Ordinal)
            .Select(providerId => metadataById.TryGetValue(providerId, out var meta)
                ? meta
                : new ConfigurationPluginReference(providerId, providerId, null))
            .ToArray();
    }

    private static bool TryReadLocalEmbeddedIcon(
        string iconUri,
        string targetType,
        string providerId,
        string? sourceId,
        ref int totalBytes,
        out ConfigurationEmbeddedIcon icon)
    {
        icon = null!;
        if (!iconUri.StartsWith(LocalAppDataPrefix, StringComparison.OrdinalIgnoreCase))
            return false;

        var relativePath = iconUri[LocalAppDataPrefix.Length..].TrimStart('/');
        if (string.IsNullOrWhiteSpace(relativePath))
            return false;

        var localRoot = Path.GetFullPath(ApplicationData.Current.LocalFolder.Path);
        var fullPath = Path.GetFullPath(Path.Combine(localRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!fullPath.StartsWith(localRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || !File.Exists(fullPath))
            return false;

        var ext = Path.GetExtension(fullPath).ToLowerInvariant();
        if (!AllowedIconExtensions.Contains(ext))
            return false;

        var info = new FileInfo(fullPath);
        if (info.Length == 0
            || info.Length > ConfigurationDocument.MaxEmbeddedIconBytes
            || totalBytes + info.Length > ConfigurationDocument.MaxTotalEmbeddedIconBytes)
            return false;

        var bytes = File.ReadAllBytes(fullPath);
        totalBytes += bytes.Length;
        icon = new ConfigurationEmbeddedIcon(targetType, providerId, sourceId, ext, Convert.ToBase64String(bytes));
        return true;
    }

    private static async Task MaterializeEmbeddedIconsAsync(
        IReadOnlyList<ConfigurationEmbeddedIcon> icons,
        List<string> writtenFiles,
        Dictionary<string, string> pluginIcons,
        Dictionary<SourceNotificationKey, string> sourceIcons)
    {
        var localRoot = ApplicationData.Current.LocalFolder.Path;
        foreach (var icon in icons)
        {
            var isPlugin = string.Equals(icon.TargetType, "plugin", StringComparison.Ordinal);
            var folderName = isPlugin ? "plugin-icons" : "source-icons";
            var folderPath = Path.Combine(localRoot, folderName);
            Directory.CreateDirectory(folderPath);

            var prefix = SanitizeFileName(isPlugin ? icon.ProviderId : icon.SourceId!);
            var fileName = $"{prefix}_{Guid.NewGuid():N}{icon.FileExtension}";
            var fullPath = Path.Combine(folderPath, fileName);
            var bytes = Convert.FromBase64String(icon.Base64Data);
            await File.WriteAllBytesAsync(fullPath, bytes);
            writtenFiles.Add(fullPath);

            var restoredUri = $"{LocalAppDataPrefix}{folderName}/{fileName}";
            if (isPlugin)
                pluginIcons[icon.ProviderId] = restoredUri;
            else
                sourceIcons[new SourceNotificationKey(icon.ProviderId, icon.SourceId!)] = restoredUri;
        }
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
    }

    private static string? TryNormalizeHttpUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var text = value.Trim();
        if (!text.Contains("://", StringComparison.Ordinal))
            text = "https://" + text;
        return Uri.TryCreate(text, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            && !string.IsNullOrWhiteSpace(uri.Host)
                ? uri.AbsoluteUri
                : null;
    }

    private static async Task<FeedConfigurationSnapshot> PrepareLegacyNotificationConfigurationAsync(
        SqliteFeedStore store, ConfigurationDocument document)
    {
        var snapshot = await store.ExportConfigurationAsync();
        // Read package declarations only: restoring a file must not call source.create or fetch feeds.
        var manifests = (await new PluginInstallationService().GetEntriesAsync())
            .Where(entry => entry.Manifest is not null && entry.ErrorCode is null)
            .ToDictionary(entry => entry.PluginId, entry => entry.Manifest!, StringComparer.Ordinal);
        var creators = document.Settings.CustomNotificationCreators?.Select(item => new CreatorNotificationRule(
            item.ProviderId, item.SourceId, item.CreatorKey, item.VideoNotificationsEnabled, item.LiveNotificationsEnabled))
            .ToArray() ?? CreatorNotificationPolicies.SavedCreators().ToArray();
        var rules = snapshot.SourceNotifications.ToList();
        var policies = snapshot.CreatorPolicies.ToList();
        var suppressions = snapshot.NotificationSuppressions.ToHashSet();
        foreach (var source in snapshot.Sources)
        {
            var key = new SourceNotificationKey(source.ProviderId, source.SourceId);
            manifests.TryGetValue(source.ProviderId, out var manifest);
            var isRss = source.ProviderId == RssProviderInfo.ProviderId;
            var capabilities = SourceNotificationCapabilities.Resolve(source, snapshot.Subscriptions,
                isRss || manifest?.Capabilities.Contains("feed.updates", StringComparer.Ordinal) == true,
                !isRss && manifest?.Capabilities.Contains("feed.live", StringComparer.Ordinal) == true);
            var sourceCreators = creators.Where(item => item.ProviderId == key.ProviderId && item.SourceId == key.SourceId).ToArray();
            if (!policies.Any(item => item.Key == key) && sourceCreators.Length > 0
                && CreatorNotificationPolicies.SupportsAuthors(manifest) && capabilities.HasAny)
            {
                policies.Add(CreatorNotificationPolicyMigration.FromLegacy(key,
                    rules.FirstOrDefault(item => item.Key == key), sourceCreators));
                rules.RemoveAll(item => item.Key == key);
                suppressions.Remove(key);
            }
            if (!capabilities.HasAny || suppressions.Contains(key) || policies.Any(item => item.Key == key)
                || rules.Any(item => item.Key == key)
                || (!isRss && (manifest is null || !PluginManifestRules.ShouldAutoAddToCustomNotifications(manifest))))
                continue;
            rules.Add(capabilities.CreateRule(key, isAutomatic: true));
        }
        return snapshot with { SourceNotifications = rules, CreatorPolicies = policies, NotificationSuppressions = suppressions.ToArray() };
    }

    private static void ApplySettings(
        ConfigurationDocument document,
        IReadOnlyDictionary<string, string> restoredPluginIcons)
    {
        var settings = document.Settings;
        if (settings.RunningLaunchAction is { } action) AppSettings.RunningLaunchAction = Enum.Parse<RunningLaunchAction>(action);
        if (settings.CustomLaunchWebPageUrl is { } url) AppSettings.CustomLaunchWebPageUrl = url;
        if (settings.DefaultOpenPage is { } page) AppSettings.DefaultOpenPage = Enum.Parse<DefaultOpenPage>(page);
        if (settings.SaveMainPanelPosition is { } position) AppSettings.SaveMainPanelPosition = position;
        if (settings.MainPanelHeight is { } height) AppSettings.MainPanelHeight = height;
        if (settings.NotificationCheckIntervalMinutes is { } interval) AppSettings.NotificationCheckIntervalMinutes = interval;
        if (settings.NotificationTargetMode is { } mode) AppSettings.NotificationTargetMode = Enum.Parse<NotificationTargetMode>(mode);
        if (settings.VideoNotificationsEnabled is { } updates) AppSettings.VideoNotificationsEnabled = updates;
        if (settings.LiveNotificationsEnabled is { } live) AppSettings.LiveNotificationsEnabled = live;
        if (settings.LiveSectionDisplayMode is { } display) AppSettings.LiveSectionDisplayMode = Enum.Parse<LiveSectionDisplayMode>(display);
        if (settings.KeepPanelSourceFilter is { } keep) AppSettings.KeepPanelSourceFilter = keep;
        if (settings.HasPanelSourceFilter) AppSettings.PanelSourceFilter = AppSettings.KeepPanelSourceFilter ? settings.PanelSourceFilter : null;
        if (settings.AppLanguage is { } language) AppSettings.AppLanguage = language;
        if (settings.AutoCreatedPluginSources is { } automaticSources)
            AppSettings.AutoCreatedPluginSources = AppSettings.AutoCreatedPluginSources.Union(automaticSources).ToArray();
        if (settings.CustomNotificationCreators is { } creators)
        {
            var restored = creators.Select(item => new NotificationCreatorSubscription
            {
                ProviderId = item.ProviderId, SourceId = item.SourceId, CreatorKey = item.CreatorKey,
                Name = item.Name, AvatarUrl = item.AvatarUrl, Mid = item.Mid,
                VideoNotificationsEnabled = item.VideoNotificationsEnabled,
                LiveNotificationsEnabled = item.LiveNotificationsEnabled,
            });
            if (document.Database is { } database)
            {
                var keys = database.Sources.Select(source => new SourceNotificationKey(source.ProviderId, source.SourceId)).ToHashSet();
                restored = AppSettings.CustomNotificationCreators.Where(item => !keys.Contains(new(item.ProviderId, item.SourceId)))
                    .Concat(restored);
            }
            AppSettings.CustomNotificationCreators = restored.ToArray();
        }

        if (document.PluginWebsites is { Count: > 0 } websites)
        {
            foreach (var pair in websites)
                AppSettings.SetPluginWebsite(pair.Key, pair.Value);
        }

        if (restoredPluginIcons.Count > 0)
        {
            foreach (var pair in restoredPluginIcons)
                AppSettings.SetPluginIcon(pair.Key, pair.Value);
        }
    }
}
