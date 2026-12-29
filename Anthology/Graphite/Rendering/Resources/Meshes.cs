using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.InteropServices;

using Prowl.Vector;

namespace Prowl.Graphite.Rendering;

/// <summary>A per vertex stream a mesh can supply. Every stream has one canonical GPU format.</summary>
public enum VertexSemantic : byte
{
    Position, Normal, Tangent, Color, UV0, UV1, UV2, UV3, BoneIndices, BoneWeights, Custom0, Custom1
}

/// <summary>One stream of source vertex data, in any supported source format.</summary>
public readonly struct VertexStream
{
    public VertexSemantic Semantic { get; init; }

    /// <summary>Format of <see cref="Data"/>, converted to the stream's canonical format at upload.</summary>
    public VertexElementFormat Format { get; init; }

    /// <summary>Tightly packed source data, one element per vertex.</summary>
    public ReadOnlyMemory<byte> Data { get; init; }
}

/// <summary>A range of a mesh's indices drawn with one material.</summary>
public readonly struct SubMesh
{
    public uint IndexStart { get; init; }
    public uint IndexCount { get; init; }
    public PrimitiveTopology Topology { get; init; }
}

/// <summary>
/// One frame of a blend shape: the deltas it adds at <see cref="Weight"/> (0 to 100), for the vertices it moves only.
/// Normal and tangent deltas are optional, and dropped when the mesh has no such stream.
/// </summary>
public sealed class BlendShapeFrame
{
    public float Weight = 100;
    public uint[] Vertices = [];
    public Float3[] Positions = [];
    public Float3[]? Normals;
    public Float3[]? Tangents;

    /// <summary>A frame from deltas for every vertex, keeping the vertices any of them moves.</summary>
    public static BlendShapeFrame FromDense(float weight, ReadOnlySpan<Float3> positions, ReadOnlySpan<Float3> normals, ReadOnlySpan<Float3> tangents)
    {
        List<uint> vertices = [];
        for (int v = 0; v < positions.Length; v++)
        {
            if (positions[v] != default || (v < normals.Length && normals[v] != default) || (v < tangents.Length && tangents[v] != default))
                vertices.Add((uint)v);
        }
        Float3[]? Pick(ReadOnlySpan<Float3> deltas)
        {
            if (deltas.IsEmpty)
                return null;
            Float3[] picked = new Float3[vertices.Count];
            for (int i = 0; i < picked.Length; i++)
                picked[i] = deltas[(int)vertices[i]];
            return picked;
        }
        return new BlendShapeFrame { Weight = weight, Vertices = [.. vertices], Positions = Pick(positions)!, Normals = Pick(normals), Tangents = Pick(tangents) };
    }
}

/// <summary>A named blend shape, its frames in rising weight.</summary>
public sealed class BlendShapeData
{
    public string Name = "";
    public BlendShapeFrame[] Frames = [];
}

/// <summary>CPU description of a mesh. Graphite keeps no copy of it after upload.</summary>
public sealed class MeshData
{
    public uint VertexCount;
    public VertexStream[] Streams = [];

    /// <summary>Indices into the vertices, 32 bit. Sources with 16 bit indices widen before.</summary>
    public ReadOnlyMemory<uint> Indices;

    public SubMesh[] SubMeshes = [];

    /// <summary>Shapes the mesh morphs by, weighted per renderable with RenderWorld.SetBlendShapeWeights.</summary>
    public BlendShapeData[] BlendShapes = [];

    /// <summary>
    /// Streams the GPU writes instead of the host: room is made for them in the page, nothing is uploaded, and a compute
    /// pass of the host's fills them through <see cref="GpuMesh.TryGetStorage"/>. A mesh with GPU written positions
    /// needs <see cref="Bounds"/> for culling.
    /// </summary>
    public VertexSemantic[] GpuStreams = [];

    /// <summary>Object space bounds every vertex stays inside, required when the GPU writes the positions.</summary>
    public AABB? Bounds;

