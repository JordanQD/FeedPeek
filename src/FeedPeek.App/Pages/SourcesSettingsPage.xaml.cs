using CommunityToolkit.WinUI.Controls;
using FeedPeek.Helpers;
using FeedPeek.Models;
using FeedPeek.Rss;
using FeedPeek.Services;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Windows.Storage.Pickers;
using Windows.System;
using WinRT.Interop;
using AppFileOpenPicker = Microsoft.Windows.Storage.Pickers.FileOpenPicker;
using AppFileSavePicker = Microsoft.Windows.Storage.Pickers.FileSavePicker;
using AppPickerLocationId = Microsoft.Windows.Storage.Pickers.PickerLocationId;

namespace FeedPeek.Pages;

public sealed partial class SourcesSettingsPage : Page, IDisposable
{
    private readonly ObservableCollection<SourceSettingsGroup> _groups = [];
    private readonly Dictionary<string, bool> _expandedPlugins = new(StringComparer.Ordinal);
    private readonly FeedPeekPanelSession _session = new();
    private readonly PluginInstallationService _installations = new();
    private bool _disposed;
    private int _reloadVersion;

    public SourcesSettingsPage()
    {
        InitializeComponent();
        SourceGroupsListView.ItemsSource = _groups;
        Loaded += SourcesSettingsPage_Loaded;
        Unloaded += SourcesSettingsPage_Unloaded;
    }

    private async void SourcesSettingsPage_Loaded(object sender, RoutedEventArgs e)
    {
        _session.StatusRaised += Session_StatusRaised;
        await ReloadAsync();
    }

    private void SourcesSettingsPage_Unloaded(object sender, RoutedEventArgs e) => Dispose();

    private async Task ReloadAsync()
    {
        try
        {
            Trace("reload start");
            await _session.InitializeAsync();
            await ReloadSourcesAsync();
            Trace($"reload done groups={_groups.Count}");
        }
        catch (Exception ex) { ShowStatus(ex.Message, InfoBarSeverity.Error); }
    }

