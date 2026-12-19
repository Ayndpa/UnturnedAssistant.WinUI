using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using UnturnedAssistant.WinUI.Services;

namespace UnturnedAssistant.WinUI.Pages;

public sealed partial class P2PHostPage : Page
{
    private P2PHostLocalStatus _localStatus = new();
    private P2PHostRemoteInfo? _remoteInfo;
    private P2PHostSyncCheck? _syncCheck;
    private bool _isBusy;

    public P2PHostPage()
    {
        InitializeComponent();
        Loaded += P2PHostPage_Loaded;
    }

    private async void P2PHostPage_Loaded(object sender, RoutedEventArgs e)
    {
        RefreshLocalStatus();
        await RefreshRemoteInfoAsync();
    }

    private void RefreshLocalStatus()
    {
        var gamePath = App.Settings.Current.GamePath;
        var (pathOk, _) = App.ItemIndex.VerifyUnturnedPath(gamePath);
        _localStatus = App.P2PHost.GetLocalStatus(gamePath);

        LaunchNoBeButton.IsEnabled = _localStatus.HasUnturnedExe;
        OpenModuleDirButton.Visibility = _localStatus.IsInstalled ? Visibility.Visible : Visibility.Collapsed;
        UninstallButton.Visibility = _localStatus.IsInstalled ? Visibility.Visible : Visibility.Collapsed;

        if (!pathOk)
        {
            LocalStatusTitleText.Text = "未配置游戏路径";
            StatusBadgeText.Text = "待配置";
            LocalStatusSubText.Text = "请先前往「系统设置」配置正确的 Unturned 安装目录。";
            InstallOrUpdateButton.IsEnabled = false;
            SaveConfigButton.IsEnabled = false;
            return;
        }

        InstallOrUpdateButton.IsEnabled = !_isBusy && _remoteInfo is not null;
        SaveConfigButton.IsEnabled = true;

        if (_localStatus.IsInstalled)
        {
            LocalStatusTitleText.Text = "P2PHost 模块已安装";
            StatusBadgeText.Text = "已就绪";
            LocalStatusSubText.Text = $"模块版本：v{_localStatus.ModuleVersion ?? "1.0.0.0"} · 路径：{_localStatus.ModuleDir}";
        }
        else
        {
            LocalStatusTitleText.Text = "尚未安装 P2PHost 模块";
            StatusBadgeText.Text = "未安装";
            LocalStatusSubText.Text = $"将自动从 GitHub dist/P2PHost 同步到：{P2PHostService.GetModuleDir(gamePath)}";
        }

        LoadConfigToUi(gamePath);
        UpdateSyncStateUi();
    }

    private void LoadConfigToUi(string gamePath)
    {
        var cfg = App.P2PHost.LoadConfig(gamePath);
        HostModeComboBox.SelectedIndex = Math.Clamp(cfg.Mode, 0, 3);
        MaxPlayersBox.Value = Math.Clamp(cfg.MaxPlayers, 2, 24);
        PortBox.Value = Math.Clamp(cfg.Port, 1024, 65535);
        PasswordBox.Text = cfg.Password ?? string.Empty;
        PvpToggle.IsOn = cfg.PvP;
    }

    private void UpdateSyncStateUi()
    {
        if (!_localStatus.IsInstalled)
        {
            InstallOrUpdateButtonText.Text = "一键安装模块";
            return;
        }

        if (_syncCheck is null)
        {
            InstallOrUpdateButtonText.Text = "校验并同步";
            return;
        }

        if (_syncCheck.IsUpToDate)
        {
            StatusBadgeText.Text = "SHA 一致 · 最新";
            InstallOrUpdateButtonText.Text = "已是最新（点击重校验）";
        }
        else
        {
            StatusBadgeText.Text = $"有 {_syncCheck.OutdatedOrMissing.Count} 个文件可更新";
            InstallOrUpdateButtonText.Text = $"增量更新 ({_syncCheck.OutdatedOrMissing.Count} 个文件)";
        }
    }

