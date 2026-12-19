using System.Numerics;
using AssetsTools.NET;
using AssetsTools.NET.Extra;
using AssetsTools.NET.Texture;

namespace UnturnedAssistant.WinUI.Services;

public sealed partial class UnityModelExtractor
{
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
}
