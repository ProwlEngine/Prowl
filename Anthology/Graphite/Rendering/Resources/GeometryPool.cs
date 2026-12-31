using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

using Prowl.Vector;

namespace Prowl.Graphite.Rendering;

/// <summary>
/// A mesh uploaded to a geometry page. Its id is dense and stable for its life, and it draws nothing until its data is
/// resident on the GPU.
/// </summary>
public sealed class GpuMesh : IDisposable
{
    private readonly GeometryPool _pool;
    private uint _version;

    internal GpuMesh(GeometryPool pool, int id)
    {
        _pool = pool;
        Id = id;
    }

    /// <summary>Dense id, unique among live meshes of the renderer.</summary>
    public int Id { get; }

    private sealed record Info(AABB Bounds, int SubMeshCount, int ChunkCount);

    private Info _info = new(default, 0, 0);

    /// <summary>Bounds of the data last given, which may not be resident yet.</summary>
    public AABB Bounds => Volatile.Read(ref _info).Bounds;

    public int SubMeshCount => Volatile.Read(ref _info).SubMeshCount;

    public int ChunkCount => Volatile.Read(ref _info).ChunkCount;

    internal void Describe(MeshLayout layout) => Volatile.Write(ref _info, new Info(layout.Bounds, layout.SubMeshes.Length, layout.Chunks.Length));

    /// <summary>Bumps on every <see cref="SetData"/>.</summary>
    public uint Version => Volatile.Read(ref _version);

    private GpuSdf? _sdf;

    /// <summary>The mesh's signed distance field, which puts its renderables in their world's scene SDF. Any thread.</summary>
    public GpuSdf? Sdf
    {
        get => Volatile.Read(ref _sdf);
        set => Volatile.Write(ref _sdf, value);
    }

    public bool IsDisposed { get; private set; }

    /// <summary>
    /// Whether the mesh's data has been placed on the GPU and can draw. A renderable switched to a mesh that is not
    /// resident yet draws nothing until it is, so swap meshes once this is true to avoid a blank frame. Any thread.
    /// </summary>
    public bool IsResident => Volatile.Read(ref _placement) != null;

    /// <summary>Where the data lives, null until it is resident. Render thread only.</summary>
    internal MeshPlacement? Placement
    {
        get => _placement;
        set
        {
            _placement = value;
            if (value != null)
                _placements++;
        }
    }

    private MeshPlacement? _placement;
    private uint _placements;

    /// <summary>
    /// Where a resident mesh's vertex streams live, for a compute pass writing its <see cref="MeshData.GpuStreams"/>.
    /// False until the mesh is resident. A new <see cref="GpuMeshStorage.Placement"/> means the mesh moved and its GPU
    /// streams have to be written again. Render thread, such as in a RenderProvider's Compute.
    /// </summary>
    public bool TryGetStorage(out GpuMeshStorage storage)
    {
        if (_placement is not { } placement)
        {
            storage = default;
            return false;
        }
        storage = new GpuMeshStorage(_pool.Pages[placement.Page].Vertices, placement.StreamOffsets, placement.VertexCount, _placements);
        return true;
    }

    /// <summary>Replaces the mesh's data, keeping its id. Thread safe, the upload happens on a later frame.</summary>
    public void SetData(MeshData data)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        MeshLayout layout = MeshLayout.Of(data);
        Interlocked.Increment(ref _version);
        Describe(layout);
        _pool.Queue(this, layout);
    }

    /// <summary>
    /// Overwrites one vertex stream in place and keeps everything else, for data that changes often while the shape
    /// stays. The stream must exist and match the vertex count of the data last given, otherwise
    /// the write is dropped. Thread safe, the upload happens on a later frame.
    /// </summary>
    public void SetStream(in VertexStream stream, uint vertexCount)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        _pool.QueueStream(this, (int)stream.Semantic, MeshLayout.Convert(stream, vertexCount));
    }

    /// <summary>Frees the mesh's geometry once the GPU no longer uses it.</summary>
    public void Dispose()
    {
        if (IsDisposed)
            return;

        IsDisposed = true;
        _pool.QueueRelease(this);
    }
}

