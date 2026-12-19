using System.Collections.ObjectModel;
using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using UnturnedAssistant.WinUI.Helpers;
using UnturnedAssistant.WinUI.Models;
using UnturnedAssistant.WinUI.Services;
using Windows.System;
using Windows.UI;

namespace UnturnedAssistant.WinUI.Pages;

public sealed partial class WorkshopPage : Page
{
    private readonly ObservableCollection<WorkshopItemInfo> _myItems = [];
    private readonly ObservableCollection<WorkshopItemInfo> _subscriptions = [];
    private readonly List<ToggleButton> _tagButtons = [];
    private readonly DispatcherTimer _subsPollTimer;

    private bool _mineLoaded;
    private bool _subsLoaded;
    private bool _isPolling;
    private string? _editingPreviewUrl;
    private string? _lastUploadedUrl;

    public WorkshopPage()
    {
        InitializeComponent();

        MineItemsRepeater.ItemsSource = _myItems;
        SubsItemsRepeater.ItemsSource = _subscriptions;

        BuildPresetTagButtons();

        _subsPollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _subsPollTimer.Tick += SubsPollTimer_Tick;

        Loaded += WorkshopPage_Loaded;
        Unloaded += WorkshopPage_Unloaded;
    }

    private void BuildPresetTagButtons()
    {
        _tagButtons.Clear();
        foreach (var tag in SteamWorkshopService.PresetTags)
        {
            var btn = new ToggleButton
            {
                Content = tag,
                Tag = tag,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(8, 4, 8, 4),
                FontSize = 12,
            };
            _tagButtons.Add(btn);
        }

        // Use a simple StackPanel/Grid wrap or assign directly to ItemsRepeater
        PresetTagsRepeater.ItemsSource = _tagButtons;
    }

    private async void WorkshopPage_Loaded(object sender, RoutedEventArgs e)
    {
        await RefreshSteamStatusAsync();
        if (!_mineLoaded)
        {
            await LoadMyItemsAsync();
        }
    }

    private void WorkshopPage_Unloaded(object sender, RoutedEventArgs e)
    {
        _subsPollTimer.Stop();
    }

    // ---------------------------------------------------------------- Steam status

    private async void RefreshSteam_Click(object sender, RoutedEventArgs e)
    {
        await RefreshSteamStatusAsync();
    }

    private async Task RefreshSteamStatusAsync()
    {
        SteamStatusText.Text = "正在连接 Steam…";
        SteamStatusDot.Fill = new SolidColorBrush(Color.FromArgb(255, 0x88, 0x88, 0x88));

        try
        {
            var status = await App.Workshop.GetStatusAsync();
            SteamStatusText.Text = $"{status.Name} · {status.SteamId}";
            SteamStatusDot.Fill = new SolidColorBrush(Color.FromArgb(255, 0x10, 0x7C, 0x10));
        }
        catch (Exception ex)
        {
            SteamStatusText.Text = "Steam 未连接（点击重试）";
            SteamStatusDot.Fill = new SolidColorBrush(Color.FromArgb(255, 0xC4, 0x2B, 0x1C));
            ShowFeedback(InfoBarSeverity.Warning, "Steam 未连接", ex.Message);
        }
    }

    // ---------------------------------------------------------------- Tabs

    private async void ViewSelectorBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (MineView is null || SubsView is null || UploadView is null) return;

        var tag = sender.SelectedItem?.Tag as string ?? "mine";
        MineView.Visibility = tag == "mine" ? Visibility.Visible : Visibility.Collapsed;
        SubsView.Visibility = tag == "subs" ? Visibility.Visible : Visibility.Collapsed;
        UploadView.Visibility = tag == "upload" ? Visibility.Visible : Visibility.Collapsed;

        if (tag == "mine" && !_mineLoaded)
        {
            await LoadMyItemsAsync();
        }
        else if (tag == "subs")
        {
            if (!_subsLoaded)
            {
                await LoadSubscriptionsAsync();
            }
            else if (_subscriptions.Any(s => s.IsDownloading))
            {
                _subsPollTimer.Start();
            }
        }

