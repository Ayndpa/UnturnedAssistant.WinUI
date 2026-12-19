using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using UnturnedAssistant.WinUI.Models;
using Windows.UI;

namespace UnturnedAssistant.WinUI.Pages;

public sealed partial class AiTranslationPage
{
    private static readonly SolidColorBrush PromptBarBrush = new(Color.FromArgb(255, 0, 120, 212));
    private static readonly SolidColorBrush CompletionBarBrush = new(Color.FromArgb(255, 16, 185, 129));

    // ── Multi-Profile AI API Configuration ────────────────────────────────────

    private void EnsureDefaultAiProfile()
    {
        var settings = App.Settings.Current;
        if (settings.AiProfiles.Count == 0)
        {
            var initial = new AiApiProfile
            {
                Name = "默认配置",
                ApiUrl = string.IsNullOrWhiteSpace(settings.AiApiUrl) ? "https://api.openai.com/v1" : settings.AiApiUrl,
                ApiKey = settings.AiApiKey ?? string.Empty,
                Model = string.IsNullOrWhiteSpace(settings.AiModel) ? "gpt-4o-mini" : settings.AiModel,
            };
            settings.AiProfiles.Add(initial);
            settings.ActiveAiProfileId = initial.Id;
            App.Settings.Save();
        }
        else if (string.IsNullOrEmpty(settings.ActiveAiProfileId)
            || !settings.AiProfiles.Any(p => p.Id == settings.ActiveAiProfileId))
        {
            settings.ActiveAiProfileId = settings.AiProfiles[0].Id;
            App.Settings.Save();
        }
    }

    private AiApiProfile GetActiveAiProfile()
    {
        EnsureDefaultAiProfile();
        var settings = App.Settings.Current;
        return settings.AiProfiles.FirstOrDefault(p => p.Id == settings.ActiveAiProfileId)
            ?? settings.AiProfiles[0];
    }

    private void SyncLegacySettingsFromActiveProfile(AiApiProfile active)
    {
        App.Settings.Current.ActiveAiProfileId = active.Id;
        App.Settings.Current.AiApiUrl = active.ApiUrl;
        App.Settings.Current.AiApiKey = active.ApiKey;
        App.Settings.Current.AiModel = active.Model;
        App.Settings.Save();
        UpdateActiveProfileBadges();
    }

    private void UpdateActiveProfileBadges()
    {
        var active = GetActiveAiProfile();
        SidebarActiveConfigText.Text = $"{active.Name} · {active.Model}";
        WorkspaceModelPillText.Text = $"{active.Name} ({active.Model})";
    }

    private void ReloadApiProfiles(string? selectProfileId = null)
    {
        EnsureDefaultAiProfile();
        var settings = App.Settings.Current;
        var activeId = settings.ActiveAiProfileId;

        _syncingProfileSelection = true;
        try
        {
            _profileItems.Clear();
            foreach (var p in settings.AiProfiles)
            {
                _profileItems.Add(new ApiProfileListItem(p, p.Id == activeId));
            }

            var target = !string.IsNullOrEmpty(selectProfileId)
                ? _profileItems.FirstOrDefault(i => i.Profile.Id == selectProfileId)
                : _profileItems.FirstOrDefault(i => i.IsActive);
            target ??= _profileItems.FirstOrDefault();

            ProfilesListView.SelectedItem = target;
            if (target is not null)
            {
                LoadProfileIntoEditor(target);
            }
        }
        finally
        {
            _syncingProfileSelection = false;
        }

        UpdateActiveProfileBadges();
    }

    private void LoadProfileIntoEditor(ApiProfileListItem item)
    {
        _editingProfileItem = item;
        ProfileNameTextBox.Text = item.Profile.Name;
        ApiUrlTextBox.Text = item.Profile.ApiUrl;
        ApiKeyBox.Password = item.Profile.ApiKey;
        ModelComboBox.Text = item.Profile.Model;
        ModelTestStatusText.Text = string.Empty;
    }

