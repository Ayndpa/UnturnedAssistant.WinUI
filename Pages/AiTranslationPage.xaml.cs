using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using UnturnedAssistant.WinUI.Helpers;
using UnturnedAssistant.WinUI.Models;
using UnturnedAssistant.WinUI.Services;

namespace UnturnedAssistant.WinUI.Pages;

public sealed class ProjectListItem : INotifyPropertyChanged
{
    public TranslationProject Project { get; }
    public string Name => Project.Name;
    public string ProgressLabel => Project.ProgressLabel;
    public double ProgressPercent => Project.ProgressPercent;
    public string TokensLabel => Project.TokensBadge;
    public string UpdatedLabel => Project.UpdatedLabel;

    public event PropertyChangedEventHandler? PropertyChanged;

    public ProjectListItem(TranslationProject project) => Project = project;

    public void Refresh()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ProgressLabel)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ProgressPercent)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TokensLabel)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(UpdatedLabel)));
    }
}

public sealed class ApiProfileListItem : INotifyPropertyChanged
{
    public AiApiProfile Profile { get; }
    public string Name => Profile.Name;

    public string Subtitle
    {
        get
        {
            var host = Profile.ApiUrl;
            if (Uri.TryCreate(Profile.ApiUrl, UriKind.Absolute, out var uri))
                host = uri.Host;
            var keyMask = string.IsNullOrWhiteSpace(Profile.ApiKey) ? "未填 Key" : "已配置 Key";
            return $"{Profile.Model} · {host} · {keyMask}";
        }
    }

    private bool _isActive;
    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive != value)
            {
                _isActive = value;
                NotifyAll();
            }
        }
    }

    public Visibility ActiveBadgeVisibility => _isActive ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SetActiveVisibility => _isActive ? Visibility.Collapsed : Visibility.Visible;

    public event PropertyChangedEventHandler? PropertyChanged;

    public ApiProfileListItem(AiApiProfile profile, bool isActive)
    {
        Profile = profile;
        _isActive = isActive;
    }

    public void NotifyAll()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Subtitle)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsActive)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ActiveBadgeVisibility)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SetActiveVisibility)));
    }
}

public sealed class AiTranslationRow : INotifyPropertyChanged
{
    public TranslationProjectEntry Entry { get; }
    public string FullDirPath { get; }
    public string DirName => Entry.DirName;

    public string Summary
    {
        get
        {
            var parts = new List<string> { $"{Entry.Fields.Count} 个字段" };
            if (!string.IsNullOrEmpty(Entry.RelativeDir))
                parts.Add(Entry.RelativeDir);
            if (Entry.LastTotalTokens > 0)
                parts.Add($"{Entry.LastTotalTokens:N0} tokens");
            return string.Join(" · ", parts);
        }
    }

    private bool _isTranslating;
    public bool IsTranslating
    {
        get => _isTranslating;
        set
        {
            _isTranslating = value;
            NotifyStatusChanged();
        }
    }

    public string Status
    {
        get => _isTranslating ? "translating" : Entry.Status;
        set
        {
            Entry.Status = value;
            _isTranslating = false;
            NotifyStatusChanged();
        }
    }

    public string? Error
    {
        get => Entry.Error;
        set
        {
            Entry.Error = value;
            NotifyStatusChanged();
        }
    }

    public string StatusText => Status switch
    {
        "translating" => "翻译中...",
        "done" => "已完成",
        "error" => $"失败: {Error}",
        _ => "待翻译",
    };

    public string TranslateButtonText => Status == "done" ? "重译" : "翻译";

    public Visibility RestoreVisibility => Status == "done" ? Visibility.Visible : Visibility.Collapsed;

    public event PropertyChangedEventHandler? PropertyChanged;

    public AiTranslationRow(TranslationProject project, TranslationProjectEntry entry)
    {
        Entry = entry;
        FullDirPath = TranslationProjectService.GetEntryDirectory(project, entry);
    }

    private void NotifyStatusChanged()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Status)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusText)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Summary)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TranslateButtonText)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RestoreVisibility)));
    }
}

public sealed partial class AiTranslationPage : Page
{
    private enum WorkbenchView { Project, UsageAnalytics, ApiConfig }

    private readonly List<ProjectListItem> _allProjectItems = [];
    private readonly ObservableCollection<ProjectListItem> _visibleProjectItems = [];
    private readonly List<AiTranslationRow> _allRows = [];
    private readonly ObservableCollection<AiTranslationRow> _visibleRows = [];
    private readonly ObservableCollection<ApiProfileListItem> _profileItems = [];

