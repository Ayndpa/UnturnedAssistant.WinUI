using System.Numerics;
using System.Runtime.InteropServices;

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
