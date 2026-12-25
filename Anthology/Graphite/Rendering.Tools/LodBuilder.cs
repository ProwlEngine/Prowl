using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

using Prowl.Vector;
using Prowl.Vector.Geometry;

namespace Prowl.Graphite.Rendering.Tools;

/// <summary>How <see cref="LodBuilder"/> simplifies a mesh into levels.</summary>
public sealed class LodBuildOptions
{
    /// <summary>The share of the source's triangles each level keeps, falling, one level each.</summary>
    public float[] Ratios = [0.5f, 0.25f, 0.125f];

    /// <summary>How far in pixels a level's error may show before a finer one takes over, at <see cref="ReferenceHeight"/>.</summary>
    public float PixelError = 1;

    /// <summary>The view height in pixels the screen sizes are worked out for, as <see cref="LodSettings.ReferenceHeight"/>.</summary>
    public float ReferenceHeight = 1080;

    /// <summary>Keeps open borders where they are, for shells and alpha cards.</summary>
    public bool LockBorders;

    /// <summary>How much changing each stream costs a collapse, against moving the surface. Streams left out cost nothing, but their seams are kept.</summary>
    public Dictionary<VertexSemantic, float> AttributeWeights = new() { [VertexSemantic.Normal] = 1, [VertexSemantic.UV0] = 1 };
}

/// <summary>The coarser levels of a mesh, levels 1 on, each with its error in the mesh's units and its screen size.</summary>
public sealed class LodChain
{
    public IReadOnlyList<MeshData> Levels { get; init; } = [];
    public IReadOnlyList<float> Errors { get; init; } = [];
    public IReadOnlyList<float> ScreenSizes { get; init; } = [];

    /// <summary>
    /// Each level's indices into the source's vertices, its submeshes as the level's. A corner whose streams no one
    /// source vertex holds together takes the source vertex at its position nearest in the rest. Null for a level with
    /// a corner at a position the source lacks.
    /// </summary>
    public IReadOnlyList<uint[]?> SourceIndices { get; init; } = [];

    /// <summary>The source's vertex count and positions, which a level drawing its vertices keeps for its bounds.</summary>
    public uint SourceVertexCount { get; init; }
    public VertexStream SourcePositions { get; init; }

    /// <summary>
    /// The level drawing the source's vertices with its own indices, for <see cref="MeshData.VertexSource"/>, or null
    /// when a corner of it is not one of the source's.
    /// </summary>
    public MeshData? SharedLevel(int level, GpuMesh source)
        => SourceIndices[level] is { } indices
            ? new MeshData { VertexCount = SourceVertexCount, Streams = [SourcePositions], Indices = indices, SubMeshes = Levels[level].SubMeshes, VertexSource = source }
            : null;

    /// <summary>A LOD set of the levels, each drawing the source's vertices where it can, the rest made into meshes by create.</summary>
    public LodSet CreateSet(GpuMesh source, Func<MeshData, GpuMesh> create, float cullScreenSize = 0)
    {
        LodLevel[] levels = new LodLevel[Levels.Count];
        for (int i = 0; i < levels.Length; i++)
            levels[i] = new LodLevel(create(SharedLevel(i, source) ?? Levels[i]), ScreenSizes[i]);
        return new LodSet(levels, cullScreenSize);
    }

    /// <summary>A LOD set of the levels, each made into a mesh by create.</summary>
    public LodSet CreateSet(Func<MeshData, GpuMesh> create, float cullScreenSize = 0)
    {
        LodLevel[] levels = new LodLevel[Levels.Count];
        for (int i = 0; i < levels.Length; i++)
            levels[i] = new LodLevel(create(Levels[i]), ScreenSizes[i]);
        return new LodSet(levels, cullScreenSize);
    }
}

/// <summary>
/// Builds the coarser levels of a mesh with Vector's quadric simplification, each from the one before, so every corner
/// of a level is one the source had. Seams in any stream and the outlines between submeshes are kept. Each level is
/// reordered by <see cref="MeshOptimizer"/>. For tools and import, not for frames.
/// </summary>
public static class LodBuilder
{
    private const string SubMeshAttribute = "SubMesh";

    // A level's screen size is at least this share under the one before, so the sizes always fall
    private const float SizeStep = 0.9f;

    private static readonly VertexSemantic[] s_carried =
    [
        VertexSemantic.Normal, VertexSemantic.Tangent, VertexSemantic.Color,
        VertexSemantic.UV0, VertexSemantic.UV1, VertexSemantic.UV2, VertexSemantic.UV3,
        VertexSemantic.Custom0, VertexSemantic.Custom1,
    ];

