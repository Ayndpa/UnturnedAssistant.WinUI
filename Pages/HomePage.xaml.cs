using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using UnturnedAssistant.WinUI.Helpers;

namespace UnturnedAssistant.WinUI.Pages;

public sealed partial class HomePage : Page
{
    private bool _suppressImeToggle = true;

    public HomePage()
    {
        InitializeComponent();
        Loaded += HomePage_Loaded;
        Unloaded += HomePage_Unloaded;
    }

    private async void HomePage_Loaded(object sender, RoutedEventArgs e)
    {
        if (App.MainWindowInstance is not null)
        {
            App.MainWindowInstance.UpdateStatusChanged += OnUpdateStatusChanged;
        }

        UpdateThemeTileSelection(App.Settings.Current.ThemeMode);
        RefreshUpdateStatus();
        RefreshGamePathStatus();

        await Task.WhenAll(
            RefreshIndexStatusAsync(),
            RefreshImeStatusAsync());
    }

    private void HomePage_Unloaded(object sender, RoutedEventArgs e)
    {
        if (App.MainWindowInstance is not null)
        {
            App.MainWindowInstance.UpdateStatusChanged -= OnUpdateStatusChanged;
        }
    }

    private void OnUpdateStatusChanged()
    {
        DispatcherQueue.TryEnqueue(RefreshUpdateStatus);
    }

    private void RefreshGamePathStatus()
    {
        var gamePath = App.Settings.Current.GamePath;
        var (ok, _) = App.ItemIndex.VerifyUnturnedPath(gamePath);

        HeroSubtitleText.Text = $"v{App.Updater.CurrentVersion}";

        if (ok)
        {
            GameStatusSubText.Text = "已就绪";
            OpenGameFolderButton.IsEnabled = true;
            IndexPrimaryActionText.Text = "打开物品百科";
            IndexPrimaryActionButton.Tag = "id-search";
        }
        else
        {
            GameStatusSubText.Text = "未配置";
            OpenGameFolderButton.IsEnabled = false;
            IndexPrimaryActionText.Text = "配置游戏路径";
            IndexPrimaryActionButton.Tag = "settings";
        }
    }

    private void RefreshUpdateStatus()
    {
        var main = App.MainWindowInstance;
        if (main is null || !main.HasCheckedUpdate)
        {
            UpdateStatusSubText.Text = $"v{App.Updater.CurrentVersion}";
            return;
        }

        if (main.IsUpdateAvailable && main.LatestVersionInfo is not null)
        {
            UpdateStatusSubText.Text = $"发现 v{main.LatestVersionInfo.Version}";
        }
        else
        {
            UpdateStatusSubText.Text = "最新";
        }
    }

    private async Task RefreshIndexStatusAsync()
    {
        var gamePath = App.Settings.Current.GamePath;
        var (pathOk, _) = App.ItemIndex.VerifyUnturnedPath(gamePath);

        if (!pathOk)
        {
            IndexStatusDescriptionText.Text = "请先配置 Unturned 安装路径，以便扫描物品数据库、预览 3D 模型及加载本地图标缓存。";
            return;
        }

        var (cachedCount, hasImageModule) = await Task.Run(() =>
        {
            var cached = App.ItemIndex.LoadCachedIndex();
            var imgInstalled = App.ItemIndex.IsImageIndexModuleInstalled(gamePath);
            return (cached?.Count ?? 0, imgInstalled);
        });

        var imgText = hasImageModule ? "图标索引模块已安装" : "图标索引模块未安装";
        IndexStatusDescriptionText.Text = cachedCount > 0
            ? $"本地已缓存 {cachedCount:N0} 条物品与载具数据，{imgText}。进入物品百科即可检索或更新索引。"
            : $"游戏目录已就绪，尚未建立本地物品索引（{imgText}）。前往物品百科即可一键扫描。";
    }

    private async Task RefreshImeStatusAsync()
    {
        _suppressImeToggle = true;
        try
        {
            var enabled = await App.SystemOptimization.CheckImeCompatibilityAsync();
            ImeCompatToggle.IsOn = enabled;
            ImeStatusCaptionText.Text = enabled ? "已启用" : "未启用";
        }
        catch
        {
            ImeCompatToggle.IsOn = false;
        }
        finally
        {
            _suppressImeToggle = false;
        }
    }

    private void UpdateThemeTileSelection(string themeMode)
    {
        var accentBrush = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"];
        var transparentBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);

        LightThemeTile.BorderBrush = themeMode == "light" ? accentBrush : transparentBrush;
        DarkThemeTile.BorderBrush = themeMode == "dark" ? accentBrush : transparentBrush;
        SystemThemeTile.BorderBrush = themeMode is not ("light" or "dark") ? accentBrush : transparentBrush;
    }

    private void NavigateCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string tag)
        {
            App.MainWindowInstance?.NavigateTo(tag);
        }
    }

    private void ThemeTile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string mode)
        {
            App.Settings.Current.ThemeMode = mode;
            App.Settings.Save();
            App.MainWindowInstance?.ApplyTheme(mode);
            UpdateThemeTileSelection(mode);
        }
    }

    private async void QuickPickGamePath_Click(object sender, RoutedEventArgs e)
    {
        var picked = await PickerHelper.PickFolderAsync();
        if (string.IsNullOrWhiteSpace(picked)) return;

        App.Settings.Current.GamePath = picked.Trim();
        App.Settings.Save();

        RefreshGamePathStatus();
        await RefreshIndexStatusAsync();
    }

    private void OpenGameFolder_Click(object sender, RoutedEventArgs e)
    {
        var path = App.Settings.Current.GamePath;
        if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = path,
                    UseShellExecute = true,
                });
            }
            catch { }
        }
    }

    private async void CheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (App.MainWindowInstance is null) return;
        UpdateStatusSubText.Text = "检查中...";
        await App.MainWindowInstance.CheckForUpdateAsync(manual: true);
        RefreshUpdateStatus();
    }

    private async void ImeCompatToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressImeToggle) return;

        var targetState = ImeCompatToggle.IsOn;
        ImeCompatToggle.IsEnabled = false;
        try
        {
            await App.SystemOptimization.SetImeCompatibilityAsync(targetState);
            ImeStatusCaptionText.Text = targetState ? "已启用" : "未启用";
        }
        catch
        {
            _suppressImeToggle = true;
            ImeCompatToggle.IsOn = !targetState;
            _suppressImeToggle = false;
        }
        finally
        {
            ImeCompatToggle.IsEnabled = true;
        }
    }

    private async void RestartIme_Click(object sender, RoutedEventArgs e)
    {
        RestartImeButton.IsEnabled = false;
        var originalText = RestartImeButtonText.Text;
        RestartImeButtonText.Text = "重启中...";
        try
        {
            await App.SystemOptimization.RestartImeAsync();
            RestartImeButtonText.Text = "已重启";
            await Task.Delay(1500);
        }
        catch
        {
            RestartImeButtonText.Text = "重启失败";
            await Task.Delay(1500);
        }
        finally
        {
            RestartImeButtonText.Text = originalText;
            RestartImeButton.IsEnabled = true;
        }
    }
}
