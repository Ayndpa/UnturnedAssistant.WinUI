using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using UnturnedAssistant.WinUI.Models;
using UnturnedAssistant.WinUI.Pages;
using UnturnedAssistant.WinUI.Services;
using Windows.Graphics;
using Windows.System;
using WinRT.Interop;

namespace UnturnedAssistant.WinUI;

public sealed partial class MainWindow : Window
{
    public bool IsUpdateAvailable { get; private set; }
    public RemoteVersionInfo? LatestVersionInfo { get; private set; }
    public bool HasCheckedUpdate { get; private set; }
    public event Action? UpdateStatusChanged;

    public MainWindow()
    {
        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        TitleBarVersionText.Text = $"v{App.Updater.CurrentVersion}";

        ConfigureWindowSizeAndIcon();
        ApplyTheme(App.Settings.Current.ThemeMode);

        Activated += (_, args) =>
        {
            if (args.WindowActivationState != WindowActivationState.Deactivated)
            {
                RootGrid.InvalidateMeasure();
            }
        };

        Closed += (_, _) => App.Workshop.Shutdown();

        // Select Home initially
        NavView.SelectedItem = NavView.MenuItems[0];
        ContentFrame.Navigate(typeof(HomePage));

        // Silently check for updates after launch
        _ = CheckForUpdateAsync(manual: false);
    }

    private void ConfigureWindowSizeAndIcon()
    {
        var hwnd = WindowNative.GetWindowHandle(this);
        var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
        var appWindow = AppWindow.GetFromWindowId(windowId);
        appWindow.Resize(new SizeInt32(1280, 820));

        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        if (File.Exists(iconPath))
        {
            appWindow.SetIcon(iconPath);
        }
    }

    public void ApplyTheme(string themeMode)
    {
        RootGrid.RequestedTheme = themeMode switch
        {
            "light" => ElementTheme.Light,
            "dark" => ElementTheme.Dark,
            _ => ElementTheme.Default,
        };
    }

    public void NavigateTo(string tag)
    {
        if (tag == "settings")
        {
            NavView.SelectedItem = NavView.SettingsItem;
            NavigateContent(typeof(SettingsPage));
            return;
        }

        foreach (var item in NavView.MenuItems.OfType<NavigationViewItem>())
        {
            if (string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                NavView.SelectedItem = item;
                break;
            }
        }

        var pageType = tag switch
        {
            "home" => typeof(HomePage),
            "id-search" => typeof(ItemSearchPage),
            "localization" => typeof(LocalizationPage),
            "ai-translation" => typeof(AiTranslationPage),
            "p2p-host" => typeof(P2PHostPage),
            "workshop" => typeof(WorkshopPage),
            "system-optimization" => typeof(SystemOptimizationPage),
            _ => typeof(HomePage),
        };

        NavigateContent(pageType);
    }

    private void NavigateContent(Type pageType)
    {
        if (ContentFrame.CurrentSourcePageType != pageType)
        {
            ContentFrame.Navigate(pageType, null, new EntranceNavigationTransitionInfo());
        }
    }

    private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.IsSettingsSelected)
        {
            NavigateContent(typeof(SettingsPage));
            return;
        }

        if (args.SelectedItemContainer is NavigationViewItem item && item.Tag is string tag)
        {
            NavigateTo(tag);
        }
    }

    public async Task CheckForUpdateAsync(bool manual)
    {
        try
        {
            var (isNewer, latest) = await App.Updater.CheckForUpdateAsync();
            LatestVersionInfo = latest;
            IsUpdateAvailable = isNewer;
            HasCheckedUpdate = true;
            UpdateStatusChanged?.Invoke();

            if (isNewer && latest is not null)
            {
                await ShowUpdateDialogAsync(latest);
            }
            else if (manual)
            {
                await ShowMessageDialogAsync("检查更新", $"当前已是最新版本（v{App.Updater.CurrentVersion}）。");
            }
        }
        catch (Exception ex)
        {
            if (manual)
            {
                await ShowMessageDialogAsync("检查更新失败", ex.Message);
            }
        }
    }

    private async Task ShowUpdateDialogAsync(RemoteVersionInfo latest)
    {
        if (Content?.XamlRoot is null) return;

        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(new TextBlock
        {
            Text = $"当前版本：v{App.Updater.CurrentVersion}   →   最新版本：v{latest.Version}",
            Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
        });

        if (!string.IsNullOrWhiteSpace(latest.PublishedAt)
            && DateTimeOffset.TryParse(latest.PublishedAt, out var dt))
        {
            panel.Children.Add(new TextBlock
            {
                Text = $"发布时间：{dt.LocalDateTime:yyyy-MM-dd HH:mm:ss}",
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            });
        }

        var scroll = new ScrollViewer
        {
            MaxHeight = 200,
            Content = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(latest.Changelog) ? "暂无更新说明" : latest.Changelog,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
            },
        };
        panel.Children.Add(scroll);

        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = "发现新版本",
            Content = panel,
            PrimaryButtonText = "前往下载",
            CloseButtonText = "稍后",
            DefaultButton = ContentDialogButton.Primary,
        };

        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Primary)
        {
            var url = string.IsNullOrWhiteSpace(latest.ReleaseUrl) ? UpdateService.RepoUrl : latest.ReleaseUrl;
            await Launcher.LaunchUriAsync(new Uri(url));
        }
    }

    private async Task ShowMessageDialogAsync(string title, string message)
    {
        if (Content?.XamlRoot is null) return;
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = title,
            Content = message,
            CloseButtonText = "确定",
        };
        await dialog.ShowAsync();
    }
}