    /// <summary>How far a vertex stage moves vertices from their positions at most along each axis, in object space, which every chunk's bounds grow by.</summary>
    public Float3 Displacement;

    /// <summary>Whether its triangles are sorted into meshlets that are culled on their own. Without them it uploads sooner and chunks draw whole.</summary>
    public bool Meshlets = true;

    /// <summary>Shapes the mesh is made of in place of vertices, its only data besides <see cref="SubMeshes"/>, null for a mesh with vertices.</summary>
    public MeshShapes? Shapes;

    /// <summary>
    /// A static mesh whose vertices this one draws with indices of its own instead of keeping a copy, such as a coarser
    /// level of detail. The data holds the source's vertex count, its positions for culling bounds, which are not
    /// uploaded again, and the indices and submeshes. It draws nothing while the source is not resident, and follows it
    /// when it moves.
    /// </summary>
    public GpuMesh? VertexSource;
}

/// <summary>
/// Quads or triangles without vertices or indices. Each has a few words, which the vertex stage works its corners out from,
/// see Graphite_ShapeWord. Their shaders give the previous position themselves with Graphite_SetPreviousPosition.
/// </summary>
public sealed class MeshShapes
{
    /// <summary>Shapes drawn and culled as a unit.</summary>
    public const int PerChunk = 1024;

    public int Count;

    /// <summary>4 for quads, which are the triangles 0 1 2 and 0 2 3, or 3 for triangles.</summary>
    public int Corners = 4;

    /// <summary>Words of one shape.</summary>
    public int Stride = 1;

    /// <summary>The words of all shapes one after another, then any others the shader looks up from Graphite_ShapeStart.</summary>
    public ReadOnlyMemory<uint> Words;

    /// <summary>Object space bounds of every <see cref="PerChunk"/> shapes.</summary>
    public ReadOnlyMemory<AABB> Bounds;
}

/// <summary>A blend shape frame's words as they are placed: its weight, delta count and where each delta array starts.</summary>
internal readonly record struct BlendFrameLayout(float Weight, uint[] Vertices, uint[] Positions, uint[]? Normals, uint[]? Tangents)
{
    public uint Words => (uint)(Vertices.Length + Positions.Length + (Normals?.Length ?? 0) + (Tangents?.Length ?? 0));
}

/// <summary>A part of a submesh drawn and culled as a unit, about <see cref="MeshLayout.ChunkTriangles"/> triangles.</summary>
/// <summary>A run of a submesh's indices culled and drawn on its own, and its meshlets in the mesh's, none when it draws only whole.</summary>
internal readonly record struct MeshChunk(int SubMesh, uint IndexStart, uint IndexCount, AABB Bounds, int FirstMeshlet = 0, int MeshletCount = 0);

/// <summary>
/// A mesh converted to the canonical streams and split into chunks, ready to copy into a geometry page. Each stream
/// is a run of 32 bit words; positions are their own stream so depth only passes read 12 bytes a vertex. Its big arrays
/// are borrowed and may be longer than what they hold, and go back with <see cref="Release"/>.
/// </summary>
internal sealed class MeshLayout
{
    /// <summary>Triangles per chunk. Big enough that per chunk culling stays cheap, small enough to cull big meshes finely.</summary>
    public const int ChunkTriangles = 2048;

    /// <summary>Number of canonical streams.</summary>
    public const int StreamCount = 12;

    private static readonly uint[] s_wordsPerVertex = [3, 3, 4, 1, 2, 2, 2, 2, 2, 2, 4, 4];

    /// <summary>Words of one vertex in a stream's canonical format.</summary>
    public static uint WordsPerVertex(VertexSemantic semantic) => s_wordsPerVertex[(int)semantic];

    public uint VertexCount { get; }

    /// <summary>Canonical data per stream, null for streams the mesh does not supply, see <see cref="Stream"/>.</summary>
    public uint[]?[] Streams { get; } = new uint[StreamCount][];

    /// <summary>Bit per <see cref="VertexSemantic"/> the mesh supplies.</summary>
    public uint StreamsPresent { get; }

