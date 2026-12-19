using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace UnturnedAssistant.WinUI.Models;

public sealed class WorkshopSteamStatus
{
    public string Name { get; set; } = string.Empty;
    public string SteamId { get; set; } = string.Empty;
}

public sealed class WorkshopLocalState
{
    public bool Subscribed { get; set; }
    public bool Installed { get; set; }
    public bool NeedsUpdate { get; set; }
    public bool Downloading { get; set; }
    public bool DownloadPending { get; set; }
    public string? Folder { get; set; }
    public ulong SizeOnDisk { get; set; }
    public uint LocalTimestamp { get; set; }
    public ulong Downloaded { get; set; }
    public ulong DownloadTotal { get; set; }

    public bool IsBusy => Downloading || DownloadPending;

    public int DownloadPercent =>
        DownloadTotal > 0 ? (int)Math.Clamp(Math.Round((double)Downloaded / DownloadTotal * 100.0), 0, 100) : 0;
}

public sealed class WorkshopItemInfo : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    public ulong Id { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string? PreviewUrl { get; set; }
    public List<string> Tags { get; set; } = [];
    public string Visibility { get; set; } = "unknown"; // private | friends | unlisted | public | unknown
    public uint TimeCreated { get; set; }
    public uint TimeUpdated { get; set; }
    public uint FileSize { get; set; }
    public ulong Subscriptions { get; set; }
    public ulong Favorites { get; set; }
    public uint Upvotes { get; set; }
    public uint Downvotes { get; set; }
    public bool Banned { get; set; }
    public string Owner { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;

    private WorkshopLocalState? _local;
    public WorkshopLocalState? Local
    {
        get => _local;
        set
        {
            _local = value;
            NotifyLocalChanged();
        }
    }

    public void NotifyLocalChanged()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Local)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LocalStatusText)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LocalStatusBrush)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsDownloading)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DownloadProgressVisibility)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DownloadPercent)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasLocalFolder)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LocalFolderVisibility)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LocalFolderText)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LocalUpdatedText)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsOutdated)));
    }

    public string DisplayTitle => string.IsNullOrWhiteSpace(Title) ? $"(无标题 #{Id})" : Title;
    public string IdText => $"ID: {Id}";
    public bool HasPreview => !string.IsNullOrWhiteSpace(PreviewUrl);
    public Microsoft.UI.Xaml.Visibility PreviewImageVisibility =>
        HasPreview ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
    public Microsoft.UI.Xaml.Visibility PreviewPlaceholderVisibility =>
        HasPreview ? Microsoft.UI.Xaml.Visibility.Collapsed : Microsoft.UI.Xaml.Visibility.Visible;

    public string VisibilityLabel => Banned
        ? "已封禁"
        : Visibility switch
        {
            "public" => "公开",
            "friends" => "好友",
            "unlisted" => "不公开",
            "private" => "私有",
            _ => "未知",
        };

    public SolidColorBrush VisibilityBadgeBrush => Banned
        ? new SolidColorBrush(Color.FromArgb(255, 0xC4, 0x2B, 0x1C))
        : Visibility switch
        {
            "public" => new SolidColorBrush(Color.FromArgb(255, 0x10, 0x7C, 0x10)),
            "friends" => new SolidColorBrush(Color.FromArgb(255, 0x00, 0x67, 0xC0)),
            "unlisted" => new SolidColorBrush(Color.FromArgb(255, 0x9D, 0x5D, 0x00)),
            "private" => new SolidColorBrush(Color.FromArgb(255, 0x5C, 0x5C, 0x5C)),
            _ => new SolidColorBrush(Color.FromArgb(255, 0x66, 0x66, 0x66)),
        };

    public string FileSizeText => FormatBytes(FileSize);
    public string UpdatedText => $"更新于 {FormatUnixTime(TimeUpdated)}";
    public string RemoteUpdatedText => $"远程 {FormatUnixTime(TimeUpdated)}";
    public string StatsSummary => $"订阅 {Subscriptions:N0} · 收藏 {Favorites:N0} · 👍 {Upvotes:N0} · {FileSizeText}";

    public bool IsDownloading => Local?.IsBusy == true;
    public Microsoft.UI.Xaml.Visibility DownloadProgressVisibility =>
        IsDownloading ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
    public double DownloadPercent => Local?.DownloadPercent ?? 0;

    public bool HasLocalFolder => !string.IsNullOrWhiteSpace(Local?.Folder);
    public Microsoft.UI.Xaml.Visibility LocalFolderVisibility =>
        HasLocalFolder ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
    public string LocalFolderText => Local?.Folder ?? string.Empty;
    public string LocalUpdatedText => $"本地 {FormatUnixTime(Local?.LocalTimestamp ?? 0)}";
    public bool IsOutdated =>
        Local is { Installed: true } && TimeUpdated > 0 && Local.LocalTimestamp > 0 && Local.LocalTimestamp < TimeUpdated;

    public string LocalStatusText
    {
        get
        {
            if (Local is null) return string.Empty;
            if (Local.Downloading) return $"下载中 {Local.DownloadPercent}%";
            if (Local.DownloadPending) return "等待下载";
            if (Local.NeedsUpdate) return "需要更新";
            if (Local.Installed) return $"已安装 · {FormatBytes(Local.SizeOnDisk)}";
            return "未安装";
        }
    }

    public SolidColorBrush LocalStatusBrush
    {
        get
        {
            if (Local is null) return new SolidColorBrush(Color.FromArgb(255, 0x80, 0x80, 0x80));
            if (Local.Downloading || Local.DownloadPending) return new SolidColorBrush(Color.FromArgb(255, 0x00, 0x78, 0xD4));
            if (Local.NeedsUpdate) return new SolidColorBrush(Color.FromArgb(255, 0xC1, 0x7D, 0x00));
            if (Local.Installed) return new SolidColorBrush(Color.FromArgb(255, 0x10, 0x7C, 0x10));
            return new SolidColorBrush(Color.FromArgb(255, 0xC4, 0x2B, 0x1C));
        }
    }

    public static string FormatUnixTime(uint unixSeconds)
    {
        if (unixSeconds == 0) return "—";
        var dt = DateTimeOffset.FromUnixTimeSeconds(unixSeconds).LocalDateTime;
        return dt.ToString("yyyy-MM-dd HH:mm");
    }

    public static string FormatBytes(ulong bytes)
    {
        if (bytes == 0) return "—";
        string[] units = ["B", "KB", "MB", "GB"];
        double val = bytes;
        var idx = 0;
        while (val >= 1024 && idx < units.Length - 1)
        {
            val /= 1024;
            idx++;
        }
        return idx == 0 ? $"{val:0} {units[idx]}" : $"{val:F1} {units[idx]}";
    }
}

public sealed class WorkshopUploadRequest
{
    public ulong? ItemId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string ContentDir { get; set; } = string.Empty;
    public string? PreviewPath { get; set; }
    public List<string> Tags { get; set; } = [];
    public string Visibility { get; set; } = "private";
    public string ChangeNote { get; set; } = string.Empty;
}

public sealed class WorkshopUploadProgress
{
    public string Status { get; set; } = string.Empty;
    public ulong Processed { get; set; }
    public ulong Total { get; set; }

    public double? Fraction => Total > 0 ? Math.Clamp((double)Processed / Total, 0, 1) : null;
}

public sealed class WorkshopUploadResult
{
    public ulong ItemId { get; set; }
    public string Url { get; set; } = string.Empty;
    public bool NeedsLegalAgreement { get; set; }
}
