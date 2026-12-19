using System.Diagnostics;
using System.Text.Json;
using Microsoft.Win32;
using UnturnedAssistant.WinUI.Models;

namespace UnturnedAssistant.WinUI.Services;

public sealed class SystemOptimizationService
{
    private const string ImePolicySubKeyChs = @"Software\Policies\Microsoft\InputMethod\Settings\CHS";

    // ── IME Compatibility ─────────────────────────────────────────────────────

    public Task<bool> CheckImeCompatibilityAsync()
    {
        return Task.Run(() =>
        {
            using var key = Registry.CurrentUser.OpenSubKey(ImePolicySubKeyChs);
            if (key is null) return false;
            var val = key.GetValue("ConfigureImeVersion");
            return val is int i && i == 1;
        });
    }

    public async Task SetImeCompatibilityAsync(bool enabled)
    {
        var psCommand = enabled
            ? "Start-Process powershell -ArgumentList '-NoProfile -WindowStyle Hidden -Command & { " +
              "reg add \"HKCU\\Software\\Policies\\Microsoft\\InputMethod\\Settings\\CHS\" /v ConfigureImeVersion /t REG_DWORD /d 1 /f; " +
              "reg add \"HKCU\\Software\\Policies\\Microsoft\\InputMethod\\Settings\\CHT\" /v ConfigureImeVersion /t REG_DWORD /d 1 /f " +
              "}' -Verb RunAs -WindowStyle Hidden -Wait"
            : "Start-Process powershell -ArgumentList '-NoProfile -WindowStyle Hidden -Command & { " +
              "reg delete \"HKCU\\Software\\Policies\\Microsoft\\InputMethod\\Settings\\CHS\" /v ConfigureImeVersion /f; " +
              "reg delete \"HKCU\\Software\\Policies\\Microsoft\\InputMethod\\Settings\\CHT\" /v ConfigureImeVersion /f " +
              "}' -Verb RunAs -WindowStyle Hidden -Wait";

        var (exitCode, _, stderr) = await RunHiddenProcessAsync("powershell", $"-NoProfile -WindowStyle Hidden -Command \"{psCommand.Replace("\"", "\\\"")}\"");
        if (exitCode != 0)
            throw new InvalidOperationException($"执行提权命令失败: {stderr}");
    }

    public async Task RestartImeAsync()
    {
        await Task.Run(async () =>
        {
            string[] processes = ["TextInputHost.exe", "ChsIME.exe", "ctfmon.exe"];
            foreach (var proc in processes)
            {
                await RunHiddenProcessAsync("taskkill", $"/f /im {proc}");
            }

            await Task.Delay(500);

            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var cacheDir = Path.Combine(
                localAppData,
                "Packages",
                "MicrosoftWindows.Client.CBS_cw5n1h2txyewy",
                "LocalState",
                "InputMethod");
            if (Directory.Exists(cacheDir))
            {
                try { Directory.Delete(cacheDir, recursive: true); } catch { }
            }

            await Task.Delay(300);

            var (exitCode, _, stderr) = await RunHiddenProcessAsync("cmd", "/c start ctfmon.exe");
            if (exitCode != 0)
                throw new InvalidOperationException($"启动 ctfmon.exe 失败: {stderr}");
        });
    }

    // ── PageFile Management ───────────────────────────────────────────────────

    public async Task<SystemPageFileStatus> GetPageFileStatusAsync()
    {
        return await Task.Run(async () =>
        {
            var disks = new List<DiskInfo>();
            long maxFree = 0;

            var fixedDrives = DriveInfo.GetDrives()
                .Where(d => d.DriveType == DriveType.Fixed && d.IsReady)
                .ToList();

            foreach (var d in fixedDrives)
            {
                if (d.AvailableFreeSpace > maxFree)
                    maxFree = d.AvailableFreeSpace;
            }

            foreach (var d in fixedDrives)
            {
                disks.Add(new DiskInfo
                {
                    DeviceId = d.Name.TrimEnd('\\'),
                    FreeSpaceGb = d.AvailableFreeSpace / 1_073_741_824.0,
                    TotalSizeGb = d.TotalSize / 1_073_741_824.0,
                    IsRecommended = d.AvailableFreeSpace == maxFree && maxFree > 0,
                });
            }

            const string pfCmd =
                "$auto = (Get-CimInstance Win32_ComputerSystem).AutomaticManagedPagefile; " +
                "$files = Get-CimInstance Win32_PageFileSetting | Select-Object Name, InitialSize, MaximumSize | ConvertTo-Json -Compress; " +
                "Write-Output ($auto.ToString() + '|' + $files)";

            var (_, stdout, _) = await RunHiddenProcessAsync(
                "powershell",
                $"-NoProfile -WindowStyle Hidden -Command \"{pfCmd}\"");

            var raw = stdout.Trim();
            var pipeIdx = raw.IndexOf('|');
            var autoStr = pipeIdx >= 0 ? raw[..pipeIdx] : raw;
            var pfJson = pipeIdx >= 0 ? raw[(pipeIdx + 1)..].Trim() : string.Empty;

            var automaticManaged = autoStr.Trim().Equals("true", StringComparison.OrdinalIgnoreCase);
            var pageFiles = new List<PageFileEntry>();

            if (!string.IsNullOrEmpty(pfJson) && !pfJson.Equals("null", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    using var doc = JsonDocument.Parse(pfJson);
                    if (doc.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var el in doc.RootElement.EnumerateArray())
                            pageFiles.Add(ParsePageFileElement(el));
                    }
                    else if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        pageFiles.Add(ParsePageFileElement(doc.RootElement));
                    }
                }
                catch
                {
                    // Ignore parse errors
                }
            }

            return new SystemPageFileStatus
            {
                AutomaticManaged = automaticManaged,
                PageFiles = pageFiles,
                Disks = disks,
            };
        });
    }

    private static PageFileEntry ParsePageFileElement(JsonElement el) => new()
    {
        Name = el.TryGetProperty("Name", out var n) ? n.GetString() ?? string.Empty : string.Empty,
        InitialSizeMb = el.TryGetProperty("InitialSize", out var i) && i.TryGetUInt64(out var iv) ? iv : 0,
        MaximumSizeMb = el.TryGetProperty("MaximumSize", out var m) && m.TryGetUInt64(out var mv) ? mv : 0,
    };

    public async Task SetCustomPageFileAsync()
    {
        string[] lines =
        [
            "$cs = Get-CimInstance Win32_ComputerSystem",
            "$cs.AutomaticManagedPagefile = $False",
            "Set-CimInstance -InputObject $cs",
            "$existing = Get-CimInstance Win32_PageFileSetting",
            "if ($existing) { $existing | Remove-CimInstance }",
            "$best = Get-CimInstance Win32_LogicalDisk -Filter 'DriveType=3' | Sort-Object FreeSpace -Descending | Select-Object -First 1",
            "$drive = $best.DeviceID",
            "$pfName = \"$drive\\pagefile.sys\"",
            "New-CimInstance -ClassName Win32_PageFileSetting -Property @{ Name = $pfName; InitialSize = 8192; MaximumSize = 8192 } | Out-Null",
            "exit 0",
        ];

        await RunElevatedPowerShellScriptAsync("ua_set_pagefile.ps1", string.Join("\r\n", lines), "设置虚拟内存失败");
    }

    public async Task SetAutomaticPageFileAsync()
    {
        string[] lines =
        [
            "$cs = Get-CimInstance Win32_ComputerSystem",
            "$cs.AutomaticManagedPagefile = $True",
            "Set-CimInstance -InputObject $cs",
            "exit 0",
        ];

        await RunElevatedPowerShellScriptAsync("ua_auto_pagefile.ps1", string.Join("\r\n", lines), "恢复自动管理失败");
    }

    private static async Task RunElevatedPowerShellScriptAsync(string fileName, string scriptContent, string errorPrefix)
    {
        var tmpPath = Path.Combine(Path.GetTempPath(), fileName);
        await File.WriteAllTextAsync(tmpPath, scriptContent);
        try
        {
            var cmd = $"Start-Process powershell -ArgumentList \"-NoProfile -ExecutionPolicy Bypass -File '{tmpPath}'\" -Verb RunAs -Wait";
            var (exitCode, _, stderr) = await RunHiddenProcessAsync("powershell", $"-NoProfile -WindowStyle Hidden -Command \"{cmd.Replace("\"", "\\\"")}\"");
            if (exitCode != 0)
                throw new InvalidOperationException($"{errorPrefix}: {stderr}");
        }
        finally
        {
            try { File.Delete(tmpPath); } catch { }
        }
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunHiddenProcessAsync(string fileName, string arguments)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            },
        };

        process.Start();
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();

        return (process.ExitCode, await stdoutTask, await stderrTask);
    }
}