    private async Task RefreshRemoteInfoAsync()
    {
        RemoteLoadingRing.IsActive = true;
        RemoteLoadingRing.Visibility = Visibility.Visible;
        RemoteVersionText.Text = "正在拉取 GitHub dist/P2PHost 文件清单与 SHA...";
        RemoteNotesText.Text = string.Empty;

        try
        {
            _remoteInfo = await App.P2PHost.FetchLatestRemoteInfoAsync();
            var gamePath = App.Settings.Current.GamePath;
            _syncCheck = await App.P2PHost.CompareWithLocalAsync(gamePath, _remoteInfo);

            var dateStr = !string.IsNullOrWhiteSpace(_remoteInfo.UpdatedAt)
                && DateTimeOffset.TryParse(_remoteInfo.UpdatedAt, out var dt)
                ? $" · {dt.LocalDateTime:yyyy-MM-dd HH:mm}"
                : string.Empty;

            RemoteVersionText.Text = $"GitHub dist/P2PHost ({_remoteInfo.CommitSha}){dateStr} · 共 {_remoteInfo.Files.Count} 个文件";

            var summaryParts = new List<string>();
            if (!string.IsNullOrWhiteSpace(_remoteInfo.CommitMessage))
                summaryParts.Add($"最近提交：{_remoteInfo.CommitMessage}");

            if (_syncCheck.IsUpToDate)
            {
                summaryParts.Add($"本地校验：{_syncCheck.UpToDateFiles}/{_syncCheck.TotalFiles} 个文件 Git SHA 完全一致。");
            }
            else if (_localStatus.IsInstalled)
            {
                var diffNames = string.Join("、", _syncCheck.OutdatedOrMissing.Take(4).Select(f => f.Name));
                if (_syncCheck.OutdatedOrMissing.Count > 4) diffNames += " 等";
                summaryParts.Add($"待同步：{_syncCheck.OutdatedOrMissing.Count} 个文件有差异或缺失（{diffNames}）。");
            }
            else
            {
                summaryParts.Add("本地尚未安装，点击「一键安装模块」即可直接拉取并校验写入。");
            }

            RemoteNotesText.Text = string.Join("\n", summaryParts);

            var (pathOk, _) = App.ItemIndex.VerifyUnturnedPath(gamePath);
            InstallOrUpdateButton.IsEnabled = !_isBusy && pathOk;
            UpdateSyncStateUi();
        }
        catch (Exception ex)
        {
            RemoteVersionText.Text = "无法连接 GitHub 获取 dist/P2PHost 列表";
            RemoteNotesText.Text = ex.Message;
            InstallOrUpdateButton.IsEnabled = false;
        }
        finally
        {
            RemoteLoadingRing.IsActive = false;
            RemoteLoadingRing.Visibility = Visibility.Collapsed;
        }
    }

