using FeedPeek.Helpers;
using FeedPeek.Models;
using FeedPeek.Core.Models;
using FeedPeek.PluginContracts.Manifest;
using FeedPeek.Rss;
using FeedPeek.Services;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using WinRT.Interop;

namespace FeedPeek.Pages;

public sealed partial class SourceDetailPage : Page, IDisposable
{
    private readonly FeedPeekPanelSession _session = new();
    private FeedSourceRow? _source;
    private PluginSettingsRow? _plugin;
    private BitmapImage? _observedHeroImage;
    private string _savedEndpoint = string.Empty;
    private string _savedWebsite = string.Empty;
    private bool _isLoadingFields;
    private bool _isSavingEndpoint;
    private bool _isSavingWebsite;
    private bool _disposed;
    public event EventHandler? SourceChanged;
    public string? SourceDisplayName => _source?.DisplayName;

    public SourceDetailPage()
    {
        InitializeComponent();
        Loaded += SourceDetailPage_Loaded;
        Unloaded += SourceDetailPage_Unloaded;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _source = e.Parameter as FeedSourceRow;
    }

    private async void SourceDetailPage_Loaded(object sender, RoutedEventArgs e)
    {
        _session.StatusRaised += Session_StatusRaised;
        AppSettings.WebsiteSettingsChanged += OnWebsiteSettingsChanged;
        await LoadAsync();
    }

    private void OnWebsiteSettingsChanged(object? sender, EventArgs e)
    {
        if (_source is null || _disposed)
        {
            return;
        }

        _ = DispatcherQueue.TryEnqueue(async () =>
        {
            if (_disposed || _source is null)
            {
                return;
            }

            try
            {
                var sources = await _session.GetSourcesAsync();
                var row = sources.FirstOrDefault(item =>
                    string.Equals(item.ProviderId, _source.ProviderId, StringComparison.Ordinal)
                    && string.Equals(item.SourceId, _source.SourceId, StringComparison.Ordinal));
                if (row is null || _disposed)
                {
                    return;
                }

                _source = row;
                var websiteText = ResolveDisplayedWebsite(row, _plugin);
                _isLoadingFields = true;
                try
                {
                    _savedWebsite = websiteText;
                    WebsiteBox.Text = websiteText;
                }
                finally { _isLoadingFields = false; }
            }
            catch
            {
                // Keep the current text if a refresh fails.
            }
        });
    }

    private void SourceDetailPage_Unloaded(object sender, RoutedEventArgs e) => Dispose();

    private async void WebsiteBox_LostFocus(object sender, RoutedEventArgs e)
        => await CommitWebsiteAsync();

