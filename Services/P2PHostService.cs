using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace UnturnedAssistant.WinUI.Services;

public sealed class P2PHostConfig
{
    public int Mode { get; set; } = 2; // 0=Solo, 1=Lan, 2=Friends, 3=Code
    public int MaxPlayers { get; set; } = 8;
    public string Password { get; set; } = string.Empty;
    public int Port { get; set; } = 27015;
    public bool PvP { get; set; } = true;
}

public sealed class P2PHostRemoteFile
{
    public required string Name { get; init; }
    public required string Sha { get; init; }
    public required long Size { get; init; }
    public required string DownloadUrl { get; init; }
}

public sealed class P2PHostRemoteInfo
{
    public string CommitSha { get; init; } = "main";
    public string? CommitMessage { get; init; }
    public string? UpdatedAt { get; init; }
    public List<P2PHostRemoteFile> Files { get; init; } = [];
}

public sealed class P2PHostSyncCheck
{
    public int TotalFiles { get; init; }
    public int UpToDateFiles { get; init; }
    public List<P2PHostRemoteFile> OutdatedOrMissing { get; init; } = [];
    public bool IsUpToDate => TotalFiles > 0 && OutdatedOrMissing.Count == 0;
}

public sealed class P2PHostLocalStatus
{
    public bool IsInstalled { get; init; }
    public string ModuleDir { get; init; } = string.Empty;
    public string? ModuleVersion { get; init; }
    public bool HasUnturnedExe { get; init; }
}

public sealed class P2PHostService
{
    public const string RepoUrl = "https://github.com/Ayndpa/UnturnedP2P";
    public const string WorkshopUrl = "https://steamcommunity.com/sharedfiles/filedetails/?id=3850625562";
    private const string DistContentsApiUrl = "https://api.github.com/repos/Ayndpa/UnturnedP2P/contents/dist/P2PHost";
    private const string MainCommitApiUrl = "https://api.github.com/repos/Ayndpa/UnturnedP2P/commits?path=dist/P2PHost&per_page=1";

    private static readonly HttpClient Http = CreateHttpClient();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("unturned-assistant-winui/1.0");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    public static string GetModuleDir(string gamePath) =>
        Path.Combine(gamePath, "Modules", "P2PHost");

    public static string GetConfigPath(string gamePath) =>
        Path.Combine(GetModuleDir(gamePath), "config.json");

    /// <summary>
    /// Computes the exact Git blob SHA-1 hash matching GitHub Contents API's "sha" field.
    /// </summary>
    public static string ComputeGitBlobSha(byte[] data)
    {
        var header = Encoding.ASCII.GetBytes($"blob {data.Length}\0");
        using var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        sha1.AppendData(header);
        sha1.AppendData(data);
        return Convert.ToHexString(sha1.GetHashAndReset()).ToLowerInvariant();
    }

