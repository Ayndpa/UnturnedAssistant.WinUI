using System.ComponentModel;
using System.Text.Json.Serialization;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace UnturnedAssistant.WinUI.Models;

public sealed class BlueprintItem
{
    [JsonPropertyName("idOrGuid")]
    public string IdOrGuid { get; set; } = string.Empty;

    [JsonPropertyName("amount")]
    public uint Amount { get; set; } = 1;

    [JsonPropertyName("isTool")]
    public bool IsTool { get; set; }
}

public sealed class Blueprint
{
    [JsonPropertyName("inputs")]
    public List<BlueprintItem> Inputs { get; set; } = [];

    [JsonPropertyName("outputs")]
    public List<BlueprintItem> Outputs { get; set; } = [];

    [JsonPropertyName("typeOrCategory")]
    public string TypeOrCategory { get; set; } = string.Empty;

    [JsonPropertyName("skill")]
    public string? Skill { get; set; }

    [JsonPropertyName("skillLevel")]
    public uint? SkillLevel { get; set; }

    [JsonPropertyName("mapIndex")]
    public uint? MapIndex { get; set; }
}

public sealed class UnturnedItem : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    private ImageSource? _thumbnailSource;
    [JsonIgnore]
    public ImageSource? ThumbnailSource
    {
        get => _thumbnailSource;
        set
        {
            if (!ReferenceEquals(_thumbnailSource, value))
            {
                _thumbnailSource = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ThumbnailSource)));
            }
        }
    }

    [JsonPropertyName("id")]
    public uint Id { get; set; }

    [JsonPropertyName("guid")]
    public string? Guid { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("category")]
    public string Category { get; set; } = "resources";

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("rarity")]
    public string Rarity { get; set; } = "Common";

    [JsonPropertyName("blueprints")]
    public List<Blueprint>? Blueprints { get; set; }

    [JsonPropertyName("workshopId")]
    public string? WorkshopId { get; set; }

    [JsonPropertyName("sourceDir")]
    public string? SourceDir { get; set; }

    [JsonIgnore]
    public string PrimaryName
    {
        get
        {
            var idx = Name.LastIndexOf(" (", StringComparison.Ordinal);
            if (idx > 0 && Name.EndsWith(')'))
                return Name[(idx + 2)..^1];
            return Name;
        }
    }

    [JsonIgnore]
    public string SecondaryName
    {
        get
        {
            var idx = Name.LastIndexOf(" (", StringComparison.Ordinal);
            if (idx > 0 && Name.EndsWith(')'))
                return Name[..idx];
            return string.Empty;
        }
    }

    [JsonIgnore]
    public string CategoryLabel => ItemCategories.GetLabel(Category);

    [JsonIgnore]
    public SolidColorBrush RarityBrush => ItemRarityColors.GetBrush(Rarity);

    [JsonIgnore]
    public SolidColorBrush RarityBackgroundBrush => ItemRarityColors.GetTintBrush(Rarity);

    [JsonIgnore]
    public string IdBadge => $"#{Id}";
}

public sealed class ItemIndexCache
{
    [JsonPropertyName("version")]
    public uint Version { get; set; } = 1;

    [JsonPropertyName("items")]
    public List<UnturnedItem> Items { get; set; } = [];
}

public sealed record CategoryDefinition(string Key, string Label);

public static class ItemCategories
{
    public static readonly IReadOnlyList<CategoryDefinition> All =
    [
        new("all", "全部"),
        new("weapons", "武器"),
        new("ammo", "弹药/配件"),
        new("apparel", "衣物/背包"),
        new("vehicles", "载具"),
        new("medical", "医疗/食物"),
        new("structures", "建筑/防具"),
        new("resources", "材料/工具"),
    ];

    public static string GetLabel(string key)
    {
        foreach (var c in All)
        {
            if (string.Equals(c.Key, key, StringComparison.OrdinalIgnoreCase))
                return c.Label;
        }
        return "其他";
    }
}

public static class ItemRarityColors
{
    private static readonly Dictionary<string, SolidColorBrush> BrushCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, SolidColorBrush> TintBrushCache = new(StringComparer.OrdinalIgnoreCase);

    public static SolidColorBrush GetBrush(string? rarity)
    {
        var key = rarity ?? string.Empty;
        if (!BrushCache.TryGetValue(key, out var b))
        {
            b = new SolidColorBrush(GetColor(rarity));
            BrushCache[key] = b;
        }
        return b;
    }

    public static SolidColorBrush GetTintBrush(string? rarity)
    {
        var key = rarity ?? string.Empty;
        if (!TintBrushCache.TryGetValue(key, out var b))
        {
            b = new SolidColorBrush(GetTintColor(rarity));
            TintBrushCache[key] = b;
        }
        return b;
    }

