using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using AssetsTools.NET;
using AssetsTools.NET.Extra;
using AssetsTools.NET.Texture;
using UnturnedAssistant.WinUI.Models;

namespace UnturnedAssistant.WinUI.Services;

[StructLayout(LayoutKind.Sequential)]
public struct ModelVertex
{
    public Vector3 Position;
    public Vector3 Normal;
    public Vector2 TexCoord;
    public Vector4 Color;
}

public sealed class ExtractedTexture
{
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required byte[] BgraPixels { get; init; }
    public bool UsePointFilter { get; init; }
}

public sealed class ExtractedSubMesh
{
    public required int StartIndex { get; init; }
    public required int IndexCount { get; init; }
    public ExtractedTexture? AlbedoTexture { get; init; }
}

public sealed class ExtractedModel
{
    public required ModelVertex[] Vertices { get; init; }
    public required uint[] Indices { get; init; }
    public required ExtractedSubMesh[] SubMeshes { get; init; }
    public Vector3 BoundsMin { get; init; }
    public Vector3 BoundsMax { get; init; }
    public Vector3 Center => (BoundsMin + BoundsMax) * 0.5f;
    public float Radius => Math.Max(0.001f, Vector3.Distance(BoundsMin, BoundsMax) * 0.5f);
    public bool HasIconCamera { get; init; }
    public Vector3 IconForward { get; init; } = Vector3.UnitZ;
    public Vector3 IconUp { get; init; } = Vector3.UnitY;
}

