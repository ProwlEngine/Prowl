using System;

using Prowl.Vector;

namespace Prowl.Graphite.Rendering;

/// <summary>How a mesh's signed distance field is laid out.</summary>
public struct SdfOptions
{
    /// <summary>Edge length of a voxel in mesh units. Small meshes use smaller voxels to keep a usable grid.</summary>
    public float VoxelSize;

    /// <summary>
    /// The voxel budget, as many voxels as a cube this many on a side holds, padding included. Large meshes use larger
    /// voxels to stay within it, flat ones spend it along their long axes.
    /// </summary>
    public int MaxResolution;

    public static SdfOptions Default => new() { VoxelSize = 0.25f, MaxResolution = 128 };

    /// <summary>Fewest voxels along the longest axis, padding included.</summary>
    public const int MinResolution = 8;

    /// <summary>Most voxels along any one axis, which a 3D texture can hold everywhere.</summary>
    public const int MaxAxisResolution = 1024;

    /// <summary>Voxels of margin on every side of the mesh bounds.</summary>
    public const int PaddingVoxels = 2;
}

/// <summary>
/// The triangles a signed distance field is built from: the triangle list sub meshes of the indices, or every index
/// when there are none.
/// </summary>
public readonly struct SdfSource(ReadOnlyMemory<Float3> positions, ReadOnlyMemory<uint> indices, SubMesh[]? subMeshes = null)
{
    public ReadOnlyMemory<Float3> Positions { get; } = positions;
    public ReadOnlyMemory<uint> Indices { get; } = indices;
    public SubMesh[]? SubMeshes { get; } = subMeshes;

    /// <summary>Calls <paramref name="visit"/> with the corners and sub mesh of every triangle that has an area.</summary>
    internal void ForEachTriangle(Action<Float3, Float3, Float3, int> visit)
    {
        ReadOnlySpan<Float3> positions = Positions.Span;
        ReadOnlySpan<uint> indices = Indices.Span;
        if (SubMeshes is not { Length: > 0 } subMeshes)
        {
            Visit(positions, indices, 0, indices.Length, 0, visit);
            return;
        }
        for (int s = 0; s < subMeshes.Length; s++)
        {
            SubMesh sub = subMeshes[s];
            if (sub.Topology == PrimitiveTopology.TriangleList)
                Visit(positions, indices, (int)sub.IndexStart, (int)Math.Min(sub.IndexStart + sub.IndexCount, (uint)indices.Length), s, visit);
        }
    }

    /// <summary>Whether the triangles come from more than one sub mesh, so the field records which each voxel is nearest.</summary>
    internal bool HasSubMeshes => SubMeshes is { Length: > 1 };

    private static void Visit(ReadOnlySpan<Float3> positions, ReadOnlySpan<uint> indices, int start, int end, int subMesh, Action<Float3, Float3, Float3, int> visit)
    {
        for (int i = start; i + 2 < end; i += 3)
        {
            uint ia = indices[i], ib = indices[i + 1], ic = indices[i + 2];
            if (ia >= positions.Length || ib >= positions.Length || ic >= positions.Length) continue;
            Float3 a = positions[(int)ia], b = positions[(int)ib], c = positions[(int)ic];
            if (Float3.LengthSquared(Float3.Cross(b - a, c - a)) < 1e-20f) continue;
            visit(a, b, c, subMesh);
        }
    }
}

/// <summary>
/// A mesh's signed distance field on the CPU, negative inside, as signed normalized shorts over
/// <see cref="MaxDistance"/>, x fastest then y then z. Each value is the distance at a voxel's centre.
/// </summary>
public sealed class SdfVolume
{
    /// <summary>What the voxels cover, in mesh units.</summary>
    public AABB Bounds;

    public Int3 Resolution;

    /// <summary>Edge length of every voxel in mesh units.</summary>
    public float VoxelSize;

    /// <summary>The distance a stored value of one stands for, the longest side of <see cref="Bounds"/>. Farther distances clamp to it.</summary>
    public float MaxDistance;

    public short[] Values = [];

    /// <summary>
    /// The sub mesh of the triangle nearest each voxel, laid out as <see cref="Values"/>. Empty for a mesh of one sub mesh,
    /// whose voxels are all its first.
    /// </summary>
    public byte[] SubMeshes = [];

    public int Count => Resolution.X * Resolution.Y * Resolution.Z;

    /// <summary>The distance stored at a voxel, in mesh units.</summary>
    public float Distance(int x, int y, int z) => Values[(z * Resolution.Y + y) * Resolution.X + x] * (MaxDistance / short.MaxValue);
}

/// <summary>
/// A mesh's signed distance field on the GPU: a single channel 16 bit signed normalized 3D texture of
/// <see cref="Volume"/>, sampled at uvw = (position - Bounds.Min) / (Bounds.Max - Bounds.Min) and scaled by
/// MaxDistance. Made by <see cref="Renderer.CreateSdf"/>.
/// </summary>
public sealed class GpuSdf : IDisposable
{
    internal GpuSdf(Texture texture, Texture? subMeshes, SdfVolume volume)
    {
        Texture = texture;
        SubMeshes = subMeshes;
        Volume = volume;
    }

    public Texture Texture { get; }

    /// <summary>The sub mesh nearest each voxel as an 8 bit normalized 3D texture, its index over 255. Null for a mesh of one sub mesh.</summary>
    public Texture? SubMeshes { get; }

    /// <summary>The volume the texture holds. Its values are empty when it was generated without reading back.</summary>
    public SdfVolume Volume { get; }

    public bool IsDisposed { get; private set; }

    public void Dispose()
    {
        if (IsDisposed) return;
        IsDisposed = true;
        Texture.Dispose();
        SubMeshes?.Dispose();
    }
}