    private void ProfilesListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingProfileSelection) return;
        if (ProfilesListView.SelectedItem is ApiProfileListItem item)
        {
            LoadProfileIntoEditor(item);
        }
    }

    private void NewApiProfile_Click(object sender, RoutedEventArgs e)
    {
        var created = new AiApiProfile
        {
            Name = $"新配置 {App.Settings.Current.AiProfiles.Count + 1}",
            ApiUrl = "https://api.openai.com/v1",
            ApiKey = string.Empty,
            Model = "gpt-4o-mini",
        };
        App.Settings.Current.AiProfiles.Add(created);
        App.Settings.Save();
        ReloadApiProfiles(selectProfileId: created.Id);
        ShowFeedback(InfoBarSeverity.Informational, "已新建配置", "请在下方填写接口信息并点击「保存配置」。");
    }

    private void SaveApiProfile_Click(object sender, RoutedEventArgs e)
    {
        if (_editingProfileItem is null) return;
        var p = _editingProfileItem.Profile;

        p.Name = string.IsNullOrWhiteSpace(ProfileNameTextBox.Text) ? "未命名配置" : ProfileNameTextBox.Text.Trim();
        p.ApiUrl = ApiUrlTextBox.Text.Trim();
        p.ApiKey = ApiKeyBox.Password;
        p.Model = string.IsNullOrWhiteSpace(ModelComboBox.Text) ? "gpt-4o-mini" : ModelComboBox.Text.Trim();
        p.UpdatedAtUtc = DateTime.UtcNow;

        if (_editingProfileItem.IsActive)
            SyncLegacySettingsFromActiveProfile(p);
        else
            App.Settings.Save();

        _editingProfileItem.NotifyAll();
        UpdateActiveProfileBadges();
        ShowFeedback(InfoBarSeverity.Success, "配置已保存", $"接口配置「{p.Name}」已保存。");
    }

    private void SetActiveProfile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: ApiProfileListItem item }) return;
        ActivateProfile(item);
    }

    private void SetEditingProfileActive_Click(object sender, RoutedEventArgs e)
    {
        if (_editingProfileItem is null) return;
        SaveApiProfile_Click(sender, e);
        ActivateProfile(_editingProfileItem);
    }

    private void ActivateProfile(ApiProfileListItem item)
    {
        SyncLegacySettingsFromActiveProfile(item.Profile);
        foreach (var p in _profileItems)
        {
            p.IsActive = p.Profile.Id == item.Profile.Id;
        }
        ShowFeedback(InfoBarSeverity.Success, "已切换当前配置", $"翻译将使用「{item.Profile.Name}」（{item.Profile.Model}）。");
    }

    private void DuplicateProfile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: ApiProfileListItem item }) return;
        var src = item.Profile;
        var copy = new AiApiProfile
        {
            Name = $"{src.Name} - 副本",
            ApiUrl = src.ApiUrl,
            ApiKey = src.ApiKey,
            Model = src.Model,
            UpdatedAtUtc = DateTime.UtcNow,
        };
        App.Settings.Current.AiProfiles.Add(copy);
        App.Settings.Save();
        ReloadApiProfiles(selectProfileId: copy.Id);
        ShowFeedback(InfoBarSeverity.Success, "已复制配置", $"已创建「{copy.Name}」。");
    }

    private async void DeleteProfile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: ApiProfileListItem item }) return;
        if (App.Settings.Current.AiProfiles.Count <= 1)
        {
            ShowFeedback(InfoBarSeverity.Warning, "无法删除", "至少需要保留一个 AI 接口配置。");
            return;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "删除接口配置",
            Content = $"确定要删除接口配置「{item.Profile.Name}」吗？",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        var wasActive = item.IsActive;
        App.Settings.Current.AiProfiles.Remove(item.Profile);
        if (wasActive && App.Settings.Current.AiProfiles.Count > 0)
        {
            SyncLegacySettingsFromActiveProfile(App.Settings.Current.AiProfiles[0]);
        }
        else
        {
            App.Settings.Save();
        }

        ReloadApiProfiles();
        ShowFeedback(InfoBarSeverity.Informational, "已删除配置", $"已移除接口配置「{item.Profile.Name}」。");
    }

    private void ApplyApiPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string raw }) return;
        var parts = raw.Split('|');
        if (parts.Length >= 1) ApiUrlTextBox.Text = parts[0];
        if (parts.Length >= 2) ModelComboBox.Text = parts[1];
    }

    private async void FetchModels_Click(object sender, RoutedEventArgs e)
    {
        var apiUrl = ApiUrlTextBox.Text.Trim();
        if (string.IsNullOrEmpty(apiUrl)) return;

        FetchModelsButton.IsEnabled = false;
        ModelTestStatusText.Text = "正在拉取模型列表...";
        try
        {
            var models = await App.AiTranslation.FetchAvailableModelsAsync(apiUrl, ApiKeyBox.Password);
            ModelComboBox.ItemsSource = models;
            if (models.Count > 0 && !models.Contains(ModelComboBox.Text.Trim()))
            {
                ModelComboBox.SelectedItem = models[0];
            }
            ModelTestStatusText.Text = $"已获取 {models.Count} 个可用模型";
        }
        catch (Exception ex)
        {
            ModelTestStatusText.Text = $"拉取失败：{ex.Message}";
        }
        finally
        {
            FetchModelsButton.IsEnabled = true;
        }
    }

    private async void TestModel_Click(object sender, RoutedEventArgs e)
    {
        var apiUrl = ApiUrlTextBox.Text.Trim();
        var model = ModelComboBox.Text.Trim();
        if (string.IsNullOrEmpty(apiUrl) || string.IsNullOrEmpty(model)) return;

        TestModelButton.IsEnabled = false;
        ModelTestStatusText.Text = "正在测试连通性...";
        try
        {
            var result = await App.AiTranslation.TestModelAvailabilityAsync(apiUrl, ApiKeyBox.Password, model);
            ModelTestStatusText.Text = result.Ok
                ? $"✓ 连通正常（延迟 {result.LatencyMs} ms，回复：{result.ReplyPreview}）"
                : $"✗ 测试失败（{result.LatencyMs} ms）：{result.Error}";
        }
        finally
        {
            TestModelButton.IsEnabled = true;
        }
    }

    // ── Detailed Token Usage Analytics Dashboard & Charts ─────────────────────

    private void RefreshUsageAnalyticsView()
    {
        var projects = _allProjectItems.Select(i => i.Project).ToList();
        var logs = App.TranslationProjects.LoadUsageHistory();

        long totalPrompt = projects.Sum(p => p.PromptTokens);
        long totalCompletion = projects.Sum(p => p.CompletionTokens);
        long totalTokens = projects.Sum(p => p.TotalTokens);
        long totalReqs = projects.Sum(p => (long)p.ApiRequests);
        long successReqs = projects.Sum(p => (long)p.SuccessfulRequests);
        var activeProjects = projects.Count(p => p.TotalTokens > 0 || p.ApiRequests > 0);

        var avgTokensPerReq = successReqs > 0 ? totalTokens / successReqs : 0;
        var successRate = totalReqs > 0 ? successReqs * 100.0 / totalReqs : 100.0;
        var promptPct = totalTokens > 0 ? totalPrompt * 100.0 / totalTokens : 0;
        var compPct = totalTokens > 0 ? 100.0 - promptPct : 0;
        var avgLatency = logs.Count > 0 ? (long)logs.Average(l => l.LatencyMs) : 0;

        AnalyticsTotalTokensText.Text = TranslationProject.FormatTokenCount(totalTokens);
        AnalyticsAvgTokensText.Text = $"均耗 {avgTokensPerReq:N0} / 次";
        AnalyticsPromptCompText.Text = $"{TranslationProject.FormatTokenCount(totalPrompt)} / {TranslationProject.FormatTokenCount(totalCompletion)}";
        AnalyticsRatioSubText.Text = totalTokens > 0 ? $"输入占比 {promptPct:F1}%" : "暂无消耗记录";
        AnalyticsTotalReqsText.Text = $"{totalReqs:N0} 次";
        AnalyticsSuccessRateText.Text = $"成功率 {successRate:F1}%";
        AnalyticsAvgLatencyText.Text = $"{avgLatency:N0} ms";
        AnalyticsActiveProjText.Text = $"活跃项目 {activeProjects} 个";

        // Stacked Input / Output Ratio Bar
        RatioPromptCol.Width = new GridLength(totalTokens > 0 ? Math.Max(0.01, promptPct) : 1, GridUnitType.Star);
        RatioCompletionCol.Width = new GridLength(totalTokens > 0 ? Math.Max(0.01, compPct) : 1, GridUnitType.Star);
        RatioPromptLegend.Text = $"输入：{TranslationProject.FormatTokenCount(totalPrompt)} ({promptPct:F1}%)";
        RatioCompletionLegend.Text = $"输出：{TranslationProject.FormatTokenCount(totalCompletion)} ({compPct:F1}%)";

        RenderDailyTrendChart(logs);
        RenderProjectRankingChart(projects, totalTokens);
        RenderModelBreakdown(logs);
        RenderRecentLogs(logs);
    }

    private void RenderDailyTrendChart(List<AiUsageLogEntry> logs)
    {
        DailyChartGrid.Children.Clear();
        DailyChartGrid.ColumnDefinitions.Clear();

        var today = DateTime.Now.Date;
        var days = Enumerable.Range(0, 7).Select(offset => today.AddDays(offset - 6)).ToList();

        var byDay = days.Select(d =>
        {
            var dayLogs = logs.Where(l => l.TimestampUtc.ToLocalTime().Date == d).ToList();
            return (
                Date: d,
                Prompt: dayLogs.Sum(l => (long)l.PromptTokens),
                Completion: dayLogs.Sum(l => (long)l.CompletionTokens),
                Total: dayLogs.Sum(l => (long)l.TotalTokens),
                Count: dayLogs.Count
            );
        }).ToList();

        var maxTotal = Math.Max(1L, byDay.Max(x => x.Total));
        const double maxBarHeight = 128.0;
        var secondaryBrush = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
        var subtleBrush = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"];

        for (var i = 0; i < byDay.Count; i++)
        {
            DailyChartGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var d = byDay[i];

            var colGrid = new Grid { RowSpacing = 6 };
            colGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            colGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            colGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var topLabel = new TextBlock
            {
                Text = d.Total > 0 ? TranslationProject.FormatTokenCount(d.Total) : "0",
                FontFamily = new FontFamily("Consolas"),
                FontSize = 11,
                Foreground = secondaryBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            Grid.SetRow(topLabel, 0);
            colGrid.Children.Add(topLabel);

            var barHost = new Grid { VerticalAlignment = VerticalAlignment.Bottom, Height = maxBarHeight };
            if (d.Total > 0)
            {
                var totalH = Math.Max(8.0, (double)d.Total / maxTotal * maxBarHeight);
                var compH = totalH * ((double)d.Completion / d.Total);
                var promptH = Math.Max(2.0, totalH - compH);

                var stack = new StackPanel
                {
                    Width = 32,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    HorizontalAlignment = HorizontalAlignment.Center,
                };
                if (compH >= 1.5)
                {
                    stack.Children.Add(new Border
                    {
                        Height = compH,
                        Background = CompletionBarBrush,
                        CornerRadius = new CornerRadius(4, 4, 0, 0),
                    });
                }
                stack.Children.Add(new Border
                {
                    Height = promptH,
                    Background = PromptBarBrush,
                    CornerRadius = compH >= 1.5 ? new CornerRadius(0, 0, 4, 4) : new CornerRadius(4),
                });
                barHost.Children.Add(stack);
            }
            else
            {
                barHost.Children.Add(new Border
                {
                    Width = 32,
                    Height = 4,
                    CornerRadius = new CornerRadius(2),
                    Background = subtleBrush,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    HorizontalAlignment = HorizontalAlignment.Center,
                });
            }

            ToolTipService.SetToolTip(
                barHost,
                $"{d.Date:yyyy-MM-dd}\n总计：{d.Total:N0} tokens\n输入：{d.Prompt:N0} · 输出：{d.Completion:N0}\n调用：{d.Count} 次");
            Grid.SetRow(barHost, 1);
            colGrid.Children.Add(barHost);

            var dateLabel = new TextBlock
            {
                Text = d.Date == today ? "今天" : d.Date.ToString("MM/dd"),
                FontSize = 11,
                Foreground = secondaryBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            Grid.SetRow(dateLabel, 2);
            colGrid.Children.Add(dateLabel);

            Grid.SetColumn(colGrid, i);
            DailyChartGrid.Children.Add(colGrid);
        }
    }

    private void RenderProjectRankingChart(List<TranslationProject> projects, long totalTokens)
    {
        ProjectRankingPanel.Children.Clear();
        var secondaryBrush = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
        var ranked = projects.Where(p => p.TotalTokens > 0).OrderByDescending(p => p.TotalTokens).Take(6).ToList();

        if (ranked.Count == 0)
        {
            ProjectRankingPanel.Children.Add(new TextBlock
            {
                Text = "暂无项目 Token 消耗记录。",
                Foreground = secondaryBrush,
                FontSize = 12,
            });
            return;
        }

        var maxProj = Math.Max(1L, ranked[0].TotalTokens);
        foreach (var p in ranked)
        {
            var share = totalTokens > 0 ? p.TotalTokens * 100.0 / totalTokens : 0;
            var row = new StackPanel { Spacing = 4 };

            var header = new Grid();
            header.Children.Add(new TextBlock
            {
                Text = p.Name,
                FontSize = 13,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            header.Children.Add(new TextBlock
            {
                Text = $"{TranslationProject.FormatTokenCount(p.TotalTokens)} ({share:F0}%)",
                FontFamily = new FontFamily("Consolas"),
                FontSize = 12,
                Foreground = secondaryBrush,
                HorizontalAlignment = HorizontalAlignment.Right,
            });
            row.Children.Add(header);

            row.Children.Add(new ProgressBar
            {
                Minimum = 0,
                Maximum = maxProj,
                Value = p.TotalTokens,
            });

            ProjectRankingPanel.Children.Add(row);
        }
    }

    private void RenderModelBreakdown(List<AiUsageLogEntry> logs)
    {
        ModelBreakdownPanel.Children.Clear();
        var secondaryBrush = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];

        var groups = logs
            .Where(l => !string.IsNullOrWhiteSpace(l.Model))
            .GroupBy(l => l.Model, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Model: g.Key, Tokens: g.Sum(x => (long)x.TotalTokens), Calls: g.Count()))
            .OrderByDescending(x => x.Tokens)
            .Take(5)
            .ToList();

        if (groups.Count == 0)
        {
            ModelBreakdownPanel.Children.Add(new TextBlock
            {
                Text = "暂无按模型统计的调用记录。",
                Foreground = secondaryBrush,
                FontSize = 12,
            });
            return;
        }

        foreach (var g in groups)
        {
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var nameBlock = new TextBlock
            {
                Text = g.Model,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 12,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            Grid.SetColumn(nameBlock, 0);
            row.Children.Add(nameBlock);

            var statsBlock = new TextBlock
            {
                Text = $"{TranslationProject.FormatTokenCount(g.Tokens)} · {g.Calls} 次",
                FontFamily = new FontFamily("Consolas"),
                FontSize = 12,
                Foreground = secondaryBrush,
            };
            Grid.SetColumn(statsBlock, 1);
            row.Children.Add(statsBlock);

            ModelBreakdownPanel.Children.Add(row);
        }
    }

    private void RenderRecentLogs(List<AiUsageLogEntry> logs)
    {
        RecentLogsPanel.Children.Clear();
        var secondaryBrush = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
        var subtleBrush = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"];

        var recent = logs.OrderByDescending(l => l.TimestampUtc).Take(12).ToList();
        if (recent.Count == 0)
        {
            RecentLogsPanel.Children.Add(new TextBlock
            {
                Text = "尚未产生 AI 翻译调用记录。",
                Foreground = secondaryBrush,
                FontSize = 12,
            });
            return;
        }

        foreach (var log in recent)
        {
            var row = new Grid { ColumnSpacing = 12, Padding = new Thickness(10, 6, 10, 6) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var timeText = new TextBlock
            {
                Text = log.TimestampUtc.ToLocalTime().ToString("MM-dd HH:mm:ss"),
                FontFamily = new FontFamily("Consolas"),
                FontSize = 11,
                Foreground = secondaryBrush,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(timeText, 0);
            row.Children.Add(timeText);

            var infoText = new TextBlock
            {
                Text = $"{log.ProjectName} · {log.Model}",
                FontSize = 12,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(infoText, 1);
            row.Children.Add(infoText);

            var tokenText = new TextBlock
            {
                Text = log.Success
                    ? $"{log.TotalTokens:N0} tokens ({log.LatencyMs} ms)"
                    : $"失败 ({log.LatencyMs} ms)",
                FontFamily = new FontFamily("Consolas"),
                FontSize = 11,
                Foreground = secondaryBrush,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(tokenText, 2);
            row.Children.Add(tokenText);

            var badge = new Border
            {
                Background = subtleBrush,
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 2, 6, 2),
                Child = new TextBlock
                {
                    Text = log.Success ? "成功" : "失败",
                    FontSize = 11,
                },
            };
            Grid.SetColumn(badge, 3);
            row.Children.Add(badge);

            RecentLogsPanel.Children.Add(new Border
            {
                Background = subtleBrush,
                CornerRadius = new CornerRadius(6),
                Child = row,
            });
        }
    }

    private async void ClearUsageHistory_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "清空 AI 用量统计",
            Content = "确定要清空全部历史调用明细及各项目的 Token 统计计数吗？（不会影响已完成的翻译进度与文件）",
            PrimaryButtonText = "确认清空",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        App.TranslationProjects.ClearUsageHistory(_allProjectItems.Select(i => i.Project));
        foreach (var item in _allProjectItems) item.Refresh();
        UpdateGlobalUsageSummary();
        UpdateStats();
        RefreshUsageAnalyticsView();
        ShowFeedback(InfoBarSeverity.Informational, "已清空统计", "全部 AI Token 用量与调用日志已重置。");
    }
}