public sealed class UnityModelExtractor : IDisposable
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
            _map = new Dictionary<TKey, LinkedListNode<(TKey, TValue)>>(comparer);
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
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        }
    }

    private static readonly string[] PreferredPrefabNames =
    [
        "item.prefab",
        "vehicle.prefab",
        "hat.prefab",
        "backpack.prefab",
        "vest.prefab",
        "mask.prefab",
        "glasses.prefab",
        "shirt.prefab",
        "pants.prefab",
        "barricade.prefab",
        "structure.prefab",
        "model_0.prefab",
        "gun.prefab",
        "sight.prefab",
        "magazine.prefab",
        "tactical.prefab",
        "grip.prefab",
        "barrel.prefab",
        "clothing.prefab",
        "object.prefab",
    ];

    private static readonly string[] IgnoredPrefabNames =
    [
        "animations.prefab",
        "nav.prefab",
        "clip.prefab",
        "skybox.prefab",
        "audio.prefab",
    ];

    private static string BundleCacheDir
    {
        get
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "UnturnedAssistantWinUI",
                "bundle_cache");
            Directory.CreateDirectory(dir);
            return dir;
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

    private string? ResolveSourceDirFallback(UnturnedItem item, string? gamePath)
    {
        if (string.IsNullOrWhiteSpace(gamePath) || !Directory.Exists(gamePath))
            return null;

        var map = _dirIndexByGamePath.GetOrAdd(gamePath, BuildSourceDirIndex);
        if (!string.IsNullOrWhiteSpace(item.Guid) && map.TryGetValue("guid:" + item.Guid.Trim().ToLowerInvariant(), out var byGuid))
            return byGuid;

        var kindPrefix = item.Category == "vehicles" ? "veh:" : "item:";
        if (map.TryGetValue(kindPrefix + item.Id, out var byTypedId))
            return byTypedId;

        return map.GetValueOrDefault("id:" + item.Id);
    }

    private static Dictionary<string, string> BuildSourceDirIndex(string gamePath)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var bundlesRoot = Path.Combine(gamePath, "Bundles");
        string[] roots = [Path.Combine(bundlesRoot, "Items"), Path.Combine(bundlesRoot, "Vehicles")];

        foreach (var root in roots)
        {
            if (!Directory.Exists(root)) continue;
            var isVehicleRoot = root.EndsWith("Vehicles", StringComparison.OrdinalIgnoreCase);
            try
            {
                foreach (var datFile in Directory.EnumerateFiles(root, "*.dat", SearchOption.AllDirectories))
                {
                    var stem = Path.GetFileNameWithoutExtension(datFile);
                    if (stem.Equals("English", StringComparison.OrdinalIgnoreCase) ||
                        stem.Equals("Chinese", StringComparison.OrdinalIgnoreCase) ||
                        stem.Equals("Schinese", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var dir = Path.GetDirectoryName(datFile);
                    if (string.IsNullOrEmpty(dir)) continue;

                    string? guid = null;
                    string? id = null;
                    try
                    {
                        foreach (var raw in File.ReadLines(datFile).Take(25))
                        {
                            var line = raw.Trim().TrimStart('\uFEFF');
                            if (line.StartsWith("GUID ", StringComparison.Ordinal))
                                guid = line[5..].Trim();
                            else if (line.StartsWith("ID ", StringComparison.Ordinal))
                                id = line[3..].Trim();
                            if (guid is not null && id is not null) break;
                        }
                    }
                    catch { continue; }

                    if (!string.IsNullOrEmpty(guid))
                        map.TryAdd("guid:" + guid.ToLowerInvariant(), dir);
                    if (!string.IsNullOrEmpty(id))
                    {
                        map.TryAdd((isVehicleRoot ? "veh:" : "item:") + id, dir);
                        map.TryAdd("id:" + id, dir);
                    }
                }
            }
            catch { }
        }
        return map;
    }

    private static (string BundlePath, string AssetPrefix, string RootDir)? ResolveMasterBundle(string? sourceDir, string? gamePath)
    {
        if (!string.IsNullOrWhiteSpace(sourceDir) && Directory.Exists(sourceDir))
        {
            var dir = sourceDir;
            for (var depth = 0; depth < 8 && !string.IsNullOrEmpty(dir); depth++)
            {
                var mbDat = Path.Combine(dir, "MasterBundle.dat");
                if (File.Exists(mbDat))
                {
                    var parsed = ParseMasterBundleDat(mbDat, dir);
                    if (parsed is not null) return parsed;
                }
                dir = Path.GetDirectoryName(dir);
            }
        }

        if (!string.IsNullOrWhiteSpace(gamePath))
        {
            var bundlesDir = Path.Combine(gamePath, "Bundles");
            var mbDat = Path.Combine(bundlesDir, "MasterBundle.dat");
            if (File.Exists(mbDat))
                return ParseMasterBundleDat(mbDat, bundlesDir);
        }

        return null;
    }

    private static (string BundlePath, string AssetPrefix, string RootDir)? ParseMasterBundleDat(string mbDatPath, string rootDir)
    {
        var props = DatParser.ParseDatFile(mbDatPath);
        if (!props.TryGetValue("Asset_Bundle_Name", out var bundleName) || string.IsNullOrWhiteSpace(bundleName))
            return null;

        var bundlePath = Path.Combine(rootDir, bundleName.Trim());
        if (!File.Exists(bundlePath)) return null;

        var prefix = props.GetValueOrDefault("Asset_Prefix", "Assets/CoreMasterBundle").Trim().TrimEnd('/');
        return (bundlePath, prefix, rootDir);
    }

    private static string ComputeBundleCacheKey(string bundlePath)
    {
        var fi = new FileInfo(bundlePath);
        var sig = $"{fi.FullName.ToLowerInvariant()}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sig));
        return Convert.ToHexString(hash)[..16];
    }

    /// <summary>
    /// Ensures the compressed UnityFS bundle is unpacked to a disk-backed file (not RAM).
    /// Subsequent opens skip decompression completely and stream directly from disk with minimal RAM.
    /// </summary>
    private static string EnsureUnpackedOnDisk(string bundlePath, string cacheKey)
    {
        var unpackedPath = Path.Combine(BundleCacheDir, $"{cacheKey}.unpacked");
        if (File.Exists(unpackedPath) && new FileInfo(unpackedPath).Length > 0)
            return unpackedPath;

        var tempPath = unpackedPath + ".tmp";
        var packed = new AssetBundleFile();
        using (var inFs = new FileStream(bundlePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var reader = new AssetsFileReader(inFs))
        {
            packed.Read(reader);
            if (!packed.DataIsCompressed)
            {
                packed.Close();
                return bundlePath;
            }

            using (var outFs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 131072))
            using (var writer = new AssetsFileWriter(outFs))
            {
                packed.Unpack(writer);
            }
            packed.Close();
        }

        File.Move(tempPath, unpackedPath, overwrite: true);
        return unpackedPath;
    }

    private static Dictionary<string, long>? TryLoadContainerIndexFromDisk(string indexPath)
    {
        if (!File.Exists(indexPath)) return null;
        try
        {
            var map = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            using var fs = new FileStream(indexPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var br = new BinaryReader(fs, Encoding.UTF8);
            var count = br.ReadInt32();
            for (var i = 0; i < count; i++)
            {
                var key = br.ReadString();
                var pathId = br.ReadInt64();
                map[key] = pathId;
            }
            return map;
        }
        catch
        {
            return null;
        }
    }

    private static void SaveContainerIndexToDisk(string indexPath, Dictionary<string, long> map)
    {
        try
        {
            var tmp = indexPath + ".tmp";
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var bw = new BinaryWriter(fs, Encoding.UTF8))
            {
                bw.Write(map.Count);
                foreach (var kv in map)
                {
                    bw.Write(kv.Key);
                    bw.Write(kv.Value);
                }
            }
            File.Move(tmp, indexPath, overwrite: true);
        }
        catch { }
    }

    private LoadedBundle? GetOrLoadBundle(string bundlePath, string assetPrefix, string rootDir)
    {
        return _bundles.GetOrAdd(bundlePath, _ =>
        {
            try
            {
                var cacheKey = ComputeBundleCacheKey(bundlePath);
                var diskBundlePath = EnsureUnpackedOnDisk(bundlePath, cacheKey);

                var manager = new AssetsManager();
                // unpackIfPacked: false -> zero-copy FileStream backed, no 600MB MemoryStream!
                var bunInst = manager.LoadBundleFile(diskBundlePath, unpackIfPacked: false);
                if (bunInst?.file is null) return null;

                AssetsFileInstance? assetsFile = null;
                for (var i = 0; i < bunInst.file.BlockAndDirInfo.DirectoryInfos.Count; i++)
                {
                    var info = bunInst.file.BlockAndDirInfo.DirectoryInfos[i];
                    if (info.Name.EndsWith(".resS", StringComparison.OrdinalIgnoreCase) ||
                        info.Name.EndsWith(".resource", StringComparison.OrdinalIgnoreCase))
                        continue;

                    assetsFile = manager.LoadAssetsFileFromBundle(bunInst, i, loadDeps: false);
                    if (assetsFile is not null) break;
                }

                if (assetsFile is null) return null;

                var indexPath = Path.Combine(BundleCacheDir, $"{cacheKey}.prefabs.idx");
                var containerMap = TryLoadContainerIndexFromDisk(indexPath);
                if (containerMap is null)
                {
                    containerMap = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                    foreach (var abInfo in assetsFile.file.GetAssetsOfType(AssetClassID.AssetBundle))
                    {
                        var abBase = manager.GetBaseField(assetsFile, abInfo);
                        var containerArr = abBase["m_Container.Array"];
                        if (containerArr.IsDummy) continue;

                        foreach (var pair in containerArr.Children)
                        {
                            var key = pair["first"].AsString;
                            if (string.IsNullOrEmpty(key) || !key.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
                                continue;

                            var asset = pair["second"]["asset"];
                            if (asset.IsDummy) continue;

                            var pathId = asset["m_PathID"].AsLong;
                            if (pathId != 0)
                            {
                                containerMap[key.Replace('\\', '/')] = pathId;
                            }
                        }
                    }
                    SaveContainerIndexToDisk(indexPath, containerMap);
                }

                return new LoadedBundle
                {
                    Manager = manager,
                    AssetsFile = assetsFile,
                    AssetPrefix = assetPrefix.Replace('\\', '/'),
                    BundleRootDir = rootDir,
                    ContainerMap = containerMap,
                };
            }
            catch
            {
                return null;
            }
        });
    }

    private static long FindPrefabForItem(LoadedBundle bundle, UnturnedItem item)
    {
        if (!string.IsNullOrWhiteSpace(item.SourceDir))
        {
            try
            {
                var rel = Path.GetRelativePath(bundle.BundleRootDir, item.SourceDir).Replace('\\', '/').Trim('/');
                if (!rel.StartsWith("..", StringComparison.Ordinal))
                {
                    var folderPrefix = $"{bundle.AssetPrefix}/{rel}/";
                    var match = FindBestPrefabInFolder(bundle.ContainerMap, folderPrefix, item.Category == "vehicles");
                    if (match != 0) return match;
                }
            }
            catch { }
        }

        var engName = !string.IsNullOrEmpty(item.SecondaryName) ? item.SecondaryName : item.PrimaryName;
        var slug = engName.Trim().Replace(' ', '_');
        if (!string.IsNullOrEmpty(slug))
        {
            var needle = $"/{slug}/";
            var candidates = bundle.ContainerMap
                .Where(kv => kv.Key.Contains(needle, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (candidates.Count > 0)
            {
                foreach (var pref in PreferredPrefabNames)
                {
                    var hit = candidates.FirstOrDefault(c => c.Key.EndsWith("/" + pref, StringComparison.OrdinalIgnoreCase));
                    if (!string.IsNullOrEmpty(hit.Key)) return hit.Value;
                }
                var nonIgnored = candidates.FirstOrDefault(c => !IgnoredPrefabNames.Any(ig => c.Key.EndsWith("/" + ig, StringComparison.OrdinalIgnoreCase)));
                if (!string.IsNullOrEmpty(nonIgnored.Key)) return nonIgnored.Value;
            }
        }

        return 0;
    }

    private static long FindBestPrefabInFolder(
        Dictionary<string, long> map,
        string folderPrefix,
        bool isVehicle)
    {
        if (isVehicle && map.TryGetValue(folderPrefix + "Vehicle.prefab", out var vehPtr))
            return vehPtr;
        if (!isVehicle && map.TryGetValue(folderPrefix + "Item.prefab", out var itemPtr))
            return itemPtr;

        foreach (var pref in PreferredPrefabNames)
        {
            if (map.TryGetValue(folderPrefix + pref, out var ptr))
                return ptr;
        }

        foreach (var kv in map)
        {
            if (!kv.Key.StartsWith(folderPrefix, StringComparison.OrdinalIgnoreCase)) continue;
            if (IgnoredPrefabNames.Any(ig => kv.Key.EndsWith("/" + ig, StringComparison.OrdinalIgnoreCase))) continue;
            return kv.Value;
        }

        return 0;
    }

    private sealed class IconCameraState
    {
        public bool FoundPrimary;
        public bool FoundFallback;
        public Vector3 Forward = Vector3.UnitZ;
        public Vector3 Up = Vector3.UnitY;
    }

    private static ExtractedModel? BuildModelFromPrefab(LoadedBundle bundle, long rootGameObjectPathId)
    {
        var vertices = new List<ModelVertex>();
        var indices = new List<uint>();
        var subMeshes = new List<ExtractedSubMesh>();
        var iconCam = new IconCameraState();

        var goInfo = bundle.AssetsFile.file.GetAssetInfo(rootGameObjectPathId);
        if (goInfo is null) return null;

        var goField = bundle.Manager.GetBaseField(bundle.AssetsFile, goInfo);
        var rootTransformPathId = FindComponentPathId(bundle, goField, AssetClassID.Transform);
        if (rootTransformPathId == 0) return null;

        var visited = new HashSet<long>();
        TraverseTransform(bundle, rootTransformPathId, Matrix4x4.Identity, vertices, indices, subMeshes, visited, iconCam);

        if (vertices.Count == 0 || indices.Count == 0 || subMeshes.Count == 0)
            return null;

        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        foreach (var v in vertices)
        {
            min = Vector3.Min(min, v.Position);
            max = Vector3.Max(max, v.Position);
        }

        return new ExtractedModel
        {
            Vertices = vertices.ToArray(),
            Indices = indices.ToArray(),
            SubMeshes = subMeshes.ToArray(),
            BoundsMin = min,
            BoundsMax = max,
            HasIconCamera = iconCam.FoundPrimary || iconCam.FoundFallback,
            IconForward = iconCam.Forward,
            IconUp = iconCam.Up,
        };
    }

    private static long FindComponentPathId(LoadedBundle bundle, AssetTypeValueField goField, AssetClassID classId)
    {
        var compArr = goField["m_Component.Array"];
        if (compArr.IsDummy) return 0;

        foreach (var entry in compArr.Children)
        {
            var ptr = entry["component"];
            var pathId = ptr["m_PathID"].AsLong;
            if (pathId == 0) continue;

            var info = bundle.AssetsFile.file.GetAssetInfo(pathId);
            if (info is not null && info.TypeId == (int)classId)
                return pathId;
        }
        return 0;
    }

    private static void TraverseTransform(
        LoadedBundle bundle,
        long transformPathId,
        Matrix4x4 parentWorld,
        List<ModelVertex> outVertices,
        List<uint> outIndices,
        List<ExtractedSubMesh> outSubMeshes,
        HashSet<long> visited,
        IconCameraState iconCam)
    {
        if (!visited.Add(transformPathId)) return;

        var trInfo = bundle.AssetsFile.file.GetAssetInfo(transformPathId);
        if (trInfo is null) return;
        var trField = bundle.Manager.GetBaseField(bundle.AssetsFile, trInfo);

        var localPos = ReadVector3(trField["m_LocalPosition"]);
        var localRot = ReadQuaternion(trField["m_LocalRotation"]);
        var localScale = ReadVector3(trField["m_LocalScale"], Vector3.One);

        var localMat = Matrix4x4.CreateScale(localScale)
                     * Matrix4x4.CreateFromQuaternion(localRot)
                     * Matrix4x4.CreateTranslation(localPos);
        var worldMat = localMat * parentWorld;

        var goPathId = trField["m_GameObject.m_PathID"].AsLong;
        if (goPathId != 0)
        {
            var goInfo = bundle.AssetsFile.file.GetAssetInfo(goPathId);
            if (goInfo is not null)
            {
                var goField = bundle.Manager.GetBaseField(bundle.AssetsFile, goInfo);
                var goName = goField["m_Name"].AsString ?? string.Empty;
                var isActive = goField["m_IsActive"].IsDummy || goField["m_IsActive"].AsByte != 0;

                if (goName.Equals("Icon", StringComparison.OrdinalIgnoreCase))
                {
                    var fwd = Vector3.TransformNormal(Vector3.UnitZ, worldMat);
                    var up = Vector3.TransformNormal(Vector3.UnitY, worldMat);
                    if (fwd.LengthSquared() > 1e-6f && up.LengthSquared() > 1e-6f)
                    {
                        iconCam.Forward = Vector3.Normalize(fwd);
                        iconCam.Up = Vector3.Normalize(up);
                        iconCam.FoundPrimary = true;
                    }
                }
                else if (goName.Equals("Icon2", StringComparison.OrdinalIgnoreCase) && !iconCam.FoundPrimary)
                {
                    var fwd = Vector3.TransformNormal(Vector3.UnitZ, worldMat);
                    var up = Vector3.TransformNormal(Vector3.UnitY, worldMat);
                    if (fwd.LengthSquared() > 1e-6f && up.LengthSquared() > 1e-6f)
                    {
                        iconCam.Forward = Vector3.Normalize(fwd);
                        iconCam.Up = Vector3.Normalize(up);
                        iconCam.FoundFallback = true;
                    }
                }

                if (isActive && !ShouldSkipGameObject(goName))
                {
                    ExtractRendererMeshes(bundle, goField, worldMat, outVertices, outIndices, outSubMeshes);
                }
            }
        }

        var children = trField["m_Children.Array"];
        if (!children.IsDummy)
        {
            foreach (var childPtr in children.Children)
            {
                var childPathId = childPtr["m_PathID"].AsLong;
                if (childPathId != 0)
                    TraverseTransform(bundle, childPathId, worldMat, outVertices, outIndices, outSubMeshes, visited, iconCam);
            }
        }
    }

    private static bool ShouldSkipGameObject(string name)
    {
        var lower = name.ToLowerInvariant();
        return lower is "icon" or "icon2" or "model_1" or "model_2" or "nav" or "clip" or "occlusion" or "muzzle" or "eject"
            or "aim" or "skull" or "trigger" or "navmesh" or "light" or "siren" or "headlights"
            or "taillights" or "exhaust" or "bumper" or "wheel_collider"
            || lower.StartsWith("hook_", StringComparison.Ordinal)
            || lower.StartsWith("collider", StringComparison.Ordinal);
    }

    private static void ExtractRendererMeshes(
        LoadedBundle bundle,
        AssetTypeValueField goField,
        Matrix4x4 worldMat,
        List<ModelVertex> outVertices,
        List<uint> outIndices,
        List<ExtractedSubMesh> outSubMeshes)
    {
        var meshFilterId = FindComponentPathId(bundle, goField, AssetClassID.MeshFilter);
        var meshRendererId = FindComponentPathId(bundle, goField, AssetClassID.MeshRenderer);
        var skinnedId = FindComponentPathId(bundle, goField, AssetClassID.SkinnedMeshRenderer);

        if (meshFilterId != 0 && meshRendererId != 0)
        {
            var mrInfo = bundle.AssetsFile.file.GetAssetInfo(meshRendererId);
            var mfInfo = bundle.AssetsFile.file.GetAssetInfo(meshFilterId);
            if (mrInfo is not null && mfInfo is not null)
            {
                var mrField = bundle.Manager.GetBaseField(bundle.AssetsFile, mrInfo);
                var enabled = mrField["m_Enabled"].IsDummy || mrField["m_Enabled"].AsByte != 0;
                if (enabled)
                {
                    var mfField = bundle.Manager.GetBaseField(bundle.AssetsFile, mfInfo);
                    var meshPathId = mfField["m_Mesh.m_PathID"].AsLong;
                    var materials = ReadRendererMaterials(bundle, mrField);
                    if (meshPathId != 0)
                        AppendUnityMesh(bundle, meshPathId, worldMat, materials, outVertices, outIndices, outSubMeshes);
                }
            }
        }
        else if (skinnedId != 0)
        {
            var smrInfo = bundle.AssetsFile.file.GetAssetInfo(skinnedId);
            if (smrInfo is not null)
            {
                var smrField = bundle.Manager.GetBaseField(bundle.AssetsFile, smrInfo);
                var enabled = smrField["m_Enabled"].IsDummy || smrField["m_Enabled"].AsByte != 0;
                if (enabled)
                {
                    var meshPathId = smrField["m_Mesh.m_PathID"].AsLong;
                    var materials = ReadRendererMaterials(bundle, smrField);
                    if (meshPathId != 0)
                        AppendUnityMesh(bundle, meshPathId, worldMat, materials, outVertices, outIndices, outSubMeshes);
                }
            }
        }
    }

    private static List<MaterialAppearance> ReadRendererMaterials(LoadedBundle bundle, AssetTypeValueField rendererField)
    {
        var list = new List<MaterialAppearance>();
        var mats = rendererField["m_Materials.Array"];
        if (mats.IsDummy) return list;

        foreach (var matPtr in mats.Children)
        {
            var pathId = matPtr["m_PathID"].AsLong;
            list.Add(ReadMaterialAppearance(bundle, pathId));
        }
        return list;
    }

    private static MaterialAppearance ReadMaterialAppearance(LoadedBundle bundle, long matPathId)
    {
        var baseColor = new Vector4(1f, 1f, 1f, 1f);
        var hasExplicitColor = false;
        ExtractedTexture? albedoTex = null;
        var texScale = Vector2.One;
        var texOffset = Vector2.Zero;

        if (matPathId == 0)
            return new MaterialAppearance { BaseColor = new Vector4(0.76f, 0.78f, 0.82f, 1f) };

        var matInfo = bundle.AssetsFile.file.GetAssetInfo(matPathId);
        if (matInfo is null)
            return new MaterialAppearance { BaseColor = new Vector4(0.76f, 0.78f, 0.82f, 1f) };

        var matField = bundle.Manager.GetBaseField(bundle.AssetsFile, matInfo);

        var texEnvs = matField["m_SavedProperties.m_TexEnvs.Array"];
        if (!texEnvs.IsDummy)
        {
            foreach (var pair in texEnvs.Children)
            {
                var name = pair["first"].AsString;
                if (name is "_MainTex" or "_BaseMap" or "_Albedo" or "_AlbedoTex")
                {
                    var val = pair["second"];
                    var texPathId = val["m_Texture.m_PathID"].AsLong;
                    if (texPathId != 0)
                    {
                        albedoTex = LoadTexture2D(bundle, texPathId);
                        var sc = val["m_Scale"];
                        if (!sc.IsDummy)
                        {
                            var sx = sc["x"].AsFloat;
                            var sy = sc["y"].AsFloat;
                            if (MathF.Abs(sx) > 1e-5f && MathF.Abs(sy) > 1e-5f)
                                texScale = new Vector2(sx, sy);
                        }
                        var off = val["m_Offset"];
                        if (!off.IsDummy)
                        {
                            texOffset = new Vector2(off["x"].AsFloat, off["y"].AsFloat);
                        }
                        if (albedoTex is not null) break;
                    }
                }
            }
        }

        var colorProps = matField["m_SavedProperties.m_Colors.Array"];
        if (!colorProps.IsDummy)
        {
            foreach (var pair in colorProps.Children)
            {
                var name = pair["first"].AsString;
                if (name is "_Color" or "_BaseColor")
                {
                    var c = pair["second"];
                    var r = Math.Clamp(c["r"].AsFloat, 0f, 1f);
                    var g = Math.Clamp(c["g"].AsFloat, 0f, 1f);
                    var b = Math.Clamp(c["b"].AsFloat, 0f, 1f);
                    var a = c["a"].AsFloat;
                    if (a <= 0.01f) a = 1f;
                    baseColor = new Vector4(r, g, b, a);
                    hasExplicitColor = true;
                    break;
                }
            }
        }

        if (!hasExplicitColor && albedoTex is null)
            baseColor = new Vector4(0.76f, 0.78f, 0.82f, 1f);

        return new MaterialAppearance
        {
            BaseColor = baseColor,
            AlbedoTexture = albedoTex,
            TextureScale = texScale,
            TextureOffset = texOffset,
        };
    }

    private static ExtractedTexture? LoadTexture2D(LoadedBundle bundle, long texPathId)
    {
        if (bundle.TextureCache.TryGet(texPathId, out var cached))
            return cached;

        ExtractedTexture? result = null;
        try
        {
            var texInfo = bundle.AssetsFile.file.GetAssetInfo(texPathId);
            if (texInfo is not null && texInfo.TypeId == (int)AssetClassID.Texture2D)
            {
                var texField = bundle.Manager.GetBaseField(bundle.AssetsFile, texInfo);
                var tf = TextureFile.ReadTextureFile(texField);
                var filterModeField = texField["m_TextureSettings.m_FilterMode"];
                var filterMode = filterModeField.IsDummy ? 0 : filterModeField.AsInt;
                if (tf.m_Width > 0 && tf.m_Height > 0 && tf.m_Width <= 4096 && tf.m_Height <= 4096)
                {
                    var rawPic = tf.FillPictureData(bundle.AssetsFile);
                    if (rawPic is not null && rawPic.Length > 0)
                    {
                        var bgra = tf.DecodeTextureRaw(rawPic);
                        if (bgra is not null && bgra.Length >= tf.m_Width * tf.m_Height * 4)
                        {
                            var w = tf.m_Width;
                            var h = tf.m_Height;
                            var usePoint = filterMode == 0 || (w <= 64 && h <= 64);
                            if (!usePoint)
                            {
                                while (w > MaxTextureDimension || h > MaxTextureDimension)
                                {
                                    (bgra, w, h) = DownsampleHalf(bgra, w, h);
                                }
                            }

                            result = new ExtractedTexture
                            {
                                Width = w,
                                Height = h,
                                BgraPixels = bgra,
                                UsePointFilter = usePoint,
                            };
                        }
                    }
                }
            }
        }
        catch
        {
            result = null;
        }

        bundle.TextureCache.Set(texPathId, result);
        return result;
    }

    private static (byte[] Data, int Width, int Height) DownsampleHalf(byte[] src, int w, int h)
    {
        var nw = Math.Max(1, w / 2);
        var nh = Math.Max(1, h / 2);
        var dst = new byte[nw * nh * 4];
        for (var y = 0; y < nh; y++)
        {
            var sy = y * 2;
            for (var x = 0; x < nw; x++)
            {
                var sx = x * 2;
                var di = (y * nw + x) * 4;
                var i00 = (sy * w + sx) * 4;
                var i10 = (sy * w + Math.Min(w - 1, sx + 1)) * 4;
                var i01 = (Math.Min(h - 1, sy + 1) * w + sx) * 4;
                var i11 = (Math.Min(h - 1, sy + 1) * w + Math.Min(w - 1, sx + 1)) * 4;

                dst[di] = (byte)((src[i00] + src[i10] + src[i01] + src[i11]) >> 2);
                dst[di + 1] = (byte)((src[i00 + 1] + src[i10 + 1] + src[i01 + 1] + src[i11 + 1]) >> 2);
                dst[di + 2] = (byte)((src[i00 + 2] + src[i10 + 2] + src[i01 + 2] + src[i11 + 2]) >> 2);
                dst[di + 3] = (byte)((src[i00 + 3] + src[i10 + 3] + src[i01 + 3] + src[i11 + 3]) >> 2);
            }
        }
        return (dst, nw, nh);
    }

    private static void AppendUnityMesh(
        LoadedBundle bundle,
        long meshPathId,
        Matrix4x4 worldMat,
        List<MaterialAppearance> materials,
        List<ModelVertex> outVertices,
        List<uint> outIndices,
        List<ExtractedSubMesh> outSubMeshes)
    {
        var meshInfo = bundle.AssetsFile.file.GetAssetInfo(meshPathId);
        if (meshInfo is null) return;

        var meshField = bundle.Manager.GetBaseField(bundle.AssetsFile, meshInfo);
        var vertexData = meshField["m_VertexData"];
        if (vertexData.IsDummy) return;

        var vertexCount = vertexData["m_VertexCount"].AsInt;
        if (vertexCount <= 0 || vertexCount > 200_000) return;

        var rawData = vertexData["m_DataSize"].AsByteArray;
        if (rawData is null || rawData.Length == 0)
        {
            rawData = ReadStreamedBytes(bundle, meshField["m_StreamData"]);
            if (rawData is null || rawData.Length == 0) return;
        }

        var channelsArr = vertexData["m_Channels.Array"];
        if (channelsArr.IsDummy || channelsArr.Children.Count == 0) return;

        var streamStrides = new int[4];
        var chStream = new int[channelsArr.Children.Count];
        var chOffset = new int[channelsArr.Children.Count];
        var chFormat = new int[channelsArr.Children.Count];
        var chDim = new int[channelsArr.Children.Count];

        for (var i = 0; i < channelsArr.Children.Count; i++)
        {
            var ch = channelsArr.Children[i];
            chStream[i] = ch["stream"].AsByte;
            chOffset[i] = ch["offset"].AsByte;
            chFormat[i] = ch["format"].AsByte;
            chDim[i] = ch["dimension"].AsByte & 0x0F;
            if (chDim[i] > 0 && chStream[i] < streamStrides.Length)
            {
                var end = chOffset[i] + chDim[i] * GetFormatByteSize(chFormat[i]);
                if (end > streamStrides[chStream[i]])
                    streamStrides[chStream[i]] = end;
            }
        }

        var streamBaseOffsets = new int[4];
        var runningOffset = 0;
        for (var s = 0; s < 4; s++)
        {
            streamBaseOffsets[s] = runningOffset;
            if (streamStrides[s] > 0)
            {
                runningOffset += streamStrides[s] * vertexCount;
                runningOffset = (runningOffset + 15) & ~15;
            }
        }

        if (chDim[0] < 3) return;
        var positions = new Vector3[vertexCount];
        var normals = new Vector3[vertexCount];
        var uvs = new Vector2[vertexCount];
        var hasNormals = channelsArr.Children.Count > 1 && chDim[1] >= 3;
        var hasColors = channelsArr.Children.Count > 3 && chDim[3] >= 3;
        var hasUvs = channelsArr.Children.Count > 4 && chDim[4] >= 2;
        var vColors = hasColors ? new Vector4[vertexCount] : null;

        Matrix4x4.Invert(worldMat, out var invWorld);
        var normalMat = Matrix4x4.Transpose(invWorld);

        for (var v = 0; v < vertexCount; v++)
        {
            var p = ReadChannelVector3(rawData, streamBaseOffsets, streamStrides, chStream[0], chOffset[0], chFormat[0], v);
            positions[v] = Vector3.Transform(p, worldMat);

            if (hasNormals)
            {
                var n = ReadChannelVector3(rawData, streamBaseOffsets, streamStrides, chStream[1], chOffset[1], chFormat[1], v);
                var wn = Vector3.TransformNormal(n, normalMat);
                normals[v] = wn.LengthSquared() > 1e-6f ? Vector3.Normalize(wn) : Vector3.UnitY;
            }
            else
            {
                normals[v] = Vector3.UnitY;
            }

            if (hasUvs)
            {
                uvs[v] = ReadChannelVector2(rawData, streamBaseOffsets, streamStrides, chStream[4], chOffset[4], chFormat[4], v);
            }

            if (hasColors && vColors is not null)
            {
                vColors[v] = ReadChannelColor(rawData, streamBaseOffsets, streamStrides, chStream[3], chOffset[3], chFormat[3], v);
            }
        }

        var indexBufferField = meshField["m_IndexBuffer.Array"];
        var indexBytes = indexBufferField.IsDummy ? null : indexBufferField.AsByteArray;
        if (indexBytes is null || indexBytes.Length == 0) return;

        var indexFormat = meshField["m_IndexFormat"].IsDummy ? 0 : meshField["m_IndexFormat"].AsInt;
        var bytesPerIndex = indexFormat == 1 ? 4 : 2;

        var subMeshes = meshField["m_SubMeshes.Array"];
        var subMeshCount = subMeshes.IsDummy ? 0 : subMeshes.Children.Count;
        var defaultMat = materials.Count > 0 ? materials[0] : new MaterialAppearance();

        if (subMeshCount == 0)
        {
            AppendTriangleRange(positions, normals, uvs, vColors, indexBytes, 0, indexBytes.Length / bytesPerIndex, bytesPerIndex, defaultMat, outVertices, outIndices, outSubMeshes);
            return;
        }

        for (var smIdx = 0; smIdx < subMeshCount; smIdx++)
        {
            var sm = subMeshes.Children[smIdx];
            var topology = sm["topology"].IsDummy ? 0 : sm["topology"].AsInt;
            if (topology != 0) continue;

            var firstByte = (int)sm["firstByte"].AsUInt;
            var indexCount = (int)sm["indexCount"].AsUInt;
            var mat = smIdx < materials.Count ? materials[smIdx] : defaultMat;

            AppendTriangleRange(positions, normals, uvs, vColors, indexBytes, firstByte, indexCount, bytesPerIndex, mat, outVertices, outIndices, outSubMeshes);
        }
    }

    private static void AppendTriangleRange(
        Vector3[] positions,
        Vector3[] normals,
        Vector2[] uvs,
        Vector4[]? vColors,
        byte[] indexBytes,
        int firstByte,
        int indexCount,
        int bytesPerIndex,
        MaterialAppearance mat,
        List<ModelVertex> outVertices,
        List<uint> outIndices,
        List<ExtractedSubMesh> outSubMeshes)
    {
        var baseVertex = (uint)outVertices.Count;
        var startIndex = outIndices.Count;

        for (var v = 0; v < positions.Length; v++)
        {
            var color = vColors is not null
                ? new Vector4(vColors[v].X * mat.BaseColor.X, vColors[v].Y * mat.BaseColor.Y, vColors[v].Z * mat.BaseColor.Z, 1f)
                : mat.BaseColor;
            var uv = new Vector2(
                uvs[v].X * mat.TextureScale.X + mat.TextureOffset.X,
                uvs[v].Y * mat.TextureScale.Y + mat.TextureOffset.Y);

            outVertices.Add(new ModelVertex
            {
                Position = positions[v],
                Normal = normals[v],
                TexCoord = uv,
                Color = color,
            });
        }

        var triCount = indexCount / 3;
        for (var t = 0; t < triCount; t++)
        {
            var b0 = firstByte + (t * 3) * bytesPerIndex;
            var b1 = firstByte + (t * 3 + 1) * bytesPerIndex;
            var b2 = firstByte + (t * 3 + 2) * bytesPerIndex;
            if (b2 + bytesPerIndex > indexBytes.Length) break;

            var i0 = bytesPerIndex == 4 ? BitConverter.ToUInt32(indexBytes, b0) : BitConverter.ToUInt16(indexBytes, b0);
            var i1 = bytesPerIndex == 4 ? BitConverter.ToUInt32(indexBytes, b1) : BitConverter.ToUInt16(indexBytes, b1);
            var i2 = bytesPerIndex == 4 ? BitConverter.ToUInt32(indexBytes, b2) : BitConverter.ToUInt16(indexBytes, b2);

            if (i0 < positions.Length && i1 < positions.Length && i2 < positions.Length)
            {
                outIndices.Add(baseVertex + i0);
                outIndices.Add(baseVertex + i1);
                outIndices.Add(baseVertex + i2);
            }
        }

        var addedIndices = outIndices.Count - startIndex;
        if (addedIndices > 0)
        {
            outSubMeshes.Add(new ExtractedSubMesh
            {
                StartIndex = startIndex,
                IndexCount = addedIndices,
                AlbedoTexture = mat.AlbedoTexture,
            });
        }
    }

    private static byte[]? ReadStreamedBytes(LoadedBundle bundle, AssetTypeValueField streamData)
    {
        if (streamData.IsDummy) return null;
        var offset = streamData["offset"].AsULong;
        var size = streamData["size"].AsUInt;
        var path = streamData["path"].AsString;
        if (size == 0 || string.IsNullOrEmpty(path)) return null;

        var resName = Path.GetFileName(path);
        var bun = bundle.AssetsFile.parentBundle;
        if (bun?.file is null) return null;

        foreach (var dirInfo in bun.file.BlockAndDirInfo.DirectoryInfos)
        {
            if (string.Equals(Path.GetFileName(dirInfo.Name), resName, StringComparison.OrdinalIgnoreCase))
            {
                var reader = bun.file.DataReader;
                reader.Position = dirInfo.Offset + (long)offset;
                return reader.ReadBytes((int)size);
            }
        }
        return null;
    }

    private static int GetFormatByteSize(int format) => format switch
    {
        0 => 4,
        1 => 2,
        2 => 1,
        3 => 1,
        4 => 2,
        5 => 2,
        6 => 1,
        7 => 1,
        8 => 2,
        9 => 2,
        10 => 4,
        11 => 4,
        _ => 4,
    };

    private static float ReadComponent(byte[] data, int offset, int format)
    {
        var size = GetFormatByteSize(format);
        if (offset < 0 || offset + size > data.Length) return 0f;

        return format switch
        {
            0 => BitConverter.ToSingle(data, offset),
            1 => (float)BitConverter.ToHalf(data, offset),
            2 => data[offset] / 255f,
            3 => Math.Max(-1f, (sbyte)data[offset] / 127f),
            4 => BitConverter.ToUInt16(data, offset) / 65535f,
            5 => Math.Max(-1f, BitConverter.ToInt16(data, offset) / 32767f),
            _ => 0f,
        };
    }

    private static Vector2 ReadChannelVector2(
        byte[] data, int[] streamBase, int[] streamStride, int stream, int chOffset, int format, int vertexIndex)
    {
        var compSize = GetFormatByteSize(format);
        var pos = streamBase[stream] + vertexIndex * streamStride[stream] + chOffset;
        return new Vector2(
            ReadComponent(data, pos, format),
            ReadComponent(data, pos + compSize, format));
    }

    private static Vector3 ReadChannelVector3(
        byte[] data, int[] streamBase, int[] streamStride, int stream, int chOffset, int format, int vertexIndex)
    {
        var compSize = GetFormatByteSize(format);
        var pos = streamBase[stream] + vertexIndex * streamStride[stream] + chOffset;
        return new Vector3(
            ReadComponent(data, pos, format),
            ReadComponent(data, pos + compSize, format),
            ReadComponent(data, pos + compSize * 2, format));
    }

    private static Vector4 ReadChannelColor(
        byte[] data, int[] streamBase, int[] streamStride, int stream, int chOffset, int format, int vertexIndex)
    {
        var compSize = GetFormatByteSize(format);
        var pos = streamBase[stream] + vertexIndex * streamStride[stream] + chOffset;
        return new Vector4(
            ReadComponent(data, pos, format),
            ReadComponent(data, pos + compSize, format),
            ReadComponent(data, pos + compSize * 2, format),
            1f);
    }

    private static Vector3 ReadVector3(AssetTypeValueField field, Vector3? fallback = null)
    {
        if (field.IsDummy) return fallback ?? Vector3.Zero;
        return new Vector3(field["x"].AsFloat, field["y"].AsFloat, field["z"].AsFloat);
    }

    private static Quaternion ReadQuaternion(AssetTypeValueField field)
    {
        if (field.IsDummy) return Quaternion.Identity;
        var q = new Quaternion(field["x"].AsFloat, field["y"].AsFloat, field["z"].AsFloat, field["w"].AsFloat);
        return q.LengthSquared() > 1e-6f ? Quaternion.Normalize(q) : Quaternion.Identity;
    }

    public void Dispose()
    {
        _idleUnloadTimer.Dispose();
        UnloadIdleBundles();
        lock (_modelCacheLock)
            _modelCache.Clear();
    }
}
