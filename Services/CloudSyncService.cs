using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using UnturnedAssistant.WinUI.Models;

namespace UnturnedAssistant.WinUI.Services;

public sealed class CloudSyncService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(60) };

    private static (string Url, string Token)? GetTursoConfig()
    {
        string[] searchPaths =
        [
            Path.Combine(AppContext.BaseDirectory, "turso_config.json"),
            Path.Combine(App.Settings.DataDirectory, "turso_config.json"),
            "turso_config.json",
        ];

        foreach (var path in searchPaths)
        {
            if (File.Exists(path))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(path));
                    var url = doc.RootElement.TryGetProperty("url", out var u) ? u.GetString() : null;
                    var token = doc.RootElement.TryGetProperty("token", out var t) ? t.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(url) && !string.IsNullOrWhiteSpace(token))
                        return (url, token);
                }
                catch { }
            }
        }

        var envUrl = Environment.GetEnvironmentVariable("TURSO_DATABASE_URL");
        var envToken = Environment.GetEnvironmentVariable("TURSO_AUTH_TOKEN");
        if (!string.IsNullOrWhiteSpace(envUrl) && !string.IsNullOrWhiteSpace(envToken))
            return (envUrl, envToken);

        return null;
    }

    private static string ToHttpEndpoint(string libsqlUrl)
    {
        var httpUrl = libsqlUrl.StartsWith("libsql://", StringComparison.OrdinalIgnoreCase)
            ? "https://" + libsqlUrl["libsql://".Length..]
            : libsqlUrl;
        return $"{httpUrl.TrimEnd('/')}/v2/pipeline";
    }

    private static object SqlText(string val) => new { type = "text", value = val };
    private static object SqlNull() => new { type = "null" };
    private static object SqlInt(long val) => new { type = "integer", value = val.ToString() };

    private static async Task<JsonDocument> ExecutePipelineAsync(
        string url,
        string token,
        IEnumerable<(string Sql, object[] Args)> statements,
        CancellationToken ct = default)
    {
        var requests = statements.Select(s => new
        {
            type = "execute",
            stmt = new { sql = s.Sql, args = s.Args },
        }).ToArray();

        var body = JsonSerializer.Serialize(new { requests });
        using var req = new HttpRequestMessage(HttpMethod.Post, ToHttpEndpoint(url))
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var resp = await Http.SendAsync(req, ct);
        var respText = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Pipeline 请求失败 ({(int)resp.StatusCode}): {respText}");

        var doc = JsonDocument.Parse(respText);
        if (doc.RootElement.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Array)
        {
            var idx = 0;
            foreach (var r in results.EnumerateArray())
            {
                if (r.TryGetProperty("error", out var err))
                    throw new InvalidOperationException($"语句 {idx} 执行失败: {err}");
                idx++;
            }
        }
        return doc;
    }

    private static Task EnsureTableAsync(string url, string token, CancellationToken ct)
    {
        const string sql = """
            CREATE TABLE IF NOT EXISTS items (
                id              INTEGER,
                workshop_id     TEXT NOT NULL DEFAULT '',
                guid            TEXT,
                name_en         TEXT NOT NULL DEFAULT '',
                name_cn         TEXT NOT NULL DEFAULT '',
                category        TEXT NOT NULL,
                description_en  TEXT NOT NULL DEFAULT '',
                description_cn  TEXT NOT NULL DEFAULT '',
                rarity          TEXT NOT NULL DEFAULT 'Common',
                blueprints      TEXT,
                PRIMARY KEY (id, workshop_id)
            )
            """;
        return ExecutePipelineAsync(url, token, [(sql, [])], ct);
    }

    public async Task<List<UnturnedItem>> LoadCloudIndexAsync(string preferredLang = "Chinese", CancellationToken ct = default)
    {
        var cfg = GetTursoConfig()
            ?? throw new InvalidOperationException("Turso 数据库配置缺失：未配置 turso_config.json 或环境变量。");

        await EnsureTableAsync(cfg.Url, cfg.Token, ct);

        var isChinese = preferredLang.Contains("chinese", StringComparison.OrdinalIgnoreCase);
        var sql = isChinese
            ? "SELECT id, workshop_id, guid, CASE WHEN name_cn != '' THEN name_cn ELSE name_en END as name, category, CASE WHEN description_cn != '' THEN description_cn ELSE description_en END as description, rarity, blueprints FROM items ORDER BY workshop_id, id"
            : "SELECT id, workshop_id, guid, CASE WHEN name_en != '' THEN name_en ELSE name_cn END as name, category, CASE WHEN description_en != '' THEN description_en ELSE description_cn END as description, rarity, blueprints FROM items ORDER BY workshop_id, id";

        using var doc = await ExecutePipelineAsync(cfg.Url, cfg.Token, [(sql, [])], ct);
        var items = new List<UnturnedItem>();

        var rows = doc.RootElement.GetProperty("results")[0]
            .GetProperty("response").GetProperty("result").GetProperty("rows");

        foreach (var row in rows.EnumerateArray())
        {
            var idStr = GetCellString(row[0]);
            if (!uint.TryParse(idStr, out var id)) continue;

            var workshopId = GetCellString(row[1]);
            var guid = GetCellNullableString(row[2]);
            var name = GetCellString(row[3]);
            var category = GetCellString(row[4]);
            var description = GetCellString(row[5]);
            var rarity = GetCellString(row[6]);
            var bpJson = GetCellNullableString(row[7]);

            List<Blueprint>? bps = null;
            if (!string.IsNullOrEmpty(bpJson))
            {
                try { bps = JsonSerializer.Deserialize<List<Blueprint>>(bpJson); } catch { }
            }

            items.Add(new UnturnedItem
            {
                Id = id,
                WorkshopId = string.IsNullOrEmpty(workshopId) ? null : workshopId,
                Guid = guid,
                Name = name,
                Category = category,
                Description = description,
                Rarity = string.IsNullOrEmpty(rarity) ? "Common" : rarity,
                Blueprints = bps,
            });
        }

        return items;
    }

    public async Task<SyncResult> SyncLocalToCloudAsync(
        List<UnturnedItem> items,
        string preferredLang = "Chinese",
        IProgress<IndexingProgress>? progress = null,
        CancellationToken ct = default)
    {
        var cfg = GetTursoConfig()
            ?? throw new InvalidOperationException("Turso 配置缺失（仅使用本地索引）");

        await EnsureTableAsync(cfg.Url, cfg.Token, ct);

        if (items.Count == 0)
            return new SyncResult { Uploaded = 0, Skipped = 0 };

        using var existingDoc = await ExecutePipelineAsync(cfg.Url, cfg.Token, [("SELECT id, workshop_id FROM items", [])], ct);
        var cloudKeys = new HashSet<string>(StringComparer.Ordinal);
        var rows = existingDoc.RootElement.GetProperty("results")[0]
            .GetProperty("response").GetProperty("result").GetProperty("rows");
        foreach (var row in rows.EnumerateArray())
        {
            cloudKeys.Add($"{GetCellString(row[0])}:{GetCellString(row[1])}");
        }

        var isChinese = preferredLang.Contains("chinese", StringComparison.OrdinalIgnoreCase);
        var newItems = new List<UnturnedItem>();
        var existingItems = new List<UnturnedItem>();

        foreach (var item in items)
        {
            var wid = item.WorkshopId ?? string.Empty;
            if (cloudKeys.Contains($"{item.Id}:{wid}")) existingItems.Add(item);
            else newItems.Add(item);
        }

        var uploaded = 0;
        const int batchSize = 100;

        foreach (var chunk in newItems.Chunk(batchSize))
        {
            var stmts = chunk.Select(item =>
            {
                var wid = item.WorkshopId ?? string.Empty;
                var (nameEn, nameCn) = SplitBilingualName(item.Name, isChinese);
                var (descEn, descCn) = isChinese ? (string.Empty, item.Description) : (item.Description, string.Empty);
                var bpJson = item.Blueprints is not null ? JsonSerializer.Serialize(item.Blueprints) : null;

                const string sql = "INSERT OR IGNORE INTO items (id, workshop_id, guid, name_en, name_cn, category, description_en, description_cn, rarity, blueprints) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?)";
                object[] args =
                [
                    SqlInt(item.Id),
                    SqlText(wid),
                    item.Guid is not null ? SqlText(item.Guid) : SqlNull(),
                    SqlText(nameEn),
                    SqlText(nameCn),
                    SqlText(item.Category),
                    SqlText(descEn),
                    SqlText(descCn),
                    SqlText(item.Rarity),
                    bpJson is not null ? SqlText(bpJson) : SqlNull(),
                ];
                return (sql, args);
            }).ToList();

            using var _ = await ExecutePipelineAsync(cfg.Url, cfg.Token, stmts, ct);
            uploaded += chunk.Length;
            progress?.Report(new IndexingProgress
            {
                Current = uploaded,
                Total = items.Count,
                Message = $"已同步 {uploaded} / {items.Count} 条到云端...",
            });
        }

        var updated = 0;
        foreach (var chunk in existingItems.Chunk(batchSize))
        {
            var stmts = chunk.Select(item =>
            {
                var wid = item.WorkshopId ?? string.Empty;
                var (nameEn, nameCn) = SplitBilingualName(item.Name, isChinese);
                var (descEn, descCn) = isChinese ? (string.Empty, item.Description) : (item.Description, string.Empty);
                var bpJson = item.Blueprints is not null ? JsonSerializer.Serialize(item.Blueprints) : null;

                const string sql =
                    "UPDATE items SET " +
                    "name_en = CASE WHEN name_en = '' THEN ?3 ELSE name_en END, " +
                    "name_cn = CASE WHEN name_cn = '' THEN ?4 ELSE name_cn END, " +
                    "description_en = CASE WHEN description_en = '' THEN ?5 ELSE description_en END, " +
                    "description_cn = CASE WHEN description_cn = '' THEN ?6 ELSE description_cn END, " +
                    "guid = COALESCE(?7, guid), rarity = ?8, blueprints = COALESCE(?9, blueprints) " +
                    "WHERE id = ?1 AND workshop_id = ?2";
                object[] args =
                [
                    SqlInt(item.Id),
                    SqlText(wid),
                    SqlText(nameEn),
                    SqlText(nameCn),
                    SqlText(descEn),
                    SqlText(descCn),
                    item.Guid is not null ? SqlText(item.Guid) : SqlNull(),
                    SqlText(item.Rarity),
                    bpJson is not null ? SqlText(bpJson) : SqlNull(),
                ];
                return (sql, args);
            }).ToList();

            using var _ = await ExecutePipelineAsync(cfg.Url, cfg.Token, stmts, ct);
            updated += chunk.Length;
            progress?.Report(new IndexingProgress
            {
                Current = uploaded + updated,
                Total = items.Count,
                Message = $"已更新 {updated} / {existingItems.Count} 条云端条目...",
            });
        }

        return new SyncResult
        {
            Uploaded = uploaded + updated,
            Skipped = existingItems.Count - updated,
        };
    }

    private static (string En, string Cn) SplitBilingualName(string name, bool isChinese)
    {
        var pos = name.LastIndexOf(" (", StringComparison.Ordinal);
        if (pos > 0 && name.EndsWith(')'))
            return (name[..pos], name[(pos + 2)..^1]);
        return isChinese ? (string.Empty, name) : (name, string.Empty);
    }

    private static string GetCellString(JsonElement cell)
    {
        if (cell.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.String)
            return v.GetString() ?? string.Empty;
        return string.Empty;
    }

    private static string? GetCellNullableString(JsonElement cell)
    {
        if (cell.TryGetProperty("type", out var t) && t.GetString() == "null")
            return null;
        return GetCellString(cell);
    }
}
