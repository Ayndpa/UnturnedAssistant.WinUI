using System.Text.Json.Serialization;

namespace UnturnedAssistant.WinUI.Models;

public sealed class TranslationProjectEntry
{
    public string RelativeDir { get; set; } = string.Empty;
    public string DirName { get; set; } = string.Empty;
    public List<TranslatableField> Fields { get; set; } = [];

    /// <summary>
    /// "pending" | "done" | "error"
    /// </summary>
    public string Status { get; set; } = "pending";
    public string? Error { get; set; }
    public string? TranslatedContent { get; set; }
    public bool HadExistingFileBeforeWrite { get; set; }
    public string? OriginalFileContent { get; set; }
    public DateTime? TranslatedAtUtc { get; set; }
    public int LastPromptTokens { get; set; }
    public int LastCompletionTokens { get; set; }
    public int LastTotalTokens { get; set; }
}

public sealed class TranslationProject
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Name { get; set; } = string.Empty;
    public string SourceDir { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public List<TranslationProjectEntry> Entries { get; set; } = [];

    // AI Usage Statistics (persisted per project)
    public long PromptTokens { get; set; }
    public long CompletionTokens { get; set; }
    public long TotalTokens { get; set; }
    public int ApiRequests { get; set; }
    public int SuccessfulRequests { get; set; }
    public int FailedRequests { get; set; }

    [JsonIgnore]
    public int DoneCount => Entries.Count(e => e.Status == "done");

    [JsonIgnore]
    public int ErrorCount => Entries.Count(e => e.Status == "error");

    [JsonIgnore]
    public int TotalCount => Entries.Count;

    [JsonIgnore]
    public double ProgressPercent => TotalCount > 0 ? DoneCount * 100.0 / TotalCount : 0;

    [JsonIgnore]
    public bool IsCompleted => TotalCount > 0 && DoneCount >= TotalCount;

    [JsonIgnore]
    public string ProgressLabel => TotalCount > 0
        ? $"{DoneCount}/{TotalCount} · {(int)Math.Round(ProgressPercent)}%"
        : "0/0";

    [JsonIgnore]
    public string TokensBadge => FormatTokenCount(TotalTokens);

    [JsonIgnore]
    public string UpdatedLabel => UpdatedAtUtc.ToLocalTime().ToString("MM-dd HH:mm");

    public static string FormatTokenCount(long tokens)
    {
        if (tokens >= 1_000_000) return $"{tokens / 1_000_000.0:0.##}M";
        if (tokens >= 1_000) return $"{tokens / 1_000.0:0.#}K";
        return tokens.ToString("N0");
    }

    public override string ToString() => $"{Name} ({ProgressLabel})";
}

public sealed class AiUsageLogEntry
{
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
    public string ProjectId { get; set; } = string.Empty;
    public string ProjectName { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public int PromptTokens { get; set; }
    public int CompletionTokens { get; set; }
    public int TotalTokens { get; set; }
    public long LatencyMs { get; set; }
    public bool Success { get; set; }
}

public sealed class AiApiProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Name { get; set; } = "默认配置";
    public string ApiUrl { get; set; } = "https://api.openai.com/v1";
    public string ApiKey { get; set; } = string.Empty;
    public string Model { get; set; } = "gpt-4o-mini";
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}
