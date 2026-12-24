using FeedPeek.Core.Configuration;
using FeedPeek.Core.Models;
using FeedPeek.Core.Persistence;

namespace FeedPeek.Core.Tests;

public sealed class ConfigurationDocumentTests
{
    [Fact]
    public async Task SerializedFileRestoresSourcesScopesAndDeletedNotificationState()
    {
        await using var originalStore = new SqliteFeedStore("Data Source=:memory:");
        foreach (var sourceId in new[] { "room", "authors", "removed" })
        {
            var source = new SourceDefinition("provider", sourceId, sourceId, "local-account",
                [new FeedDefinition("updates", "Updates", "updates", true, true),
                 new FeedDefinition("live", "Live", "live", false, true)],
                new Dictionary<string, string> { ["source.address"] = "https://example.com/" + sourceId });
            await originalStore.SaveSourceAndSubscriptionAsync(source, new FeedSubscription(
                "subscription-" + sourceId, "provider", sourceId, "updates", sourceId,
                "https://example.com/feed", "local-account", true, TimeSpan.FromMinutes(15), source.Options));
        }
        await originalStore.SaveSourceNotificationRuleAsync(new("provider", "room", ["updates"], ["live"], false, true));
        await originalStore.SaveCreatorNotificationPolicyAsync(new("provider", "authors",
            CreatorNotificationScope.AllFollowing, CreatorNotificationScope.SelectedCreators, true, false));
        await originalStore.DeleteSourceNotificationRuleAsync(new("provider", "removed"));
        var document = CreateDocument();
        document.Database = await originalStore.ExportConfigurationAsync();
        document.Settings.CustomNotificationCreators = [new("provider", "authors", "123", "作者", "", false, true)];

        var restoredFile = ConfigurationDocument.Parse(document.ToJson());
        await using var restoredStore = new SqliteFeedStore("Data Source=:memory:");
        await restoredStore.ImportConfigurationAsync(restoredFile.Database!);

        Assert.Equal(3, (await restoredStore.GetSourceSummariesAsync()).Count);
        var roomRule = Assert.Single(await restoredStore.GetSourceNotificationRulesAsync());
        Assert.False(roomRule.UpdateNotificationsEnabled);
        Assert.True(roomRule.LiveNotificationsEnabled);
        var policy = Assert.Single(await restoredStore.GetCreatorNotificationPoliciesAsync());
        Assert.Equal(CreatorNotificationScope.AllFollowing, policy.UpdatesScope);
        Assert.Equal(CreatorNotificationScope.SelectedCreators, policy.LiveScope);
        Assert.False(policy.LiveEnabled);
        Assert.Equal(0, await restoredStore.SynchronizeSourceNotificationRulesAsync(
            [new("provider", "removed", ["updates"], [], true, false, true)]));
        var creator = Assert.Single(restoredFile.Settings.CustomNotificationCreators!);
        Assert.False(creator.VideoNotificationsEnabled);
        Assert.Empty(creator.AvatarUrl);
        Assert.All(restoredFile.Database!.Sources, source => Assert.Null(source.CredentialProfileId));
    }

    [Fact]
    public void VersionOneRoundTripPreservesFalseAndExplicitNull()
    {
        var original = CreateDocument();
        original.Settings.VideoNotificationsEnabled = false;
        original.Settings.PanelSourceFilter = null;

        var json = original.ToJson();
        var parsed = ConfigurationDocument.Parse(json);

        Assert.False(parsed.IsLegacy);
        Assert.False(parsed.Settings.VideoNotificationsEnabled);
        Assert.True(parsed.Settings.HasPanelSourceFilter);
        Assert.Null(parsed.Settings.PanelSourceFilter);
        Assert.Equal("OpenSettings", parsed.Settings.RunningLaunchAction);
        Assert.Equal("https://example.com/", parsed.Settings.CustomLaunchWebPageUrl);
    }

