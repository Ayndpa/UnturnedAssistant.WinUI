using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.RegularExpressions;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using UnturnedAssistant.WinUI.Helpers;
using UnturnedAssistant.WinUI.Models;
using UnturnedAssistant.WinUI.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.System;
using Windows.UI.Core;

namespace UnturnedAssistant.WinUI.Pages;

public sealed partial class ItemSearchPage : Page
{
    private List<UnturnedItem> _allItems = [];
    private List<UnturnedItem> _filteredItems = [];
    private Dictionary<string, UnturnedItem> _itemLookup = new(StringComparer.OrdinalIgnoreCase);
    private string _selectedCategory = "all";
    private string _selectedWorkshop = "all";
    private UnturnedItem? _selectedItem;
    private readonly List<UnturnedItem> _detailHistory = [];
    private int _detailHistoryIndex = -1;
    private bool _initializing = true;
    private bool _syncingSelection;
    private double _categoryScrollTarget;
    private DateTime _lastCategoryWheelUtc;

    // Item List Zoom View State (0=Compact, 1=Standard, 2=MediumTile, 3=LargeCard)
    private int _zoomLevel = 1;
    private DateTime _lastZoomWheelUtc;
    private CancellationTokenSource? _zoomToastCts;
    private static readonly (string Name, string Glyph)[] ZoomLevels =
    [
        ("紧凑列表", "\uE700"),
        ("标准列表", "\uE8FD"),
        ("中等图块", "\uECA5"),
        ("大图标卡片", "\uF0E2"),
    ];

    private ListViewBase ActiveItemsView => _zoomLevel >= 2 ? ItemsGridView : ItemsListView;

    // 3D Direct3D 11 Viewport State
    private ExtractedModel? _currentModel;
    private CancellationTokenSource? _modelLoadCts;
    private WriteableBitmap? _viewportBitmap;
    private readonly byte[] _renderBuffer = new byte[RenderWidth * RenderHeight * 4];
    private bool _isRenderingFrame;
    private bool _frameRenderQueued;
    private float _yaw;
    private float _pitch;
    private float _zoom = 1.0f;
    private bool _isDraggingModel;
    private Point _lastDragPos;
    private const int RenderWidth = 440;
    private const int RenderHeight = 320;

    private sealed record WorkshopFilterOption(string Id, string Label)
    {
        public override string ToString() => Label;
    }

    public ItemSearchPage()
    {
        InitializeComponent();

        CommandTemplateComboBox.ItemsSource = App.Settings.Current.CommandHistory;
        CommandTemplateComboBox.Text = App.Settings.Current.CommandTemplate;

        CategoryScrollViewer.AddHandler(
            UIElement.PointerWheelChangedEvent,
            new PointerEventHandler(CategoryScrollViewer_PointerWheelChanged),
            handledEventsToo: true);

        ItemsViewportGrid.AddHandler(
            UIElement.PointerWheelChangedEvent,
            new PointerEventHandler(ItemsViewportGrid_PointerWheelChanged),
            handledEventsToo: true);

        _initializing = false;
        Loaded += async (_, _) => await InitializeDataAsync();
        Unloaded += (_, _) =>
        {
            _modelLoadCts?.Cancel();
            _zoomToastCts?.Cancel();
            App.ModelRenderer.ReleaseModelResources();
            App.ModelExtractor.UnloadIdleBundles();
        };
    }

    private void CategoryScrollViewer_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (CategoryScrollViewer.ScrollableWidth <= 0)
            return;

        var props = e.GetCurrentPoint(CategoryScrollViewer).Properties;
        if (props.IsHorizontalMouseWheel)
            return;

        int delta = props.MouseWheelDelta;
        if (delta == 0)
            return;

        var now = DateTime.UtcNow;
        if (now - _lastCategoryWheelUtc > TimeSpan.FromMilliseconds(250))
            _categoryScrollTarget = CategoryScrollViewer.HorizontalOffset;
        _lastCategoryWheelUtc = now;

        _categoryScrollTarget = Math.Clamp(
            _categoryScrollTarget - delta * 0.8,
            0,
            CategoryScrollViewer.ScrollableWidth);

