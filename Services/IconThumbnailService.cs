using System.Collections.Concurrent;
using System.Runtime.InteropServices.WindowsRuntime;
using UnturnedAssistant.WinUI.Models;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace UnturnedAssistant.WinUI.Services;

/// <summary>
/// Lazily renders game-accurate orthographic 96x96 item icons via Direct3D 11
/// and caches them as lightweight PNGs on disk so list scrolling is instant and low-RAM.
/// </summary>
public sealed class IconThumbnailService
{
    /// <summary>
    /// Bump this whenever thumbnail rendering (camera angle, lighting, size) changes
    /// so stale cached PNGs on disk are automatically invalidated and regenerated.
    /// </summary>
    public const int CacheVersion = 2;

    private const int IconSize = 96;
    private readonly SemaphoreSlim _renderGate = new(1, 1);
    private readonly ConcurrentDictionary<string, bool> _failedKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly byte[] _scratchBgra = new byte[IconSize * IconSize * 4];

    public IconThumbnailService()
    {
        EnsureCacheVersion();
    }

    private void EnsureCacheVersion()
    {
        try
        {
            var dir = IconCacheDir;
            var versionFile = Path.Combine(dir, ".version");
            var expected = CacheVersion.ToString();
            if (File.Exists(versionFile) && File.ReadAllText(versionFile).Trim() == expected)
                return;

            foreach (var f in Directory.EnumerateFiles(dir, "*.png"))
            {
                try { File.Delete(f); } catch { }
            }
            File.WriteAllText(versionFile, expected);
        }
        catch { }
    }

    private static string IconCacheDir
    {
        get
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "UnturnedAssistantWinUI",
                "icon_cache");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public static string GetCachePath(UnturnedItem item)
    {
        var wid = string.IsNullOrWhiteSpace(item.WorkshopId) ? "base" : item.WorkshopId;
        var cat = item.Category == "vehicles" ? "v" : "i";
        return Path.Combine(IconCacheDir, $"{cat}_{wid}_{item.Id}.png");
    }

    public string? TryGetExistingIconPath(UnturnedItem item)
    {
        var path = GetCachePath(item);
        return File.Exists(path) ? path : null;
    }

    public async Task<string?> GetOrRenderIconPathAsync(UnturnedItem item, string? gamePath, CancellationToken ct = default)
    {
        var path = GetCachePath(item);
        if (File.Exists(path)) return path;
        if (_failedKeys.ContainsKey(path)) return null;

        await _renderGate.WaitAsync(ct);
        try
        {
            if (File.Exists(path)) return path;
            if (_failedKeys.ContainsKey(path)) return null;

            var rendered = await Task.Run(() =>
            {
                var model = App.ModelExtractor.ExtractModelForItem(item, gamePath);
                if (model is null) return false;

                App.ModelRenderer.RenderToBgra(
                    model,
                    _scratchBgra,
                    IconSize,
                    IconSize,
                    yawRadians: 0f,
                    pitchRadians: 0f,
                    zoom: 1.0f,
                    orthographic: true);
                return true;
            }, ct);

            if (!rendered)
            {
                _failedKeys[path] = true;
                return null;
            }

            await SaveBgraAsPngAsync(_scratchBgra, IconSize, IconSize, path);
            return path;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch
        {
            _failedKeys[path] = true;
            return null;
        }
        finally
        {
            _renderGate.Release();
        }
    }

    public void ClearCache()
    {
        _failedKeys.Clear();
        try
        {
            if (Directory.Exists(IconCacheDir))
            {
                foreach (var f in Directory.EnumerateFiles(IconCacheDir, "*.png"))
                {
                    try { File.Delete(f); } catch { }
                }
            }
        }
        catch { }
    }

    private static async Task SaveBgraAsPngAsync(byte[] bgra, int width, int height, string filePath)
    {
        using var mem = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, mem);
        encoder.SetPixelData(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Straight,
            (uint)width,
            (uint)height,
            96,
            96,
            bgra);
        await encoder.FlushAsync();

        var bytes = new byte[mem.Size];
        mem.Seek(0);
        await mem.ReadAsync(bytes.AsBuffer(), (uint)bytes.Length, InputStreamOptions.None);

        var tmp = filePath + ".tmp";
        await File.WriteAllBytesAsync(tmp, bytes);
        File.Move(tmp, filePath, overwrite: true);
    }
}
