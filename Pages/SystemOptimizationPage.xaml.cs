using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using UnturnedAssistant.WinUI.Models;

namespace UnturnedAssistant.WinUI.Pages;

public sealed partial class SystemOptimizationPage : Page
{
    private bool _suppressImeToggle;
    private bool _savedImeCompat;
    private SystemPageFileStatus? _pfStatus;

    public SystemOptimizationPage()
    {
        InitializeComponent();
        Loaded += async (_, _) =>
        {
            await LoadImeStatusAsync();
            await LoadPageFileStatusAsync();
        };
    }

    // ── IME ───────────────────────────────────────────────────────────────────

    private async Task LoadImeStatusAsync()
    {
        ImeLoadingRing.IsActive = true;
        ImeLoadingRing.Visibility = Visibility.Visible;
        try
        {
            var isCompat = await App.SystemOptimization.CheckImeCompatibilityAsync();
            _savedImeCompat = isCompat;
            _suppressImeToggle = true;
            ImeCompatToggle.IsOn = isCompat;
            _suppressImeToggle = false;
            UpdateImeTitle(isCompat);
        }
        catch (Exception ex)
        {
            ShowImeInfo(InfoBarSeverity.Error, "检测失败", ex.Message);
        }
        finally
        {
            ImeLoadingRing.IsActive = false;
            ImeLoadingRing.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdateImeTitle(bool enabled)
    {
        ImeStatusTitle.Text = enabled
            ? "已启用微软拼音兼容模式"
            : "当前使用新版微软拼音（可能会在游戏内产生冲突）";
    }

    private async void ImeCompatToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressImeToggle) return;
        var target = ImeCompatToggle.IsOn;
        try
        {
            await App.SystemOptimization.SetImeCompatibilityAsync(target);
            UpdateImeTitle(target);
            ShowImeInfo(
                InfoBarSeverity.Success,
                "注册表已更新",
                $"已成功{(target ? "启用" : "禁用")}兼容模式！请点击「一键刷新输入法服务」或注销/重启电脑使其生效。");
        }
        catch (Exception ex)
        {
            _suppressImeToggle = true;
            ImeCompatToggle.IsOn = _savedImeCompat;
            _suppressImeToggle = false;
            ShowImeInfo(InfoBarSeverity.Error, "保存设置失败", ex.Message);
        }
    }

    private async void RestartIme_Click(object sender, RoutedEventArgs e)
    {
        RestartImeButton.IsEnabled = false;
        RestartImeButtonText.Text = "正在刷新输入法服务...";
        try
        {
            await App.SystemOptimization.RestartImeAsync();
            ShowImeInfo(InfoBarSeverity.Success, "操作成功", "输入法服务已成功刷新，设置已生效！");
            await LoadImeStatusAsync();
        }
        catch (Exception ex)
        {
            ShowImeInfo(InfoBarSeverity.Error, "刷新失败", ex.Message);
        }
        finally
        {
            RestartImeButton.IsEnabled = true;
            RestartImeButtonText.Text = "一键刷新输入法服务 (推荐)";
        }
    }

    private async void RefreshIme_Click(object sender, RoutedEventArgs e) => await LoadImeStatusAsync();

    private void ShowImeInfo(InfoBarSeverity severity, string title, string message)
    {
        ImeInfoBar.Severity = severity;
        ImeInfoBar.Title = title;
        ImeInfoBar.Message = message;
        ImeInfoBar.IsOpen = true;
    }

    // ── PageFile ──────────────────────────────────────────────────────────────

    private async Task LoadPageFileStatusAsync()
    {
        PfLoadingRing.IsActive = true;
        PfLoadingRing.Visibility = Visibility.Visible;
        try
        {
            _pfStatus = await App.SystemOptimization.GetPageFileStatusAsync();

            PfStatusTitle.Text = _pfStatus.AutomaticManaged
                ? "当前由 Windows 自动管理虚拟内存"
                : "当前使用自定义虚拟内存设置";
            PfModeBadge.Text = _pfStatus.AutomaticManaged ? "自动管理" : "手动配置";

            PageFilesRepeater.ItemsSource = _pfStatus.PageFiles;
            PageFilesContainer.Visibility = !_pfStatus.AutomaticManaged && _pfStatus.PageFiles.Count > 0
                ? Visibility.Visible
                : Visibility.Collapsed;

            DisksRepeater.ItemsSource = _pfStatus.Disks;

            var recommended = _pfStatus.Disks.FirstOrDefault(d => d.IsRecommended);
            SetCustomPfButtonText.Text = $"一键调整至 {recommended?.DeviceId ?? "最空磁盘"} (8 GB 固定)";
            SetAutoPfButton.IsEnabled = !_pfStatus.AutomaticManaged;
        }
        catch (Exception ex)
        {
            ShowPfInfo(InfoBarSeverity.Error, "读取失败", ex.Message);
        }
        finally
        {
            PfLoadingRing.IsActive = false;
            PfLoadingRing.Visibility = Visibility.Collapsed;
        }
    }

    private async void SetCustomPageFile_Click(object sender, RoutedEventArgs e)
    {
        SetCustomPfButton.IsEnabled = false;
        SetAutoPfButton.IsEnabled = false;
        try
        {
            await App.SystemOptimization.SetCustomPageFileAsync();
            ShowPfInfo(InfoBarSeverity.Success, "操作成功", "虚拟内存已成功设置为 8 GB 固定大小！设置将在重启电脑后完全生效。");
            await LoadPageFileStatusAsync();
        }
        catch (Exception ex)
        {
            ShowPfInfo(InfoBarSeverity.Error, "设置失败", ex.Message);
        }
        finally
        {
            SetCustomPfButton.IsEnabled = true;
            SetAutoPfButton.IsEnabled = !(_pfStatus?.AutomaticManaged ?? true);
        }
    }

    private async void SetAutoPageFile_Click(object sender, RoutedEventArgs e)
    {
        SetCustomPfButton.IsEnabled = false;
        SetAutoPfButton.IsEnabled = false;
        try
        {
            await App.SystemOptimization.SetAutomaticPageFileAsync();
            ShowPfInfo(InfoBarSeverity.Success, "操作成功", "已恢复系统自动管理虚拟内存，重启后生效。");
            await LoadPageFileStatusAsync();
        }
        catch (Exception ex)
        {
            ShowPfInfo(InfoBarSeverity.Error, "恢复失败", ex.Message);
        }
        finally
        {
            SetCustomPfButton.IsEnabled = true;
            SetAutoPfButton.IsEnabled = !(_pfStatus?.AutomaticManaged ?? true);
        }
    }

    private async void RefreshPageFile_Click(object sender, RoutedEventArgs e) => await LoadPageFileStatusAsync();

    private void ShowPfInfo(InfoBarSeverity severity, string title, string message)
    {
        PfInfoBar.Severity = severity;
        PfInfoBar.Title = title;
        PfInfoBar.Message = message;
        PfInfoBar.IsOpen = true;
    }
}