/// <summary>
/// A resident mesh's vertex streams: the page buffer holding them as 32 bit words, and the first word of each stream.
/// Each stream is tightly packed in its canonical layout, Position and Normal 3 floats, Tangent 4, UVs 2, Custom 4.
/// </summary>
public readonly struct GpuMeshStorage
{
    private readonly uint[] _offsets;

    internal GpuMeshStorage(DeviceBuffer vertices, uint[] offsets, uint vertexCount, uint placement)
    {
        Vertices = vertices;
        _offsets = offsets;
        VertexCount = vertexCount;
        Placement = placement;
    }

    /// <summary>The page's word buffer, shared with other meshes.</summary>
    public DeviceBuffer Vertices { get; }

    public uint VertexCount { get; }

    /// <summary>Counts the mesh's placements, so a host notices when it moved.</summary>
    public uint Placement { get; }

    /// <summary>The word the stream starts at in <see cref="Vertices"/>.</summary>
    public uint StreamOffset(VertexSemantic semantic) => _offsets[(int)semantic];

    /// <summary>Words one vertex of the stream takes.</summary>
    public static uint WordsPerVertex(VertexSemantic semantic) => MeshLayout.WordsPerVertex(semantic);
}

/// <summary>A placed blend shape frame: its weight, delta count, and the first word of each delta array, none when absent.</summary>
internal readonly record struct BlendFrame(float Weight, uint Count, uint Vertices, uint Positions, uint Normals, uint Tangents)
{
    public const uint None = uint.MaxValue;
}

/// <summary>Where a mesh's data lives: its page, its ranges, each present stream's first word, and its chunk records.</summary>
internal sealed class MeshPlacement
{
    public const uint None = uint.MaxValue;

    /// <summary>The first word of a copy's second range of positions, which takes turns with its own, or none.</summary>
    public uint SecondPositions = None;

    /// <summary>The mesh's blend shape frames, after its streams, and each shape's first frame and count. Copies have none.</summary>
    public BlendFrame[] BlendFrames = [];
    public (int First, int Count)[] BlendShapes = [];

    public required int Page;
    public required RangeAllocation Vertices;
    public required RangeAllocation Indices;
    public required RangeAllocation ChunkRange;
    public required uint[] StreamOffsets;
    public required uint StreamsPresent;
    public required uint VertexCount;
    public required MeshChunk[] Chunks;
    public required SubMesh[] SubMeshes;
    public required AABB Bounds;

    /// <summary>Words of one shape and corners of it for a mesh made of shapes, whose indices are its page's. 0 for one with vertices.</summary>
    public uint ShapeStride;
    public int ShapeCorners;

    /// <summary>Whether the vertices are another mesh's, so only the indices and chunks are this placement's own.</summary>
    public bool SharesVertices;

    /// <summary>First index of the mesh in its page's index buffer. Chunk index starts are relative to it.</summary>
    public uint IndexBase => Indices.Offset;

    /// <summary>Index of the mesh's first chunk in the chunk table.</summary>
    public uint FirstChunk => ChunkRange.Offset;

    /// <summary>How many meshlets the mesh has and their range in the meshlet table. Copies and transient placements have none.</summary>
    public int MeshletCount;
    public RangeAllocation MeshletRange;
}

[InlineArray(MeshLayout.StreamCount)]
internal struct StreamOffsets
{
    private uint _first;
}

/// <summary>A chunk table entry as std430 sees it, 112 bytes. Stream offsets are absolute words in the page's vertex buffer.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct ChunkRecord
{
    public StreamOffsets StreamOffsets;
    public Float3 BoundsMin;
    public uint StreamsPresent;
    public Float3 BoundsMax;
    public uint Page;
    public uint FirstIndex;
    public uint IndexCount;
    public uint Mesh;
    public uint SubMesh;
    public uint FirstMeshlet;
    public uint MeshletCount;
    private ulong _pad;
}

/// <summary>A mesh table entry as std430 sees it, 32 bytes, indexed by mesh id. A freed mesh has no chunks.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct MeshRecord
{
    public Float3 BoundsMin;
    public uint FirstChunk;
    public Float3 BoundsMax;
    public uint ChunkCount;
}

/// <summary>One fixed size page of geometry: a word buffer for vertex streams and a 32 bit index buffer.</summary>
internal sealed class GeometryPage(RangeAllocator vertexWords, RangeAllocator indices, PersistentBuffer vertexBuffer, PersistentBuffer indexBuffer)
{
    public RangeAllocator VertexWords { get; } = vertexWords;
    public RangeAllocator IndexSpace { get; } = indices;
    public PersistentBuffer VertexBuffer { get; } = vertexBuffer;
    public PersistentBuffer IndexBuffer { get; } = indexBuffer;
    public DeviceBuffer Vertices => VertexBuffer.Buffer!;
    public DeviceBuffer Indices => IndexBuffer.Buffer!;
    public bool Empty => VertexWords.Used == 0 && IndexSpace.Used == Quads.Size + Triangles.Size;