    private async void InstallOrUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_remoteInfo is null || _isBusy) return;
        var gamePath = App.Settings.Current.GamePath;

        _isBusy = true;
        InstallOrUpdateButton.IsEnabled = false;
        UninstallButton.IsEnabled = false;
        InstallProgressPanel.Visibility = Visibility.Visible;
        InstallProgressBar.Value = 0;
        InstallProgressText.Text = "正在比对文件 SHA...";
        FeedbackInfoBar.IsOpen = false;

        try
        {
            var progress = new Progress<(double Percent, string Status)>(p =>
            {
                InstallProgressBar.Value = p.Percent;
                InstallProgressText.Text = p.Status;
            });

            var downloaded = await App.P2PHost.SyncFromDistAsync(gamePath, _remoteInfo, forceAll: false, progress);
            _syncCheck = await App.P2PHost.CompareWithLocalAsync(gamePath, _remoteInfo);
            RefreshLocalStatus();

            if (downloaded == 0)
            {
                ShowFeedback(InfoBarSeverity.Informational, "已是最新版本", "本地所有文件与 GitHub dist/P2PHost 的 SHA 完全一致，无需下载。");
            }
            else
            {
                ShowFeedback(
                    InfoBarSeverity.Success,
                    "同步安装完成",
                    $"已增量更新 {downloaded} 个文件并通过 SHA 完整性校验。点击「无 BattlEye 启动游戏」即可使用。");
            }
        }
        catch (Exception ex)
        {
            ShowFeedback(InfoBarSeverity.Error, "同步失败", ex.Message);
        }
        finally
        {
            _isBusy = false;
            InstallProgressPanel.Visibility = Visibility.Collapsed;
            InstallOrUpdateButton.IsEnabled = _remoteInfo is not null;
            UninstallButton.IsEnabled = true;
        }
    }

    private async void Uninstall_Click(object sender, RoutedEventArgs e)
    {
        var gamePath = App.Settings.Current.GamePath;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "卸载 P2PHost 模块",
            Content = "确定要删除 Unturned/Modules/P2PHost 文件夹吗？",
            PrimaryButtonText = "确认卸载",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        try
        {
            App.P2PHost.Uninstall(gamePath);
            if (_remoteInfo is not null)
                _syncCheck = await App.P2PHost.CompareWithLocalAsync(gamePath, _remoteInfo);
            RefreshLocalStatus();
            ShowFeedback(InfoBarSeverity.Informational, "已卸载", "P2PHost 模块已从游戏目录移除。");
        }
        catch (Exception ex)
        {
            ShowFeedback(InfoBarSeverity.Error, "卸载失败", ex.Message);
        }
    }

    private void SaveConfig_Click(object sender, RoutedEventArgs e)
    {
        var gamePath = App.Settings.Current.GamePath;
        var (pathOk, _) = App.ItemIndex.VerifyUnturnedPath(gamePath);
        if (!pathOk)
        {
            ShowFeedback(InfoBarSeverity.Warning, "路径未配置", "请先在系统设置中配置 Unturned 安装路径。");
            return;
        }

        try
        {
            var cfg = new P2PHostConfig
            {
                Mode = Math.Clamp(HostModeComboBox.SelectedIndex, 0, 3),
                MaxPlayers = double.IsNaN(MaxPlayersBox.Value) ? 8 : (int)MaxPlayersBox.Value,
                Port = double.IsNaN(PortBox.Value) ? 27015 : (int)PortBox.Value,
                Password = PasswordBox.Text ?? string.Empty,
                PvP = PvpToggle.IsOn,
            };
            App.P2PHost.SaveConfig(gamePath, cfg);
            ShowFeedback(InfoBarSeverity.Success, "配置已保存", "已写入 Modules/P2PHost/config.json。");
        }
        catch (Exception ex)
        {
            ShowFeedback(InfoBarSeverity.Error, "保存配置失败", ex.Message);
        }
    }

    private void LaunchNoBe_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            App.P2PHost.LaunchWithoutBattlEye(App.Settings.Current.GamePath);
            ShowFeedback(InfoBarSeverity.Success, "正在启动 Unturned", "已以无 BattlEye 模式启动游戏（Unturned.exe）。");
        }
        catch (Exception ex)
        {
            ShowFeedback(InfoBarSeverity.Error, "启动失败", ex.Message);
        }
    }

    private void OpenModuleDir_Click(object sender, RoutedEventArgs e)
    {
        if (Directory.Exists(_localStatus.ModuleDir))
        {
            try
            {
                Process.Start(new ProcessStartInfo { FileName = _localStatus.ModuleDir, UseShellExecute = true });
            }
            catch { }
        }
    }

    private void ShowFeedback(InfoBarSeverity severity, string title, string message)
    {
        FeedbackInfoBar.Severity = severity;
        FeedbackInfoBar.Title = title;
        FeedbackInfoBar.Message = message;
        FeedbackInfoBar.IsOpen = true;
    }
}