    public ReadOnlySpan<uint> Indices => _indices.AsSpan(0, IndexCount);
    public int IndexCount { get; }
    public SubMesh[] SubMeshes { get; }
    public MeshChunk[] Chunks { get; }
    public AABB Bounds { get; }

    /// <summary>Every chunk's meshlets, chunk by chunk, see <see cref="MeshletBuilder"/>.</summary>
    public ReadOnlySpan<Meshlet> Meshlets => _meshlets.AsSpan(0, MeshletCount);
    public int MeshletCount { get; }

    private uint[] _indices;
    private Meshlet[] _meshlets;

    [ThreadStatic] private static List<Meshlet>? s_meshlets;

    /// <summary>Total words of vertex data across the present streams.</summary>
    public uint VertexWords { get; }

    /// <summary>Every blend shape frame, shape by shape, and each shape's first frame and frame count.</summary>
    public BlendFrameLayout[] BlendFrames { get; } = [];

    /// <summary>The mesh whose vertices this one draws, null for one with its own, see <see cref="MeshData.VertexSource"/>.</summary>
    public GpuMesh? VertexSource { get; }
    public (int First, int Count)[] BlendShapes { get; } = [];

    /// <summary>Total words of the blend shape frames.</summary>
    public uint BlendWords { get; }

    /// <summary>The words of a stream the mesh supplies.</summary>
    public ReadOnlySpan<uint> Stream(int stream) => Streams[stream].AsSpan(0, (int)(s_wordsPerVertex[stream] * VertexCount));

    /// <summary>Gives the borrowed arrays back once nothing reads the layout again.</summary>
    public void Release()
    {
        foreach (uint[]? stream in Streams)
        {
            if (stream != null)
                ArrayPool<uint>.Shared.Return(stream);
        }
        Array.Clear(Streams);
        ArrayPool<uint>.Shared.Return(_indices);
        ArrayPool<Meshlet>.Shared.Return(_meshlets);
        ArrayPool<uint>.Shared.Return(_shapeWords);
        (_indices, _meshlets, _shapeWords) = ([], [], []);
    }

    /// <summary>The words of a mesh made of shapes, its shapes' corners, 0 for one with vertices, and the words of one shape.</summary>
    public ReadOnlySpan<uint> ShapeWords => _shapeWords.AsSpan(0, _shapeWordCount);
    public int ShapeCorners { get; }
    public int ShapeStride { get; }

    private uint[] _shapeWords = [];
    private readonly int _shapeWordCount;

    private MeshLayout(MeshData data, MeshShapes shapes)
    {
        int chunks = (shapes.Count + MeshShapes.PerChunk - 1) / MeshShapes.PerChunk;
        if (data.Streams.Length > 0 || data.Indices.Length > 0 || data.SubMeshes.Length > 0 || data.VertexSource != null || data.BlendShapes.Length > 0 || data.GpuStreams.Length > 0)
            throw new ArgumentException("A mesh made of shapes has no vertices, indices or submeshes.");
        if (shapes.Corners is not (3 or 4) || shapes.Stride < 1 || shapes.Words.Length < (long)shapes.Count * shapes.Stride || shapes.Bounds.Length < chunks)
            throw new ArgumentException("A mesh made of shapes needs 3 or 4 corners, words for every shape and bounds for every chunk.");

        (ShapeCorners, ShapeStride, _shapeWordCount) = (shapes.Corners, shapes.Stride, shapes.Words.Length);
        VertexCount = (uint)(shapes.Count * shapes.Corners);
        VertexWords = (uint)shapes.Words.Length;
        _shapeWords = ArrayPool<uint>.Shared.Rent(_shapeWordCount);
        shapes.Words.Span.CopyTo(_shapeWords);
        (_indices, _meshlets) = ([], []);

        uint perShape = ShapeCorners == 4 ? 6u : 3u;
        SubMeshes = [new SubMesh { IndexStart = 0, IndexCount = (uint)shapes.Count * perShape, Topology = PrimitiveTopology.TriangleList }];
        Chunks = new MeshChunk[chunks];
        AABB bounds = Empty;
        for (int c = 0; c < chunks; c++)
        {
            AABB own = shapes.Bounds.Span[c];
            own = new AABB { Min = own.Min - data.Displacement, Max = own.Max + data.Displacement };
            Chunks[c] = new MeshChunk(0, 0, (uint)Math.Min(shapes.Count - c * MeshShapes.PerChunk, MeshShapes.PerChunk) * perShape, own);
            bounds.Encapsulate(own);
        }
        Bounds = chunks > 0 ? bounds : new AABB(Float3.Zero, Float3.Zero);
    }