    public static LodChain Build(MeshData source, LodBuildOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        options ??= new LodBuildOptions();
        MeshLayout layout = new(source);
        if (layout.Streams[(int)VertexSemantic.Position] == null)
            throw new ArgumentException("A mesh whose positions the GPU writes cannot be simplified.", nameof(source));
        if (layout.Streams[(int)VertexSemantic.BoneIndices] != null || source.BlendShapes.Length > 0)
            throw new ArgumentException("Skinned and blend shape meshes draw their own mesh whatever their LODs, so they have none.", nameof(source));
        foreach (SubMesh sub in layout.SubMeshes)
        {
            if (sub.Topology != PrimitiveTopology.TriangleList)
                throw new ArgumentException("Only triangle lists can be simplified.", nameof(source));
        }

        List<VertexSemantic> carried = [.. Array.FindAll(s_carried, s => layout.Streams[(int)s] != null)];
        GeometryData mesh = ToGeometry(layout, carried);
        int sourceTriangles = layout.Indices.Length / 3;
        float radius = Radius(layout.Bounds);

        SimplifyOptions simplify = new() { LockBorders = options.LockBorders, RegionAttributes = [SubMeshAttribute] };
        foreach ((VertexSemantic semantic, float weight) in options.AttributeWeights)
        {
            if (carried.Contains(semantic))
                simplify.AttributeWeights[semantic.ToString()] = weight;
        }

        List<MeshData> levels = new();
        List<uint[]?> sourceIndices = new();
        Dictionary<VertexKey, uint> sourceVertices = SourceVertices(layout, carried);
        List<float> errors = new(), sizes = new();
        float error = 0, size = 1 / SizeStep;
        foreach (float ratio in options.Ratios)
        {
            simplify.TargetTriangleCount = Math.Max(1, (int)(sourceTriangles * ratio));
            error += GeometryOperators.Simplify(mesh, simplify).Error;
            levels.Add(MeshOptimizer.Optimize(ToMeshData(mesh, carried, layout.SubMeshes.Length)));
            sourceIndices.Add(SourceIndicesOf(levels[^1], carried, sourceVertices, layout));
            errors.Add(error);

            // The size at which the error projects to PixelError pixels, as the screen metric measures size
            float projected = error > 0 ? 2 * options.PixelError * radius / (error * options.ReferenceHeight) : float.PositiveInfinity;
            size = MathF.Min(projected, size * SizeStep);
            sizes.Add(size);
        }
        VertexStream positions = Array.Find(source.Streams, s => s.Semantic == VertexSemantic.Position);
        return new LodChain { Levels = levels, Errors = errors, ScreenSizes = sizes, SourceIndices = sourceIndices, SourceVertexCount = layout.VertexCount, SourcePositions = positions };
    }

    // Every source vertex by the words of its position and carried streams, the first of equal ones
    private static Dictionary<VertexKey, uint> SourceVertices(MeshLayout layout, List<VertexSemantic> carried)
    {
        Dictionary<VertexKey, uint> vertices = new();
        for (uint v = 0; v < layout.VertexCount; v++)
            vertices.TryAdd(KeyOf(layout, carried, v), v);
        return vertices;
    }

    // A level's indices renumbered to the source's vertices, null when one of its corners sits where no source vertex does
    private static uint[]? SourceIndicesOf(MeshData level, List<VertexSemantic> carried, Dictionary<VertexKey, uint> sourceVertices, MeshLayout source)
    {
        MeshLayout layout = new(level);
        uint[] map = new uint[layout.VertexCount];
        Dictionary<VertexKey, List<uint>>? byPosition = null;
        for (uint v = 0; v < layout.VertexCount; v++)
        {
            VertexKey key = KeyOf(layout, carried, v);
            if (sourceVertices.TryGetValue(key, out map[v]))
                continue;
            byPosition ??= ByPosition(source);
            if (!byPosition.TryGetValue(new VertexKey(key.Words[..3]), out List<uint>? candidates))
                return null;
            map[v] = Nearest(source, carried, key, candidates);
        }
        uint[] indices = new uint[layout.Indices.Length];
        for (int i = 0; i < indices.Length; i++)
            indices[i] = map[layout.Indices[i]];
        return indices;
    }

    private static Dictionary<VertexKey, List<uint>> ByPosition(MeshLayout source)
    {
        Dictionary<VertexKey, List<uint>> byPosition = new();
        uint[] positions = source.Streams[(int)VertexSemantic.Position]!;
        for (uint v = 0; v < source.VertexCount; v++)
        {
            VertexKey key = new(positions[(int)(v * 3)..(int)(v * 3 + 3)]);
            if (!byPosition.TryGetValue(key, out List<uint>? list))
                byPosition[key] = list = new List<uint>();
            list.Add(v);
        }
        return byPosition;
    }

