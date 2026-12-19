using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using UnturnedAssistant.WinUI.Models;

namespace UnturnedAssistant.WinUI.Services;

public sealed class AiTranslationService
{
    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("unturned-assistant-winui/1.0");
        return client;
    }

    private static readonly string[] TranslatableKeys =
    [
        "Name", "Description", "Use", "Eat", "Drink", "Equip", "Dequip", "Inspect",
        "Pickup", "Place", "Drop", "Craft", "Refill", "Lock", "Unlock", "Enter", "Exit",
        "Load", "Unload", "Plant", "Harvest", "Repair", "Detach", "Attach", "Fuel",
        "Siphon", "Ignite", "Douse", "Upgrade", "Degrade", "Convert", "Salvage",
        "Research", "Extract", "Expand", "Hack", "Disable", "Enable", "Open", "Close",
        "Pet", "Tame", "Feed", "Breed", "Hurt", "Shear", "Milk", "Skin", "Sit",
    ];

    private static readonly string[] ChineseFiles =
    [
        "Schinese.dat", "SChinese.dat", "Chinese.dat", "Simplified_Chinese.dat",
    ];

    private static bool HasChineseTranslation(string dir) =>
        ChineseFiles.Any(f => File.Exists(Path.Combine(dir, f)));

    public Task<List<MissingTranslationItem>> ScanMissingTranslationsAsync(string modPath)
    {
        return Task.Run(() =>
        {
            if (!Directory.Exists(modPath))
                throw new DirectoryNotFoundException($"目录不存在：{modPath}");

            var results = new List<MissingTranslationItem>();
            ScanRecursive(modPath, results);
            return results;
        });
    }

    private static void ScanRecursive(string dir, List<MissingTranslationItem> results)
    {
        var englishPath = Path.Combine(dir, "English.dat");
        if (File.Exists(englishPath) && !HasChineseTranslation(dir))
        {
            var data = DatParser.ParseDatFile(englishPath);
            var fields = new List<TranslatableField>();
            foreach (var key in TranslatableKeys)
            {
                if (data.TryGetValue(key, out var val))
                {
                    fields.Add(new TranslatableField { Key = key, Value = val });
                }
            }

            if (fields.Count > 0)
            {
                results.Add(new MissingTranslationItem
                {
                    DirPath = dir,
                    DirName = Path.GetFileName(dir),
                    Fields = fields,
                });
            }
        }

        try
        {
            foreach (var sub in Directory.EnumerateDirectories(dir))
            {
                ScanRecursive(sub, results);
            }
        }
        catch
        {
            // Ignore unreadable subdirectories
        }
    }

    public async Task<List<string>> FetchAvailableModelsAsync(string apiUrl, string apiKey, CancellationToken ct = default)
    {
        var endpoint = $"{apiUrl.TrimEnd('/')}/models";
        using var req = new HttpRequestMessage(HttpMethod.Get, endpoint);
        if (!string.IsNullOrWhiteSpace(apiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        using var resp = await Http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"API 错误 {(int)resp.StatusCode}: {body}");

        using var doc = JsonDocument.Parse(body);
        var ids = new List<string>();
        if (doc.RootElement.TryGetProperty("data", out var dataArr) && dataArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in dataArr.EnumerateArray())
            {
                if (item.TryGetProperty("id", out var idProp) && idProp.GetString() is string id)
                    ids.Add(id);
            }
        }
        ids.Sort(StringComparer.Ordinal);
        return ids;
    }

    public async Task<ModelTestResult> TestModelAvailabilityAsync(string apiUrl, string apiKey, string model, CancellationToken ct = default)
    {
        var endpoint = $"{apiUrl.TrimEnd('/')}/chat/completions";
        var payload = new
        {
            model,
            messages = new[]
            {
                new { role = "user", content = "Reply with exactly one word: OK" },
            },
            temperature = 0.0,
        };

        var sw = Stopwatch.StartNew();
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
            };
            if (!string.IsNullOrWhiteSpace(apiKey))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

            using var resp = await Http.SendAsync(req, ct);
            sw.Stop();

            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                return new ModelTestResult
                {
                    Ok = false,
                    LatencyMs = sw.ElapsedMilliseconds,
                    Error = $"API 错误 {(int)resp.StatusCode}: {body}",
                };
            }

            var reply = ExtractChatContent(body);
            var preview = reply.Length > 60 ? reply[..60] + "…" : reply;
            return new ModelTestResult
            {
                Ok = true,
                LatencyMs = sw.ElapsedMilliseconds,
                ReplyPreview = preview,
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new ModelTestResult
            {
                Ok = false,
                LatencyMs = sw.ElapsedMilliseconds,
                Error = $"连接失败: {ex.Message}",
            };
        }
    }

    public async Task<TranslationResult> TranslateAndWriteSchineseAsync(
        MissingTranslationItem item,
        string apiUrl,
        string apiKey,
        string model,
        CancellationToken ct = default)
    {
        var writtenPath = Path.Combine(item.DirPath, "Schinese.dat");
        var fieldsText = string.Join('\n', item.Fields.Select(f => $"{f.Key} {f.Value}"));

        const string systemPrompt =
            "你是一位专业的 Unturned 游戏汉化专家。" +
            "请将以下 Unturned .dat 文件中的英文字段翻译为简体中文。" +
            "规则：" +
            "1. 保留原始格式：每行「Key 翻译内容」，Key 不翻译，仅翻译值；" +
            "2. 专有名词（武器型号、地名等）可保留英文或音译；" +
            "3. 只输出翻译后的 key-value 行，不要任何额外解释或标点符号；" +
            "4. 如果某个值本身就是中文或数字，直接原样保留。";

        var userMessage = $"请翻译以下游戏道具/载具属性（来自目录：{item.DirName}）：\n\n{fieldsText}";

        var payload = new
        {
            model,
            messages = new[]
            {
                new { role = "system", content = systemPrompt },
                new { role = "user", content = userMessage },
            },
            temperature = 0.3,
        };

        var endpoint = $"{apiUrl.TrimEnd('/')}/chat/completions";
        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
        };
        if (!string.IsNullOrWhiteSpace(apiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        var sw = Stopwatch.StartNew();
        using var resp = await Http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        sw.Stop();
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"API 错误 {(int)resp.StatusCode}: {body}");

        var translated = ExtractChatContent(body).Trim();
        if (string.IsNullOrEmpty(translated))
            throw new InvalidOperationException("LLM 返回了空内容，请检查 API 配置");

        var (promptTokens, completionTokens, totalTokens) = ExtractUsage(body, systemPrompt.Length + userMessage.Length, translated.Length);

        // Write UTF-8 with BOM to match Unturned convention
        var utf8Bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
        await File.WriteAllTextAsync(writtenPath, translated + "\n", utf8Bom, ct);

        return new TranslationResult
        {
            DirPath = item.DirPath,
            WrittenPath = writtenPath,
            TranslatedContent = translated,
            PromptTokens = promptTokens,
            CompletionTokens = completionTokens,
            TotalTokens = totalTokens,
            LatencyMs = sw.ElapsedMilliseconds,
            Status = "success",
        };
    }

    private static (int Prompt, int Completion, int Total) ExtractUsage(string json, int inputChars, int outputChars)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                var p = usage.TryGetProperty("prompt_tokens", out var pt) && pt.TryGetInt32(out var pv) ? pv : 0;
                var c = usage.TryGetProperty("completion_tokens", out var ctProp) && ctProp.TryGetInt32(out var cv) ? cv : 0;
                var t = usage.TryGetProperty("total_tokens", out var tt) && tt.TryGetInt32(out var tv) ? tv : p + c;
                if (t > 0 || p > 0 || c > 0)
                    return (p, c, t > 0 ? t : p + c);
            }
        }
        catch { }

        // Fallback estimate when a custom OpenAI-compatible provider omits usage
        var estPrompt = Math.Max(1, inputChars / 3);
        var estCompletion = Math.Max(1, outputChars / 2);
        return (estPrompt, estCompletion, estPrompt + estCompletion);
    }

    private static string ExtractChatContent(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("choices", out var choices)
            && choices.ValueKind == JsonValueKind.Array
            && choices.GetArrayLength() > 0)
        {
            var first = choices[0];
            if (first.TryGetProperty("message", out var msg)
                && msg.TryGetProperty("content", out var content))
            {
                return content.GetString() ?? string.Empty;
            }
        }
        return string.Empty;
    }
}