    public static MeshLayout Of(MeshData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        return data.Shapes is { } shapes ? new MeshLayout(data, shapes) : new MeshLayout(data);
    }

    public MeshLayout(MeshData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        VertexCount = data.VertexCount;
        VertexSource = data.VertexSource;
        if (VertexSource != null && (data.BlendShapes.Length > 0 || data.GpuStreams.Length > 0 || Array.Exists(data.Streams, s => s.Semantic != VertexSemantic.Position)))
            throw new ArgumentException("A mesh drawing another's vertices holds only their positions, for its bounds.");

        foreach (VertexStream stream in data.Streams)
        {
            if (Streams[(int)stream.Semantic] != null)
                throw new ArgumentException($"The mesh supplies the {stream.Semantic} stream twice.");

            uint words = WordsPerVertex(stream.Semantic) * data.VertexCount;
            uint[] canonical = ArrayPool<uint>.Shared.Rent((int)words);
            Convert(stream, data.VertexCount, canonical);
            Streams[(int)stream.Semantic] = canonical;
            StreamsPresent |= 1u << (int)stream.Semantic;
            VertexWords += words;
        }

        foreach (VertexSemantic semantic in data.GpuStreams)
        {
            if ((StreamsPresent & (1u << (int)semantic)) != 0)
                throw new ArgumentException($"The mesh supplies the {semantic} stream twice.");
            StreamsPresent |= 1u << (int)semantic;
        }

        uint[]? positions = Streams[(int)VertexSemantic.Position];
        if (positions == null && (StreamsPresent & 1u) == 0)
            throw new ArgumentException("A mesh needs a Position stream.");
        if (positions == null && data.Bounds == null)
            throw new ArgumentException("A mesh whose positions the GPU writes needs Bounds.");

        IndexCount = data.Indices.Length;
        _indices = ArrayPool<uint>.Shared.Rent(IndexCount);
        data.Indices.Span.CopyTo(_indices);
        foreach (uint index in Indices)
        {
            if (index >= data.VertexCount)
                throw new ArgumentException($"Index {index} is past the {data.VertexCount} vertices.");
        }

        SubMeshes = data.SubMeshes.Length > 0
            ? (SubMesh[])data.SubMeshes.Clone()
            : [new SubMesh { IndexStart = 0, IndexCount = (uint)IndexCount, Topology = PrimitiveTopology.TriangleList }];

        List<MeshChunk> chunks = [];
        List<bool> splits = [];
        AABB bounds = Empty;
        for (int s = 0; s < SubMeshes.Length; s++)
        {
            SubMesh sub = SubMeshes[s];
            if ((ulong)sub.IndexStart + sub.IndexCount > (ulong)IndexCount)
                throw new ArgumentException($"Submesh {s} reaches past the {IndexCount} indices.");

            uint chunkIndices = ChunkIndexCount(sub.Topology);
            for (uint start = 0; start < sub.IndexCount; start += chunkIndices)
            {
                uint count = Math.Min(chunkIndices, sub.IndexCount - start);
                AABB chunkBounds = positions != null ? BoundsOf(positions, _indices.AsSpan((int)(sub.IndexStart + start), (int)count)) : data.Bounds!.Value;
                chunkBounds = new AABB { Min = chunkBounds.Min - data.Displacement, Max = chunkBounds.Max + data.Displacement };
                chunks.Add(new MeshChunk(s, sub.IndexStart + start, count, chunkBounds));
                splits.Add(data.Meshlets && positions != null && sub.Topology == PrimitiveTopology.TriangleList);
                bounds.Encapsulate(chunkBounds);
            }
        }

        // Each chunk's meshlets, built side by side as chunks share no indices
        List<Meshlet> meshlets = s_meshlets ??= [];
        meshlets.Clear();
        void Split(int c, List<Meshlet> into)
        {
            if (splits[c])
                MeshletBuilder.Build(_indices.AsSpan((int)chunks[c].IndexStart, (int)chunks[c].IndexCount), positions!, data.Displacement, into);
        }
        List<Meshlet>[]? perChunk = chunks.Count > 2 ? new List<Meshlet>[chunks.Count] : null;
        if (perChunk != null)
            System.Threading.Tasks.Parallel.For(0, chunks.Count, c => Split(c, perChunk[c] = []));
        for (int c = 0; c < chunks.Count; c++)
        {
            int first = meshlets.Count;
            if (perChunk != null)
                meshlets.AddRange(perChunk[c]);
            else
                Split(c, meshlets);
            chunks[c] = chunks[c] with { FirstMeshlet = first, MeshletCount = meshlets.Count - first };
        }

        Chunks = [.. chunks];
        MeshletCount = meshlets.Count;
        _meshlets = ArrayPool<Meshlet>.Shared.Rent(MeshletCount);
        meshlets.CopyTo(_meshlets);
        Bounds = chunks.Count > 0 ? bounds : new AABB(Float3.Zero, Float3.Zero);
        if (VertexSource != null)
            VertexWords = 0;

        List<BlendFrameLayout> frames = [];
        BlendShapes = new (int, int)[data.BlendShapes.Length];
        for (int s = 0; s < data.BlendShapes.Length; s++)
        {
            BlendShapeData shape = data.BlendShapes[s];
            BlendShapes[s] = (frames.Count, shape.Frames.Length);
            for (int f = 0; f < shape.Frames.Length; f++)
            {
                BlendShapeFrame frame = shape.Frames[f];
                if (!float.IsFinite(frame.Weight) || (f > 0 && frame.Weight <= shape.Frames[f - 1].Weight))
                    throw new ArgumentException($"Blend shape {shape.Name} needs finite frame weights in rising order.");
                int moved = frame.Vertices.Length;
                if (frame.Positions.Length != moved || (frame.Normals != null && frame.Normals.Length != moved) || (frame.Tangents != null && frame.Tangents.Length != moved))
                    throw new ArgumentException($"Blend shape {shape.Name} frame {f} needs one delta of each kind per vertex it moves.");
                foreach (uint vertex in frame.Vertices)
                {
                    if (vertex >= data.VertexCount)
                        throw new ArgumentException($"Blend shape {shape.Name} frame {f} moves vertex {vertex} of {data.VertexCount}.");
                }
                bool normals = frame.Normals != null && Streams[(int)VertexSemantic.Normal] != null;
                bool tangents = frame.Tangents != null && Streams[(int)VertexSemantic.Tangent] != null;
                BlendFrameLayout placed = new(frame.Weight, (uint[])frame.Vertices.Clone(), Words(frame.Positions), normals ? Words(frame.Normals!) : null, tangents ? Words(frame.Tangents!) : null);
                frames.Add(placed);
                BlendWords += placed.Words;
            }
        }
        BlendFrames = [.. frames];
    }