    // The candidate whose carried streams, read as floats, lie nearest the corner's
    private static uint Nearest(MeshLayout source, List<VertexSemantic> carried, VertexKey corner, List<uint> candidates)
    {
        uint best = candidates[0];
        float bestDistance = float.PositiveInfinity;
        foreach (uint candidate in candidates)
        {
            uint[] words = KeyOf(source, carried, candidate).Words;
            float distance = 0;
            for (int w = 3; w < words.Length; w++)
            {
                float d = BitConverter.UInt32BitsToSingle(words[w]) - BitConverter.UInt32BitsToSingle(corner.Words[w]);
                distance += float.IsFinite(d) ? d * d : 0;
            }
            if (distance < bestDistance)
                (best, bestDistance) = (candidate, distance);
        }
        return best;
    }

    private static VertexKey KeyOf(MeshLayout layout, List<VertexSemantic> carried, uint vertex)
    {
        List<uint> words = new(16);
        Add(VertexSemantic.Position);
        foreach (VertexSemantic semantic in carried)
            Add(semantic);
        return new VertexKey([.. words]);

        void Add(VertexSemantic semantic)
        {
            uint per = MeshLayout.WordsPerVertex(semantic);
            words.AddRange(layout.Streams[(int)semantic].AsSpan((int)(vertex * per), (int)per));
        }
    }

    private readonly struct VertexKey(uint[] words) : IEquatable<VertexKey>
    {
        private readonly uint[] _words = words;

        public uint[] Words => _words;

        public bool Equals(VertexKey other) => _words.AsSpan().SequenceEqual(other._words);

        public override bool Equals(object? obj) => obj is VertexKey other && Equals(other);

        public override int GetHashCode()
        {
            HashCode hash = new();
            hash.AddBytes(MemoryMarshal.AsBytes(_words.AsSpan()));
            return hash.ToHashCode();
        }
    }

    private static float Radius(AABB bounds)
    {
        Float3 half = (bounds.Max - bounds.Min) * 0.5f;
        return MathF.Max(MathF.Sqrt(half.X * half.X + half.Y * half.Y + half.Z * half.Z), 1e-6f);
    }

    private static int Dimensions(VertexSemantic semantic) => semantic switch
    {
        VertexSemantic.Normal => 3,
        VertexSemantic.UV0 or VertexSemantic.UV1 or VertexSemantic.UV2 or VertexSemantic.UV3 => 2,
        _ => 4,
    };

    // One vertex per position, every other stream on the corners, the submesh on the faces
    private static GeometryData ToGeometry(MeshLayout layout, List<VertexSemantic> carried)
    {
        GeometryData mesh = new();
        foreach (VertexSemantic semantic in carried)
            mesh.AddLoopAttribute(semantic.ToString(), GeometryData.AttributeBaseType.Float, Dimensions(semantic));
        mesh.AddFaceAttribute(SubMeshAttribute, GeometryData.AttributeBaseType.Int, 1);

        uint[] positions = layout.Streams[(int)VertexSemantic.Position]!;
        Dictionary<Float3, GeometryData.Vertex> welded = new();
        GeometryData.Vertex[] vertices = new GeometryData.Vertex[layout.VertexCount];
        for (int v = 0; v < vertices.Length; v++)
        {
            Float3 point = new(BitConverter.UInt32BitsToSingle(positions[v * 3]), BitConverter.UInt32BitsToSingle(positions[v * 3 + 1]), BitConverter.UInt32BitsToSingle(positions[v * 3 + 2]));
            if (!welded.TryGetValue(point, out GeometryData.Vertex? vertex))
                welded[point] = vertex = mesh.AddVertex(point);
            vertices[v] = vertex;
        }

        for (int s = 0; s < layout.SubMeshes.Length; s++)
        {
            SubMesh sub = layout.SubMeshes[s];
            ReadOnlySpan<uint> indices = layout.Indices.Slice((int)sub.IndexStart, (int)sub.IndexCount);
            for (int i = 0; i + 2 < indices.Length; i += 3)
            {
                (uint a, uint b, uint c) = (indices[i], indices[i + 1], indices[i + 2]);
                if (vertices[a] == vertices[b] || vertices[b] == vertices[c] || vertices[a] == vertices[c])
                    continue;
                GeometryData.Face? face = mesh.AddFace(vertices[a], vertices[b], vertices[c]);
                if (face == null)
                    continue;
                face.Attributes[SubMeshAttribute] = new GeometryData.IntAttributeValue(s);
                GeometryData.Loop loop = face.Loop!;
                foreach (uint corner in (ReadOnlySpan<uint>)[a, b, c])
                {
                    foreach (VertexSemantic semantic in carried)
                        loop.Attributes[semantic.ToString()] = new GeometryData.FloatAttributeValue(Read(layout, semantic, corner));
                    loop = loop.Next!;
                }
            }
        }
        return mesh;
    }