    /// <summary>The indices of a full chunk of quads or triangles, which all meshes made of shapes share. Empty until one needs them.</summary>
    public RangeAllocation Quads, Triangles;

    /// <summary>Frames it has held nothing as the last page.</summary>
    public int IdleFrames;

    private readonly Dictionary<PrimitiveTopology, VertexSource> _sources = [];

    /// <summary>Its index buffer as draws of a topology bind it.</summary>
    public VertexSource Source(PrimitiveTopology topology)
    {
        if (!_sources.TryGetValue(topology, out VertexSource? source))
            _sources[topology] = source = new VertexSource(topology).SetIndexBuffer(Indices, IndexFormat.UInt32, Indices.SizeInBytes / 4);
        return source;
    }
}

/// <summary>
/// All geometry, in fixed size pages that are never grown or copied, so draws of different meshes in one page merge into
/// one indirect call. The last pages are given back once they have been empty for a while. Creation, data changes and disposal are queued from any thread and applied on the render thread,
/// and freed ranges and ids wait until the GPU retires the frame that freed them. Chunk and mesh records live in two
/// tables every pass can read.
/// </summary>
internal sealed class GeometryPool(GraphicsDevice device, RenderStore store, uint pageVertexWords = GeometryPool.DefaultPageVertexWords, uint pageIndices = GeometryPool.DefaultPageIndices)
{
    /// <summary>Words of vertex data per page, 96 MB.</summary>
    public const uint DefaultPageVertexWords = 24u << 20;

    /// <summary>Indices per page, 32 MB.</summary>
    public const uint DefaultPageIndices = 8u << 20;

    /// <summary>Frames an empty last page is kept before its memory is given back.</summary>
    public const int IdlePageFrames = 120;

    private const uint StreamAlignment = 4;
    private const uint MaxChunks = 1u << 26;
    private const uint MaxMeshlets = 1u << 27;

    private readonly object _lock = new();
    private readonly List<(GpuMesh Mesh, MeshLayout? Layout)> _pending = [];
    private readonly List<GpuMesh> _disposed = [];
    private readonly List<(GpuMesh Mesh, int Stream, uint[] Words)> _streamWrites = [];
    private readonly Stack<int> _freeIds = new();
    private int _nextId;

    private readonly RangeAllocator _chunkSpace = new(MaxChunks);
    private readonly RangeAllocator _meshletSpace = new(MaxMeshlets);
    private readonly List<(ulong Execution, MeshPlacement Placement)> _retiringRanges = [];
    private readonly List<(ulong Execution, int Id)> _retiringIds = [];

    // Meshes drawing another's vertices, by that mesh, with their layouts to place again whenever it moves
    private readonly Dictionary<GpuMesh, List<(GpuMesh Mesh, MeshLayout Layout)>> _dependents = [];
    private readonly List<(GpuMesh Mesh, MeshLayout Layout)> _deferred = [];

    public List<GeometryPage> Pages { get; } = [];

    public GpuTable Chunks { get; } = GpuTable.Of<ChunkRecord>(device, store, "Graphite.ChunkTable", 1024);

    public GpuTable Meshes { get; } = GpuTable.Of<MeshRecord>(device, store, "Graphite.MeshTable", 256);

    public GpuTable Meshlets { get; } = GpuTable.Of<MeshletRecord>(device, store, "Graphite.MeshletTable", 1024);

    /// <summary>Creates a mesh and queues its upload. Thread safe.</summary>
    public GpuMesh Create(MeshData data)
    {
        MeshLayout layout = MeshLayout.Of(data);
        lock (_lock)
        {
            GpuMesh mesh = new(this, _freeIds.Count > 0 ? _freeIds.Pop() : _nextId++);
            mesh.Describe(layout);
            _pending.Add((mesh, layout));
            return mesh;
        }
    }

    internal void Queue(GpuMesh mesh, MeshLayout layout)
    {
        lock (_lock)
            _pending.Add((mesh, layout));
    }

    internal void QueueRelease(GpuMesh mesh)
    {
        lock (_lock)
            _disposed.Add(mesh);
    }

    /// <summary>Lets the next apply free the meshes disposed so far, so they leave along with the renderables that drew them. Host thread, render thread idle.</summary>
    public void Extract()
    {
        lock (_lock)
        {
            foreach (GpuMesh mesh in _disposed)
                _pending.Add((mesh, null));
            _disposed.Clear();
        }
    }

