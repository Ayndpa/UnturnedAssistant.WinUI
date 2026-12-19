using System.Numerics;
using AssetsTools.NET;

namespace UnturnedAssistant.WinUI.Services;

public sealed partial class UnityModelExtractor
{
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
}
