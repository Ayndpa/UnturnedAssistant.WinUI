using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using UnturnedAssistant.WinUI.Helpers;
using UnturnedAssistant.WinUI.Services;
using Windows.System;

namespace UnturnedAssistant.WinUI.Pages;

public sealed partial class SettingsPage : Page
{
    private bool _initializing = true;

    public SettingsPage()
    {
        InitializeComponent();

        VersionBadgeText.Text = $"v{App.Updater.CurrentVersion}";
        GamePathTextBox.Text = App.Settings.Current.GamePath;

        ThemeRadioButtons.SelectedIndex = App.Settings.Current.ThemeMode switch
        {
            "light" => 0,
            "dark" => 1,
            _ => 2,
        };

        _initializing = false;
        RunPathVerification(GamePathTextBox.Text);
    }

    private void ThemeRadioButtons_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        if (ThemeRadioButtons.SelectedItem is RadioButton rb && rb.Tag is string mode)
        {
            App.Settings.Current.ThemeMode = mode;
            App.Settings.Save();
            App.MainWindowInstance?.ApplyTheme(mode);
        }
    }

    private void GamePathTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_initializing) return;
        App.Settings.Current.GamePath = GamePathTextBox.Text.Trim();
        App.Settings.Save();
        RunPathVerification(GamePathTextBox.Text.Trim());
    }

    private async void BrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        var picked = await PickerHelper.PickFolderAsync();
        if (!string.IsNullOrWhiteSpace(picked))
        {
            GamePathTextBox.Text = picked;
        }
    }

    private void VerifyPath_Click(object sender, RoutedEventArgs e)
    {
        RunPathVerification(GamePathTextBox.Text.Trim());
    }

    private void RunPathVerification(string path)
    {
        var (ok, msg) = App.ItemIndex.VerifyUnturnedPath(path);
        PathVerifyInfoBar.Severity = ok ? InfoBarSeverity.Success : InfoBarSeverity.Warning;
        PathVerifyInfoBar.Title = ok ? "路径有效" : "路径提示";
        PathVerifyInfoBar.Message = msg;
        PathVerifyInfoBar.IsOpen = true;
    }

    private async void CheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (App.MainWindowInstance is not null)
        {
            await App.MainWindowInstance.CheckForUpdateAsync(manual: true);
        }
    }

    private async void OpenRepo_Click(object sender, RoutedEventArgs e)
    {
        await Launcher.LaunchUriAsync(new Uri(UpdateService.RepoUrl));
    }

    private async void OpenIssues_Click(object sender, RoutedEventArgs e)
    {
        await Launcher.LaunchUriAsync(new Uri($"{UpdateService.RepoUrl}/issues"));
    }
}