    internal void QueueStream(GpuMesh mesh, int stream, uint[] words)
    {
        lock (_lock)
            _streamWrites.Add((mesh, stream, words));
    }

    /// <summary>
    /// Writes queued single stream updates for resident meshes. Writes for meshes still waiting on new data, or placed in
    /// this same apply, stay queued so they land after the full upload.
    /// </summary>
    private long ApplyStreamWrites(Uploader uploader, List<GpuMesh> placedNow)
    {
        if (_streamWrites.Count == 0)
            return 0;
        HashSet<GpuMesh> waiting = [with(placedNow)];
        foreach ((GpuMesh mesh, MeshLayout? _) in _pending)
            waiting.Add(mesh);
        long bytes = 0;
        int kept = 0;
        for (int i = 0; i < _streamWrites.Count; i++)
        {
            (GpuMesh Mesh, int Stream, uint[] Words) write = _streamWrites[i];
            if (write.Mesh.IsDisposed)
                continue;
            if (write.Mesh.Placement is { SharesVertices: true })
                continue;
            if (write.Mesh.Placement is not { } placement || waiting.Contains(write.Mesh))
            {
                _streamWrites[kept++] = write;
                continue;
            }
            uint expected = placement.VertexCount * MeshLayout.WordsPerVertex((VertexSemantic)write.Stream);
            if ((placement.StreamsPresent & (1u << write.Stream)) == 0 || write.Words.Length != expected)
                continue;
            uploader.Write(Pages[placement.Page].Vertices, placement.StreamOffsets[write.Stream], write.Words);
            bytes += write.Words.Length * 4L;
        }
        _streamWrites.RemoveRange(kept, _streamWrites.Count - kept);
        return bytes;
    }

    /// <summary>
    /// Places queued meshes and writes their data and records through the uploader, stopping at the byte budget once
    /// something was applied. Meshes whose placement changed are added to <paramref name="changed"/>. Freed ranges wait
    /// for <paramref name="lastDispatched"/>, the newest execution that may still read them. Returns true when the set
    /// of buffers changed, a page was added or a table moved, so graphs importing them need a rebuild.
    /// </summary>
    public bool Apply(Uploader uploader, ulong lastDispatched, long budgetBytes, List<GpuMesh> changed)
    {
        int pagesBefore = Pages.Count;
        long spent = 0;
        lock (_lock)
        {
            int applied = 0;
            for (; applied < _pending.Count; applied++)
            {
                (GpuMesh mesh, MeshLayout? layout) = _pending[applied];
                if (layout == null)
                {
                    Release(mesh, lastDispatched);
                    Meshes.Set((uint)mesh.Id, default(MeshRecord));
                    _retiringIds.Add((lastDispatched, mesh.Id));
                    changed.Add(mesh);
                    Forget(mesh, lastDispatched, changed);
                    continue;
                }

                if (mesh.IsDisposed)
                    continue;

                long bytes = ((long)layout.VertexWords + layout.BlendWords + layout.IndexCount) * 4;
                if (spent > 0 && spent + bytes > budgetBytes)
                    break;

                MeshPlacement placement;
                if (layout.VertexSource is { } source)
                {
                    Depend(source, mesh, layout);
                    if (source.IsDisposed || source.Placement is not { SharesVertices: false } shared || shared.VertexCount != layout.VertexCount
                        || PlaceShared(shared, layout) is not { } own)
                    {
                        Release(mesh, lastDispatched);
                        if (!source.IsDisposed)
                            _deferred.Add((mesh, layout));
                        continue;
                    }
                    Release(mesh, lastDispatched);
                    placement = own;
                }
                else
                {
                    Release(mesh, lastDispatched);
                    placement = layout.ShapeCorners > 0 ? PlaceShapes(uploader, layout) : Place(layout.StreamsPresent, layout.VertexCount, (uint)layout.IndexCount, layout.Chunks, layout.SubMeshes, layout.Bounds, layout.BlendFrames);
                }
                placement.BlendShapes = layout.BlendShapes;
                PlaceMeshlets(placement, layout.Meshlets);
                Write(uploader, placement, layout);
                if (layout.VertexSource == null)
                    layout.Release();
                WriteChunks(mesh.Id, placement);
                WriteMesh(mesh.Id, placement);
                mesh.Placement = placement;
                changed.Add(mesh);
                spent += bytes;
                if (_dependents.TryGetValue(mesh, out List<(GpuMesh Mesh, MeshLayout Layout)>? dependents))
                {
                    foreach ((GpuMesh dependent, MeshLayout dependentLayout) in dependents)
                        _pending.Add((dependent, dependentLayout));
                }
            }

            _pending.RemoveRange(0, applied);
            foreach ((GpuMesh deferred, MeshLayout deferredLayout) in _deferred)
            {
                if (deferred.Placement == null)
                    _pending.Add((deferred, deferredLayout));
            }
            _deferred.Clear();
            ApplyStreamWrites(uploader, changed);
        }

        bool moved = Chunks.Flush(uploader) | Meshes.Flush(uploader) | Meshlets.Flush(uploader);
        return moved || Pages.Count != pagesBefore;
    }