    private ProjectListItem? _activeProjectItem;
    private TranslationProject? ActiveProject => _activeProjectItem?.Project;
    private ApiProfileListItem? _editingProfileItem;
    private WorkbenchView _currentView = WorkbenchView.Project;

    private string _projectFilter = "all";
    private string _statusFilter = "all";
    private CancellationTokenSource? _batchCts;
    private bool _initializing = true;
    private bool _syncingProjectSelection;
    private bool _syncingProfileSelection;

    public AiTranslationPage()
    {
        InitializeComponent();

        ProjectsListView.ItemsSource = _visibleProjectItems;
        EntriesListView.ItemsSource = _visibleRows;
        ProfilesListView.ItemsSource = _profileItems;

        EnsureDefaultAiProfile();
        ReloadApiProfiles();
        _initializing = false;

        Loaded += (_, _) =>
        {
            ReloadProjects(selectProjectId: ActiveProject?.Id);
            if (_currentView == WorkbenchView.UsageAnalytics)
                RefreshUsageAnalyticsView();
        };
    }

    // ── Sidebar View Switching ────────────────────────────────────────────────

    private void SwitchRightView(WorkbenchView view)
    {
        _currentView = view;
        FeedbackInfoBar.IsOpen = false;

        var selectedBrush = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"];
        var transparentBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);

        SidebarUsageButton.Background = view == WorkbenchView.UsageAnalytics ? selectedBrush : transparentBrush;
        SidebarConfigButton.Background = view == WorkbenchView.ApiConfig ? selectedBrush : transparentBrush;

        if (view != WorkbenchView.Project)
        {
            _syncingProjectSelection = true;
            ProjectsListView.SelectedItem = null;
            _syncingProjectSelection = false;
        }

        UsageAnalyticsScroll.Visibility = view == WorkbenchView.UsageAnalytics ? Visibility.Visible : Visibility.Collapsed;
        ApiConfigScroll.Visibility = view == WorkbenchView.ApiConfig ? Visibility.Visible : Visibility.Collapsed;

        if (view == WorkbenchView.Project)
        {
            var hasProject = ActiveProject is not null;
            WorkspaceGrid.Visibility = hasProject ? Visibility.Visible : Visibility.Collapsed;
            NoProjectSelectedPanel.Visibility = hasProject ? Visibility.Collapsed : Visibility.Visible;
        }
        else
        {
            WorkspaceGrid.Visibility = Visibility.Collapsed;
            NoProjectSelectedPanel.Visibility = Visibility.Collapsed;
        }