    [Fact]
    public void LegacyMissingFieldsRemainNullAndMidGetsPortableIdentity()
    {
        const string json = """
            {
              "ExportedAt": "2026-10-03T00:00:00+08:00",
              "RunningLaunchAction": "OpenBilibiliWebPage",
              "CustomNotificationCreators": [
                { "Mid": 123, "Name": "作者", "AvatarUrl": "", "VideoNotificationsEnabled": true, "LiveNotificationsEnabled": false }
              ]
            }
            """;

        var parsed = ConfigurationDocument.Parse(json);

        Assert.True(parsed.IsLegacy);
        Assert.Equal("OpenCustomWebPage", parsed.Settings.RunningLaunchAction);
        Assert.Null(parsed.Settings.AutoStartEnabled);
        Assert.False(parsed.Settings.HasPanelSourceFilter);
        var creator = Assert.Single(parsed.Settings.CustomNotificationCreators!);
        Assert.Equal("feedpeek.video-site", creator.ProviderId);
        Assert.Equal("account-default", creator.SourceId);
        Assert.Equal("123", creator.CreatorKey);
        Assert.False(creator.LiveNotificationsEnabled);
        Assert.Throws<InvalidOperationException>(() => parsed.ToJson());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"unknown\":true}")]
    [InlineData("{\"format\":\"FeedPeek.Configuration\",\"FORMAT\":\"FeedPeek.Configuration\"}")]
    [InlineData("{\"format\":\"FeedPeek.Configuration\",\"version\":3}")]
    [InlineData("{\"autoStartEnabled\":true,\"AutoStartEnabled\":false}")]
    public void RejectsEmptyUnknownDuplicateAndUnsupportedDocuments(string json)
    {
        Assert.ThrowsAny<Exception>(() => ConfigurationDocument.Parse(json));
    }

    [Fact]
    public void SupportsEnglishLanguageAndVersionTwoExtensionsRoundTrip()
    {
        var iconBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        var document = CreateDocument();
        document.Settings.AppLanguage = "en-US";
        document.PluginWebsites = new Dictionary<string, string> { ["provider"] = "example.org/home" };
        document.EmbeddedIcons =
        [
            new ConfigurationEmbeddedIcon("plugin", "provider", null, ".PNG", Convert.ToBase64String(iconBytes)),
            new ConfigurationEmbeddedIcon("source", "provider", "source", ".png", Convert.ToBase64String(iconBytes)),
        ];
        document.ReferencedPlugins = [new ConfigurationPluginReference("provider", "Demo Plugin", "1.2.0")];

        var parsed = ConfigurationDocument.Parse(document.ToJson());

        Assert.Equal(2, parsed.Version);
        Assert.Equal("en-US", parsed.Settings.AppLanguage);
        Assert.Equal("https://example.org/home", parsed.PluginWebsites!["provider"]);
        Assert.Equal(2, parsed.EmbeddedIcons!.Count);
        Assert.Equal(".png", parsed.EmbeddedIcons[0].FileExtension);
        Assert.Equal("Demo Plugin", Assert.Single(parsed.ReferencedPlugins!).DisplayName);
    }

    [Fact]
    public void ParsesVersionOneDocumentsForBackwardCompatibility()
    {
        var v1 = CreateDocument();
        v1.Version = 1;
        v1.PluginWebsites = null;
        v1.EmbeddedIcons = null;
        v1.ReferencedPlugins = null;

        // Serialize as v1 without v2 fields
        var v2Json = CreateDocument().ToJson();
        using var parsedV2 = System.Text.Json.JsonDocument.Parse(v2Json);
        var v1Json = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["format"] = ConfigurationDocument.CurrentFormat,
            ["version"] = 1,
            ["exportedAt"] = v1.ExportedAt,
            ["settings"] = parsedV2.RootElement.GetProperty("settings"),
            ["database"] = parsedV2.RootElement.GetProperty("database"),
        });

        var restored = ConfigurationDocument.Parse(v1Json);
        Assert.Equal(1, restored.Version);
        Assert.False(restored.IsLegacy);
        Assert.Null(restored.PluginWebsites);
        Assert.Null(restored.EmbeddedIcons);
        Assert.Null(restored.ReferencedPlugins);
    }

    [Fact]
    public void RejectsInvalidEmbeddedIconsAndPluginWebsites()
    {
        var badExtension = CreateDocument();
        badExtension.EmbeddedIcons = [new ConfigurationEmbeddedIcon("plugin", "provider", null, ".exe", Convert.ToBase64String([1, 2, 3]))];
        Assert.ThrowsAny<Exception>(() => badExtension.ToJson());

        var missingSource = CreateDocument();
        missingSource.EmbeddedIcons = [new ConfigurationEmbeddedIcon("source", "provider", "missing", ".png", Convert.ToBase64String([1, 2, 3]))];
        Assert.ThrowsAny<Exception>(() => missingSource.ToJson());

        var badBase64 = CreateDocument();
        badBase64.EmbeddedIcons = [new ConfigurationEmbeddedIcon("plugin", "provider", null, ".png", "not-valid-base64!!!")];
        Assert.ThrowsAny<Exception>(() => badBase64.ToJson());

        var badWebsite = CreateDocument();
        badWebsite.PluginWebsites = new Dictionary<string, string> { ["provider"] = "javascript:alert(1)" };
        Assert.ThrowsAny<Exception>(() => badWebsite.ToJson());
    }

    [Fact]
    public void RejectsInvalidEnumAndCreatorSourceReference()
    {
        var document = CreateDocument();
        document.Settings.DefaultOpenPage = "NoSuchPage";
        Assert.ThrowsAny<Exception>(() => document.ToJson());

        document = CreateDocument();
        document.Settings.DefaultOpenPage = "Following";
        document.Settings.CustomNotificationCreators =
        [new ConfigurationCreator("other", "source", "creator", "name", "", true, true)];
        Assert.ThrowsAny<Exception>(() => document.ToJson());
    }

    [Fact]
    public void RejectsVersionOneSettingsWithoutExplicitPanelSourceFilter()
    {
        var json = CreateDocument().ToJson();
        json = json.Replace("\"panelSourceFilter\": null,", string.Empty, StringComparison.Ordinal);

        Assert.ThrowsAny<Exception>(() => ConfigurationDocument.Parse(json));
    }

    private static ConfigurationDocument CreateDocument()
        => new()
        {
            ExportedAt = new DateTimeOffset(2026, 10, 3, 0, 0, 0, TimeSpan.Zero),
            Settings = new ConfigurationSettings
            {
                AutoStartEnabled = false,
                RunningLaunchAction = "OpenSettings",
                CustomLaunchWebPageUrl = "example.com",
                DefaultOpenPage = "Following",
                NotificationTargetMode = "AllFollowing",
                LiveSectionDisplayMode = "Expanded",
                AppLanguage = "system",
                SaveMainPanelPosition = false,
                VideoNotificationsEnabled = true,
                LiveNotificationsEnabled = true,
                KeepPanelSourceFilter = true,
                MainPanelHeight = 800,
                NotificationCheckIntervalMinutes = 15,
                PanelSourceFilter = null,
                CustomNotificationCreators = [],
                AutoCreatedPluginSources = ["provider"],
            },
            Database = new FeedConfigurationSnapshot(
                Sources:
                [new SourceDefinition(
                    "provider", "source", "Source", null,
                    [new FeedDefinition("updates", "Updates", "video", true, true)],
                    new Dictionary<string, string>())],
                Subscriptions:
                [new FeedSubscription("subscription", "provider", "source", "updates", "Updates", null, null,
                    true, TimeSpan.FromMinutes(15), new Dictionary<string, string>())],
                SourceNotifications:
                [new SourceNotificationRule("provider", "source", ["updates"], [], true, false)],
                CreatorPolicies: [],
                NotificationSuppressions: []),
        };
}
