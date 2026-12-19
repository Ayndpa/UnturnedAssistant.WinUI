using System.IO.Compression;
using System.Text.RegularExpressions;
using HtmlAgilityPack;
using UnturnedAssistant.WinUI.Models;

namespace UnturnedAssistant.WinUI.Services;

public sealed class LocalizationService
{
    private const string BaseUrl = "http://cnapi.unbbs.net/";
    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
        return client;
    }

    public async Task<List<LocalizationItem>> FetchOnlineModsAsync(CancellationToken ct = default)
    {
        var html = await Http.GetStringAsync(BaseUrl, ct);
        return ParseModListHtml(html);
    }

    public static List<LocalizationItem> ParseModListHtml(string htmlString)
    {
        var doc = new HtmlDocument();
        doc.LoadHtml(htmlString);

        var rows = doc.DocumentNode.SelectNodes("//table[contains(@class,'table-hover')]//tbody//tr");
        var parsed = new List<LocalizationItem>();
        if (rows is null) return parsed;

        foreach (var row in rows)
        {
            var tds = row.SelectNodes("./td");
            if (tds is null || tds.Count < 8) continue;

            var statusText = HtmlEntity.DeEntitize(
                tds[0].SelectSingleNode(".//*[contains(@class,'label')]")?.InnerText?.Trim() ?? "正常");

            var imgSrc = tds[1].SelectSingleNode(".//img")?.GetAttributeValue("src", "") ?? "";
            if (!string.IsNullOrEmpty(imgSrc) && !imgSrc.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                imgSrc = $"{BaseUrl}{imgSrc.TrimStart('/')}";

            var titleTd = tds[2];
            var smallNode = titleTd.SelectSingleNode(".//small");
            var authorText = HtmlEntity.DeEntitize(smallNode?.InnerText?.Trim() ?? "");

            var cloned = titleTd.CloneNode(true);
            var clonedSmall = cloned.SelectSingleNode(".//small");
            clonedSmall?.Remove();
            var titleText = HtmlEntity.DeEntitize(cloned.InnerText?.Trim() ?? "");

            var createdText = HtmlEntity.DeEntitize(tds[3].InnerText?.Trim() ?? "");
            var updatedText = HtmlEntity.DeEntitize(tds[4].InnerText?.Trim() ?? "");
            var syncText = HtmlEntity.DeEntitize(tds[5].InnerText?.Trim() ?? "");
            var sizeText = HtmlEntity.DeEntitize(tds[6].InnerText?.Trim() ?? "");

            var downloadLink = tds[7].SelectSingleNode(".//a")?.GetAttributeValue("href", "") ?? "";
            if (!string.IsNullOrEmpty(downloadLink) && !downloadLink.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                downloadLink = $"{BaseUrl}{downloadLink.TrimStart('/')}";

            if (!string.IsNullOrEmpty(titleText) && !string.IsNullOrEmpty(downloadLink))
            {
                parsed.Add(new LocalizationItem
                {
                    Status = statusText,
                    IconUrl = imgSrc,
                    Title = titleText,
                    Author = Regex.Replace(authorText, @"作者\s*:\s*", ""),
                    CreatedTime = Regex.Replace(createdText, @"创建时间：\s*", ""),
                    UpdatedTime = Regex.Replace(updatedText, @"最后更新时间：\s*", ""),
                    SyncTime = Regex.Replace(syncText, @"最新同步时间：\s*", ""),
                    FileSize = Regex.Replace(sizeText, @"文件大小：\s*", ""),
                    DownloadUrl = downloadLink,
                });
            }
        }

        return parsed;
    }

    public async Task InstallLocalizationModAsync(string downloadUrl, string gamePath, CancellationToken ct = default)
    {
        if (!Directory.Exists(gamePath))
            throw new DirectoryNotFoundException("游戏目录不存在，请检查路径。");

        var bytes = await Http.GetByteArrayAsync(downloadUrl, ct);
        await Task.Run(() =>
        {
            using var ms = new MemoryStream(bytes);
            using var archive = new ZipArchive(ms, ZipArchiveMode.Read);
            var fullTarget = Path.GetFullPath(gamePath);

            foreach (var entry in archive.Entries)
            {
                var destPath = Path.GetFullPath(Path.Combine(fullTarget, entry.FullName));
                if (!destPath.StartsWith(fullTarget, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
                {
                    Directory.CreateDirectory(destPath);
                }
                else
                {
                    var parent = Path.GetDirectoryName(destPath);
                    if (!string.IsNullOrEmpty(parent))
                        Directory.CreateDirectory(parent);
                    entry.ExtractToFile(destPath, overwrite: true);
                }
            }
        }, ct);
    }

    private static void DeleteChineseFilesRecursive(string dir)
    {
        if (!Directory.Exists(dir)) return;

        foreach (var subDir in Directory.EnumerateDirectories(dir).ToList())
        {
            var name = Path.GetFileName(subDir);
            if (name is "Chinese" or "Simplified_Chinese" or "Schinese")
            {
                try { Directory.Delete(subDir, recursive: true); } catch { }
                continue;
            }
            DeleteChineseFilesRecursive(subDir);
        }

        foreach (var file in Directory.EnumerateFiles(dir).ToList())
        {
            var name = Path.GetFileName(file);
            if (name is "Chinese.dat" or "Schinese.dat" or "Simplified_Chinese.dat")
            {
                try { File.Delete(file); } catch { }
            }
        }
    }

    public Task UninstallLocalizationModAsync(string gamePath)
    {
        return Task.Run(() =>
        {
            if (!Directory.Exists(gamePath))
                throw new DirectoryNotFoundException("游戏目录不存在。");

            string[] scanDirs = ["Bundles", "Localization", "Maps", "ChineseLocalMod"];
            foreach (var dirName in scanDirs)
            {
                var dirPath = Path.Combine(gamePath, dirName);
                if (Directory.Exists(dirPath))
                    DeleteChineseFilesRecursive(dirPath);
            }

            string[] rootFiles =
            [
                "Localization.meta",
                "Spy.jpg",
                "现在就三个文件夹，没问题，不用问少文件的事了.txt",
                "汉化补丁说明.png",
            ];
            foreach (var f in rootFiles)
            {
                var fp = Path.Combine(gamePath, f);
                if (File.Exists(fp))
                {
                    try { File.Delete(fp); } catch { }
                }
            }

            var modPath = Path.Combine(gamePath, "ChineseLocalMod");
            if (Directory.Exists(modPath) && !Directory.EnumerateFileSystemEntries(modPath).Any())
            {
                try { Directory.Delete(modPath); } catch { }
            }
        });
    }

    public bool IsLocalizationInstalled(string? gamePath)
    {
        if (string.IsNullOrWhiteSpace(gamePath) || !Directory.Exists(gamePath))
            return false;

        var locPath = Path.Combine(gamePath, "Localization");
        if (Directory.Exists(locPath))
        {
            string[] targets = ["Chinese", "Simplified_Chinese", "Schinese"];
            if (targets.Any(t => Directory.Exists(Path.Combine(locPath, t))))
                return true;
        }

        var modPath = Path.Combine(gamePath, "ChineseLocalMod");
        if (Directory.Exists(modPath) && Directory.EnumerateFileSystemEntries(modPath).Any())
            return true;

        return false;
    }
}