    private static uint[] Words(Float3[] deltas) => MemoryMarshal.Cast<Float3, uint>(deltas.AsSpan()).ToArray();

    private static AABB Empty => new() { Min = new Float3(float.MaxValue), Max = new Float3(float.MinValue) };

    // Strips continue across chunk edges, so they are not split.
    internal static uint ChunkIndexCount(PrimitiveTopology topology) => topology switch
    {
        PrimitiveTopology.TriangleList => ChunkTriangles * 3,
        PrimitiveTopology.LineList => ChunkTriangles * 2,
        PrimitiveTopology.PointList => ChunkTriangles,
        _ => uint.MaxValue,
    };

    private static AABB BoundsOf(uint[] positions, ReadOnlySpan<uint> indices)
    {
        AABB bounds = Empty;
        foreach (uint index in indices)
        {
            int at = (int)index * 3;
            bounds.Encapsulate(new Float3(
                BitConverter.UInt32BitsToSingle(positions[at]),
                BitConverter.UInt32BitsToSingle(positions[at + 1]),
                BitConverter.UInt32BitsToSingle(positions[at + 2])));
        }
        return bounds;
    }

    internal static uint[] Convert(in VertexStream stream, uint vertexCount)
    {
        uint[] output = new uint[WordsPerVertex(stream.Semantic) * vertexCount];
        Convert(stream, vertexCount, output);
        return output;
    }