    /// <summary>
    /// Room for a copy of a placed mesh's streams and indices, with chunk records of its own naming the mesh, for a
    /// renderable that deforms it, and a second range of positions when it keeps last frame's pose. Its data is copied
    /// on the GPU by whoever asked. Render thread.
    /// </summary>
    public MeshPlacement PlaceCopy(GpuMesh mesh, MeshPlacement source, bool secondPositions)
    {
        MeshPlacement copy = Place(source.StreamsPresent, source.VertexCount, source.Indices.Size, source.Chunks, source.SubMeshes, source.Bounds, [], secondPositions ? source.VertexCount * 3 : 0);
        WriteChunks(mesh.Id, copy);
        return copy;
    }

    /// <summary>
    /// Room for one frame's geometry drawn without a mesh, with chunk records of its own, its data written by whoever
    /// asked. Freed through <see cref="ReleaseCopy"/>. Render thread.
    /// </summary>
    public MeshPlacement PlaceTransient(uint streamsPresent, uint vertexCount, uint indexCount, MeshChunk[] chunks, SubMesh[] subMeshes, AABB bounds)
    {
        MeshPlacement placement = Place(streamsPresent, vertexCount, indexCount, chunks, subMeshes, bounds, []);
        WriteChunks(-1, placement);
        return placement;
    }

    /// <summary>Frees a copy's or a transient placement's ranges once <paramref name="lastDispatched"/> retires. Render thread.</summary>
    public void ReleaseCopy(MeshPlacement copy, ulong lastDispatched) => _retiringRanges.Add((lastDispatched, copy));

    /// <summary>Queues the chunk records of copies placed since <see cref="Apply"/>, retiring the buffer the table moved off. Render thread.</summary>
    public void FlushCopies(Uploader uploader) => Chunks.Flush(uploader);

    /// <summary>Returns ranges, ids and buffers freed by frames the GPU has finished. Render thread.</summary>
    public void Reclaim(ulong completedExecution)
    {
        for (int i = _retiringRanges.Count - 1; i >= 0; i--)
        {
            (ulong execution, MeshPlacement placement) = _retiringRanges[i];
            if (execution > completedExecution)
                continue;

            GeometryPage page = Pages[placement.Page];
            if (!placement.SharesVertices)
                page.VertexWords.Free(placement.Vertices);
            if (placement.ShapeCorners == 0)
                page.IndexSpace.Free(placement.Indices);
            _chunkSpace.Free(placement.ChunkRange);
            if (placement.MeshletCount > 0)
                _meshletSpace.Free(placement.MeshletRange);
            _retiringRanges.RemoveAt(i);
        }

        for (int i = _retiringIds.Count - 1; i >= 0; i--)
        {
            if (_retiringIds[i].Execution > completedExecution)
                continue;

            lock (_lock)
                _freeIds.Push(_retiringIds[i].Id);
            _retiringIds.RemoveAt(i);
        }

        // Only from the end, as placements hold their page's index
        while (Pages.Count > 0 && Pages[^1] is { Empty: true } last && ++last.IdleFrames > IdlePageFrames)
        {
            last.VertexBuffer.Release(store);
            last.IndexBuffer.Release(store);
            Pages.RemoveAt(Pages.Count - 1);
        }
    }

    // A mesh that draws another's vertices is placed again whenever that one is
    private void Depend(GpuMesh source, GpuMesh mesh, MeshLayout layout)
    {
        if (!_dependents.TryGetValue(source, out List<(GpuMesh Mesh, MeshLayout Layout)>? list))
            _dependents[source] = list = [];
        int at = list.FindIndex(d => d.Mesh == mesh);
        if (at >= 0)
            list[at] = (mesh, layout);
        else
            list.Add((mesh, layout));
    }