        if (view == WorkbenchView.UsageAnalytics)
        {
            RefreshUsageAnalyticsView();
        }
        else if (view == WorkbenchView.ApiConfig)
        {
            ReloadApiProfiles(_editingProfileItem?.Profile.Id);
        }
    }

    private void OpenUsageAnalyticsView_Click(object sender, RoutedEventArgs e) =>
        SwitchRightView(WorkbenchView.UsageAnalytics);

    private void OpenApiConfigView_Click(object sender, RoutedEventArgs e) =>
        SwitchRightView(WorkbenchView.ApiConfig);

    // ── Project Sidebar & Filtering ───────────────────────────────────────────

    private void ReloadProjects(string? selectProjectId = null)
    {
        var projects = App.TranslationProjects.LoadAllProjects();
        _allProjectItems.Clear();
        foreach (var p in projects)
        {
            _allProjectItems.Add(new ProjectListItem(p));
        }

        UpdateGlobalUsageSummary();
        ApplyProjectFilter(selectProjectId);
    }

    private void ApplyProjectFilter(string? preferredProjectId = null)
    {
        var query = ProjectSearchBox.Text.Trim();
        var targetId = preferredProjectId ?? ActiveProject?.Id;

        _syncingProjectSelection = true;
        try
        {
            _visibleProjectItems.Clear();
            foreach (var item in _allProjectItems)
            {
                var p = item.Project;
                if (_projectFilter == "active" && p.IsCompleted) continue;
                if (_projectFilter == "completed" && !p.IsCompleted) continue;

                if (!string.IsNullOrEmpty(query)
                    && !p.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                    && !p.SourceDir.Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                _visibleProjectItems.Add(item);
            }

            ProjectCountText.Text = _visibleProjectItems.Count == _allProjectItems.Count
                ? $"{_allProjectItems.Count} 个项目"
                : $"{_visibleProjectItems.Count} / {_allProjectItems.Count} 个项目";

            EmptyProjectListHint.Visibility = _visibleProjectItems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            EmptyProjectListText.Text = _allProjectItems.Count == 0
                ? "点击右上角「新建」创建首个翻译项目"
                : "没有匹配当前搜索条件的项目";

            var selected = !string.IsNullOrEmpty(targetId)
                ? _visibleProjectItems.FirstOrDefault(i => i.Project.Id == targetId)
                : null;
            selected ??= _visibleProjectItems.FirstOrDefault();

            if (_currentView == WorkbenchView.Project)
            {
                ProjectsListView.SelectedItem = selected;
                if (selected is not null)
                {
                    LoadActiveProject(selected);
                }
                else if (_allProjectItems.Count == 0)
                {
                    _activeProjectItem = null;
                    _allRows.Clear();
                    _visibleRows.Clear();
                    SwitchRightView(WorkbenchView.Project);
                }
            }
            else if (selected is not null)
            {
                _activeProjectItem = selected;
            }
        }
        finally
        {
            _syncingProjectSelection = false;
        }
    }

    private void ProjectSearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (_initializing) return;
        ApplyProjectFilter();
    }

    private void ProjectFilterBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_initializing) return;
        if (sender.SelectedItem?.Tag is string tag)
        {
            _projectFilter = tag;
            ApplyProjectFilter();
        }
    }

    private void ProjectsListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingProjectSelection) return;
        if (ProjectsListView.SelectedItem is ProjectListItem item)
        {
            LoadActiveProject(item);
            SwitchRightView(WorkbenchView.Project);
        }
    }

    private void LoadActiveProject(ProjectListItem projectItem)
    {
        _activeProjectItem = projectItem;
        var project = projectItem.Project;

        ActiveProjectTitleText.Text = project.Name;
        ActiveProjectPathText.Text = project.SourceDir;

        _allRows.Clear();
        foreach (var entry in project.Entries)
        {
            _allRows.Add(new AiTranslationRow(project, entry));
        }

        ApplyEntryFilter();
        UpdateStats();
        if (_currentView == WorkbenchView.Project)
        {
            WorkspaceGrid.Visibility = Visibility.Visible;
            NoProjectSelectedPanel.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdateGlobalUsageSummary()
    {
        long totalTokens = 0;
        long totalReqs = 0;
        foreach (var item in _allProjectItems)
        {
            totalTokens += item.Project.TotalTokens;
            totalReqs += item.Project.ApiRequests;
        }

        SidebarGlobalTokensText.Text = TranslationProject.FormatTokenCount(totalTokens);
        SidebarGlobalRequestsText.Text = $"{totalReqs:N0} 次调用";
    }

    // ── Project CRUD, Rescan, Restore & Export ────────────────────────────────

    private async void NewProject_Click(object sender, RoutedEventArgs e)
    {
        var pickedDir = await PickerHelper.PickFolderAsync();
        if (string.IsNullOrWhiteSpace(pickedDir)) return;

        var defaultName = Path.GetFileName(pickedDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(defaultName)) defaultName = "未命名项目";

        var nameBox = new TextBox
        {
            Header = "项目名称",
            Text = defaultName,
            PlaceholderText = "输入便于识别的 Mod 名称",
        };
        var pathText = new TextBlock
        {
            Text = $"目标目录：{pickedDir}",
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            TextWrapping = TextWrapping.Wrap,
        };
        var dialogPanel = new StackPanel { Spacing = 10 };
        dialogPanel.Children.Add(nameBox);
        dialogPanel.Children.Add(pathText);

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "新建翻译项目",
            Content = dialogPanel,
            PrimaryButtonText = "创建并扫描",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        NewProjectButton.IsEnabled = false;
        FeedbackInfoBar.IsOpen = false;
        try
        {
            var project = await App.TranslationProjects.CreateProjectAsync(nameBox.Text, pickedDir);
            ProjectSearchBox.Text = string.Empty;
            _currentView = WorkbenchView.Project;
            ReloadProjects(selectProjectId: project.Id);
            SwitchRightView(WorkbenchView.Project);

            if (project.Entries.Count == 0)
            {
                ShowFeedback(InfoBarSeverity.Informational, "项目已创建", "该目录下所有条目均已有中文翻译，无需处理。");
            }
            else
            {
                ShowFeedback(InfoBarSeverity.Success, "项目已创建", $"扫描到 {project.Entries.Count} 个待翻译条目，进度与 AI 用量将自动保存。");
            }
        }
        catch (Exception ex)
        {
            ShowFeedback(InfoBarSeverity.Error, "创建项目失败", ex.Message);
        }
        finally
        {
            NewProjectButton.IsEnabled = true;
        }
    }

    private async void RescanProject_Click(object sender, RoutedEventArgs e)
    {
        if (ActiveProject is null) return;
        RescanProjectButton.IsEnabled = false;
        try
        {
            var added = await App.TranslationProjects.RescanProjectAsync(ActiveProject);
            ReloadProjects(selectProjectId: ActiveProject.Id);
            ShowFeedback(
                InfoBarSeverity.Informational,
                "重新扫描完成",
                added > 0 ? $"新增 {added} 个待翻译条目，原有进度已完整保留。" : "未发现新的缺失翻译条目。");
        }
        catch (Exception ex)
        {
            ShowFeedback(InfoBarSeverity.Error, "扫描失败", ex.Message);
        }
        finally
        {
            RescanProjectButton.IsEnabled = true;
        }
    }

    private async void ExportZip_Click(object sender, RoutedEventArgs e)
    {
        if (ActiveProject is null) return;
        if (ActiveProject.DoneCount == 0)
        {
            ShowFeedback(InfoBarSeverity.Warning, "无可导出内容", "当前项目尚未有已完成的翻译条目。");
            return;
        }

        var safeName = string.Join("_", ActiveProject.Name.Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries));
        if (string.IsNullOrWhiteSpace(safeName)) safeName = "Unturned_Localization";

        var zipPath = await PickerHelper.PickSaveZipFileAsync($"{safeName}_汉化包");
        if (string.IsNullOrWhiteSpace(zipPath)) return;

        ExportZipButton.IsEnabled = false;
        try
        {
            var count = await App.TranslationProjects.ExportProjectToZipAsync(ActiveProject, zipPath);
            ShowFeedback(InfoBarSeverity.Success, "汉化包导出成功", $"已打包 {count} 个 Schinese.dat 文件至：{zipPath}");
        }
        catch (Exception ex)
        {
            ShowFeedback(InfoBarSeverity.Error, "导出失败", ex.Message);
        }
        finally
        {
            ExportZipButton.IsEnabled = ActiveProject.DoneCount > 0;
        }
    }

    private async void RestoreAll_Click(object sender, RoutedEventArgs e)
    {
        if (ActiveProject is null || ActiveProject.DoneCount == 0) return;

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "还原全部翻译",
            Content = $"将删除或恢复本项目「{ActiveProject.Name}」已写入的 {ActiveProject.DoneCount} 个 Schinese.dat 文件，并将条目状态重置为待翻译。确定继续吗？",
            PrimaryButtonText = "确认还原",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        try
        {
            var restored = App.TranslationProjects.RestoreProject(ActiveProject);
            ReloadProjects(selectProjectId: ActiveProject.Id);
            ShowFeedback(InfoBarSeverity.Success, "还原完成", $"已还原 {restored} 个条目的汉化文件。");
        }
        catch (Exception ex)
        {
            ShowFeedback(InfoBarSeverity.Error, "还原失败", ex.Message);
        }
    }

    private async void DeleteProject_Click(object sender, RoutedEventArgs e)
    {
        if (ActiveProject is null) return;

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "删除项目记录",
            Content = $"确定要从历史记录中移除项目「{ActiveProject.Name}」吗？（不会删除已写入游戏目录的汉化文件；如需撤销文件请先点击「还原全部」。）",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        App.TranslationProjects.DeleteProject(ActiveProject.Id);
        ReloadProjects();
        ShowFeedback(InfoBarSeverity.Informational, "已删除项目", "项目记录已移除。");
    }

    private void OpenProjectFolder_Click(object sender, RoutedEventArgs e)
    {
        if (ActiveProject is null || !Directory.Exists(ActiveProject.SourceDir)) return;
        try
        {
            Process.Start(new ProcessStartInfo { FileName = ActiveProject.SourceDir, UseShellExecute = true });
        }
        catch { }
    }

    // ── Translation, Usage Tracking & Single Restore ──────────────────────────

    private async Task TranslateRowAsync(AiTranslationRow row, bool forceRetranslate, CancellationToken ct)
    {
        if (ActiveProject is null) return;
        if (!forceRetranslate && row.Status == "done") return;

        var profile = GetActiveAiProfile();
        var project = ActiveProject;
        row.IsTranslating = true;
        row.Error = null;
        var sw = Stopwatch.StartNew();
        try
        {
            App.TranslationProjects.CaptureBackupIfNeeded(project, row.Entry);

            var item = new MissingTranslationItem
            {
                DirPath = row.FullDirPath,
                DirName = row.DirName,
                Fields = row.Entry.Fields,
            };

            project.ApiRequests++;
            var res = await App.AiTranslation.TranslateAndWriteSchineseAsync(
                item,
                profile.ApiUrl,
                profile.ApiKey,
                profile.Model,
                ct);
            sw.Stop();

            project.SuccessfulRequests++;
            project.PromptTokens += res.PromptTokens;
            project.CompletionTokens += res.CompletionTokens;
            project.TotalTokens += res.TotalTokens;

            row.Entry.LastPromptTokens = res.PromptTokens;
            row.Entry.LastCompletionTokens = res.CompletionTokens;
            row.Entry.LastTotalTokens = res.TotalTokens;
            row.Entry.TranslatedContent = res.TranslatedContent;
            row.Entry.TranslatedAtUtc = DateTime.UtcNow;
            row.Status = "done";

            App.TranslationProjects.SaveProject(project);
            App.TranslationProjects.AppendUsageLog(new AiUsageLogEntry
            {
                TimestampUtc = DateTime.UtcNow,
                ProjectId = project.Id,
                ProjectName = project.Name,
                Model = profile.Model,
                PromptTokens = res.PromptTokens,
                CompletionTokens = res.CompletionTokens,
                TotalTokens = res.TotalTokens,
                LatencyMs = res.LatencyMs > 0 ? res.LatencyMs : sw.ElapsedMilliseconds,
                Success = true,
            });
        }
        catch (OperationCanceledException)
        {
            row.IsTranslating = false;
            throw;
        }
        catch (Exception ex)
        {
            sw.Stop();
            project.FailedRequests++;
            row.Error = ex.Message;
            row.Status = "error";
            App.TranslationProjects.SaveProject(project);
            App.TranslationProjects.AppendUsageLog(new AiUsageLogEntry
            {
                TimestampUtc = DateTime.UtcNow,
                ProjectId = project.Id,
                ProjectName = project.Name,
                Model = profile.Model,
                LatencyMs = sw.ElapsedMilliseconds,
                Success = false,
            });
        }
        finally
        {
            _activeProjectItem?.Refresh();
            UpdateStats();
            UpdateGlobalUsageSummary();
            if (_statusFilter != "all")
            {
                ApplyEntryFilter();
            }
        }
    }

    private bool EnsureActiveProfileReady()
    {
        var profile = GetActiveAiProfile();
        if (string.IsNullOrWhiteSpace(profile.ApiUrl) || string.IsNullOrWhiteSpace(profile.Model))
        {
            ShowFeedback(InfoBarSeverity.Warning, "接口配置不完整", "请先在左下角「AI 接口配置」中填写 API 地址与模型名称。");
            return false;
        }
        if (string.IsNullOrWhiteSpace(profile.ApiKey) && !profile.ApiUrl.Contains("localhost", StringComparison.OrdinalIgnoreCase) && !profile.ApiUrl.Contains("127.0.0.1", StringComparison.OrdinalIgnoreCase))
        {
            ShowFeedback(InfoBarSeverity.Warning, "缺少 API Key", $"当前配置「{profile.Name}」未填写 API Key，请前往左下角「AI 接口配置」完善。");
            return false;
        }
        return true;
    }

    private async void TranslateSingle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: AiTranslationRow row }) return;
        if (!EnsureActiveProfileReady()) return;
        await TranslateRowAsync(row, forceRetranslate: true, CancellationToken.None);
    }

    private void RestoreSingle_Click(object sender, RoutedEventArgs e)
    {
        if (ActiveProject is null || sender is not FrameworkElement { Tag: AiTranslationRow row }) return;
        try
        {
            App.TranslationProjects.RestoreEntry(ActiveProject, row.Entry);
            row.Status = "pending";
            _activeProjectItem?.Refresh();
            UpdateStats();
            if (_statusFilter != "all")
            {
                ApplyEntryFilter();
            }
            ShowFeedback(InfoBarSeverity.Success, "已还原", $"已还原「{row.DirName}」的汉化文件。");
        }
        catch (Exception ex)
        {
            ShowFeedback(InfoBarSeverity.Error, "还原失败", ex.Message);
        }
    }

    private async void BatchTranslate_Click(object sender, RoutedEventArgs e)
    {
        if (ActiveProject is null || !EnsureActiveProfileReady()) return;

        _batchCts = new CancellationTokenSource();
        BatchTranslateButton.IsEnabled = false;
        CancelBatchButton.Visibility = Visibility.Visible;
        FeedbackInfoBar.IsOpen = false;

        try
        {
            foreach (var row in _allRows.Where(r => r.Status is "pending" or "error").ToList())
            {
                if (_batchCts.IsCancellationRequested) break;
                await TranslateRowAsync(row, forceRetranslate: false, _batchCts.Token);
            }

            var done = _allRows.Count(r => r.Status == "done");
            var err = _allRows.Count(r => r.Status == "error");
            ShowFeedback(
                err > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success,
                "批量翻译完成",
                $"已完成 {done} 条，失败 {err} 条。项目进度与 Token 用量已自动保存。");
        }
        catch (OperationCanceledException)
        {
            ShowFeedback(InfoBarSeverity.Informational, "已暂停", "批量翻译已停止，已完成进度已自动保存，随时可继续。");
        }
        finally
        {
            BatchTranslateButton.IsEnabled = true;
            CancelBatchButton.Visibility = Visibility.Collapsed;
            _batchCts?.Dispose();
            _batchCts = null;
        }
    }

    private void CancelBatch_Click(object sender, RoutedEventArgs e) => _batchCts?.Cancel();

    // ── Entry Filtering & KPI Stats ───────────────────────────────────────────

    private void EntrySearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (_initializing) return;
        ApplyEntryFilter();
    }

    private void StatusFilterBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_initializing) return;
        if (sender.SelectedItem?.Tag is string tag)
        {
            _statusFilter = tag;
            ApplyEntryFilter();
        }
    }

    private void ApplyEntryFilter()
    {
        var query = EntrySearchBox.Text.Trim();
        _visibleRows.Clear();

        foreach (var row in _allRows)
        {
            if (_statusFilter != "all" && row.Status != _statusFilter) continue;

            if (!string.IsNullOrEmpty(query))
            {
                var matches = row.DirName.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || row.Entry.RelativeDir.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || row.Entry.Fields.Any(f => f.Value.Contains(query, StringComparison.OrdinalIgnoreCase));
                if (!matches) continue;
            }

            _visibleRows.Add(row);
        }

        EmptyEntriesHint.Visibility = _allRows.Count > 0 && _visibleRows.Count == 0
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void UpdateStats()
    {
        var project = ActiveProject;
        var total = _allRows.Count;
        var done = _allRows.Count(r => r.Status == "done");
        var err = _allRows.Count(r => r.Status == "error");
        var pending = total - done - err;
        var pct = total > 0 ? done * 100.0 / total : 0;

        KpiProgressMainText.Text = $"{done} / {total}";
        KpiProgressPercentText.Text = $"{(int)Math.Round(pct)}%";
        BatchProgressBar.Value = pct;
        KpiProgressSubText.Text = $"待处理 {pending} · 失败 {err}";

        if (project is not null)
        {
            KpiTokensMainText.Text = TranslationProject.FormatTokenCount(project.TotalTokens);
            KpiTokensSubText.Text = $"输入 {TranslationProject.FormatTokenCount(project.PromptTokens)} · 输出 {TranslationProject.FormatTokenCount(project.CompletionTokens)}";
            KpiRequestsMainText.Text = $"{project.ApiRequests:N0} 次";
            KpiRequestsSubText.Text = $"成功 {project.SuccessfulRequests:N0} · 失败 {project.FailedRequests:N0}";
        }

        BatchTranslateButtonText.Text = done > 0 && pending + err > 0 ? "继续批量翻译" : "一键批量翻译";
        ExportZipButton.IsEnabled = done > 0;
        RestoreAllButton.IsEnabled = done > 0;
    }

    private void ShowFeedback(InfoBarSeverity severity, string title, string message)
    {
        FeedbackInfoBar.Severity = severity;
        FeedbackInfoBar.Title = title;
        FeedbackInfoBar.Message = message;
        FeedbackInfoBar.IsOpen = true;
    }
}