    private static void Convert(in VertexStream stream, uint vertexCount, Span<uint> output)
    {
        uint words = WordsPerVertex(stream.Semantic);
        uint sourceSize = stream.Format.GetSizeInBytes();
        if ((ulong)stream.Data.Length < (ulong)sourceSize * vertexCount)
            throw new ArgumentException($"The {stream.Semantic} stream holds {stream.Data.Length} bytes but {vertexCount} vertices of {stream.Format} need {sourceSize * vertexCount}.");

        ReadOnlySpan<byte> source = stream.Data.Span;
        Kind kind = KindOf(stream.Semantic);

        if (kind == Kind.Float && IsFloat32(stream.Format) && ComponentsOf(stream.Format) == words)
        {
            MemoryMarshal.Cast<byte, uint>(source[..(int)(words * 4 * vertexCount)]).CopyTo(output);
            return;
        }

        Span<float> components = stackalloc float[4];
        for (uint v = 0; v < vertexCount; v++)
        {
            ReadOnlySpan<byte> element = source.Slice((int)(v * sourceSize), (int)sourceSize);
            int count = Read(stream.Format, element, components);
            int at = (int)(v * words);
            switch (kind)
            {
                case Kind.Float:
                    for (int c = 0; c < words; c++)
                        output[at + c] = BitConverter.SingleToUInt32Bits(c < count ? components[c] : DefaultComponent(stream.Semantic, c));
                    break;
                case Kind.Unorm8x4:
                    output[at] = PackUnorm8(components, count);
                    break;
                case Kind.Uint16x4:
                    output[at] = (uint)Clamp16(components[0]) | ((uint)Clamp16(count > 1 ? components[1] : 0) << 16);
                    output[at + 1] = (uint)Clamp16(count > 2 ? components[2] : 0) | ((uint)Clamp16(count > 3 ? components[3] : 0) << 16);
                    break;
                case Kind.Unorm16x4:
                    output[at] = PackUnorm16(components[0]) | (PackUnorm16(count > 1 ? components[1] : 0) << 16);
                    output[at + 1] = PackUnorm16(count > 2 ? components[2] : 0) | (PackUnorm16(count > 3 ? components[3] : 0) << 16);
                    break;
            }
        }
    }

    private enum Kind { Float, Unorm8x4, Uint16x4, Unorm16x4 }

    private static Kind KindOf(VertexSemantic semantic) => semantic switch
    {
        VertexSemantic.Color => Kind.Unorm8x4,
        VertexSemantic.BoneIndices => Kind.Uint16x4,
        VertexSemantic.BoneWeights => Kind.Unorm16x4,
        _ => Kind.Float,
    };

    // A tangent without a stored handedness is right handed.
    private static float DefaultComponent(VertexSemantic semantic, int component) => semantic == VertexSemantic.Tangent && component == 3 ? 1f : 0f;

    private static bool IsFloat32(VertexElementFormat format)
        => format is VertexElementFormat.Float1 or VertexElementFormat.Float2 or VertexElementFormat.Float3 or VertexElementFormat.Float4;

