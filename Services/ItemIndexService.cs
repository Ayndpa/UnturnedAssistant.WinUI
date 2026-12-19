using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using UnturnedAssistant.WinUI.Models;

namespace UnturnedAssistant.WinUI.Services;

public sealed class ItemIndexService
{
    private const uint CurrentIndexVersion = 1;

    private static readonly HashSet<string> SkipDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "Documentation", "Scripts", "Bundles", ".git", "Source", "Trees", "Nodes", "Objects",
    };

    private static readonly HashSet<string> TranslationStems = new(StringComparer.OrdinalIgnoreCase)
    {
        "english", "chinese", "simplified_chinese", "schinese",
        "german", "spanish", "french", "russian", "japanese",
        "brazilian", "portuguese", "turkish",
    };

    private readonly ConcurrentDictionary<string, Dictionary<string, string>> _iconPathCache = new();
    private string CacheFilePath => Path.Combine(App.Settings.DataDirectory, "item_index_v1.json");

    public (bool Success, string Message) VerifyUnturnedPath(string gamePath)
    {
        if (string.IsNullOrWhiteSpace(gamePath))
            return (false, "请配置 Unturned 根目录。");

        var bundlesPath = Path.Combine(gamePath, "Bundles");
        return Directory.Exists(bundlesPath)
            ? (true, "路径验证成功！已检测到 Bundles 目录。")
            : (false, "路径验证失败：未检测到 Bundles 文件夹，请确认是否为 Unturned 根目录。");
    }

    private static string? ExtractWorkshopId(string filePath)
    {
        var parts = filePath.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i <= parts.Length - 4; i++)
        {
            if (parts[i].Equals("workshop", StringComparison.OrdinalIgnoreCase)
                && parts[i + 1].Equals("content", StringComparison.OrdinalIgnoreCase)
                && parts[i + 2] == "304930")
            {
                var id = parts[i + 3];
                if (!string.IsNullOrEmpty(id) && id.All(char.IsAsciiDigit))
                    return id;
            }
        }
        return null;
    }

    private static void CollectDatFiles(string dir, List<string> output, bool isRoot = false)
    {
        try
        {
            if (!isRoot)
            {
                var name = Path.GetFileName(dir);
                if (SkipDirectories.Contains(name)) return;
            }

            foreach (var file in Directory.EnumerateFiles(dir, "*.dat"))
            {
                var stem = Path.GetFileNameWithoutExtension(file);
                if (!string.IsNullOrEmpty(stem) && !TranslationStems.Contains(stem))
                {
                    output.Add(file);
                }
            }

            foreach (var sub in Directory.EnumerateDirectories(dir))
            {
                CollectDatFiles(sub, output, isRoot: false);
            }
        }
        catch
        {
            // Skip inaccessible directories
        }
    }

    public async Task<List<UnturnedItem>> ScanUnturnedDirectoryAsync(
        string gamePath,
        IEnumerable<string> extraPaths,
        string preferredLang = "Chinese",
        IProgress<IndexingProgress>? progress = null,
        CancellationToken ct = default)
    {
        return await Task.Run(() =>
        {
            var bundlesPath = Path.Combine(gamePath, "Bundles");
            var scanTargets = new List<string>();

            if (Directory.Exists(bundlesPath))
            {
                var itemsPath = Path.Combine(bundlesPath, "Items");
                var vehiclesPath = Path.Combine(bundlesPath, "Vehicles");
                if (Directory.Exists(itemsPath)) scanTargets.Add(itemsPath);
                if (Directory.Exists(vehiclesPath)) scanTargets.Add(vehiclesPath);
            }

            foreach (var extra in extraPaths)
            {
                if (!string.IsNullOrWhiteSpace(extra) && Directory.Exists(extra))
                    scanTargets.Add(extra);
            }

            if (scanTargets.Count == 0)
                throw new InvalidOperationException("未找到有效的扫描目录，请确保路径正确。");

            var parentDirOfGame = Directory.GetParent(gamePath)?.FullName;
            string? modPath = null;
            if (!string.IsNullOrEmpty(parentDirOfGame))
            {
                var candidate = Path.Combine(parentDirOfGame, "ChineseLocalMod");
                if (Directory.Exists(candidate)) modPath = candidate;
            }

            var datFiles = new List<string>();
            foreach (var target in scanTargets)
            {
                CollectDatFiles(target, datFiles, isRoot: true);
            }

            var total = datFiles.Count;
            var processed = 0;
            var lastReportTicks = Stopwatch.GetTimestamp();
            var progressLock = new object();
            var itemsBag = new ConcurrentBag<UnturnedItem>();

            Parallel.ForEach(datFiles, new ParallelOptions { CancellationToken = ct }, path =>
            {
                var parentDir = Path.GetDirectoryName(path);
                if (string.IsNullOrEmpty(parentDir)) return;

                var (guid, blueprints, props) = DatParser.ParseDatFileWithBlueprints(path);
                if (!props.TryGetValue("ID", out var idStr) || !uint.TryParse(idStr.Trim(), out var id))
                    return;

                foreach (var bp in blueprints)
                {
                    foreach (var inp in bp.Inputs)
                    {
                        if (inp.IdOrGuid.Equals("this", StringComparison.OrdinalIgnoreCase))
                            inp.IdOrGuid = id.ToString();
                    }
                    foreach (var outp in bp.Outputs)
                    {
                        if (outp.IdOrGuid.Equals("this", StringComparison.OrdinalIgnoreCase))
                            outp.IdOrGuid = id.ToString();
                    }
                }

                var nameDesc = DatParser.LoadItemNameAndDesc(parentDir, bundlesPath, preferredLang, modPath);
                if (nameDesc is null) return;
                var (name, desc) = nameDesc.Value;

                var current = Interlocked.Increment(ref processed);
                if (progress is not null)
                {
                    var now = Stopwatch.GetTimestamp();
                    var elapsedMs = (now - Interlocked.Read(ref lastReportTicks)) * 1000.0 / Stopwatch.Frequency;
                    if (elapsedMs > 100 || current == total)
                    {
                        lock (progressLock)
                        {
                            Interlocked.Exchange(ref lastReportTicks, now);
                            progress.Report(new IndexingProgress
                            {
                                Current = current,
                                Total = total,
                                Message = name,
                            });
                        }
                    }
                }

                var rawType = props.GetValueOrDefault("Type", string.Empty).ToLowerInvariant();
                if (rawType == "spawn") return;

                var category = DatParser.MapTypeToCategory(rawType);
                if (category is null)
                {
                    var lowerParent = parentDir.ToLowerInvariant();
                    if (lowerParent.Contains(@"bundles\vehicles") || lowerParent.Contains("bundles/vehicles"))
                        category = "vehicles";
                }
                if (category is null) return;

                itemsBag.Add(new UnturnedItem
                {
                    Id = id,
                    Guid = guid,
                    Name = name,
                    Category = category,
                    Description = desc,
                    Rarity = props.GetValueOrDefault("Rarity", "Common"),
                    Blueprints = blueprints.Count == 0 ? null : blueprints,
                    WorkshopId = ExtractWorkshopId(path),
                    SourceDir = parentDir,
                });
            });

            var sorted = itemsBag.OrderBy(i => i.Id).ToList();
            SaveCachedIndex(sorted);

            progress?.Report(new IndexingProgress
            {
                Current = total,
                Total = total,
                Message = "索引构建完成！",
            });

            return sorted;
        }, ct);
    }

    public List<UnturnedItem>? LoadCachedIndex()
    {
        try
        {
            if (!File.Exists(CacheFilePath)) return null;
            var json = File.ReadAllText(CacheFilePath);
            var cache = JsonSerializer.Deserialize<ItemIndexCache>(json);
            if (cache is not null && cache.Version == CurrentIndexVersion)
                return cache.Items;
        }
        catch
        {
            // Ignore invalid cache
        }
        return null;
    }

    public void SaveCachedIndex(List<UnturnedItem> items)
    {
        try
        {
            Directory.CreateDirectory(App.Settings.DataDirectory);
            var cache = new ItemIndexCache
            {
                Version = CurrentIndexVersion,
                Items = items,
            };
            var json = JsonSerializer.Serialize(cache);
            File.WriteAllText(CacheFilePath, json);
        }
        catch
        {
            // Ignore cache write errors
        }
    }

    // ── Icon Resolution ───────────────────────────────────────────────────────

    private static string NormalizeGuid(string guid) =>
        guid.Trim().Trim('{', '}').Replace("-", "", StringComparison.Ordinal).ToLowerInvariant();

    private static Dictionary<string, string> BuildIconPathCache(string searchPath, bool isVehicle)
    {
        var cache = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!Directory.Exists(searchPath)) return cache;

        try
        {
            foreach (var file in Directory.EnumerateFiles(searchPath, "*.png", SearchOption.AllDirectories))
            {
                var stem = Path.GetFileNameWithoutExtension(file).ToLowerInvariant().Replace("-", "", StringComparison.Ordinal);
                if (string.IsNullOrEmpty(stem)) continue;

                cache.TryAdd(stem, file);

                var underscore = stem.IndexOf('_');
                if (underscore > 0) cache.TryAdd(stem[..underscore], file);

                var dash = stem.IndexOf('-');
                if (dash > 0) cache.TryAdd(stem[..dash], file);

                if (isVehicle && stem.Length > 32)
                {
                    cache.TryAdd(stem[..32], file);
                }
            }
        }
        catch
        {
            // Ignore directory errors
        }

        return cache;
    }

    public string? ResolveItemIcon(string? gamePath, string? guid, bool isVehicle)
    {
        if (string.IsNullOrWhiteSpace(gamePath) || string.IsNullOrWhiteSpace(guid))
            return null;

        var subFolder = isVehicle ? "Vehicles" : "Items";
        var searchPath = Path.Combine(gamePath, "Extras", subFolder);
        if (!Directory.Exists(searchPath)) return null;

        var cacheKey = $"{gamePath}|{subFolder}";
        var map = _iconPathCache.GetOrAdd(cacheKey, _ => BuildIconPathCache(searchPath, isVehicle));
        var normalized = NormalizeGuid(guid);
        return map.GetValueOrDefault(normalized);
    }

    public void ClearIconCache(string gamePath)
    {
        _iconPathCache.TryRemove($"{gamePath}|Items", out _);
        _iconPathCache.TryRemove($"{gamePath}|Vehicles", out _);
    }

    // ── Game Image Indexing Module ────────────────────────────────────────────

    public bool IsImageIndexModuleInstalled(string? gamePath)
    {
        if (string.IsNullOrWhiteSpace(gamePath)) return false;
        return Directory.Exists(Path.Combine(gamePath, "Modules", "UnturnedImages"));
    }

    public Task RemoveImageIndexModuleAsync(string gamePath)
    {
        return Task.Run(() =>
        {
            var moduleDir = Path.Combine(gamePath, "Modules", "UnturnedImages");
            if (Directory.Exists(moduleDir))
                Directory.Delete(moduleDir, recursive: true);
            ClearIconCache(gamePath);
        });
    }

    public async Task IndexGameImagesAsync(string gamePath)
    {
        await Task.Run(() =>
        {
            var unturnedExe = Path.Combine(gamePath, "Unturned.exe");
            if (!File.Exists(unturnedExe))
                throw new InvalidOperationException("未找到 Unturned.exe，请确保路径正确并指向 Unturned 根目录。");

            var zipPath = Path.Combine(AppContext.BaseDirectory, "Assets", "UnturnedImages.zip");
            if (!File.Exists(zipPath))
                throw new InvalidOperationException("助手内未找到 Assets\\UnturnedImages.zip 资源文件。");

            var modulesDir = Path.Combine(gamePath, "Modules");
            var moduleDir = Path.Combine(modulesDir, "UnturnedImages");
            if (Directory.Exists(moduleDir))
                Directory.Delete(moduleDir, recursive: true);

            Directory.CreateDirectory(modulesDir);
            ZipFile.ExtractToDirectory(zipPath, modulesDir, overwriteFiles: true);

            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = unturnedExe,
                Arguments = "-nobattleye",
                WorkingDirectory = gamePath,
                UseShellExecute = true,
            }) ?? throw new InvalidOperationException("启动游戏失败。");

            process.WaitForExit();

            var errorLogPath = Path.Combine(gamePath, "Extras", "export_error.log");
            string? exportError = null;
            if (File.Exists(errorLogPath))
            {
                exportError = File.ReadAllText(errorLogPath);
                try { File.Delete(errorLogPath); } catch { }
            }

            if (Directory.Exists(moduleDir))
            {
                try { Directory.Delete(moduleDir, recursive: true); } catch { }
            }

            ClearIconCache(gamePath);

            if (!string.IsNullOrEmpty(exportError))
                throw new InvalidOperationException($"图片导出过程中发生严重错误：\n{exportError}");
        });
    }
}