    private void SourceCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not SettingsCard { DataContext: SourceSettingsRow source }) return;
        Frame.Navigate(typeof(SourceDetailPage), source.Source);
    }

    private void PluginCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: PluginSettingsRow plugin })
        {
            Frame.Navigate(typeof(PluginDetailPage), plugin);
        }
    }

    private void PluginExpander_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is SettingsExpander { DataContext: SourceSettingsGroup group } expander)
            expander.IsExpanded = _expandedPlugins.GetValueOrDefault(group.ProviderId);
    }

    private void PluginExpander_StateChanged(object sender, object e)
    {
        if (sender is SettingsExpander { DataContext: SourceSettingsGroup group } expander && expander.IsLoaded)
            _expandedPlugins[group.ProviderId] = expander.IsExpanded;
    }

    private async void AddButton_Click(object sender, RoutedEventArgs e) => await AddSourceFromAddressAsync();

    private async void EndpointTextBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        e.Handled = true;
        await AddSourceFromAddressAsync();
    }

    private async Task AddSourceFromAddressAsync()
    {
        var address = EndpointTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(address))
        {
            ShowStatus(LocalizationHelper.GetString("SourcesAddressEmptyWarning", "请输入 RSS 地址或直播间链接。"), InfoBarSeverity.Warning);
            return;
        }

        await RunBusyAsync(async () =>
        {
            Trace("add start: " + address);
            var source = await _session.AddSourceFromAddressAsync(address);
            EndpointTextBox.Text = string.Empty;
            Trace($"add done provider={source.ProviderId} category={source.Category}");
            ShowStatus(LocalizationHelper.GetString("SourcesSubscriptionAdded", "订阅已添加。"), InfoBarSeverity.Success);
        });

        // Rebuild the lists after this handler has unwound, and never touch them once the page is gone:
        // replacing bound items while a control inside them is still dispatching its event, or after the
        // page was disposed, throws inside WinRT.
        DispatcherQueue.TryEnqueue(async () =>
        {
            if (_disposed) return;
            try { await ReloadAsync(); }
            catch (Exception ex) { if (!_disposed) ShowStatus(ex.Message, InfoBarSeverity.Error); }
        });
    }

    private async void InstallPluginButton_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FolderPicker();
        picker.FileTypeFilter.Add("*");
        var hwnd = Win32Interop.GetWindowFromWindowId(XamlRoot.ContentIslandEnvironment.AppWindowId);
        InitializeWithWindow.Initialize(picker, hwnd);
        var folder = await picker.PickSingleFolderAsync();
        if (folder is null) return;

        await RunBusyAsync(async () =>
        {
            Trace("install start: " + folder.Path);
            var installed = await _installations.InstallAsync(folder.Path);
            await ReloadAsync();
            ShowStatus(LocalizationHelper.Format("SourcesPluginInstalledFormat", installed.DisplayName), InfoBarSeverity.Success);
        });
    }

    private async void ImportOpmlButton_Click(object sender, RoutedEventArgs e)
    {
        var picker = new AppFileOpenPicker(((FrameworkElement)sender).XamlRoot.ContentIslandEnvironment.AppWindowId)
        {
            SuggestedStartLocation = AppPickerLocationId.DocumentsLibrary,
        };
        picker.FileTypeFilter.Add(".opml");
        picker.FileTypeFilter.Add(".xml");
        var file = await picker.PickSingleFileAsync();
        if (file is null) return;

        await RunBusyAsync(async () =>
        {
            try
            {
                if (new FileInfo(file.Path).Length > OpmlDocument.MaxDocumentBytes)
                    throw new InvalidOperationException(LocalizationHelper.GetString("SourcesOpmlFileTooLarge", "OPML 文件过大。"));

                var xml = await File.ReadAllTextAsync(file.Path);
                var result = await OpmlTransferService.ImportAsync(xml);
                if (result.ImportedCount > 0)
                    await ReloadAsync();

                var skippedTotal = result.ExistingCount + result.SkippedCount;
                if (result.ImportedCount == 0 && skippedTotal == 0)
                {
                    ShowStatus(LocalizationHelper.GetString("SourcesOpmlImportEmpty", "OPML 文件中没有找到可导入的 RSS 订阅。"), InfoBarSeverity.Warning);
                }
                else if (skippedTotal > 0)
                {
                    ShowStatus(
                        LocalizationHelper.Format("SourcesOpmlImportedWithSkippedFormat", result.ImportedCount, skippedTotal),
                        result.ImportedCount > 0 ? InfoBarSeverity.Success : InfoBarSeverity.Informational);
                }
                else
                {
                    ShowStatus(
                        LocalizationHelper.Format("SourcesOpmlImportedFormat", result.ImportedCount),
                        InfoBarSeverity.Success);
                }
            }
            catch (Exception ex)
            {
                ShowStatus(LocalizationHelper.Format("SourcesOpmlImportFailedFormat", ex.Message), InfoBarSeverity.Error);
            }
        });
    }

    private async void ExportOpmlButton_Click(object sender, RoutedEventArgs e)
    {
        await RunBusyAsync(async () =>
        {
            try
            {
                var export = await OpmlTransferService.ExportAsync();
                if (export.ExportedCount == 0)
                {
                    ShowStatus(LocalizationHelper.GetString("SourcesOpmlExportEmpty", "当前没有可导出的 RSS 订阅。"), InfoBarSeverity.Informational);
                    return;
                }

                var picker = new AppFileSavePicker(((FrameworkElement)sender).XamlRoot.ContentIslandEnvironment.AppWindowId)
                {
                    SuggestedStartLocation = AppPickerLocationId.DocumentsLibrary,
                    SuggestedFileName = $"FeedPeek-feeds-{DateTime.Now:yyyyMMdd-HHmmss}",
                };
                picker.FileTypeChoices.Add(LocalizationHelper.GetString("FilePickerOpmlLabel", "OPML 文件"), [".opml"]);
                var result = await picker.PickSaveFileAsync();
                if (result is null) return;

                var temporaryPath = result.Path + $".{Guid.NewGuid():N}.tmp";
                try
                {
                    await File.WriteAllTextAsync(temporaryPath, export.Xml);
                    File.Move(temporaryPath, result.Path, overwrite: true);
                }
                finally
                {
                    if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
                }

                ShowStatus(
                    LocalizationHelper.Format("SourcesOpmlExportedFormat", export.ExportedCount, result.Path),
                    InfoBarSeverity.Success);
            }
            catch (Exception ex)
            {
                ShowStatus(LocalizationHelper.Format("SourcesOpmlExportFailedFormat", ex.Message), InfoBarSeverity.Error);
            }
        });
    }

    private async Task ReloadSourcesAsync()
    {
        var version = ++_reloadVersion;
        var sources = await _session.GetSourcesAsync();
        var pluginRows = (await _session.GetPluginsAsync())
            .Select(plugin => new PluginSettingsRow(plugin))
            .OrderBy(plugin => plugin.DisplayName, StringComparer.CurrentCulture)
            .ToArray();
        var plugins = pluginRows.ToDictionary(plugin => plugin.PluginId, StringComparer.Ordinal);
        if (_disposed || version != _reloadVersion) return;
        var rows = sources
            .Select(source => new SourceSettingsRow(source,
                plugins.TryGetValue(source.ProviderId, out var plugin) ? plugin : null))
            .OrderBy(row => row.SortOrder)
            .ThenBy(row => row.DisplayName, StringComparer.CurrentCulture).ToArray();
        var pluginSources = rows.Where(row => row.Source.ProviderId != RssProviderInfo.ProviderId)
            .GroupBy(row => row.Source.ProviderId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        // Start with installed plugins too: empty/disabled/error entries still need a settings route.
        var groups = pluginRows.Select(plugin => plugin.PluginId).Concat(pluginSources.Keys)
            .Distinct(StringComparer.Ordinal)
            .Select(providerId => new SourceSettingsGroup(providerId,
                plugins.GetValueOrDefault(providerId), null,
                pluginSources.GetValueOrDefault(providerId) ?? []))
            .OrderBy(group => group.DisplayName, StringComparer.CurrentCulture).ToList();
        groups.AddRange(rows.Where(row => row.Source.ProviderId == RssProviderInfo.ProviderId)
            .Select(row => new SourceSettingsGroup(row.Source.ProviderId, null, row, [])));
        foreach (var stale in _expandedPlugins.Keys.Where(providerId =>
            !groups.Any(group => group.Source is null && group.ProviderId == providerId)).ToArray())
            _expandedPlugins.Remove(stale);

        SyncGroupsInPlace(groups);
        UpdateEmptyState();
    }

    private void SyncGroupsInPlace(IReadOnlyList<SourceSettingsGroup> nextGroups)
    {
        var nextKeys = nextGroups.Select(GetGroupKey).ToHashSet(StringComparer.Ordinal);
        for (var i = _groups.Count - 1; i >= 0; i--)
        {
            if (!nextKeys.Contains(GetGroupKey(_groups[i])))
                _groups.RemoveAt(i);
        }

        for (var targetIndex = 0; targetIndex < nextGroups.Count; targetIndex++)
        {
            var next = nextGroups[targetIndex];
            var nextKey = GetGroupKey(next);
            var existingIndex = -1;
            for (var j = targetIndex; j < _groups.Count; j++)
            {
                if (string.Equals(GetGroupKey(_groups[j]), nextKey, StringComparison.Ordinal))
                {
                    existingIndex = j;
                    break;
                }
            }

            if (existingIndex < 0)
            {
                _groups.Insert(targetIndex, next);
            }
            else
            {
                if (existingIndex != targetIndex)
                    _groups.Move(existingIndex, targetIndex);
                if (!AreGroupsEquivalent(_groups[targetIndex], next))
                    _groups[targetIndex] = next;
            }
        }
    }

    private static string GetGroupKey(SourceSettingsGroup group)
        => group.Source is not null
            ? $"s:{group.Source.Source.ProviderId}|{group.Source.Source.SourceId}"
            : $"p:{group.ProviderId}";

    private static bool AreGroupsEquivalent(SourceSettingsGroup current, SourceSettingsGroup next)
    {
        if (!string.Equals(current.DisplayName, next.DisplayName, StringComparison.Ordinal)
            || !string.Equals(current.Detail, next.Detail, StringComparison.Ordinal)
            || !ReferenceEquals(current.IconSource, next.IconSource)
            || current.Subscriptions.Count != next.Subscriptions.Count)
            return false;

        for (var i = 0; i < current.Subscriptions.Count; i++)
        {
            var a = current.Subscriptions[i];
            var b = next.Subscriptions[i];
            if (!string.Equals(a.Source.ProviderId, b.Source.ProviderId, StringComparison.Ordinal)
                || !string.Equals(a.Source.SourceId, b.Source.SourceId, StringComparison.Ordinal)
                || !string.Equals(a.DisplayName, b.DisplayName, StringComparison.Ordinal)
                || !string.Equals(a.GroupDetail, b.GroupDetail, StringComparison.Ordinal)
                || !ReferenceEquals(a.IconSource, b.IconSource))
                return false;
        }

        return true;
    }

    private async Task RunBusyAsync(Func<Task> operation)
    {
        SetBusy(true);
        try { await operation(); }
        catch (Exception ex) { ShowStatus(ex.Message, InfoBarSeverity.Error); }
        finally { SetBusy(false); }
    }

    private void Session_StatusRaised(object? sender, FeedPeekStatus status)
        => ShowStatus(status.Message, status.Severity);

    private void ShowStatus(string message, InfoBarSeverity severity)
    {
        if (!_disposed) SettingsWindow.ShowNotification(message, severity);
    }

    private void SetBusy(bool isBusy)
    {
        if (_disposed) return;
        AddButton.IsEnabled = !isBusy;
        EndpointTextBox.IsEnabled = !isBusy;
        InstallPluginButton.IsEnabled = !isBusy;
        ImportOpmlButton.IsEnabled = !isBusy;
        ExportOpmlButton.IsEnabled = !isBusy;
    }

    private void UpdateEmptyState()
    {
        EmptyPanel.Visibility = _groups.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SourceGroupsContainer.MinHeight = _groups.Count == 0 ? 180 : 0;
    }

    /// <summary>Step markers so a crash report can name the last step that ran (Debug output window).</summary>
    private static void Trace(string message)
        => Debug.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] [Sources] {message}");

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Loaded -= SourcesSettingsPage_Loaded;
        Unloaded -= SourcesSettingsPage_Unloaded;
        _session.StatusRaised -= Session_StatusRaised;
        SourceGroupsListView.ItemsSource = null;
        _groups.Clear();
        _expandedPlugins.Clear();
        _session.Dispose();
    }
}