    private async void WebsiteBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        e.Handled = true;
        await CommitWebsiteAsync();
    }

    private async Task CommitWebsiteAsync()
    {
        if (_source is null || _disposed || _isLoadingFields || _isSavingWebsite)
        {
            return;
        }

        var trimmed = WebsiteBox.Text?.Trim() ?? string.Empty;
        if (string.Equals(trimmed, _savedWebsite, StringComparison.Ordinal))
        {
            return;
        }

        _isSavingWebsite = true;
        try
        {
            await _session.UpdateSourceWebsiteAsync(
                _source.ProviderId,
                _source.SourceId,
                trimmed);
            var updated = (await _session.GetSourcesAsync()).FirstOrDefault(item =>
                string.Equals(item.ProviderId, _source.ProviderId, StringComparison.Ordinal)
                && string.Equals(item.SourceId, _source.SourceId, StringComparison.Ordinal));
            if (_disposed) return;
            if (updated is not null) _source = updated;
            var displayed = ResolveDisplayedWebsite(_source, _plugin);
            _isLoadingFields = true;
            try
            {
                _savedWebsite = displayed;
                WebsiteBox.Text = displayed;
            }
            finally { _isLoadingFields = false; }
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                _isLoadingFields = true;
                try { WebsiteBox.Text = _savedWebsite; }
                finally { _isLoadingFields = false; }
                ShowStatus(ex.Message, InfoBarSeverity.Error);
            }
        }
        finally
        {
            _isSavingWebsite = false;
        }
    }

    private async Task LoadAsync()
    {
        if (_source is null)
        {
            ShowStatus(LocalizationHelper.GetString("SourceDetailMissingInfo", "缺少来源信息。"), InfoBarSeverity.Warning);
            return;
        }

        try
        {
            await _session.InitializeAsync();
            _source = (await _session.GetSourcesAsync()).FirstOrDefault(item => item.ProviderId == _source.ProviderId
                && item.SourceId == _source.SourceId) ?? throw new InvalidOperationException(LocalizationHelper.GetString("SourceDetailDeleted", "来源已被删除。"));
            if (_disposed) return;

            HeroName.Text = _source.DisplayName;
            HeroCategory.Text = _source.Category;
            ApplyHeroIcon(_source.IconUrl, _source.DisplayName);
            var isRss = string.Equals(_source.ProviderId, RssProviderInfo.ProviderId, StringComparison.Ordinal);
            var loadedEndpoint = string.Empty;
            if (isRss)
            {
                SourceAddressCard.Visibility = Visibility.Visible;
                PluginCard.Visibility = Visibility.Collapsed;
                loadedEndpoint = _source.Endpoint;
            }
            else
            {
                SourceAddressCard.Visibility = Visibility.Collapsed;
                PluginCard.Visibility = Visibility.Visible;
                var plugins = await _session.GetPluginsAsync();
                var plugin = plugins.FirstOrDefault(item =>
                    string.Equals(item.PluginId, _source.ProviderId, StringComparison.Ordinal));
                _plugin = plugin is null ? null : new PluginSettingsRow(plugin);
                if (_disposed) return;
                string? template = null;
                _plugin?.Manifest?.RuntimeOptions?.TryGetValue("roomUrlTemplate", out template);
                if (_plugin?.Manifest is { } manifest
                    && PluginManifestRules.ResolveRuntime(manifest) == PluginManifestRules.LiveParseRuntime
                    && SourceAddress.TryGetRoomAddress(_source.Source, template, out var roomAddress))
                {
                    SourceAddressCard.Visibility = Visibility.Visible;
                    loadedEndpoint = roomAddress;
                }
                PluginCard.IsClickEnabled = _plugin is not null;
                HeroCategory.Text = new SourceSettingsRow(_source, _plugin).Detail;
                PluginNameText.Text = _plugin?.DisplayName ?? _source.ProviderId;
                PluginVersionText.Text = plugin is null ? string.Empty : LocalizationHelper.Format("PluginVersionFormat", plugin.Version);
            }

            var sourceWebsite = GetSourceWebsite(_source);
            var hasContentFeed = _source.Feeds.Any(feed => !string.Equals(feed.Kind, "live", StringComparison.Ordinal));
            WebsiteCard.Visibility = isRss || (hasContentFeed
                && (!string.IsNullOrWhiteSpace(sourceWebsite)
                    || !string.IsNullOrWhiteSpace(_plugin?.Manifest?.Website)))
                        ? Visibility.Visible
                        : Visibility.Collapsed;
            WebsiteCard.Margin = SourceAddressCard.Visibility == Visibility.Visible ? new Thickness(0, 4, 0, 0) : new Thickness(0);
            PluginCard.Margin = !isRss && (WebsiteCard.Visibility == Visibility.Visible || SourceAddressCard.Visibility == Visibility.Visible)
                ? new Thickness(0, 4, 0, 0)
                : new Thickness(0);
            var displayedWebsite = ResolveDisplayedWebsite(_source, _plugin);
            _isLoadingFields = true;
            try
            {
                _savedEndpoint = loadedEndpoint;
                EndpointTextBox.Text = loadedEndpoint;
                _savedWebsite = displayedWebsite;
                WebsiteBox.Text = displayedWebsite;
            }
            finally { _isLoadingFields = false; }
            SourceChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            ShowStatus(ex.Message, InfoBarSeverity.Error);
        }
    }

    private void PluginCard_Click(object sender, RoutedEventArgs e)
    {
        if (_plugin is not null) Frame.Navigate(typeof(PluginDetailPage), _plugin);
    }

    private async void PickIconFile_Click(object sender, RoutedEventArgs e)
    {
        if (_source is null) return;
        var picker = new FileOpenPicker();
        picker.ViewMode = PickerViewMode.Thumbnail;
        foreach (var ext in new[] { ".png", ".jpg", ".jpeg", ".ico", ".bmp", ".gif", ".webp" })
        {
            picker.FileTypeFilter.Add(ext);
        }

        var hwnd = Win32Interop.GetWindowFromWindowId(XamlRoot.ContentIslandEnvironment.AppWindowId);
        InitializeWithWindow.Initialize(picker, hwnd);
        var file = await picker.PickSingleFileAsync();
        if (file is null) return;

        await RunBusyAsync(async () =>
        {
            var iconUri = await StoreIconFileAsync(file);
            await _session.UpdateSourceIconAsync(_source.ProviderId, _source.SourceId, iconUri);
            ApplyHeroIcon(iconUri, _source.DisplayName);
            ShowStatus(LocalizationHelper.GetString("SourceDetailIconUpdated", "图标已更新。"), InfoBarSeverity.Success);
        });
    }

    private async void ResetIcon_Click(object sender, RoutedEventArgs e)
    {
        if (_source is null) return;
        await RunBusyAsync(async () =>
        {
            await _session.UpdateSourceIconAsync(_source.ProviderId, _source.SourceId, null);
            var updated = (await _session.GetSourcesAsync()).FirstOrDefault(item =>
                item.ProviderId == _source.ProviderId && item.SourceId == _source.SourceId);
            if (updated is not null) _source = updated;
            ApplyHeroIcon(_source.IconUrl, _source.DisplayName);
            ShowStatus(LocalizationHelper.GetString("SourceDetailIconReset", "已恢复默认图标。"), InfoBarSeverity.Success);
        });
    }

    private async Task<string> StoreIconFileAsync(StorageFile file)
    {
        var folder = await ApplicationData.Current.LocalFolder
            .CreateFolderAsync("source-icons", CreationCollisionOption.OpenIfExists);
        var ext = Path.GetExtension(file.Name);
        if (string.IsNullOrWhiteSpace(ext))
        {
            ext = ".png";
        }

        // 用唯一文件名，避免覆盖被 BitmapImage 占用的旧文件导致“文件被占用”错误。
        var fileName = $"{SanitizeFileName(_source!.SourceId)}_{Guid.NewGuid():N}{ext}";
        await file.CopyAsync(folder, fileName, NameCollisionOption.ReplaceExisting);
        return $"ms-appdata:///local/source-icons/{fileName}";
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
    }

    private void IconGrid_PointerEntered(object sender, PointerRoutedEventArgs e)
        => EditOverlay.Visibility = Visibility.Visible;

    private void IconGrid_PointerExited(object sender, PointerRoutedEventArgs e)
        => EditOverlay.Visibility = Visibility.Collapsed;

    private static string GetInitials(string? name)
    {
        var trimmed = name?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return string.Empty;
        }

        return new string(trimmed
            .Take(2)
            .Select(char.ToUpperInvariant)
            .ToArray());
    }

    private static string? GetSourceWebsite(FeedSourceRow source)
    {
        if (source.Source.Options is not { } options)
        {
            return null;
        }

        foreach (var key in new[] { "source.website", "website", "homepage", "home" })
        {
            if (options.TryGetValue(key, out var website)
                && Uri.TryCreate(website, UriKind.Absolute, out var uri)
                && uri.Scheme is "http" or "https")
            {
                return uri.AbsoluteUri;
            }
        }

        return null;
    }

    private static string ResolveDisplayedWebsite(FeedSourceRow source, PluginSettingsRow? plugin)
    {
        var explicitWebsite = GetSourceWebsite(source);
        if (!string.IsNullOrWhiteSpace(explicitWebsite))
            return explicitWebsite;

        if (string.Equals(source.ProviderId, RssProviderInfo.ProviderId, StringComparison.Ordinal)
            && Uri.TryCreate(source.Endpoint, UriKind.Absolute, out var feedUri)
            && feedUri.Scheme is "http" or "https")
        {
            return RssFeedParser.DeriveWebsiteUri(feedUri).AbsoluteUri;
        }

        if (plugin is not null)
            return AppSettings.GetPluginWebsite(plugin.PluginId) ?? plugin.Manifest?.Website ?? string.Empty;

        return string.Empty;
    }

    private async void EndpointTextBox_LostFocus(object sender, RoutedEventArgs e)
        => await CommitEndpointAsync();

    private async void EndpointTextBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        e.Handled = true;
        await CommitEndpointAsync();
    }

    private async Task CommitEndpointAsync()
    {
        if (_source is null || _disposed || _isLoadingFields || _isSavingEndpoint) return;
        var endpoint = EndpointTextBox.Text.Trim();
        if (string.Equals(endpoint, _savedEndpoint, StringComparison.Ordinal))
            return;

        if (!SourceAddress.TryParseWebUri(endpoint, out _))
        {
            _isLoadingFields = true;
            try { EndpointTextBox.Text = _savedEndpoint; }
            finally { _isLoadingFields = false; }
            ShowStatus(LocalizationHelper.GetString("SourceDetailInvalidEndpoint", "请输入有效的源链接。"), InfoBarSeverity.Warning);
            return;
        }

        _isSavingEndpoint = true;
        try
        {
            await RunBusyAsync(async () =>
            {
                try
                {
                    _source = await _session.UpdateSourceAddressAsync(_source.ProviderId, _source.SourceId, endpoint);
                    if (_disposed) return;
                    await LoadAsync();
                    ShowStatus(LocalizationHelper.GetString("SourceDetailEndpointUpdated", "源链接、名称和图标已更新。"), InfoBarSeverity.Success);
                }
                catch
                {
                    if (!_disposed)
                    {
                        _isLoadingFields = true;
                        try { EndpointTextBox.Text = _savedEndpoint; }
                        finally { _isLoadingFields = false; }
                    }
                    throw;
                }
            });
        }
        finally
        {
            _isSavingEndpoint = false;
        }
    }

    private async void DeleteSourceButton_Click(object sender, RoutedEventArgs e)
    {
        if (_source is null) return;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = LocalizationHelper.GetString("SourceDetailDeleteDialogTitle", "删除来源"),
            Content = LocalizationHelper.Format("SourceDetailDeleteDialogContent", _source.DisplayName),
            PrimaryButtonText = LocalizationHelper.GetString("DeleteButton", "删除"),
            CloseButtonText = LocalizationHelper.GetString("CancelButton", "取消"),
            DefaultButton = ContentDialogButton.Close,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        await RunBusyAsync(async () =>
        {
            await _session.DeleteSourceAsync(_source);
            DispatcherQueue.TryEnqueue(() =>
            {
                if (Frame.CanGoBack) Frame.GoBack();
            });
        });
    }

    private void Session_StatusRaised(object? sender, FeedPeekStatus status)
        => ShowStatus(status.Message, status.Severity);

    private void ShowStatus(string message, InfoBarSeverity severity)
    {
        if (!_disposed) SettingsWindow.ShowNotification(message, severity);
    }

    private async Task RunBusyAsync(Func<Task> operation)
    {
        SetBusy(true);
        try { await operation(); }
        catch (Exception ex) { if (!_disposed) ShowStatus(ex.Message, InfoBarSeverity.Error); }
        finally { if (!_disposed) SetBusy(false); }
    }

    private void SetBusy(bool isBusy)
    {
        EndpointTextBox.IsEnabled = !isBusy;
        WebsiteBox.IsEnabled = !isBusy;
        IconButton.IsEnabled = !isBusy;
        DeleteSourceButton.IsEnabled = !isBusy;
    }

    private void ApplyHeroIcon(string? iconUrl, string displayName)
    {
        StopObservingHeroImage();
        var image = CreateImageSource(iconUrl);
        if (image is null || ImageSourceCache.HasFailed(image))
        {
            IconPicture.ProfilePicture = null;
            IconPicture.Initials = GetInitials(displayName);
            return;
        }

        // Clear Initials whenever a ProfilePicture is displayed so semi-transparent icons do not bleed initials through.
        IconPicture.Initials = string.Empty;
        IconPicture.ProfilePicture = image;
        if (image is BitmapImage bitmap)
        {
            _observedHeroImage = bitmap;
            ImageSourceCache.AddFailureHandler(bitmap, OnHeroImageFailed);
        }
    }

    private void OnHeroImageFailed()
    {
        StopObservingHeroImage();
        if (_disposed || _source is null) return;
        IconPicture.ProfilePicture = null;
        IconPicture.Initials = GetInitials(_source.DisplayName);
    }

    private void StopObservingHeroImage()
    {
        if (_observedHeroImage is not null)
            ImageSourceCache.RemoveFailureHandler(_observedHeroImage, OnHeroImageFailed);
        _observedHeroImage = null;
    }

    private static ImageSource? CreateImageSource(string? imageUrl)
        => ImageSourceCache.GetSettingsAvatar(imageUrl);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopObservingHeroImage();
        Loaded -= SourceDetailPage_Loaded;
        Unloaded -= SourceDetailPage_Unloaded;
        _session.StatusRaised -= Session_StatusRaised;
        AppSettings.WebsiteSettingsChanged -= OnWebsiteSettingsChanged;
        SourceChanged = null;
        _session.Dispose();
    }
}