        CategoryScrollViewer.ChangeView(_categoryScrollTarget, null, null, disableAnimation: false);
        e.Handled = true;
    }

    private async Task InitializeDataAsync()
    {
        LoadingStatePanel.Visibility = Visibility.Visible;
        ListLoadingRing.IsActive = true;
        EmptyStatePanel.Visibility = Visibility.Collapsed;

        RefreshExtraPathsUI();

        var cached = await Task.Run(() => App.ItemIndex.LoadCachedIndex());
        if (cached is { Count: > 0 })
        {
            SetItems(cached);
        }
        else
        {
            EmptyStatePanel.Visibility = Visibility.Visible;
        }

        ListLoadingRing.IsActive = false;
        LoadingStatePanel.Visibility = Visibility.Collapsed;
        UpdateIndexManagementStats();
    }

    private void SetItems(List<UnturnedItem> items)
    {
        _allItems = items;
        BuildItemLookup();
        BuildWorkshopOptions();
        ApplyFilter();
        UpdateIndexManagementStats();

        if (_allItems.Count > 0 && _selectedItem is null)
        {
            ActiveItemsView.SelectedIndex = 0;
        }
    }

    private void BuildItemLookup()
    {
        _itemLookup = new Dictionary<string, UnturnedItem>(StringComparer.OrdinalIgnoreCase);

        // Vehicles first (lower priority), then items (higher priority for blueprints)
        foreach (var item in _allItems.Where(i => i.Category == "vehicles"))
        {
            _itemLookup[item.Id.ToString()] = item;
            if (!string.IsNullOrEmpty(item.Guid)) _itemLookup[item.Guid] = item;
        }
        foreach (var item in _allItems.Where(i => i.Category != "vehicles"))
        {
            _itemLookup[item.Id.ToString()] = item;
            if (!string.IsNullOrEmpty(item.Guid)) _itemLookup[item.Guid] = item;
        }
    }

    private void BuildWorkshopOptions()
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var item in _allItems)
        {
            var wid = item.WorkshopId ?? string.Empty;
            counts[wid] = counts.GetValueOrDefault(wid) + 1;
        }

        var options = new List<WorkshopFilterOption>
        {
            new("all", $"全部来源 ({_allItems.Count})"),
        };

        foreach (var kv in counts.OrderBy(k => k.Key != string.Empty).ThenByDescending(k => k.Value))
        {
            var label = string.IsNullOrEmpty(kv.Key) ? $"基础游戏 ({kv.Value})" : $"Mod {kv.Key} ({kv.Value})";
            options.Add(new WorkshopFilterOption(kv.Key, label));
        }

        _initializing = true;
        WorkshopComboBox.ItemsSource = options;
        WorkshopComboBox.SelectedIndex = 0;
        _selectedWorkshop = "all";
        _initializing = false;
    }

    private void ApplyFilter()
    {
        var q = SearchBox.Text.Trim();
        var filtered = _allItems.Where(item =>
        {
            if (_selectedCategory != "all" && item.Category != _selectedCategory) return false;
            if (_selectedWorkshop != "all" && (item.WorkshopId ?? string.Empty) != _selectedWorkshop) return false;
            if (string.IsNullOrEmpty(q)) return true;

            return item.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                || item.Id.ToString().Contains(q, StringComparison.OrdinalIgnoreCase)
                || item.Description.Contains(q, StringComparison.OrdinalIgnoreCase);
        }).ToList();

        _filteredItems = filtered;
        ActiveItemsView.ItemsSource = _filteredItems;
        ItemCountSubtitle.Text = $"共收录 {_allItems.Count} 条 · 当前显示 {filtered.Count} 条";
        EmptyStatePanel.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyStateText.Text = _allItems.Count == 0
            ? "暂无物品数据，请先配置游戏路径并重建索引。"
            : "没有匹配当前筛选条件的物品。";
    }

    private void SearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args) => ApplyFilter();

    private void WorkshopComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        if (WorkshopComboBox.SelectedItem is WorkshopFilterOption opt)
        {
            _selectedWorkshop = opt.Id;
            ApplyFilter();
        }
    }

    private void CategorySelectorBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_initializing) return;
        if (sender.SelectedItem?.Tag is string tag)
        {
            _selectedCategory = tag;
            ApplyFilter();
        }
    }

    private void ItemsListView_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.Item is not UnturnedItem item) return;
        if (item.ThumbnailSource is not null) return;

        var existing = App.IconThumbnails.TryGetExistingIconPath(item);
        if (existing is not null)
        {
            item.ThumbnailSource = new BitmapImage(new Uri(existing)) { DecodePixelWidth = 128 };
            return;
        }

        _ = LoadListThumbnailAsync(item);
    }

    private async Task LoadListThumbnailAsync(UnturnedItem item)
    {
        var path = await App.IconThumbnails.GetOrRenderIconPathAsync(item, App.Settings.Current.GamePath);
        if (!string.IsNullOrEmpty(path) && File.Exists(path))
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                try
                {
                    item.ThumbnailSource = new BitmapImage(new Uri(path)) { DecodePixelWidth = 128 };
                }
                catch { }
            });
        }
    }

    private void ItemsView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingSelection) return;
        if (sender is ListViewBase view && view.SelectedItem is UnturnedItem item)
        {
            ShowItemDetail(item);
        }
    }

    private void ViewModeMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string tag && int.TryParse(tag, out var level))
        {
            SetZoomLevel(level, showToast: false);
        }
    }

    private void ItemsViewportGrid_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var ctrlDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
            .HasFlag(CoreVirtualKeyStates.Down);
        if (!ctrlDown) return;

        var delta = e.GetCurrentPoint(ItemsViewportGrid).Properties.MouseWheelDelta;
        if (delta == 0) return;

        e.Handled = true;

        var now = DateTime.UtcNow;
        if (now - _lastZoomWheelUtc < TimeSpan.FromMilliseconds(120))
            return;
        _lastZoomWheelUtc = now;

        var nextLevel = delta > 0 ? _zoomLevel + 1 : _zoomLevel - 1;
        SetZoomLevel(nextLevel, showToast: true);
    }

    private void SetZoomLevel(int targetLevel, bool showToast)
    {
        var clamped = Math.Clamp(targetLevel, 0, ZoomLevels.Length - 1);
        var changed = clamped != _zoomLevel;
        _zoomLevel = clamped;

        var (name, glyph) = ZoomLevels[_zoomLevel];
        ViewModeLabel.Text = name;
        ViewModeIcon.Glyph = glyph;

        if (changed)
        {
            var useGrid = _zoomLevel >= 2;
            var templateKey = _zoomLevel switch
            {
                0 => "CompactListItemTemplate",
                1 => "StandardListItemTemplate",
                2 => "MediumTileItemTemplate",
                _ => "LargeCardItemTemplate",
            };

            _syncingSelection = true;
            try
            {
                if (useGrid)
                {
                    ItemsListView.Visibility = Visibility.Collapsed;
                    ItemsListView.ItemsSource = null;

                    ItemsGridView.ItemTemplate = (DataTemplate)Resources[templateKey];
                    ItemsGridView.ItemsSource = _filteredItems;
                    ItemsGridView.Visibility = Visibility.Visible;

                    if (_selectedItem is not null && _filteredItems.Contains(_selectedItem))
                    {
                        ItemsGridView.SelectedItem = _selectedItem;
                        ItemsGridView.ScrollIntoView(_selectedItem);
                    }
                }
                else
                {
                    ItemsGridView.Visibility = Visibility.Collapsed;
                    ItemsGridView.ItemsSource = null;

                    ItemsListView.ItemTemplate = (DataTemplate)Resources[templateKey];
                    ItemsListView.ItemsSource = _filteredItems;
                    ItemsListView.Visibility = Visibility.Visible;

                    if (_selectedItem is not null && _filteredItems.Contains(_selectedItem))
                    {
                        ItemsListView.SelectedItem = _selectedItem;
                        ItemsListView.ScrollIntoView(_selectedItem);
                    }
                }
            }
            finally
            {
                _syncingSelection = false;
            }
        }

        if (showToast)
        {
            _ = ShowZoomToastAsync(name, glyph, _zoomLevel + 1, ZoomLevels.Length);
        }
    }

    private async Task ShowZoomToastAsync(string name, string glyph, int step, int total)
    {
        _zoomToastCts?.Cancel();
        _zoomToastCts?.Dispose();
        var cts = new CancellationTokenSource();
        _zoomToastCts = cts;

        ZoomToastIcon.Glyph = glyph;
        ZoomToastText.Text = $"{name} ({step}/{total})";
        ZoomToastBorder.Visibility = Visibility.Visible;

        try
        {
            await Task.Delay(1100, cts.Token);
            ZoomToastBorder.Visibility = Visibility.Collapsed;
        }
        catch (TaskCanceledException)
        {
        }
    }

    private static bool IsSameItem(UnturnedItem? a, UnturnedItem? b)
    {
        if (a is null || b is null) return false;
        if (ReferenceEquals(a, b)) return true;
        if (!string.IsNullOrEmpty(a.Guid) && !string.IsNullOrEmpty(b.Guid)
            && string.Equals(a.Guid, b.Guid, StringComparison.OrdinalIgnoreCase))
            return true;
        return a.Id == b.Id && string.Equals(a.Category, b.Category, StringComparison.OrdinalIgnoreCase);
    }

    private void ShowItemDetail(UnturnedItem item, bool recordHistory = true)
    {
        if (recordHistory)
        {
            if (_detailHistoryIndex < 0 || !IsSameItem(_detailHistory[_detailHistoryIndex], item))
            {
                if (_detailHistoryIndex < _detailHistory.Count - 1)
                {
                    _detailHistory.RemoveRange(_detailHistoryIndex + 1, _detailHistory.Count - _detailHistoryIndex - 1);
                }
                _detailHistory.Add(item);
                if (_detailHistory.Count > 50)
                {
                    _detailHistory.RemoveAt(0);
                }
                _detailHistoryIndex = _detailHistory.Count - 1;
            }
        }

        _selectedItem = item;
        IndexManagementToggle.IsChecked = false;
        DetailPaneContainer.Visibility = Visibility.Visible;
        IndexManagementScroll.Visibility = Visibility.Collapsed;

        NoSelectionPanel.Visibility = Visibility.Collapsed;
        DetailContentPanel.Visibility = Visibility.Visible;

        UpdateDetailHistoryButtons();
        SyncActiveListSelection(item);
        DetailPaneScroll.ChangeView(null, 0, null, disableAnimation: true);

        DetailPrimaryName.Text = item.PrimaryName;
        DetailSecondaryName.Text = item.SecondaryName;
        DetailSecondaryName.Visibility = string.IsNullOrEmpty(item.SecondaryName) ? Visibility.Collapsed : Visibility.Visible;

        DetailRarityText.Text = item.Rarity;
        DetailRarityText.Foreground = item.RarityBrush;
        DetailRarityBadge.Background = item.RarityBackgroundBrush;
        DetailCategoryText.Text = item.CategoryLabel;
        DetailIdText.Text = item.Id.ToString();
        UpdateCommandPreview();

        RichTextHelper.SetRichText(DetailDescriptionText, string.IsNullOrWhiteSpace(item.Description) ? "暂无描述" : item.Description);

        // Render 3D model directly via Windows Direct3D 11
        _ = LoadAndRender3DModelAsync(item);

        RenderBlueprints(item);
        RenderUsages(item);
    }

    private void SyncActiveListSelection(UnturnedItem item)
    {
        if (ReferenceEquals(ActiveItemsView.SelectedItem, item)) return;
        if (!_filteredItems.Contains(item)) return;

        _syncingSelection = true;
        try
        {
            ActiveItemsView.SelectedItem = item;
            ActiveItemsView.ScrollIntoView(item);
        }
        finally
        {
            _syncingSelection = false;
        }
    }

    private void UpdateDetailHistoryButtons()
    {
        var canGoBack = _detailHistoryIndex > 0;
        var canGoForward = _detailHistoryIndex >= 0 && _detailHistoryIndex < _detailHistory.Count - 1;

        DetailBackButton.IsEnabled = canGoBack;
        DetailForwardButton.IsEnabled = canGoForward;

        ToolTipService.SetToolTip(
            DetailBackButton,
            canGoBack ? $"后退：{_detailHistory[_detailHistoryIndex - 1].PrimaryName}" : "后退");
        ToolTipService.SetToolTip(
            DetailForwardButton,
            canGoForward ? $"前进：{_detailHistory[_detailHistoryIndex + 1].PrimaryName}" : "前进");

        DetailHistoryHintText.Text = _detailHistory.Count > 1
            ? $"{_detailHistoryIndex + 1} / {_detailHistory.Count}"
            : "物品详情";
    }

    private void DetailBack_Click(object sender, RoutedEventArgs e)
    {
        if (_detailHistoryIndex <= 0) return;
        _detailHistoryIndex--;
        ShowItemDetail(_detailHistory[_detailHistoryIndex], recordHistory: false);
    }

    private void DetailForward_Click(object sender, RoutedEventArgs e)
    {
        if (_detailHistoryIndex < 0 || _detailHistoryIndex >= _detailHistory.Count - 1) return;
        _detailHistoryIndex++;
        ShowItemDetail(_detailHistory[_detailHistoryIndex], recordHistory: false);
    }

    private void DetailPaneContainer_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var props = e.GetCurrentPoint(DetailPaneContainer).Properties;
        if (props.IsXButton1Pressed)
        {
            DetailBack_Click(sender, e);
            e.Handled = true;
        }
        else if (props.IsXButton2Pressed)
        {
            DetailForward_Click(sender, e);
            e.Handled = true;
        }
    }

    private async Task LoadAndRender3DModelAsync(UnturnedItem item)
    {
        _modelLoadCts?.Cancel();
        _modelLoadCts?.Dispose();
        _modelLoadCts = new CancellationTokenSource();
        var ct = _modelLoadCts.Token;

        _currentModel = null;
        _yaw = 0f;
        _pitch = 0f;
        _zoom = 1.0f;
        DetailItemImage.Source = null;
        ModelEmptyHint.Visibility = Visibility.Collapsed;
        ModelLoadingRing.IsActive = true;
        ModelLoadingRing.Visibility = Visibility.Visible;

        var gamePath = App.Settings.Current.GamePath;
        try
        {
            var extracted = await Task.Run(() => App.ModelExtractor.ExtractModelForItem(item, gamePath), ct);
            if (ct.IsCancellationRequested) return;

            _currentModel = extracted;
            if (extracted is null)
            {
                ModelEmptyHint.Visibility = Visibility.Visible;
                return;
            }

            await RenderCurrentModelFrameAsync(ct);
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            if (!ct.IsCancellationRequested)
                ModelEmptyHint.Visibility = Visibility.Visible;
        }
        finally
        {
            if (!ct.IsCancellationRequested)
            {
                ModelLoadingRing.IsActive = false;
                ModelLoadingRing.Visibility = Visibility.Collapsed;
            }
        }
    }

    private async Task RenderCurrentModelFrameAsync(CancellationToken ct = default)
    {
        if (_isRenderingFrame)
        {
            _frameRenderQueued = true;
            return;
        }

        _isRenderingFrame = true;
        try
        {
            do
            {
                _frameRenderQueued = false;
                var model = _currentModel;
                if (model is null || ct.IsCancellationRequested) break;

                var yaw = _yaw;
                var pitch = _pitch;
                var zoom = _zoom;

                await Task.Run(
                    () => App.ModelRenderer.RenderToBgra(model, _renderBuffer, RenderWidth, RenderHeight, yaw, pitch, zoom),
                    ct);
                if (ct.IsCancellationRequested) break;

                if (_viewportBitmap is null)
                {
                    _viewportBitmap = new WriteableBitmap(RenderWidth, RenderHeight);
                }

                using (var stream = _viewportBitmap.PixelBuffer.AsStream())
                {
                    stream.Seek(0, SeekOrigin.Begin);
                    await stream.WriteAsync(_renderBuffer, 0, _renderBuffer.Length, ct);
                }
                _viewportBitmap.Invalidate();
                DetailItemImage.Source = _viewportBitmap;
            }
            while (_frameRenderQueued && !ct.IsCancellationRequested);
        }
        finally
        {
            _isRenderingFrame = false;
        }
    }

    private void ModelViewport_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_currentModel is null) return;
        _isDraggingModel = true;
        _lastDragPos = e.GetCurrentPoint(DetailImageBorder).Position;
        DetailImageBorder.CapturePointer(e.Pointer);
    }

    private void ModelViewport_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDraggingModel || _currentModel is null) return;
        var pos = e.GetCurrentPoint(DetailImageBorder).Position;
        var dx = (float)(pos.X - _lastDragPos.X);
        var dy = (float)(pos.Y - _lastDragPos.Y);
        _lastDragPos = pos;

        _yaw += dx * 0.012f;
        _pitch = Math.Clamp(_pitch + dy * 0.012f, -1.4f, 1.4f);
        _ = RenderCurrentModelFrameAsync();
    }

    private void ModelViewport_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        _isDraggingModel = false;
        DetailImageBorder.ReleasePointerCapture(e.Pointer);
    }

    private void ModelViewport_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (_currentModel is null) return;
        var delta = e.GetCurrentPoint(DetailImageBorder).Properties.MouseWheelDelta;
        _zoom = Math.Clamp(_zoom + (delta > 0 ? 0.12f : -0.12f), 0.45f, 2.8f);
        e.Handled = true;
        _ = RenderCurrentModelFrameAsync();
    }

    private void ResetCamera_Click(object sender, RoutedEventArgs e)
    {
        _yaw = 0f;
        _pitch = 0f;
        _zoom = 1.0f;
        _ = RenderCurrentModelFrameAsync();
    }

    private void ClearModelCache_Click(object sender, RoutedEventArgs e)
    {
        App.ModelExtractor.ClearCache();
        App.IconThumbnails.ClearCache();
        foreach (var it in _allItems) it.ThumbnailSource = null;
        ShowTopInfo(InfoBarSeverity.Informational, "已清理缓存", "3D 模型与图标缩略图缓存已清空。");
        if (_selectedItem is not null) _ = LoadAndRender3DModelAsync(_selectedItem);
    }

    private void RenderBlueprints(UnturnedItem item)
    {
        BlueprintsContainer.Children.Clear();
        if (item.Blueprints is null || item.Blueprints.Count == 0)
        {
            BlueprintsContainer.Children.Add(new TextBlock
            {
                Text = "该物品无法直接合成（通常为基础材料或地图自然刷新物品）。",
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                TextWrapping = TextWrapping.Wrap,
            });
            return;
        }

        for (var i = 0; i < item.Blueprints.Count; i++)
        {
            var bp = item.Blueprints[i];
            var cardContent = new StackPanel { Spacing = 8 };

            var headerText = item.Blueprints.Count > 1 ? $"配方 #{i + 1}" : "配方";
            if (!string.IsNullOrWhiteSpace(bp.Skill))
                headerText += $" · 技能：{bp.Skill}";

            cardContent.Children.Add(new TextBlock
            {
                Text = headerText,
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Foreground = (Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"],
            });

            if (bp.Inputs.Count > 0)
            {
                cardContent.Children.Add(new TextBlock
                {
                    Text = "所需材料：",
                    Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                    Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                });
                foreach (var inp in bp.Inputs)
                {
                    cardContent.Children.Add(CreateItemJumpButton(inp.IdOrGuid, inp.Amount, inp.IsTool));
                }
            }

            var outputs = bp.Outputs.Count > 0
                ? bp.Outputs
                : [new BlueprintItem { IdOrGuid = item.Id.ToString(), Amount = 1, IsTool = false }];

            cardContent.Children.Add(new TextBlock
            {
                Text = "合成产物：",
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            });
            foreach (var outp in outputs)
            {
                cardContent.Children.Add(CreateItemJumpButton(outp.IdOrGuid, outp.Amount, false));
            }

            BlueprintsContainer.Children.Add(new Border
            {
                Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
                BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(12),
                Child = cardContent,
            });
        }
    }

    private void RenderUsages(UnturnedItem selected)
    {
        UsagesContainer.Children.Clear();
        if (selected.Category == "vehicles")
        {
            UsagesContainer.Children.Add(new TextBlock
            {
                Text = "载具不作为合成材料使用。",
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            });
            return;
        }

        var idStr = selected.Id.ToString();
        var guid = selected.Guid;

        var usages = _allItems.Where(it =>
        {
            if (it.Id == selected.Id) return false;
            if (!string.IsNullOrEmpty(guid) && string.Equals(it.Guid, guid, StringComparison.OrdinalIgnoreCase)) return false;
            if (it.Blueprints is null) return false;
            return it.Blueprints.Any(bp => bp.Inputs.Any(inp =>
                inp.IdOrGuid == idStr ||
                (!string.IsNullOrEmpty(guid) && string.Equals(inp.IdOrGuid, guid, StringComparison.OrdinalIgnoreCase))));
        }).Take(40).ToList();

        if (usages.Count == 0)
        {
            UsagesContainer.Children.Add(new TextBlock
            {
                Text = "暂无使用该物品作为材料的配方。",
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            });
            return;
        }

        foreach (var u in usages)
        {
            UsagesContainer.Children.Add(CreateItemJumpButton(u.Id.ToString(), 1, false, hideQuantity: true));
        }
    }

    private Button CreateItemJumpButton(string idOrGuid, uint amount, bool isTool, bool hideQuantity = false)
    {
        var key = idOrGuid.Trim();
        _itemLookup.TryGetValue(key, out var target);

        var grid = new Grid { ColumnSpacing = 10 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // 32x32 Icon Thumbnail Box
        var iconImg = new Image { Stretch = Stretch.Uniform, Margin = new Thickness(2) };
        var iconBorder = new Border
        {
            Width = 32,
            Height = 32,
            CornerRadius = new CornerRadius(4),
            Background = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"],
            Child = iconImg,
        };
        Grid.SetColumn(iconBorder, 0);
        grid.Children.Add(iconBorder);

        if (target is not null)
        {
            if (target.ThumbnailSource is not null)
            {
                iconImg.Source = target.ThumbnailSource;
            }
            else
            {
                var existing = App.IconThumbnails.TryGetExistingIconPath(target);
                if (existing is not null)
                {
                    var bmp = new BitmapImage(new Uri(existing)) { DecodePixelWidth = 64 };
                    target.ThumbnailSource = bmp;
                    iconImg.Source = bmp;
                }
                else
                {
                    _ = LoadRecipeIconAsync(target, iconImg);
                }
            }
        }

        var label = target is not null ? $"{target.PrimaryName} (#{target.Id})" : $"未知物品 ({key})";
        var labelBlock = new TextBlock
        {
            Text = label,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(labelBlock, 1);
        grid.Children.Add(labelBlock);

        if (!hideQuantity)
        {
            var qty = new TextBlock
            {
                Text = isTool ? "工具(不消耗)" : $"×{amount}",
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(qty, 2);
            grid.Children.Add(qty);
        }

        var isCurrentItem = target is not null && IsSameItem(target, _selectedItem);

        var btn = new Button
        {
            Content = grid,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(8, 6, 10, 6),
            IsEnabled = target is not null && !isCurrentItem,
        };

        if (isCurrentItem)
        {
            ToolTipService.SetToolTip(btn, "当前正在查看此物品");
        }
        else if (target is not null)
        {
            btn.Click += (_, _) => ShowItemDetail(target);
        }

        return btn;
    }

    private async Task LoadRecipeIconAsync(UnturnedItem target, Image iconImg)
    {
        var path = await App.IconThumbnails.GetOrRenderIconPathAsync(target, App.Settings.Current.GamePath);
        if (!string.IsNullOrEmpty(path) && File.Exists(path))
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                try
                {
                    var bmp = new BitmapImage(new Uri(path)) { DecodePixelWidth = 64 };
                    target.ThumbnailSource = bmp;
                    iconImg.Source = bmp;
                }
                catch { }
            });
        }
    }

    // ── Command Template & Clipboard ──────────────────────────────────────────

    private string BuildCommandForCurrentItem(string? templateOverride = null)
    {
        if (_selectedItem is null) return string.Empty;
        var raw = templateOverride ?? CommandTemplateComboBox.Text;
        var template = string.IsNullOrWhiteSpace(raw) ? "/give <id>" : raw.Trim();
        return Regex.Replace(template, @"<id>|\{id\}", _selectedItem.Id.ToString(), RegexOptions.IgnoreCase);
    }

    private void UpdateCommandPreview(string? templateOverride = null)
    {
        CommandPreviewText.Text = BuildCommandForCurrentItem(templateOverride);
    }

    private void CommandTemplateComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        if (CommandTemplateComboBox.SelectedItem is string tmpl)
        {
            App.Settings.Current.CommandTemplate = tmpl;
            App.Settings.Save();
            UpdateCommandPreview(tmpl);
        }
    }

    private void CommandTemplateComboBox_TextSubmitted(ComboBox sender, ComboBoxTextSubmittedEventArgs args)
    {
        App.Settings.Current.CommandTemplate = args.Text;
        App.Settings.Save();
        UpdateCommandPreview(args.Text);
    }

    private void CopyId_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedItem is null) return;
        var idText = _selectedItem.Id.ToString();
        var dp = new DataPackage();
        dp.SetText(idText);
        Clipboard.SetContent(dp);
        ShowTopInfo(InfoBarSeverity.Success, "已复制物品 ID", idText);
    }

    private void CopyCommand_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedItem is null) return;
        var template = string.IsNullOrWhiteSpace(CommandTemplateComboBox.Text)
            ? "/give <id>"
            : CommandTemplateComboBox.Text.Trim();

        var cmd = BuildCommandForCurrentItem(template);
        UpdateCommandPreview(template);

        var dp = new DataPackage();
        dp.SetText(cmd);
        Clipboard.SetContent(dp);

        if (!App.Settings.Current.CommandHistory.Contains(template))
        {
            App.Settings.Current.CommandHistory.Insert(0, template);
            if (App.Settings.Current.CommandHistory.Count > 10)
                App.Settings.Current.CommandHistory.RemoveAt(App.Settings.Current.CommandHistory.Count - 1);
            CommandTemplateComboBox.ItemsSource = null;
            CommandTemplateComboBox.ItemsSource = App.Settings.Current.CommandHistory;
        }
        App.Settings.Current.CommandTemplate = template;
        App.Settings.Save();

        ShowTopInfo(InfoBarSeverity.Success, "已复制到剪贴板", cmd);
    }

    // ── Index Management ──────────────────────────────────────────────────────

    private void IndexManagementToggle_Changed(object sender, RoutedEventArgs e)
    {
        var showMgmt = IndexManagementToggle.IsChecked == true;
        IndexManagementScroll.Visibility = showMgmt ? Visibility.Visible : Visibility.Collapsed;
        DetailPaneContainer.Visibility = showMgmt ? Visibility.Collapsed : Visibility.Visible;
        if (showMgmt)
        {
            UpdateIndexManagementStats();
            RefreshExtraPathsUI();
        }
    }

    private void OpenIndexManagement_Click(object sender, RoutedEventArgs e)
    {
        IndexManagementToggle.IsChecked = true;
    }

    private void UpdateIndexManagementStats()
    {
        MgmtIndexStatusTitle.Text = _allItems.Count > 0 ? "● 本地索引已建立" : "● 尚未建立本地索引";
        MgmtIndexCountText.Text = $"共收录 {_allItems.Count} 个物品及载具数据 · 路径：{App.Settings.Current.GamePath}";

        CategoryStatsPanel.Children.Clear();
        foreach (var cat in ItemCategories.All.Where(c => c.Key != "all"))
        {
            var count = _allItems.Count(i => i.Category == cat.Key);
            var row = new Grid();
            row.Children.Add(new TextBlock { Text = cat.Label });
            row.Children.Add(new TextBlock
            {
                Text = count.ToString(),
                HorizontalAlignment = HorizontalAlignment.Right,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            });
            CategoryStatsPanel.Children.Add(row);
        }
    }

    private void RefreshExtraPathsUI()
    {
        ExtraPathsListPanel.Children.Clear();
        foreach (var path in App.Settings.Current.ExtraPaths.ToList())
        {
            var grid = new Grid { ColumnSpacing = 6 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            grid.Children.Add(new TextBlock
            {
                Text = path,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            });

            var removeBtn = new Button { Content = "移除" };
            removeBtn.Click += (_, _) =>
            {
                App.Settings.Current.ExtraPaths.Remove(path);
                App.Settings.Save();
                RefreshExtraPathsUI();
            };
            Grid.SetColumn(removeBtn, 1);
            grid.Children.Add(removeBtn);

            ExtraPathsListPanel.Children.Add(grid);
        }
    }

    private async void AddExtraPath_Click(object sender, RoutedEventArgs e)
    {
        var picked = await PickerHelper.PickFolderAsync();
        if (!string.IsNullOrWhiteSpace(picked) && !App.Settings.Current.ExtraPaths.Contains(picked))
        {
            App.Settings.Current.ExtraPaths.Add(picked);
            App.Settings.Save();
            RefreshExtraPathsUI();
        }
    }

    private async void RebuildIndex_Click(object sender, RoutedEventArgs e)
    {
        var gamePath = App.Settings.Current.GamePath;
        if (string.IsNullOrWhiteSpace(gamePath))
        {
            ShowTopInfo(InfoBarSeverity.Error, "路径未配置", "请先前往系统设置配置 Unturned 游戏路径。");
            return;
        }

        RebuildIndexButton.IsEnabled = false;
        ScanProgressPanel.Visibility = Visibility.Visible;
        ScanProgressBar.Value = 0;
        ScanProgressText.Text = "正在扫描游戏目录...";

        try
        {
            var progress = new Progress<IndexingProgress>(p =>
            {
                ScanProgressText.Text = $"{p.Message} ({p.Current}/{p.Total})";
                ScanProgressBar.Value = p.Total > 0 ? (double)p.Current / p.Total * 100.0 : 0;
            });

            var scanned = await App.ItemIndex.ScanUnturnedDirectoryAsync(
                gamePath,
                App.Settings.Current.ExtraPaths,
                "Chinese",
                progress);

            SetItems(scanned);
            ShowTopInfo(InfoBarSeverity.Success, "索引构建完成", $"共扫描到 {scanned.Count} 条物品与载具数据。");
        }
        catch (Exception ex)
        {
            ShowTopInfo(InfoBarSeverity.Error, "扫描失败", ex.Message);
        }
        finally
        {
            RebuildIndexButton.IsEnabled = true;
            ScanProgressPanel.Visibility = Visibility.Collapsed;
        }
    }

    private void GoSettings_Click(object sender, RoutedEventArgs e) => App.MainWindowInstance?.NavigateTo("settings");

    private void ShowTopInfo(InfoBarSeverity severity, string title, string message)
    {
        TopInfoBar.Severity = severity;
        TopInfoBar.Title = title;
        TopInfoBar.Message = message;
        TopInfoBar.IsOpen = true;
    }
}
