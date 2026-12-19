using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using UnturnedAssistant.WinUI.Models;

namespace UnturnedAssistant.WinUI.Pages;

public sealed partial class LocalizationPage : Page
{
    private List<LocalizationItem> _allMods = [];
    private bool _isPathValid;
    private bool _isBusy;

    public LocalizationPage()
    {
        InitializeComponent();
        Loaded += async (_, _) =>
        {
            RefreshPathAndStatus();
            await FetchModsAsync();
        };
    }

    private void RefreshPathAndStatus()
    {
        var gamePath = App.Settings.Current.GamePath;
        var (valid, _) = App.ItemIndex.VerifyUnturnedPath(gamePath);
        _isPathValid = valid;

        if (!valid)
        {
            InstallStatusTitle.Text = "未检测到有效的 Unturned 游戏路径";
            GamePathSubtitle.Text = string.IsNullOrWhiteSpace(gamePath) ? "尚未配置路径，请先前往系统设置配置。" : $"当前路径：{gamePath}";
            GoSettingsButton.Visibility = Visibility.Visible;
            UninstallButton.Visibility = Visibility.Collapsed;
            return;
        }

        GoSettingsButton.Visibility = Visibility.Collapsed;
        var installed = App.Localization.IsLocalizationInstalled(gamePath);
        var installedName = App.Settings.Current.InstalledLocalization;

        InstallStatusTitle.Text = installed
            ? (string.IsNullOrWhiteSpace(installedName) ? "已检测到汉化补丁" : $"当前已安装：{installedName}")
            : "当前为官方原版（未安装汉化补丁）";
        GamePathSubtitle.Text = $"游戏目录：{gamePath}";
        UninstallButton.Visibility = installed ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task FetchModsAsync()
    {
        LoadingPanel.Visibility = Visibility.Visible;
        EmptyText.Visibility = Visibility.Collapsed;
        RefreshButton.IsEnabled = false;
        try
        {
            _allMods = await App.Localization.FetchOnlineModsAsync();
            ApplyFilter();
        }
        catch (Exception ex)
        {
            ShowFeedback(InfoBarSeverity.Error, "拉取失败", $"无法获取汉化列表：{ex.Message}");
        }
        finally
        {
            LoadingPanel.Visibility = Visibility.Collapsed;
            RefreshButton.IsEnabled = true;
        }
    }

    private void ApplyFilter()
    {
        var q = SearchBox.Text.Trim();
        var filtered = string.IsNullOrEmpty(q)
            ? _allMods
            : _allMods.Where(m =>
                m.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                m.Author.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();

        ModsRepeater.ItemsSource = filtered;
        EmptyText.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args) => ApplyFilter();

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await FetchModsAsync();

    private void GoSettings_Click(object sender, RoutedEventArgs e) => App.MainWindowInstance?.NavigateTo("settings");

    private async void InstallMod_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        if (!_isPathValid)
        {
            ShowFeedback(InfoBarSeverity.Error, "无法安装", "未检测到有效的游戏路径，请先前往「系统设置」配置。");
            return;
        }

        if (sender is not FrameworkElement { Tag: LocalizationItem mod }) return;

        SetBusy(true, $"正在下载并解压【{mod.Title}】...");
        try
        {
            await App.Localization.InstallLocalizationModAsync(mod.DownloadUrl, App.Settings.Current.GamePath);
            App.Settings.Current.InstalledLocalization = mod.Title;
            App.Settings.Save();
            RefreshPathAndStatus();
            ShowFeedback(InfoBarSeverity.Success, "安装成功", $"【{mod.Title}】下载并自动解压安装成功！已覆盖应用到游戏根目录。");
        }
        catch (Exception ex)
        {
            ShowFeedback(InfoBarSeverity.Error, "安装失败", ex.Message);
        }
        finally
        {
            SetBusy(false, null);
        }
    }

    private async void Uninstall_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy || !_isPathValid) return;

        SetBusy(true, "正在清除汉化包并还原官方英文...");
        try
        {
            await App.Localization.UninstallLocalizationModAsync(App.Settings.Current.GamePath);
            App.Settings.Current.InstalledLocalization = null;
            App.Settings.Save();
            RefreshPathAndStatus();
            ShowFeedback(InfoBarSeverity.Success, "还原成功", "已成功清除所有汉化包文件，并还原官方英文版。");
        }
        catch (Exception ex)
        {
            ShowFeedback(InfoBarSeverity.Error, "清除失败", ex.Message);
        }
        finally
        {
            SetBusy(false, null);
        }
    }

    private void SetBusy(bool busy, string? status)
    {
        _isBusy = busy;
        ActionProgressPanel.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        ActionStatusText.Text = status ?? string.Empty;
        RefreshButton.IsEnabled = !busy;
        UninstallButton.IsEnabled = !busy;
    }

    private void ShowFeedback(InfoBarSeverity severity, string title, string message)
    {
        FeedbackInfoBar.Severity = severity;
        FeedbackInfoBar.Title = title;
        FeedbackInfoBar.Message = message;
        FeedbackInfoBar.IsOpen = true;
    }
}