    // A freed mesh stops following its source, and meshes drawing its vertices stop drawing
    private void Forget(GpuMesh mesh, ulong execution, List<GpuMesh> changed)
    {
        foreach (List<(GpuMesh Mesh, MeshLayout Layout)> list in _dependents.Values)
            list.RemoveAll(d => d.Mesh == mesh);
        if (!_dependents.Remove(mesh, out List<(GpuMesh Mesh, MeshLayout Layout)>? dependents))
            return;
        foreach ((GpuMesh dependent, MeshLayout _) in dependents)
        {
            Release(dependent, execution);
            changed.Add(dependent);
        }
    }

    // Indices and chunks in the page of the source's vertices, which this placement reads, or null when the page is full
    private MeshPlacement? PlaceShared(MeshPlacement source, MeshLayout layout)
    {
        if (!Pages[source.Page].IndexSpace.TryAllocate(Math.Max(1, (uint)layout.IndexCount), 1, out RangeAllocation indices))
            return null;
        if (!_chunkSpace.TryAllocate((uint)Math.Max(1, layout.Chunks.Length), 1, out RangeAllocation chunkRange))
            throw new InvalidOperationException("The chunk table is full.");
        return new MeshPlacement
        {
            Page = source.Page,
            Vertices = default,
            Indices = indices,
            ChunkRange = chunkRange,
            Bounds = layout.Bounds,
            StreamOffsets = source.StreamOffsets,
            StreamsPresent = source.StreamsPresent,
            VertexCount = source.VertexCount,
            Chunks = layout.Chunks,
            SubMeshes = layout.SubMeshes,
            SharesVertices = true,
        };
    }

    private void PlaceMeshlets(MeshPlacement placement, ReadOnlySpan<Meshlet> meshlets)
    {
        if (meshlets.Length == 0)
            return;
        if (!_meshletSpace.TryAllocate((uint)meshlets.Length, 1, out RangeAllocation range))
            throw new InvalidOperationException("The meshlet table is full.");
        placement.MeshletCount = meshlets.Length;
        placement.MeshletRange = range;
        for (int m = 0; m < meshlets.Length; m++)
        {
            Meshlet meshlet = meshlets[m];
            Meshlets.Set(range.Offset + (uint)m, new MeshletRecord
            {
                Center = (meshlet.Bounds.Min + meshlet.Bounds.Max) * 0.5f,
                FirstIndex = meshlet.FirstIndex,
                Extents = (meshlet.Bounds.Max - meshlet.Bounds.Min) * 0.5f,
                TriangleCount = meshlet.TriangleCount,
            });
        }
    }

    private void Release(GpuMesh mesh, ulong execution)
    {
        if (mesh.Placement is { } old)
            _retiringRanges.Add((execution, old));
        mesh.Placement = null;
    }

    private static uint StreamWords(uint streamsPresent, int stream, uint vertexCount)
        => (streamsPresent & (1u << stream)) != 0 ? MeshLayout.WordsPerVertex((VertexSemantic)stream) * vertexCount : 0;

