using System.Collections.Concurrent;
using System.Numerics;
using AssetsTools.NET.Extra;
using UnturnedAssistant.WinUI.Models;

namespace UnturnedAssistant.WinUI.Services;

public sealed partial class UnityModelExtractor : IDisposable
{
    private const int MaxCachedModels = 2;
    private const int MaxCachedTexturesPerBundle = 4;
    private const int MaxTextureDimension = 512;
    private static readonly TimeSpan IdleUnloadDelay = TimeSpan.FromSeconds(15);

    private sealed class MaterialAppearance
    {
        public Vector4 BaseColor { get; init; } = new(0.85f, 0.85f, 0.85f, 1f);
        public ExtractedTexture? AlbedoTexture { get; init; }
        public Vector2 TextureScale { get; init; } = Vector2.One;
        public Vector2 TextureOffset { get; init; } = Vector2.Zero;
    }

    private sealed class LruCache<TKey, TValue> where TKey : notnull
    {
        private readonly int _capacity;
        private readonly Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value)>> _map;
        private readonly LinkedList<(TKey Key, TValue Value)> _list = new();

        public LruCache(int capacity, IEqualityComparer<TKey>? comparer = null)
        {
            _capacity = capacity;
            _map = new Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value)>>(comparer);
        }

        public bool TryGet(TKey key, out TValue value)
        {
            if (_map.TryGetValue(key, out var node))
            {
                _list.Remove(node);
                _list.AddFirst(node);
                value = node.Value.Value;
                return true;
            }
            value = default!;
            return false;
        }

        public void Set(TKey key, TValue value)
        {
            if (_map.TryGetValue(key, out var existing))
            {
                _list.Remove(existing);
                _map.Remove(key);
            }

            var node = _list.AddFirst((key, value));
            _map[key] = node;

            while (_map.Count > _capacity && _list.Last is not null)
            {
                var last = _list.Last;
                _list.RemoveLast();
                _map.Remove(last.Value.Key);
            }
        }

        public void Clear()
        {
            _map.Clear();
            _list.Clear();
        }
    }

    private sealed class LoadedBundle : IDisposable
    {
        public required AssetsManager Manager { get; init; }
        public required AssetsFileInstance AssetsFile { get; init; }
        public required string AssetPrefix { get; init; }
        public required string BundleRootDir { get; init; }
        public required Dictionary<string, long> ContainerMap { get; init; }
        public readonly LruCache<long, ExtractedTexture?> TextureCache = new(MaxCachedTexturesPerBundle);
        public readonly object SyncLock = new();

        public void Dispose()
        {
            TextureCache.Clear();
            Manager.UnloadAll();
        }
    }

    private readonly ConcurrentDictionary<string, LoadedBundle?> _bundles = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Dictionary<string, string>> _dirIndexByGamePath = new(StringComparer.OrdinalIgnoreCase);
    private readonly LruCache<string, ExtractedModel?> _modelCache = new(MaxCachedModels, StringComparer.OrdinalIgnoreCase);
    private readonly object _modelCacheLock = new();
    private readonly Timer _idleUnloadTimer;

    public UnityModelExtractor()
    {
        _idleUnloadTimer = new Timer(_ => UnloadIdleBundles(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    private void TouchIdleTimer()
    {
        _idleUnloadTimer.Change(IdleUnloadDelay, Timeout.InfiniteTimeSpan);
    }

    public void UnloadIdleBundles()
    {
        var unloadedAny = false;
        foreach (var key in _bundles.Keys.ToList())
        {
            if (_bundles.TryRemove(key, out var bundle) && bundle is not null)
            {
                lock (bundle.SyncLock)
                {
                    bundle.Dispose();
                }
                unloadedAny = true;
            }
        }

        if (unloadedAny)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false);
        }
    }

    public ExtractedModel? ExtractModelForItem(UnturnedItem item, string? gamePath)
    {
        var cacheKey = $"{item.Id}|{item.Guid}|{item.SourceDir}";
        lock (_modelCacheLock)
        {
            if (_modelCache.TryGet(cacheKey, out var cached))
                return cached;
        }

        var extracted = ExtractModelCore(item, gamePath);
        lock (_modelCacheLock)
        {
            _modelCache.Set(cacheKey, extracted);
        }
        return extracted;
    }

    public void ClearCache()
    {
        lock (_modelCacheLock)
        {
            _modelCache.Clear();
        }
        foreach (var b in _bundles.Values)
        {
            if (b is not null)
            {
                lock (b.SyncLock)
                {
                    b.TextureCache.Clear();
                }
            }
        }
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false);
    }

    private ExtractedModel? ExtractModelCore(UnturnedItem item, string? gamePath)
    {
        var effectiveSourceDir = item.SourceDir;
        if (string.IsNullOrWhiteSpace(effectiveSourceDir) || !Directory.Exists(effectiveSourceDir))
        {
            effectiveSourceDir = ResolveSourceDirFallback(item, gamePath);
            if (!string.IsNullOrEmpty(effectiveSourceDir))
                item.SourceDir = effectiveSourceDir;
        }

        var bundleInfo = ResolveMasterBundle(effectiveSourceDir, gamePath);
        if (bundleInfo is null) return null;

        var bundle = GetOrLoadBundle(bundleInfo.Value.BundlePath, bundleInfo.Value.AssetPrefix, bundleInfo.Value.RootDir);
        if (bundle is null) return null;

        lock (bundle.SyncLock)
        {
            TouchIdleTimer();
            var prefabPathId = FindPrefabForItem(bundle, item);
            if (prefabPathId == 0) return null;

            return BuildModelFromPrefab(bundle, prefabPathId);
        }
    }

    public void Dispose()
    {
        _idleUnloadTimer.Dispose();
        UnloadIdleBundles();
        lock (_modelCacheLock)
            _modelCache.Clear();
    }
}
