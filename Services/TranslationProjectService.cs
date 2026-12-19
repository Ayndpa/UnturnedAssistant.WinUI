using System.IO.Compression;
using System.Text;
using System.Text.Json;
using UnturnedAssistant.WinUI.Models;

namespace UnturnedAssistant.WinUI.Services;

public sealed class TranslationProjectService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
    };

    private static readonly UTF8Encoding Utf8Bom = new(encoderShouldEmitUTF8Identifier: true);

    private readonly object _ioLock = new();

    public string ProjectsDirectory
    {
        get
        {
            var dir = Path.Combine(App.Settings.DataDirectory, "translation_projects");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    private string GetProjectFilePath(string projectId) =>
        Path.Combine(ProjectsDirectory, $"{projectId}.json");

    private string UsageLogFilePath =>
        Path.Combine(App.Settings.DataDirectory, "ai_usage_history.json");

    public List<AiUsageLogEntry> LoadUsageHistory()
    {
        lock (_ioLock)
        {
            try
            {
                if (!File.Exists(UsageLogFilePath)) return [];
                var json = File.ReadAllText(UsageLogFilePath);
                return JsonSerializer.Deserialize<List<AiUsageLogEntry>>(json, JsonOptions) ?? [];
            }
            catch
            {
                return [];
            }
        }
    }

    public void AppendUsageLog(AiUsageLogEntry entry)
    {
        lock (_ioLock)
        {
            var list = LoadUsageHistory();
            list.Add(entry);
            if (list.Count > 2000)
                list.RemoveRange(0, list.Count - 2000);

            var tmp = UsageLogFilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(list, JsonOptions), Encoding.UTF8);
            File.Move(tmp, UsageLogFilePath, overwrite: true);
        }
    }

    public void ClearUsageHistory(IEnumerable<TranslationProject> projects)
    {
        lock (_ioLock)
        {
            if (File.Exists(UsageLogFilePath))
                File.Delete(UsageLogFilePath);

            foreach (var p in projects)
            {
                p.PromptTokens = 0;
                p.CompletionTokens = 0;
                p.TotalTokens = 0;
                p.ApiRequests = 0;
                p.SuccessfulRequests = 0;
                p.FailedRequests = 0;
                SaveProject(p);
            }
        }
    }

    public static string GetEntryDirectory(TranslationProject project, TranslationProjectEntry entry)
    {
        if (string.IsNullOrEmpty(entry.RelativeDir) || entry.RelativeDir == ".")
            return project.SourceDir;

        var osRel = entry.RelativeDir.Replace('/', Path.DirectorySeparatorChar);
        return Path.Combine(project.SourceDir, osRel);
    }

    public static string GetEntryTargetFile(TranslationProject project, TranslationProjectEntry entry) =>
        Path.Combine(GetEntryDirectory(project, entry), "Schinese.dat");

    public List<TranslationProject> LoadAllProjects()
    {
        var list = new List<TranslationProject>();
        try
        {
            foreach (var file in Directory.EnumerateFiles(ProjectsDirectory, "*.json"))
            {
                try
                {
                    var json = File.ReadAllText(file);
                    var proj = JsonSerializer.Deserialize<TranslationProject>(json, JsonOptions);
                    if (proj is not null && !string.IsNullOrWhiteSpace(proj.Id))
                    {
                        list.Add(proj);
                    }
                }
                catch
                {
                    // Skip unreadable project files
                }
            }
        }
        catch { }

        return list.OrderByDescending(p => p.UpdatedAtUtc).ToList();
    }

    public void SaveProject(TranslationProject project)
    {
        lock (_ioLock)
        {
            project.UpdatedAtUtc = DateTime.UtcNow;
            var path = GetProjectFilePath(project.Id);
            var tmp = path + ".tmp";
            var json = JsonSerializer.Serialize(project, JsonOptions);
            File.WriteAllText(tmp, json, Encoding.UTF8);
            File.Move(tmp, path, overwrite: true);
        }
    }

    public void DeleteProject(string projectId)
    {
        lock (_ioLock)
        {
            var path = GetProjectFilePath(projectId);
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    public async Task<TranslationProject> CreateProjectAsync(string name, string sourceDir)
    {
        var normalizedDir = Path.GetFullPath(sourceDir.Trim());
        var scanned = await App.AiTranslation.ScanMissingTranslationsAsync(normalizedDir);

        var project = new TranslationProject
        {
            Name = string.IsNullOrWhiteSpace(name)
                ? Path.GetFileName(normalizedDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
                : name.Trim(),
            SourceDir = normalizedDir,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow,
            Entries = scanned.Select(item => ToProjectEntry(normalizedDir, item)).ToList(),
        };

        if (string.IsNullOrWhiteSpace(project.Name))
            project.Name = "未命名翻译项目";

        SaveProject(project);
        return project;
    }

    public async Task<int> RescanProjectAsync(TranslationProject project)
    {
        var scanned = await App.AiTranslation.ScanMissingTranslationsAsync(project.SourceDir);
        var existingByRel = project.Entries.ToDictionary(e => e.RelativeDir, StringComparer.OrdinalIgnoreCase);

        var added = 0;
        foreach (var item in scanned)
        {
            var entry = ToProjectEntry(project.SourceDir, item);
            if (!existingByRel.ContainsKey(entry.RelativeDir))
            {
                project.Entries.Add(entry);
                existingByRel[entry.RelativeDir] = entry;
                added++;
            }
        }

        SaveProject(project);
        return added;
    }

    private static TranslationProjectEntry ToProjectEntry(string sourceDir, MissingTranslationItem item)
    {
        var rel = Path.GetRelativePath(sourceDir, item.DirPath).Replace('\\', '/');
        if (rel == ".") rel = string.Empty;

        return new TranslationProjectEntry
        {
            RelativeDir = rel,
            DirName = item.DirName,
            Fields = item.Fields,
            Status = "pending",
        };
    }

    public void CaptureBackupIfNeeded(TranslationProject project, TranslationProjectEntry entry)
    {
        if (entry.TranslatedAtUtc is not null) return;

        var targetFile = GetEntryTargetFile(project, entry);
        if (File.Exists(targetFile))
        {
            entry.HadExistingFileBeforeWrite = true;
            entry.OriginalFileContent = File.ReadAllText(targetFile);
        }
        else
        {
            entry.HadExistingFileBeforeWrite = false;
            entry.OriginalFileContent = null;
        }
    }

    public bool RestoreEntry(TranslationProject project, TranslationProjectEntry entry, bool saveProject = true)
    {
        var targetFile = GetEntryTargetFile(project, entry);
        var changed = false;

        if (entry.HadExistingFileBeforeWrite && entry.OriginalFileContent is not null)
        {
            var dir = Path.GetDirectoryName(targetFile);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(targetFile, entry.OriginalFileContent, Utf8Bom);
            changed = true;
        }
        else if (File.Exists(targetFile))
        {
            File.Delete(targetFile);
            changed = true;
        }

        if (entry.Status == "done" || changed)
        {
            entry.Status = "pending";
            entry.Error = null;
            entry.TranslatedAtUtc = null;
            if (saveProject) SaveProject(project);
            return true;
        }

        return false;
    }

    public int RestoreProject(TranslationProject project)
    {
        var restoredCount = 0;
        foreach (var entry in project.Entries)
        {
            if (entry.Status == "done" || entry.TranslatedAtUtc is not null)
            {
                if (RestoreEntry(project, entry, saveProject: false))
                {
                    restoredCount++;
                }
            }
        }

        SaveProject(project);
        return restoredCount;
    }

    public async Task<int> ExportProjectToZipAsync(TranslationProject project, string zipPath)
    {
        return await Task.Run(() =>
        {
            var doneEntries = project.Entries.Where(e => e.Status == "done").ToList();
            if (doneEntries.Count == 0) return 0;

            var tmpZip = zipPath + ".tmp";
            if (File.Exists(tmpZip)) File.Delete(tmpZip);

            var exported = 0;
            using (var fs = new FileStream(tmpZip, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var archive = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                foreach (var entry in doneEntries)
                {
                    string? content = null;
                    var diskFile = GetEntryTargetFile(project, entry);
                    if (File.Exists(diskFile))
                    {
                        content = File.ReadAllText(diskFile);
                    }
                    else if (!string.IsNullOrWhiteSpace(entry.TranslatedContent))
                    {
                        content = entry.TranslatedContent.TrimEnd() + "\n";
                    }

                    if (string.IsNullOrWhiteSpace(content)) continue;

                    var entryName = string.IsNullOrEmpty(entry.RelativeDir)
                        ? "Schinese.dat"
                        : $"{entry.RelativeDir.Trim('/')}/Schinese.dat";

                    var zipEntry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
                    using var entryStream = zipEntry.Open();
                    var bytes = Utf8Bom.GetBytes(content);
                    entryStream.Write(bytes, 0, bytes.Length);
                    exported++;
                }
            }

            if (exported > 0)
            {
                File.Move(tmpZip, zipPath, overwrite: true);
            }
            else if (File.Exists(tmpZip))
            {
                File.Delete(tmpZip);
            }

            return exported;
        });
    }
}