    private static int ComponentsOf(VertexElementFormat format) => format switch
    {
        VertexElementFormat.Float1 or VertexElementFormat.UInt1 or VertexElementFormat.Int1 or VertexElementFormat.Half1 => 1,
        VertexElementFormat.Float2 or VertexElementFormat.UInt2 or VertexElementFormat.Int2 or VertexElementFormat.Half2
            or VertexElementFormat.Byte2_Norm or VertexElementFormat.Byte2 or VertexElementFormat.SByte2_Norm or VertexElementFormat.SByte2
            or VertexElementFormat.UShort2_Norm or VertexElementFormat.UShort2 or VertexElementFormat.Short2_Norm or VertexElementFormat.Short2 => 2,
        VertexElementFormat.Float3 or VertexElementFormat.UInt3 or VertexElementFormat.Int3 => 3,
        _ => 4,
    };

    // Reads one source element into floats, normalised formats to their unit range and integers to their value.
    private static int Read(VertexElementFormat format, ReadOnlySpan<byte> e, Span<float> c)
    {
        int count = ComponentsOf(format);
        for (int i = 0; i < count; i++)
        {
            c[i] = format switch
            {
                VertexElementFormat.Float1 or VertexElementFormat.Float2 or VertexElementFormat.Float3 or VertexElementFormat.Float4
                    => BinaryPrimitives.ReadSingleLittleEndian(e[(i * 4)..]),
                VertexElementFormat.Half1 or VertexElementFormat.Half2 or VertexElementFormat.Half4
                    => (float)BinaryPrimitives.ReadHalfLittleEndian(e[(i * 2)..]),
                VertexElementFormat.Byte2_Norm or VertexElementFormat.Byte4_Norm => e[i] / 255f,
                VertexElementFormat.Byte2 or VertexElementFormat.Byte4 => e[i],
                VertexElementFormat.SByte2_Norm or VertexElementFormat.SByte4_Norm => Math.Max((sbyte)e[i] / 127f, -1f),
                VertexElementFormat.SByte2 or VertexElementFormat.SByte4 => (sbyte)e[i],
                VertexElementFormat.UShort2_Norm or VertexElementFormat.UShort4_Norm => BinaryPrimitives.ReadUInt16LittleEndian(e[(i * 2)..]) / 65535f,
                VertexElementFormat.UShort2 or VertexElementFormat.UShort4 => BinaryPrimitives.ReadUInt16LittleEndian(e[(i * 2)..]),
                VertexElementFormat.Short2_Norm or VertexElementFormat.Short4_Norm => Math.Max(BinaryPrimitives.ReadInt16LittleEndian(e[(i * 2)..]) / 32767f, -1f),
                VertexElementFormat.Short2 or VertexElementFormat.Short4 => BinaryPrimitives.ReadInt16LittleEndian(e[(i * 2)..]),
                VertexElementFormat.UInt1 or VertexElementFormat.UInt2 or VertexElementFormat.UInt3 or VertexElementFormat.UInt4
                    => BinaryPrimitives.ReadUInt32LittleEndian(e[(i * 4)..]),
                VertexElementFormat.Int1 or VertexElementFormat.Int2 or VertexElementFormat.Int3 or VertexElementFormat.Int4
                    => BinaryPrimitives.ReadInt32LittleEndian(e[(i * 4)..]),
                _ => throw new ArgumentException($"Vertex format {format} is not supported."),
            };
        }
        return count;
    }

    private static uint PackUnorm8(ReadOnlySpan<float> c, int count)
    {
        uint packed = 0;
        for (int i = 0; i < 4; i++)
        {
            float value = i < count ? c[i] : 1f;
            packed |= (uint)MathF.Round(Math.Clamp(value, 0f, 1f) * 255f) << (i * 8);
        }
        return packed;
    }

    private static uint PackUnorm16(float value) => (uint)MathF.Round(Math.Clamp(value, 0f, 1f) * 65535f);

    private static ushort Clamp16(float value) => (ushort)Math.Clamp(value, 0f, 65535f);
}