    private MeshPlacement Place(uint streamsPresent, uint vertexCount, uint indexCount, MeshChunk[] chunks, SubMesh[] subMeshes, AABB bounds, BlendFrameLayout[] blendFrames, uint secondPositions = 0)
    {
        uint vertexWords = 0;
        for (int s = 0; s < MeshLayout.StreamCount; s++)
        {
            if ((streamsPresent & (1u << s)) != 0)
                vertexWords = Align(vertexWords) + StreamWords(streamsPresent, s, vertexCount);
        }
        foreach (BlendFrameLayout frame in blendFrames)
            vertexWords += frame.Words;
        vertexWords += secondPositions;

        indexCount = Math.Max(1, indexCount);
        int pageIndex = -1;
        RangeAllocation vertices = default, indices = default;
        for (int p = 0; p < Pages.Count && pageIndex < 0; p++)
        {
            if (!Pages[p].VertexWords.TryAllocate(vertexWords, StreamAlignment, out vertices))
                continue;
            if (!Pages[p].IndexSpace.TryAllocate(indexCount, 1, out indices))
            {
                Pages[p].VertexWords.Free(vertices);
                continue;
            }
            pageIndex = p;
        }

        if (pageIndex < 0)
        {
            GeometryPage page = NewPage(Math.Max(pageVertexWords, Align(vertexWords)), Math.Max(pageIndices, indexCount));
            Pages.Add(page);
            pageIndex = Pages.Count - 1;
            page.VertexWords.TryAllocate(vertexWords, StreamAlignment, out vertices);
            page.IndexSpace.TryAllocate(indexCount, 1, out indices);
        }

        Pages[pageIndex].IdleFrames = 0;

        if (!_chunkSpace.TryAllocate((uint)Math.Max(1, chunks.Length), 1, out RangeAllocation chunkRange))
            throw new InvalidOperationException("The chunk table is full.");

        uint[] offsets = new uint[MeshLayout.StreamCount];
        uint cursor = vertices.Offset;
        for (int s = 0; s < MeshLayout.StreamCount; s++)
        {
            if ((streamsPresent & (1u << s)) == 0)
                continue;

            cursor = Align(cursor);
            offsets[s] = cursor;
            cursor += StreamWords(streamsPresent, s, vertexCount);
        }

        uint second = secondPositions > 0 ? cursor : MeshPlacement.None;
        cursor += secondPositions;
        BlendFrame[] placedFrames = new BlendFrame[blendFrames.Length];
        for (int f = 0; f < blendFrames.Length; f++)
        {
            BlendFrameLayout frame = blendFrames[f];
            uint Take(uint[]? words)
            {
                if (words == null)
                    return BlendFrame.None;
                uint at = cursor;
                cursor += (uint)words.Length;
                return at;
            }
            uint verticesAt = Take(frame.Vertices), positionsAt = Take(frame.Positions), normalsAt = Take(frame.Normals), tangentsAt = Take(frame.Tangents);
            placedFrames[f] = new BlendFrame(frame.Weight, (uint)frame.Vertices.Length, verticesAt, positionsAt, normalsAt, tangentsAt);
        }

        return new MeshPlacement
        {
            Page = pageIndex,
            Vertices = vertices,
            Indices = indices,
            ChunkRange = chunkRange,
            Bounds = bounds,
            StreamOffsets = offsets,
            StreamsPresent = streamsPresent,
            VertexCount = vertexCount,
            Chunks = chunks,
            SubMeshes = subMeshes,
            BlendFrames = placedFrames,
            SecondPositions = second,
        };
    }

    // A mesh made of shapes needs room only for its words
    private MeshPlacement PlaceShapes(Uploader uploader, MeshLayout layout)
    {
        uint words = Math.Max(1, layout.VertexWords);
        int pageIndex = -1;
        RangeAllocation vertices = default, indices = default;
        for (int p = 0; p < Pages.Count && pageIndex < 0; p++)
        {
            if (!Pages[p].VertexWords.TryAllocate(words, StreamAlignment, out vertices))
                continue;
            if (ShapeIndices(uploader, Pages[p], layout.ShapeCorners, out indices))
                pageIndex = p;
            else
                Pages[p].VertexWords.Free(vertices);
        }

        if (pageIndex < 0)
        {
            Pages.Add(NewPage(Math.Max(pageVertexWords, Align(words)), Math.Max(pageIndices, MeshShapes.PerChunk * 9)));
            pageIndex = Pages.Count - 1;
            Pages[pageIndex].VertexWords.TryAllocate(words, StreamAlignment, out vertices);
            ShapeIndices(uploader, Pages[pageIndex], layout.ShapeCorners, out indices);
        }

        Pages[pageIndex].IdleFrames = 0;
        if (!_chunkSpace.TryAllocate((uint)Math.Max(1, layout.Chunks.Length), 1, out RangeAllocation chunkRange))
            throw new InvalidOperationException("The chunk table is full.");
        return new MeshPlacement
        {
            Page = pageIndex,
            Vertices = vertices,
            Indices = indices,
            ChunkRange = chunkRange,
            Bounds = layout.Bounds,
            StreamOffsets = new uint[MeshLayout.StreamCount],
            StreamsPresent = 0,
            VertexCount = layout.VertexCount,
            Chunks = layout.Chunks,
            SubMeshes = layout.SubMeshes,
            ShapeStride = (uint)layout.ShapeStride,
            ShapeCorners = layout.ShapeCorners,
        };
    }

