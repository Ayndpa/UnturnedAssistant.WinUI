using System.Collections.ObjectModel;
using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using UnturnedAssistant.WinUI.Helpers;
using UnturnedAssistant.WinUI.Models;

namespace UnturnedAssistant.WinUI.Pages;

public sealed class AiTranslationRow : INotifyPropertyChanged
{
    public MissingTranslationItem Item { get; }
    public string DirName => Item.DirName;
    public string Summary => $"{Item.Fields.Count} 个可翻译字段 · {Item.DirPath}";

    private string _status = "pending";
    public string Status
    {
        get => _status;
        set
        {
            _status = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Status)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusText)));
        }
    }

    private string? _error;
    public string? Error
    {
        get => _error;
        set
        {
            _error = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusText)));
        }
    }

    public string StatusText => Status switch
    {
        "translating" => "翻译中...",
        "done" => "已完成",
        "error" => $"失败: {Error}",
        _ => "待翻译",
    };

    public event PropertyChangedEventHandler? PropertyChanged;

    public AiTranslationRow(MissingTranslationItem item) => Item = item;
}

public sealed partial class AiTranslationPage : Page
{
    private readonly ObservableCollection<AiTranslationRow> _rows = [];
    private CancellationTokenSource? _batchCts;
    private bool _initializing = true;

    public AiTranslationPage()
    {
        InitializeComponent();

        ApiUrlTextBox.Text = App.Settings.Current.AiApiUrl;
        ApiKeyBox.Password = App.Settings.Current.AiApiKey;
        ModelComboBox.Text = App.Settings.Current.AiModel;
        ConfigExpander.IsExpanded = string.IsNullOrWhiteSpace(App.Settings.Current.AiApiKey);

        ItemsRepeater.ItemsSource = _rows;
        _initializing = false;
    }

    private void ConfigField_Changed(object sender, TextChangedEventArgs e)
    {
        if (_initializing) return;
        App.Settings.Current.AiApiUrl = ApiUrlTextBox.Text.Trim();
        App.Settings.Save();
    }

    private void ApiKeyBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        App.Settings.Current.AiApiKey = ApiKeyBox.Password;
        App.Settings.Save();
    }

    private void ModelComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        if (ModelComboBox.SelectedItem is string m)
        {
            App.Settings.Current.AiModel = m;
            App.Settings.Save();
        }
    }

    private void ModelComboBox_TextSubmitted(ComboBox sender, ComboBoxTextSubmittedEventArgs args)
    {
        App.Settings.Current.AiModel = args.Text.Trim();
        App.Settings.Save();
    }

    private string CurrentModel =>
        !string.IsNullOrWhiteSpace(ModelComboBox.Text) ? ModelComboBox.Text.Trim() : App.Settings.Current.AiModel;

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
            if (models.Count > 0 && !models.Contains(CurrentModel))
            {
                ModelComboBox.SelectedItem = models[0];
                App.Settings.Current.AiModel = models[0];
                App.Settings.Save();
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
        var model = CurrentModel;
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

    private async void PickFolder_Click(object sender, RoutedEventArgs e)
    {
        var picked = await PickerHelper.PickFolderAsync();
        if (!string.IsNullOrWhiteSpace(picked))
        {
            ModPathTextBox.Text = picked;
            ScanButton.IsEnabled = true;
            _rows.Clear();
            BatchSection.Visibility = Visibility.Collapsed;
            FeedbackInfoBar.IsOpen = false;
        }
    }

    private async void Scan_Click(object sender, RoutedEventArgs e)
    {
        var path = ModPathTextBox.Text.Trim();
        if (string.IsNullOrEmpty(path)) return;

        ScanButton.IsEnabled = false;
        FeedbackInfoBar.IsOpen = false;
        _rows.Clear();

        try
        {
            var found = await App.AiTranslation.ScanMissingTranslationsAsync(path);
            foreach (var item in found) _rows.Add(new AiTranslationRow(item));

            if (found.Count == 0)
            {
                BatchSection.Visibility = Visibility.Collapsed;
                ShowFeedback(InfoBarSeverity.Informational, "扫描完成", "该目录下所有条目均已有中文翻译，无需处理。");
            }
            else
            {
                BatchSection.Visibility = Visibility.Visible;
                UpdateStats();
            }
        }
        catch (Exception ex)
        {
            ShowFeedback(InfoBarSeverity.Error, "扫描失败", ex.Message);
        }
        finally
        {
            ScanButton.IsEnabled = true;
        }
    }

    private async Task TranslateRowAsync(AiTranslationRow row, CancellationToken ct)
    {
        if (row.Status == "done") return;
        row.Status = "translating";
        row.Error = null;
        try
        {
            await App.AiTranslation.TranslateAndWriteSchineseAsync(
                row.Item,
                ApiUrlTextBox.Text.Trim(),
                ApiKeyBox.Password,
                CurrentModel,
                ct);
            row.Status = "done";
        }
        catch (OperationCanceledException)
        {
            row.Status = "pending";
            throw;
        }
        catch (Exception ex)
        {
            row.Error = ex.Message;
            row.Status = "error";
        }
        finally
        {
            UpdateStats();
        }
    }

    private async void TranslateSingle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: AiTranslationRow row }) return;
        if (string.IsNullOrWhiteSpace(ApiKeyBox.Password))
        {
            ShowFeedback(InfoBarSeverity.Warning, "配置缺失", "请先在上方填写 API Key。");
            return;
        }
        await TranslateRowAsync(row, CancellationToken.None);
    }

    private async void BatchTranslate_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(ApiKeyBox.Password))
        {
            ShowFeedback(InfoBarSeverity.Warning, "配置缺失", "请先在上方填写 API Key。");
            return;
        }

        _batchCts = new CancellationTokenSource();
        BatchTranslateButton.IsEnabled = false;
        CancelBatchButton.Visibility = Visibility.Visible;
        FeedbackInfoBar.IsOpen = false;

        try
        {
            foreach (var row in _rows.Where(r => r.Status is "pending" or "error").ToList())
            {
                if (_batchCts.IsCancellationRequested) break;
                await TranslateRowAsync(row, _batchCts.Token);
            }

            var done = _rows.Count(r => r.Status == "done");
            var err = _rows.Count(r => r.Status == "error");
            ShowFeedback(
                err > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success,
                "批量翻译完成",
                $"成功 {done} 条，失败 {err} 条。");
        }
        catch (OperationCanceledException)
        {
            ShowFeedback(InfoBarSeverity.Informational, "已停止", "批量翻译任务已手动中止。");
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

    private void UpdateStats()
    {
        var total = _rows.Count;
        var done = _rows.Count(r => r.Status == "done");
        var err = _rows.Count(r => r.Status == "error");
        var pending = total - done - err;
        StatsText.Text = $"共 {total} 条 · 已完成 {done} · 待处理 {pending} · 失败 {err}";
        BatchProgressBar.Value = total > 0 ? (double)done / total * 100.0 : 0;
    }

    private void ShowFeedback(InfoBarSeverity severity, string title, string message)
    {
        FeedbackInfoBar.Severity = severity;
        FeedbackInfoBar.Title = title;
        FeedbackInfoBar.Message = message;
        FeedbackInfoBar.IsOpen = true;
    }
}
