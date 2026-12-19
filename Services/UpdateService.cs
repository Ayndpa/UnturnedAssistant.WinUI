using System.Reflection;
using System.Text.Json;
using UnturnedAssistant.WinUI.Models;

namespace UnturnedAssistant.WinUI.Services;

public sealed class UpdateService
{
    public const string RepoUrl = "https://github.com/Ayndpa/UnturnedAssistant.WinUI";
    private const string ReleaseApiUrl = "https://api.github.com/repos/Ayndpa/UnturnedAssistant.WinUI/releases/latest";
    private const string ChangelogUrl = "https://raw.githubusercontent.com/Ayndpa/UnturnedAssistant.WinUI/refs/heads/main/CHANGELOG.md";

    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("UnturnedAssistantWinUI/1.0");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    public string CurrentVersion
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            return v is null ? "1.0.0" : $"{v.Major}.{v.Minor}.{v.Build}";
        }
    }

    public async Task<(bool IsNewer, RemoteVersionInfo? Latest)> CheckForUpdateAsync(CancellationToken ct = default)
    {
        var json = await Http.GetStringAsync(ReleaseApiUrl, ct);
        using var doc = JsonDocument.Parse(json);

        var tagName = doc.RootElement.TryGetProperty("tag_name", out var t) ? t.GetString() : null;
        if (string.IsNullOrWhiteSpace(tagName))
            return (false, null);

        var htmlUrl = doc.RootElement.TryGetProperty("html_url", out var u) ? u.GetString() : RepoUrl;
        var publishedAt = doc.RootElement.TryGetProperty("published_at", out var p) ? p.GetString() : null;

        string? changelog = doc.RootElement.TryGetProperty("body", out var b) ? b.GetString() : null;
        if (string.IsNullOrWhiteSpace(changelog))
        {
            try { changelog = await Http.GetStringAsync(ChangelogUrl, ct); } catch { }
        }

        var info = new RemoteVersionInfo
        {
            Version = tagName.TrimStart('v', 'V'),
            ReleaseUrl = htmlUrl,
            PublishedAt = publishedAt,
            Changelog = changelog,
        };

        var isNewer = CompareVersions(info.Version, CurrentVersion) > 0;
        return (isNewer, info);
    }

    public static int CompareVersions(string left, string right)
    {
        var lParts = left.TrimStart('v', 'V').Split('.').Select(p => int.TryParse(p, out var n) ? n : 0).ToArray();
        var rParts = right.TrimStart('v', 'V').Split('.').Select(p => int.TryParse(p, out var n) ? n : 0).ToArray();
        var len = Math.Max(lParts.Length, rParts.Length);
        for (var i = 0; i < len; i++)
        {
            var a = i < lParts.Length ? lParts[i] : 0;
            var b = i < rParts.Length ? rParts[i] : 0;
            if (a != b) return a.CompareTo(b);
        }
        return 0;
    }
}