    // The page's indices for quads or triangles, written once. False when it has no room for them
    private static bool ShapeIndices(Uploader uploader, GeometryPage page, int corners, out RangeAllocation indices)
    {
        ref RangeAllocation shared = ref corners == 4 ? ref page.Quads : ref page.Triangles;
        if (shared.Size == 0)
        {
            uint[] order = new uint[MeshShapes.PerChunk * (corners == 4 ? 6 : 3)];
            for (uint i = 0; i < order.Length; i++)
                order[i] = corners == 4 ? i / 6 * 4 + (i % 6) switch { 0 or 3 => 0u, 1 => 1u, 5 => 3u, _ => 2u } : i;
            if (!page.IndexSpace.TryAllocate((uint)order.Length, 1, out shared))
            {
                (shared, indices) = (default, default);
                return false;
            }
            uploader.Write(page.Indices, shared.Offset, order);
        }
        indices = shared;
        return true;
    }

    private GeometryPage NewPage(uint vertexWords, uint indexCount)
    {
        PersistentBuffer vertices = new(RenderResourceID.Intern($"Graphite.Page{Pages.Count}.Vertices"), BufferUsage.StructuredBufferReadWrite);
        PersistentBuffer indices = new(RenderResourceID.Intern($"Graphite.Page{Pages.Count}.Indices"), BufferUsage.IndexBuffer | BufferUsage.StructuredBufferReadWrite);
        vertices.Resolve(device, store, vertexWords * 4);
        indices.Resolve(device, store, indexCount * 4);
        return new GeometryPage(new RangeAllocator(vertexWords), new RangeAllocator(indexCount), vertices, indices);
    }

    private void Write(Uploader uploader, MeshPlacement placement, MeshLayout layout)
    {
        GeometryPage page = Pages[placement.Page];
        for (int s = 0; s < MeshLayout.StreamCount && !placement.SharesVertices; s++)
        {
            if (layout.Streams[s] != null)
                uploader.Write(page.Vertices, placement.StreamOffsets[s], layout.Stream(s));
        }

        for (int f = 0; f < layout.BlendFrames.Length; f++)
        {
            BlendFrameLayout frame = layout.BlendFrames[f];
            BlendFrame placed = placement.BlendFrames[f];
            uploader.Write(page.Vertices, placed.Vertices, frame.Vertices);
            uploader.Write(page.Vertices, placed.Positions, frame.Positions);
            if (frame.Normals != null)
                uploader.Write(page.Vertices, placed.Normals, frame.Normals);
            if (frame.Tangents != null)
                uploader.Write(page.Vertices, placed.Tangents, frame.Tangents);
        }

        if (layout.ShapeWords.Length > 0)
            uploader.Write(page.Vertices, placement.Vertices.Offset, layout.ShapeWords);
        if (layout.IndexCount > 0)
            uploader.Write(page.Indices, placement.IndexBase, layout.Indices);
    }

    private void WriteChunks(int meshId, MeshPlacement placement)
    {
        StreamOffsets offsets = default;
        for (int s = 0; s < MeshLayout.StreamCount; s++)
            offsets[s] = placement.StreamOffsets[s];

        for (int c = 0; c < placement.Chunks.Length; c++)
        {
            MeshChunk chunk = placement.Chunks[c];
            if (placement.ShapeCorners > 0)
                (offsets[0], offsets[1], offsets[2]) = (placement.Vertices.Offset, placement.Vertices.Offset + (uint)(c * MeshShapes.PerChunk) * placement.ShapeStride, (uint)placement.ShapeCorners);
            Chunks.Set(placement.FirstChunk + (uint)c, new ChunkRecord
            {
                StreamOffsets = offsets,
                BoundsMin = chunk.Bounds.Min,
                StreamsPresent = placement.StreamsPresent,
                BoundsMax = chunk.Bounds.Max,
                Page = (uint)placement.Page,
                FirstIndex = placement.IndexBase + chunk.IndexStart,
                IndexCount = chunk.IndexCount,
                Mesh = (uint)meshId,
                SubMesh = (uint)chunk.SubMesh,
                FirstMeshlet = chunk.MeshletCount > 0 && placement.MeshletCount > 0 ? placement.MeshletRange.Offset + (uint)chunk.FirstMeshlet : 0,
                MeshletCount = placement.MeshletCount > 0 ? (uint)chunk.MeshletCount : 0,
            });
        }
    }

    private void WriteMesh(int meshId, MeshPlacement placement)
        => Meshes.Set((uint)meshId, new MeshRecord
        {
            BoundsMin = placement.Bounds.Min,
            FirstChunk = placement.FirstChunk,
            BoundsMax = placement.Bounds.Max,
            ChunkCount = (uint)placement.Chunks.Length,
        });

    private static uint Align(uint words) => (words + StreamAlignment - 1) & ~(StreamAlignment - 1);
}