        if (tag != "subs")
        {
            _subsPollTimer.Stop();
        }
    }

    private void SwitchToTab(string tag)
    {
        ViewSelectorBar.SelectedItem = tag switch
        {
            "subs" => TabSubs,
            "upload" => TabUpload,
            _ => TabMine,
        };
    }

    // ---------------------------------------------------------------- My Items

    private async void MineRefresh_Click(object sender, RoutedEventArgs e)
    {
        await LoadMyItemsAsync();
    }

    private void MineNewItem_Click(object sender, RoutedEventArgs e)
    {
        ResetUploadForm();
        SwitchToTab("upload");
    }

    private async Task LoadMyItemsAsync()
    {
        _mineLoaded = true;
        MineRefreshButton.IsEnabled = false;
        MineLoadingPanel.Visibility = Visibility.Visible;
        MineEmptyPanel.Visibility = Visibility.Collapsed;
        _myItems.Clear();

        try
        {
            var items = await App.Workshop.GetMyItemsAsync();
            foreach (var item in items)
            {
                _myItems.Add(item);
            }

            MineCountText.Text = $"共 {_myItems.Count} 个已发布物品";
            MineEmptyPanel.Visibility = _myItems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            _mineLoaded = false;
            MineCountText.Text = "加载失败";
            ShowFeedback(InfoBarSeverity.Error, "加载我的作品失败", ex.Message);
        }
        finally
        {
            MineLoadingPanel.Visibility = Visibility.Collapsed;
            MineRefreshButton.IsEnabled = true;
        }
    }

    private void MineEdit_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: WorkshopItemInfo item }) return;

        ResetUploadForm();
        ItemIdTextBox.Text = item.Id.ToString();
        TitleTextBox.Text = item.Title;
        DescriptionTextBox.Text = item.Description;

        var known = new HashSet<string>(SteamWorkshopService.PresetTags, StringComparer.OrdinalIgnoreCase);
        var itemTags = new HashSet<string>(item.Tags, StringComparer.OrdinalIgnoreCase);
        foreach (var btn in _tagButtons)
        {
            btn.IsChecked = btn.Tag is string t && itemTags.Contains(t);
        }

        var extra = item.Tags.Where(t => !known.Contains(t)).ToList();
        ExtraTagsTextBox.Text = string.Join(", ", extra);

        SelectVisibility(item.Visibility);
        _editingPreviewUrl = item.PreviewUrl;
        UpdateUploadModeUi();
        UploadModeSubText.Text = $"正在编辑：{item.DisplayTitle}";
        SwitchToTab("upload");
    }

    private async void MineDelete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: WorkshopItemInfo item } btn) return;

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "永久删除创意工坊物品",
            Content = $"确定要永久删除「{item.DisplayTitle}」(ID: {item.Id}) 吗？\n\n此操作无法撤销，所有订阅者也将失去该物品。",
            PrimaryButtonText = "永久删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };

        var result = await dialog.ShowAsync();
        if (result != ContentDialogResult.Primary) return;

        btn.IsEnabled = false;
        try
        {
            await App.Workshop.DeleteItemAsync(item.Id);
            ShowFeedback(InfoBarSeverity.Success, "已删除", $"物品「{item.DisplayTitle}」已从创意工坊永久删除。");
            await LoadMyItemsAsync();
        }
        catch (Exception ex)
        {
            ShowFeedback(InfoBarSeverity.Error, "删除失败", ex.Message);
        }
        finally
        {
            btn.IsEnabled = true;
        }
    }

    // ---------------------------------------------------------------- Subscriptions

    private async void SubsRefresh_Click(object sender, RoutedEventArgs e)
    {
        await LoadSubscriptionsAsync();
    }

    private async void SubscribeAdd_Click(object sender, RoutedEventArgs e)
    {
        await SubscribeFromInputAsync();
    }

    private async void SubscribeInputBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            await SubscribeFromInputAsync();
        }
    }

    private async Task SubscribeFromInputAsync()
    {
        var raw = SubscribeInputBox.Text.Trim();
        if (string.IsNullOrEmpty(raw)) return;

        SubscribeAddButton.IsEnabled = false;
        try
        {
            var id = await App.Workshop.SubscribeAsync(raw);
            SubscribeInputBox.Text = string.Empty;
            ShowFeedback(InfoBarSeverity.Success, "订阅成功", $"已订阅创意工坊物品 #{id}。");
            await LoadSubscriptionsAsync();
        }
        catch (Exception ex)
        {
            ShowFeedback(InfoBarSeverity.Error, "订阅失败", ex.Message);
        }
        finally
        {
            SubscribeAddButton.IsEnabled = true;
        }
    }

    private async Task LoadSubscriptionsAsync()
    {
        _subsLoaded = true;
        _subsPollTimer.Stop();
        SubsRefreshButton.IsEnabled = false;
        SubsLoadingPanel.Visibility = Visibility.Visible;
        SubsEmptyPanel.Visibility = Visibility.Collapsed;
        _subscriptions.Clear();

        try
        {
            var items = await App.Workshop.GetSubscriptionsAsync();
            foreach (var item in items)
            {
                _subscriptions.Add(item);
            }

            UpdateSubsCountText();
            SubsEmptyPanel.Visibility = _subscriptions.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            if (_subscriptions.Any(s => s.IsDownloading))
            {
                _subsPollTimer.Start();
            }
        }
        catch (Exception ex)
        {
            _subsLoaded = false;
            SubsCountText.Text = "加载失败";
            ShowFeedback(InfoBarSeverity.Error, "加载订阅列表失败", ex.Message);
        }
        finally
        {
            SubsLoadingPanel.Visibility = Visibility.Collapsed;
            SubsRefreshButton.IsEnabled = true;
        }
    }

    private void UpdateSubsCountText()
    {
        var installed = _subscriptions.Count(s => s.Local?.Installed == true);
        SubsCountText.Text = $"共 {_subscriptions.Count} 个订阅，{installed} 个已安装";
    }

    private async void SubsPollTimer_Tick(object? sender, object e)
    {
        if (_isPolling || _subscriptions.Count == 0) return;
        _isPolling = true;
        try
        {
            var ids = _subscriptions.Select(s => s.Id).ToList();
            var states = await App.Workshop.GetLocalStatesAsync(ids);
            var active = false;

            foreach (var (id, state) in states)
            {
                var item = _subscriptions.FirstOrDefault(s => s.Id == id);
                if (item is null) continue;
                item.Local = state;
                if (state.IsBusy) active = true;
            }

            UpdateSubsCountText();
            if (!active)
            {
                _subsPollTimer.Stop();
            }
        }
        catch
        {
            _subsPollTimer.Stop();
        }
        finally
        {
            _isPolling = false;
        }
    }

    private void SubOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: WorkshopItemInfo item }) return;
        var folder = item.Local?.Folder;
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            ShowFeedback(InfoBarSeverity.Warning, "目录不存在", "本地目录尚未创建或已被删除。");
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo { FileName = folder, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowFeedback(InfoBarSeverity.Error, "打开目录失败", ex.Message);
        }
    }

    private async void SubDownload_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: WorkshopItemInfo item } btn) return;
        btn.IsEnabled = false;
        try
        {
            await App.Workshop.DownloadItemAsync(item.Id);
            ShowFeedback(InfoBarSeverity.Informational, "已触发下载", $"正在下载/更新：{item.DisplayTitle}");
            _subsPollTimer.Start();
            SubsPollTimer_Tick(null, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            ShowFeedback(InfoBarSeverity.Error, "启动下载失败", ex.Message);
        }
        finally
        {
            btn.IsEnabled = true;
        }
    }

    private async void SubUnsubscribe_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: WorkshopItemInfo item } btn) return;
        btn.IsEnabled = false;
        try
        {
            await App.Workshop.UnsubscribeAsync(item.Id);
            _subscriptions.Remove(item);
            UpdateSubsCountText();
            SubsEmptyPanel.Visibility = _subscriptions.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            ShowFeedback(InfoBarSeverity.Success, "已取消订阅", $"已取消订阅：{item.DisplayTitle}");
        }
        catch (Exception ex)
        {
            ShowFeedback(InfoBarSeverity.Error, "取消订阅失败", ex.Message);
        }
        finally
        {
            btn.IsEnabled = true;
        }
    }

    private async void BrowseWorkshop_Click(object sender, RoutedEventArgs e)
    {
        await LaunchSteamOrWebAsync(
            $"steam://url/SteamWorkshopPage/{SteamWorkshopService.UnturnedAppId}",
            $"https://steamcommunity.com/app/{SteamWorkshopService.UnturnedAppId}/workshop/");
    }

    private async void OpenInSteam_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: WorkshopItemInfo item }) return;
        await LaunchSteamOrWebAsync(
            SteamWorkshopService.SteamItemUrl(item.Id),
            SteamWorkshopService.ItemUrl(item.Id));
    }

    private async Task LaunchSteamOrWebAsync(string steamUri, string fallbackHttpsUri)
    {
        try
        {
            var launched = await Launcher.LaunchUriAsync(new Uri(steamUri));
            if (!launched)
            {
                await Launcher.LaunchUriAsync(new Uri(fallbackHttpsUri));
            }
        }
        catch
        {
            try
            {
                await Launcher.LaunchUriAsync(new Uri(fallbackHttpsUri));
            }
            catch (Exception ex)
            {
                ShowFeedback(InfoBarSeverity.Error, "打开链接失败", ex.Message);
            }
        }
    }

    // ---------------------------------------------------------------- Upload / Update

    private void ResetUploadForm_Click(object sender, RoutedEventArgs e)
    {
        ResetUploadForm();
    }

    private void ResetUploadForm()
    {
        ItemIdTextBox.Text = string.Empty;
        TitleTextBox.Text = string.Empty;
        DescriptionTextBox.Text = string.Empty;
        ChangeNoteTextBox.Text = string.Empty;
        ContentDirTextBox.Text = string.Empty;
        PreviewPathTextBox.Text = string.Empty;
        ExtraTagsTextBox.Text = string.Empty;

        foreach (var btn in _tagButtons)
        {
            btn.IsChecked = false;
        }

        SelectVisibility("private");
        _editingPreviewUrl = null;
        UploadProgressPanel.Visibility = Visibility.Collapsed;
        UploadResultCard.Visibility = Visibility.Collapsed;
        UpdateUploadModeUi();
    }

    private void SelectVisibility(string vis)
    {
        var idx = vis.ToLowerInvariant() switch
        {
            "friends" => 1,
            "unlisted" => 2,
            "public" => 3,
            _ => 0,
        };
        VisibilityComboBox.SelectedIndex = idx;
    }

    private string GetSelectedVisibility()
    {
        if (VisibilityComboBox.SelectedItem is ComboBoxItem { Tag: string tag })
        {
            return tag;
        }
        return "private";
    }

    private void ItemIdTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateUploadModeUi();
    }

    private void PreviewPathTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdatePreviewImage();
    }

    private void UpdateUploadModeUi()
    {
        var idText = ItemIdTextBox.Text.Trim();
        var editing = !string.IsNullOrEmpty(idText);

        UploadModeTitleText.Text = editing ? $"更新物品 {idText}" : "新建创意工坊物品";
        if (!editing)
        {
            UploadModeSubText.Text = "Unturned · Steam 创意工坊";
            _editingPreviewUrl = null;
        }
        PublishCardTitleText.Text = editing ? "更新 Unturned 创意工坊物品" : "上传到 Unturned 创意工坊";
        UploadSubmitButtonText.Text = editing ? "更新创意工坊物品" : "上传到创意工坊";
        ContentDirHintText.Text = editing ? "（留空则保留现有文件）" : "（必填）";
        PreviewHintText.Text = editing ? "< 1 MB，留空则保留现有预览图" : "< 1 MB (PNG / JPG / GIF)";
        UpdatePreviewImage();
    }

    private void UpdatePreviewImage()
    {
        var localPath = PreviewPathTextBox.Text.Trim();
        Uri? uri = null;

        if (!string.IsNullOrEmpty(localPath) && File.Exists(localPath))
        {
            uri = new Uri(Path.GetFullPath(localPath));
        }
        else if (!string.IsNullOrEmpty(_editingPreviewUrl) && Uri.TryCreate(_editingPreviewUrl, UriKind.Absolute, out var remote))
        {
            uri = remote;
        }

        if (uri is not null)
        {
            UploadPreviewImage.Source = new BitmapImage(uri);
            UploadPreviewImage.Visibility = Visibility.Visible;
            UploadPreviewPlaceholder.Visibility = Visibility.Collapsed;
        }
        else
        {
            UploadPreviewImage.Source = null;
            UploadPreviewImage.Visibility = Visibility.Collapsed;
            UploadPreviewPlaceholder.Visibility = Visibility.Visible;
        }
    }

    private async void BrowseContentDir_Click(object sender, RoutedEventArgs e)
    {
        var folder = await PickerHelper.PickFolderAsync();
        if (!string.IsNullOrWhiteSpace(folder))
        {
            ContentDirTextBox.Text = folder;
        }
    }

    private async void BrowsePreview_Click(object sender, RoutedEventArgs e)
    {
        var file = await PickerHelper.PickImageFileAsync();
        if (!string.IsNullOrWhiteSpace(file))
        {
            PreviewPathTextBox.Text = file;
        }
    }

    private void ClearLog_Click(object sender, RoutedEventArgs e)
    {
        UploadLogText.Text = "就绪。";
    }

    private void AppendLog(string message)
    {
        var line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        if (UploadLogText.Text == "就绪。")
        {
            UploadLogText.Text = line;
        }
        else
        {
            UploadLogText.Text += Environment.NewLine + line;
        }
        LogScrollViewer.ChangeView(null, LogScrollViewer.ScrollableHeight, null);
    }

    private async void UploadSubmit_Click(object sender, RoutedEventArgs e)
    {
        var idText = ItemIdTextBox.Text.Trim();
        ulong? itemId = null;
        if (!string.IsNullOrEmpty(idText))
        {
            try
            {
                itemId = SteamWorkshopService.ParseItemRef(idText);
            }
            catch (Exception ex)
            {
                ShowFeedback(InfoBarSeverity.Warning, "物品 ID 格式错误", ex.Message);
                return;
            }
        }

        var tags = _tagButtons
            .Where(b => b.IsChecked == true && b.Tag is string)
            .Select(b => (string)b.Tag)
            .Concat(ExtraTagsTextBox.Text.Split([',', '，'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var req = new WorkshopUploadRequest
        {
            ItemId = itemId,
            Title = TitleTextBox.Text,
            Description = DescriptionTextBox.Text,
            ContentDir = ContentDirTextBox.Text,
            PreviewPath = string.IsNullOrWhiteSpace(PreviewPathTextBox.Text) ? null : PreviewPathTextBox.Text.Trim(),
            Tags = tags,
            Visibility = GetSelectedVisibility(),
            ChangeNote = ChangeNoteTextBox.Text,
        };

        if (string.IsNullOrWhiteSpace(req.Title) || (!req.ItemId.HasValue && string.IsNullOrWhiteSpace(req.ContentDir)))
        {
            ShowFeedback(InfoBarSeverity.Warning, "信息不完整", "新建物品时，标题和内容文件夹均为必填项。");
            return;
        }

        UploadSubmitButton.IsEnabled = false;
        UploadResultCard.Visibility = Visibility.Collapsed;
        UploadProgressPanel.Visibility = Visibility.Visible;
        UploadProgressStatusText.Text = "正在开始…";
        UploadProgressPercentText.Text = "0%";
        UploadProgressBar.IsIndeterminate = true;
        UploadProgressBar.Value = 0;

        try
        {
            var result = await App.Workshop.UploadAsync(
                req,
                onProgress: p => DispatcherQueue.TryEnqueue(() =>
                {
                    UploadProgressStatusText.Text = p.Status;
                    if (p.Fraction.HasValue)
                    {
                        var pct = Math.Round(p.Fraction.Value * 100);
                        UploadProgressBar.IsIndeterminate = false;
                        UploadProgressBar.Value = pct;
                        UploadProgressPercentText.Text = $"{pct:0}%";
                    }
                    else
                    {
                        UploadProgressBar.IsIndeterminate = true;
                        UploadProgressPercentText.Text = string.Empty;
                    }
                }),
                onLog: msg => DispatcherQueue.TryEnqueue(() => AppendLog(msg)));

            ItemIdTextBox.Text = result.ItemId.ToString();
            UpdateUploadModeUi();

            UploadProgressBar.IsIndeterminate = false;
            UploadProgressBar.Value = 100;
            UploadProgressStatusText.Text = "上传完成";
            UploadProgressPercentText.Text = "100%";

            _lastUploadedUrl = result.Url;
            UploadResultTitleText.Text = "上传完成";
            UploadResultLinkButton.Content = result.Url;
            LegalAgreementLinkButton.Visibility = result.NeedsLegalAgreement ? Visibility.Visible : Visibility.Collapsed;
            UploadResultCard.Visibility = Visibility.Visible;

            AppendLog($"上传完成：{result.Url}");
            ShowFeedback(InfoBarSeverity.Success, "上传成功", $"物品 ID: {result.ItemId}");

            // Force refresh of My Items next time user switches back
            _mineLoaded = false;
        }
        catch (Exception ex)
        {
            UploadProgressPanel.Visibility = Visibility.Collapsed;
            AppendLog($"失败：{ex.Message}");
            ShowFeedback(InfoBarSeverity.Error, "上传失败", ex.Message);
        }
        finally
        {
            UploadSubmitButton.IsEnabled = true;
        }
    }

    private async void UploadResultLink_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_lastUploadedUrl))
        {
            await Launcher.LaunchUriAsync(new Uri(_lastUploadedUrl));
        }
    }

    private async void LegalAgreementLink_Click(object sender, RoutedEventArgs e)
    {
        await Launcher.LaunchUriAsync(
            new Uri($"https://steamcommunity.com/sharedfiles/workshoplegalagreement/?appid={SteamWorkshopService.UnturnedAppId}"));
    }

    private void ShowFeedback(InfoBarSeverity severity, string title, string message)
    {
        FeedbackInfoBar.Severity = severity;
        FeedbackInfoBar.Title = title;
        FeedbackInfoBar.Message = message;
        FeedbackInfoBar.IsOpen = true;
    }
}