    public P2PHostLocalStatus GetLocalStatus(string? gamePath)
    {
        if (string.IsNullOrWhiteSpace(gamePath) || !Directory.Exists(gamePath))
        {
            return new P2PHostLocalStatus { IsInstalled = false, HasUnturnedExe = false };
        }

        var moduleDir = GetModuleDir(gamePath);
        var moduleFile = Path.Combine(moduleDir, "P2PHost.module");
        var dllFile = Path.Combine(moduleDir, "P2PHost.dll");
        var installed = File.Exists(moduleFile) && File.Exists(dllFile);

        string? moduleVersion = null;
        if (File.Exists(moduleFile))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(moduleFile));
                if (doc.RootElement.TryGetProperty("Version", out var vp))
                    moduleVersion = vp.GetString();
            }
            catch { }
        }

        return new P2PHostLocalStatus
        {
            IsInstalled = installed,
            ModuleDir = moduleDir,
            ModuleVersion = moduleVersion,
            HasUnturnedExe = File.Exists(Path.Combine(gamePath, "Unturned.exe")),
        };
    }

    public async Task<P2PHostRemoteInfo> FetchLatestRemoteInfoAsync(CancellationToken ct = default)
    {
        var commitSha = "main";
        string? commitDate = null;
        string? commitMsg = null;

        try
        {
            var commitJson = await Http.GetStringAsync(MainCommitApiUrl, ct);
            using var cDoc = JsonDocument.Parse(commitJson);
            if (cDoc.RootElement.ValueKind == JsonValueKind.Array && cDoc.RootElement.GetArrayLength() > 0)
            {
                var first = cDoc.RootElement[0];
                if (first.TryGetProperty("sha", out var shaEl) && shaEl.GetString() is string sha && sha.Length >= 7)
                    commitSha = sha[..7];
                if (first.TryGetProperty("commit", out var cEl))
                {
                    if (cEl.TryGetProperty("message", out var mEl) && mEl.GetString() is string msg)
                        commitMsg = msg.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
                    if (cEl.TryGetProperty("committer", out var commEl) && commEl.TryGetProperty("date", out var dateEl))
                        commitDate = dateEl.GetString();
                }
            }
        }
        catch { }

        var contentsJson = await Http.GetStringAsync(DistContentsApiUrl, ct);
        using var dirDoc = JsonDocument.Parse(contentsJson);
        var files = new List<P2PHostRemoteFile>();

        if (dirDoc.RootElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in dirDoc.RootElement.EnumerateArray())
            {
                var type = entry.TryGetProperty("type", out var tp) ? tp.GetString() : null;
                var fileName = entry.TryGetProperty("name", out var fn) ? fn.GetString() : null;
                var sha = entry.TryGetProperty("sha", out var sh) ? sh.GetString() : null;
                var size = entry.TryGetProperty("size", out var sz) && sz.TryGetInt64(out var s) ? s : 0;
                var dlUrl = entry.TryGetProperty("download_url", out var dl) ? dl.GetString() : null;

                if (type == "file" && !string.IsNullOrEmpty(fileName) && !string.IsNullOrEmpty(sha) && !string.IsNullOrEmpty(dlUrl))
                {
                    files.Add(new P2PHostRemoteFile
                    {
                        Name = fileName,
                        Sha = sha,
                        Size = size,
                        DownloadUrl = dlUrl,
                    });
                }
            }
        }

        if (files.Count == 0)
            throw new InvalidOperationException("未能在 GitHub dist/P2PHost 目录中找到可用文件。");

        return new P2PHostRemoteInfo
        {
            CommitSha = commitSha,
            CommitMessage = commitMsg,
            UpdatedAt = commitDate,
            Files = files,
        };
    }

    public Task<P2PHostSyncCheck> CompareWithLocalAsync(string? gamePath, P2PHostRemoteInfo remote)
    {
        return Task.Run(() =>
        {
            if (string.IsNullOrWhiteSpace(gamePath) || !Directory.Exists(gamePath))
            {
                return new P2PHostSyncCheck
                {
                    TotalFiles = remote.Files.Count,
                    UpToDateFiles = 0,
                    OutdatedOrMissing = remote.Files.ToList(),
                };
            }

            var moduleDir = GetModuleDir(gamePath);
            var upToDate = 0;
            var outdated = new List<P2PHostRemoteFile>();

            foreach (var rf in remote.Files)
            {
                var localPath = Path.Combine(moduleDir, rf.Name);
                if (File.Exists(localPath))
                {
                    try
                    {
                        var bytes = File.ReadAllBytes(localPath);
                        if (bytes.Length == rf.Size
                            && string.Equals(ComputeGitBlobSha(bytes), rf.Sha, StringComparison.OrdinalIgnoreCase))
                        {
                            upToDate++;
                            continue;
                        }
                    }
                    catch { }
                }

                outdated.Add(rf);
            }

            return new P2PHostSyncCheck
            {
                TotalFiles = remote.Files.Count,
                UpToDateFiles = upToDate,
                OutdatedOrMissing = outdated,
            };
        });
    }

    public async Task<int> SyncFromDistAsync(
        string gamePath,
        P2PHostRemoteInfo remote,
        bool forceAll = false,
        IProgress<(double Percent, string Status)>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(gamePath) || !Directory.Exists(gamePath))
            throw new DirectoryNotFoundException("Unturned 游戏目录不存在，请先在系统设置中配置正确路径。");

        var moduleDir = GetModuleDir(gamePath);
        Directory.CreateDirectory(moduleDir);

        List<P2PHostRemoteFile> targets;
        if (forceAll)
        {
            targets = remote.Files;
        }
        else
        {
            var check = await CompareWithLocalAsync(gamePath, remote);
            targets = check.OutdatedOrMissing;
        }

        if (targets.Count == 0)
        {
            progress?.Report((100, "所有文件 SHA 校验一致，已是最新版本"));
            return 0;
        }

        var total = targets.Count;
        for (var i = 0; i < total; i++)
        {
            ct.ThrowIfCancellationRequested();
            var rf = targets[i];
            var pct = 5.0 + (i * 90.0 / total);
            progress?.Report((pct, $"正在下载并校验 ({i + 1}/{total})：{rf.Name}"));

            var data = await Http.GetByteArrayAsync(rf.DownloadUrl, ct);
            var actualSha = ComputeGitBlobSha(data);
            if (!string.Equals(actualSha, rf.Sha, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"文件 {rf.Name} SHA 校验失败（期望 {rf.Sha[..8]}，实际 {actualSha[..8]}）");
            }

            var dest = Path.Combine(moduleDir, rf.Name);
            var tmp = dest + ".tmp";
            await File.WriteAllBytesAsync(tmp, data, ct);
            File.Move(tmp, dest, overwrite: true);
        }

        progress?.Report((100, $"已同步 {total} 个文件（SHA 校验通过）"));
        return total;
    }

    public void Uninstall(string gamePath)
    {
        var moduleDir = GetModuleDir(gamePath);
        if (Directory.Exists(moduleDir))
        {
            Directory.Delete(moduleDir, recursive: true);
        }
    }

    public P2PHostConfig LoadConfig(string gamePath)
    {
        try
        {
            var path = GetConfigPath(gamePath);
            if (File.Exists(path))
            {
                var cfg = JsonSerializer.Deserialize<P2PHostConfig>(File.ReadAllText(path), JsonOptions);
                if (cfg is not null) return cfg;
            }
        }
        catch { }

        return new P2PHostConfig();
    }

    public void SaveConfig(string gamePath, P2PHostConfig config)
    {
        var dir = GetModuleDir(gamePath);
        Directory.CreateDirectory(dir);
        config.MaxPlayers = Math.Clamp(config.MaxPlayers, 2, 24);
        config.Port = Math.Clamp(config.Port, 1024, 65535);
        File.WriteAllText(GetConfigPath(gamePath), JsonSerializer.Serialize(config, JsonOptions), Encoding.UTF8);
    }

    public void LaunchWithoutBattlEye(string gamePath)
    {
        var exePath = Path.Combine(gamePath, "Unturned.exe");
        if (!File.Exists(exePath))
            throw new FileNotFoundException($"未找到 Unturned.exe：{exePath}");

        Process.Start(new ProcessStartInfo
        {
            FileName = exePath,
            WorkingDirectory = gamePath,
            UseShellExecute = true,
        });
    }
}