    private static float[] Read(MeshLayout layout, VertexSemantic semantic, uint vertex)
    {
        uint[] words = layout.Streams[(int)semantic]!;
        if (semantic == VertexSemantic.Color)
        {
            uint packed = words[vertex];
            return [(packed & 0xFF) / 255f, ((packed >> 8) & 0xFF) / 255f, ((packed >> 16) & 0xFF) / 255f, (packed >> 24) / 255f];
        }
        int dimensions = Dimensions(semantic);
        float[] values = new float[dimensions];
        for (int d = 0; d < dimensions; d++)
            values[d] = BitConverter.UInt32BitsToSingle(words[vertex * (uint)dimensions + (uint)d]);
        return values;
    }

    // Triangles by submesh, corners with the same vertex and values sharing one vertex
    private static MeshData ToMeshData(GeometryData mesh, List<VertexSemantic> carried, int subMeshes)
    {
        List<Float3> positions = new();
        List<float>[] streams = new List<float>[carried.Count];
        for (int c = 0; c < carried.Count; c++)
            streams[c] = new List<float>();
        Dictionary<Corner, uint> corners = new(new CornerComparer());
        List<uint>[] indices = new List<uint>[subMeshes];
        for (int s = 0; s < subMeshes; s++)
            indices[s] = new List<uint>();

        foreach (GeometryData.Face face in mesh.Faces)
        {
            int sub = face.Attributes[SubMeshAttribute].AsInt()!.Data[0];
            GeometryData.Loop loop = face.Loop!;
            for (int k = 0; k < face.VertCount; k++, loop = loop.Next!)
            {
                float[][] values = new float[carried.Count][];
                for (int c = 0; c < carried.Count; c++)
                    values[c] = loop.Attributes[carried[c].ToString()].AsFloat()!.Data;
                Corner corner = new(loop.Vert, values);
                if (!corners.TryGetValue(corner, out uint index))
                {
                    index = (uint)positions.Count;
                    corners[corner] = index;
                    positions.Add(loop.Vert.Point);
                    for (int c = 0; c < carried.Count; c++)
                        streams[c].AddRange(values[c]);
                }
                indices[sub].Add(index);
            }
        }

        List<VertexStream> output = [Stream(VertexSemantic.Position, VertexElementFormat.Float3, MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(positions)).ToArray())];
        for (int c = 0; c < carried.Count; c++)
            output.Add(StreamOf(carried[c], streams[c]));

        List<uint> all = new();
        SubMesh[] subs = new SubMesh[subMeshes];
        for (int s = 0; s < subMeshes; s++)
        {
            subs[s] = new SubMesh { IndexStart = (uint)all.Count, IndexCount = (uint)indices[s].Count };
            all.AddRange(indices[s]);
        }
        return new MeshData { VertexCount = (uint)positions.Count, Streams = [.. output], Indices = all.ToArray(), SubMeshes = subs };
    }

    private static VertexStream StreamOf(VertexSemantic semantic, List<float> values)
    {
        if (semantic == VertexSemantic.Color)
        {
            byte[] bytes = new byte[values.Count];
            for (int i = 0; i < bytes.Length; i++)
                bytes[i] = (byte)MathF.Round(Math.Clamp(values[i], 0, 1) * 255);
            return Stream(semantic, VertexElementFormat.Byte4_Norm, bytes);
        }
        VertexElementFormat format = Dimensions(semantic) switch { 2 => VertexElementFormat.Float2, 3 => VertexElementFormat.Float3, _ => VertexElementFormat.Float4 };
        return Stream(semantic, format, MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(values)).ToArray());
    }

    private static VertexStream Stream(VertexSemantic semantic, VertexElementFormat format, byte[] data) => new() { Semantic = semantic, Format = format, Data = data };

    private readonly record struct Corner(GeometryData.Vertex Vertex, float[][] Values);

    private sealed class CornerComparer : IEqualityComparer<Corner>
    {
        public bool Equals(Corner a, Corner b)
        {
            if (a.Vertex != b.Vertex)
                return false;
            for (int c = 0; c < a.Values.Length; c++)
            {
                if (!a.Values[c].AsSpan().SequenceEqual(b.Values[c]))
                    return false;
            }
            return true;
        }

        public int GetHashCode(Corner corner)
        {
            HashCode hash = new();
            hash.Add(corner.Vertex);
            foreach (float[] values in corner.Values)
            {
                foreach (float value in values)
                    hash.Add(value);
            }
            return hash.ToHashCode();
        }
    }
}