    public static Color GetColor(string? rarity) => rarity?.ToLowerInvariant() switch
    {
        "common" => Color.FromArgb(255, 0x80, 0x80, 0x80),
        "uncommon" => Color.FromArgb(255, 0x1F, 0x8B, 0x4C),
        "rare" => Color.FromArgb(255, 0x20, 0x62, 0xAF),
        "epic" => Color.FromArgb(255, 0xA0, 0x30, 0xD0),
        "legendary" => Color.FromArgb(255, 0xE6, 0x7E, 0x22),
        "mythical" => Color.FromArgb(255, 0xE7, 0x4C, 0x3C),
        _ => Color.FromArgb(255, 0x61, 0x61, 0x61),
    };

    public static Color GetTintColor(string? rarity)
    {
        var c = GetColor(rarity);
        return Color.FromArgb(40, c.R, c.G, c.B);
    }
}

public sealed class IndexingProgress
{
    public int Current { get; set; }
    public int Total { get; set; }
    public string Message { get; set; } = string.Empty;
}

public sealed class SyncResult
{
    public int Uploaded { get; set; }
    public int Skipped { get; set; }
}

public sealed class DiskInfo
{
    public string DeviceId { get; set; } = string.Empty;
    public double FreeSpaceGb { get; set; }
    public double TotalSizeGb { get; set; }
    public bool IsRecommended { get; set; }

    public double UsedRatio => TotalSizeGb > 0 ? Math.Clamp((TotalSizeGb - FreeSpaceGb) / TotalSizeGb, 0, 1) : 0;
    public double UsedPercent => UsedRatio * 100.0;
    public string SizeSummary => $"剩余 {FreeSpaceGb:F1} GB / 共 {TotalSizeGb:F1} GB";
}

public sealed class PageFileEntry
{
    public string Name { get; set; } = string.Empty;
    public ulong InitialSizeMb { get; set; }
    public ulong MaximumSizeMb { get; set; }

    public string SizeText =>
        $"初始: {InitialSizeMb} MB ({InitialSizeMb / 1024.0:F1} GB) / 最大: {MaximumSizeMb} MB ({MaximumSizeMb / 1024.0:F1} GB)";
}

public sealed class SystemPageFileStatus
{
    public bool AutomaticManaged { get; set; } = true;
    public List<PageFileEntry> PageFiles { get; set; } = [];
    public List<DiskInfo> Disks { get; set; } = [];
}

public sealed class LocalizationItem
{
    public string Status { get; set; } = "正常";
    public string IconUrl { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Author { get; set; } = string.Empty;
    public string CreatedTime { get; set; } = string.Empty;
    public string UpdatedTime { get; set; } = string.Empty;
    public string SyncTime { get; set; } = string.Empty;
    public string FileSize { get; set; } = string.Empty;
    public string DownloadUrl { get; set; } = string.Empty;
}

public sealed class TranslatableField
{
    public string Key { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
}

public sealed class MissingTranslationItem
{
    public string DirPath { get; set; } = string.Empty;
    public string DirName { get; set; } = string.Empty;
    public List<TranslatableField> Fields { get; set; } = [];
}

public sealed class TranslationResult
{
    public string DirPath { get; set; } = string.Empty;
    public string WrittenPath { get; set; } = string.Empty;
    public string TranslatedContent { get; set; } = string.Empty;
    public int PromptTokens { get; set; }
    public int CompletionTokens { get; set; }
    public int TotalTokens { get; set; }
    public long LatencyMs { get; set; }
    public string Status { get; set; } = "success";
    public string? Error { get; set; }
}

public sealed class ModelTestResult
{
    public bool Ok { get; set; }
    public long LatencyMs { get; set; }
    public string ReplyPreview { get; set; } = string.Empty;
    public string? Error { get; set; }
}

public sealed class RemoteVersionInfo
{
    public string Version { get; set; } = string.Empty;
    public string? ReleaseUrl { get; set; }
    public string? PublishedAt { get; set; }
    public string? Changelog { get; set; }
}

public sealed class AppSettings
{
    public string ThemeMode { get; set; } = "system"; // light | dark | system
    public string GamePath { get; set; } = @"C:\Program Files (x86)\Steam\steamapps\common\Unturned";
    public List<string> ExtraPaths { get; set; } = [];
    public string CommandTemplate { get; set; } = "/give <id>";
    public List<string> CommandHistory { get; set; } = ["/give <id>", "/buy <id>", "/sell <id>", "<id>"];
    public string? InstalledLocalization { get; set; }
    public string AiApiUrl { get; set; } = "https://api.openai.com/v1";
    public string AiApiKey { get; set; } = string.Empty;
    public string AiModel { get; set; } = "gpt-4o-mini";
    public List<AiApiProfile> AiProfiles { get; set; } = [];
    public string? ActiveAiProfileId { get; set; }
}
