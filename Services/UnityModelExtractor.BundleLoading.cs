using System.Security.Cryptography;
using System.Text;
using AssetsTools.NET;
using AssetsTools.NET.Extra;
using UnturnedAssistant.WinUI.Models;

namespace UnturnedAssistant.WinUI.Services;

public sealed partial class UnityModelExtractor
{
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
}
